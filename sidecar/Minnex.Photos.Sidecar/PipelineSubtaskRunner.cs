namespace Minnex.Photos.Sidecar;

using System.Diagnostics;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

internal enum RunnerKind
{
  Items,
  Generator,
}

/// <summary>
/// Sizes the claims of a runner whose lanes execute items one at a time. A lane executes its
/// batch while the writer commits the previous cycle, so a batch that runs about as long as a
/// writer cycle keeps the lane busy: the claim is the writer latency divided by the item time,
/// both as moving averages, between one and the profile's batch size. Until both have been
/// measured the claim is one item, so the first items start without delay.
/// </summary>
internal sealed class LaneClaimSizer
{
  private const double Weight = 0.25;

  private readonly object gate = new();
  private double? writerSeconds;
  private double? itemSeconds;

  public void RecordWriterLatency(TimeSpan latency)
  {
    lock (gate)
    {
      writerSeconds = Average(writerSeconds, latency.TotalSeconds);
    }
  }

  public void RecordItems(TimeSpan elapsed, int items)
  {
    if (items <= 0)
    {
      return;
    }

    lock (gate)
    {
      itemSeconds = Average(itemSeconds, elapsed.TotalSeconds / items);
    }
  }

  /// <summary>The items a lane should claim, from 1 to <paramref name="maximum"/>.</summary>
  public int Size(int maximum)
  {
    maximum = Math.Max(1, maximum);
    lock (gate)
    {
      if (writerSeconds is not { } writer || itemSeconds is not { } item)
      {
        return 1;
      }

      var items = item > 0 ? Math.Ceiling(writer / item) : maximum;
      return (int)Math.Clamp(items, 1, maximum);
    }
  }

  private static double Average(double? average, double sample) =>
      average is { } current ? current + (Weight * (sample - current)) : sample;
}

/// <summary>What the runners of one scheduler share.</summary>
internal sealed record PipelineEngineServices(
    string DatabasePath,
    PipelineEngineWriter Writer,
    PipelineLaneBudget Budget,
    IPipelineResourceGovernor? Governor,
    Func<DateTimeOffset> UtcNow,
    Func<PipelineExecutionClass, TimeSpan> LeaseDuration,
    Action<Exception> ReportError,
    int CpuCores = 0);

/// <summary>
/// Executes one running subtask. An items runner keeps persistent lane threads that claim, run
/// and persist batches through the writer and park when nothing is claimable. A generator
/// runner walks the job's sources on one thread. A stopped runner is never reused.
/// </summary>
internal sealed class PipelineSubtaskRunner
{
  private static readonly TimeSpan[] WriterRetryDelays = { TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5) };

  private readonly object gate = new();
  private readonly CancellationTokenSource stopSource = new();
  private readonly PipelineEngineServices services;
  private readonly IPipelineStageExecutor executor;
  private readonly Stack<IStageLane> lanePool = new();
  private readonly Dictionary<int, LaneState> lanes = new();
  private readonly LaneClaimSizer? claimSizer;
  private int allowedLanes;
  private int itemWorkers;
  private volatile string jobProfile;
  private int parkedLanes;
  private int pendingSignals;
  private int lastReady;
  private int lanesWaitingForPermit;
  private int lanesHoldingPermit;
  private Task? task;
  private bool stopRequested;
  private volatile bool turn;

  public PipelineSubtaskRunner(
      RunnerKind kind,
      PipelineJobPlan plan,
      PipelineStagePlan stage,
      IPipelineStageExecutor executor,
      StageLaneProfile profile,
      PipelineEngineServices services)
  {
    Kind = kind;
    Plan = plan;
    Stage = stage;
    this.executor = executor;
    Profile = profile;
    this.services = services;
    itemWorkers = Math.Max(1, stage.ItemWorkers);
    jobProfile = plan.Profile;
    Rank = new LaneRank(plan.JobId, stage.Tier, stage.Priority, plan.CreatedAt, stage.SubtaskId, plan.HighPriority, plan.FollowUp);
    UsesCpuBudget = stage.ExecutionClass is PipelineExecutionClass.StreamingItemWorker or PipelineExecutionClass.ConvergenceSweep;
    turn = stage.ExecutionClass != PipelineExecutionClass.ConvergenceSweep;

    // Lanes that execute items one at a time size their claims to the writer's pace. A batch
    // stage claims its full batch, which it needs to spread one tool call or read over many items.
    claimSizer = executor is ItemStageExecutor or not IBatchStageExecutor ? new LaneClaimSizer() : null;
  }

  public string JobId => Plan.JobId;

  public string SubtaskId => Stage.SubtaskId;

  public RunnerKind Kind { get; }

  public PipelineJobPlan Plan { get; }

  public PipelineStagePlan Stage { get; }

  public StageLaneProfile Profile { get; }

  public LaneRank Rank { get; }

  public bool UsesCpuBudget { get; }

  /// <summary>
  /// Whether the runner may claim batches: while it holds its turn (<see cref="SetTurn"/>). A whole-library step starts
  /// without one and claims only while the dispatcher gives it a sweep turn; a step that works photo by photo starts
  /// with its slot, which the dispatcher takes back only from a follow-up whose slot a step of another job needs.
  /// </summary>
  public bool HoldsTurn => turn;

  /// <summary>Lanes of the runner wait for a CPU permit while none of them holds one.</summary>
  public bool WaitsForPermit => Volatile.Read(ref lanesWaitingForPermit) > 0 && Volatile.Read(ref lanesHoldingPermit) == 0;

  /// <summary>The resource warnings last persisted for this runner, as a comparable key.</summary>
  public string? VerdictKey { get; set; }

  public int AllowedLanes => Volatile.Read(ref allowedLanes);

  /// <summary>The configured item workers for this runner, updated live when the import's speed changes.</summary>
  public int ItemWorkers => Volatile.Read(ref itemWorkers);

  /// <summary>The job's current parallelism profile, updated live when the import's speed changes.</summary>
  public string JobProfile => jobProfile;

  /// <summary>Updates the runner's profile and configured item workers without restarting its lanes.</summary>
  public void SetSpeed(string profile, int configuredItemWorkers)
  {
    jobProfile = string.IsNullOrWhiteSpace(profile) ? "standard" : profile;
    Volatile.Write(ref itemWorkers, Math.Max(1, configuredItemWorkers));
  }

  public bool StopRequested => Volatile.Read(ref stopRequested);

  public CancellationToken StopToken => stopSource.Token;

  /// <summary>No lane is busy, no signal is pending and no generator thread runs.</summary>
  public bool IsIdle
  {
    get
    {
      lock (gate)
      {
        return parkedLanes == lanes.Count && pendingSignals == 0 && (task is null || task.IsCompleted);
      }
    }
  }

  /// <summary>The generator thread of this runner has run and ended.</summary>
  public bool GeneratorEnded
  {
    get
    {
      lock (gate)
      {
        return Kind == RunnerKind.Generator && task is { IsCompleted: true };
      }
    }
  }

  /// <summary>A lane thread or the generator thread is still alive.</summary>
  public bool HasLiveWork
  {
    get
    {
      lock (gate)
      {
        return lanes.Count > 0 || task is { IsCompleted: false };
      }
    }
  }

  /// <summary>Items this runner's lanes hold in hand, execute or wait to persist.</summary>
  public IReadOnlyCollection<string> InFlightItemIds
  {
    get
    {
      lock (gate)
      {
        var ids = new List<string>();
        foreach (var state in lanes.Values)
        {
          state.AddItemIds(ids);
        }

        return ids;
      }
    }
  }

  public void SetAllowedLanes(int count)
  {
    lock (gate)
    {
      allowedLanes = Math.Max(0, count);
      if (allowedLanes == 0)
      {
        pendingSignals = 0;
      }
      else
      {
        pendingSignals = Math.Min(pendingSignals, allowedLanes);
      }

      Monitor.PulseAll(gate);
    }
  }

  /// <summary>Starts lane threads up to <see cref="AllowedLanes"/>, or the generator thread once.</summary>
  public void EnsureLanes()
  {
    lock (gate)
    {
      if (stopRequested)
      {
        return;
      }

      if (Kind != RunnerKind.Items)
      {
        task ??= Task.Factory.StartNew(
            () =>
            {
              using var _ = PipelineSqlite.BeginBackgroundScope();
              GeneratorLoop();
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        return;
      }

      for (var laneIndex = 0; laneIndex < allowedLanes; laneIndex++)
      {
        if (lanes.ContainsKey(laneIndex))
        {
          continue;
        }

        var state = new LaneState();
        lanes[laneIndex] = state;
        var index = laneIndex;
        var thread = new Thread(() => LaneLoop(index, state))
        {
          IsBackground = true,
          Name = $"minnex-lane-{Stage.StageId.Value}-{index}",

          // Match the job's compute tier: user-write jobs run AboveNormal, Fast runs Normal, Normal runs BelowNormal, Gently runs Lowest.
          Priority = TargetThreadPriority(Plan.HighPriority, JobProfile),
        };
        thread.Start();
      }
    }
  }

  /// <summary>
  /// Gives or takes back the runner's turn: a whole-library step's sweep turn, or the slot of a step that works photo
  /// by photo. Without one its lanes claim nothing more: they finish the batch in hand and park.
  /// </summary>
  public void SetTurn(bool held) => turn = held;

  /// <summary>
  /// Non-blocking: wakes parked lanes so they claim the ready items. Returns false, waking none, for a step without its
  /// turn: only the dispatcher can give it one.
  /// </summary>
  public bool Signal(int readyItems)
  {
    if (!HoldsTurn)
    {
      return false;
    }

    lock (gate)
    {
      if (stopRequested || allowedLanes == 0 || Kind != RunnerKind.Items)
      {
        return true;
      }

      lastReady = Math.Max(0, readyItems);
      pendingSignals = Math.Min(allowedLanes, pendingSignals + Math.Max(1, readyItems));
      Monitor.PulseAll(gate);
      return true;
    }
  }

  /// <summary>Non-blocking: cancels the runner token. Lanes finish or drop their current batch and exit.</summary>
  public void RequestStop()
  {
    IStageLane[] pooled;
    lock (gate)
    {
      if (stopRequested)
      {
        return;
      }

      stopRequested = true;
      pendingSignals = 0;
      pooled = lanePool.ToArray();
      lanePool.Clear();
      Monitor.PulseAll(gate);
    }

    foreach (var lane in pooled)
    {
      DisposeLane(lane);
    }

    stopSource.Cancel();
  }

  /// <summary>Waits until every lane and the generator thread ended.</summary>
  public bool WaitForExit(TimeSpan timeout)
  {
    var deadline = timeout == Timeout.InfiniteTimeSpan ? DateTime.MaxValue : DateTime.UtcNow.Add(timeout);
    Task? runnerTask;
    lock (gate)
    {
      while (lanes.Count > 0)
      {
        var remaining = deadline == DateTime.MaxValue ? Timeout.InfiniteTimeSpan : deadline - DateTime.UtcNow;
        if (remaining != Timeout.InfiniteTimeSpan && remaining <= TimeSpan.Zero)
        {
          return false;
        }

        Monitor.Wait(gate, remaining);
      }

      runnerTask = task;
    }

    if (runnerTask is null)
    {
      return true;
    }

    var rest = deadline == DateTime.MaxValue ? Timeout.InfiniteTimeSpan : deadline - DateTime.UtcNow;
    if (rest != Timeout.InfiniteTimeSpan && rest < TimeSpan.Zero)
    {
      rest = TimeSpan.Zero;
    }

    try
    {
      return runnerTask.Wait(rest);
    }
    catch (AggregateException)
    {
      return true;
    }
  }

  /// <summary>
  /// The items a lane claims: the batch size (the profile's, or for a per-item runner the size its
  /// claim sizer chose), but no more than a fair share of the ready items across the lanes. With
  /// a batch in hand the lane claims ahead only when every lane can get an item. A lone lane claims
  /// the whole batch: the claim takes only the items that are ready, and a ready count that a
  /// late signal set from an older transaction never shrinks it.
  /// </summary>
  private int ClaimSize(bool hasBatchInHand)
  {
    var lanesNow = Math.Max(1, AllowedLanes);
    var ready = Volatile.Read(ref lastReady);
    var batch = claimSizer?.Size(Profile.BatchSize) ?? Math.Max(1, Profile.BatchSize);
    var fair = lanesNow == 1 ? batch : (int)Math.Min(batch, Math.Max(1L, (ready + (long)lanesNow - 1) / lanesNow));
    if (!hasBatchInHand)
    {
      return fair;
    }

    return ready >= lanesNow ? fair : 0;
  }

  private void LaneLoop(int laneIndex, LaneState state)
  {
    IStageLane? lane = null;
    ClaimedBatch? finished = null;
    StageBatchCommit? commit = null;
    ClaimedBatch? inHand = null;
    var permit = false;
    ThreadPriority? appliedPriority = null;
    try
    {
      while (true)
      {
        var stopping = StopRequested || laneIndex >= AllowedLanes;
        if (permit && !stopping && finished is not null && !services.Budget.Keeps(Rank))
        {
          // After each batch it ran, the permit goes to a lane of another job that comes before this one. What this
          // lane finished is written first, and the batch it claimed ahead goes back, so neither waits with it; a lane
          // that gets the permit runs a batch before it offers it again.
          var settle = new LaneCycleRequest(this, finished, commit, null, inHand, 0);
          state.Set(null, finished, inHand);
          var settling = services.Writer.SubmitLaneCycle(settle);
          state.SetCycle(settling);
          var settled = AwaitWithRetry(settle, settling, state);
          if (settled is null)
          {
            return;
          }

          claimSizer?.RecordWriterLatency(settled.WriterLatency);
          Volatile.Write(ref lastReady, settled.ReadyAfter);
          finished = null;
          commit = null;
          inHand = null;
          state.Set(null, null, null);
          permit = WaitForPermit(() => services.Budget.Offer(Rank, StopToken), holding: true);
          stopping = !permit;
        }

        if (!stopping && !permit && UsesCpuBudget)
        {
          permit = WaitForPermit(() => services.Budget.Acquire(Rank, StopToken), holding: false);
          stopping = !permit;
        }

        // A lane whose runner lost its turn hands back the batch it claimed ahead, so the turn comes free once the
        // batch it executes is done.
        var handBack = stopping || !HoldsTurn;
        var current = handBack ? null : inHand;
        var want = stopping ? 0 : ClaimSize(current is not null);
        if (finished is null && inHand is null && want == 0)
        {
          break;
        }

        var request = new LaneCycleRequest(this, finished, commit, current, handBack ? inHand : null, want);
        state.Set(current, finished, handBack ? inHand : null);
        var pending = services.Writer.SubmitLaneCycle(request);
        state.SetCycle(pending);
        finished = null;
        commit = null;
        inHand = null;
        LaneCycleResult? result = null;
        if (current is not null && services.UtcNow() - current.ClaimedAt >= services.LeaseDuration(Stage.ExecutionClass) / 2)
        {
          // The batch waited ahead long enough that its lease may have lapsed and been reclaimed:
          // run only the items this cycle could activate.
          result = AwaitWithRetry(request, pending, state);
          if (result is null)
          {
            return;
          }

          var activated = result.Activated.ToHashSet(StringComparer.Ordinal);
          current = activated.Count == current.Items.Count
              ? current
              : activated.Count == 0 ? null : current with { Items = current.Items.Where(item => activated.Contains(item.ItemId)).ToArray() };
          state.Set(current, null, null, pending);
        }

        if (current is not null)
        {
          var targetPriority = TargetThreadPriority(Plan.HighPriority, JobProfile);
          if (appliedPriority != targetPriority)
          {
            try
            {
              Thread.CurrentThread.Priority = targetPriority;
              appliedPriority = targetPriority;
            }
            catch (PlatformNotSupportedException)
            {
              appliedPriority = targetPriority;
            }
          }

          try
          {
            // The lane is opened with the first batch, so a failure to open it fails that batch
            // like any other executor failure.
            lane ??= RentLane(laneIndex);
            var started = Stopwatch.GetTimestamp();
            commit = lane.ExecuteBatch(current.Items, StopToken);
            var batchElapsed = Stopwatch.GetElapsedTime(started);
            if (!StopToken.IsCancellationRequested)
            {
              claimSizer?.RecordItems(batchElapsed, current.Items.Count);
              if (string.Equals(JobProfile, "safe", StringComparison.OrdinalIgnoreCase)
                  && !Plan.HighPriority
                  && batchElapsed >= TimeSpan.FromMilliseconds(15))
              {
                var restMs = Math.Clamp((int)batchElapsed.TotalMilliseconds, 40, 180);
                StopToken.WaitHandle.WaitOne(restMs);
              }
            }
          }
          catch (OperationCanceledException) when (StopToken.IsCancellationRequested)
          {
            commit = null;
          }
          catch (Exception ex)
          {
            var results = current.Items
                .Select(item => new StageItemResult(item.ItemId, AiResults.FromException(ex)))
                .ToArray();
            commit = StageBatch.Results(results);
          }

          finished = current;
          state.Set(null, finished, null, pending);
        }

        result ??= AwaitWithRetry(request, pending, state);
        if (result is null)
        {
          return;
        }

        claimSizer?.RecordWriterLatency(result.WriterLatency);
        inHand = result.Claimed;
        Volatile.Write(ref lastReady, result.ReadyAfter);
        state.Set(inHand, finished, null);
        if (finished is null && inHand is null)
        {
          if (permit)
          {
            ReleasePermit();
            permit = false;
          }

          if (stopping || !Park(laneIndex))
          {
            break;
          }
        }
      }
    }
    catch (Exception ex)
    {
      services.ReportError(ex);
    }
    finally
    {
      if (permit)
      {
        ReleasePermit();
      }

      if (lane is not null)
      {
        ReturnLane(lane);
      }

      LaneExited(laneIndex);
    }
  }

  /// <summary>Waits for a CPU permit, counted as a lane that waits for one; a lane that offers its own is not counted as holding it meanwhile.</summary>
  private bool WaitForPermit(Func<bool> wait, bool holding)
  {
    if (holding)
    {
      Interlocked.Decrement(ref lanesHoldingPermit);
    }

    Interlocked.Increment(ref lanesWaitingForPermit);
    bool granted;
    try
    {
      granted = wait();
    }
    finally
    {
      Interlocked.Decrement(ref lanesWaitingForPermit);
    }

    if (granted)
    {
      Interlocked.Increment(ref lanesHoldingPermit);
    }

    return granted;
  }

  private static ThreadPriority TargetThreadPriority(bool highPriority, string? jobProfile)
  {
    if (highPriority)
    {
      return ThreadPriority.AboveNormal;
    }

    if (string.Equals(jobProfile, "safe", StringComparison.OrdinalIgnoreCase))
    {
      return ThreadPriority.Lowest;
    }

    if (string.Equals(jobProfile, "standard", StringComparison.OrdinalIgnoreCase))
    {
      return ThreadPriority.BelowNormal;
    }

    return ThreadPriority.Normal;
  }

  private void ReleasePermit()
  {
    Interlocked.Decrement(ref lanesHoldingPermit);
    services.Budget.Release(JobId);
  }

  /// <summary>
  /// Waits for a cycle to commit. A failed group is submitted again up to three times; after
  /// that the lane ends and the leases of its items expire and are reclaimed.
  /// </summary>
  private LaneCycleResult? AwaitWithRetry(LaneCycleRequest request, Task<LaneCycleResult> pending, LaneState state)
  {
    for (var attempt = 0; ; attempt++)
    {
      try
      {
        return pending.GetAwaiter().GetResult();
      }
      catch (OperationCanceledException)
      {
        return null;
      }
      catch (Exception ex)
      {
        services.ReportError(ex);
        if (attempt >= WriterRetryDelays.Length)
        {
          return null;
        }

        Thread.Sleep(WriterRetryDelays[attempt]);
        pending = services.Writer.SubmitLaneCycle(request);
        state.SetCycle(pending);
      }
    }
  }

  private bool Park(int laneIndex)
  {
    lock (gate)
    {
      parkedLanes++;
      try
      {
        while (true)
        {
          if (stopRequested || laneIndex >= allowedLanes)
          {
            return false;
          }

          if (pendingSignals > 0)
          {
            pendingSignals--;
            return true;
          }

          Monitor.Wait(gate);
        }
      }
      finally
      {
        parkedLanes--;
      }
    }
  }

  private IStageLane RentLane(int laneIndex)
  {
    lock (gate)
    {
      if (lanePool.Count > 0)
      {
        return lanePool.Pop();
      }
    }

    var context = new StageLaneContext(
        services.DatabasePath,
        JobId,
        SubtaskId,
        Stage.StageId,
        Stage.ExecutionClass,
        Plan.JobParams,
        laneIndex,
        ReportIoSample,
        UsesCpuBudget ? new BudgetPermits(services.Budget, JobId, () => JobProfile, services.CpuCores) : null,
        Stage.Priority);
    return executor switch
    {
      IBatchStageExecutor batch => batch.OpenLane(context),
      IStageExecutor item => ItemLane.ForStageExecutor(item, context),
      _ => throw new InvalidOperationException($"Stage '{Stage.StageId.Value}' has no lane executor."),
    };
  }

  private void ReportIoSample(long bytesRead, TimeSpan elapsed) =>
      services.Governor?.RecordIoSample(
          new PipelineResourceContext(JobId, SubtaskId, Stage.StageId, Stage.ExecutionClass, Plan.JobParams, services.UtcNow(), JobProfile),
          bytesRead,
          elapsed);

  /// <summary>A lane is disposed only when it returns to a stopped runner.</summary>
  private void ReturnLane(IStageLane lane)
  {
    lock (gate)
    {
      if (!stopRequested)
      {
        lanePool.Push(lane);
        return;
      }
    }

    DisposeLane(lane);
  }

  private void DisposeLane(IStageLane lane)
  {
    try
    {
      lane.Dispose();
    }
    catch (Exception ex)
    {
      services.ReportError(ex);
    }
  }

  private void LaneExited(int laneIndex)
  {
    lock (gate)
    {
      lanes.Remove(laneIndex);

      // Only a parked lane takes a signal. Without lanes the dispatcher signals again after it
      // starts new ones, so a signal left behind would only keep the runner from going idle.
      if (lanes.Count == 0)
      {
        pendingSignals = 0;
      }

      Monitor.PulseAll(gate);
    }
  }

  private void GeneratorLoop()
  {
    var sink = new GeneratorSink(this, services.Writer);
    var outcome = GeneratorOutcome.Finished;
    Exception? error = null;
    try
    {
      ((IItemSourceExecutor)executor).Generate(
          new ItemSourceContext(services.DatabasePath, JobId, SubtaskId, Stage.StageId, Plan.JobParams),
          sink,
          StopToken);
    }
    catch (OperationCanceledException) when (StopRequested || sink.Stopped)
    {
      outcome = GeneratorOutcome.Stopped;
    }
    catch (Exception ex)
    {
      outcome = GeneratorOutcome.Failed;
      error = ex;
    }

    var request = new FinishGeneratorRequest(this, outcome, error, sink.TakeWarnings(), sink.WorkLeftUndone);
    var infrastructureFailures = 0;
    var otherFailures = 0;
    while (true)
    {
      try
      {
        services.Writer.FinishGenerator(request);
        return;
      }
      catch (OperationCanceledException)
      {
        // The writer closed at shutdown; the next run walks again.
        return;
      }
      catch (Exception ex)
      {
        services.ReportError(ex);
        if (PipelineEngineWriter.IsInfrastructure(ex))
        {
          if (infrastructureFailures >= WriterRetryDelays.Length)
          {
            // The thread ends while the subtask still runs; the dispatcher replaces this runner
            // and the fresh one walks again.
            return;
          }

          Thread.Sleep(WriterRetryDelays[infrastructureFailures++]);
          continue;
        }

        // Any other failure may belong to another request of the writer's group, so it is tried
        // once more. When it fails again, the end of the run is recorded without the buffered
        // warnings, which may be its cause, and a run that was not stopped fails its subtask
        // with the error, so a failure that repeats does not walk the sources again and again.
        otherFailures++;
        if (otherFailures == 2)
        {
          request = new FinishGeneratorRequest(
              this,
              outcome == GeneratorOutcome.Stopped ? GeneratorOutcome.Stopped : GeneratorOutcome.Failed,
              error ?? ex,
              Array.Empty<GeneratorWarning>());
        }
        else if (otherFailures > 2)
        {
          // Even the plain end could not be recorded; the dispatcher replaces this runner.
          return;
        }
      }
    }
  }

  /// <summary>The engine's CPU budget as a lane borrows from it for parallel work in a batch.</summary>
  private sealed class BudgetPermits : IStageCpuPermits
  {
    private readonly PipelineLaneBudget budget;
    private readonly string jobId;
    private readonly Func<string> getJobProfile;
    private readonly int cpuCores;

    public BudgetPermits(PipelineLaneBudget budget, string jobId, Func<string> getJobProfile, int cpuCores)
    {
      this.budget = budget;
      this.jobId = jobId;
      this.getJobProfile = getJobProfile;
      this.cpuCores = cpuCores;
    }

    public int TryTake(int count) => budget.TryAcquire(count, jobId, getJobProfile(), cpuCores);

    public void Return(int count)
    {
      for (var permit = 0; permit < count; permit++)
      {
        budget.Release(jobId);
      }
    }
  }

  /// <summary>
  /// The batches a lane holds, for the lease heartbeat: the one in hand or executing, the finished
  /// one waiting to persist, the one handed back, and the batch its pending cycle claimed ahead
  /// once that cycle committed.
  /// </summary>
  private sealed class LaneState
  {
    private readonly object gate = new();
    private ClaimedBatch? executing;
    private ClaimedBatch? finished;
    private ClaimedBatch? handedBack;
    private Task<LaneCycleResult>? cycle;

    public void Set(ClaimedBatch? executing, ClaimedBatch? finished, ClaimedBatch? handedBack, Task<LaneCycleResult>? cycle = null)
    {
      lock (gate)
      {
        this.executing = executing;
        this.finished = finished;
        this.handedBack = handedBack;
        this.cycle = cycle;
      }
    }

    public void SetCycle(Task<LaneCycleResult> cycle)
    {
      lock (gate)
      {
        this.cycle = cycle;
      }
    }

    public void AddItemIds(List<string> ids)
    {
      lock (gate)
      {
        var claimedAhead = cycle is { IsCompletedSuccessfully: true } committed ? committed.Result.Claimed : null;
        foreach (var batch in new[] { executing, finished, handedBack, claimedAhead })
        {
          if (batch is null)
          {
            continue;
          }

          foreach (var item in batch.Items)
          {
            ids.Add(item.ItemId);
          }
        }
      }
    }
  }

  /// <summary>The sink a generator emits through. Each emit blocks until it committed.</summary>
  private sealed class GeneratorSink : IItemSink
  {
    private readonly PipelineSubtaskRunner runner;
    private readonly PipelineEngineWriter writer;
    private readonly object gate = new();
    private readonly Dictionary<(string WarningType, string Message), (StageExecutionWarning Warning, int Count, List<object> Details)> warnings = new();

    public GeneratorSink(PipelineSubtaskRunner runner, PipelineEngineWriter writer)
    {
      this.runner = runner;
      this.writer = writer;
    }

    public bool Stopped { get; private set; }

    /// <summary>True once the generator reported a high or critical warning in this run.</summary>
    public bool WorkLeftUndone { get; private set; }

    public void Emit(Func<SqliteCommand, IReadOnlyList<EmittedItem>> commit)
    {
      ArgumentNullException.ThrowIfNull(commit);
      if (runner.StopRequested)
      {
        Stopped = true;
        throw new OperationCanceledException("The engine stopped this generator.");
      }

      bool emitted;
      try
      {
        emitted = writer.Emit(new EmitRequest(runner, commit, TakeWarnings()));
      }
      catch (OperationCanceledException)
      {
        Stopped = true;
        throw;
      }

      if (!emitted)
      {
        Stopped = true;
        throw new OperationCanceledException("The engine stopped this generator.");
      }
    }

    public void Warn(StageExecutionWarning warning, object? details = null)
    {
      ArgumentNullException.ThrowIfNull(warning);
      details ??= warning.Details;
      lock (gate)
      {
        WorkLeftUndone |= warning.Priority is EventPriority.High or EventPriority.Critical;
        var key = (warning.WarningType, warning.Message);
        (StageExecutionWarning Warning, int Count, List<object> Details) entry = warnings.TryGetValue(key, out var existing)
            ? existing with { Count = existing.Count + 1 }
            : (warning, 1, new List<object>());
        if (details is not null && entry.Details.Count < PipelineWriteContext.WarningDelta.MaxDetails)
        {
          entry.Details.Add(details);
        }

        warnings[key] = entry;
      }
    }

    public IReadOnlyList<GeneratorWarning> TakeWarnings()
    {
      lock (gate)
      {
        var taken = warnings.Values.Select(entry => new GeneratorWarning(entry.Warning, entry.Count, entry.Details.ToArray())).ToArray();
        warnings.Clear();
        return taken;
      }
    }
  }
}
