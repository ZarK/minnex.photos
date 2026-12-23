using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <param name="JobId">The job that extracted the evidence.</param>
public sealed record RawMetadataRecordRow(
        string RecordId,
        string JobId,
        string FileCopyId,
        string RevisionId,
        string ExtractionVersion,
        string ExtractedAt,
        int FieldCount,
        int SourceCount,
        int WarningCount,
        int SidecarCount,
        int TechnicalEvidenceCount);

public sealed record RawMetadataCollectionPage(int Limit, int Offset);

/// <param name="Address">
/// Where the candidate sits in its evidence, when it was mapped from evidence; <see cref="FieldId"/>
/// is its text form.
/// </param>
public sealed record RawMetadataFieldRow(
        string FieldId,
        string NormalizedName,
        string? NormalizedValue,
        string ValueType,
        string RawValue,
        string Source,
        string SourceCategory,
        string ExtractedByAdapter,
        string SourceFile,
        double? ConfidenceHint,
        string RecordRelationship,
        int FieldIndex,
        EvidenceAddress? Address = null);

public sealed record RawMetadataWarningRow(
        string WarningId,
        string WarningType,
        string Severity,
        string Message,
        string Source,
        string SourceCategory,
        string ExtractedByAdapter,
        string SourceFile,
        string? ContextJson,
        string CreatedAt);

public sealed record DetectedSidecarRow(
        string SidecarId,
        string SidecarPath,
        string SidecarType,
        string SourceCategory,
        string DetectedByAdapter,
        string DetectedAt,
        string Relationship,
        string Status);

public sealed record TechnicalMediaProfileEvidenceRow(
        string EvidenceId,
        string PropertyName,
        string? PropertyValue,
        string ValueType,
        string RawValue,
        string Source,
        string SourceCategory,
        string ExtractedByAdapter,
        string SourceFile,
        double? ConfidenceHint,
        string EvidenceRelationship);

public sealed record RawMetadataRecordDetail(
        RawMetadataRecordRow Record,
        IReadOnlyList<RawMetadataFieldRow> Fields,
        int FieldTotal,
        IReadOnlyList<RawMetadataWarningRow> Warnings,
        int WarningTotal,
        IReadOnlyList<DetectedSidecarRow> Sidecars,
        int SidecarTotal,
        IReadOnlyList<TechnicalMediaProfileEvidenceRow> TechnicalProfileEvidence,
        int TechnicalEvidenceTotal,
        RawMetadataCollectionPage Page);

public sealed record RawMetadataFieldLookup(
        string FieldName,
        IReadOnlyList<RawMetadataFieldRow> Values,
        int Total,
        RawMetadataCollectionPage Page);

public sealed record RawMetadataExtractionSummary(
        string JobId,
        int RecordCount,
        int FieldCount,
        IReadOnlyDictionary<string, int> SourceCategoryCounts,
        int WarningCount,
        int FailedItemCount,
        int BlockedItemCount,
        int TechnicalProfileRecordCount,
        int TechnicalEvidenceCount,
        int SidecarCount,
        IReadOnlyDictionary<string, int> SidecarTypeCounts);

/// <summary>
/// Answers the metadata-record and extraction-summary requests. A metadata record is the stored
/// evidence of one revision of a file copy mapped with the current mapping and the file copy's
/// current path, paged in memory; the summary reads the extraction subtask's item counts and
/// counters.
/// </summary>
public sealed class MetadataEvidenceQueries
{
  /// <summary>The extraction subtasks of a job; it reads <c>idx_subtasks_job</c>.</summary>
  internal const string ExtractionSubtasksSql = """
          SELECT id, completed_items, failed_items, blocked_items
          FROM job_subtasks
          WHERE job_id = $jobId AND stage_id = $stageId;
          """;

  private readonly string databasePath;

  public MetadataEvidenceQueries(string databasePath)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    this.databasePath = databasePath;
  }

  /// <summary>The metadata record of one revision of a file copy; without a revision, of its active revision.</summary>
  public RawMetadataRecordDetail GetRawMetadataRecord(string fileCopyId, string? revisionId, RawMetadataCollectionPage page)
  {
    ValidateFileCopyId(fileCopyId);
    ValidatePage(page);
    var (file, evidence, mapped) = Load(fileCopyId, revisionId);
    var record = new RawMetadataRecordRow(
            string.Create(CultureInfo.InvariantCulture, $"{file.RevisionId}@{evidence.EvidenceVersion}"),
            evidence.ExtractionJobId,
            file.FileCopyId,
            file.RevisionId,
            ExtractionVersion(evidence),
            evidence.ExtractedAt,
            mapped.Candidates.Count,
            mapped.Candidates.Select(candidate => candidate.Source).Distinct(StringComparer.Ordinal).Count(),
            mapped.Warnings.Count,
            mapped.Sidecars.Count,
            mapped.TechnicalProfile.Count);
    var warnings = mapped.Warnings
            .Select((warning, index) => new RawMetadataWarningRow(
                    Id("w", index),
                    warning.WarningType,
                    warning.Severity,
                    warning.Message,
                    warning.Source,
                    warning.SourceCategory,
                    warning.ExtractedByAdapter,
                    warning.SourceFile,
                    warning.ContextJson,
                    evidence.ExtractedAt))
            .ToArray();
    var sidecars = mapped.Sidecars
            .Select((sidecar, index) => new DetectedSidecarRow(
                    Id("s", index),
                    sidecar.SidecarPath,
                    sidecar.SidecarType,
                    sidecar.SourceCategory,
                    sidecar.DetectedByAdapter,
                    evidence.ExtractedAt,
                    sidecar.Relationship,
                    sidecar.Status))
            .ToArray();
    var technical = mapped.TechnicalProfile
            .Select((row, index) => new TechnicalMediaProfileEvidenceRow(
                    Id("t", index),
                    row.PropertyName,
                    row.PropertyValue,
                    row.ValueType,
                    row.RawValue,
                    row.Source,
                    row.SourceCategory,
                    row.ExtractedByAdapter,
                    row.SourceFile,
                    row.ConfidenceHint,
                    row.EvidenceRelationship))
            .OrderBy(row => row.PropertyName, StringComparer.Ordinal)
            .ToArray();
    return new RawMetadataRecordDetail(
            record,
            PageOf(mapped.Candidates, page),
            mapped.Candidates.Count,
            PageOf(warnings, page),
            warnings.Length,
            PageOf(sidecars, page),
            sidecars.Length,
            PageOf(technical, page),
            technical.Length,
            page);
  }

  public RawMetadataFieldLookup GetFieldValues(string fileCopyId, string? revisionId, string fieldName, RawMetadataCollectionPage page)
  {
    ValidateFileCopyId(fileCopyId);
    ValidateFieldName(fieldName);
    ValidatePage(page);
    var (_, _, mapped) = Load(fileCopyId, revisionId);
    var values = mapped.Candidates.Where(candidate => candidate.NormalizedName == fieldName).ToArray();
    return new RawMetadataFieldLookup(fieldName, PageOf(values, page), values.Length, page);
  }

  /// <summary>
  /// The item counts of the job's extraction subtask and the counters it added, read from one
  /// snapshot. Counts belong to the job that did the work: a later job that extracts the same files
  /// adds to its own counts.
  /// </summary>
  public RawMetadataExtractionSummary GetExtractionSummary(string jobId)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_job_id", "Job ID must be non-empty.");
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var transaction = connection.BeginTransaction();
    EnsureJobExists(connection, transaction, jobId);
    var subtaskIds = new List<string>();
    int recordCount = 0, failedItemCount = 0, blockedItemCount = 0;
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = ExtractionSubtasksSql;
      command.Parameters.AddWithValue("$jobId", jobId);
      command.Parameters.AddWithValue("$stageId", PipelineReferenceStages.MetadataExtractionStageId.Value);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        subtaskIds.Add(reader.GetString(0));
        recordCount += reader.GetInt32(1);
        failedItemCount += reader.GetInt32(2);
        blockedItemCount += reader.GetInt32(3);
      }
    }

    var counts = subtaskIds.SelectMany(subtaskId => SubtaskCounts.Read(connection, subtaskId, transaction)).ToArray();
    transaction.Commit();
    var sourceCategoryCounts = Distribution(counts, ExtractionCounters.FieldCategory);
    var sidecarTypeCounts = Distribution(counts, ExtractionCounters.SidecarType);
    return new RawMetadataExtractionSummary(
            jobId,
            recordCount,
            sourceCategoryCounts.Values.Sum(),
            sourceCategoryCounts,
            Total(counts, ExtractionCounters.Warnings),
            failedItemCount,
            blockedItemCount,
            Total(counts, ExtractionCounters.TechnicalProfileFiles),
            Total(counts, ExtractionCounters.TechnicalProperties),
            sidecarTypeCounts.Values.Sum(),
            sidecarTypeCounts);
  }

  /// <summary>
  /// The evidence schema, the mapping that produced the response and every tool of the document,
  /// for example <c>evidence-v2; mapping-v5; exiftool 13.59; ffprobe 8.1.2</c>.
  /// </summary>
  private static string ExtractionVersion(StoredEvidence evidence) =>
          string.Join(
                  "; ",
                  new[]
                  {
                    string.Create(CultureInfo.InvariantCulture, $"evidence-v{evidence.SchemaVersion}"),
                    string.Create(CultureInfo.InvariantCulture, $"mapping-v{MetadataEvidenceMapper.Version}"),
                  }.Concat(evidence.Document.Tools
                          .OrderBy(tool => tool.Key, StringComparer.Ordinal)
                          .Select(tool => $"{tool.Key} {tool.Value}")));

  private (DiscoveredFileRow File, StoredEvidence Evidence, MappedEvidence Mapped) Load(string fileCopyId, string? revisionId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT COALESCE($revisionId, active_revision_id), EXISTS (SELECT 1 FROM file_copy_revisions WHERE id = $revisionId AND file_copy_id = $fileCopyId)
          FROM file_copies WHERE id = $fileCopyId;
          """;
      command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
      command.Parameters.AddWithValue("$revisionId", (object?)revisionId ?? DBNull.Value);
      using var reader = command.ExecuteReader();
      if (!reader.Read())
      {
        throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "file_copy_not_found", $"File copy '{fileCopyId}' was not found.");
      }

      if (revisionId is not null && reader.GetInt64(1) == 0)
      {
        throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "revision_not_found", $"Revision '{revisionId}' of file copy '{fileCopyId}' was not found.");
      }

      revisionId = reader.IsDBNull(0) ? null : reader.GetString(0);
    }

    var file = revisionId is null ? null : ImportDiscoveryRepository.ReadRevision(connection, revisionId);
    var evidence = file is null ? null : MetadataEvidenceStore.Read(connection, file.RevisionId);
    if (file is null || evidence is null)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "metadata_record_not_found", $"No raw metadata record exists for file copy '{fileCopyId}'.");
    }

    return (file, evidence, ResolutionFieldBatchReader.Map(connection, file, evidence));
  }

  private static IReadOnlyList<T> PageOf<T>(IReadOnlyList<T> rows, RawMetadataCollectionPage page) =>
          rows.Skip(page.Offset).Take(page.Limit).ToArray();

  private static string Id(string prefix, int index) => string.Create(CultureInfo.InvariantCulture, $"{prefix}{index}");

  private static Dictionary<string, int> Distribution(IEnumerable<SubtaskCount> counts, string counter) =>
          counts
                  .Where(count => count.Counter == counter)
                  .GroupBy(count => count.Label, StringComparer.Ordinal)
                  .OrderBy(group => group.Key, StringComparer.Ordinal)
                  .ToDictionary(group => group.Key, group => checked((int)group.Sum(count => count.Total)), StringComparer.Ordinal);

  private static int Total(IEnumerable<SubtaskCount> counts, string counter) =>
          checked((int)counts.Where(count => count.Counter == counter).Sum(count => count.Total));

  private static void EnsureJobExists(SqliteConnection connection, SqliteTransaction transaction, string jobId)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT COUNT(*) FROM jobs WHERE id = $jobId;";
    command.Parameters.AddWithValue("$jobId", jobId);
    if (Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 1)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "job_not_found", $"Job '{jobId}' was not found.");
    }
  }

  private static void ValidatePage(RawMetadataCollectionPage page)
  {
    ArgumentNullException.ThrowIfNull(page);
    if (page.Limit is < 1 or > 500)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_limit", "Limit must be between 1 and 500.");
    }

    if (page.Offset < 0)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_offset", "Offset must be zero or greater.");
    }
  }

  private static void ValidateFileCopyId(string fileCopyId)
  {
    if (string.IsNullOrWhiteSpace(fileCopyId))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_file_copy_id", "File copy ID must be non-empty.");
    }
  }

  private static void ValidateFieldName(string fieldName)
  {
    if (string.IsNullOrWhiteSpace(fieldName)
            || fieldName.Length > 128
            || fieldName[0] is < 'a' or > 'z'
            || fieldName.Any(character => !(character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_')))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_field_name", "Field name must use lowercase letters, digits, and underscores and begin with a letter.");
    }
  }
}
