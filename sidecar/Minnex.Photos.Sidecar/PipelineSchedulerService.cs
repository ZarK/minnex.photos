using System.Globalization;
using System.Collections.Concurrent;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

public sealed record PipelineSchedulerOptions(
    int SubtaskSlots,
    IReadOnlyDictionary<StageId, int>? StageCaps = null,
    TimeSpan? TickInterval = null,
    string? WorkerId = null,
    IReadOnlyDictionary<PipelineExecutionClass, TimeSpan>? LeaseDurations = null,
    TimeSpan? LeaseHeartbeatInterval = null,
    int ConvergenceBudget = 1,
    IReadOnlyDictionary<StageId, int>? ConvergenceTriggerThresholds = null,
    int CheckpointCompletedItemInterval = 10,
    TimeSpan? CheckpointInterval = null,
    int? LaneBudget = null)
{
  public static PipelineSchedulerOptions CreateDefault() => new(Math.Max(1, Environment.ProcessorCount))
  {
    ConvergenceBudget = PipelineParallelismProfileResolver.SweepBudget(Environment.ProcessorCount),
  };
}

public sealed record PipelineSchedulerTickResult(IReadOnlyList<PipelineSchedulerStartedSubtask> StartedSubtasks)
{
  public int StartedCount => StartedSubtasks.Count;
}

public sealed record PipelineSchedulerStartedSubtask(string JobId, string SubtaskId, StageId StageId);

public sealed record PipelineLeaseReclaimResult(int ReclaimedItemCount, int ReclaimedSubtaskCount);

public sealed record PipelineRestartRecoveryResult(
    int ScannedJobCount,
    int RecoveredJobCount,
    int ExpiredLeaseItemCount,
    int QueuedItemCount,
    int CheckpointRestoredItemCount,
    int DeferredActiveItemCount,
    int PreservedPausedJobCount);

public sealed record PipelineControlResult(string JobId, string? SubtaskId, string PreviousState, string CurrentState);

public sealed record PipelinePauseAllResult(IReadOnlyList<string> PausedJobIds, int Count);

public sealed record PipelineResumeAllResult(IReadOnlyList<string> ResumedJobIds, int Count);

/// <summary>An active governor slowdown or hold on a running job, for Activity.</summary>
public sealed record PipelineJobSlowdown(string Kind, string Text, string Since);

/// <summary>Result of changing a running import's speed.</summary>
public sealed record PipelineJobSpeedResult(string JobId, string PreviousProfile, string Profile, string Speed);

public sealed class PipelineSchedulerException : Exception
{
  public PipelineSchedulerException(PipelineErrorCode code, string rule, string message, Exception? innerException = null)
      : base(message, innerException)
  {
    Code = code;
    Rule = rule;
  }

  public PipelineErrorCode Code { get; }

  public string Rule { get; }
}

public sealed class PipelineSchedulerService : IAsyncDisposable
{
  private static readonly TimeSpan DefaultTickInterval = TimeSpan.FromMilliseconds(250);
  private static readonly TimeSpan DefaultLeaseHeartbeatInterval = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan DefaultCheckpointInterval = TimeSpan.FromSeconds(5);
  private static readonly IReadOnlyDictionary<PipelineExecutionClass, TimeSpan> DefaultLeaseDurations = new Dictionary<PipelineExecutionClass, TimeSpan>
  {
    [PipelineExecutionClass.StreamingItemWorker] = TimeSpan.FromSeconds(60),
    [PipelineExecutionClass.ConvergenceSweep] = TimeSpan.FromSeconds(300),
    [PipelineExecutionClass.ProviderBound] = TimeSpan.FromSeconds(120),
    [PipelineExecutionClass.ModelBoundBatch] = TimeSpan.FromSeconds(300),
  };

  private static readonly TimeSpan LeaseReclaimInterval = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan ShutdownLaneTimeout = TimeSpan.FromSeconds(10);

  private readonly object lifecycleLock = new();
  private readonly object tickLock = new();
  private readonly object manualTickLock = new();
  private readonly object engineLock = new();
  private readonly string databasePath;
  private readonly PipelineSchedulerOptions options;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly Action<Exception> loopErrorHandler;
  private readonly IStageExecutorRegistry? executorRegistry;
  private readonly IPipelineResourceGovernor? resourceGovernor;
  private readonly PipelineParallelismProfileResolver parallelismProfileResolver;
  private readonly ConcurrentDictionary<string, PipelineParallelismProfileDefinition> profileDefinitionsByName = new(StringComparer.OrdinalIgnoreCase);
  private readonly PipelineJobPlanCache jobPlans;
  private readonly string workerId;
  private readonly PipelineStoreSettings storeSettings;
  private readonly PipelineLaneBudget laneBudget;
  private readonly ConcurrentDictionary<string, PipelineSubtaskRunner> runners = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, SubtaskSlowdown> subtaskSlowdowns = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, byte> preparedJobs = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, byte> budgetedJobIds = new(StringComparer.Ordinal);
  private readonly List<PipelineSubtaskRunner> retiredRunners = new();
  private readonly SemaphoreSlim wakeSignal = new(0, 1);

  // The last governor verdict of each pending candidate, by subtask id; cleared when the subtask
  // starts or no candidate is pending. Guarded by tickLock.
  private readonly Dictionary<string, string> pendingVerdictKeys = new(StringComparer.Ordinal);

  // The turns of the steps, handed out one round per dispatch pass. Guarded by tickLock.
  private readonly PipelineTurnPlanner turnPlanner = new();

  // The running whole-library steps that hold a sweep turn: only they claim batches. Guarded by tickLock.
  private readonly HashSet<string> sweepTurns = new(StringComparer.Ordinal);

  // The running steps of follow-ups that work photo by photo and whose slot was taken back for a step of another job:
  // they claim no batch until a round gives them a slot again. Guarded by tickLock.
  private readonly HashSet<string> takenSlots = new(StringComparer.Ordinal);

  // Why each step of the unfinished jobs waits, as the last dispatch pass saw it (PipelineWaitReason).
  private volatile IReadOnlyDictionary<string, string> waitReasons = new Dictionary<string, string>(StringComparer.Ordinal);
  private int allPausedFlag;
  private PipelineEngineWriter writer;
  private PipelineEngineServices engineServices;
  private Timer? heartbeatTimer;
  private DateTimeOffset? lastLeaseReclaimAt;
  private long dispatchVersion;
  private CancellationTokenSource? loopCancellation;
  private Task? loopTask;

  public PipelineSchedulerService(
      string databasePath,
      PipelineSchedulerOptions? options = null,
      Func<DateTimeOffset>? utcNow = null,
      Action<Exception>? loopErrorHandler = null,
      IStageExecutorRegistry? executorRegistry = null,
      IPipelineResourceGovernor? resourceGovernor = null,
      Action<IReadOnlyCollection<string>>? onGoneItemsForgotten = null,
      PipelineParallelismProfileResolver? parallelismProfileResolver = null)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    this.databasePath = databasePath;
    this.options = NormalizeOptions(options ?? PipelineSchedulerOptions.CreateDefault());
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.loopErrorHandler = loopErrorHandler ?? (exception => Console.Error.WriteLine($"Pipeline scheduler tick failed: {exception}"));
    this.executorRegistry = executorRegistry;
    this.resourceGovernor = resourceGovernor;
    this.parallelismProfileResolver = parallelismProfileResolver ?? new PipelineParallelismProfileResolver();
    jobPlans = new PipelineJobPlanCache(
        stageId => executorRegistry?.FindExecutor(new StageId(stageId)) is IItemSourceExecutor,
        this.parallelismProfileResolver);
    workerId = this.options.WorkerId ?? $"scheduler-{Environment.MachineName}-{Environment.ProcessId}-{Guid.NewGuid():N}";
    storeSettings = new PipelineStoreSettings(
        workerId,
        LeaseDurationFor,
        this.options.CheckpointCompletedItemInterval,
        (this.options.CheckpointInterval ?? DefaultCheckpointInterval).TotalSeconds,
        ConvergenceTriggerThresholdFor,
        onGoneItemsForgotten);
    laneBudget = new PipelineLaneBudget(this.options.LaneBudget ?? PipelineLaneBudget.DefaultPermits);
    writer = CreateWriter();
    engineServices = CreateEngineServices();
  }

  public bool IsRunning
  {
    get
    {
      lock (lifecycleLock)
      {
        return loopTask is { IsCompleted: false };
      }
    }
  }

  public void Start()
  {
    lock (lifecycleLock)
    {
      if (loopTask is { IsCompleted: false })
      {
        return;
      }

      loopCancellation?.Dispose();
      try
      {
        RecoverAfterRestart();
      }
      catch (Exception ex)
      {
        loopErrorHandler(ex);
        throw;
      }

      loopCancellation = new CancellationTokenSource();
      lock (engineLock)
      {
        if (writer.IsClosed)
        {
          writer = CreateWriter();
        }

        engineServices = CreateEngineServices();
      }

      loopTask = Task.Run(async () =>
      {
        using var _ = PipelineSqlite.BeginBackgroundScope();
        await RunLoopAsync(loopCancellation.Token).ConfigureAwait(false);
      });
    }
  }

  /// <summary>
  /// Stops the dispatch loop, asks every runner to stop, waits up to ten seconds for their lanes
  /// and then closes the writer. Finished results are persisted; claimed-ahead items return to
  /// ready; running subtasks stay running so a later start resumes them.
  /// </summary>
  public async Task StopAsync()
  {
    CancellationTokenSource? cancellation;
    Task? task;
    lock (lifecycleLock)
    {
      cancellation = loopCancellation;
      task = loopTask;
    }

    if (cancellation is not null && task is not null)
    {
      await cancellation.CancelAsync();
      try
      {
        await task.ConfigureAwait(false);
      }
      catch (OperationCanceledException)
      {
        // Expected when StopAsync cancels the wait between dispatch passes.
      }
    }

    await Task.Run(ShutdownEngine).ConfigureAwait(false);
    if (cancellation is null)
    {
      return;
    }

    lock (lifecycleLock)
    {
      if (ReferenceEquals(loopCancellation, cancellation))
      {
        loopCancellation = null;
      }

      if (ReferenceEquals(loopTask, task))
      {
        loopTask = null;
      }
    }

    cancellation.Dispose();
  }

  public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

  /// <summary>
  /// Changes the speed (parallelism profile) of an active import job in place: persists the new profile and
  /// recomputed parallelism configuration to SQLite so it survives restarts, evicts the cached job plan,
  /// updates live runners without restarting them, and wakes dispatch.
  /// </summary>
  public PipelineJobSpeedResult SetJobSpeed(string jobId, string profile)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw new ArgumentException("Job ID must be non-empty.", nameof(jobId));
    }

    if (string.IsNullOrWhiteSpace(profile))
    {
      throw new ArgumentException("Parallelism profile must be non-empty.", nameof(profile));
    }

    var definition = parallelismProfileResolver.ResolveProfile(profile);
    var normalizedProfile = definition.Name;
    var speed = AddPhotosEndpoints.SpeedOf(normalizedProfile);
    string previousProfile;
    PipelineParallelismConfig updatedConfig;

    using (var connection = OpenConnection())
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = """
              SELECT type, state, profile, resolved_dag,
                     (SELECT source.type FROM jobs AS source WHERE source.id = jobs.source_job_id)
              FROM jobs
              WHERE id = $jobId;
              """;
      command.Parameters.AddWithValue("$jobId", jobId);
      string jobType;
      string state;
      string resolvedDagJson;
      string? sourceJobType;
      using (var reader = command.ExecuteReader())
      {
        if (!reader.Read())
        {
          throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "job_not_found", $"Job '{jobId}' was not found.");
        }

        jobType = reader.GetString(0);
        state = reader.GetString(1);
        previousProfile = reader.GetString(2);
        resolvedDagJson = reader.GetString(3);
        sourceJobType = reader.IsDBNull(4) ? null : reader.GetString(4);
      }

      var isImport = string.Equals(jobType, "import", StringComparison.Ordinal)
          || (string.Equals(jobType, "rerun", StringComparison.Ordinal) && string.Equals(sourceJobType, "import", StringComparison.Ordinal));
      if (!isImport)
      {
        throw new PipelineSchedulerException(PipelineErrorCode.InvalidStateTransition, "not_an_import_job", "Only an import job can change speed.");
      }

      if (PipelineJobStateValues.IsTerminal(state))
      {
        throw new PipelineSchedulerException(PipelineErrorCode.InvalidStateTransition, "invalid_state_transition", $"Cannot change speed of job in '{state}' state.");
      }

      var dagNodes = ReadDagNodesForSpeed(command, jobId, resolvedDagJson);
      updatedConfig = parallelismProfileResolver.ResolveForJob(normalizedProfile, overrides: null, dagNodes);
      var configJson = PipelineJobCreationService.SerializeParallelismConfig(updatedConfig);

      command.Parameters.Clear();
      command.CommandText = """
              UPDATE jobs
              SET profile = $profile,
                  parallelism_config = $parallelismConfig
              WHERE id = $jobId;
              """;
      command.Parameters.AddWithValue("$jobId", jobId);
      command.Parameters.AddWithValue("$profile", normalizedProfile);
      command.Parameters.AddWithValue("$parallelismConfig", configJson);
      command.ExecuteNonQuery();

      PipelineJobEventStore.InsertInfo(
          command,
          jobId,
          null,
          $"Import speed changed to {speed}.",
          new { previousProfile, profile = normalizedProfile, speed },
          FormatUtc(utcNow()));
      transaction.Commit();
    }

    var now = utcNow();
    lock (tickLock)
    {
      jobPlans.Evict(jobId);
      var highPriority = runners.Values.FirstOrDefault(runner => string.Equals(runner.JobId, jobId, StringComparison.Ordinal))?.Plan.HighPriority ?? false;
      ApplyJobPermitLimit(jobId, normalizedProfile, highPriority);
      if (PipelineResourceGovernor.SkipsMemoryPressure(normalizedProfile))
      {
        foreach (var entry in subtaskSlowdowns.ToArray())
        {
          if (string.Equals(entry.Value.JobId, jobId, StringComparison.Ordinal)
              && string.Equals(entry.Value.Kind, "memory_pressure", StringComparison.Ordinal))
          {
            subtaskSlowdowns.TryRemove(entry.Key, out _);
            pendingVerdictKeys.Remove(entry.Key);
          }
        }
      }

      foreach (var runner in runners.Values)
      {
        if (!string.Equals(runner.JobId, jobId, StringComparison.Ordinal))
        {
          continue;
        }

        var nextWorkers = updatedConfig.StageOverrides is not null
            && updatedConfig.StageOverrides.TryGetValue(runner.Stage.StageId, out var stageOverride)
            && stageOverride.ItemWorkers is { } overrideWorkers
                ? Math.Max(1, overrideWorkers)
                : definition.ItemWorkersByExecutionClass.TryGetValue(runner.Stage.ExecutionClass, out var profileWorkers)
                    ? Math.Max(1, profileWorkers)
                    : 1;
        runner.SetSpeed(normalizedProfile, nextWorkers);
        if (runner.Kind == RunnerKind.Items)
        {
          var lanes = EvaluateLanes(runner, now);
          runner.SetAllowedLanes(lanes);
          runner.EnsureLanes();
          if (lanes > 0)
          {
            runner.Signal(lanes);
          }
        }
      }
    }

    Wake();
    return new PipelineJobSpeedResult(jobId, previousProfile, normalizedProfile, speed);
  }

  /// <summary>
  /// The active governor slowdown or pause affecting <paramref name="jobId"/>, or null when the job runs at its
  /// configured speed. Highest-severity condition wins when multiple subtasks report different reasons.
  /// </summary>
  public PipelineJobSlowdown? ActiveSlowdown(string jobId)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      return null;
    }

    SubtaskSlowdown? selected = null;
    foreach (var entry in subtaskSlowdowns.Values)
    {
      if (!string.Equals(entry.JobId, jobId, StringComparison.Ordinal))
      {
        continue;
      }

      if (selected is null
          || SlowdownRank(entry.Kind) < SlowdownRank(selected.Kind)
          || (SlowdownRank(entry.Kind) == SlowdownRank(selected.Kind) && string.CompareOrdinal(entry.Since, selected.Since) < 0))
      {
        selected = entry;
      }
    }

    return selected is null ? null : new PipelineJobSlowdown(selected.Kind, selected.Text, selected.Since);
  }

  private static IReadOnlyList<PipelineDagNode> ReadDagNodesForSpeed(SqliteCommand command, string jobId, string resolvedDagJson)
  {
    var executionClassesByStage = new Dictionary<string, PipelineExecutionClass>(StringComparer.Ordinal);
    command.Parameters.Clear();
    command.CommandText = "SELECT stage_id, execution_class FROM job_subtasks WHERE job_id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        executionClassesByStage[reader.GetString(0)] = PipelineStateSerialization.DeserializeExecutionClass(reader.GetString(1));
      }
    }

    try
    {
      using var document = JsonDocument.Parse(resolvedDagJson);
      if (document.RootElement.ValueKind != JsonValueKind.Object
          || !document.RootElement.TryGetProperty("nodes", out var nodesElement)
          || nodesElement.ValueKind != JsonValueKind.Array)
      {
        throw new JsonException("Resolved DAG must include a 'nodes' array.");
      }

      var nodes = new List<PipelineDagNode>();
      foreach (var node in nodesElement.EnumerateArray())
      {
        if (node.ValueKind != JsonValueKind.Object
            || !node.TryGetProperty("stageId", out var stageIdProp)
            || stageIdProp.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(stageIdProp.GetString()))
        {
          throw new JsonException("Resolved DAG node is missing required string property 'stageId'.");
        }

        var stageIdText = stageIdProp.GetString()!;
        if (!StageId.IsValid(stageIdText))
        {
          throw new JsonException($"Resolved DAG node has invalid stageId '{stageIdText}'.");
        }

        var displayName = node.TryGetProperty("displayName", out var displayProp) && displayProp.ValueKind == JsonValueKind.String
            ? displayProp.GetString() ?? stageIdText
            : stageIdText;
        var category = node.TryGetProperty("category", out var categoryProp) && categoryProp.ValueKind == JsonValueKind.String
            ? JsonSerializer.Deserialize<StageCategory>(categoryProp.GetRawText())
            : StageCategory.Core;
        var executionClass = node.TryGetProperty("executionClass", out var execProp) && execProp.ValueKind == JsonValueKind.String
            ? PipelineStateSerialization.DeserializeExecutionClass(execProp.GetString()!)
            : executionClassesByStage.TryGetValue(stageIdText, out var subtaskClass)
                ? subtaskClass
                : PipelineExecutionClass.StreamingItemWorker;
        var tier = node.TryGetProperty("tier", out var tierProp) && tierProp.ValueKind == JsonValueKind.Number && tierProp.TryGetInt32(out var tierVal) ? tierVal : 0;
        var priority = node.TryGetProperty("priority", out var prioProp) && prioProp.ValueKind == JsonValueKind.Number && prioProp.TryGetInt32(out var prioVal) ? prioVal : 0;
        nodes.Add(new PipelineDagNode(new StageId(stageIdText), displayName, category, executionClass, tier, priority));
      }

      return nodes;
    }
    catch (JsonException ex)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_resolved_dag", "Scheduler could not read a persisted resolved DAG.", ex);
    }
  }

  /// <summary>
  /// Pauses a job: running subtasks without claimed or active items pause at once, the others
  /// keep a pause request until their lanes drain. The job's runners stop after the commit.
  /// </summary>
  public PipelineControlResult PauseJob(string jobId)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw new ArgumentException("Job ID must be non-empty.", nameof(jobId));
    }

    var result = RunControlTransaction((command, ctx) =>
    {
      var previousState = ReadRequiredJobState(command, jobId);
      RequireJobTransition(previousState, "pause", "pending", "running");
      RequestJobControl(command, jobId, previousState, control: "pause", requestedAt: ctx.Now);
      RequestSubtaskControl(command, jobId, subtaskId: null, control: "pause", requestedAt: ctx.Now);
      PipelineJobEventStore.InsertInfo(command, jobId, null, "Job pause was requested.", new
      {
        action = "pause",
        previousState,
      }, ctx.Now);
      UpdateJobState(command, jobId, previousState, "paused", ctx.Now, completedAt: null);
      foreach (var subtaskId in ReadSubtaskIds(command, jobId, "state = 'running' AND active_items + queued_items = 0"))
      {
        PipelineItemStore.FinishControlledSubtask(ctx, subtaskId, "paused");
      }

      return new PipelineControlResult(jobId, null, previousState, "paused");
    });
    NotifyControl(jobId, null);
    return result;
  }

  /// <summary>True while Pause all is holding background derivation dispatch until work is resumed.</summary>
  public bool IsAllPaused => Volatile.Read(ref allPausedFlag) != 0;

  /// <summary>Raised when <see cref="IsAllPaused"/> changes so background dispatchers can hold or resume.</summary>
  public event Action? AllPausedChanged;

  /// <summary>Releases the Pause all dispatch hold when active.</summary>
  public void ClearAllPaused()
  {
    if (Interlocked.Exchange(ref allPausedFlag, 0) != 0)
    {
      AllPausedChanged?.Invoke();
    }
  }

  /// <summary>
  /// Pauses every pending and running job in one bounded control transaction and signals active
  /// stage cancellation tokens so workers drain promptly.
  /// </summary>
  public PipelinePauseAllResult PauseAllJobs(string reason = "pause-all")
  {
    var isShutdown = string.Equals(reason, "shutdown", StringComparison.Ordinal);
    if (!isShutdown)
    {
      Interlocked.Exchange(ref allPausedFlag, 1);
    }

    var pausedJobIds = new List<string>();
    using (var connection = OpenConnection())
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var ctx = new PipelineWriteContext(connection, transaction, jobPlans, storeSettings, utcNow()))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      var targets = new List<(string JobId, string PreviousState)>();
      command.CommandText = """
          SELECT id, state
          FROM jobs
          WHERE state IN ('pending', 'running')
          ORDER BY created_at ASC, id ASC;
          """;
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          targets.Add((reader.GetString(0), reader.GetString(1)));
        }
      }

      foreach (var (jobId, previousState) in targets)
      {
        RequestJobControl(command, jobId, previousState, control: "pause", requestedAt: ctx.Now);
        RequestSubtaskControl(command, jobId, subtaskId: null, control: "pause", requestedAt: ctx.Now);
        PipelineJobEventStore.InsertInfo(command, jobId, null, "Job pause was requested.", new
        {
          action = "pause",
          previousState,
          scope = reason,
        }, ctx.Now);
        UpdateJobState(command, jobId, previousState, "paused", ctx.Now, completedAt: null);
        foreach (var subtaskId in ReadSubtaskIds(command, jobId, "state = 'running' AND active_items + queued_items = 0"))
        {
          PipelineItemStore.FinishControlledSubtask(ctx, subtaskId, "paused");
        }

        pausedJobIds.Add(jobId);
      }

      ctx.FlushRequest();
      transaction.Commit();
      PublishControlChanges(ctx);
    }

    if (pausedJobIds.Count > 0)
    {
      var pausedSet = new HashSet<string>(pausedJobIds, StringComparer.Ordinal);
      foreach (var runner in runners.Values)
      {
        if (pausedSet.Contains(runner.JobId))
        {
          RetireRunner(runner);
        }
      }

      Wake();
    }

    if (!isShutdown)
    {
      AllPausedChanged?.Invoke();
    }

    return new PipelinePauseAllResult(pausedJobIds, pausedJobIds.Count);
  }

  /// <summary>
  /// Resumes every job paused by a job-level pause in one bounded control transaction and releases
  /// the Pause all dispatch hold so held derivations can dispatch again.
  /// </summary>
  public PipelineResumeAllResult ResumeAllJobs()
  {
    Interlocked.Exchange(ref allPausedFlag, 0);

    var resumedJobIds = new List<string>();
    using (var connection = OpenConnection())
    using (var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var ctx = new PipelineWriteContext(connection, transaction, jobPlans, storeSettings, utcNow()))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      var targets = new List<string>();
      command.CommandText = """
          SELECT id
          FROM jobs
          WHERE state = 'paused' AND control_requested = 'pause'
          ORDER BY created_at ASC, id ASC;
          """;
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          targets.Add(reader.GetString(0));
        }
      }

      foreach (var jobId in targets)
      {
        var resumedState = JobHasStarted(command, jobId) ? "running" : "pending";
        PipelineJobEventStore.InsertInfo(command, jobId, null, "Job resume was requested.", new
        {
          action = "resume",
          previousState = "paused",
          scope = "resume-all",
        }, ctx.Now);
        ResumePausedSubtasks(command, jobId, ctx.Now, requiredControl: "pause");
        ClearSubtaskControl(command, jobId, subtaskId: null, requiredControl: "pause");
        PipelineItemStore.ReopenWithoutModel(command, ctx.Plan(jobId));
        UpdateJobState(command, jobId, "paused", resumedState, ctx.Now, completedAt: null, clearControl: true);
        resumedJobIds.Add(jobId);
      }

      ctx.FlushRequest();
      transaction.Commit();
      PublishControlChanges(ctx);
    }

    Wake();
    AllPausedChanged?.Invoke();
    return new PipelineResumeAllResult(resumedJobIds, resumedJobIds.Count);
  }

  /// <summary>
  /// Pauses all active jobs and signals every live runner to stop before application shutdown drains
  /// workers and folds the SQLite WAL.
  /// </summary>
  public PipelinePauseAllResult PauseAllForShutdown()
  {
    var result = PauseAllJobs("shutdown");
    foreach (var runner in runners.Values)
    {
      RetireRunner(runner);
    }

    return result;
  }

  /// <summary>
  /// Resumes a job paused by a job-level pause. Item rows are the checkpoint: the dispatcher
  /// creates fresh runners that claim the ready rows, and a generator walks its sources again.
  /// </summary>
  public PipelineControlResult ResumeJob(string jobId)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw new ArgumentException("Job ID must be non-empty.", nameof(jobId));
    }

    var hasOtherPausedJobs = false;
    var result = RunControlTransaction((command, ctx) =>
    {
      var previousState = ReadRequiredJobState(command, jobId);
      RequireJobTransition(previousState, "resume", "paused");
      RequireJobControl(command, jobId, "pause", "resume");
      var resumedState = JobHasStarted(command, jobId) ? "running" : "pending";
      PipelineJobEventStore.InsertInfo(command, jobId, null, "Job resume was requested.", new
      {
        action = "resume",
        previousState,
      }, ctx.Now);
      ResumePausedSubtasks(command, jobId, ctx.Now, requiredControl: "pause");
      ClearSubtaskControl(command, jobId, subtaskId: null, requiredControl: "pause");
      PipelineItemStore.ReopenWithoutModel(command, ctx.Plan(jobId));
      UpdateJobState(command, jobId, previousState, resumedState, ctx.Now, completedAt: null, clearControl: true);
      hasOtherPausedJobs = HasAnyPausedJobs(command);
      return new PipelineControlResult(jobId, null, previousState, resumedState);
    });
    Wake();
    if (!hasOtherPausedJobs)
    {
      ClearAllPaused();
    }

    return result;
  }

  /// <summary>
  /// Cancels a job: pending subtasks are skipped, idle and paused subtasks are cancelled at once,
  /// and draining subtasks keep a cancel request until their executing items finish. A running
  /// subtask is counted again first when its counters hold rows that are not there, so a cancel never
  /// waits for items no lane runs. The job's runners stop after the commit.
  /// </summary>
  public PipelineControlResult CancelJob(string jobId)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw new ArgumentException("Job ID must be non-empty.", nameof(jobId));
    }

    var hasOtherPausedJobs = false;
    var result = RunControlTransaction((command, ctx) =>
    {
      var previousState = ReadRequiredJobState(command, jobId);
      RequireJobTransition(previousState, "cancel", "pending", "running", "paused", "resuming", "cancelling");
      foreach (var subtaskId in ReadSubtaskIds(command, jobId, "state = 'running'"))
      {
        PipelineItemStore.RecountIfOpenDrifted(command, subtaskId);
      }

      RequestJobControl(command, jobId, previousState, control: "cancel", requestedAt: ctx.Now);
      RequestSubtaskControl(command, jobId, subtaskId: null, control: "cancel", requestedAt: ctx.Now);
      PipelineJobEventStore.InsertInfo(command, jobId, null, "Job cancel was requested.", new
      {
        action = "cancel",
        previousState,
      }, ctx.Now);
      UpdateJobState(command, jobId, previousState, "cancelling", ctx.Now, completedAt: null);
      foreach (var subtaskId in ReadSubtaskIds(command, jobId, "state = 'pending'"))
      {
        PipelineItemStore.FinishControlledSubtask(ctx, subtaskId, "skipped");
      }

      foreach (var subtaskId in ReadSubtaskIds(command, jobId, "state = 'paused' OR (state = 'running' AND active_items + queued_items = 0)"))
      {
        PipelineItemStore.FinishControlledSubtask(ctx, subtaskId, "cancelled");
      }

      PipelineItemStore.ApplyDerivedJobState(ctx, jobId);
      hasOtherPausedJobs = HasAnyPausedJobs(command);
      return new PipelineControlResult(jobId, null, previousState, "cancelling");
    });
    NotifyControl(jobId, null);
    if (!hasOtherPausedJobs)
    {
      ClearAllPaused();
    }

    return result;
  }

  /// <summary>
  /// Pauses one subtask: at once when no item is claimed or active, otherwise after its lanes
  /// drain. Its runner stops after the commit.
  /// </summary>
  public PipelineControlResult PauseSubtask(string jobId, string subtaskId)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw new ArgumentException("Job ID must be non-empty.", nameof(jobId));
    }

    if (string.IsNullOrWhiteSpace(subtaskId))
    {
      throw new ArgumentException("Subtask ID must be non-empty.", nameof(subtaskId));
    }

    var result = RunControlTransaction((command, ctx) =>
    {
      var previousState = ReadRequiredSubtaskState(command, jobId, subtaskId);
      RequireSubtaskTransition(previousState, "pause", "pending", "running");
      PipelineJobEventStore.InsertInfo(command, jobId, subtaskId, "Subtask pause was requested.", new
      {
        action = "pause",
        previousState,
      }, ctx.Now);
      if (previousState == "running" && !SubtaskIsDrained(command, subtaskId))
      {
        RequestSubtaskControl(command, jobId, subtaskId, "pause", ctx.Now);
        return new PipelineControlResult(jobId, subtaskId, previousState, previousState);
      }

      PipelineItemStore.FinishControlledSubtask(ctx, subtaskId, "paused");
      return new PipelineControlResult(jobId, subtaskId, previousState, "paused");
    });
    NotifyControl(jobId, subtaskId);
    return result;
  }

  public PipelineControlResult ResumeSubtask(string jobId, string subtaskId)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw new ArgumentException("Job ID must be non-empty.", nameof(jobId));
    }

    if (string.IsNullOrWhiteSpace(subtaskId))
    {
      throw new ArgumentException("Subtask ID must be non-empty.", nameof(subtaskId));
    }

    var result = RunControlTransaction((command, ctx) =>
    {
      var previousState = ReadRequiredSubtaskState(command, jobId, subtaskId);
      RequireSubtaskTransition(previousState, "resume", "paused");
      RequireJobControlAbsent(command, jobId, disallowedControl: "pause", action: "resume");
      var resumedState = SubtaskHasStarted(command, subtaskId) ? "running" : "pending";
      ClearSubtaskControl(command, jobId, subtaskId, requiredControl: null);
      PipelineJobEventStore.InsertInfo(command, jobId, subtaskId, "Subtask resume was requested.", new
      {
        action = "resume",
        previousState,
      }, ctx.Now);
      PipelineItemStore.UpdateSubtaskState(command, jobId, subtaskId, previousState, resumedState, ctx.Now, completedAt: null);
      PipelineItemStore.ApplyDerivedJobState(ctx, jobId);
      return new PipelineControlResult(jobId, subtaskId, previousState, resumedState);
    });
    Wake();
    return result;
  }

  /// <summary>
  /// Cancels one subtask: at once when no item is claimed or active, otherwise after its executing
  /// items finish. Downstream subtasks finish the items they already received; empty pending
  /// downstream subtasks are skipped by the completion cascade. Its runner stops after the commit.
  /// </summary>
  public PipelineControlResult CancelSubtask(string jobId, string subtaskId)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw new ArgumentException("Job ID must be non-empty.", nameof(jobId));
    }

    if (string.IsNullOrWhiteSpace(subtaskId))
    {
      throw new ArgumentException("Subtask ID must be non-empty.", nameof(subtaskId));
    }

    var result = RunControlTransaction((command, ctx) =>
    {
      var previousState = ReadRequiredSubtaskState(command, jobId, subtaskId);
      RequireSubtaskTransition(previousState, "cancel", "pending", "running", "paused");
      PipelineJobEventStore.InsertInfo(command, jobId, subtaskId, "Subtask cancel was requested.", new
      {
        action = "cancel",
        previousState,
      }, ctx.Now);
      if (previousState == "running" && !SubtaskIsDrained(command, subtaskId))
      {
        RequestSubtaskControl(command, jobId, subtaskId, "cancel", ctx.Now);
        return new PipelineControlResult(jobId, subtaskId, previousState, previousState);
      }

      PipelineItemStore.FinishControlledSubtask(ctx, subtaskId, "cancelled");
      return new PipelineControlResult(jobId, subtaskId, previousState, "cancelled");
    });
    NotifyControl(jobId, subtaskId);
    return result;
  }

  /// <summary>
  /// Runs one control action in a write transaction and publishes what it changed after COMMIT.
  /// The caller then stops the affected runners or wakes the dispatcher.
  /// </summary>
  private PipelineControlResult RunControlTransaction(Func<SqliteCommand, PipelineWriteContext, PipelineControlResult> apply)
  {
    using var connection = OpenConnection();
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var ctx = new PipelineWriteContext(connection, transaction, jobPlans, storeSettings, utcNow());
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var result = apply(command, ctx);
    ctx.FlushRequest();
    transaction.Commit();
    PublishControlChanges(ctx);
    return result;
  }

  private static bool HasAnyPausedJobs(SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT EXISTS(SELECT 1 FROM jobs WHERE state = 'paused' LIMIT 1);";
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
  }

  private static string ReadRequiredJobState(SqliteCommand command, string jobId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT state FROM jobs WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    var state = Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    if (string.IsNullOrWhiteSpace(state))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "job_not_found", $"Job '{jobId}' was not found.");
    }

    return state;
  }

  private static string ReadRequiredSubtaskState(SqliteCommand command, string jobId, string subtaskId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT state FROM job_subtasks WHERE id = $subtaskId AND job_id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    var state = Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    if (string.IsNullOrWhiteSpace(state))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "subtask_not_found", $"Subtask '{subtaskId}' was not found for job '{jobId}'.");
    }

    return state;
  }

  private static bool JobHasStarted(SqliteCommand command, string jobId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT started_at IS NOT NULL FROM jobs WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
  }

  private static bool SubtaskHasStarted(SqliteCommand command, string subtaskId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT started_at IS NOT NULL FROM job_subtasks WHERE id = $subtaskId;";
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
  }

  /// <summary>
  /// No item of the subtask is claimed or active. A claimed item may already execute on a lane
  /// whose activation has not committed, so only a drained subtask finalizes at once.
  /// </summary>
  private static bool SubtaskIsDrained(SqliteCommand command, string subtaskId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT active_items + queued_items = 0 FROM job_subtasks WHERE id = $subtaskId;";
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
  }

  private static void RequireJobControl(SqliteCommand command, string jobId, string expectedControl, string action)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT control_requested FROM jobs WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    var control = Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    if (!string.Equals(control, expectedControl, StringComparison.Ordinal))
    {
      throw InvalidTransition("job", string.IsNullOrWhiteSpace(control) ? "no_control_request" : control, action);
    }
  }

  private static void RequireJobControlAbsent(SqliteCommand command, string jobId, string disallowedControl, string action)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT control_requested FROM jobs WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    var control = Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    if (string.Equals(control, disallowedControl, StringComparison.Ordinal))
    {
      throw InvalidTransition("job", disallowedControl, action);
    }
  }

  private static void RequestJobControl(SqliteCommand command, string jobId, string oldState, string control, string requestedAt)
  {
    command.Parameters.Clear();
    command.CommandText = """
            UPDATE jobs
            SET control_requested = $control,
                control_requested_at = $requestedAt
            WHERE id = $jobId
              AND state = $oldState;
            """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$oldState", oldState);
    command.Parameters.AddWithValue("$control", control);
    command.Parameters.AddWithValue("$requestedAt", requestedAt);
    RequireSingleRowUpdated(command.ExecuteNonQuery(), "job", oldState, control);
  }

  /// <summary>
  /// Records a control request on the job's pending and running subtasks, or on one subtask. A
  /// cancel request replaces a pause request that is still draining.
  /// </summary>
  private static void RequestSubtaskControl(SqliteCommand command, string jobId, string? subtaskId, string control, string requestedAt)
  {
    command.Parameters.Clear();
    command.CommandText = subtaskId is null
        ? """
                UPDATE job_subtasks
                SET control_requested = $control,
                    control_requested_at = $requestedAt
                WHERE job_id = $jobId
                  AND state IN ('pending', 'running')
                  AND (control_requested IS NULL OR ($control = 'cancel' AND control_requested = 'pause'));
                """
        : """
                UPDATE job_subtasks
                SET control_requested = $control,
                    control_requested_at = $requestedAt
                WHERE job_id = $jobId
                  AND id = $subtaskId
                  AND state IN ('pending', 'running', 'paused')
                  AND (control_requested IS NULL OR ($control = 'cancel' AND control_requested = 'pause'));
                """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$subtaskId", subtaskId is null ? DBNull.Value : subtaskId);
    command.Parameters.AddWithValue("$control", control);
    command.Parameters.AddWithValue("$requestedAt", requestedAt);
    var affectedRows = command.ExecuteNonQuery();
    if (subtaskId is not null && affectedRows != 1)
    {
      throw InvalidTransition("subtask", "changed", control);
    }
  }

  private static void ClearSubtaskControl(SqliteCommand command, string jobId, string? subtaskId, string? requiredControl)
  {
    command.Parameters.Clear();
    command.CommandText = subtaskId is null
        ? "UPDATE job_subtasks SET control_requested = NULL, control_requested_at = NULL WHERE job_id = $jobId AND ($requiredControl IS NULL OR control_requested = $requiredControl);"
        : "UPDATE job_subtasks SET control_requested = NULL, control_requested_at = NULL WHERE job_id = $jobId AND id = $subtaskId AND ($requiredControl IS NULL OR control_requested = $requiredControl);";
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$subtaskId", subtaskId is null ? DBNull.Value : subtaskId);
    command.Parameters.AddWithValue("$requiredControl", requiredControl is null ? DBNull.Value : requiredControl);
    command.ExecuteNonQuery();
  }

  private static void RequireJobTransition(string currentState, string action, params string[] allowedStates)
  {
    if (!allowedStates.Contains(currentState, StringComparer.Ordinal))
    {
      throw InvalidTransition("job", currentState, action);
    }
  }

  private static void RequireSubtaskTransition(string currentState, string action, params string[] allowedStates)
  {
    if (!allowedStates.Contains(currentState, StringComparer.Ordinal))
    {
      throw InvalidTransition("subtask", currentState, action);
    }
  }

  private static PipelineSchedulerException InvalidTransition(string entity, string currentState, string action) =>
      new(PipelineErrorCode.InvalidStateTransition, "invalid_state_transition", $"Cannot {action} {entity} in '{currentState}' state.");

  private static void UpdateJobState(SqliteCommand command, string jobId, string oldState, string newState, string changedAt, string? completedAt, bool clearControl = false)
  {
    if (oldState == newState && !clearControl)
    {
      return;
    }

    command.Parameters.Clear();
    command.CommandText = """
            UPDATE jobs
            SET state = $newState,
                completed_at = COALESCE($completedAt, completed_at),
                control_requested = CASE WHEN $clearControl = 1 THEN NULL ELSE control_requested END,
                control_requested_at = CASE WHEN $clearControl = 1 THEN NULL ELSE control_requested_at END
            WHERE id = $jobId
              AND state = $oldState;
            """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$oldState", oldState);
    command.Parameters.AddWithValue("$newState", newState);
    command.Parameters.AddWithValue("$completedAt", completedAt is null ? DBNull.Value : completedAt);
    command.Parameters.AddWithValue("$clearControl", clearControl ? 1 : 0);
    RequireSingleRowUpdated(command.ExecuteNonQuery(), "job", oldState, newState);
    if (oldState != newState)
    {
      PipelineJobEventStore.InsertStateChange(command, jobId, null, "job", oldState, newState, changedAt);
    }
  }

  private static void RequireSingleRowUpdated(int affectedRows, string entity, string oldState, string newState)
  {
    if (affectedRows != 1)
    {
      throw InvalidTransition(entity, oldState, newState);
    }
  }

  private static void ResumePausedSubtasks(SqliteCommand command, string jobId, string changedAt, string? requiredControl)
  {
    foreach (var subtaskId in ReadSubtaskIds(command, jobId, "state = 'paused' AND ($requiredControl IS NULL OR control_requested = $requiredControl)", requiredControl))
    {
      var resumedState = SubtaskHasStarted(command, subtaskId) ? "running" : "pending";
      PipelineItemStore.UpdateSubtaskState(command, jobId, subtaskId, "paused", resumedState, changedAt, completedAt: null);
    }
  }

  /// <summary>The job's subtasks that match <paramref name="predicate"/>, in creation order.</summary>
  private static IReadOnlyList<string> ReadSubtaskIds(SqliteCommand command, string jobId, string predicate, string? requiredControl = null)
  {
    command.Parameters.Clear();
    command.CommandText = $"SELECT id FROM job_subtasks WHERE job_id = $jobId AND ({predicate}) ORDER BY created_at, id;";
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$requiredControl", requiredControl is null ? DBNull.Value : requiredControl);
    var subtaskIds = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      subtaskIds.Add(reader.GetString(0));
    }

    return subtaskIds;
  }

  public bool RenewItemLease(string itemId, string leasedBy, string leasedAt, PipelineExecutionClass executionClass)
  {
    if (string.IsNullOrWhiteSpace(itemId))
    {
      throw new ArgumentException("Item ID must be non-empty.", nameof(itemId));
    }

    if (string.IsNullOrWhiteSpace(leasedBy))
    {
      throw new ArgumentException("Lease owner must be non-empty.", nameof(leasedBy));
    }

    if (string.IsNullOrWhiteSpace(leasedAt))
    {
      throw new ArgumentException("Lease timestamp must be non-empty.", nameof(leasedAt));
    }

    var now = utcNow();
    var renewedAt = FormatUtc(now);
    var leaseExpiresAt = FormatUtc(now.Add(LeaseDurationFor(executionClass)));
    using var connection = OpenConnection();
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
            UPDATE job_subtask_items
            SET lease_expires_at = $leaseExpiresAt
            WHERE id = $itemId
              AND state = 'active'
              AND leased_by = $leasedBy
              AND leased_at = $leasedAt
              AND lease_expires_at > $renewedAt
              AND EXISTS (
                  SELECT 1
                  FROM job_subtasks
                  INNER JOIN jobs ON jobs.id = job_subtasks.job_id
                  WHERE job_subtasks.id = job_subtask_items.subtask_id
                    AND jobs.state <> 'cancelling'
                    AND COALESCE(job_subtasks.control_requested, '') <> 'cancel'
              );
            """;
    command.Parameters.AddWithValue("$itemId", itemId);
    command.Parameters.AddWithValue("$leasedBy", leasedBy);
    command.Parameters.AddWithValue("$leasedAt", leasedAt);
    command.Parameters.AddWithValue("$renewedAt", renewedAt);
    command.Parameters.AddWithValue("$leaseExpiresAt", leaseExpiresAt);
    var updated = command.ExecuteNonQuery();
    transaction.Commit();
    return updated == 1;
  }

  public PipelineLeaseReclaimResult ReclaimExpiredLeases()
  {
    lock (tickLock)
    {
      using var connection = OpenConnection();
      using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
      using var transaction = connection.BeginTransaction(deferred: false);
      using var ctx = new PipelineWriteContext(connection, transaction, jobPlans, storeSettings, utcNow());
      var reclaimed = PipelineItemStore.ReclaimExpiredLeases(ctx);
      ctx.FlushRequest();
      ctx.CompleteTouchedSubtasks();
      PipelineItemStore.FinishDrained(ctx);
      transaction.Commit();
      PublishControlChanges(ctx);
      return new PipelineLeaseReclaimResult(reclaimed.Values.Sum(), reclaimed.Count);
    }
  }

  private const string RecoverableSubtasksSql = """
      SELECT job_subtasks.id
      FROM job_subtasks
      INNER JOIN jobs ON jobs.id = job_subtasks.job_id
      WHERE jobs.state IN ('running', 'paused', 'cancelling')
      """;

  private const string LeaseRecoverableSubtasksSql = $"""
      {RecoverableSubtasksSql}
        AND (jobs.state = 'paused' OR job_subtasks.state <> 'paused')
      """;

  private const string ReleaseQueuedRecoveryItemsSql = $"""
      UPDATE job_subtask_items
      SET state = 'ready', leased_at = NULL, leased_by = NULL, lease_expires_at = NULL, started_at = NULL
      WHERE state = 'queued'
        AND subtask_id IN ({RecoverableSubtasksSql})
      RETURNING job_id, subtask_id;
      """;

  private const string ReleaseExpiredRecoveryLeasesSql = $"""
      UPDATE job_subtask_items
      SET state = 'ready', leased_at = NULL, leased_by = NULL, lease_expires_at = NULL, started_at = NULL
      WHERE state = 'active'
        AND lease_expires_at IS NOT NULL
        AND lease_expires_at <= $now
        AND subtask_id IN ({LeaseRecoverableSubtasksSql})
      RETURNING job_id, subtask_id;
      """;

  private const string CountDeferredRecoveryLeasesSql = $"""
      SELECT job_id, COUNT(*)
      FROM job_subtask_items
      WHERE state = 'active'
        AND (lease_expires_at IS NULL OR lease_expires_at > $now)
        AND subtask_id IN ({LeaseRecoverableSubtasksSql})
      GROUP BY job_id;
      """;

  /// <summary>
  /// Restart recovery, run by <see cref="Start"/>. First the unfinished subtasks whose counters of
  /// ready, claimed and active items drifted from their rows are counted again (rows taken out
  /// without a transition, as an undone import takes out the rows of its photos). Items claimed
  /// ahead and active items whose lease expired return to ready in running, paused and cancelling
  /// jobs (active items under a paused subtask of a running job stay); the subtask counters change
  /// by the same deltas. Unexpired active leases of a previous process are left to expire and be
  /// reclaimed. Subtasks whose pause, cancel or work drained are finalized, a job-level pause keeps
  /// its subtasks paused, and each recovered job gets one info event. Item rows are the checkpoint;
  /// nothing is restored from last_checkpoint, so
  /// <see cref="PipelineRestartRecoveryResult.CheckpointRestoredItemCount"/> is always zero. A job
  /// whose creation did not finish fails.
  /// </summary>
  public PipelineRestartRecoveryResult RecoverAfterRestart()
  {
    lock (tickLock)
    {
      using var connection = OpenConnection();
      using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
      using var transaction = connection.BeginTransaction(deferred: false);
      using var ctx = new PipelineWriteContext(connection, transaction, jobPlans, storeSettings, utcNow());
      using var command = connection.CreateCommand();
      command.Transaction = transaction;

      // A job still being created was interrupted while its seed rows were written; it cannot run.
      PipelineJobCreationService.FailUnfinishedCreations(command, jobId: null, ctx.Now);
      var recounted = new Dictionary<string, int>(StringComparer.Ordinal);
      foreach (var (jobId, subtaskId, _) in PipelineItemStore.SubtasksOfUnfinishedJobs(command).Where(subtask => !PipelineItemStore.IsTerminalSubtaskState(subtask.State)))
      {
        if (PipelineItemStore.RecountIfOpenDrifted(command, subtaskId))
        {
          recounted[jobId] = recounted.GetValueOrDefault(jobId) + 1;
        }
      }

      var jobs = ReadRecoverableJobs(command);
      if (jobs.Length == 0)
      {
        transaction.Commit();
        return new PipelineRestartRecoveryResult(0, 0, 0, 0, 0, 0, 0);
      }

      // A photo a model stage ended without its model is taken up again: the model may be there now.
      foreach (var job in jobs.Where(job => job.State is "running" or "paused"))
      {
        if (PipelineItemStore.ReopenWithoutModel(command, ctx.Plan(job.JobId)) is var reopened and > 0)
        {
          PipelineJobEventStore.InsertInfo(command, job.JobId, null, "Photos read without their model are read again.", new { reopened }, ctx.Now);
        }
      }

      var recoveryByJob = jobs.ToDictionary(job => job.JobId, job => new RestartRecoveryJobStats(job.JobId, job.State) { RecountedSubtaskCount = recounted.GetValueOrDefault(job.JobId) }, StringComparer.Ordinal);
      foreach (var ((jobId, subtaskId), count) in ReleaseRecoveryItems(command, ReleaseQueuedRecoveryItemsSql, ctx.Now))
      {
        var delta = ctx.Delta(subtaskId);
        delta.Queued -= count;
        delta.Ready += count;
        recoveryByJob[jobId].QueuedItemCount += count;
      }

      foreach (var ((jobId, subtaskId), count) in ReleaseRecoveryItems(command, ReleaseExpiredRecoveryLeasesSql, ctx.Now))
      {
        var delta = ctx.Delta(subtaskId);
        delta.Active -= count;
        delta.Ready += count;
        recoveryByJob[jobId].ExpiredLeaseItemCount += count;
      }

      ctx.FlushRequest();
      CountDeferredRecoveryLeases(command, recoveryByJob, ctx.Now);
      foreach (var stats in recoveryByJob.Values)
      {
        FinalizeRecoveredSubtasks(command, ctx, stats);
      }

      ctx.FlushRequest();
      foreach (var stats in recoveryByJob.Values)
      {
        if (!stats.HasRecoveryWork)
        {
          continue;
        }

        PipelineJobEventStore.InsertInfo(command, stats.JobId, null, "Scheduler restart recovery was applied.", new
        {
          previousState = stats.State,
          expiredLeaseItemCount = stats.ExpiredLeaseItemCount,
          queuedItemCount = stats.QueuedItemCount,
          deferredActiveItemCount = stats.DeferredActiveItemCount,
          recountedSubtaskCount = stats.RecountedSubtaskCount,
          stateTransitionRecovered = stats.StateTransitionRecovered,
          pausedPreserved = stats.RecoveredState == "paused",
        }, ctx.Now);
      }

      transaction.Commit();
      PublishControlChanges(ctx);
      return new PipelineRestartRecoveryResult(
          jobs.Length,
          recoveryByJob.Values.Count(stats => stats.HasRecoveryWork),
          recoveryByJob.Values.Sum(stats => stats.ExpiredLeaseItemCount),
          recoveryByJob.Values.Sum(stats => stats.QueuedItemCount),
          CheckpointRestoredItemCount: 0,
          recoveryByJob.Values.Sum(stats => stats.DeferredActiveItemCount),
          recoveryByJob.Values.Count(stats => stats.RecoveredState == "paused"));
    }
  }

  private static RestartRecoveryJob[] ReadRecoverableJobs(SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = """
            SELECT id, state
            FROM jobs
            WHERE state IN ('running', 'paused', 'cancelling')
            ORDER BY created_at, id;
            """;
    using var reader = command.ExecuteReader();
    var jobs = new List<RestartRecoveryJob>();
    while (reader.Read())
    {
      jobs.Add(new RestartRecoveryJob(reader.GetString(0), reader.GetString(1)));
    }

    return jobs.ToArray();
  }

  /// <summary>Runs one release statement and returns the released item count per job and subtask.</summary>
  private static Dictionary<(string JobId, string SubtaskId), int> ReleaseRecoveryItems(SqliteCommand command, string sql, string now)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$now", now);
    var released = new Dictionary<(string JobId, string SubtaskId), int>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var key = (reader.GetString(0), reader.GetString(1));
      released[key] = released.GetValueOrDefault(key) + 1;
    }

    return released;
  }

  private static void CountDeferredRecoveryLeases(SqliteCommand command, IReadOnlyDictionary<string, RestartRecoveryJobStats> recoveryByJob, string now)
  {
    command.Parameters.Clear();
    command.CommandText = CountDeferredRecoveryLeasesSql;
    command.Parameters.AddWithValue("$now", now);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (recoveryByJob.TryGetValue(reader.GetString(0), out var stats))
      {
        stats.DeferredActiveItemCount += reader.GetInt32(1);
      }
    }
  }

  /// <summary>
  /// Finalizes the running subtasks of a recovered job whose pause, cancel or work drained. Under a
  /// job-level pause a subtask whose previous process may still finish active items is paused.
  /// </summary>
  private static void FinalizeRecoveredSubtasks(SqliteCommand command, PipelineWriteContext ctx, RestartRecoveryJobStats stats)
  {
    var statesBefore = ReadSubtaskStates(command, stats.JobId);
    command.Parameters.Clear();
    command.CommandText = """
            SELECT id, control_requested, active_items
            FROM job_subtasks
            WHERE job_id = $jobId AND state = 'running'
            ORDER BY created_at, id;
            """;
    command.Parameters.AddWithValue("$jobId", stats.JobId);
    var running = new List<(string SubtaskId, string? Control, int Active)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        running.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetInt32(2)));
      }
    }

    foreach (var (subtaskId, control, active) in running)
    {
      if (stats.State == "paused" && control == "pause" && active > 0)
      {
        PipelineItemStore.UpdateSubtaskState(ctx, stats.JobId, subtaskId, "running", "paused", completedAt: null, clearControl: false);
        continue;
      }

      PipelineItemStore.CompleteIfDone(ctx, subtaskId);
    }

    stats.RecoveredState = ReadJobState(command, stats.JobId) ?? stats.State;
    stats.StateTransitionRecovered = stats.RecoveredState != stats.State || ReadSubtaskStates(command, stats.JobId) != statesBefore;
  }

  private static string ReadSubtaskStates(SqliteCommand command, string jobId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT id, state FROM job_subtasks WHERE job_id = $jobId ORDER BY created_at, id;";
    command.Parameters.AddWithValue("$jobId", jobId);
    var states = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      states.Add($"{reader.GetString(0)}={reader.GetString(1)}");
    }

    return string.Join("|", states);
  }

  private static string? ReadJobState(SqliteCommand command, string jobId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT state FROM jobs WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  /// <summary>
  /// Test seam. Runs one dispatch pass; with executors it then waits for the engine to go idle and
  /// dispatches again until a pass starts nothing and nothing was written. Without the production
  /// loop it stops every runner and closes the writer connection before it returns, so no engine
  /// thread outlives the call. Returns the subtasks the first pass started.
  /// </summary>
  public PipelineSchedulerTickResult Tick()
  {
    if (executorRegistry is null)
    {
      return RunDispatchPass();
    }

    lock (manualTickLock)
    {
      try
      {
        var first = RunDispatchPass();
        while (true)
        {
          var version = EngineVersion();
          WaitForIdleDispatchingOnWake();
          var next = RunDispatchPass();
          if (next.StartedCount == 0 && EngineVersion() == version)
          {
            return first;
          }
        }
      }
      finally
      {
        if (!IsRunning)
        {
          EndManualTick();
        }
      }
    }
  }

  /// <summary>Asks the production loop for a dispatch pass now.</summary>
  public void Wake()
  {
    try
    {
      if (wakeSignal.CurrentCount == 0)
      {
        wakeSignal.Release();
      }
    }
    catch (SemaphoreFullException)
    {
      // A pass is already requested.
    }
  }

  /// <summary>
  /// Waits until the writer has no queued request and every runner is idle: no busy lane, no
  /// pending signal and no generator thread. The dispatch lock is not held.
  /// </summary>
  internal bool WaitForIdle(TimeSpan timeout)
  {
    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
    while (!IsEngineIdle())
    {
      if (timeout != Timeout.InfiniteTimeSpan && stopwatch.Elapsed >= timeout)
      {
        return false;
      }

      Thread.Sleep(1);
    }

    return true;
  }

  /// <summary>
  /// Waits for idle like <see cref="WaitForIdle"/>, but runs a dispatch pass whenever the engine
  /// asks for one, so subtasks that become ready start while other lanes are still busy.
  /// </summary>
  private void WaitForIdleDispatchingOnWake()
  {
    while (!IsEngineIdle())
    {
      if (wakeSignal.Wait(1))
      {
        RunDispatchPass();
      }
    }
  }

  /// <summary>Stops the runners a control request affects and wakes the dispatcher.</summary>
  internal void NotifyControl(string jobId, string? subtaskId)
  {
    foreach (var runner in runners.Values)
    {
      if (runner.JobId == jobId && (subtaskId is null || runner.SubtaskId == subtaskId))
      {
        RetireRunner(runner);
      }
    }

    Wake();
  }

  private long EngineVersion()
  {
    lock (engineLock)
    {
      return writer.CommitVersion + Interlocked.Read(ref dispatchVersion);
    }
  }

  private PipelineSchedulerTickResult RunDispatchPass()
  {
    try
    {
      return DispatchPass();
    }
    catch (SqliteException ex)
    {
      if (IsResolvedDagSqliteValidationError(ex))
      {
        throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_resolved_dag", "Scheduler could not read a persisted resolved DAG.", ex);
      }

      throw new PipelineSchedulerException(PipelineErrorCode.Conflict, "scheduler_tick_failed", "Scheduler tick failed while dispatching subtasks.", ex);
    }
    catch (JsonException ex)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_resolved_dag", "Scheduler could not read a persisted resolved DAG.", ex);
    }
  }

  /// <summary>
  /// The control plane. Every five seconds it reclaims expired leases and finalizes the running
  /// subtasks that drained untouched (<see cref="PipelineItemStore.FinishDrained"/>); it hands out one
  /// round of turns (<see cref="DispatchTurns"/>) and starts the pending subtasks that get one (the write
  /// transaction opens only for a due reclaim or a pending subtask), then reconciles the runners with the
  /// running subtasks, sizes their lanes from the governor verdict and re-signals runners that have
  /// claimable ready items.
  /// </summary>
  private PipelineSchedulerTickResult DispatchPass()
  {
    lock (tickLock)
    {
      var now = utcNow();
      IReadOnlyList<PipelineSchedulerStartedSubtask> started = Array.Empty<PipelineSchedulerStartedSubtask>();
      var reclaimDue = lastLeaseReclaimAt is not { } lastReclaim || now - lastReclaim >= LeaseReclaimInterval || now < lastReclaim;
      if (reclaimDue || HasPendingCandidates())
      {
        using var connection = OpenConnection();
        // Ahead of the engine writer's queued transactions: the stages it starts wait for it.
        using var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Dispatch);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var ctx = new PipelineWriteContext(connection, transaction, jobPlans, storeSettings, now);
        if (reclaimDue)
        {
          PipelineItemStore.ReclaimExpiredLeases(ctx);
          ctx.FlushRequest();
          ctx.CompleteTouchedSubtasks();
          PipelineItemStore.FinishDrained(ctx);
        }

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        IReadOnlyList<TurnStep> selected;
        try
        {
          selected = DispatchTurns(command, ctx, LiveTaskSubtaskIds());
          ctx.FlushRequest();
          transaction.Commit();
        }
        catch
        {
          // The warnings of changed verdicts were not committed; the next pass records them again.
          pendingVerdictKeys.Clear();
          throw;
        }

        if (reclaimDue)
        {
          lastLeaseReclaimAt = now;
        }

        started = selected.Select(step => new PipelineSchedulerStartedSubtask(step.Job.JobId, step.SubtaskId, step.StageId)).ToArray();
        if (started.Count > 0)
        {
          Interlocked.Increment(ref dispatchVersion);
        }

        PublishControlChanges(ctx);
      }
      else
      {
        // No subtask waits to start: the round only decides which running whole-library steps hold a turn.
        using var connection = PipelineSqlite.OpenRead(databasePath);
        using var command = connection.CreateCommand();
        DispatchTurns(command, null, LiveTaskSubtaskIds());
      }

      if (executorRegistry is not null)
      {
        ReconcileRunners(now);
      }

      return new PipelineSchedulerTickResult(started);
    }
  }

  private bool HasPendingCandidates()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
            SELECT EXISTS (
                SELECT 1
                FROM job_subtasks
                INNER JOIN jobs ON jobs.id = job_subtasks.job_id
                WHERE job_subtasks.state = 'pending'
                  AND job_subtasks.control_requested IS NULL
                  AND jobs.state IN ('pending', 'running', 'paused'));
            """;
    return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
  }

  private void ReconcileRunners(DateTimeOffset now)
  {
    try
    {
      // Read before the rows: a generator thread ends only after its last commit, so the rows
      // read next show whether its subtask finished.
      var endedGenerators = runners.Values.Where(runner => runner.GeneratorEnded).ToArray();
      var rows = ReadEngineRows();
      foreach (var runner in runners.Values)
      {
        if (!rows.Running.TryGetValue(runner.SubtaskId, out var row) || row.Control is not null || row.JobState != "running")
        {
          RetireRunner(runner);
        }
      }

      // A generator that ended while its subtask still runs (its last commit failed, or its emit
      // was refused by a pause that was already resumed) is replaced; the fresh one walks again.
      foreach (var runner in endedGenerators)
      {
        RetireRunner(runner);
      }

      SqliteConnection? planConnection = null;
      SqliteCommand? planCommand = null;
      try
      {
        foreach (var row in rows.Running.Values)
        {
          if (row.Control is not null || row.JobState != "running" || runners.ContainsKey(row.SubtaskId) || HasLiveRetiredTask(row.SubtaskId))
          {
            continue;
          }

          planConnection ??= PipelineSqlite.OpenRead(databasePath);
          planCommand ??= planConnection.CreateCommand();
          try
          {
            CreateRunner(row, planCommand);
          }
          catch (Exception ex)
          {
            loopErrorHandler(ex);
          }
        }
      }
      finally
      {
        planCommand?.Dispose();
        planConnection?.Dispose();
      }

      foreach (var runner in runners.Values)
      {
        if (!rows.Running.TryGetValue(runner.SubtaskId, out var row))
        {
          continue;
        }

        // One runner's failure never stops the others from being sized.
        try
        {
          SizeRunner(runner, row, rows, now);
        }
        catch (Exception ex)
        {
          loopErrorHandler(ex);
          if (!PipelineEngineWriter.IsInfrastructure(ex))
          {
            FailRunner(runner, ex);
          }
        }
      }
    }
    finally
    {
      UpdateEngineResources();
    }
  }

  /// <summary>
  /// Starts a generator thread, or sets an items runner's lanes from the governor verdict, starts
  /// them and re-signals the runner when it has claimable ready items (missed-wakeup guard). A
  /// whole-library step claims only while it holds a sweep turn, and a follow-up's step whose slot
  /// was taken back only once it got one again.
  /// </summary>
  private void SizeRunner(PipelineSubtaskRunner runner, EngineRow row, EngineRows rows, DateTimeOffset now)
  {
    if (runner.Kind != RunnerKind.Items)
    {
      runner.EnsureLanes();
      return;
    }

    runner.SetTurn(runner.Stage.ExecutionClass == PipelineExecutionClass.ConvergenceSweep
        ? sweepTurns.Contains(runner.SubtaskId)
        : !takenSlots.Contains(runner.SubtaskId));
    var lanes = EvaluateLanes(runner, now);
    runner.SetAllowedLanes(lanes);
    runner.EnsureLanes();
    var guard = new SubtaskGuard(row.State, row.Control, row.Ready, row.Queued, row.Active, row.JobState);
    var upstreamsTerminal = runner.Stage.UpstreamSubtaskIds.All(upstream => rows.States.TryGetValue(upstream, out var state) && PipelineItemStore.IsTerminalSubtaskState(state));
    if (row.Ready > 0 && PipelineItemStore.IsClaimable(guard, runner.Stage, runner.Profile, lanes, ConvergenceTriggerThresholdFor(runner.Stage.StageId), upstreamsTerminal))
    {
      runner.Signal(row.Ready);
    }
  }

  /// <summary>
  /// Stops a runner that cannot run, for example because its stage parameters are invalid, and
  /// fails its subtask so the job does not wait for it.
  /// </summary>
  private void FailRunner(PipelineSubtaskRunner runner, Exception exception)
  {
    RetireRunner(runner);
    try
    {
      FailRunningSubtask(runner.SubtaskId, $"Stage {runner.Stage.StageId.Value} could not run: {exception.Message}");
    }
    catch (Exception ex)
    {
      loopErrorHandler(ex);
    }
  }

  private void CreateRunner(EngineRow row, SqliteCommand planCommand)
  {
    var executor = executorRegistry!.FindExecutor(row.StageId);
    var plan = jobPlans.Get(planCommand, row.JobId);
    ApplyJobPermitLimit(plan.JobId, plan.Profile, plan.HighPriority);
    var stage = plan.For(row.SubtaskId);
    RunnerKind kind;
    if (executor is IItemSourceExecutor && stage.CompletedByRunner)
    {
      kind = RunnerKind.Generator;
    }
    else if (executor is IBatchStageExecutor or IStageExecutor)
    {
      kind = RunnerKind.Items;
    }
    else
    {
      FailRunningSubtask(row.SubtaskId, $"No executor registered for stage {row.StageId.Value}");
      return;
    }

    var profile = executor is IBatchStageExecutor batch ? batch.LaneProfile : StageLaneProfile.PerItem;
    PipelineEngineServices services;
    lock (engineLock)
    {
      services = engineServices;
    }

    runners[row.SubtaskId] = new PipelineSubtaskRunner(kind, plan, stage, executor!, profile, services);
    PrepareStages(plan);

    // A fresh runner (after a resume, or once a stopped generator exited) is progress a manual
    // Tick waits for, like a dispatched subtask.
    Interlocked.Increment(ref dispatchVersion);
  }

  /// <summary>
  /// Lanes for an items runner: the stage's itemWorkers, clamped by the lane profile and the
  /// governor verdict; zero under pressure (the subtask stays running). Resource warnings are
  /// persisted only when the verdict changes.
  /// </summary>
  private int EvaluateLanes(PipelineSubtaskRunner runner, DateTimeOffset now)
  {
    var itemWorkers = Math.Max(1, runner.ItemWorkers);
    var decision = resourceGovernor is null
        ? PipelineResourceDecision.Proceed with { ItemWorkerCap = itemWorkers }
        : resourceGovernor.EvaluateItem(
            new PipelineResourceContext(runner.JobId, runner.SubtaskId, runner.Stage.StageId, runner.Stage.ExecutionClass, runner.Plan.JobParams, now, runner.JobProfile),
            itemWorkers);
    var verdictKey = ResourceVerdictKey(decision);
    if (!string.Equals(verdictKey, runner.VerdictKey, StringComparison.Ordinal))
    {
      runner.VerdictKey = verdictKey;
      RecordResourceWarnings(runner.JobId, runner.SubtaskId, decision.Warnings);
    }

    var restricted = !decision.CanProceed
        || decision.Warnings.Count > 0
        || (decision.ItemWorkerCap is int cap && cap < itemWorkers);
    UpdateSubtaskSlowdown(runner.JobId, runner.SubtaskId, restricted, decision.Warnings, now);

    return decision.CanProceed
        ? Math.Max(0, Math.Min(itemWorkers, Math.Min(runner.Profile.MaxLanes, decision.ItemWorkerCap ?? int.MaxValue)))
        : 0;
  }

  private void UpdateSubtaskSlowdown(
      string jobId,
      string subtaskId,
      bool restricted,
      IReadOnlyList<PipelineResourceWarning> warnings,
      DateTimeOffset now)
  {
    if (!restricted)
    {
      subtaskSlowdowns.TryRemove(subtaskId, out _);
      return;
    }

    var primary = PickPrimaryWarning(warnings);
    if (primary is null)
    {
      // Only adaptive I/O throttling coalesces its warning across ticks while keeping a reduced worker cap;
      // any other prior slowdown (memory or disk) always re-emits while active and must be cleared if absent.
      if (subtaskSlowdowns.TryGetValue(subtaskId, out var existing)
          && existing.Kind is not ("slow_io_detected" or "worker_throttle"))
      {
        subtaskSlowdowns.TryRemove(subtaskId, out _);
      }

      return;
    }

    var nowText = FormatUtc(now);
    subtaskSlowdowns.AddOrUpdate(
        subtaskId,
        _ => new SubtaskSlowdown(jobId, primary.WarningType, primary.Message, nowText),
        (_, existing) => string.Equals(existing.JobId, jobId, StringComparison.Ordinal)
            && string.Equals(existing.Kind, primary.WarningType, StringComparison.Ordinal)
                ? existing with { Text = primary.Message }
                : new SubtaskSlowdown(jobId, primary.WarningType, primary.Message, nowText));
  }

  private static PipelineResourceWarning? PickPrimaryWarning(IReadOnlyList<PipelineResourceWarning> warnings)
  {
    if (warnings.Count == 0)
    {
      return null;
    }

    PipelineResourceWarning? best = null;
    foreach (var warning in warnings)
    {
      if (best is null || SlowdownRank(warning.WarningType) < SlowdownRank(best.WarningType))
      {
        best = warning;
      }
    }

    return best;
  }

  private static int SlowdownRank(string warningType) => warningType switch
  {
    "memory_exhausted" => 0,
    "disk_pressure" => 1,
    "memory_pressure" => 2,
    "slow_io_detected" => 3,
    "worker_throttle" => 4,
    "provider_rate_limited" => 5,
    _ => 6,
  };

  private static string ResourceVerdictKey(PipelineResourceDecision decision) =>
      (decision.CanProceed ? "proceed:" : "hold:") + string.Join(",", decision.Warnings.Select(warning => warning.WarningType).Order(StringComparer.Ordinal));

  private EngineRows ReadEngineRows()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
            SELECT job_subtasks.id, job_subtasks.job_id, job_subtasks.stage_id, job_subtasks.state, job_subtasks.control_requested,
                   job_subtasks.ready_items, job_subtasks.queued_items, job_subtasks.active_items, jobs.state
            FROM job_subtasks
            INNER JOIN jobs ON jobs.id = job_subtasks.job_id
            WHERE job_subtasks.job_id IN (SELECT job_id FROM job_subtasks WHERE state = 'running');
            """;
    var running = new Dictionary<string, EngineRow>(StringComparer.Ordinal);
    var states = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var row = new EngineRow(
          reader.GetString(0),
          reader.GetString(1),
          new StageId(reader.GetString(2)),
          reader.GetString(3),
          reader.IsDBNull(4) ? null : reader.GetString(4),
          reader.GetInt32(5),
          reader.GetInt32(6),
          reader.GetInt32(7),
          reader.GetString(8));
      states[row.SubtaskId] = row.State;
      if (row.State == "running")
      {
        running[row.SubtaskId] = row;
      }
    }

    return new EngineRows(running, states);
  }

  /// <summary>Removes a runner from the registry and stops it. A stopped runner is never reused.</summary>
  private void RetireRunner(PipelineSubtaskRunner runner)
  {
    if (!runners.TryRemove(new KeyValuePair<string, PipelineSubtaskRunner>(runner.SubtaskId, runner)))
    {
      return;
    }

    subtaskSlowdowns.TryRemove(runner.SubtaskId, out _);
    lock (engineLock)
    {
      retiredRunners.Add(runner);
    }

    runner.RequestStop();
  }

  private IReadOnlyList<PipelineSubtaskRunner> AllRunners()
  {
    lock (engineLock)
    {
      return runners.Values.Concat(retiredRunners).ToArray();
    }
  }

  private bool HasLiveRetiredTask(string subtaskId)
  {
    lock (engineLock)
    {
      return retiredRunners.Any(runner => runner.Kind != RunnerKind.Items && runner.SubtaskId == subtaskId && runner.HasLiveWork);
    }
  }

  /// <summary>Subtasks whose generator thread is alive; they hold a subtask slot.</summary>
  private HashSet<string> LiveTaskSubtaskIds() =>
      AllRunners()
          .Where(runner => runner.Kind != RunnerKind.Items && runner.HasLiveWork)
          .Select(runner => runner.SubtaskId)
          .ToHashSet(StringComparer.Ordinal);

  private bool IsEngineIdle()
  {
    if (!AllRunners().All(runner => runner.IsIdle))
    {
      return false;
    }

    lock (engineLock)
    {
      return writer.IsIdle;
    }
  }

  /// <summary>
  /// Drops retired runners without live work, keeps the lease heartbeat running while any runner
  /// exists and lets the writer close its connection when none does.
  /// </summary>
  private void UpdateEngineResources()
  {
    List<string>? clearedJobs = null;
    lock (engineLock)
    {
      retiredRunners.RemoveAll(runner => !runner.HasLiveWork);
      var active = !runners.IsEmpty || retiredRunners.Count > 0;
      if (!budgetedJobIds.IsEmpty)
      {
        var liveJobIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var runner in runners.Values)
        {
          liveJobIds.Add(runner.JobId);
        }

        foreach (var runner in retiredRunners)
        {
          liveJobIds.Add(runner.JobId);
        }

        foreach (var jobId in budgetedJobIds.Keys)
        {
          if (!liveJobIds.Contains(jobId) && budgetedJobIds.TryRemove(jobId, out _))
          {
            clearedJobs ??= new List<string>();
            clearedJobs.Add(jobId);
          }
        }
      }

      if (active && heartbeatTimer is null)
      {
        var interval = options.LeaseHeartbeatInterval ?? DefaultLeaseHeartbeatInterval;
        heartbeatTimer = new Timer(_ => Heartbeat(), null, interval, interval);
      }
      else if (!active)
      {
        heartbeatTimer?.Dispose();
        heartbeatTimer = null;
        writer.Suspend(wait: false);
      }
    }

    if (clearedJobs is not null)
    {
      foreach (var jobId in clearedJobs)
      {
        laneBudget.ClearJobLimit(jobId);
      }
    }
  }

  /// <summary>One engine-wide heartbeat renews the leases of every in-flight item.</summary>
  private void Heartbeat()
  {
    try
    {
      var renewals = AllRunners()
          .Where(runner => runner.Kind == RunnerKind.Items)
          .Select(runner => new PipelineLeaseRenewal(runner.InFlightItemIds.ToArray(), LeaseDurationFor(runner.Stage.ExecutionClass)))
          .Where(renewal => renewal.ItemIds.Count > 0)
          .ToArray();
      if (renewals.Length == 0)
      {
        return;
      }

      ReportFault(CurrentWriter().RenewLeases(renewals));
    }
    catch (Exception ex)
    {
      loopErrorHandler(ex);
    }
  }

  /// <summary>Records a runner's resource warnings through the engine writer, without waiting for it.</summary>
  private void RecordResourceWarnings(string jobId, string subtaskId, IReadOnlyList<PipelineResourceWarning> warnings)
  {
    if (warnings.Count > 0)
    {
      ReportFault(CurrentWriter().RecordWarnings(jobId, subtaskId, warnings));
    }
  }

  private PipelineEngineWriter CurrentWriter()
  {
    lock (engineLock)
    {
      return writer;
    }
  }

  private void ReportFault(Task write) =>
      write.ContinueWith(
          task =>
          {
            if (task.IsFaulted)
            {
              loopErrorHandler(task.Exception!.GetBaseException());
            }
          },
          CancellationToken.None,
          TaskContinuationOptions.ExecuteSynchronously,
          TaskScheduler.Default);

  /// <summary>Ends a manual tick: no runner, lane, heartbeat or writer thread stays behind.</summary>
  private void EndManualTick()
  {
    foreach (var runner in runners.Values)
    {
      RetireRunner(runner);
    }

    foreach (var runner in AllRunners())
    {
      runner.WaitForExit(ShutdownLaneTimeout);
    }

    StopHeartbeat();
    PipelineEngineWriter current;
    lock (engineLock)
    {
      retiredRunners.RemoveAll(runner => !runner.HasLiveWork);
      current = writer;
    }

    current.Suspend(wait: true);
  }

  /// <summary>Stops the heartbeat timer and waits for a callback that is still running.</summary>
  private void StopHeartbeat()
  {
    Timer? timer;
    lock (engineLock)
    {
      timer = heartbeatTimer;
      heartbeatTimer = null;
    }

    if (timer is null)
    {
      return;
    }

    using var disposed = new ManualResetEvent(false);
    if (timer.Dispose(disposed))
    {
      disposed.WaitOne(ShutdownLaneTimeout);
    }
  }

  private void ShutdownEngine()
  {
    foreach (var runner in runners.Values)
    {
      RetireRunner(runner);
    }

    var deadline = DateTime.UtcNow.Add(ShutdownLaneTimeout);
    foreach (var runner in AllRunners())
    {
      runner.RequestStop();
      var remaining = deadline - DateTime.UtcNow;
      runner.WaitForExit(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
    }

    StopHeartbeat();
    PipelineEngineWriter current;
    lock (engineLock)
    {
      retiredRunners.RemoveAll(runner => !runner.HasLiveWork);
      current = writer;
    }

    current.Close();
  }

  private PipelineEngineWriter CreateWriter() => new(
      databasePath,
      jobPlans,
      storeSettings,
      utcNow,
      new PipelineWriterCallbacks(SignalRunner, Wake, RecordProviderRateLimit, JobEnded, loopErrorHandler));

  private PipelineEngineServices CreateEngineServices() => new(
      databasePath,
      writer,
      laneBudget,
      resourceGovernor,
      utcNow,
      LeaseDurationFor,
      loopErrorHandler,
      parallelismProfileResolver.ResolveProfile("standard").HardwareFacts.CpuCores);

  private void ApplyJobPermitLimit(string jobId, string profile, bool highPriority)
  {
    var cpuCores = parallelismProfileResolver.ResolveProfile(profile).HardwareFacts.CpuCores;
    var limit = highPriority ? int.MaxValue : PipelineLaneBudget.JobPermitLimitForProfile(profile, cpuCores);
    budgetedJobIds[jobId] = 0;
    laneBudget.SetJobLimit(jobId, limit);
  }

  private bool SignalRunner(string subtaskId, int readyItems)
  {
    // A whole-library step without a turn is not woken: the dispatcher's next round decides whether it gets one.
    return runners.TryGetValue(subtaskId, out var runner) && runner.Signal(readyItems);
  }

  private void RecordProviderRateLimit(StageId stageId, StageId providerId, TimeSpan? retryAfter) =>
      resourceGovernor?.RecordProviderRateLimit(stageId, providerId, retryAfter, utcNow());

  /// <summary>Publishes what a control-path transaction changed, after its COMMIT.</summary>
  private void PublishControlChanges(PipelineWriteContext ctx)
  {
    var wake = ctx.WakeRequested;
    foreach (var (subtaskId, readyItems) in ctx.Signals)
    {
      wake |= !SignalRunner(subtaskId, readyItems);
    }

    foreach (var jobId in ctx.TerminalJobs)
    {
      JobEnded(jobId);
    }

    if (wake)
    {
      Wake();
    }
  }

  private async Task RunLoopAsync(CancellationToken cancellationToken)
  {
    var tickInterval = options.TickInterval ?? DefaultTickInterval;
    while (!cancellationToken.IsCancellationRequested)
    {
      try
      {
        RunDispatchPass();
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        loopErrorHandler(ex);
      }

      await wakeSignal.WaitAsync(tickInterval, cancellationToken).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// One round of turns. Reads the subtasks of the unfinished jobs and sorts the running ones into those that hold a
  /// turn and those that wait: a step that works photo by photo holds its slot while it has item rows ready, claimed or
  /// active, or a live generator thread (<paramref name="liveTaskSubtaskIds"/>), unless its slot was taken back: then it
  /// holds it only until the batch in hand is done, and waits for one again while it has rows ready; a whole-library
  /// step holds its sweep turn while it has a batch claimed or executing, or while the turn it was given lets it claim
  /// ready rows now. The rows decide, not the counters: a counter can still count rows that were taken out (an undone
  /// import takes out the rows of its photos), and a turn held for them would never come free. The pending subtasks
  /// that can start and the running steps that can claim but hold no turn wait for one; <see cref="PipelineTurnPlanner"/>
  /// hands the free turns out and takes back those a better-placed step is entitled to. The pending subtasks that got
  /// one start, which needs the write transaction of <paramref name="ctx"/>. Records why each step waits
  /// (<see cref="WaitReasons"/>) and returns the subtasks it started.
  /// </summary>
  private IReadOnlyList<TurnStep> DispatchTurns(SqliteCommand command, PipelineWriteContext? ctx, IReadOnlySet<string> liveTaskSubtaskIds)
  {
    var rows = ReadDispatchRows(command);
    var states = new Dictionary<string, string>(rows.Count, StringComparer.Ordinal);
    foreach (var row in rows)
    {
      states[row.SubtaskId] = row.State;
    }

    var jobs = new Dictionary<string, (TurnJob Job, PipelineJobPlan Plan)>(StringComparer.Ordinal);
    var holders = new List<TurnHolder>();
    var candidates = new List<TurnStep>();
    var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
    var pending = new HashSet<string>(StringComparer.Ordinal);
    var running = new HashSet<string>(StringComparer.Ordinal);
    var turns = new HashSet<string>(StringComparer.Ordinal);
    foreach (var row in rows.Where(row => row.State is "pending" or "running"))
    {
      if (!jobs.TryGetValue(row.JobId, out var job))
      {
        var jobPlan = jobPlans.Get(command, row.JobId);
        ApplyJobPermitLimit(jobPlan.JobId, jobPlan.Profile, jobPlan.HighPriority);
        var budgets = ResolveSchedulerBudgets(row.Profile, row.JobSubtaskSlots, row.JobConvergenceBudget);
        job = (new TurnJob(row.JobId, jobPlan.TurnClass, jobPlan.Import, jobPlan.CreatedAt, budgets.SubtaskSlots, budgets.ConvergenceBudget), jobPlan);
        jobs[row.JobId] = job;
      }

      var stage = job.Plan.For(row.SubtaskId);
      var pool = stage.ExecutionClass == PipelineExecutionClass.ConvergenceSweep ? TurnPool.Sweeps : TurnPool.Steps;
      var step = new TurnStep(row.SubtaskId, job.Job, stage.StageId, pool, stage.Tier, stage.Priority, row.CreatedAt);
      var upstreamsTerminal = stage.UpstreamSubtaskIds.All(upstream => states.TryGetValue(upstream, out var state) && PipelineItemStore.IsTerminalSubtaskState(state));
      var threshold = ConvergenceTriggerThresholdFor(stage.StageId);
      if (row.State == "pending")
      {
        if (row.Control is not null || row.JobState is not ("pending" or "running" or "paused"))
        {
          continue;
        }

        pending.Add(row.SubtaskId);
        if (stage.UpstreamSubtaskIds.Count == 0 || upstreamsTerminal || row.ReadyItems >= threshold || (pool == TurnPool.Steps && row.ReadyItems > 0))
        {
          candidates.Add(step);
        }
        else
        {
          reasons[row.SubtaskId] = row.ReadyItems > 0 ? PipelineWaitReason.Threshold : PipelineWaitReason.Upstream;
        }

        continue;
      }

      var walks = liveTaskSubtaskIds.Contains(row.SubtaskId);
      var inFlight = row.InFlight || walks;
      var runnable = row.Control is null && row.JobState == "running";
      if (pool == TurnPool.Steps)
      {
        var taken = takenSlots.Contains(row.SubtaskId);
        if (inFlight || (row.HasReady && !taken))
        {
          // A step working off its batch after its slot was taken back holds it until the batch is done.
          holders.Add(new TurnHolder(step, inFlight, Draining: taken, Walks: walks));
        }
        else if (row.HasReady && runnable)
        {
          candidates.Add(step);
        }
        else if (!upstreamsTerminal)
        {
          reasons[row.SubtaskId] = PipelineWaitReason.Upstream;
        }

        running.Add(row.SubtaskId);
        continue;
      }

      running.Add(row.SubtaskId);
      var claimable = runnable && row.HasReady && (row.ReadyItems >= threshold || upstreamsTerminal);
      var turn = sweepTurns.Contains(row.SubtaskId);
      if (inFlight || (turn && claimable))
      {
        // A step working off its batch after its turn was taken back holds it until the batch is done.
        holders.Add(new TurnHolder(step, inFlight, Draining: !turn));
        if (turn)
        {
          turns.Add(row.SubtaskId);
        }
      }
      else if (claimable)
      {
        candidates.Add(step);
      }
      else if (runnable && !upstreamsTerminal)
      {
        reasons[row.SubtaskId] = row.HasReady ? PipelineWaitReason.Threshold : PipelineWaitReason.Upstream;
      }
    }

    var decisionAt = utcNow();
    var plan = turnPlanner.Plan(new TurnRequest(
        options.SubtaskSlots,
        options.ConvergenceBudget,
        holders,
        candidates,
        options.StageCaps!,
        step => !pending.Contains(step.SubtaskId) || MayStart(ctx, step, jobs[step.Job.JobId].Plan, decisionAt)));
    var started = plan.Granted.Where(step => pending.Contains(step.SubtaskId)).ToArray();
    MarkSubtasksRunning(command, started);
    if (plan.Granted.Count > started.Length)
    {
      // A running whole-library step that gets its turn back claims again: progress a manual Tick waits for.
      Interlocked.Increment(ref dispatchVersion);
    }

    turns.ExceptWith(plan.Revoked);
    turns.UnionWith(plan.Granted.Where(step => step.Pool == TurnPool.Sweeps).Select(step => step.SubtaskId));
    sweepTurns.Clear();
    sweepTurns.UnionWith(turns);

    // A slot taken back is the step's again once a round gives it one; a step that no longer runs holds none.
    takenSlots.UnionWith(holders.Where(holder => holder.Step.Pool == TurnPool.Steps).Select(holder => holder.Step.SubtaskId).Where(plan.Revoked.Contains));
    takenSlots.ExceptWith(plan.Granted.Select(step => step.SubtaskId));
    takenSlots.IntersectWith(running);
    foreach (var step in plan.Waiting)
    {
      reasons[step.SubtaskId] = PipelineWaitReason.Turn;
    }

    // A step whose turn was taken back waits for another once it has no batch in hand.
    foreach (var holder in holders.Where(holder => !holder.InFlight && plan.Revoked.Contains(holder.Step.SubtaskId)))
    {
      reasons[holder.Step.SubtaskId] = PipelineWaitReason.Turn;
    }

    foreach (var subtaskId in pendingVerdictKeys.Keys.Where(subtaskId => !pending.Contains(subtaskId)).Concat(started.Select(step => step.SubtaskId)).ToArray())
    {
      pendingVerdictKeys.Remove(subtaskId);
      if (!runners.ContainsKey(subtaskId))
      {
        subtaskSlowdowns.TryRemove(subtaskId, out _);
      }
    }

    waitReasons = reasons;
    return started;
  }

  /// <summary>
  /// Whether a pending subtask that gets a turn may start: only in a write transaction, and only when the governor
  /// lets it. A verdict that changed since an earlier round records its resource warnings, as
  /// <see cref="EvaluateLanes"/> does for running subtasks, so pressure that holds a subtask back is counted once and
  /// not once per pass.
  /// </summary>
  private bool MayStart(PipelineWriteContext? ctx, TurnStep step, PipelineJobPlan plan, DateTimeOffset now)
  {
    if (ctx is null)
    {
      return false;
    }

    if (resourceGovernor is null)
    {
      return true;
    }

    var decision = resourceGovernor.EvaluateSubtask(new PipelineResourceContext(step.Job.JobId, step.SubtaskId, step.StageId, plan.For(step.SubtaskId).ExecutionClass, plan.JobParams, now, plan.Profile));
    var verdictKey = ResourceVerdictKey(decision);
    if (!pendingVerdictKeys.TryGetValue(step.SubtaskId, out var previous) || !string.Equals(previous, verdictKey, StringComparison.Ordinal))
    {
      pendingVerdictKeys[step.SubtaskId] = verdictKey;
      PipelineItemStore.AddResourceWarnings(ctx, step.Job.JobId, step.SubtaskId, decision.Warnings);
    }

    UpdateSubtaskSlowdown(step.Job.JobId, step.SubtaskId, !decision.CanProceed, decision.Warnings, now);
    return decision.CanProceed;
  }

  /// <summary>
  /// Why each step of the unfinished jobs waits, by subtask id (<see cref="PipelineWaitReason"/>): for a turn, for a
  /// CPU permit, for its upstream steps to give it enough photos to start a whole-library pass, or for its upstream
  /// steps. A step that works, or has nothing left to wait for, has none.
  /// </summary>
  public IReadOnlyDictionary<string, string> WaitReasons()
  {
    var reasons = new Dictionary<string, string>(waitReasons, StringComparer.Ordinal);
    foreach (var runner in runners.Values)
    {
      if (runner.WaitsForPermit && !reasons.ContainsKey(runner.SubtaskId))
      {
        reasons[runner.SubtaskId] = PipelineWaitReason.Permit;
      }
    }

    return reasons;
  }

  private SqliteConnection OpenConnection() => PipelineSqlite.OpenReadWrite(databasePath);

  private static PipelineSchedulerOptions NormalizeOptions(PipelineSchedulerOptions options)
  {
    if (options.SubtaskSlots <= 0)
    {
      throw new ArgumentException("SubtaskSlots must be greater than zero.", nameof(options));
    }

    if (options.TickInterval is { } tickInterval && tickInterval <= TimeSpan.Zero)
    {
      throw new ArgumentException("TickInterval must be greater than zero when provided.", nameof(options));
    }

    if (options.WorkerId is { } workerId && string.IsNullOrWhiteSpace(workerId))
    {
      throw new ArgumentException("WorkerId must be non-empty when provided.", nameof(options));
    }

    if (options.LeaseHeartbeatInterval is { } heartbeatInterval && heartbeatInterval <= TimeSpan.Zero)
    {
      throw new ArgumentException("LeaseHeartbeatInterval must be greater than zero when provided.", nameof(options));
    }

    if (options.LeaseDurations is not null)
    {
      foreach (var (executionClass, duration) in options.LeaseDurations)
      {
        if (!Enum.IsDefined(executionClass))
        {
          throw new ArgumentException("Lease duration execution classes must be defined enum values.", nameof(options));
        }

        if (duration <= TimeSpan.Zero)
        {
          throw new ArgumentException($"Lease duration for '{executionClass}' must be greater than zero.", nameof(options));
        }
      }
    }

    var normalizedLeaseDurations = NormalizeLeaseDurations(options.LeaseDurations);
    var effectiveHeartbeatInterval = options.LeaseHeartbeatInterval ?? DefaultLeaseHeartbeatInterval;
    foreach (var (executionClass, duration) in normalizedLeaseDurations)
    {
      if (effectiveHeartbeatInterval >= duration)
      {
        throw new ArgumentException($"LeaseHeartbeatInterval must be shorter than the lease duration for '{executionClass}'.", nameof(options));
      }
    }

    if (options.ConvergenceBudget <= 0)
    {
      throw new ArgumentException("ConvergenceBudget must be greater than zero.", nameof(options));
    }

    if (options.LaneBudget is <= 0)
    {
      throw new ArgumentException("LaneBudget must be greater than zero when provided.", nameof(options));
    }

    if (options.CheckpointCompletedItemInterval <= 0)
    {
      throw new ArgumentException("CheckpointCompletedItemInterval must be greater than zero.", nameof(options));
    }

    if (options.CheckpointInterval is { } checkpointInterval && checkpointInterval <= TimeSpan.Zero)
    {
      throw new ArgumentException("CheckpointInterval must be greater than zero when provided.", nameof(options));
    }

    if (options.ConvergenceTriggerThresholds is not null)
    {
      foreach (var (stageId, threshold) in options.ConvergenceTriggerThresholds)
      {
        if (!StageId.IsValid(stageId.Value))
        {
          throw new ArgumentException("Convergence trigger threshold stage IDs must be valid stage IDs.", nameof(options));
        }

        if (threshold <= 0)
        {
          throw new ArgumentException($"Convergence trigger threshold for '{stageId.Value}' must be greater than zero.", nameof(options));
        }
      }
    }

    if (options.StageCaps is null)
    {
      return options with
      {
        StageCaps = new Dictionary<StageId, int>(),
        LeaseDurations = normalizedLeaseDurations,
        LeaseHeartbeatInterval = effectiveHeartbeatInterval,
        ConvergenceTriggerThresholds = options.ConvergenceTriggerThresholds ?? new Dictionary<StageId, int>(),
        CheckpointInterval = options.CheckpointInterval ?? DefaultCheckpointInterval,
      };
    }

    foreach (var (stageId, cap) in options.StageCaps)
    {
      if (!StageId.IsValid(stageId.Value))
      {
        throw new ArgumentException("Stage cap IDs must be valid stage IDs.", nameof(options));
      }

      if (cap <= 0)
      {
        throw new ArgumentException($"Stage cap for '{stageId.Value}' must be greater than zero.", nameof(options));
      }
    }

    return options with
    {
      LeaseDurations = normalizedLeaseDurations,
      LeaseHeartbeatInterval = effectiveHeartbeatInterval,
      ConvergenceTriggerThresholds = options.ConvergenceTriggerThresholds ?? new Dictionary<StageId, int>(),
      CheckpointInterval = options.CheckpointInterval ?? DefaultCheckpointInterval,
    };
  }

  private static IReadOnlyDictionary<PipelineExecutionClass, TimeSpan> NormalizeLeaseDurations(IReadOnlyDictionary<PipelineExecutionClass, TimeSpan>? configured)
  {
    var durations = new Dictionary<PipelineExecutionClass, TimeSpan>(DefaultLeaseDurations);
    if (configured is not null)
    {
      foreach (var (executionClass, duration) in configured)
      {
        durations[executionClass] = duration;
      }
    }

    return durations;
  }

  /// <summary>
  /// The subtasks of the jobs that have not ended (a job still being created is left out until its seed rows are
  /// written), each with whether it has item rows claimed or active and rows ready (read for running subtasks only)
  /// and its job's state, profile and own limits.
  /// </summary>
  private static IReadOnlyList<DispatchRow> ReadDispatchRows(SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = """
            SELECT s.id, s.job_id, s.state, s.control_requested, s.created_at, s.ready_items,
                   CASE WHEN s.state = 'running'
                        THEN EXISTS (SELECT 1 FROM job_subtask_items AS item WHERE item.subtask_id = s.id AND item.state IN ('queued', 'active'))
                        ELSE 0 END,
                   CASE WHEN s.state = 'running'
                        THEN EXISTS (SELECT 1 FROM job_subtask_items AS item WHERE item.subtask_id = s.id AND item.state = 'ready')
                        ELSE 0 END,
                   j.state, j.profile,
                   json_extract(j.parallelism_config, '$.subtaskSlots'),
                   json_extract(j.parallelism_config, '$.convergenceBudget')
            FROM jobs AS j
            INNER JOIN job_subtasks AS s ON s.job_id = j.id
            WHERE j.state IN ('pending', 'running', 'paused', 'resuming', 'cancelling');
            """;
    var rows = new List<DispatchRow>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(new DispatchRow(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          reader.IsDBNull(3) ? null : reader.GetString(3),
          reader.GetString(4),
          reader.GetInt32(5),
          reader.GetInt64(6) != 0,
          reader.GetInt64(7) != 0,
          reader.GetString(8),
          reader.GetString(9),
          reader.IsDBNull(10) ? null : reader.GetInt32(10),
          reader.IsDBNull(11) ? null : reader.GetInt32(11)));
    }

    return rows;
  }

  private static bool IsResolvedDagSqliteValidationError(SqliteException exception) =>
      exception.Message.Contains("malformed JSON", StringComparison.OrdinalIgnoreCase)
      || exception.Message.Contains("JSON", StringComparison.OrdinalIgnoreCase);

  private SchedulerBudgets ResolveSchedulerBudgets(string profile, int? subtaskSlots, int? convergenceBudget)
  {
    if (subtaskSlots is > 0 && convergenceBudget is > 0)
    {
      return new SchedulerBudgets(subtaskSlots.Value, convergenceBudget.Value);
    }

    var definition = ResolveCachedProfile(profile);
    return new SchedulerBudgets(
        Math.Max(1, subtaskSlots ?? definition.SubtaskSlots),
        Math.Max(1, convergenceBudget ?? definition.ConvergenceBudget));
  }

  private int ConvergenceTriggerThresholdFor(StageId stageId) => options.ConvergenceTriggerThresholds is not null && options.ConvergenceTriggerThresholds.TryGetValue(stageId, out var threshold)
      ? threshold
      : 1;

  private void MarkSubtasksRunning(SqliteCommand command, IReadOnlyList<TurnStep> candidates)
  {
    if (candidates.Count == 0)
    {
      return;
    }

    var startedAt = utcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    var pendingJobIds = ReadPendingJobIds(command, candidates.Select(candidate => candidate.Job.JobId).Distinct(StringComparer.Ordinal).ToArray());
    var subtaskParameters = new List<string>();
    var jobParameters = new List<string>();
    command.Parameters.Clear();
    for (var index = 0; index < candidates.Count; index++)
    {
      var candidate = candidates[index];
      var subtaskParameter = $"$subtask{index}";
      var jobParameter = $"$job{index}";
      subtaskParameters.Add(subtaskParameter);
      jobParameters.Add(jobParameter);
      command.Parameters.AddWithValue(subtaskParameter, candidate.SubtaskId);
      command.Parameters.AddWithValue(jobParameter, candidate.Job.JobId);
    }

    command.CommandText = $"""
            UPDATE job_subtasks
            SET state = 'running', started_at = COALESCE(started_at, $startedAt)
            WHERE state = 'pending'
              AND control_requested IS NULL
              AND id IN ({string.Join(", ", subtaskParameters)});
            """;
    command.Parameters.AddWithValue("$startedAt", startedAt);
    var changed = command.ExecuteNonQuery();
    if (changed != candidates.Count)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.Conflict, "subtask_dispatch_conflict", "One or more selected subtasks could not be dispatched from pending state.");
    }

    foreach (var candidate in candidates)
    {
      PipelineJobEventStore.InsertStateChange(command, candidate.Job.JobId, candidate.SubtaskId, "subtask", "pending", "running", startedAt);
    }

    command.Parameters.Clear();
    for (var index = 0; index < candidates.Count; index++)
    {
      command.Parameters.AddWithValue(jobParameters[index], candidates[index].Job.JobId);
    }

    command.CommandText = $"""
            UPDATE jobs
            SET state = 'running', started_at = COALESCE(started_at, $startedAt)
            WHERE state = 'pending'
              AND id IN ({string.Join(", ", jobParameters.Distinct(StringComparer.Ordinal))});
            """;
    command.Parameters.AddWithValue("$startedAt", startedAt);
    command.ExecuteNonQuery();
    foreach (var jobId in pendingJobIds)
    {
      PipelineJobEventStore.InsertStateChange(command, jobId, null, "job", "pending", "running", startedAt);
    }

    // A job shown as paused only because one of its subtasks is paused runs again once another
    // subtask starts; a job-level pause keeps its control request and is not dispatched.
    foreach (var jobId in candidates.Select(candidate => candidate.Job.JobId).Distinct(StringComparer.Ordinal).ToArray())
    {
      command.Parameters.Clear();
      command.CommandText = "SELECT state = 'paused' AND control_requested IS NULL FROM jobs WHERE id = $jobId;";
      command.Parameters.AddWithValue("$jobId", jobId);
      if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1)
      {
        ApplyDerivedJobState(command, jobId, startedAt);
      }
    }
  }

  private static IReadOnlyList<string> ReadPendingJobIds(SqliteCommand command, IReadOnlyList<string> jobIds)
  {
    if (jobIds.Count == 0)
    {
      return Array.Empty<string>();
    }

    command.Parameters.Clear();
    var parameters = new List<string>();
    for (var index = 0; index < jobIds.Count; index++)
    {
      var parameterName = $"$pendingJob{index}";
      parameters.Add(parameterName);
      command.Parameters.AddWithValue(parameterName, jobIds[index]);
    }

    command.CommandText = $"SELECT id FROM jobs WHERE state = 'pending' AND id IN ({string.Join(", ", parameters)});";
    var pending = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      pending.Add(reader.GetString(0));
    }

    return pending;
  }

  private PipelineParallelismProfileDefinition ResolveCachedProfile(string profile) =>
      profileDefinitionsByName.GetOrAdd(profile, parallelismProfileResolver.ResolveProfile);

  private void FailRunningSubtask(string subtaskId, string message)
  {
    using var connection = OpenConnection();
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var ctx = new PipelineWriteContext(connection, transaction, jobPlans, storeSettings, utcNow());
    PipelineItemStore.FailSubtask(ctx, subtaskId, message);
    ctx.FlushRequest();
    transaction.Commit();
    PublishControlChanges(ctx);
  }

  private void ApplyDerivedJobState(SqliteCommand command, string jobId, string changedAt)
  {
    var state = PipelineItemStore.ApplyDerivedJobState(command, jobId, changedAt);
    if (state is not null && PipelineJobStateValues.IsTerminal(state))
    {
      JobEnded(jobId);
    }
  }

  /// <summary>
  /// Raised when a job reached a final state, with its id. It may be raised before the write that ends the job is
  /// committed, and on the scheduler's own threads: a listener hands the work on and reads the job's state itself.
  /// </summary>
  public event Action<string>? JobReachedEnd;

  private void JobEnded(string jobId)
  {
    jobPlans.Evict(jobId);
    preparedJobs.TryRemove(jobId, out _);
    if (budgetedJobIds.TryRemove(jobId, out _))
    {
      laneBudget.ClearJobLimit(jobId);
    }
    foreach (var entry in subtaskSlowdowns.ToArray())
    {
      if (string.Equals(entry.Value.JobId, jobId, StringComparison.Ordinal))
      {
        subtaskSlowdowns.TryRemove(entry.Key, out _);
      }
    }

    try
    {
      JobReachedEnd?.Invoke(jobId);
    }
    catch (Exception ex)
    {
      loopErrorHandler(ex);
    }
  }

  /// <summary>
  /// Asks the stages of a job that open something slow for their first batch
  /// (<see cref="IPreparedStageExecutor"/>) to open it now, on pool threads, once per job: a model
  /// session then opens while the job's first files are read, not after its first tier is made.
  /// </summary>
  private void PrepareStages(PipelineJobPlan plan)
  {
    if (!preparedJobs.TryAdd(plan.JobId, 0))
    {
      return;
    }

    foreach (var subtaskId in plan.SubtaskIds)
    {
      if (executorRegistry?.FindExecutor(plan.For(subtaskId).StageId) is IPreparedStageExecutor prepared)
      {
        _ = Task.Run(() =>
        {
          using var _ = PipelineSqlite.BeginBackgroundScope();
          try
          {
            prepared.Prepare();
          }
          catch (Exception ex)
          {
            loopErrorHandler(ex);
          }
        });
      }
    }
  }

  private TimeSpan LeaseDurationFor(PipelineExecutionClass executionClass)
  {
    if (options.LeaseDurations is not null && options.LeaseDurations.TryGetValue(executionClass, out var configured))
    {
      return configured;
    }

    return DefaultLeaseDurations[executionClass];
  }

  private static string FormatUtc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

  private sealed record SubtaskSlowdown(string JobId, string Kind, string Text, string Since);

  private sealed record SchedulerBudgets(int SubtaskSlots, int ConvergenceBudget);

  private sealed record RestartRecoveryJob(string JobId, string State);

  private sealed class RestartRecoveryJobStats
  {
    public RestartRecoveryJobStats(string jobId, string state)
    {
      JobId = jobId;
      State = state;
      RecoveredState = state;
    }

    public string JobId { get; }

    public string State { get; }

    public string RecoveredState { get; set; }

    public int ExpiredLeaseItemCount { get; set; }

    public int QueuedItemCount { get; set; }

    public int DeferredActiveItemCount { get; set; }

    /// <summary>The subtasks whose counters were counted again from their rows.</summary>
    public int RecountedSubtaskCount { get; init; }

    public bool StateTransitionRecovered { get; set; }

    public bool HasRecoveryWork => ExpiredLeaseItemCount > 0 || QueuedItemCount > 0 || DeferredActiveItemCount > 0 || RecountedSubtaskCount > 0 || State == "paused" || StateTransitionRecovered;
  }

  private sealed record EngineRow(
      string SubtaskId,
      string JobId,
      StageId StageId,
      string State,
      string? Control,
      int Ready,
      int Queued,
      int Active,
      string JobState);

  private sealed record EngineRows(IReadOnlyDictionary<string, EngineRow> Running, IReadOnlyDictionary<string, string> States);

  /// <summary>One subtask of an unfinished job as a round of turns reads it.</summary>
  private sealed record DispatchRow(
      string SubtaskId,
      string JobId,
      string State,
      string? Control,
      string CreatedAt,
      int ReadyItems,
      bool InFlight,
      bool HasReady,
      string JobState,
      string Profile,
      int? JobSubtaskSlots,
      int? JobConvergenceBudget);
}
