namespace Minnex.Photos.Sidecar;

using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

/// <summary>Items a lane claimed in one statement; they share one lease timestamp.</summary>
internal sealed record ClaimedBatch(IReadOnlyList<PipelineWorkItem> Items, string LeasedAt, DateTimeOffset ClaimedAt);

/// <summary>
/// One lane cycle: persist the finished batch with its commit (null releases it), activate the
/// batch the lane starts, release a batch it hands back, and claim up to ClaimLimit items ahead.
/// </summary>
internal sealed record LaneCycleRequest(
    PipelineSubtaskRunner Runner,
    ClaimedBatch? Finished,
    StageBatchCommit? Commit,
    ClaimedBatch? Activate,
    ClaimedBatch? Release,
    int ClaimLimit);

/// <param name="Activated">The items of the started batch that were still leased to the lane and are now active.</param>
/// <param name="WriterLatency">The time from the cycle's submission to its commit.</param>
internal sealed record LaneCycleResult(ClaimedBatch? Claimed, int ReadyAfter, IReadOnlyCollection<string> Activated, TimeSpan WriterLatency = default);

internal enum GeneratorOutcome
{
  Finished,
  Failed,
  Stopped,
}

/// <summary>A generator warning aggregated per type and message, with the details of its first occurrences.</summary>
internal sealed record GeneratorWarning(StageExecutionWarning Warning, int Count, IReadOnlyList<object> Details);

internal sealed record EmitRequest(
    PipelineSubtaskRunner Runner,
    Func<SqliteCommand, IReadOnlyList<EmittedItem>> Commit,
    IReadOnlyList<GeneratorWarning> Warnings);

/// <param name="WorkLeftUndone">True when the generator reported a high or critical warning during
/// this run: part of the requested work could not be done, and its subtask ends with errors.</param>
internal sealed record FinishGeneratorRequest(
    PipelineSubtaskRunner Runner,
    GeneratorOutcome Outcome,
    Exception? Error,
    IReadOnlyList<GeneratorWarning> Warnings,
    bool WorkLeftUndone = false);

internal sealed record PipelineLeaseRenewal(IReadOnlyList<string> ItemIds, TimeSpan LeaseDuration);

/// <summary>What the writer publishes after each commit. Every callback must not block.</summary>
internal sealed record PipelineWriterCallbacks(
    Func<string, int, bool> SignalRunner,
    Action Wake,
    Action<StageId, StageId, TimeSpan?> RecordProviderRateLimit,
    Action<string> JobTerminal,
    Action<Exception> ReportError);

/// <summary>
/// The single engine writer. One thread applies every engine write: it takes all requests that
/// are already queued (at most 64) into one BEGIN IMMEDIATE transaction with a savepoint per
/// request, and runs item after-commit actions and publishes signals only after COMMIT. A user
/// intent write or a dispatch pass that waits for the write turn ends the transaction after the
/// current request. Lane cycles that persist no finished batch (the claim of an idle lane, the
/// activation of a batch a lane starts) go ahead of queued commits, in a transaction of their own,
/// and end a running transaction once it has run <see cref="LightWaitLimit"/>: a lane starts its
/// first items within moments, not after the commits queued before it, so each stage of a new
/// import starts soon after its first ready item. Their transactions and those of queued commits
/// take turns, so a stream of light cycles never holds back the commits. It never stops runners and never waits for lanes. Its
/// connection and prepared commands live while it has work and are closed when the engine suspends it.
/// </summary>
internal sealed class PipelineEngineWriter : IAsyncDisposable
{
  private const int MaxGroupSize = 64;

  /// <summary>How long a transaction of queued commits runs on while light lane cycles wait.</summary>
  private static readonly TimeSpan LightWaitLimit = TimeSpan.FromMilliseconds(50);
  private static readonly TimeSpan[] BusyRetryDelays = { TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500) };

  private readonly object gate = new();
  private readonly Queue<WriterRequest> queue = new();

  // Lane cycles of high-priority jobs (derivations of a user's write) go before queued pipeline requests.
  private readonly Queue<WriterRequest> urgent = new();
  private int urgentCount;

  // Cycles that persist no finished batch: cheap, and a lane waits for each before its next commit.
  private readonly Queue<WriterRequest> lightCycles = new();
  private int lightCount;
  private bool lastGroupLight;
  private readonly string databasePath;
  private readonly PipelineJobPlanCache plans;
  private readonly PipelineStoreSettings settings;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly PipelineWriterCallbacks callbacks;
  private readonly Dictionary<string, SqliteCommand> commands = new(StringComparer.Ordinal);
  private Thread? thread;
  private bool processing;
  private bool suspendRequested;
  private bool closed;
  private SqliteConnection? connection;
  private long commitVersion;

  public PipelineEngineWriter(
      string databasePath,
      PipelineJobPlanCache plans,
      PipelineStoreSettings settings,
      Func<DateTimeOffset> utcNow,
      PipelineWriterCallbacks callbacks)
  {
    this.databasePath = databasePath;
    this.plans = plans;
    this.settings = settings;
    this.utcNow = utcNow;
    this.callbacks = callbacks;
  }

  /// <summary>Bumped by every commit that changed rows.</summary>
  public long CommitVersion => Interlocked.Read(ref commitVersion);

  public bool IsIdle
  {
    get
    {
      lock (gate)
      {
        return queue.Count == 0 && urgent.Count == 0 && lightCycles.Count == 0 && !processing;
      }
    }
  }

  public bool IsClosed
  {
    get
    {
      lock (gate)
      {
        return closed;
      }
    }
  }

  public Task<LaneCycleResult> SubmitLaneCycle(LaneCycleRequest request)
  {
    var writerRequest = new LaneCycleWriterRequest(request);
    Submit(writerRequest, request.Runner.Plan.HighPriority, writerRequest.IsLight);
    return writerRequest.Task;
  }

  /// <summary>Blocks until the emit committed. Returns false when the generator must stop.</summary>
  public bool Emit(EmitRequest request)
  {
    var writerRequest = new EmitWriterRequest(request);
    Submit(writerRequest);
    return writerRequest.Task.GetAwaiter().GetResult();
  }

  /// <summary>Blocks until the end of the generator run committed.</summary>
  public void FinishGenerator(FinishGeneratorRequest request)
  {
    var writerRequest = new FinishGeneratorWriterRequest(request);
    Submit(writerRequest);
    writerRequest.Task.GetAwaiter().GetResult();
  }

  public Task RenewLeases(IReadOnlyList<PipelineLeaseRenewal> renewals)
  {
    var writerRequest = new RenewLeasesWriterRequest(renewals);
    Submit(writerRequest);
    return writerRequest.Task;
  }

  /// <summary>Records resource warnings of a subtask with the same aggregation and counting as item warnings.</summary>
  public Task RecordWarnings(string jobId, string subtaskId, IReadOnlyList<PipelineResourceWarning> warnings)
  {
    var writerRequest = new WarningsWriterRequest(jobId, subtaskId, warnings);
    Submit(writerRequest);
    return writerRequest.Task;
  }

  /// <summary>
  /// Lets the writer thread end and close its connection once the queue is empty. A later request
  /// starts it again. With <paramref name="wait"/> the call returns after the thread ended.
  /// </summary>
  public void Suspend(bool wait)
  {
    lock (gate)
    {
      if (thread is null)
      {
        return;
      }

      suspendRequested = true;
      Monitor.PulseAll(gate);
      if (!wait || Thread.CurrentThread == thread)
      {
        return;
      }

      while (thread is not null)
      {
        Monitor.Wait(gate);
      }
    }
  }

  /// <summary>Drains the queue, then rejects every new request with OperationCanceledException.</summary>
  public void Close()
  {
    lock (gate)
    {
      closed = true;
      Monitor.PulseAll(gate);
      var deadline = DateTime.UtcNow.AddSeconds(10);
      while (thread is not null && Thread.CurrentThread != thread)
      {
        var remaining = deadline - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
          break;
        }

        Monitor.Wait(gate, remaining);
      }
    }
  }

  public ValueTask DisposeAsync()
  {
    Close();
    return ValueTask.CompletedTask;
  }

  private void Submit(WriterRequest request, bool isUrgent = false, bool isLight = false)
  {
    lock (gate)
    {
      if (closed)
      {
        request.Cancel();
        return;
      }

      if (isUrgent)
      {
        urgent.Enqueue(request);
        Interlocked.Increment(ref urgentCount);
      }
      else if (isLight)
      {
        lightCycles.Enqueue(request);
        Interlocked.Increment(ref lightCount);
      }
      else
      {
        queue.Enqueue(request);
      }

      if (thread is null)
      {
        suspendRequested = false;
        thread = new Thread(WriterLoop)
        {
          IsBackground = true,
          Name = "minnex-pipeline-writer",
        };
        thread.Start();
      }
      else
      {
        Monitor.PulseAll(gate);
      }
    }
  }

  private void WriterLoop()
  {
    while (true)
    {
      List<WriterRequest> group;
      lock (gate)
      {
        while (queue.Count == 0 && urgent.Count == 0 && lightCycles.Count == 0)
        {
          if (suspendRequested || closed)
          {
            CloseConnection();
            suspendRequested = false;
            thread = null;
            Monitor.PulseAll(gate);
            return;
          }

          Monitor.Wait(gate);
        }

        // Light cycles and queued commits take turns when both wait.
        var source = urgent.Count > 0 ? urgent
            : lightCycles.Count > 0 && (!lastGroupLight || queue.Count == 0) ? lightCycles
            : queue.Count > 0 ? queue
            : lightCycles;
        lastGroupLight = source == lightCycles;
        group = new List<WriterRequest>(Math.Min(source.Count, MaxGroupSize));
        while (source.Count > 0 && group.Count < MaxGroupSize)
        {
          group.Add(source.Dequeue());
          if (source == urgent)
          {
            Interlocked.Decrement(ref urgentCount);
          }
          else if (source == lightCycles)
          {
            Interlocked.Decrement(ref lightCount);
          }
        }

        processing = true;
      }

      try
      {
        ProcessGroup(group);
      }
      catch (Exception ex)
      {
        callbacks.ReportError(ex);
        foreach (var request in group)
        {
          request.Fault(ex);
        }
      }
      finally
      {
        lock (gate)
        {
          processing = false;
          Monitor.PulseAll(gate);
        }
      }
    }
  }

  /// <summary>
  /// Commits a group in one transaction, unless an interactive write (a user intent command)
  /// starts waiting for the write turn: then the transaction commits after the request it is
  /// applying, and the rest of the group follows in the next transaction, after the user's write.
  /// </summary>
  private void ProcessGroup(IReadOnlyList<WriterRequest> group)
  {
    for (var start = 0; start < group.Count;)
    {
      start = ProcessPart(group, start);
      // After the turn is released: the checkpoint's disk work delays no other writer.
      if (connection is { } activeConnection)
      {
        PipelineSqlite.CheckpointIfDue(activeConnection, databasePath);
      }

      if (start < group.Count && (Volatile.Read(ref urgentCount) > 0 || (Volatile.Read(ref lightCount) > 0 && !IsLightGroup(group))))
      {
        // A high-priority lane cycle or a light one waits: the rest of this group goes back to the
        // front of the queue.
        lock (gate)
        {
          var rest = group.Skip(start).Concat(queue).ToArray();
          queue.Clear();
          foreach (var request in rest)
          {
            queue.Enqueue(request);
          }
        }

        return;
      }
    }
  }

  /// <summary>Commits the requests of the group from <paramref name="start"/> on and returns the index after the last one committed.</summary>
  private int ProcessPart(IReadOnlyList<WriterRequest> group, int start)
  {
    PipelineWriteContext? committed = null;
    var end = start;
    for (var attempt = 0; ; attempt++)
    {
      PipelineWriteContext? ctx = null;
      try
      {
        var activeConnection = EnsureConnection();
        using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        using var transaction = activeConnection.BeginTransaction(deferred: false);
        ctx = new PipelineWriteContext(activeConnection, transaction, plans, settings, utcNow(), commands);
        end = start;
        while (end < group.Count)
        {
          var request = group[end];
          request.Reset();
          ApplyWithSavepoint(ctx, transaction, request);
          end++;
          if (PipelineSqlite.InteractiveWriteWaiting(databasePath)
              || (Volatile.Read(ref urgentCount) > 0 && !IsUrgentGroup(group))
              || (Volatile.Read(ref lightCount) > 0 && !IsUrgentGroup(group) && !IsLightGroup(group) && System.Diagnostics.Stopwatch.GetElapsedTime(began) >= LightWaitLimit))
          {
            break;
          }
        }

        ctx.CompleteTouchedSubtasks();
        transaction.Commit();
        PipelineSqlite.NoteCommit(activeConnection, databasePath);
        committed = ctx;
        break;
      }
      catch (Exception ex) when (IsInfrastructure(ex))
      {
        ctx?.Dispose();
        if (IsBusy(ex) && attempt < BusyRetryDelays.Length)
        {
          Thread.Sleep(BusyRetryDelays[attempt]);
          continue;
        }

        ResetConnection();
        for (var index = start; index < group.Count; index++)
        {
          group[index].Fault(ex);
        }

        return group.Count;
      }
      catch
      {
        ctx?.Dispose();
        throw;
      }
    }

    try
    {
      Publish(committed!);
    }
    finally
    {
      committed!.Dispose();
    }

    for (var index = start; index < end; index++)
    {
      group[index].Complete();
    }

    return end;
  }

  private bool IsUrgentGroup(IReadOnlyList<WriterRequest> group) =>
      group.Count > 0 && group[0] is LaneCycleWriterRequest { IsUrgent: true };

  private static bool IsLightGroup(IReadOnlyList<WriterRequest> group) =>
      group.Count > 0 && group[0] is LaneCycleWriterRequest { IsUrgent: false, IsLight: true };

  private void ApplyWithSavepoint(PipelineWriteContext ctx, SqliteTransaction transaction, WriterRequest request)
  {
    transaction.Save("request");
    try
    {
      request.Apply(ctx);
      ctx.FlushRequest();
      transaction.Release("request");
      return;
    }
    catch (Exception ex) when (!IsInfrastructure(ex))
    {
      transaction.Rollback("request");
      ctx.DiscardRequest();
      callbacks.ReportError(ex);
      try
      {
        request.ApplyFailure(ctx, ex);
        ctx.FlushRequest();
        transaction.Release("request");
      }
      catch (Exception failure) when (!IsInfrastructure(failure))
      {
        transaction.Rollback("request");
        transaction.Release("request");
        ctx.DiscardRequest();
        request.MarkFailed(failure);
      }
    }
  }

  private void Publish(PipelineWriteContext ctx)
  {
    foreach (var action in ctx.AfterCommitActions)
    {
      try
      {
        action();
      }
      catch (Exception ex)
      {
        callbacks.ReportError(ex);
      }
    }

    if (ctx.RowsChanged)
    {
      Interlocked.Increment(ref commitVersion);
    }

    var wake = ctx.WakeRequested;
    foreach (var (subtaskId, ready) in ctx.Signals)
    {
      if (!callbacks.SignalRunner(subtaskId, ready))
      {
        wake = true;
      }
    }

    foreach (var (stageId, providerId, retryAfter) in ctx.RateLimits)
    {
      callbacks.RecordProviderRateLimit(stageId, providerId, retryAfter);
    }

    foreach (var jobId in ctx.TerminalJobs)
    {
      callbacks.JobTerminal(jobId);
    }

    if (wake)
    {
      callbacks.Wake();
    }
  }

  private SqliteConnection EnsureConnection() => connection ??= PipelineSqlite.OpenWriter(databasePath);

  private void ResetConnection()
  {
    lock (gate)
    {
      CloseConnection();
    }
  }

  private void CloseConnection()
  {
    foreach (var command in commands.Values)
    {
      command.Dispose();
    }

    commands.Clear();
    if (connection is null)
    {
      return;
    }

    SqliteConnection.ClearPool(connection);
    connection.Dispose();
    connection = null;
  }

  /// <summary>Failures of the database itself abort the whole group; executor failures do not.</summary>
  internal static bool IsInfrastructure(Exception exception) =>
      exception is SqliteException sqlite
      && (sqlite.SqliteErrorCode & 0xFF) is 5 /* BUSY */ or 6 /* LOCKED */ or 7 /* NOMEM */ or 8 /* READONLY */
          or 10 /* IOERR */ or 11 /* CORRUPT */ or 13 /* FULL */ or 14 /* CANTOPEN */;

  private static bool IsBusy(Exception exception) =>
      exception is SqliteException sqlite && (sqlite.SqliteErrorCode & 0xFF) is 5 or 6;

  private abstract class WriterRequest
  {
    public abstract void Apply(PipelineWriteContext ctx);

    /// <summary>Applies the request again after its first attempt failed in executor code.</summary>
    public virtual void ApplyFailure(PipelineWriteContext ctx, Exception exception) => MarkFailed(exception);

    public abstract void Reset();

    public abstract void MarkFailed(Exception exception);

    public abstract void Complete();

    public abstract void Fault(Exception exception);

    public abstract void Cancel();
  }

  private abstract class WriterRequest<T> : WriterRequest
  {
    private readonly TaskCompletionSource<T> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? failure;

    public Task<T> Task => completion.Task;

    protected T? Result { get; set; }

    public override void Reset()
    {
      failure = null;
      Result = default;
    }

    public override void MarkFailed(Exception exception) => failure = exception;

    public override void Complete()
    {
      if (failure is not null)
      {
        completion.TrySetException(failure);
        return;
      }

      completion.TrySetResult(Result!);
    }

    public override void Fault(Exception exception) => completion.TrySetException(exception);

    public override void Cancel() => completion.TrySetCanceled();
  }

  private sealed class LaneCycleWriterRequest : WriterRequest<LaneCycleResult>
  {
    private readonly LaneCycleRequest request;

    public bool IsUrgent => request.Runner.Plan.HighPriority;

    /// <summary>
    /// A cycle that persists no finished batch and hands none back: the claim of a lane that holds
    /// nothing, or the activation of the batch a lane starts with its claim ahead. It is cheap, and
    /// the lane waits for it before it can claim or commit anything else.
    /// </summary>
    public bool IsLight => request.Finished is null && request.Release is null;
    private readonly long submittedAt = System.Diagnostics.Stopwatch.GetTimestamp();

    public LaneCycleWriterRequest(LaneCycleRequest request) => this.request = request;

    public override void Apply(PipelineWriteContext ctx) => Result = PipelineItemStore.ApplyLaneCycle(ctx, request);

    public override void ApplyFailure(PipelineWriteContext ctx, Exception exception) =>
        Result = PipelineItemStore.ApplyLaneCycle(ctx, PipelineItemStore.AsPersistenceFailure(request, exception));

    public override void Complete()
    {
      if (Result is { } result)
      {
        Result = result with { WriterLatency = System.Diagnostics.Stopwatch.GetElapsedTime(submittedAt) };
      }

      base.Complete();
    }
  }

  private sealed class EmitWriterRequest : WriterRequest<bool>
  {
    private readonly EmitRequest request;

    public EmitWriterRequest(EmitRequest request) => this.request = request;

    public override void Apply(PipelineWriteContext ctx) => Result = PipelineItemStore.EmitGenerated(ctx, request);
  }

  private sealed class FinishGeneratorWriterRequest : WriterRequest<bool>
  {
    private readonly FinishGeneratorRequest request;

    public FinishGeneratorWriterRequest(FinishGeneratorRequest request) => this.request = request;

    public override void Apply(PipelineWriteContext ctx)
    {
      PipelineItemStore.FinishGenerator(ctx, request);
      Result = true;
    }
  }

  private sealed class RenewLeasesWriterRequest : WriterRequest<bool>
  {
    private readonly IReadOnlyList<PipelineLeaseRenewal> renewals;

    public RenewLeasesWriterRequest(IReadOnlyList<PipelineLeaseRenewal> renewals) => this.renewals = renewals;

    public override void Apply(PipelineWriteContext ctx)
    {
      PipelineItemStore.RenewLeases(ctx, renewals);
      Result = true;
    }
  }

  private sealed class WarningsWriterRequest : WriterRequest<bool>
  {
    private readonly string jobId;
    private readonly string subtaskId;
    private readonly IReadOnlyList<PipelineResourceWarning> warnings;

    public WarningsWriterRequest(string jobId, string subtaskId, IReadOnlyList<PipelineResourceWarning> warnings)
    {
      this.jobId = jobId;
      this.subtaskId = subtaskId;
      this.warnings = warnings;
    }

    public override void Apply(PipelineWriteContext ctx)
    {
      PipelineItemStore.AddResourceWarnings(ctx, jobId, subtaskId, warnings);
      Result = true;
    }
  }
}
