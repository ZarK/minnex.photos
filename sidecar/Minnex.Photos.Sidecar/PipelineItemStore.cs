// All item-queue SQL of the pipeline engine. Every statement runs on the command a
// PipelineWriteContext hands out, inside the caller's write transaction. Counter changes are
// collected as deltas from the rows that actually changed and written once per request.

namespace Minnex.Photos.Sidecar;

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

/// <summary>Engine settings the item store needs.</summary>
internal sealed record PipelineStoreSettings(
    string WorkerId,
    Func<PipelineExecutionClass, TimeSpan> LeaseDuration,
    int CheckpointCompletedItemInterval,
    double CheckpointIntervalSeconds,
    Func<StageId, int> ConvergenceThreshold,
    Action<IReadOnlyCollection<string>>? OnGoneItemsForgotten = null);

/// <summary>The claim guard row of a subtask and its job.</summary>
internal sealed record SubtaskGuard(string State, string? Control, int Ready, int Queued, int Active, string JobState);

/// <summary>Cached state of a subtask inside one write transaction.</summary>
internal sealed record SubtaskStatus(string JobId, string State, string? Control);

/// <summary>The identity a source item carries into every subtask of its job.</summary>
internal readonly record struct PipelineItemIdentity(int ItemIndex, string? FilePath, string? DiscoveredFileId, string? MinnexItemId);

internal enum ItemOutcomeKind
{
  Completed,
  Failed,
  Blocked,

  /// <summary>Completed without running: a stage that runs once per photo left a file copy to its photo.</summary>
  Skipped,
}

/// <summary>Where the downstream rows made for an item leave it a ready row, from the least to the most.</summary>
internal enum PromotedRows
{
  /// <summary>Nowhere: the item may have finished.</summary>
  None,

  /// <summary>Only in whole-library steps that are not the photo's own: its own steps may have ended.</summary>
  Learning,

  /// <summary>In one of the photo's own steps (<see cref="PipelineJobPlan.PhotoSubtaskIds"/>).</summary>
  PhotoStep,
}

/// <summary>
/// State of one engine write transaction: cached commands and subtask states, the counter deltas
/// of the request being applied, and the signals to publish after COMMIT.
/// </summary>
internal sealed class PipelineWriteContext : IDisposable
{
  private readonly SqliteConnection connection;
  private readonly SqliteTransaction transaction;
  private readonly Dictionary<string, SqliteCommand> commands;
  private readonly bool ownsCommands;
  private readonly Dictionary<string, SubtaskStatus> statuses = new(StringComparer.Ordinal);
  private readonly List<string> touched = new();
  private readonly HashSet<string> touchedSet = new(StringComparer.Ordinal);
  private readonly HashSet<(string JobId, int ItemIndex)> counted = new();
  private readonly Dictionary<string, int> readyAfter = new(StringComparer.Ordinal);
  private RequestScope scope = new();
  private SqliteCommand? scratch;
  private SqliteCommand? planCommand;

  public PipelineWriteContext(
      SqliteConnection connection,
      SqliteTransaction transaction,
      PipelineJobPlanCache plans,
      PipelineStoreSettings settings,
      DateTimeOffset now,
      Dictionary<string, SqliteCommand>? commandCache = null)
  {
    this.connection = connection;
    this.transaction = transaction;
    Plans = plans;
    Settings = settings;
    NowValue = now;
    Now = PipelineStateSerialization.FormatUtc(now);
    ownsCommands = commandCache is null;
    commands = commandCache ?? new Dictionary<string, SqliteCommand>(StringComparer.Ordinal);
  }

  public PipelineJobPlanCache Plans { get; }

  public PipelineStoreSettings Settings { get; }

  public DateTimeOffset NowValue { get; }

  public string Now { get; }

  /// <summary>Subtasks that received ready rows, with their ready count after COMMIT.</summary>
  public Dictionary<string, int> Signals { get; } = new(StringComparer.Ordinal);

  public bool WakeRequested { get; private set; }

  public List<(StageId StageId, StageId ProviderId, TimeSpan? RetryAfter)> RateLimits { get; } = new();

  public HashSet<string> TerminalJobs { get; } = new(StringComparer.Ordinal);

  public bool RowsChanged { get; private set; }

  /// <summary>A cached command for one statement, bound to this transaction, without parameters.</summary>
  public SqliteCommand Command(string sql)
  {
    if (!commands.TryGetValue(sql, out var command))
    {
      command = connection.CreateCommand();
      command.CommandText = sql;
      commands[sql] = command;
    }

    command.Transaction = transaction;
    command.Parameters.Clear();
    return command;
  }

  /// <summary>A free command for executor commits and one-off statements.</summary>
  public SqliteCommand Scratch()
  {
    scratch ??= connection.CreateCommand();
    scratch.Transaction = transaction;
    scratch.Parameters.Clear();
    scratch.CommandText = string.Empty;
    return scratch;
  }

  public PipelineJobPlan Plan(string jobId)
  {
    planCommand ??= connection.CreateCommand();
    planCommand.Transaction = transaction;
    return Plans.Get(planCommand, jobId);
  }

  public SubtaskStatus Status(string subtaskId)
  {
    if (statuses.TryGetValue(subtaskId, out var status))
    {
      return status;
    }

    var command = Command("SELECT job_id, state, control_requested FROM job_subtasks WHERE id = $subtaskId;");
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read())
      {
        throw new InvalidOperationException($"Subtask '{subtaskId}' was not found.");
      }

      status = new SubtaskStatus(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    statuses[subtaskId] = status;
    return status;
  }

  public void SetStatus(string subtaskId, SubtaskStatus status) => statuses[subtaskId] = status;

  public void Touch(string subtaskId)
  {
    if (touchedSet.Add(subtaskId))
    {
      touched.Add(subtaskId);
    }
  }

  public bool IsCounted(string jobId, int itemIndex) => counted.Contains((jobId, itemIndex));

  public void MarkCounted(string jobId, int itemIndex)
  {
    if (counted.Add((jobId, itemIndex)))
    {
      scope.CountedAdded.Add((jobId, itemIndex));
    }
  }

  public SubtaskDelta Delta(string subtaskId)
  {
    if (!scope.Subtasks.TryGetValue(subtaskId, out var delta))
    {
      delta = new SubtaskDelta();
      scope.Subtasks[subtaskId] = delta;
    }

    return delta;
  }

  public JobDelta JobCounters(string jobId)
  {
    if (!scope.Jobs.TryGetValue(jobId, out var delta))
    {
      delta = new JobDelta();
      scope.Jobs[jobId] = delta;
    }

    return delta;
  }

  /// <summary>
  /// Adds occurrences of a warning, aggregated per (subtask, type, message). Each occurrence adds
  /// to the warning row and to the job's warning count; the details of the first
  /// <see cref="WarningDelta.MaxDetails"/> occurrences are kept.
  /// </summary>
  public void AddWarning(string jobId, string subtaskId, string warningType, string message, int itemCount, EventPriority priority, IReadOnlyList<object> details)
  {
    JobCounters(jobId).WarningCount += itemCount;
    var key = (jobId, subtaskId, warningType, message);
    if (!scope.Warnings.TryGetValue(key, out var warning))
    {
      warning = new WarningDelta { Priority = priority };
      scope.Warnings[key] = warning;
    }

    warning.ItemCount += itemCount;
    foreach (var occurrence in details)
    {
      if (warning.Details.Count >= WarningDelta.MaxDetails)
      {
        break;
      }

      warning.Details.Add(occurrence);
    }
  }

  public void AddFailure(string jobId, string subtaskId, string itemId, string message, string errorStack)
  {
    if (!scope.Failures.TryGetValue(subtaskId, out var failure))
    {
      scope.Failures[subtaskId] = new FailureDelta { JobId = jobId, ItemId = itemId, Message = message, ErrorStack = errorStack, Count = 1 };
      return;
    }

    failure.Count++;
  }

  public void RecordRateLimit(StageId stageId, StageId providerId, TimeSpan? retryAfter) => scope.RateLimits.Add((stageId, providerId, retryAfter));

  public void RequestWake() => scope.Wake = true;

  public void MarkRowsChanged() => scope.RowsChanged = true;

  public void MarkJobTerminal(string jobId) => scope.TerminalJobs.Add(jobId);

  /// <summary>
  /// Runs <paramref name="action"/> after this transaction commits, unless the current request's
  /// savepoint rolls back first.
  /// </summary>
  public void RunAfterCommit(Action action) => scope.AfterCommit.Add(action);

  /// <summary>The actions of every applied request, to run once the transaction committed.</summary>
  public List<Action> AfterCommitActions { get; } = new();

  /// <summary>The ready count a subtask had after the last flush that changed it, if any.</summary>
  public int? ReadyAfter(string subtaskId) => readyAfter.TryGetValue(subtaskId, out var value) ? value : null;

  /// <summary>Writes the counter deltas, warnings and error events of the current request.</summary>
  public void FlushRequest()
  {
    foreach (var (subtaskId, delta) in scope.Subtasks)
    {
      if (delta.IsEmpty)
      {
        continue;
      }

      var ready = PipelineItemStore.WriteSubtaskDelta(this, subtaskId, delta);
      readyAfter[subtaskId] = ready;
      if (delta.NewReady > 0 && ready > 0)
      {
        scope.SignalSubtasks.Add(subtaskId);
      }
    }

    foreach (var ((jobId, subtaskId, warningType, message), warning) in scope.Warnings)
    {
      PipelineItemStore.WriteWarning(this, jobId, subtaskId, warningType, message, warning);
    }

    foreach (var (jobId, delta) in scope.Jobs)
    {
      PipelineItemStore.WriteJobDelta(this, jobId, delta);
    }

    foreach (var (subtaskId, failure) in scope.Failures)
    {
      PipelineJobEventStore.InsertError(Scratch(), failure.JobId, subtaskId, failure.Message, new
      {
        itemId = failure.ItemId,
        errorStack = failure.ErrorStack,
        failedCount = failure.Count,
      }, Now);
    }

    foreach (var subtaskId in scope.SignalSubtasks)
    {
      Signals[subtaskId] = readyAfter.TryGetValue(subtaskId, out var ready) ? ready : 1;
    }

    RateLimits.AddRange(scope.RateLimits);
    AfterCommitActions.AddRange(scope.AfterCommit);
    TerminalJobs.UnionWith(scope.TerminalJobs);
    WakeRequested |= scope.Wake;
    RowsChanged |= scope.RowsChanged;
    scope = new RequestScope();
  }

  /// <summary>Drops everything the current request recorded after its savepoint rolled back.</summary>
  public void DiscardRequest()
  {
    foreach (var key in scope.CountedAdded)
    {
      counted.Remove(key);
    }

    statuses.Clear();
    readyAfter.Clear();
    scope = new RequestScope();
  }

  /// <summary>Runs <see cref="PipelineItemStore.CompleteIfDone"/> for every subtask this transaction touched.</summary>
  public void CompleteTouchedSubtasks()
  {
    for (var index = 0; index < touched.Count; index++)
    {
      PipelineItemStore.CompleteIfDone(this, touched[index]);
    }

    FlushRequest();
  }

  public void Dispose()
  {
    scratch?.Dispose();
    planCommand?.Dispose();
    if (ownsCommands)
    {
      foreach (var command in commands.Values)
      {
        command.Dispose();
      }
    }
  }

  internal sealed class SubtaskDelta
  {
    public int Total;
    public int Ready;
    public int Queued;
    public int Active;
    public int Completed;
    public int Failed;
    public int Blocked;
    public int NewReady;
    public string? LastCompletedItemId;
    public int LastCompletedItemIndex = -1;
    public Dictionary<string, int> BlockedReasons { get; } = new(StringComparer.Ordinal);

    public bool IsEmpty => Total == 0 && Ready == 0 && Queued == 0 && Active == 0 && Completed == 0 && Failed == 0 && Blocked == 0;

    public void RecordCompleted(string itemId, int itemIndex)
    {
      Completed++;
      if (itemIndex >= LastCompletedItemIndex)
      {
        LastCompletedItemIndex = itemIndex;
        LastCompletedItemId = itemId;
      }
    }
  }

  internal sealed class JobDelta
  {
    public int CompletedItems;
    public int FailedItems;
    public int ErrorCount;
    public int WarningCount;
  }

  internal sealed class WarningDelta
  {
    /// <summary>The most occurrence details one aggregated warning keeps.</summary>
    public const int MaxDetails = 50;

    public int ItemCount;
    public EventPriority Priority;

    public List<object> Details { get; } = new();
  }

  private sealed class FailureDelta
  {
    public required string JobId { get; init; }

    public required string ItemId { get; init; }

    public required string Message { get; init; }

    public required string ErrorStack { get; init; }

    public int Count;
  }

  private sealed class RequestScope
  {
    public Dictionary<string, SubtaskDelta> Subtasks { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, JobDelta> Jobs { get; } = new(StringComparer.Ordinal);

    public Dictionary<(string JobId, string SubtaskId, string WarningType, string Message), WarningDelta> Warnings { get; } = new();

    public Dictionary<string, FailureDelta> Failures { get; } = new(StringComparer.Ordinal);

    public List<(string JobId, int ItemIndex)> CountedAdded { get; } = new();

    public HashSet<string> SignalSubtasks { get; } = new(StringComparer.Ordinal);

    public List<(StageId StageId, StageId ProviderId, TimeSpan? RetryAfter)> RateLimits { get; } = new();

    public HashSet<string> TerminalJobs { get; } = new(StringComparer.Ordinal);

    public List<Action> AfterCommit { get; } = new();

    public bool Wake;

    public bool RowsChanged;
  }
}

internal static class PipelineItemStore
{
  private const string GuardSql = """
      SELECT job_subtasks.state, job_subtasks.control_requested, job_subtasks.ready_items, job_subtasks.queued_items, job_subtasks.active_items, jobs.state
      FROM job_subtasks
      INNER JOIN jobs ON jobs.id = job_subtasks.job_id
      WHERE job_subtasks.id = $subtaskId;
      """;

  private const string ClaimSql = """
      UPDATE job_subtask_items
      SET state = 'queued', leased_at = $now, leased_by = $workerId, lease_expires_at = $leaseExpiresAt
      WHERE id IN (
          SELECT id
          FROM job_subtask_items
          WHERE subtask_id = $subtaskId
            AND state = 'ready'
            AND (lease_expires_at IS NULL OR lease_expires_at <= $now)
          ORDER BY item_index
          LIMIT $limit)
      RETURNING id, item_index, file_path, discovered_file_id, minnex_item_id;
      """;

  private const string ActivateSql = """
      UPDATE job_subtask_items
      SET state = 'active', started_at = $now
      WHERE id IN (SELECT value FROM json_each($ids))
        AND state = 'queued'
        AND leased_by = $workerId
        AND leased_at = $leasedAt
      RETURNING id;
      """;

  private const string ReleaseSql = """
      UPDATE job_subtask_items
      SET state = 'ready', leased_at = NULL, leased_by = NULL, lease_expires_at = NULL, started_at = NULL
      WHERE id IN (SELECT value FROM json_each($ids))
        AND state = $sourceState
        AND leased_by = $workerId
        AND leased_at = $leasedAt;
      """;

  private const string LiveSql = """
      SELECT id
      FROM job_subtask_items
      WHERE id IN (SELECT value FROM json_each($ids))
        AND state = 'active'
        AND leased_by = $workerId
        AND leased_at = $leasedAt;
      """;

  private const string ResultGuard = "WHERE id = $itemId AND state = 'active' AND leased_by = $workerId AND leased_at = $leasedAt";

  private const string CompleteItemSql = $"""
      UPDATE job_subtask_items
      SET state = 'completed', output_fields = $outputFields, completed_at = $now,
          leased_at = NULL, leased_by = NULL, lease_expires_at = NULL,
          minnex_item_id = COALESCE($minnexItemId, minnex_item_id)
      {ResultGuard}
      RETURNING item_index, file_path, discovered_file_id, minnex_item_id;
      """;

  private const string FailItemSql = $"""
      UPDATE job_subtask_items
      SET state = 'failed', completed_at = $now, error_message = $errorMessage, error_stack = $errorStack,
          leased_at = NULL, leased_by = NULL, lease_expires_at = NULL
      {ResultGuard}
      RETURNING item_index, file_path, discovered_file_id, minnex_item_id;
      """;

  private const string BlockItemSql = $"""
      UPDATE job_subtask_items
      SET state = 'blocked', completed_at = $now, blocked_reason = $blockedReason,
          leased_at = NULL, leased_by = NULL, lease_expires_at = NULL
      {ResultGuard}
      RETURNING item_index, file_path, discovered_file_id, minnex_item_id;
      """;

  private const string RateLimitItemSql = $"""
      UPDATE job_subtask_items
      SET state = 'ready', started_at = NULL, leased_at = NULL, leased_by = NULL, lease_expires_at = $retryAt
      {ResultGuard};
      """;

  private const string InsertRowSql = """
      INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, discovered_file_id, minnex_item_id, item_index, state, blocked_reason, created_at, completed_at)
      VALUES ($id, $subtaskId, $jobId, $filePath, $discoveredFileId, $minnexItemId, $itemIndex, $state, $blockedReason, $now, $completedAt)
      ON CONFLICT(id) DO NOTHING;
      """;

  private const string RowStateSql = "SELECT state FROM job_subtask_items WHERE id = $id;";

  private const string InsertSkippedRowSql = """
      INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, discovered_file_id, minnex_item_id, item_index, state, output_fields, created_at, completed_at)
      VALUES ($id, $subtaskId, $jobId, $filePath, $discoveredFileId, $minnexItemId, $itemIndex, 'completed', $outputFields, $now, $now)
      ON CONFLICT(id) DO NOTHING;
      """;

  private const string CopyDecisionSql = "SELECT state, minnex_item_id, output_fields FROM job_subtask_items WHERE id = $id;";

  /// <summary>The output of a row a stage that runs once per photo completed without running, for a file copy left to its photo.</summary>
  private static readonly string SkippedCopyOutput = JsonSerializer.Serialize(new Dictionary<string, string> { ["skipped"] = CopyDecisions.Copy });

  private const string PendingRevisionSql = """
      SELECT 1 FROM discovered_files AS d
      JOIN file_copy_revisions AS r ON r.id = d.revision_id
      WHERE d.id = $discoveredFileId AND r.state = 'pending';
      """;

  private const string SourceItemRowsSql = """
      SELECT subtask_id, state
      FROM job_subtask_items
      WHERE id IN (SELECT value FROM json_each($ids));
      """;

  private const string SubtaskDeltaSql = """
      UPDATE job_subtasks
      SET total_items = total_items + $total,
          ready_items = ready_items + $ready,
          queued_items = queued_items + $queued,
          active_items = active_items + $active,
          completed_items = completed_items + $completed,
          failed_items = failed_items + $failed,
          blocked_items = blocked_items + $blocked,
          blocked_reasons = COALESCE($blockedReasons, blocked_reasons),
          last_checkpoint = CASE
              WHEN $completed > 0 AND (
                  ((completed_items + $completed) / $checkpointCompletedItemInterval) > (completed_items / $checkpointCompletedItemInterval)
                  OR (last_checkpoint IS NULL AND ((julianday($now) - julianday(created_at)) * 86400.0) >= $checkpointIntervalSeconds)
                  OR (last_checkpoint IS NOT NULL AND ((julianday($now) - julianday(json_extract(last_checkpoint, '$.checkpointedAt'))) * 86400.0) >= $checkpointIntervalSeconds))
              THEN json_object(
                  'checkpointedAt', $now,
                  'lastCompletedItemId', $lastCompletedItemId,
                  'lastCompletedItemIndex', $lastCompletedItemIndex,
                  'counts', json_object(
                      'total', total_items + $total,
                      'ready', ready_items + $ready,
                      'queued', queued_items + $queued,
                      'active', active_items + $active,
                      'completed', completed_items + $completed,
                      'failed', failed_items + $failed,
                      'blocked', blocked_items + $blocked),
                  'timing', json_object(
                      'createdAt', created_at,
                      'elapsedMilliseconds', max(0, round((julianday($now) - julianday(created_at)) * 86400000.0))))
              ELSE last_checkpoint
          END
      WHERE id = $subtaskId
      RETURNING ready_items;
      """;

  private const string JobDeltaSql = """
      UPDATE jobs
      SET completed_items = completed_items + $completedItems,
          failed_items = failed_items + $failedItems,
          error_count = error_count + $errorCount,
          warning_count = warning_count + $warningCount
      WHERE id = $jobId;
      """;

  private const string FindWarningSql = """
      SELECT id, details
      FROM job_warnings
      WHERE job_id = $jobId AND subtask_id = $subtaskId AND warning_type = $warningType AND message = $message
      LIMIT 1;
      """;

  private const string UpdateWarningSql = """
      UPDATE job_warnings
      SET item_count = item_count + $itemCount, created_at = $now, priority = $priority, details = $details
      WHERE id = $id;
      """;

  private const string InsertWarningSql = """
      INSERT INTO job_warnings (job_id, subtask_id, warning_type, priority, message, item_count, details, created_at)
      VALUES ($jobId, $subtaskId, $warningType, $priority, $message, $itemCount, $details, $now);
      """;

  private const string CompletionRowSql = """
      SELECT job_subtasks.state, job_subtasks.total_items, job_subtasks.ready_items, job_subtasks.queued_items, job_subtasks.active_items,
             job_subtasks.completed_items, job_subtasks.failed_items, job_subtasks.blocked_items,
             job_subtasks.control_requested, job_subtasks.job_id, jobs.control_requested
      FROM job_subtasks
      INNER JOIN jobs ON jobs.id = job_subtasks.job_id
      WHERE job_subtasks.id = $subtaskId;
      """;

  private const string RenewSql = """
      UPDATE job_subtask_items
      SET lease_expires_at = $leaseExpiresAt
      WHERE id IN (SELECT value FROM json_each($ids))
        AND state IN ('queued', 'active')
        AND leased_by = $workerId;
      """;

  internal const string ReclaimSql = """
      UPDATE job_subtask_items INDEXED BY idx_items_leased
      SET state = 'ready', leased_at = NULL, leased_by = NULL, lease_expires_at = NULL, started_at = NULL
      WHERE state IN ('queued', 'active')
        AND lease_expires_at IS NOT NULL
        AND lease_expires_at <= $now
        AND state = $sourceState
        AND subtask_id IN (
            SELECT job_subtasks.id
            FROM job_subtasks
            INNER JOIN jobs ON jobs.id = job_subtasks.job_id
            WHERE job_subtasks.state = 'running' AND jobs.state <> 'paused')
      RETURNING subtask_id;
      """;

  public static bool IsTerminalSubtaskState(string state) =>
      state is "completed" or "completed_with_errors" or "failed" or "cancelled" or "skipped";

  /// <summary>
  /// The reasons a model stage blocks a photo with while its model cannot be loaded. Such a photo is not finished:
  /// <see cref="ReopenWithoutModel"/> takes it up again once the job runs.
  /// </summary>
  internal static readonly IReadOnlySet<string> ModelUnavailableReasons = new HashSet<string>(StringComparer.Ordinal)
  {
    AiResults.ImageModelNotInstalledReason,
    AiResults.ImageModelDamagedReason,
    DetectFacesStageExecutor.ModelsNotInstalledReason,
    DetectFacesStageExecutor.ModelsFailedReason,
    DetectPetsStageExecutor.ModelsNotInstalledReason,
    DetectPetsStageExecutor.ModelsFailedReason,
    ReadFacesStageExecutor.ModelFailedReason,
    TextReaders.ModelsNotInstalledReason,
    AiResults.ModelRuntimeWaitingReason,
  };

  /// <summary>
  /// Takes up again the photos of a job that a model stage ended without its model: blocked for a reason of
  /// <see cref="ModelUnavailableReasons"/>, or read by the sensitivity detector while it was not installed. The row of that
  /// stage is ready again, and the photo's ended rows in every open stage after it are taken out, so the photo goes
  /// through them again as its new results arrive. Stages that have ended keep their rows. Returns the rows made ready.
  /// </summary>
  public static int ReopenWithoutModel(SqliteCommand command, PipelineJobPlan plan)
  {
    command.Parameters.Clear();
    command.CommandText = $"""
        SELECT i.subtask_id, i.item_index
        FROM job_subtasks AS s
        CROSS JOIN job_subtask_items AS i INDEXED BY idx_items_blocked_reason
            ON i.subtask_id = s.id AND i.state = 'blocked' AND i.blocked_reason IN (SELECT value FROM json_each($reasons))
        WHERE s.job_id = $jobId
          AND s.state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled', 'skipped')
          AND s.blocked_items > 0
        UNION
        SELECT i.subtask_id, i.item_index
        FROM job_subtasks AS s
        CROSS JOIN job_subtask_items AS i INDEXED BY idx_items_without_sensitivity_model
            ON i.subtask_id = s.id AND i.state = 'completed' AND i.output_fields LIKE '%not_installed%'
        WHERE s.job_id = $jobId
          AND s.stage_id = $sensitivityStage
          AND s.state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled', 'skipped')
          AND json_extract(i.output_fields, '$.{AiStages.SensitivityDetectorScoreField.Value}') = $notInstalled;
        """;
    command.Parameters.AddWithValue("$jobId", plan.JobId);
    command.Parameters.AddWithValue("$reasons", JsonSerializer.Serialize(ModelUnavailableReasons));
    command.Parameters.AddWithValue("$sensitivityStage", AiStages.DetectSensitivityStageId.Value);
    command.Parameters.AddWithValue("$notInstalled", DetectSensitivityStageExecutor.NotInstalledOutput);
    var roots = new List<(string SubtaskId, int ItemIndex)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        roots.Add((reader.GetString(0), reader.GetInt32(1)));
      }
    }

    if (roots.Count == 0)
    {
      return 0;
    }

    // The open stages after each stage, once per job.
    var open = new HashSet<string>(StringComparer.Ordinal);
    command.Parameters.Clear();
    command.CommandText = "SELECT id FROM job_subtasks WHERE job_id = $jobId AND state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled', 'skipped');";
    command.Parameters.AddWithValue("$jobId", plan.JobId);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        open.Add(reader.GetString(0));
      }
    }

    var after = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    HashSet<string> After(string subtaskId)
    {
      if (!after.TryGetValue(subtaskId, out var found))
      {
        found = new HashSet<string>(StringComparer.Ordinal);
        var next = new Stack<string>(plan.For(subtaskId).Downstream.Select(edge => edge.SubtaskId));
        while (next.TryPop(out var downstream))
        {
          if (found.Add(downstream))
          {
            foreach (var edge in plan.For(downstream).Downstream)
            {
              next.Push(edge.SubtaskId);
            }
          }
        }

        found.IntersectWith(open);
        after[subtaskId] = found;
      }

      return found;
    }

    var reopened = roots.Select(root => PipelineItemIds.For(root.SubtaskId, root.ItemIndex)).ToHashSet(StringComparer.Ordinal);
    var takenOut = roots.SelectMany(root => After(root.SubtaskId).Select(downstream => PipelineItemIds.For(downstream, root.ItemIndex)))
        .Where(id => !reopened.Contains(id))
        .ToHashSet(StringComparer.Ordinal);
    command.Parameters.Clear();
    command.CommandText = """
        DELETE FROM job_subtask_items WHERE id IN (SELECT value FROM json_each($takenOut)) AND state NOT IN ('ready', 'queued', 'active');
        UPDATE job_subtask_items
        SET state = 'ready', blocked_reason = NULL, output_fields = NULL, started_at = NULL, completed_at = NULL,
            leased_at = NULL, leased_by = NULL, lease_expires_at = NULL, error_message = NULL, error_stack = NULL
        WHERE id IN (SELECT value FROM json_each($reopened));
        """;
    command.Parameters.AddWithValue("$takenOut", JsonSerializer.Serialize(takenOut));
    command.Parameters.AddWithValue("$reopened", JsonSerializer.Serialize(reopened));
    command.ExecuteNonQuery();
    foreach (var subtaskId in roots.Select(root => root.SubtaskId).Concat(roots.SelectMany(root => After(root.SubtaskId))).Distinct(StringComparer.Ordinal))
    {
      Recount(command, subtaskId);
    }

    return reopened.Count;
  }

  /// <summary>
  /// The one claimability rule, used by the claim guard and by the dispatcher's missed-wakeup
  /// guard: the subtask runs without a control request in a running job, a convergence stage has
  /// reached its threshold or has only terminal upstreams, and the in-flight count is below the
  /// runner's in-flight cap (<see cref="InFlightCap"/>).
  /// </summary>
  public static bool IsClaimable(SubtaskGuard row, PipelineStagePlan stage, StageLaneProfile profile, int allowedLanes, int convergenceThreshold, bool upstreamsTerminal) =>
      row.State == "running"
      && row.Control is null
      && row.JobState == "running"
      && (stage.ExecutionClass != PipelineExecutionClass.ConvergenceSweep || row.Ready >= convergenceThreshold || upstreamsTerminal)
      && row.Queued + row.Active < InFlightCap(profile, allowedLanes);

  public static int ClaimCapacity(SubtaskGuard row, StageLaneProfile profile, int allowedLanes) =>
      (int)Math.Max(0, Math.Min(int.MaxValue, InFlightCap(profile, allowedLanes) - row.Queued - row.Active));

  /// <summary>
  /// Two batches per lane: every lane can execute one batch and hold the next one claimed ahead.
  /// The profile's batch size is the most a lane claims, so the cap also holds while a per-item
  /// runner claims fewer.
  /// </summary>
  private static long InFlightCap(StageLaneProfile profile, int allowedLanes) =>
      2L * Math.Max(0, allowedLanes) * Math.Max(1, profile.BatchSize);

  /// <summary>
  /// One lane cycle: live check and persistence of the finished batch, release of unresulted
  /// and handed-back items, activation of the batch the lane starts, and the claim ahead.
  /// </summary>
  public static LaneCycleResult ApplyLaneCycle(PipelineWriteContext ctx, LaneCycleRequest request)
  {
    var runner = request.Runner;
    var plan = ctx.Plan(runner.JobId);
    var stage = plan.For(runner.SubtaskId);
    ctx.Touch(runner.SubtaskId);
    if (request.Finished is { } finished)
    {
      PersistFinished(ctx, plan, stage, finished, request.Commit);
    }

    if (request.Release is { } release)
    {
      Release(ctx, runner.SubtaskId, release.Items.Select(item => item.ItemId).ToArray(), "queued", release.LeasedAt);
    }

    SubtaskGuard? guard = null;
    IReadOnlyCollection<string> activated = Array.Empty<string>();
    if (request.Activate is { } activate)
    {
      guard = ReadGuard(ctx, runner.SubtaskId);
      var ids = activate.Items.Select(item => item.ItemId).ToArray();
      if (guard.State == "running")
      {
        activated = Activate(ctx, runner.SubtaskId, ids, activate.LeasedAt);
      }
      else
      {
        Release(ctx, runner.SubtaskId, ids, "queued", activate.LeasedAt);
      }
    }

    ClaimedBatch? claimed = null;
    if (request.ClaimLimit > 0)
    {
      guard ??= ReadGuard(ctx, runner.SubtaskId);
      claimed = Claim(ctx, plan, stage, runner, guard, request.ClaimLimit);
    }

    ctx.FlushRequest();
    var readyAfter = ctx.ReadyAfter(runner.SubtaskId) ?? guard?.Ready ?? ReadReady(ctx, runner.SubtaskId);
    return new LaneCycleResult(claimed, readyAfter, activated);
  }

  /// <summary>The persistence of a finished batch whose result delegate failed: every finished item fails.</summary>
  public static LaneCycleRequest AsPersistenceFailure(LaneCycleRequest request, Exception exception)
  {
    if (request.Finished is not { } finished)
    {
      return request;
    }

    var message = $"Result persistence failed: {exception.Message}";
    var results = finished.Items
        .Select(item => new StageItemResult(item.ItemId, new StageExecutionResult(Success: false, ErrorMessage: message, ErrorStack: exception.StackTrace)))
        .ToArray();
    return request with { Commit = StageBatch.Results(results) };
  }

  private static void PersistFinished(PipelineWriteContext ctx, PipelineJobPlan plan, PipelineStagePlan stage, ClaimedBatch finished, StageBatchCommit? commit)
  {
    var ids = finished.Items.Select(item => item.ItemId).ToArray();
    var command = ctx.Command(LiveSql);
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    command.Parameters.AddWithValue("$workerId", ctx.Settings.WorkerId);
    command.Parameters.AddWithValue("$leasedAt", finished.LeasedAt);
    var live = new HashSet<string>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        live.Add(reader.GetString(0));
      }
    }

    // A lane reads as soon as its batch is claimed, while the writer still starts it: what went
    // since the claim it may have read as it was.
    var sweep = stage.ExecutionClass == PipelineExecutionClass.ConvergenceSweep;
    if (live.Count != ids.Length || commit is null || (sweep && GoneMinnexItemRows.TakenOutSince(ctx.Scratch(), finished.LeasedAt)))
    {
      // A lost lease skips the domain writes and reprocesses the batch; a stopped lane hands its
      // unresulted items back. A sweep that read the library before an undone import took photos
      // out writes nothing for them: it runs again.
      Release(ctx, stage.SubtaskId, ids.Where(live.Contains).ToArray(), "active", finished.LeasedAt);
      return;
    }

    // No commit leaves rows of a minnex item merged away after its lane read it; the merges the
    // commit makes itself come after the last one read here.
    var lastMerge = GoneMinnexItemRows.LastMergeSince(ctx.Scratch(), finished.LeasedAt);
    var written = commit(ctx.Scratch());
    IReadOnlyList<string> forgotten = Array.Empty<string>();
    var results = lastMerge is null ? written : GoneMinnexItemRows.AfterStageCommit(ctx.Scratch(), finished.Items, finished.LeasedAt, sweep, lastMerge, written, out forgotten);
    if (forgotten.Count > 0 && ctx.Settings.OnGoneItemsForgotten is { } onForgotten)
    {
      var idsToForget = forgotten;
      ctx.RunAfterCommit(() => onForgotten(idsToForget));
    }
    var resultsById = new Dictionary<string, StageItemResult>(StringComparer.Ordinal);
    foreach (var result in results)
    {
      if (live.Contains(result.ItemId))
      {
        resultsById.TryAdd(result.ItemId, result);
      }
    }

    var unresulted = new List<string>();
    foreach (var item in finished.Items)
    {
      if (resultsById.TryGetValue(item.ItemId, out var result))
      {
        ApplyResult(ctx, plan, stage, item.ItemId, finished.LeasedAt, result.Result);
        if (result.AfterCommit is { } afterCommit)
        {
          ctx.RunAfterCommit(afterCommit);
        }
      }
      else
      {
        unresulted.Add(item.ItemId);
      }
    }

    Release(ctx, stage.SubtaskId, unresulted, "active", finished.LeasedAt);
  }

  private static void ApplyResult(PipelineWriteContext ctx, PipelineJobPlan plan, PipelineStagePlan stage, string itemId, string leasedAt, StageExecutionResult result)
  {
    var delta = ctx.Delta(stage.SubtaskId);
    AddResultWarnings(ctx, plan.JobId, stage.SubtaskId, result.Warnings);
    if (result.ProviderRateLimit is { } rateLimit)
    {
      var retryAt = rateLimit.RetryAfter is { } retryAfter && retryAfter > TimeSpan.Zero
          ? PipelineStateSerialization.FormatUtc(ctx.NowValue.Add(retryAfter))
          : null;
      var rateLimited = ctx.Command(RateLimitItemSql);
      AddResultGuard(rateLimited, ctx, itemId, leasedAt);
      rateLimited.Parameters.AddWithValue("$retryAt", retryAt is null ? DBNull.Value : retryAt);
      if (rateLimited.ExecuteNonQuery() == 1)
      {
        ctx.MarkRowsChanged();
        delta.Active--;
        delta.Ready++;
        ctx.RecordRateLimit(stage.StageId, rateLimit.ProviderId, rateLimit.RetryAfter);
        ctx.AddWarning(
            plan.JobId,
            stage.SubtaskId,
            "provider_rate_limited",
            $"Provider '{rateLimit.ProviderId.Value}' returned a rate-limit response; scheduler backed off without failing the item.",
            1,
            EventPriority.High,
            Occurrence(new
            {
              resource = "provider",
              providerId = rateLimit.ProviderId.Value,
              retryAfterMilliseconds = rateLimit.RetryAfter?.TotalMilliseconds,
              itemId,
            }));
      }

      return;
    }

    ItemOutcomeKind outcome;
    SqliteCommand command;
    if (result.BlockedReason is { } blockedReason)
    {
      outcome = ItemOutcomeKind.Blocked;
      command = ctx.Command(BlockItemSql);
      command.Parameters.AddWithValue("$blockedReason", blockedReason);
    }
    else if (!result.Success)
    {
      outcome = ItemOutcomeKind.Failed;
      command = ctx.Command(FailItemSql);
      command.Parameters.AddWithValue("$errorMessage", result.ErrorMessage ?? "Unknown error");
      command.Parameters.AddWithValue("$errorStack", result.ErrorStack ?? string.Empty);
    }
    else
    {
      outcome = ItemOutcomeKind.Completed;
      command = ctx.Command(CompleteItemSql);
      command.Parameters.AddWithValue("$outputFields", result.OutputFields is null ? DBNull.Value : JsonSerializer.Serialize(result.OutputFields));
      command.Parameters.AddWithValue("$minnexItemId", result.MinnexItemId is null ? DBNull.Value : result.MinnexItemId);
    }

    AddResultGuard(command, ctx, itemId, leasedAt);
    PipelineItemIdentity identity;
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read())
      {
        return;
      }

      identity = ReadIdentity(reader);
    }

    ctx.MarkRowsChanged();
    delta.Active--;
    switch (outcome)
    {
      case ItemOutcomeKind.Blocked:
        delta.Blocked++;
        AddBlockedReason(delta, result.BlockedReason!);
        break;
      case ItemOutcomeKind.Failed:
        delta.Failed++;
        ctx.JobCounters(plan.JobId).ErrorCount++;
        ctx.AddFailure(plan.JobId, stage.SubtaskId, itemId, result.ErrorMessage ?? "Unknown error", result.ErrorStack ?? string.Empty);
        break;
      default:
        delta.RecordCompleted(itemId, identity.ItemIndex);
        if (stage.StageId.Value == ImportArrivals.FeedingStageId
            && result.OutputFields?.ContainsKey(PipelineReferenceStages.ThumbnailPathField.Value) == true
            && (result.MinnexItemId ?? identity.MinnexItemId) is { } previewed)
        {
          // The item joins the job's arrival feed in the transaction that stores its preview.
          ImportArrivals.Arrived(ctx, plan.JobId, previewed);
        }

        break;
    }

    Settle(ctx, plan, stage, identity.ItemIndex, result?.MinnexItemId ?? identity.MinnexItemId, Promote(ctx, plan, stage, identity, outcome, result));
  }

  private static void AddResultGuard(SqliteCommand command, PipelineWriteContext ctx, string itemId, string leasedAt)
  {
    command.Parameters.AddWithValue("$itemId", itemId);
    command.Parameters.AddWithValue("$workerId", ctx.Settings.WorkerId);
    command.Parameters.AddWithValue("$leasedAt", leasedAt);
    command.Parameters.AddWithValue("$now", ctx.Now);
  }

  private static void AddResultWarnings(PipelineWriteContext ctx, string jobId, string subtaskId, IReadOnlyList<StageExecutionWarning>? warnings)
  {
    if (warnings is null)
    {
      return;
    }

    foreach (var warning in warnings)
    {
      ctx.AddWarning(jobId, subtaskId, warning.WarningType, warning.Message, 1, EventPriority.Normal, Occurrence(warning.Details));
    }
  }

  /// <summary>Resource governor warnings count one occurrence each, like item warnings.</summary>
  public static void AddResourceWarnings(PipelineWriteContext ctx, string jobId, string subtaskId, IReadOnlyList<PipelineResourceWarning> warnings)
  {
    foreach (var warning in warnings)
    {
      ctx.AddWarning(jobId, subtaskId, warning.WarningType, warning.Message, 1, warning.Priority, Occurrence(warning.Details));
    }
  }

  private static IReadOnlyList<object> Occurrence(object? details) => details is null ? Array.Empty<object>() : new[] { details };

  private static PipelineItemIdentity ReadIdentity(SqliteDataReader reader) => new(
      reader.GetInt32(0),
      reader.IsDBNull(1) ? null : reader.GetString(1),
      reader.IsDBNull(2) ? null : reader.GetString(2),
      reader.IsDBNull(3) ? null : reader.GetString(3));

  private static void AddBlockedReason(PipelineWriteContext.SubtaskDelta delta, string reason) =>
      delta.BlockedReasons[reason] = delta.BlockedReasons.GetValueOrDefault(reason) + 1;

  public static SubtaskGuard ReadGuard(PipelineWriteContext ctx, string subtaskId)
  {
    var command = ctx.Command(GuardSql);
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    SubtaskGuard row;
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read())
      {
        throw new InvalidOperationException($"Subtask '{subtaskId}' was not found.");
      }

      row = new SubtaskGuard(
          reader.GetString(0),
          reader.IsDBNull(1) ? null : reader.GetString(1),
          reader.GetInt32(2),
          reader.GetInt32(3),
          reader.GetInt32(4),
          reader.GetString(5));
    }

    // Counter changes of the current request are not written yet; the guard sees them.
    var delta = ctx.Delta(subtaskId);
    return row with { Ready = row.Ready + delta.Ready, Queued = row.Queued + delta.Queued, Active = row.Active + delta.Active };
  }

  private static int ReadReady(PipelineWriteContext ctx, string subtaskId)
  {
    var command = ctx.Command("SELECT ready_items FROM job_subtasks WHERE id = $subtaskId;");
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    return Convert.ToInt32(command.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
  }

  private static ClaimedBatch? Claim(PipelineWriteContext ctx, PipelineJobPlan plan, PipelineStagePlan stage, PipelineSubtaskRunner runner, SubtaskGuard guard, int limit)
  {
    // A step claims only while it holds its turn (a whole-library step's sweep turn, or a follow-up's slot); the batch
    // in hand still runs.
    if (!runner.HoldsTurn)
    {
      return null;
    }

    var allowedLanes = runner.AllowedLanes;
    var upstreamsTerminal = stage.ExecutionClass != PipelineExecutionClass.ConvergenceSweep || AllUpstreamsTerminal(ctx, stage);
    if (!IsClaimable(guard, stage, runner.Profile, allowedLanes, ctx.Settings.ConvergenceThreshold(stage.StageId), upstreamsTerminal))
    {
      return null;
    }

    var count = Math.Min(limit, ClaimCapacity(guard, runner.Profile, allowedLanes));
    if (count <= 0)
    {
      return null;
    }

    var command = ctx.Command(ClaimSql);
    command.Parameters.AddWithValue("$now", ctx.Now);
    command.Parameters.AddWithValue("$workerId", ctx.Settings.WorkerId);
    command.Parameters.AddWithValue("$leaseExpiresAt", PipelineStateSerialization.FormatUtc(ctx.NowValue.Add(ctx.Settings.LeaseDuration(stage.ExecutionClass))));
    command.Parameters.AddWithValue("$subtaskId", stage.SubtaskId);
    command.Parameters.AddWithValue("$limit", count);
    var items = new List<PipelineWorkItem>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        items.Add(new PipelineWorkItem(
            reader.GetString(0),
            reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4)));
      }
    }

    if (items.Count == 0)
    {
      return null;
    }

    ctx.MarkRowsChanged();
    var delta = ctx.Delta(stage.SubtaskId);
    delta.Ready -= items.Count;
    delta.Queued += items.Count;
    items.Sort((left, right) => left.ItemIndex.CompareTo(right.ItemIndex));
    return new ClaimedBatch(items, ctx.Now, ctx.NowValue);
  }

  /// <summary>Marks a claimed batch active. Returns the items the lane still held under the batch's lease.</summary>
  private static IReadOnlyCollection<string> Activate(PipelineWriteContext ctx, string subtaskId, IReadOnlyList<string> ids, string leasedAt)
  {
    if (ids.Count == 0)
    {
      return Array.Empty<string>();
    }

    var command = ctx.Command(ActivateSql);
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    command.Parameters.AddWithValue("$now", ctx.Now);
    command.Parameters.AddWithValue("$workerId", ctx.Settings.WorkerId);
    command.Parameters.AddWithValue("$leasedAt", leasedAt);
    var activated = new List<string>(ids.Count);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        activated.Add(reader.GetString(0));
      }
    }

    if (activated.Count == 0)
    {
      return activated;
    }

    ctx.MarkRowsChanged();
    var delta = ctx.Delta(subtaskId);
    delta.Queued -= activated.Count;
    delta.Active += activated.Count;
    return activated;
  }

  /// <summary>Returns items of one source state that the lane still holds under the given lease to ready.</summary>
  private static void Release(PipelineWriteContext ctx, string subtaskId, IReadOnlyList<string> ids, string sourceState, string leasedAt)
  {
    if (ids.Count == 0)
    {
      return;
    }

    var command = ctx.Command(ReleaseSql);
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    command.Parameters.AddWithValue("$sourceState", sourceState);
    command.Parameters.AddWithValue("$workerId", ctx.Settings.WorkerId);
    command.Parameters.AddWithValue("$leasedAt", leasedAt);
    var released = command.ExecuteNonQuery();
    if (released == 0)
    {
      return;
    }

    ctx.MarkRowsChanged();
    var delta = ctx.Delta(subtaskId);
    if (sourceState == "queued")
    {
      delta.Queued -= released;
    }
    else
    {
      delta.Active -= released;
    }

    delta.Ready += released;
    delta.NewReady += released;
    ctx.Touch(subtaskId);
  }

  /// <summary>
  /// Creates the downstream rows of item k after a terminal outcome at stage X. Returns where a
  /// ready row was inserted in the cascade: none, only in whole-library steps that are not the
  /// photo's own, or in one of its own steps (<see cref="PipelineJobPlan.PhotoSubtaskIds"/>). A
  /// subtask that is cancelled, skipped or being cancelled still gets its row, which it never runs:
  /// the item stays visibly unfinished there, is not counted as finished, and a pending rerun takes it.
  /// A stage that runs once per photo takes a file that joined a photo as its copy as a completed row
  /// that says it skipped it, whatever its other producers did, and so do the stages after it; a stage
  /// after it that runs for every file gets the item ready, with the fields the skipped stage leaves to
  /// the photo. A failure of another producer of such a stage waits for the item's copy decision: a
  /// copy is skipped there, a photo blocked.
  /// </summary>
  public static PromotedRows Promote(PipelineWriteContext ctx, PipelineJobPlan plan, PipelineStagePlan stage, PipelineItemIdentity identity, ItemOutcomeKind outcome, StageExecutionResult? result)
  {
    var promoted = PromotedRows.None;
    var copyDecision = new Lazy<CopyDecisionState>(() => CopyDecisionOf(ctx, plan, stage, identity, outcome, result));
    foreach (var edge in stage.Downstream)
    {
      var downstreamStatus = ctx.Status(edge.SubtaskId);
      if (downstreamStatus.State is "completed" or "completed_with_errors" or "failed")
      {
        continue;
      }

      var runsItems = downstreamStatus.State is not ("cancelled" or "skipped") && downstreamStatus.Control != "cancel";

      var outputFields = result?.OutputFields;
      IReadOnlyList<string> missing = outcome switch
      {
        ItemOutcomeKind.Skipped => Array.Empty<string>(),
        not ItemOutcomeKind.Completed => edge.FieldsFromUpstream,
        _ when outputFields is null => Array.Empty<string>(),
        _ => edge.FieldsFromUpstream.Where(field => !outputFields.ContainsKey(field)).ToArray(),
      };
      var downstream = plan.For(edge.SubtaskId);
      if (downstream.PendingRevisionsOnly && !HasPendingRevision(ctx, identity))
      {
        continue;
      }

      if (downstream.OncePerPhoto)
      {
        var decision = copyDecision.Value;
        if (decision.PhotoOfCopy is { } photo)
        {
          var copyIdentity = identity with { MinnexItemId = photo };
          if (InsertSkippedRow(ctx, plan.JobId, edge.SubtaskId, copyIdentity))
          {
            var delta = ctx.Delta(edge.SubtaskId);
            delta.Total++;
            delta.RecordCompleted(PipelineItemIds.For(edge.SubtaskId, identity.ItemIndex), identity.ItemIndex);
            ctx.Touch(edge.SubtaskId);
            promoted = Max(promoted, Promote(ctx, plan, downstream, copyIdentity, ItemOutcomeKind.Skipped, null));
          }

          continue;
        }

        // The decision, still to come, promotes the item to this stage itself.
        if (!decision.Decided && missing.Count > 0 && plan.CopyDecisionSubtaskId is { } decisionSubtaskId
            && (edge.OtherProducerSubtaskIds.Contains(decisionSubtaskId) || edge.OtherGateProducerSubtaskIds.Contains(decisionSubtaskId)))
        {
          continue;
        }
      }

      if (missing.Count > 0)
      {
        promoted = Max(promoted, InsertBlocked(ctx, plan, edge, downstream, identity, missing));
        continue;
      }

      // The item runs downstream once every other producer is done with it: completed for a field the stage
      // cannot run without, ended any way for an optional field only. A stage that runs once per photo blocks a photo
      // here that another producer ended without its fields while the copy decision was still to come.
      var otherProducersDone = true;
      foreach (var producerSubtaskId in edge.OtherProducerSubtaskIds)
      {
        var state = ReadRowState(ctx, PipelineItemIds.For(producerSubtaskId, identity.ItemIndex));
        if (state != "completed")
        {
          if (downstream.OncePerPhoto && state is "failed" or "blocked")
          {
            promoted = Max(promoted, InsertBlocked(ctx, plan, edge, downstream, identity, plan.For(producerSubtaskId).Downstream.First(other => other.SubtaskId == edge.SubtaskId).FieldsFromUpstream));
          }

          otherProducersDone = false;
          break;
        }
      }

      foreach (var producerSubtaskId in otherProducersDone ? edge.OtherGateProducerSubtaskIds : [])
      {
        if (ReadRowState(ctx, PipelineItemIds.For(producerSubtaskId, identity.ItemIndex)) is not ("completed" or "failed" or "blocked"))
        {
          otherProducersDone = false;
          break;
        }
      }

      if (!otherProducersDone)
      {
        continue;
      }

      var readyIdentity = identity with { MinnexItemId = result?.MinnexItemId ?? identity.MinnexItemId };
      if (InsertRow(ctx, plan.JobId, edge.SubtaskId, readyIdentity, "ready", null))
      {
        var delta = ctx.Delta(edge.SubtaskId);
        delta.Total++;
        delta.Ready++;
        if (runsItems)
        {
          delta.NewReady++;
        }

        ctx.Touch(edge.SubtaskId);
        promoted = Max(promoted, plan.PhotoSubtaskIds.Contains(edge.SubtaskId) ? PromotedRows.PhotoStep : PromotedRows.Learning);
      }
    }

    return promoted;
  }

  private static PromotedRows Max(PromotedRows left, PromotedRows right) => left > right ? left : right;

  /// <summary>
  /// Whether the item's discovered file names a revision that is still pending. A checking stage
  /// that a job runs for pending revisions only takes no other item.
  /// </summary>
  private static bool HasPendingRevision(PipelineWriteContext ctx, PipelineItemIdentity identity)
  {
    if (identity.DiscoveredFileId is null)
    {
      return false;
    }

    var command = ctx.Command(PendingRevisionSql);
    command.Parameters.AddWithValue("$discoveredFileId", identity.DiscoveredFileId);
    return command.ExecuteScalar() is not null;
  }

  /// <summary>Inserts the item's blocked row into the downstream stage for the fields it misses, and blocks the stages after it.</summary>
  private static PromotedRows InsertBlocked(PipelineWriteContext ctx, PipelineJobPlan plan, PipelineDownstreamEdge edge, PipelineStagePlan downstream, PipelineItemIdentity identity, IReadOnlyList<string> missing)
  {
    var reason = MissingFieldsReason(missing);
    if (!InsertRow(ctx, plan.JobId, edge.SubtaskId, identity, "blocked", reason))
    {
      return PromotedRows.None;
    }

    var delta = ctx.Delta(edge.SubtaskId);
    delta.Total++;
    delta.Blocked++;
    AddBlockedReason(delta, reason);
    ctx.Touch(edge.SubtaskId);
    return Promote(ctx, plan, downstream, identity, ItemOutcomeKind.Blocked, null);
  }

  /// <summary>
  /// The item's copy decision as a stage that runs once per photo needs it: whether it is made, and the photo the item's
  /// file joined as its copy, null for a photo of its own. A skipped row carries the photo; a decision by the bytes or
  /// by the picture that the file is a copy tells it, and the copy decision that failed or found a photo makes no copy;
  /// a stage that runs once per photo and ran for the item ran for a photo; a job that decides no copies has only
  /// photos; any other stage reads the item's decision.
  /// </summary>
  private static CopyDecisionState CopyDecisionOf(PipelineWriteContext ctx, PipelineJobPlan plan, PipelineStagePlan stage, PipelineItemIdentity identity, ItemOutcomeKind outcome, StageExecutionResult? result)
  {
    if (outcome == ItemOutcomeKind.Skipped)
    {
      return new CopyDecisionState(true, identity.MinnexItemId);
    }

    if (outcome == ItemOutcomeKind.Completed && IsCopy(result?.OutputFields))
    {
      return new CopyDecisionState(true, result?.MinnexItemId ?? identity.MinnexItemId);
    }

    if (stage.SubtaskId == plan.CopyDecisionSubtaskId || stage.OncePerPhoto || plan.CopyDecisionSubtaskId is not { } decisionSubtaskId)
    {
      return new CopyDecisionState(true, null);
    }

    var command = ctx.Command(CopyDecisionSql);
    command.Parameters.AddWithValue("$id", PipelineItemIds.For(decisionSubtaskId, identity.ItemIndex));
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return new CopyDecisionState(false, null);
    }

    return reader.GetString(0) switch
    {
      "completed" when !reader.IsDBNull(1) && !reader.IsDBNull(2) && IsCopy(JsonSerializer.Deserialize<Dictionary<string, string>>(reader.GetString(2))) => new CopyDecisionState(true, reader.GetString(1)),
      "completed" or "failed" or "blocked" => new CopyDecisionState(true, null),
      _ => new CopyDecisionState(false, null),
    };
  }

  /// <summary>Whether an item's copy decision is made, and the photo its file joined as its copy.</summary>
  private readonly record struct CopyDecisionState(bool Decided, string? PhotoOfCopy);

  /// <summary>Whether a decision by the bytes or by the picture says the file is a copy of a photo that shows another file.</summary>
  private static bool IsCopy(IReadOnlyDictionary<string, string>? outputFields) =>
      outputFields is not null
      && ((outputFields.TryGetValue(CopyStageContracts.CopyDecisionField.Value, out var bytes) && bytes == CopyDecisions.Copy)
          || (outputFields.TryGetValue(CopyStageContracts.NearDuplicateDecisionField.Value, out var picture) && picture == CopyDecisions.Copy));

  private static bool InsertSkippedRow(PipelineWriteContext ctx, string jobId, string subtaskId, PipelineItemIdentity identity)
  {
    var command = ctx.Command(InsertSkippedRowSql);
    command.Parameters.AddWithValue("$id", PipelineItemIds.For(subtaskId, identity.ItemIndex));
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$filePath", identity.FilePath is null ? DBNull.Value : identity.FilePath);
    command.Parameters.AddWithValue("$discoveredFileId", identity.DiscoveredFileId is null ? DBNull.Value : identity.DiscoveredFileId);
    command.Parameters.AddWithValue("$minnexItemId", identity.MinnexItemId is null ? DBNull.Value : identity.MinnexItemId);
    command.Parameters.AddWithValue("$itemIndex", identity.ItemIndex);
    command.Parameters.AddWithValue("$outputFields", SkippedCopyOutput);
    command.Parameters.AddWithValue("$now", ctx.Now);
    var inserted = command.ExecuteNonQuery() == 1;
    if (inserted)
    {
      ctx.MarkRowsChanged();
    }

    return inserted;
  }

  private static bool InsertRow(PipelineWriteContext ctx, string jobId, string subtaskId, PipelineItemIdentity identity, string state, string? blockedReason)
  {
    var command = ctx.Command(InsertRowSql);
    command.Parameters.AddWithValue("$id", PipelineItemIds.For(subtaskId, identity.ItemIndex));
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$filePath", identity.FilePath is null ? DBNull.Value : identity.FilePath);
    command.Parameters.AddWithValue("$discoveredFileId", identity.DiscoveredFileId is null ? DBNull.Value : identity.DiscoveredFileId);
    command.Parameters.AddWithValue("$minnexItemId", identity.MinnexItemId is null ? DBNull.Value : identity.MinnexItemId);
    command.Parameters.AddWithValue("$itemIndex", identity.ItemIndex);
    command.Parameters.AddWithValue("$state", state);
    command.Parameters.AddWithValue("$blockedReason", blockedReason is null ? DBNull.Value : blockedReason);
    command.Parameters.AddWithValue("$now", ctx.Now);
    command.Parameters.AddWithValue("$completedAt", state == "blocked" ? ctx.Now : DBNull.Value);
    var inserted = command.ExecuteNonQuery() == 1;
    if (inserted)
    {
      ctx.MarkRowsChanged();
    }

    return inserted;
  }

  private static string? ReadRowState(PipelineWriteContext ctx, string itemId)
  {
    var command = ctx.Command(RowStateSql);
    command.Parameters.AddWithValue("$id", itemId);
    return command.ExecuteScalar() as string;
  }

  internal static string MissingFieldsReason(IEnumerable<string> fields) =>
      $"Missing {string.Join(", ", fields.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))}";

  /// <summary>
  /// After a row of source item k ended at <paramref name="stage"/> and its downstream rows were
  /// made (<paramref name="promoted"/>): counts the item once no row of it is open in any subtask
  /// (<see cref="CountFinishedSourceItem"/>), and in an import numbers the item as done once no row
  /// of it is open in the photo's own steps (<see cref="ImportPhotoItems"/>). Only the end of a row
  /// in one of the photo's own steps that left none of them a ready row can be the one that ends
  /// them, so only that end reads the item's rows for the photo. The photo may have other items in
  /// the import; whether they are done too is for whoever reads the numbered items.
  /// </summary>
  private static void Settle(PipelineWriteContext ctx, PipelineJobPlan plan, PipelineStagePlan stage, int itemIndex, string? minnexItemId, PromotedRows promoted)
  {
    var photoStepEnded = minnexItemId is not null && promoted != PromotedRows.PhotoStep && plan.Import && plan.PhotoSubtaskIds.Contains(stage.SubtaskId);
    var rows = promoted == PromotedRows.None ? CountFinishedSourceItem(ctx, plan, itemIndex) : null;
    if (!photoStepEnded)
    {
      return;
    }

    rows ??= ReadSourceItemRows(ctx, plan.PhotoSubtaskIds, itemIndex);
    if (rows.All(row => !plan.PhotoSubtaskIds.Contains(row.SubtaskId) || !IsOpen(row.State)))
    {
      ImportPhotoItems.Done(ctx, plan.JobId, itemIndex, minnexItemId!);
    }
  }

  /// <summary>
  /// Counts source item k once no row of it is ready, queued or active in any subtask of the job:
  /// completed when none of its rows failed, failed otherwise. The transition that closes its last
  /// open row counts it. An item with a row left open in a cancelled or skipped subtask never
  /// finished and is never counted, so completed plus failed items never exceed the total. Returns
  /// the rows it read, null when the item was counted before.
  /// </summary>
  public static IReadOnlyList<(string SubtaskId, string State)>? CountFinishedSourceItem(PipelineWriteContext ctx, PipelineJobPlan plan, int itemIndex)
  {
    if (ctx.IsCounted(plan.JobId, itemIndex))
    {
      return null;
    }

    var rows = ReadSourceItemRows(ctx, plan.SubtaskIds, itemIndex);
    var failed = false;
    foreach (var (_, state) in rows)
    {
      if (IsOpen(state))
      {
        return rows;
      }

      failed |= state == "failed";
    }

    ctx.MarkCounted(plan.JobId, itemIndex);
    var jobDelta = ctx.JobCounters(plan.JobId);
    if (failed)
    {
      jobDelta.FailedItems++;
    }
    else
    {
      jobDelta.CompletedItems++;
    }

    return rows;
  }

  /// <summary>The rows of source item k in the given subtasks, by their deterministic ids.</summary>
  private static List<(string SubtaskId, string State)> ReadSourceItemRows(PipelineWriteContext ctx, IEnumerable<string> subtaskIds, int itemIndex)
  {
    var command = ctx.Command(SourceItemRowsSql);
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(subtaskIds.Select(subtaskId => PipelineItemIds.For(subtaskId, itemIndex))));
    var rows = new List<(string SubtaskId, string State)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add((reader.GetString(0), reader.GetString(1)));
    }

    return rows;
  }

  private static bool IsOpen(string state) => state is "ready" or "queued" or "active";

  private static bool AllUpstreamsTerminal(PipelineWriteContext ctx, PipelineStagePlan stage) =>
      stage.UpstreamSubtaskIds.All(upstream => IsTerminalSubtaskState(ctx.Status(upstream).State));

  /// <summary>
  /// Finalizes a running or pending subtask whose work is done: cancelled after a cancel request
  /// drained, terminal when nothing is open and every upstream is terminal, paused after a pause
  /// request drained. Then closes empty downstream stages and derives the job state. A request
  /// has drained when no item is active or claimed: a lane may already execute a claimed batch
  /// whose activation has not committed yet.
  /// </summary>
  public static void CompleteIfDone(PipelineWriteContext ctx, string subtaskId, bool generatorFinished = false, bool generatorLeftWorkUndone = false)
  {
    var command = ctx.Command(CompletionRowSql);
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    string state;
    PipelineSubtaskStateCounts counts;
    string? control;
    string jobId;
    string? jobControl;
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read())
      {
        return;
      }

      state = reader.GetString(0);
      counts = new PipelineSubtaskStateCounts(
          reader.GetInt32(1),
          reader.GetInt32(2),
          reader.GetInt32(3),
          reader.GetInt32(4),
          reader.GetInt32(5),
          reader.GetInt32(6),
          reader.GetInt32(7));
      control = reader.IsDBNull(8) ? null : reader.GetString(8);
      jobId = reader.GetString(9);
      jobControl = reader.IsDBNull(10) ? null : reader.GetString(10);
    }

    if (state is not ("running" or "pending"))
    {
      return;
    }

    var plan = ctx.Plan(jobId);
    var stage = plan.For(subtaskId);
    if (stage.CompletedByRunner && !generatorFinished)
    {
      return;
    }

    var open = counts.ReadyItems + counts.QueuedItems + counts.ActiveItems;
    var drained = counts.QueuedItems + counts.ActiveItems == 0;
    string next;
    if (control == "cancel" && drained)
    {
      next = "cancelled";
    }
    else if (open == 0 && AllUpstreamsTerminal(ctx, stage))
    {
      next = counts.TotalItems == 0 && stage.UpstreamSubtaskIds.Any(upstream => ctx.Status(upstream).State is "cancelled" or "skipped")
          ? "skipped"
          : PipelineStateSerialization.SerializeSubtaskState(PipelineJobStateDerivation.DeriveTerminalSubtaskState(counts, upstreamsTerminal: true) ?? SubtaskState.Completed);
      if (generatorLeftWorkUndone && next == "completed")
      {
        // A generator run that could not do part of its work, such as discovery with a source folder
        // it could not walk, ends with errors. Its other warnings, and the warnings a resource
        // governor records on its subtask, leave it completed.
        next = "completed_with_errors";
      }
    }
    else if (control == "pause" && drained)
    {
      next = "paused";
    }
    else
    {
      return;
    }

    var clearControl = next != "paused" || jobControl != "pause";
    UpdateSubtaskState(ctx, jobId, subtaskId, state, next, next == "paused" ? null : ctx.Now, clearControl);
    FinishSubtaskTransition(ctx, plan, stage);
  }

  /// <summary>
  /// Finalizes an idle subtask for a control action: paused, cancelled or skipped at once. Then
  /// empty downstream stages close and the job state follows. A pause keeps a job-level pause
  /// request on the subtask so that resuming the job resumes it. Does nothing when the subtask is
  /// already terminal or in the target state.
  /// </summary>
  public static void FinishControlledSubtask(PipelineWriteContext ctx, string subtaskId, string newState)
  {
    var status = ctx.Status(subtaskId);
    if (IsTerminalSubtaskState(status.State) || status.State == newState)
    {
      return;
    }

    var plan = ctx.Plan(status.JobId);
    var clearControl = true;
    if (newState == "paused")
    {
      var command = ctx.Command("SELECT control_requested FROM jobs WHERE id = $jobId;");
      command.Parameters.AddWithValue("$jobId", status.JobId);
      clearControl = command.ExecuteScalar() as string != "pause";
    }

    UpdateSubtaskState(ctx, status.JobId, subtaskId, status.State, newState, newState == "paused" ? null : ctx.Now, clearControl);
    FinishSubtaskTransition(ctx, plan, plan.For(subtaskId));
  }

  /// <summary>Closes empty downstream stages, derives the job state and wakes the dispatcher.</summary>
  private static void FinishSubtaskTransition(PipelineWriteContext ctx, PipelineJobPlan plan, PipelineStagePlan stage)
  {
    foreach (var edge in stage.Downstream)
    {
      CompleteIfDone(ctx, edge.SubtaskId);
    }

    ApplyDerivedJobState(ctx, plan.JobId);
    ctx.RequestWake();
  }

  /// <summary>Emits a batch of generated source items. Returns false when the generator must stop.</summary>
  public static bool EmitGenerated(PipelineWriteContext ctx, EmitRequest request)
  {
    var runner = request.Runner;

    // The warnings describe files an earlier emit committed, so they are kept even when this emit is refused.
    AddGeneratorWarnings(ctx, runner.JobId, runner.SubtaskId, request.Warnings);
    var guard = ReadGuard(ctx, runner.SubtaskId);
    if (guard.State != "running" || guard.Control is not null || guard.JobState != "running")
    {
      return false;
    }

    var plan = ctx.Plan(runner.JobId);
    var stage = plan.For(runner.SubtaskId);
    var emitted = request.Commit(ctx.Scratch());
    if (emitted.Count > 0)
    {
      var totalCommand = ctx.Command("UPDATE jobs SET total_items = total_items + $count WHERE id = $jobId RETURNING total_items;");
      totalCommand.Parameters.AddWithValue("$count", emitted.Count);
      totalCommand.Parameters.AddWithValue("$jobId", plan.JobId);
      var firstIndex = Convert.ToInt32(totalCommand.ExecuteScalar(), CultureInfo.InvariantCulture) - emitted.Count;
      InsertGeneratedRows(ctx, plan.JobId, stage.SubtaskId, emitted, firstIndex);
      if (plan.Import)
      {
        ImportPhotoItems.Add(ctx.Scratch(), plan.JobId, emitted
            .Select((item, offset) => (ItemIndex: firstIndex + offset, item.MinnexItemId))
            .Where(item => item.MinnexItemId is not null)
            .Select(item => (item.ItemIndex, item.MinnexItemId!)));
      }

      ctx.MarkRowsChanged();
      var delta = ctx.Delta(stage.SubtaskId);
      delta.Total += emitted.Count;
      for (var offset = 0; offset < emitted.Count; offset++)
      {
        var item = emitted[offset];
        var itemIndex = firstIndex + offset;
        delta.RecordCompleted(PipelineItemIds.For(stage.SubtaskId, itemIndex), itemIndex);
        var identity = new PipelineItemIdentity(itemIndex, item.FilePath, item.DiscoveredFileId, item.MinnexItemId);
        var result = new StageExecutionResult(Success: true, OutputFields: item.OutputFields, MinnexItemId: item.MinnexItemId);
        Settle(ctx, plan, stage, itemIndex, item.MinnexItemId, Promote(ctx, plan, stage, identity, ItemOutcomeKind.Completed, result));
      }
    }

    return true;
  }

  private static void InsertGeneratedRows(PipelineWriteContext ctx, string jobId, string subtaskId, IReadOnlyList<EmittedItem> items, int firstIndex)
  {
    const int RowsPerStatement = 100;
    for (var start = 0; start < items.Count; start += RowsPerStatement)
    {
      var count = Math.Min(RowsPerStatement, items.Count - start);
      var command = ctx.Scratch();
      var values = new List<string>(count);
      command.Parameters.AddWithValue("$subtaskId", subtaskId);
      command.Parameters.AddWithValue("$jobId", jobId);
      command.Parameters.AddWithValue("$now", ctx.Now);
      for (var offset = 0; offset < count; offset++)
      {
        var item = items[start + offset];
        var itemIndex = firstIndex + start + offset;
        var suffix = offset.ToString(CultureInfo.InvariantCulture);
        values.Add($"($id{suffix}, $subtaskId, $jobId, $filePath{suffix}, $discoveredFileId{suffix}, $minnexItemId{suffix}, $itemIndex{suffix}, 'completed', $outputFields{suffix}, $now, $now, $now)");
        command.Parameters.AddWithValue($"$id{suffix}", PipelineItemIds.For(subtaskId, itemIndex));
        command.Parameters.AddWithValue($"$filePath{suffix}", item.FilePath is null ? DBNull.Value : item.FilePath);
        command.Parameters.AddWithValue($"$discoveredFileId{suffix}", item.DiscoveredFileId is null ? DBNull.Value : item.DiscoveredFileId);
        command.Parameters.AddWithValue($"$minnexItemId{suffix}", item.MinnexItemId is null ? DBNull.Value : item.MinnexItemId);
        command.Parameters.AddWithValue($"$itemIndex{suffix}", itemIndex);
        command.Parameters.AddWithValue($"$outputFields{suffix}", item.OutputFields is null ? DBNull.Value : JsonSerializer.Serialize(item.OutputFields));
      }

      command.CommandText = $"""
          INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, discovered_file_id, minnex_item_id, item_index, state, output_fields, created_at, started_at, completed_at)
          VALUES {string.Join(", ", values)};
          """;
      command.ExecuteNonQuery();
    }
  }

  private static void AddGeneratorWarnings(PipelineWriteContext ctx, string jobId, string subtaskId, IReadOnlyList<GeneratorWarning> warnings)
  {
    foreach (var warning in warnings)
    {
      ctx.AddWarning(jobId, subtaskId, warning.Warning.WarningType, warning.Warning.Message, warning.Count, warning.Warning.Priority, warning.Details);
    }
  }

  /// <summary>
  /// Ends a generator run. Its buffered warnings are always kept; only a running generator subtask
  /// changes state.
  /// </summary>
  public static void FinishGenerator(PipelineWriteContext ctx, FinishGeneratorRequest request)
  {
    var runner = request.Runner;
    AddGeneratorWarnings(ctx, runner.JobId, runner.SubtaskId, request.Warnings);
    var status = ctx.Status(runner.SubtaskId);
    if (status.State != "running" || request.Outcome == GeneratorOutcome.Stopped)
    {
      return;
    }

    var plan = ctx.Plan(runner.JobId);
    var stage = plan.For(runner.SubtaskId);
    ctx.Touch(stage.SubtaskId);
    if (request.Outcome == GeneratorOutcome.Finished)
    {
      ctx.FlushRequest();
      CompleteIfDone(ctx, stage.SubtaskId, generatorFinished: true, generatorLeftWorkUndone: request.WorkLeftUndone);
      return;
    }

    var message = request.Error?.Message ?? "Generator failed.";
    UpdateSubtaskState(ctx, plan.JobId, stage.SubtaskId, "running", "failed", ctx.Now, clearControl: true);
    PipelineJobEventStore.InsertError(ctx.Scratch(), plan.JobId, stage.SubtaskId, message, new
    {
      errorStack = request.Error?.StackTrace ?? string.Empty,
    }, ctx.Now);
    ctx.JobCounters(plan.JobId).ErrorCount++;
    ctx.FlushRequest();
    FinishSubtaskTransition(ctx, plan, stage);
  }

  /// <summary>Fails every open item of a running subtask and the subtask itself.</summary>
  public static void FailSubtask(PipelineWriteContext ctx, string subtaskId, string message)
  {
    var guard = ReadGuard(ctx, subtaskId);
    if (guard.State != "running")
    {
      return;
    }

    var jobId = ctx.Status(subtaskId).JobId;
    var plan = ctx.Plan(jobId);
    var stage = plan.For(subtaskId);
    var command = ctx.Command("""
        UPDATE job_subtask_items
        SET state = 'failed', completed_at = $now, error_message = $errorMessage, error_stack = '',
            leased_at = NULL, leased_by = NULL, lease_expires_at = NULL
        WHERE subtask_id = $subtaskId AND state IN ('ready', 'queued', 'active')
        RETURNING item_index, file_path, discovered_file_id, minnex_item_id;
        """);
    command.Parameters.AddWithValue("$now", ctx.Now);
    command.Parameters.AddWithValue("$errorMessage", message);
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    var failed = new List<PipelineItemIdentity>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        failed.Add(ReadIdentity(reader));
      }
    }

    var delta = ctx.Delta(subtaskId);
    delta.Ready -= guard.Ready;
    delta.Queued -= guard.Queued;
    delta.Active -= guard.Active;
    delta.Failed += failed.Count;
    ctx.JobCounters(jobId).ErrorCount += failed.Count;
    ctx.MarkRowsChanged();
    UpdateSubtaskState(ctx, jobId, subtaskId, "running", "failed", ctx.Now, clearControl: true);
    PipelineJobEventStore.InsertError(ctx.Scratch(), jobId, subtaskId, message, new
    {
      stageId = stage.StageId.Value,
      failedItems = failed.Count,
    }, ctx.Now);
    foreach (var identity in failed)
    {
      Settle(ctx, plan, stage, identity.ItemIndex, identity.MinnexItemId, Promote(ctx, plan, stage, identity, ItemOutcomeKind.Failed, null));
    }

    ctx.FlushRequest();
    FinishSubtaskTransition(ctx, plan, stage);
  }

  /// <summary>Extends the leases of in-flight items this worker still holds.</summary>
  public static void RenewLeases(PipelineWriteContext ctx, IReadOnlyList<PipelineLeaseRenewal> renewals)
  {
    foreach (var renewal in renewals)
    {
      if (renewal.ItemIds.Count == 0)
      {
        continue;
      }

      var command = ctx.Command(RenewSql);
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(renewal.ItemIds));
      command.Parameters.AddWithValue("$leaseExpiresAt", PipelineStateSerialization.FormatUtc(ctx.NowValue.Add(renewal.LeaseDuration)));
      command.Parameters.AddWithValue("$workerId", ctx.Settings.WorkerId);
      command.ExecuteNonQuery();
    }
  }

  /// <summary>
  /// Returns expired queued and active leases of running subtasks (outside paused jobs) to ready
  /// and touches their subtasks, so a pause or cancel request waiting on them can finalize.
  /// Returns the reclaimed item count per subtask.
  /// </summary>
  public static IReadOnlyDictionary<string, int> ReclaimExpiredLeases(PipelineWriteContext ctx)
  {
    var reclaimed = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var sourceState in new[] { "queued", "active" })
    {
      var command = ctx.Command(ReclaimSql);
      command.Parameters.AddWithValue("$now", ctx.Now);
      command.Parameters.AddWithValue("$sourceState", sourceState);
      var bySubtask = new Dictionary<string, int>(StringComparer.Ordinal);
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          var subtaskId = reader.GetString(0);
          bySubtask[subtaskId] = bySubtask.GetValueOrDefault(subtaskId) + 1;
        }
      }

      foreach (var (subtaskId, count) in bySubtask)
      {
        var delta = ctx.Delta(subtaskId);
        if (sourceState == "queued")
        {
          delta.Queued -= count;
        }
        else
        {
          delta.Active -= count;
        }

        delta.Ready += count;
        delta.NewReady += count;
        reclaimed[subtaskId] = reclaimed.GetValueOrDefault(subtaskId) + count;
        ctx.MarkRowsChanged();
        ctx.Touch(subtaskId);
      }
    }

    return reclaimed;
  }

  /// <summary>
  /// Finalizes every running subtask whose work or control request drained while no transition touched it, as such a
  /// transition does (<see cref="CompleteIfDone"/>): a subtask whose last open rows were taken out (an undone import
  /// takes out the rows of its photos) ends here, and its job with it.
  /// </summary>
  public static void FinishDrained(PipelineWriteContext ctx)
  {
    var command = ctx.Command("""
        SELECT id FROM job_subtasks
        WHERE state = 'running' AND queued_items + active_items = 0 AND (ready_items = 0 OR control_requested IS NOT NULL)
        ORDER BY created_at, id;
        """);
    var drained = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        drained.Add(reader.GetString(0));
      }
    }

    foreach (var subtaskId in drained)
    {
      CompleteIfDone(ctx, subtaskId);
    }

    ctx.FlushRequest();
  }

  /// <summary>The subtasks of the unfinished jobs, with their jobs and states.</summary>
  public static List<(string JobId, string SubtaskId, string State)> SubtasksOfUnfinishedJobs(SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = """
        SELECT s.job_id, s.id, s.state FROM jobs AS j JOIN job_subtasks AS s ON s.job_id = j.id
        WHERE j.state IN ('pending', 'running', 'paused', 'resuming', 'cancelling')
        ORDER BY j.created_at, j.id, s.created_at, s.id;
        """;
    var subtasks = new List<(string JobId, string SubtaskId, string State)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      subtasks.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
    }

    return subtasks;
  }

  /// <summary>
  /// Counts the item rows of a subtask by state and writes its counters when they differ: the total, each state and
  /// the blocked reasons. The rows are the truth; the counters drift from them only when rows are taken out without a
  /// transition, as an undone import takes out the rows of its photos. It reads the subtask's rows in the claim
  /// index, without the rows themselves. Returns whether a counter changed.
  /// </summary>
  public static bool Recount(SqliteCommand command, string subtaskId)
  {
    var stored = ReadCounters(command, subtaskId);
    var rows = CountRows(command, "SELECT state, COUNT(*) FROM job_subtask_items WHERE subtask_id = $subtaskId GROUP BY state;", subtaskId);
    var counted = new PipelineSubtaskStateCounts(
        rows.Values.Sum(),
        rows.GetValueOrDefault("ready"),
        rows.GetValueOrDefault("queued"),
        rows.GetValueOrDefault("active"),
        rows.GetValueOrDefault("completed"),
        rows.GetValueOrDefault("failed"),
        rows.GetValueOrDefault("blocked"));
    if (counted == stored)
    {
      return false;
    }

    string? blockedReasons = null;
    if (counted.BlockedItems != stored.BlockedItems)
    {
      var reasons = CountRows(command, "SELECT blocked_reason, COUNT(*) FROM job_subtask_items WHERE subtask_id = $subtaskId AND state = 'blocked' AND blocked_reason IS NOT NULL GROUP BY blocked_reason ORDER BY blocked_reason;", subtaskId);
      blockedReasons = JsonSerializer.Serialize(reasons);
    }

    command.Parameters.Clear();
    command.CommandText = """
        UPDATE job_subtasks
        SET total_items = $total, ready_items = $ready, queued_items = $queued, active_items = $active,
            completed_items = $completed, failed_items = $failed, blocked_items = $blocked,
            blocked_reasons = COALESCE($blockedReasons, blocked_reasons)
        WHERE id = $subtaskId;
        """;
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    command.Parameters.AddWithValue("$total", counted.TotalItems);
    command.Parameters.AddWithValue("$ready", counted.ReadyItems);
    command.Parameters.AddWithValue("$queued", counted.QueuedItems);
    command.Parameters.AddWithValue("$active", counted.ActiveItems);
    command.Parameters.AddWithValue("$completed", counted.CompletedItems);
    command.Parameters.AddWithValue("$failed", counted.FailedItems);
    command.Parameters.AddWithValue("$blocked", counted.BlockedItems);
    command.Parameters.AddWithValue("$blockedReasons", blockedReasons is null ? DBNull.Value : blockedReasons);
    command.ExecuteNonQuery();
    return true;
  }

  /// <summary>
  /// Counts a subtask again (<see cref="Recount"/>) when its rows that are ready, claimed or active are not as many as
  /// its counters say. It reads only those rows, so a subtask with a long finished part costs only its open part.
  /// Returns whether a counter changed.
  /// </summary>
  public static bool RecountIfOpenDrifted(SqliteCommand command, string subtaskId)
  {
    var stored = ReadCounters(command, subtaskId);
    var open = CountRows(command, "SELECT state, COUNT(*) FROM job_subtask_items WHERE subtask_id = $subtaskId AND state IN ('ready', 'queued', 'active') GROUP BY state;", subtaskId);
    return (open.GetValueOrDefault("ready") != stored.ReadyItems || open.GetValueOrDefault("queued") != stored.QueuedItems || open.GetValueOrDefault("active") != stored.ActiveItems)
        && Recount(command, subtaskId);
  }

  private static PipelineSubtaskStateCounts ReadCounters(SqliteCommand command, string subtaskId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT total_items, ready_items, queued_items, active_items, completed_items, failed_items, blocked_items FROM job_subtasks WHERE id = $subtaskId;";
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      throw new InvalidOperationException($"Subtask '{subtaskId}' was not found.");
    }

    return new PipelineSubtaskStateCounts(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6));
  }

  /// <summary>The rows of a subtask counted by the first column of <paramref name="sql"/>, in its order.</summary>
  private static Dictionary<string, int> CountRows(SqliteCommand command, string sql, string subtaskId)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    var counts = new Dictionary<string, int>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      counts[reader.GetString(0)] = reader.GetInt32(1);
    }

    return counts;
  }

  internal static int WriteSubtaskDelta(PipelineWriteContext ctx, string subtaskId, PipelineWriteContext.SubtaskDelta delta)
  {
    string? blockedReasons = null;
    if (delta.BlockedReasons.Count > 0)
    {
      var read = ctx.Command("SELECT blocked_reasons FROM job_subtasks WHERE id = $subtaskId;");
      read.Parameters.AddWithValue("$subtaskId", subtaskId);
      var current = read.ExecuteScalar() as string;
      var reasons = string.IsNullOrWhiteSpace(current)
          ? new Dictionary<string, int>(StringComparer.Ordinal)
          : JsonSerializer.Deserialize<Dictionary<string, int>>(current) ?? new Dictionary<string, int>(StringComparer.Ordinal);
      foreach (var (reason, count) in delta.BlockedReasons)
      {
        reasons[reason] = reasons.GetValueOrDefault(reason) + count;
      }

      blockedReasons = JsonSerializer.Serialize(reasons);
    }

    var command = ctx.Command(SubtaskDeltaSql);
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    command.Parameters.AddWithValue("$total", delta.Total);
    command.Parameters.AddWithValue("$ready", delta.Ready);
    command.Parameters.AddWithValue("$queued", delta.Queued);
    command.Parameters.AddWithValue("$active", delta.Active);
    command.Parameters.AddWithValue("$completed", delta.Completed);
    command.Parameters.AddWithValue("$failed", delta.Failed);
    command.Parameters.AddWithValue("$blocked", delta.Blocked);
    command.Parameters.AddWithValue("$blockedReasons", blockedReasons is null ? DBNull.Value : blockedReasons);
    command.Parameters.AddWithValue("$now", ctx.Now);
    command.Parameters.AddWithValue("$checkpointCompletedItemInterval", Math.Max(1, ctx.Settings.CheckpointCompletedItemInterval));
    command.Parameters.AddWithValue("$checkpointIntervalSeconds", ctx.Settings.CheckpointIntervalSeconds);
    command.Parameters.AddWithValue("$lastCompletedItemId", delta.LastCompletedItemId is null ? DBNull.Value : delta.LastCompletedItemId);
    command.Parameters.AddWithValue("$lastCompletedItemIndex", delta.LastCompletedItemIndex < 0 ? DBNull.Value : delta.LastCompletedItemIndex);
    return Convert.ToInt32(command.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
  }

  internal static void WriteJobDelta(PipelineWriteContext ctx, string jobId, PipelineWriteContext.JobDelta delta)
  {
    if (delta.CompletedItems == 0 && delta.FailedItems == 0 && delta.ErrorCount == 0 && delta.WarningCount == 0)
    {
      return;
    }

    var command = ctx.Command(JobDeltaSql);
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$completedItems", delta.CompletedItems);
    command.Parameters.AddWithValue("$failedItems", delta.FailedItems);
    command.Parameters.AddWithValue("$errorCount", delta.ErrorCount);
    command.Parameters.AddWithValue("$warningCount", delta.WarningCount);
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// Adds a request's occurrences to the aggregated warning row, or inserts the row with one
  /// warning event. The row's details hold the details of its first occurrences as
  /// <c>{"occurrences": [...]}</c>, at most <see cref="PipelineWriteContext.WarningDelta.MaxDetails"/>.
  /// </summary>
  internal static void WriteWarning(PipelineWriteContext ctx, string jobId, string subtaskId, string warningType, string message, PipelineWriteContext.WarningDelta warning)
  {
    var priority = PipelineStateSerialization.SerializeEventPriority(warning.Priority);
    var find = ctx.Command(FindWarningSql);
    find.Parameters.AddWithValue("$jobId", jobId);
    find.Parameters.AddWithValue("$subtaskId", subtaskId);
    find.Parameters.AddWithValue("$warningType", warningType);
    find.Parameters.AddWithValue("$message", message);
    long? warningId = null;
    string? storedDetails = null;
    using (var reader = find.ExecuteReader())
    {
      if (reader.Read())
      {
        warningId = reader.GetInt64(0);
        storedDetails = reader.IsDBNull(1) ? null : reader.GetString(1);
      }
    }

    var details = MergeWarningDetails(storedDetails, warning.Details);
    if (warningId is { } id)
    {
      var update = ctx.Command(UpdateWarningSql);
      update.Parameters.AddWithValue("$id", id);
      update.Parameters.AddWithValue("$itemCount", warning.ItemCount);
      update.Parameters.AddWithValue("$now", ctx.Now);
      update.Parameters.AddWithValue("$priority", priority);
      update.Parameters.AddWithValue("$details", details is null ? DBNull.Value : details);
      update.ExecuteNonQuery();
      return;
    }

    var insert = ctx.Command(InsertWarningSql);
    insert.Parameters.AddWithValue("$jobId", jobId);
    insert.Parameters.AddWithValue("$subtaskId", subtaskId);
    insert.Parameters.AddWithValue("$warningType", warningType);
    insert.Parameters.AddWithValue("$priority", priority);
    insert.Parameters.AddWithValue("$message", message);
    insert.Parameters.AddWithValue("$itemCount", warning.ItemCount);
    insert.Parameters.AddWithValue("$details", details is null ? DBNull.Value : details);
    insert.Parameters.AddWithValue("$now", ctx.Now);
    insert.ExecuteNonQuery();
    PipelineJobEventStore.InsertWarning(ctx.Scratch(), jobId, subtaskId, warningType, message, warning.ItemCount, ctx.Now, warning.Priority, warning.Details.FirstOrDefault());
  }

  /// <summary>Appends occurrence details to the stored list until it holds the most it keeps.</summary>
  private static string? MergeWarningDetails(string? stored, IReadOnlyList<object> added)
  {
    if (added.Count == 0)
    {
      return stored;
    }

    var occurrences = stored is null
        ? new JsonArray()
        : JsonNode.Parse(stored) is JsonObject { } storedObject && storedObject["occurrences"] is JsonArray storedOccurrences
            ? storedOccurrences
            : new JsonArray { JsonNode.Parse(stored) };
    if (occurrences.Count >= PipelineWriteContext.WarningDelta.MaxDetails)
    {
      return stored;
    }

    foreach (var occurrence in added.Take(PipelineWriteContext.WarningDelta.MaxDetails - occurrences.Count))
    {
      occurrences.Add(JsonSerializer.SerializeToNode(occurrence, occurrence.GetType()));
    }

    return new JsonObject { ["occurrences"] = occurrences.DeepClone() }.ToJsonString();
  }

  /// <summary>Changes a subtask state inside the engine transaction and keeps the status cache current.</summary>
  public static void UpdateSubtaskState(PipelineWriteContext ctx, string jobId, string subtaskId, string oldState, string newState, string? completedAt, bool clearControl = true)
  {
    UpdateSubtaskState(ctx.Scratch(), jobId, subtaskId, oldState, newState, ctx.Now, completedAt, clearControl);
    var previous = ctx.Status(subtaskId);
    ctx.SetStatus(subtaskId, previous with { State = newState, Control = clearControl ? null : previous.Control });
    ctx.MarkRowsChanged();
  }

  private const string UpdateSubtaskStateSql = """
      UPDATE job_subtasks
      SET state = $newState,
          completed_at = COALESCE($completedAt, completed_at),
          control_requested = CASE WHEN $clearControl = 1 THEN NULL ELSE control_requested END,
          control_requested_at = CASE WHEN $clearControl = 1 THEN NULL ELSE control_requested_at END
      WHERE id = $subtaskId AND job_id = $jobId AND state = $oldState;
      """;

  /// <summary>Changes a subtask state from <paramref name="oldState"/> and records the state change event.</summary>
  public static void UpdateSubtaskState(SqliteCommand command, string jobId, string subtaskId, string oldState, string newState, string changedAt, string? completedAt, bool clearControl = true)
  {
    if (oldState == newState && !clearControl)
    {
      return;
    }

    command.Parameters.Clear();
    command.CommandText = UpdateSubtaskStateSql;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    command.Parameters.AddWithValue("$oldState", oldState);
    command.Parameters.AddWithValue("$newState", newState);
    command.Parameters.AddWithValue("$completedAt", completedAt is null ? DBNull.Value : completedAt);
    command.Parameters.AddWithValue("$clearControl", clearControl ? 1 : 0);
    if (command.ExecuteNonQuery() != 1)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.InvalidStateTransition, "invalid_state_transition", $"Cannot {newState} subtask in '{oldState}' state.");
    }

    if (oldState != newState)
    {
      PipelineJobEventStore.InsertStateChange(command, jobId, subtaskId, "subtask", oldState, newState, changedAt);
    }
  }

  /// <summary>Derives the job state inside the engine transaction and notes a terminal job.</summary>
  public static void ApplyDerivedJobState(PipelineWriteContext ctx, string jobId)
  {
    var state = ApplyDerivedJobState(ctx.Scratch(), jobId, ctx.Now);
    if (state is not null && PipelineJobStateValues.IsTerminal(state))
    {
      ctx.MarkJobTerminal(jobId);
    }
  }

  /// <summary>
  /// Sets the job state derived from its subtask states. A cancelling job becomes cancelled once no
  /// subtask is pending, running or paused, and stays cancelled. A job paused by a job-level pause request stays paused
  /// until it is resumed or every subtask is terminal. Returns the job state after the update.
  /// </summary>
  public static string? ApplyDerivedJobState(SqliteCommand command, string jobId, string changedAt)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT state, control_requested FROM jobs WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    string oldJobState;
    string? jobControl;
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read())
      {
        return null;
      }

      oldJobState = reader.GetString(0);
      jobControl = reader.IsDBNull(1) ? null : reader.GetString(1);
    }

    command.Parameters.Clear();
    command.CommandText = "SELECT state FROM job_subtasks WHERE job_id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    var subtaskStates = new List<SubtaskState>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        subtaskStates.Add(PipelineStateSerialization.DeserializeSubtaskState(reader.GetString(0)));
      }
    }

    if (subtaskStates.Count == 0)
    {
      return oldJobState;
    }

    var derivedJobState = PipelineJobStateDerivation.DeriveJobState(subtaskStates);
    if (oldJobState == "cancelling")
    {
      if (subtaskStates.Any(state => state is SubtaskState.Pending or SubtaskState.Running or SubtaskState.Paused))
      {
        return oldJobState;
      }

      derivedJobState = JobState.Cancelled;
    }
    else if (oldJobState == "cancelled")
    {
      // A stopped job stays stopped: a subtask that settles after the stop does not make it a finished one.
      return oldJobState;
    }
    else if (oldJobState == "paused" && jobControl == "pause" && !PipelineJobStateDerivation.IsTerminalJobState(derivedJobState))
    {
      return oldJobState;
    }

    var newJobState = PipelineStateSerialization.SerializeJobState(derivedJobState);
    if (oldJobState == newJobState)
    {
      return oldJobState;
    }

    command.Parameters.Clear();
    command.CommandText = """
        UPDATE jobs
        SET state = $state,
            completed_at = CASE WHEN $isTerminal = 1 THEN $changedAt ELSE completed_at END,
            control_requested = CASE WHEN $isTerminal = 1 THEN NULL ELSE control_requested END,
            control_requested_at = CASE WHEN $isTerminal = 1 THEN NULL ELSE control_requested_at END
        WHERE id = $jobId;
        """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$state", newJobState);
    command.Parameters.AddWithValue("$changedAt", changedAt);
    var isTerminal = PipelineJobStateDerivation.IsTerminalJobState(derivedJobState);
    command.Parameters.AddWithValue("$isTerminal", isTerminal ? 1 : 0);
    command.ExecuteNonQuery();
    PipelineJobEventStore.InsertStateChange(command, jobId, null, "job", oldJobState, newJobState, changedAt);
    return newJobState;
  }
}
