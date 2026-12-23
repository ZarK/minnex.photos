using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

public sealed record PipelineSubtaskStateCounts(
    int TotalItems,
    int ReadyItems,
    int QueuedItems,
    int ActiveItems,
    int CompletedItems,
    int FailedItems,
    int BlockedItems);

public sealed record PipelineJobStateCounts(
    int TotalItems,
    int CompletedItems,
    int FailedItems,
    int WarningCount,
    int ErrorCount);

public sealed record PipelineSubtaskStateSnapshot(
    string SubtaskId,
    string JobId,
    StageId StageId,
    string DisplayName,
    PipelineExecutionClass ExecutionClass,
    SubtaskState PersistedState,
    SubtaskState? DerivedTerminalState,
    PipelineSubtaskStateCounts Counts,
    string BlockedReasonsJson,
    string? LastCheckpointJson,
    string CreatedAt,
    string? StartedAt,
    string? CompletedAt);

public sealed record PipelineJobStateSnapshot(
    string JobId,
    PipelineJobType JobType,
    string Name,
    JobState PersistedState,
    JobState DerivedState,
    PipelineJobStateCounts Counts,
    string EnabledStagesJson,
    string EnabledGatesJson,
    string ResolvedDagJson,
    string Profile,
    string ParallelismConfigJson,
    string? PeerPriorityOverridesJson,
    string JobParamsJson,
    string? SourceJobId,
    string? RerunScope,
    string CreatedAt,
    string? StartedAt,
    string? CompletedAt,
    IReadOnlyList<PipelineSubtaskStateSnapshot> Subtasks);

public sealed record PipelineJobEventSnapshot(
    long EventId,
    string JobId,
    string? SubtaskId,
    string EventType,
    EventPriority Priority,
    string Message,
    string? DetailsJson,
    string CreatedAt);

public sealed record PipelineJobWarningSnapshot(
    long WarningId,
    string JobId,
    string? SubtaskId,
    string WarningType,
    EventPriority Priority,
    string Message,
    int ItemCount,
    string? DetailsJson,
    string CreatedAt);

public static class PipelineJobStateDerivation
{
  /// <summary>
  /// A job is terminal only when every subtask is terminal. Until then it is pending (nothing
  /// started), running (a subtask runs, or pending work remains after others stopped) or paused.
  /// </summary>
  public static JobState DeriveJobState(IReadOnlyList<SubtaskState> subtaskStates)
  {
    ArgumentNullException.ThrowIfNull(subtaskStates);
    if (subtaskStates.Count == 0 || subtaskStates.All(state => state == SubtaskState.Pending))
    {
      return JobState.Pending;
    }

    if (subtaskStates.Any(state => state == SubtaskState.Running))
    {
      return JobState.Running;
    }

    if (subtaskStates.Any(state => state == SubtaskState.Paused))
    {
      return JobState.Paused;
    }

    if (subtaskStates.Any(state => state == SubtaskState.Pending))
    {
      return JobState.Running;
    }

    if (subtaskStates.Any(state => state == SubtaskState.Failed))
    {
      return JobState.Failed;
    }

    if (subtaskStates.All(state => state == SubtaskState.Completed))
    {
      return JobState.Completed;
    }

    if (subtaskStates.All(state => state == SubtaskState.Cancelled || state == SubtaskState.Skipped))
    {
      return JobState.Cancelled;
    }

    return JobState.CompletedWithErrors;
  }

  public static SubtaskState? DeriveTerminalSubtaskState(PipelineSubtaskStateCounts counts, bool upstreamsTerminal)
  {
    if (counts.ReadyItems + counts.QueuedItems + counts.ActiveItems > 0)
    {
      return null;
    }

    if (!upstreamsTerminal && counts.CompletedItems == 0 && counts.FailedItems == 0 && counts.BlockedItems == 0)
    {
      return null;
    }

    if (counts.BlockedItems > 0 && !upstreamsTerminal)
    {
      return SubtaskState.Pending;
    }

    if (counts.FailedItems > 0 && counts.CompletedItems == 0 && counts.BlockedItems == 0)
    {
      return SubtaskState.Failed;
    }

    if (counts.FailedItems > 0 || counts.BlockedItems > 0)
    {
      return SubtaskState.CompletedWithErrors;
    }

    return SubtaskState.Completed;
  }

  public static bool IsTerminalSubtaskState(SubtaskState state) =>
      state is SubtaskState.Completed or SubtaskState.CompletedWithErrors or SubtaskState.Failed or SubtaskState.Cancelled or SubtaskState.Skipped;

  public static bool IsTerminalJobState(JobState state) =>
      state is JobState.Completed or JobState.CompletedWithErrors or JobState.Failed or JobState.Cancelled;
}

public sealed class PipelineJobStateService
{
  private readonly string databasePath;

  public PipelineJobStateService(string databasePath)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    this.databasePath = databasePath;
  }

  public PipelineJobStateSnapshot GetJobState(string jobId)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw new ArgumentException("Job ID must be non-empty.", nameof(jobId));
    }

    try
    {
      using var connection = OpenConnection();
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = """
                SELECT id, type, name, state, created_at, started_at, completed_at, total_items, completed_items, failed_items, warning_count, error_count,
                       enabled_stages, enabled_gates, resolved_dag, profile, parallelism_config, peer_priority_overrides, job_params, source_job_id, rerun_scope
                FROM jobs
                WHERE id = $jobId;
                """;
      command.Parameters.AddWithValue("$jobId", jobId);
      string id;
      PipelineJobType jobType;
      string name;
      JobState persistedState;
      string createdAt;
      string? startedAt;
      string? completedAt;
      PipelineJobStateCounts counts;
      string enabledStagesJson;
      string enabledGatesJson;
      string resolvedDagJson;
      string profile;
      string parallelismConfigJson;
      string? peerPriorityOverridesJson;
      string jobParamsJson;
      string? sourceJobId;
      string? rerunScope;
      using (var reader = command.ExecuteReader())
      {
        if (!reader.Read())
        {
          throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "job_not_found", $"Job '{jobId}' was not found.");
        }

        id = reader.GetString(0);
        jobType = DeserializeJobType(reader.GetString(1));
        name = reader.GetString(2);
        persistedState = DeserializeJobState(reader.GetString(3));
        createdAt = reader.GetString(4);
        startedAt = reader.IsDBNull(5) ? null : reader.GetString(5);
        completedAt = reader.IsDBNull(6) ? null : reader.GetString(6);
        counts = new PipelineJobStateCounts(reader.GetInt32(7), reader.GetInt32(8), reader.GetInt32(9), reader.GetInt32(10), reader.GetInt32(11));
        enabledStagesJson = reader.GetString(12);
        enabledGatesJson = reader.GetString(13);
        resolvedDagJson = reader.GetString(14);
        profile = reader.GetString(15);
        parallelismConfigJson = reader.GetString(16);
        peerPriorityOverridesJson = reader.IsDBNull(17) ? null : reader.GetString(17);
        jobParamsJson = reader.GetString(18);
        sourceJobId = reader.IsDBNull(19) ? null : reader.GetString(19);
        rerunScope = reader.IsDBNull(20) ? null : reader.GetString(20);
      }

      // The engine writes truthful states: a job is terminal only when every subtask is, and a
      // subtask only when its work is done. The snapshot reports the persisted states.
      ValidateResolvedDagEdges(resolvedDagJson);
      var subtasks = ListSubtaskStates(command, jobId);
      var snapshot = new PipelineJobStateSnapshot(
          id,
          jobType,
          name,
          persistedState,
          persistedState,
          counts,
          enabledStagesJson,
          enabledGatesJson,
          resolvedDagJson,
          profile,
          parallelismConfigJson,
          peerPriorityOverridesJson,
          jobParamsJson,
          sourceJobId,
          rerunScope,
          createdAt,
          startedAt,
          completedAt,
          subtasks);
      transaction.Commit();
      return snapshot;
    }
    catch (PipelineSchedulerException)
    {
      throw;
    }
    catch (SqliteException ex)
    {
      throw QueryError(PipelineErrorCode.Conflict, "job_state_query_failed", "Job state query failed while reading persisted state.", ex);
    }
    catch (JsonException ex)
    {
      throw QueryError(PipelineErrorCode.ValidationError, "invalid_job_state_data", "Job state query encountered invalid persisted pipeline data.", ex);
    }
  }

  public IReadOnlyList<PipelineJobEventSnapshot> ListJobEvents(string jobId, int limit = 100, long? afterEventId = null)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw new ArgumentException("Job ID must be non-empty.", nameof(jobId));
    }

    if (limit is <= 0 or > 1000)
    {
      throw new ArgumentOutOfRangeException(nameof(limit), "Event page limit must be between 1 and 1000.");
    }

    if (afterEventId is < 0)
    {
      throw new ArgumentOutOfRangeException(nameof(afterEventId), "Event cursor must be zero or greater.");
    }

    try
    {
      using var connection = OpenConnection();
      using var command = connection.CreateCommand();
      command.CommandText = """
                SELECT id, job_id, subtask_id, event_type, priority, message, details, created_at
                FROM job_events
                WHERE job_id = $jobId
                  AND id > $afterEventId
                ORDER BY id
                LIMIT $limit;
                """;
      command.Parameters.AddWithValue("$jobId", jobId);
      command.Parameters.AddWithValue("$afterEventId", afterEventId ?? 0);
      command.Parameters.AddWithValue("$limit", limit);
      var events = new List<PipelineJobEventSnapshot>();
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        events.Add(new PipelineJobEventSnapshot(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            PipelineStateSerialization.DeserializeEventPriority(reader.GetString(4)),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetString(7)));
      }

      return events;
    }
    catch (SqliteException ex)
    {
      throw QueryError(PipelineErrorCode.Conflict, "job_events_query_failed", "Job event query failed while reading persisted event history.", ex);
    }
    catch (JsonException ex)
    {
      throw QueryError(PipelineErrorCode.ValidationError, "invalid_job_event_data", "Job event query encountered invalid persisted pipeline data.", ex);
    }
  }

  public IReadOnlyList<PipelineJobWarningSnapshot> ListJobWarnings(string jobId, int limit = 100, long? afterWarningId = null)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw new ArgumentException("Job ID must be non-empty.", nameof(jobId));
    }

    if (limit is <= 0 or > 1000)
    {
      throw new ArgumentOutOfRangeException(nameof(limit), "Warning page limit must be between 1 and 1000.");
    }

    if (afterWarningId is < 0)
    {
      throw new ArgumentOutOfRangeException(nameof(afterWarningId), "Warning cursor must be zero or greater.");
    }

    try
    {
      using var connection = OpenConnection();
      using var command = connection.CreateCommand();
      command.CommandText = """
                SELECT id, job_id, subtask_id, warning_type, priority, message, item_count, details, created_at
                FROM job_warnings
                WHERE job_id = $jobId
                  AND id > $afterWarningId
                ORDER BY id
                LIMIT $limit;
                """;
      command.Parameters.AddWithValue("$jobId", jobId);
      command.Parameters.AddWithValue("$afterWarningId", afterWarningId ?? 0);
      command.Parameters.AddWithValue("$limit", limit);
      var warnings = new List<PipelineJobWarningSnapshot>();
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        warnings.Add(new PipelineJobWarningSnapshot(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3),
            PipelineStateSerialization.DeserializeEventPriority(reader.GetString(4)),
            reader.GetString(5),
            reader.GetInt32(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetString(8)));
      }

      return warnings;
    }
    catch (SqliteException ex)
    {
      throw QueryError(PipelineErrorCode.Conflict, "job_warnings_query_failed", "Job warning query failed while reading persisted warning history.", ex);
    }
    catch (JsonException ex)
    {
      throw QueryError(PipelineErrorCode.ValidationError, "invalid_job_warning_data", "Job warning query encountered invalid persisted pipeline data.", ex);
    }
  }

  private static IReadOnlyList<PipelineSubtaskStateSnapshot> ListSubtaskStates(SqliteCommand command, string jobId)
  {
    command.Parameters.Clear();
    command.CommandText = """
            SELECT id, job_id, stage_id, display_name, execution_class, state, total_items, ready_items, queued_items, active_items, completed_items, failed_items, blocked_items, blocked_reasons, last_checkpoint, created_at, started_at, completed_at
            FROM job_subtasks
            WHERE job_id = $jobId
            ORDER BY created_at, id;
        """;
    command.Parameters.AddWithValue("$jobId", jobId);
    var snapshots = new List<PipelineSubtaskStateSnapshot>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var persistedState = PipelineStateSerialization.DeserializeSubtaskState(reader.GetString(5));
      snapshots.Add(new PipelineSubtaskStateSnapshot(
          reader.GetString(0),
          reader.GetString(1),
          ReadPersistedStageId(reader.GetString(2), "job_subtasks.stage_id"),
          reader.GetString(3),
          PipelineStateSerialization.DeserializeExecutionClass(reader.GetString(4)),
          persistedState,
          PipelineJobStateDerivation.IsTerminalSubtaskState(persistedState) ? persistedState : null,
          new PipelineSubtaskStateCounts(
              reader.GetInt32(6),
              reader.GetInt32(7),
              reader.GetInt32(8),
              reader.GetInt32(9),
              reader.GetInt32(10),
              reader.GetInt32(11),
              reader.GetInt32(12)),
          reader.GetString(13),
          reader.IsDBNull(14) ? null : reader.GetString(14),
          reader.GetString(15),
          reader.IsDBNull(16) ? null : reader.GetString(16),
          reader.IsDBNull(17) ? null : reader.GetString(17)));
    }

    return snapshots;
  }

  /// <summary>A persisted DAG whose edges do not name valid stages is invalid job state data.</summary>
  private static void ValidateResolvedDagEdges(string resolvedDagJson)
  {
    using var document = JsonDocument.Parse(resolvedDagJson);
    if (!document.RootElement.TryGetProperty("edges", out var edges) || edges.ValueKind != JsonValueKind.Array)
    {
      throw new JsonException("Resolved DAG must include an 'edges' array.");
    }

    foreach (var edge in edges.EnumerateArray())
    {
      ReadRequiredDagStageId(edge, "toStageId");
      ReadRequiredDagStageId(edge, "fromStageId");
    }
  }

  private static StageId ReadRequiredDagStageId(JsonElement edge, string propertyName)
  {
    if (!edge.TryGetProperty(propertyName, out var stageIdElement) || stageIdElement.ValueKind != JsonValueKind.String)
    {
      throw new JsonException($"Resolved DAG edge must include '{propertyName}'.");
    }

    var stageId = stageIdElement.GetString();
    if (string.IsNullOrWhiteSpace(stageId))
    {
      throw new JsonException($"Resolved DAG edge property '{propertyName}' must be non-empty.");
    }

    if (!StageId.IsValid(stageId))
    {
      throw new JsonException($"Resolved DAG edge property '{propertyName}' must be a valid stage ID.");
    }

    return new StageId(stageId);
  }

  private static StageId ReadPersistedStageId(string value, string source)
  {
    if (!StageId.IsValid(value))
    {
      throw new JsonException($"Persisted stage ID from '{source}' must be valid.");
    }

    return new StageId(value);
  }

  internal SqliteConnection OpenConnection() =>
      PipelineSqlite.Open(databasePath, LibraryConnectionMode.Read, "PRAGMA foreign_keys = ON;");

  private static PipelineJobType DeserializeJobType(string value) => value switch
  {
    "import" => PipelineJobType.Import,
    "enrichment" => PipelineJobType.Enrichment,
    "rerun" => PipelineJobType.Rerun,
    _ => throw new JsonException($"Unsupported pipeline job type '{value}'."),
  };

  private static JobState DeserializeJobState(string value) => value switch
  {
    "creating" => JobState.Creating,
    "pending" => JobState.Pending,
    "running" => JobState.Running,
    "paused" => JobState.Paused,
    "resuming" => JobState.Resuming,
    "cancelling" => JobState.Cancelling,
    "completed" => JobState.Completed,
    "completed_with_errors" => JobState.CompletedWithErrors,
    "failed" => JobState.Failed,
    "cancelled" => JobState.Cancelled,
    _ => throw new JsonException($"Unsupported job state '{value}'."),
  };

  private static PipelineSchedulerException QueryError(PipelineErrorCode code, string rule, string message, Exception innerException) =>
      new(code, rule, message, innerException);
}

internal static class PipelineJobEventStore
{
  public static void InsertInfo(SqliteCommand command, string jobId, string? subtaskId, string message, object? details, string createdAt) =>
      InsertEvent(command, jobId, subtaskId, "info", EventPriority.Normal, message, details, createdAt);

  public static void InsertStateChange(SqliteCommand command, string jobId, string? subtaskId, string entity, string oldState, string newState, string createdAt) =>
      InsertEvent(command, jobId, subtaskId, "state_change", EventPriority.Normal, $"{entity} state changed from {oldState} to {newState}.", new
      {
        entity,
        oldState,
        newState,
      }, createdAt);

  public static void InsertWarning(SqliteCommand command, string jobId, string? subtaskId, string warningType, string message, int itemCount, string createdAt, EventPriority priority = EventPriority.Normal, object? details = null) =>
      InsertEvent(command, jobId, subtaskId, "warning", priority, message, CreateWarningDetailsJson(warningType, itemCount, details), createdAt, detailsAlreadySerialized: true);

  public static void InsertWarnings(SqliteCommand command, string jobId, string? subtaskId, IReadOnlyList<StageExecutionWarning> warnings, string createdAt)
  {
    const int BatchSize = 100;
    for (var batchStart = 0; batchStart < warnings.Count; batchStart += BatchSize)
    {
      var batchCount = Math.Min(BatchSize, warnings.Count - batchStart);
      var values = new List<string>(batchCount);
      command.Parameters.Clear();
      command.Parameters.AddWithValue("$jobId", jobId);
      command.Parameters.AddWithValue("$subtaskId", subtaskId is null ? DBNull.Value : subtaskId);
      command.Parameters.AddWithValue("$eventType", "warning");
      command.Parameters.AddWithValue("$priority", PipelineStateSerialization.SerializeEventPriority(EventPriority.Normal));
      command.Parameters.AddWithValue("$createdAt", createdAt);

      for (var index = 0; index < batchCount; index++)
      {
        var warning = warnings[batchStart + index];
        var messageParameter = $"$message{index.ToString(CultureInfo.InvariantCulture)}";
        var detailsParameter = $"$details{index.ToString(CultureInfo.InvariantCulture)}";
        values.Add($"($jobId, $subtaskId, $eventType, $priority, {messageParameter}, {detailsParameter}, $createdAt)");
        command.Parameters.AddWithValue(messageParameter, warning.Message);
        command.Parameters.AddWithValue(detailsParameter, CreateWarningDetailsJson(warning.WarningType, 1, null));
      }

      command.CommandText = $"""
                INSERT INTO job_events (job_id, subtask_id, event_type, priority, message, details, created_at)
                VALUES {string.Join(", ", values)};
                """;
      command.ExecuteNonQuery();
    }
  }

  public static void InsertError(SqliteCommand command, string jobId, string? subtaskId, string message, object? details, string createdAt) =>
      InsertEvent(command, jobId, subtaskId, "error", EventPriority.Critical, message, details, createdAt);

  private static void InsertEvent(SqliteCommand command, string jobId, string? subtaskId, string eventType, EventPriority priority, string message, object? details, string createdAt, bool detailsAlreadySerialized = false)
  {
    command.Parameters.Clear();
    command.CommandText = """
            INSERT INTO job_events (job_id, subtask_id, event_type, priority, message, details, created_at)
            VALUES ($jobId, $subtaskId, $eventType, $priority, $message, $details, $createdAt);
            """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$subtaskId", subtaskId is null ? DBNull.Value : subtaskId);
    command.Parameters.AddWithValue("$eventType", eventType);
    command.Parameters.AddWithValue("$priority", PipelineStateSerialization.SerializeEventPriority(priority));
    command.Parameters.AddWithValue("$message", message);
    command.Parameters.AddWithValue("$details", details is null ? DBNull.Value : detailsAlreadySerialized ? details : JsonSerializer.Serialize(details));
    command.Parameters.AddWithValue("$createdAt", createdAt);
    command.ExecuteNonQuery();
  }

  private static string CreateWarningDetailsJson(string warningType, int itemCount, object? details) => JsonSerializer.Serialize(new
  {
    warningType,
    itemCount,
    details,
  });
}

internal static class PipelineStateSerialization
{
  public static string SerializeJobState(JobState state) => state switch
  {
    JobState.Creating => "creating",
    JobState.Pending => "pending",
    JobState.Running => "running",
    JobState.Paused => "paused",
    JobState.Resuming => "resuming",
    JobState.Cancelling => "cancelling",
    JobState.Completed => "completed",
    JobState.CompletedWithErrors => "completed_with_errors",
    JobState.Failed => "failed",
    JobState.Cancelled => "cancelled",
    _ => throw new JsonException($"Unsupported job state '{state}'."),
  };

  public static string SerializeEventPriority(EventPriority priority) => priority switch
  {
    EventPriority.Critical => "CRITICAL",
    EventPriority.High => "HIGH",
    EventPriority.Normal => "NORMAL",
    EventPriority.Low => "LOW",
    _ => throw new JsonException($"Unsupported event priority '{priority}'."),
  };

  public static EventPriority DeserializeEventPriority(string value) => value switch
  {
    "CRITICAL" => EventPriority.Critical,
    "HIGH" => EventPriority.High,
    "NORMAL" => EventPriority.Normal,
    "LOW" => EventPriority.Low,
    _ => throw new JsonException($"Unsupported event priority '{value}'."),
  };

  public static string SerializeSubtaskState(SubtaskState state) => state switch
  {
    SubtaskState.Pending => "pending",
    SubtaskState.Running => "running",
    SubtaskState.Paused => "paused",
    SubtaskState.Completed => "completed",
    SubtaskState.CompletedWithErrors => "completed_with_errors",
    SubtaskState.Failed => "failed",
    SubtaskState.Cancelled => "cancelled",
    SubtaskState.Skipped => "skipped",
    _ => throw new JsonException($"Unsupported subtask state '{state}'."),
  };

  public static string SerializeExecutionClass(PipelineExecutionClass executionClass) => executionClass switch
  {
    PipelineExecutionClass.StreamingItemWorker => "streaming-item-worker",
    PipelineExecutionClass.ConvergenceSweep => "convergence-sweep",
    PipelineExecutionClass.ProviderBound => "provider-bound",
    PipelineExecutionClass.ModelBoundBatch => "model-bound-batch",
    _ => throw new JsonException($"Unsupported pipeline execution class '{executionClass}'."),
  };

  public static SubtaskState DeserializeSubtaskState(string value) => value switch
  {
    "pending" => SubtaskState.Pending,
    "running" => SubtaskState.Running,
    "paused" => SubtaskState.Paused,
    "completed" => SubtaskState.Completed,
    "completed_with_errors" => SubtaskState.CompletedWithErrors,
    "failed" => SubtaskState.Failed,
    "cancelled" => SubtaskState.Cancelled,
    "skipped" => SubtaskState.Skipped,
    _ => throw new JsonException($"Unsupported subtask state '{value}'."),
  };

  public static PipelineExecutionClass DeserializeExecutionClass(string value) => value switch
  {
    "streaming-item-worker" => PipelineExecutionClass.StreamingItemWorker,
    "convergence-sweep" => PipelineExecutionClass.ConvergenceSweep,
    "provider-bound" => PipelineExecutionClass.ProviderBound,
    "model-bound-batch" => PipelineExecutionClass.ModelBoundBatch,
    _ => throw new JsonException($"Unsupported pipeline execution class '{value}'."),
  };

  public static string FormatUtc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
