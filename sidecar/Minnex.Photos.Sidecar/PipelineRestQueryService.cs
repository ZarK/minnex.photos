using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

public sealed record PipelineJobListQuery(
    IReadOnlyList<string> States,
    string? Type,
    string? Search,
    int Limit,
    int Offset);

public sealed record PipelineJobListResult(IReadOnlyList<PipelineJobListRow> Jobs, int Limit, int Offset, int Total);

/// <param name="WorkId">The work a background job belongs to (<see cref="EngineWork"/>), which tells why it runs; null for other jobs.</param>
/// <param name="ExportTargetFolder">The target folder of an export job and of its reruns (<see cref="ExportJobs"/>); null for other jobs.</param>
public sealed record PipelineJobListRow(
    string JobId,
    string Type,
    string Name,
    string State,
    int TotalItems,
    int CompletedItems,
    int FailedItems,
    int WarningCount,
    int ErrorCount,
    string CreatedAt,
    string? StartedAt,
    string? CompletedAt,
    string? WorkId,
    string? ExportTargetFolder,
    string? Profile = null);

public sealed record PipelineItemListQuery(
    IReadOnlyList<string> States,
    string? BlockedReason,
    int Limit,
    int Offset);

public sealed record PipelineItemListResult(IReadOnlyList<PipelineItemRow> Items, int Limit, int Offset, int Total);

public sealed record PipelineItemRow(
    string ItemId,
    string JobId,
    string SubtaskId,
    string? FilePath,
    string? MinnexItemId,
    int ItemIndex,
    string State,
    string? BlockedReason,
    string? ErrorMessage,
    string? ErrorStack,
    string? OutputFieldsJson,
    string CreatedAt,
    string? StartedAt,
    string? CompletedAt);

public sealed class PipelineRestQueryService
{
  private static readonly HashSet<string> JobStates = new(StringComparer.Ordinal)
    {
        "creating", "pending", "running", "paused", "resuming", "cancelling", "completed", "completed_with_errors", "failed", "cancelled",
    };

  private static readonly HashSet<string> JobTypes = new(StringComparer.Ordinal)
    {
        "import", "enrichment", "rerun",
    };

  private static readonly HashSet<string> ItemStates = new(StringComparer.Ordinal)
    {
        "ready", "queued", "active", "completed", "failed", "blocked",
    };

  private readonly string databasePath;
  private readonly MetadataEvidenceQueries metadataQueries;

  public PipelineRestQueryService(string databasePath)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    this.databasePath = databasePath;
    metadataQueries = new MetadataEvidenceQueries(databasePath);
  }

  public RawMetadataRecordDetail GetRawMetadataRecord(string fileCopyId, string? revisionId, RawMetadataCollectionPage page) =>
          metadataQueries.GetRawMetadataRecord(fileCopyId, revisionId, page);

  public RawMetadataFieldLookup GetRawMetadataFieldValues(string fileCopyId, string? revisionId, string fieldName, RawMetadataCollectionPage page) =>
          metadataQueries.GetFieldValues(fileCopyId, revisionId, fieldName, page);

  public RawMetadataExtractionSummary GetExtractionSummary(string jobId) =>
          metadataQueries.GetExtractionSummary(jobId);

  public PipelineJobListResult ListJobs(PipelineJobListQuery query)
  {
    ArgumentNullException.ThrowIfNull(query);
    ValidateLimitOffset(query.Limit, query.Offset, maxLimit: 500);
    ValidateTokens(query.States, JobStates, "invalid_job_state_filter", "Job state filter contains an unsupported state.");
    if (query.Type is not null && !JobTypes.Contains(query.Type))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_job_type_filter", "Job type filter must be import, enrichment, or rerun.");
    }

    using var connection = OpenConnection();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var filters = new List<string>();
    if (query.States.Count > 0)
    {
      filters.Add(InClause(command, "state", query.States, "state"));
    }

    if (query.Type is not null)
    {
      filters.Add("type = $type");
      command.Parameters.AddWithValue("$type", query.Type);
    }

    if (!string.IsNullOrWhiteSpace(query.Search))
    {
      filters.Add("name LIKE $search ESCAPE '\\'");
      command.Parameters.AddWithValue("$search", $"%{EscapeLike(query.Search)}%");
    }

    var where = filters.Count == 0 ? string.Empty : $"WHERE {string.Join(" AND ", filters)}";
    command.CommandText = $"SELECT COUNT(*) FROM jobs {where};";
    var total = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);

    command.CommandText = $"""
            SELECT id, type, name, state, total_items, completed_items, failed_items, warning_count, error_count, created_at, started_at, completed_at,
                   json_extract(job_params, '$.work.workId'), json_extract(job_params, '$.export.targetFolder'), profile
            FROM jobs
            {where}
            ORDER BY created_at DESC, id DESC
            LIMIT $limit OFFSET $offset;
            """;
    command.Parameters.AddWithValue("$limit", query.Limit);
    command.Parameters.AddWithValue("$offset", query.Offset);
    var rows = new List<PipelineJobListRow>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        rows.Add(new PipelineJobListRow(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.GetInt32(8),
            reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetString(14)));
      }
    }

    transaction.Commit();
    return new PipelineJobListResult(rows, query.Limit, query.Offset, total);
  }

  public PipelineItemListResult ListItems(string jobId, string subtaskId, PipelineItemListQuery query)
  {
    ArgumentNullException.ThrowIfNull(query);
    ValidateJobAndSubtaskIds(jobId, subtaskId);
    ValidateLimitOffset(query.Limit, query.Offset, maxLimit: 1000);
    ValidateTokens(query.States, ItemStates, "invalid_item_state_filter", "Item state filter contains an unsupported state.");
    using var connection = OpenConnection();
    using var transaction = connection.BeginTransaction();
    EnsureJobExists(connection, jobId, transaction);
    EnsureSubtaskExists(connection, jobId, subtaskId, transaction);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var filters = new List<string> { "job_id = $jobId", "subtask_id = $subtaskId" };
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    if (query.States.Count > 0)
    {
      filters.Add(InClause(command, "state", query.States, "state"));
    }

    if (query.BlockedReason is not null)
    {
      filters.Add("blocked_reason = $blockedReason");
      command.Parameters.AddWithValue("$blockedReason", query.BlockedReason);
    }

    var where = $"WHERE {string.Join(" AND ", filters)}";
    command.CommandText = $"SELECT COUNT(*) FROM job_subtask_items {where};";
    var total = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    command.CommandText = $"""
            SELECT id, job_id, subtask_id, file_path, minnex_item_id, item_index, state, blocked_reason, error_message, error_stack, output_fields, created_at, started_at, completed_at
            FROM job_subtask_items
            {where}
            ORDER BY item_index, id
            LIMIT $limit OFFSET $offset;
            """;
    command.Parameters.AddWithValue("$limit", query.Limit);
    command.Parameters.AddWithValue("$offset", query.Offset);
    var rows = new List<PipelineItemRow>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        rows.Add(ReadItem(reader));
      }
    }

    transaction.Commit();
    return new PipelineItemListResult(rows, query.Limit, query.Offset, total);
  }

  public PipelineItemRow GetItem(string jobId, string subtaskId, string itemId)
  {
    ValidateJobAndSubtaskIds(jobId, subtaskId);
    if (string.IsNullOrWhiteSpace(itemId))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_item_id", "Item ID must be non-empty.");
    }

    using var connection = OpenConnection();
    EnsureJobExists(connection, jobId);
    EnsureSubtaskExists(connection, jobId, subtaskId);
    using var command = connection.CreateCommand();
    command.CommandText = """
            SELECT id, job_id, subtask_id, file_path, minnex_item_id, item_index, state, blocked_reason, error_message, error_stack, output_fields, created_at, started_at, completed_at
            FROM job_subtask_items
            WHERE job_id = $jobId AND subtask_id = $subtaskId AND id = $itemId;
            """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    command.Parameters.AddWithValue("$itemId", itemId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "item_not_found", $"Item '{itemId}' was not found.");
    }

    return ReadItem(reader);
  }

  private static PipelineItemRow ReadItem(SqliteDataReader reader) => new(
      reader.GetString(0),
      reader.GetString(1),
      reader.GetString(2),
      reader.IsDBNull(3) ? null : reader.GetString(3),
      reader.IsDBNull(4) ? null : reader.GetString(4),
      reader.GetInt32(5),
      reader.GetString(6),
      reader.IsDBNull(7) ? null : reader.GetString(7),
      reader.IsDBNull(8) ? null : reader.GetString(8),
      reader.IsDBNull(9) ? null : reader.GetString(9),
      reader.IsDBNull(10) ? null : reader.GetString(10),
      reader.GetString(11),
      reader.IsDBNull(12) ? null : reader.GetString(12),
      reader.IsDBNull(13) ? null : reader.GetString(13));

  private static void ValidateJobAndSubtaskIds(string jobId, string subtaskId)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_job_id", "Job ID must be non-empty.");
    }

    if (string.IsNullOrWhiteSpace(subtaskId))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_subtask_id", "Subtask ID must be non-empty.");
    }
  }

  private static void ValidateLimitOffset(int limit, int offset, int maxLimit)
  {
    if (limit <= 0 || limit > maxLimit)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_limit", $"Limit must be between 1 and {maxLimit}.");
    }

    if (offset < 0)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_offset", "Offset must be zero or greater.");
    }
  }

  private static void ValidateTokens(IReadOnlyList<string> tokens, HashSet<string> allowed, string rule, string message)
  {
    if (tokens.Any(token => !allowed.Contains(token)))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, rule, message);
    }
  }

  private static string InClause(SqliteCommand command, string columnName, IReadOnlyList<string> values, string parameterPrefix)
  {
    var names = new List<string>();
    for (var index = 0; index < values.Count; index++)
    {
      var parameterName = $"${parameterPrefix}{index}";
      names.Add(parameterName);
      command.Parameters.AddWithValue(parameterName, values[index]);
    }

    return $"{columnName} IN ({string.Join(", ", names)})";
  }

  private void EnsureJobExists(SqliteConnection connection, string jobId, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT COUNT(*) FROM jobs WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "job_not_found", $"Job '{jobId}' was not found.");
    }
  }

  private void EnsureSubtaskExists(SqliteConnection connection, string jobId, string subtaskId, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT COUNT(*) FROM job_subtasks WHERE job_id = $jobId AND id = $subtaskId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$subtaskId", subtaskId);
    if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "subtask_not_found", $"Subtask '{subtaskId}' was not found for job '{jobId}'.");
    }
  }

  internal SqliteConnection OpenConnection() =>
      PipelineSqlite.Open(databasePath, LibraryConnectionMode.Read, "PRAGMA foreign_keys = ON;");

  private static string EscapeLike(string value) => value
      .Replace("\\", "\\\\", StringComparison.Ordinal)
      .Replace("%", "\\%", StringComparison.Ordinal)
      .Replace("_", "\\_", StringComparison.Ordinal);
}
