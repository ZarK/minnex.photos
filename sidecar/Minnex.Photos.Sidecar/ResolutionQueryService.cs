using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The file copy a resolution belongs to, and the revision it was resolved from.</summary>
public sealed record ResolvedFileCopySummary(
    string FileCopyId,
    string RevisionId,
    string MinnexItemId,
    string SourceFolderId,
    string RelativePath,
    long FileSize,
    string FileModifiedDate,
    string FileFormat);

/// <summary>The values resolved for a file copy's active revision.</summary>
public sealed record ResolvedFileCopy(
    ResolvedFileCopySummary FileCopy,
    string? CapturedAt,
    string? CapturedAtPrecision,
    string? CapturedAtTimezone,
    double? Latitude,
    double? Longitude,
    double? Altitude,
    string? CameraMake,
    string? CameraModel,
    string? LensModel,
    int? Width,
    int? Height,
    double? AspectRatio,
    double? DurationSeconds,
    int? Orientation,
    string? MimeType,
    string? Title,
    string? Description,
    string? KeywordsJson,
    double? Aperture,
    double? ExposureTime,
    int? Iso,
    double? FocalLength,
    bool? FlashFired,
    string DisplayName,
    string ResolutionVersion,
    string ResolvedAt);

public sealed record ResolutionProvenanceEntry(
    string FieldName,
    string? SelectedValue,
    string? RawFieldId,
    string? Source,
    string? SourceCategory,
    string? SourceFile,
    string SelectedBy,
    int CandidateCount,
    bool HadConflicts,
    string ResolvedAt);

public sealed record ResolutionCandidateAgeCheck(
    string Status,
    string Label,
    string PersonId,
    string PersonName);

public sealed record ResolutionCandidateEntry(
    string FieldId,
    string? Value,
    string RawValue,
    string? Precision,
    string Source,
    string SourceCategory,
    string SourceFile,
    int? RulePriority,
    bool Valid,
    bool Selected,
    bool CountsAsConflict,
    string FileCopyId,
    ResolutionCandidateAgeCheck? AgeCheck = null);

public sealed record ResolutionFieldProvenanceDetail(
    ResolutionProvenanceEntry Provenance,
    IReadOnlyList<ResolutionCandidateEntry> Candidates);

public sealed record ResolutionRuleEntry(
    string RuleId,
    string FieldName,
    int Priority,
    string SourceCategory,
    string SourcePattern,
    bool IsDefault);

public sealed record ResolutionProblemItem(
    string FileCopyId,
    string DisplayName,
    int ConflictCount,
    int NullableFieldCount);

public sealed record ResolutionJobSummary(
    string JobId,
    int ResolvedItemCount,
    int MissingRawMetadataCount,
    int ConflictCount,
    IReadOnlyDictionary<string, int> WarningCountsByType,
    IReadOnlyDictionary<string, int> SourceDistribution,
    IReadOnlyDictionary<string, int> NullableFieldCounts,
    IReadOnlyList<ResolutionProblemItem> ProblemItems);

/// <summary>
/// Reads the resolutions of file copies, their provenance documents and the resolution summary of
/// a job. A file copy's resolution is the one of its active revision. Every multi-query response
/// uses one read snapshot.
/// </summary>
public sealed class ResolutionQueryService
{
  public const int MaximumProblemItems = 25;

  /// <summary>The resolve subtasks of a job; it reads <c>idx_subtasks_job</c>.</summary>
  internal const string ResolveSubtasksSql = """
      SELECT id, completed_items, blocked_reasons
      FROM job_subtasks
      WHERE job_id = $jobId AND stage_id = $stageId;
      """;

  /// <summary>The resolve warnings of a job by type.</summary>
  internal const string WarningCountsSql = """
      SELECT warning.warning_type, SUM(warning.item_count)
      FROM job_warnings AS warning
      INNER JOIN job_subtasks AS subtask ON subtask.id = warning.subtask_id
      WHERE warning.job_id = $jobId AND subtask.stage_id = $stageId
      GROUP BY warning.warning_type
      ORDER BY warning.warning_type;
      """;

  /// <summary>The blocked reasons of resolve items whose file has no evidence.</summary>
  private static readonly string[] MissingEvidenceReasons =
  {
    ResolveMetadataStageExecutor.MissingRawMetadataReason,
    PipelineItemStore.MissingFieldsReason(new[] { PipelineReferenceStages.RawMetadataRecordField.Value }),
  };

  private readonly string databasePath;

  public ResolutionQueryService(string databasePath)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    this.databasePath = databasePath;
  }

  public ResolvedFileCopy GetFileCopyResolution(string fileCopyId)
  {
    ValidateId(fileCopyId, "file_copy");
    using var connection = OpenConnection();
    using var transaction = connection.BeginTransaction();
    var item = ReadResolution(connection, transaction, fileCopyId);
    transaction.Commit();
    return item;
  }

  /// <summary>
  /// One entry per library field of a file copy's active revision, sorted by field name; a field
  /// without a stored entry had no value and no candidate. A file copy that was never resolved has
  /// no entries.
  /// </summary>
  public IReadOnlyList<ResolutionProvenanceEntry> GetProvenance(string fileCopyId)
  {
    ValidateId(fileCopyId, "file_copy");
    using var connection = OpenConnection();
    using var transaction = connection.BeginTransaction();
    var (revisionId, mediaFileName) = ReadActiveRevision(connection, transaction, fileCopyId);
    var stored = revisionId is null ? null : ItemProvenanceStore.Read(connection, revisionId, transaction);
    transaction.Commit();
    return stored is null
        ? Array.Empty<ResolutionProvenanceEntry>()
        : MetadataResolutionEngine.LibraryFields.Select(fieldName => ToEntry(fieldName, stored, mediaFileName)).ToArray();
  }

  public ResolutionProvenanceEntry GetFieldProvenance(string fileCopyId, string fieldName)
  {
    ValidateId(fileCopyId, "file_copy");
    ValidateFieldName(fieldName);
    using var connection = OpenConnection();
    using var transaction = connection.BeginTransaction();
    var (revisionId, mediaFileName) = ReadActiveRevision(connection, transaction, fileCopyId);
    var stored = revisionId is null ? null : ItemProvenanceStore.Read(connection, revisionId, transaction);
    transaction.Commit();
    if (stored is null || !MetadataResolutionEngine.LibraryFields.Contains(fieldName, StringComparer.Ordinal))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "resolution_provenance_not_found", $"No resolution provenance exists for field '{fieldName}'.");
    }

    return ToEntry(fieldName, stored, mediaFileName);
  }

  /// <summary>
  /// The provenance of one resolved field together with all candidates reconstructed on demand from
  /// stored evidence, earlier revisions and paths, and the active resolution ruleset. When
  /// <paramref name="minnexItemId"/> is given, candidates across all active non-set-aside copies of
  /// that item are evaluated in the same read snapshot.
  /// </summary>
  public ResolutionFieldProvenanceDetail GetFieldProvenanceWithCandidates(string fileCopyId, string fieldName, string? minnexItemId = null)
  {
    ValidateId(fileCopyId, "file_copy");
    ValidateFieldName(fieldName);
    if (minnexItemId is not null)
    {
      ValidateId(minnexItemId, "minnex_item");
    }

    ResolutionProvenanceEntry provenance;
    List<DiscoveredFileRow> files;
    IReadOnlyDictionary<string, ResolutionInput> inputs;
    IReadOnlyList<ResolutionRule> rules;
    IReadOnlyList<ItemNamedAgePerson> agePeople = Array.Empty<ItemNamedAgePerson>();
    using (var connection = OpenConnection())
    {
      // Use a SQLite DEFERRED read transaction directly so shared read helpers using connection.CreateCommand()
      // all observe one consistent snapshot without holding locks past the read phase.
      using (var begin = connection.CreateCommand())
      {
        begin.CommandText = "BEGIN DEFERRED;";
        begin.ExecuteNonQuery();
      }

      try
      {
        var (revisionId, mediaFileName, copyMinnexItemId) = ReadActiveRevisionWithItem(connection, fileCopyId);
        var stored = revisionId is null ? null : ItemProvenanceStore.Read(connection, revisionId);
        if (stored is null || !MetadataResolutionEngine.LibraryFields.Contains(fieldName, StringComparer.Ordinal))
        {
          throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "resolution_provenance_not_found", $"No resolution provenance exists for field '{fieldName}'.");
        }

        provenance = ToEntry(fieldName, stored, mediaFileName);

        var targetRevisions = new List<(string FileCopyId, string RevisionId)>();
        string? effectiveItemId = copyMinnexItemId;
        if (minnexItemId is not null)
        {
          var resolvedItemId = MinnexItems.ResolveId(connection, minnexItemId)
              ?? throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "minnex_item_not_found", $"Minnex item '{minnexItemId}' was not found.");
          if (!string.Equals(copyMinnexItemId, resolvedItemId, StringComparison.Ordinal))
          {
            throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "file_copy_not_in_item", $"File copy '{fileCopyId}' does not belong to minnex item '{minnexItemId}'.");
          }

          effectiveItemId = resolvedItemId;
          targetRevisions.AddRange(ReadItemActiveRevisions(connection, resolvedItemId, fileCopyId));
        }
        else if (revisionId is not null)
        {
          targetRevisions.Add((fileCopyId, revisionId));
        }

        files = new List<DiscoveredFileRow>(targetRevisions.Count);
        foreach (var (_, targetRevisionId) in targetRevisions)
        {
          if (ImportDiscoveryRepository.ReadRevision(connection, targetRevisionId) is { } file)
          {
            files.Add(file);
          }
        }

        inputs = files.Count > 0
            ? ResolutionFieldBatchReader.Read(connection, files)
            : new Dictionary<string, ResolutionInput>(StringComparer.Ordinal);
        rules = ResolutionRulesetRepository.GetRules(connection);
        if (string.Equals(fieldName, "captured_at", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(effectiveItemId))
        {
          agePeople = ReadItemNamedAgePeople(connection, effectiveItemId);
        }
      }
      finally
      {
        using var end = connection.CreateCommand();
        end.CommandText = "ROLLBACK;";
        end.ExecuteNonQuery();
      }
    }

    var engine = new MetadataResolutionEngine();
    var evaluated = new List<(int CopyRank, int ItemOrder, ResolutionCandidateEntry Entry)>();
    RawMetadataFieldRow? primarySelected = null;
    IReadOnlyList<RawMetadataFieldRow>? primaryRawFields = null;

    if (files.FirstOrDefault(file => string.Equals(file.FileCopyId, fileCopyId, StringComparison.Ordinal)) is { } primaryFile
        && inputs.TryGetValue(primaryFile.RevisionId, out var primaryInput))
    {
      primaryRawFields = primaryInput.Candidates;
      var decision = engine.Resolve(primaryInput.Candidates, rules).Decisions.GetValueOrDefault(fieldName);
      primarySelected = decision?.SelectedCandidate;
      var primaryCandidates = engine.EvaluateCandidates(fieldName, primaryInput.Candidates, rules, decision);
      var storedWinnerIndex = provenance.RawFieldId is { Length: > 0 } rawFieldId
          ? primaryCandidates.ToList().FindIndex(candidate => string.Equals(candidate.FieldId, rawFieldId, StringComparison.Ordinal))
          : -1;
      for (var index = 0; index < primaryCandidates.Count; index++)
      {
        var candidate = primaryCandidates[index];
        var selected = storedWinnerIndex >= 0 ? index == storedWinnerIndex : candidate.Selected;
        evaluated.Add((0, index, new ResolutionCandidateEntry(
            candidate.FieldId,
            candidate.Value,
            candidate.RawValue,
            candidate.Precision,
            candidate.Source,
            candidate.SourceCategory,
            candidate.SourceFile,
            candidate.RulePriority,
            candidate.Valid,
            selected,
            selected ? false : candidate.CountsAsConflict,
            primaryFile.FileCopyId)));
      }
    }

    var copyOrder = 1;
    foreach (var file in files)
    {
      if (string.Equals(file.FileCopyId, fileCopyId, StringComparison.Ordinal)
          || !inputs.TryGetValue(file.RevisionId, out var input))
      {
        continue;
      }

      var copyCandidates = engine.EvaluateCandidates(fieldName, input.Candidates, rules);
      var rawById = input.Candidates.GroupBy(row => row.FieldId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
      var rank = copyOrder++;
      for (var index = 0; index < copyCandidates.Count; index++)
      {
        var candidate = copyCandidates[index];
        var countsAsConflict = candidate.CountsAsConflict;
        if (primarySelected is not null && primaryRawFields is not null && candidate.Valid && rawById.TryGetValue(candidate.FieldId, out var rawCandidate))
        {
          // Compare sibling copy candidates directly against the winning candidate of the primary copy.
          countsAsConflict = engine.ConflictsWith(fieldName, rawCandidate, input.Candidates, primarySelected, primaryRawFields);
        }

        evaluated.Add((rank, index, new ResolutionCandidateEntry(
            candidate.FieldId,
            candidate.Value,
            candidate.RawValue,
            candidate.Precision,
            candidate.Source,
            candidate.SourceCategory,
            candidate.SourceFile,
            candidate.RulePriority,
            candidate.Valid,
            false,
            countsAsConflict,
            file.FileCopyId)));
      }
    }

    var ordered = evaluated
        .OrderBy(item => item.Entry.Selected ? 0 : 1)
        .ThenBy(item => item.Entry.Valid ? 0 : 1)
        .ThenBy(item => item.Entry.RulePriority ?? int.MaxValue)
        .ThenBy(item => item.CopyRank)
        .ThenBy(item => item.ItemOrder)
        .Select(item => agePeople.Count > 0 && item.Entry.Valid
            ? item.Entry with { AgeCheck = EvaluateCandidateAgeCheck(item.Entry.Value, agePeople) }
            : item.Entry)
        .ToArray();

    return new ResolutionFieldProvenanceDetail(provenance, ordered);
  }

  internal sealed record ItemNamedAgePerson(
      string PersonId,
      string Name,
      People.LifeDate? Born,
      People.LifeDate? Died,
      double? AgeEst,
      double? AgeSd);

  internal const string ReadItemAgeCrossCheckSql = """
      SELECT p.id, COALESCE(p.name, ''), p.born, p.died, a.model, a.age_est, a.age_sd
      FROM faces AS f INDEXED BY idx_faces_item
      CROSS JOIN face_people AS fp ON fp.face_id = f.id
      CROSS JOIN persons AS p ON p.id = fp.owner_person_id AND p.state = 'active'
           AND p.merged_into_person_id IS NULL AND COALESCE(p.hidden, 0) = 0
           AND COALESCE(p.kind, 'person') <> 'pet' AND (p.born IS NOT NULL OR p.died IS NOT NULL)
      LEFT JOIN face_attributes AS a ON a.face_id = f.id
      WHERE f.minnex_item_id = $itemId AND f.state = 'current' AND f.kind = 'person'
      ORDER BY f.ordinal;
      """;

  private static IReadOnlyList<ItemNamedAgePerson> ReadItemNamedAgePeople(SqliteConnection connection, string minnexItemId)
  {
    using var check = connection.CreateCommand();
    check.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('faces', 'face_people', 'persons', 'face_attributes');";
    if (check.ExecuteScalar() is not long count || count < 4)
    {
      return Array.Empty<ItemNamedAgePerson>();
    }

    var people = new List<ItemNamedAgePerson>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = ReadItemAgeCrossCheckSql;
    command.Parameters.AddWithValue("$itemId", minnexItemId);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var personId = reader.GetString(0);
      var name = reader.GetString(1).Trim();
      if (string.IsNullOrEmpty(name) || !seen.Add(personId))
      {
        continue;
      }

      var born = reader.IsDBNull(2) ? null : People.LifeDate.Parse(reader.GetString(2));
      var died = reader.IsDBNull(3) ? null : People.LifeDate.Parse(reader.GetString(3));
      var model = reader.IsDBNull(4) ? null : reader.GetString(4);
      double? ageEst = null;
      double? ageSd = null;
      if (EmpiricalAgeCalibration.IsTier2AgeModel(model) && !reader.IsDBNull(5) && !reader.IsDBNull(6))
      {
        var est = reader.GetDouble(5);
        var sd = reader.GetDouble(6);
        if (double.IsFinite(est) && est >= 0.0 && double.IsFinite(sd) && sd > 0.0)
        {
          ageEst = est;
          ageSd = sd;
        }
      }

      if (ageEst is not null || born is not null || died is not null)
      {
        people.Add(new ItemNamedAgePerson(personId, name, born, died, ageEst, ageSd));
      }
    }

    return people;
  }

  /// <summary>Cross-checks a candidate <c>captured_at</c> value against named people with birth/death dates and Tier 2 age readings.</summary>
  internal static ResolutionCandidateAgeCheck? EvaluateCandidateAgeCheck(string? candidateValue, IReadOnlyList<ItemNamedAgePerson> people)
  {
    var candFrac = ParseCandidateYearFraction(candidateValue);
    if (candFrac is not { } candYear || people.Count == 0)
    {
      return null;
    }

    ResolutionCandidateAgeCheck? bestDisagree = null;
    var bestDisagreeSeverity = -1.0;
    ResolutionCandidateAgeCheck? bestAgree = null;
    var bestAgreeScore = double.MaxValue;

    foreach (var person in people)
    {
      var first = FirstWord(person.Name);
      if (person.Born is { } born)
      {
        var bornStart = born.IsYearOnly ? (double)born.Year : born.Year + ((born.Month - 1.0) / 12.0);
        if (candYear < bornStart - 0.25)
        {
          var severity = 1000.0 + (bornStart - candYear);
          if (severity > bestDisagreeSeverity)
          {
            bestDisagreeSeverity = severity;
            bestDisagree = new ResolutionCandidateAgeCheck("disagrees", $"Before {first} was born", person.PersonId, person.Name);
          }

          continue;
        }
      }

      if (person.Died is { } died)
      {
        var diedEnd = died.IsYearOnly ? died.Year + 1.0 : died.Year + (died.Month / 12.0);
        if (candYear > diedEnd + 0.25)
        {
          var severity = 950.0 + (candYear - diedEnd);
          if (severity > bestDisagreeSeverity)
          {
            bestDisagreeSeverity = severity;
            bestDisagree = new ResolutionCandidateAgeCheck("disagrees", $"After {first} died", person.PersonId, person.Name);
          }

          continue;
        }
      }

      if (person.Born is not { } bornDate || person.AgeEst is not { } ageEst || person.AgeSd is not { } ageSd)
      {
        continue;
      }

      var bornFrac = bornDate.IsYearOnly ? bornDate.Year + 0.5 : bornDate.Year + ((bornDate.Month - 0.5) / 12.0);
      var impliedAge = Math.Max(0.0, candYear - bornFrac);
      var delta = Math.Abs(impliedAge - ageEst);
      var effSd = Math.Max(ageSd, ageEst < 2.0 ? 0.25 : 0.75);
      var z = delta / effSd;

      var contradicts = (z >= 3.0 && delta >= 6.0) || (ageEst < 3.0 && delta >= 1.5);
      if (contradicts)
      {
        var severity = (z * 10.0) + delta;
        if (severity > bestDisagreeSeverity)
        {
          bestDisagreeSeverity = severity;
          var estShort = FormatCompactAgeShort(ageEst);
          var impliedShort = FormatImpliedAge(impliedAge);
          bestDisagree = new ResolutionCandidateAgeCheck(
              "disagrees",
              $"Disagrees with {first}'s age (looks {estShort}, would be {impliedShort})",
              person.PersonId,
              person.Name);
        }
      }
      else if (z <= 2.0)
      {
        // Prefer sharpest uncertainty / younger faces when multiple people agree.
        var rank = effSd + (ageEst < 12.0 ? 0.0 : 2.0) + (z * 0.5);
        if (rank < bestAgreeScore)
        {
          bestAgreeScore = rank;
          var estLabel = FormatCompactAgeWithUnits(ageEst);
          bestAgree = new ResolutionCandidateAgeCheck(
              "matches",
              $"Matches {first}'s age ({estLabel})",
              person.PersonId,
              person.Name);
        }
      }
    }

    return bestDisagree ?? bestAgree;
  }

  private static double? ParseCandidateYearFraction(string? value)
  {
    if (string.IsNullOrWhiteSpace(value) || value.Length < 4)
    {
      return null;
    }

    var text = value.Trim();
    if (!int.TryParse(text.AsSpan(0, 4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var year)
        || year is < 1800 or > 2200)
    {
      return null;
    }

    if (text.Length >= 7
        && (text[4] is '-' or ':' or '/')
        && int.TryParse(text.AsSpan(5, 2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var month)
        && month is >= 1 and <= 12)
    {
      return year + ((month - 0.5) / 12.0);
    }

    return year + 0.5;
  }

  private static string FormatCompactAgeWithUnits(double ageYears)
  {
    if (ageYears < 2.0)
    {
      var months = Math.Clamp((int)Math.Round(ageYears * 12.0, MidpointRounding.AwayFromZero), 0, 23);
      return $"~{months} mo";
    }

    var years = Math.Max(2, (int)Math.Round(ageYears, MidpointRounding.AwayFromZero));
    return $"~{years} yrs";
  }

  private static string FormatCompactAgeShort(double ageYears)
  {
    if (ageYears < 2.0)
    {
      var months = Math.Clamp((int)Math.Round(ageYears * 12.0, MidpointRounding.AwayFromZero), 0, 23);
      return $"~{months} mo";
    }

    return $"~{Math.Max(2, (int)Math.Round(ageYears, MidpointRounding.AwayFromZero))}";
  }

  private static string FormatImpliedAge(double ageYears)
  {
    if (ageYears < 2.0)
    {
      var months = Math.Clamp((int)Math.Round(ageYears * 12.0, MidpointRounding.AwayFromZero), 0, 23);
      return $"{months} mo";
    }

    return ((int)Math.Round(ageYears, MidpointRounding.AwayFromZero)).ToString(System.Globalization.CultureInfo.InvariantCulture);
  }

  private static string FirstWord(string name)
  {
    var trimmed = name.Trim();
    var space = trimmed.IndexOf(' ');
    return space > 0 ? trimmed[..space] : trimmed;
  }

  /// <summary>
  /// The provenance of a minnex item's values: while they come from resolution, the provenance of
  /// its canonical copy. An alias id reads the minnex item it resolves to.
  /// </summary>
  public (string FileCopyId, IReadOnlyList<ResolutionProvenanceEntry> Entries) GetMinnexItemProvenance(string minnexItemId)
  {
    ValidateId(minnexItemId, "minnex_item");
    string? fileCopyId;
    using (var connection = OpenConnection())
    {
      var id = MinnexItems.ResolveId(connection, minnexItemId)
          ?? throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "minnex_item_not_found", $"Minnex item '{minnexItemId}' was not found.");
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT canonical_file_copy_id FROM minnex_items WHERE id = $id;";
      command.Parameters.AddWithValue("$id", id);
      fileCopyId = command.ExecuteScalar() as string;
    }

    return (fileCopyId!, GetProvenance(fileCopyId!));
  }

  public IReadOnlyDictionary<string, IReadOnlyList<ResolutionRuleEntry>> ListRulesets()
  {
    using var connection = OpenConnection();
    using var transaction = connection.BeginTransaction();
    var rules = ReadRules(connection, transaction, null)
        .GroupBy(rule => rule.FieldName, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => (IReadOnlyList<ResolutionRuleEntry>)group.ToArray(), StringComparer.Ordinal);
    transaction.Commit();
    return rules;
  }

  public IReadOnlyList<ResolutionRuleEntry> GetRuleset(string fieldName)
  {
    ValidateFieldName(fieldName);
    using var connection = OpenConnection();
    using var transaction = connection.BeginTransaction();
    var rules = ReadRules(connection, transaction, fieldName);
    if (rules.Count == 0)
    {
      throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "resolution_ruleset_not_found", $"No active resolution ruleset exists for field '{fieldName}'.");
    }

    transaction.Commit();
    return rules;
  }

  /// <summary>
  /// The resolve item counts and counters of the job, its resolve warnings and its problem items.
  /// Counts belong to the job that did the work; the problem items are the items whose current
  /// provenance this job wrote.
  /// </summary>
  public ResolutionJobSummary GetJobSummary(string jobId)
  {
    ValidateJobId(jobId);
    using var connection = OpenConnection();
    using var transaction = connection.BeginTransaction();
    EnsureJobExists(connection, transaction, jobId);
    var subtaskIds = new List<string>();
    int resolvedItemCount = 0, missingRawMetadataCount = 0;
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = ResolveSubtasksSql;
      command.Parameters.AddWithValue("$jobId", jobId);
      command.Parameters.AddWithValue("$stageId", PipelineReferenceStages.ResolveMetadataStageId.Value);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        subtaskIds.Add(reader.GetString(0));
        resolvedItemCount += reader.GetInt32(1);
        var blockedReasons = JsonSerializer.Deserialize<Dictionary<string, int>>(reader.GetString(2)) ?? new Dictionary<string, int>();
        missingRawMetadataCount += MissingEvidenceReasons.Sum(reason => blockedReasons.GetValueOrDefault(reason));
      }
    }

    var counts = subtaskIds.SelectMany(subtaskId => SubtaskCounts.Read(connection, subtaskId, transaction)).ToArray();
    var warningCounts = ReadDistribution(connection, transaction, WarningCountsSql, jobId);
    var problemItems = ItemProvenanceStore.ReadProblemItems(connection, jobId, MaximumProblemItems, transaction);
    transaction.Commit();
    return new ResolutionJobSummary(
        jobId,
        resolvedItemCount,
        missingRawMetadataCount,
        checked((int)counts.Where(count => count.Counter == ResolutionCounters.ConflictFields).Sum(count => count.Total)),
        warningCounts,
        Distribution(counts, ResolutionCounters.SelectedCategory),
        Distribution(counts, ResolutionCounters.NullField),
        problemItems);
  }

  private static ResolvedFileCopy ReadResolution(SqliteConnection connection, SqliteTransaction transaction, string fileCopyId)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT copy.id, revision.id, copy.minnex_item_id, copy.source_folder_id, copy.relative_path, revision.size, revision.modified_time, copy.file_format,
               resolution.captured_at, resolution.captured_at_precision, resolution.captured_at_timezone, resolution.latitude, resolution.longitude, resolution.altitude,
               resolution.camera_make, resolution.camera_model, resolution.lens_model, resolution.width, resolution.height, resolution.aspect_ratio, resolution.duration_seconds,
               resolution.orientation, resolution.mime_type, resolution.title, resolution.description, resolution.keywords, resolution.display_name, resolution.resolution_version, resolution.resolved_at,
               resolution.aperture, resolution.exposure_time, resolution.iso, resolution.focal_length, resolution.flash_fired
        FROM file_copies AS copy
        INNER JOIN file_copy_revisions AS revision ON revision.id = copy.active_revision_id
        INNER JOIN file_copy_resolutions AS resolution ON resolution.revision_id = revision.id
        WHERE copy.id = $fileCopyId;
        """;
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "file_copy_resolution_not_found", $"No resolution exists for file copy '{fileCopyId}'.");
    }

    var summary = new ResolvedFileCopySummary(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt64(5), FileTimes.Format(reader.GetInt64(6)), reader.GetString(7));
    return new ResolvedFileCopy(summary, NullableString(reader, 8), NullableString(reader, 9), NullableString(reader, 10), NullableDouble(reader, 11), NullableDouble(reader, 12), NullableDouble(reader, 13), NullableString(reader, 14), NullableString(reader, 15), NullableString(reader, 16), NullableInt(reader, 17), NullableInt(reader, 18), NullableDouble(reader, 19), NullableDouble(reader, 20), NullableInt(reader, 21), NullableString(reader, 22), NullableString(reader, 23), NullableString(reader, 24), NullableString(reader, 25), NullableDouble(reader, 29), NullableDouble(reader, 30), NullableInt(reader, 31), NullableDouble(reader, 32), reader.IsDBNull(33) ? null : reader.GetInt32(33) == 1, reader.GetString(26), reader.GetString(27), reader.GetString(28));
  }

  /// <summary>
  /// The API entry of one library field. The source file is the sidecar file's name for a sidecar
  /// candidate, the media file's name for another candidate, and null without a candidate; the raw
  /// field id is the candidate's address in the evidence version the item was resolved from.
  /// </summary>
  private static ResolutionProvenanceEntry ToEntry(string fieldName, StoredProvenance stored, string mediaFileName)
  {
    if (!stored.Document.Fields.TryGetValue(fieldName, out var entry))
    {
      return new ResolutionProvenanceEntry(fieldName, null, null, null, null, null, "no_valid_candidates", 0, false, stored.ResolvedAt);
    }

    var hasSource = entry.Source is not null;
    return new ResolutionProvenanceEntry(
        fieldName,
        entry.Value,
        hasSource ? new EvidenceAddress(stored.EvidenceVersion, entry.File ?? string.Empty, entry.Source!, entry.Position).Format() : null,
        entry.Source,
        entry.Category,
        hasSource ? entry.File ?? mediaFileName : null,
        entry.By,
        entry.Candidates,
        entry.Conflict,
        stored.ResolvedAt);
  }

  /// <summary>The active revision and file name of a file copy; the file copy must exist.</summary>
  private static (string? RevisionId, string FileName) ReadActiveRevision(SqliteConnection connection, SqliteTransaction transaction, string fileCopyId)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT active_revision_id, relative_path FROM file_copies WHERE id = $fileCopyId;";
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    using var reader = command.ExecuteReader();
    return reader.Read()
        ? (reader.IsDBNull(0) ? null : reader.GetString(0), PathKeys.Split(reader.GetString(1)).Name)
        : throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "file_copy_not_found", $"File copy '{fileCopyId}' was not found.");
  }

  private static (string? RevisionId, string FileName, string MinnexItemId) ReadActiveRevisionWithItem(SqliteConnection connection, string fileCopyId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT active_revision_id, relative_path, minnex_item_id FROM file_copies WHERE id = $fileCopyId;";
    command.Parameters.AddWithValue("$fileCopyId", fileCopyId);
    using var reader = command.ExecuteReader();
    return reader.Read()
        ? (reader.IsDBNull(0) ? null : reader.GetString(0), PathKeys.Split(reader.GetString(1)).Name, reader.GetString(2))
        : throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "file_copy_not_found", $"File copy '{fileCopyId}' was not found.");
  }

  internal const string ItemActiveRevisionsSql = """
      SELECT c.id, c.active_revision_id
      FROM file_copies AS c
      LEFT JOIN file_copy_intent AS i ON i.file_copy_id = c.id
      WHERE c.minnex_item_id = $minnexItemId
        AND c.state <> 'replaced'
        AND c.active_revision_id IS NOT NULL
        AND (c.id = $primaryFileCopyId OR COALESCE(i.set_aside, 0) = 0)
      ORDER BY CASE WHEN c.id = $primaryFileCopyId THEN 0 ELSE 1 END, c.first_seen_at, c.id;
      """;

  private static IReadOnlyList<(string FileCopyId, string RevisionId)> ReadItemActiveRevisions(SqliteConnection connection, string minnexItemId, string primaryFileCopyId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = ItemActiveRevisionsSql;
    command.Parameters.AddWithValue("$minnexItemId", minnexItemId);
    command.Parameters.AddWithValue("$primaryFileCopyId", primaryFileCopyId);
    var rows = new List<(string, string)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add((reader.GetString(0), reader.GetString(1)));
    }

    return rows;
  }

  private static IReadOnlyList<ResolutionRuleEntry> ReadRules(SqliteConnection connection, SqliteTransaction transaction, string? fieldName)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT id, field_name, priority, source_category, source_pattern, is_default
        FROM resolution_rulesets
        WHERE $fieldName IS NULL OR field_name = $fieldName
        ORDER BY field_name, priority, id;
        """;
    command.Parameters.AddWithValue("$fieldName", fieldName is null ? DBNull.Value : fieldName);
    using var reader = command.ExecuteReader();
    var rules = new List<ResolutionRuleEntry>();
    while (reader.Read())
    {
      rules.Add(new ResolutionRuleEntry(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5) == 1));
    }

    return rules;
  }

  private static IReadOnlyDictionary<string, int> ReadDistribution(SqliteConnection connection, SqliteTransaction transaction, string sql, string jobId)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$stageId", PipelineReferenceStages.ResolveMetadataStageId.Value);
    using var reader = command.ExecuteReader();
    var counts = new Dictionary<string, int>(StringComparer.Ordinal);
    while (reader.Read()) counts.Add(reader.GetString(0), reader.GetInt32(1));
    return counts;
  }

  private static IReadOnlyDictionary<string, int> Distribution(IEnumerable<SubtaskCount> counts, string counter) =>
      counts
          .Where(count => count.Counter == counter)
          .GroupBy(count => count.Label, StringComparer.Ordinal)
          .OrderBy(group => group.Key, StringComparer.Ordinal)
          .ToDictionary(group => group.Key, group => checked((int)group.Sum(count => count.Total)), StringComparer.Ordinal);

  private static void EnsureJobExists(SqliteConnection connection, SqliteTransaction transaction, string jobId)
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

  internal SqliteConnection OpenConnection() =>
      PipelineSqlite.Open(databasePath, LibraryConnectionMode.Read, "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;");

  private static void ValidateId(string id, string kind)
  {
    if (string.IsNullOrWhiteSpace(id))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, $"invalid_{kind}_id", $"The {kind.Replace('_', ' ')} id must be non-empty.");
    }
  }

  private static void ValidateJobId(string jobId)
  {
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_job_id", "Job ID must be non-empty.");
    }
  }

  private static void ValidateFieldName(string fieldName)
  {
    if (string.IsNullOrWhiteSpace(fieldName) || fieldName.Length > 128 || fieldName[0] is < 'a' or > 'z' || fieldName.Any(character => !(character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_')))
    {
      throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_field_name", "Field name must use lowercase letters, digits, and underscores and begin with a letter.");
    }
  }

  private static string? NullableString(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
  private static int? NullableInt(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
  private static double? NullableDouble(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);
}
