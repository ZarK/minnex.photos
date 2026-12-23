using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The counters that metadata resolution adds per subtask; the resolution summary reads them.</summary>
public static class ResolutionCounters
{
  /// <summary>Library fields whose valid candidates disagreed, summed over the resolved items.</summary>
  public const string ConflictFields = "conflict_fields";

  /// <summary>Library fields per category (label) of their winning candidate.</summary>
  public const string SelectedCategory = "selected_category";

  /// <summary>Resolved file copies without a value per resolution-core field (label); camera settings never count.</summary>
  public const string NullField = "null_field";

  /// <summary>The counter deltas of the given resolved file copies.</summary>
  public static IReadOnlyList<SubtaskCount> Of(IEnumerable<FileCopyResolution> items)
  {
    ArgumentNullException.ThrowIfNull(items);
    var totals = new Dictionary<(string Counter, string Label), long>();
    void Add(string counter, string label, long value) => totals[(counter, label)] = totals.GetValueOrDefault((counter, label)) + value;
    foreach (var item in items)
    {
      Add(ConflictFields, string.Empty, item.ConflictCount);
      foreach (var decision in item.FieldDecisions)
      {
        if (decision.SelectedCandidate is { } candidate)
        {
          Add(SelectedCategory, candidate.SourceCategory, 1);
        }

        if (decision.Value is null && !MetadataResolutionEngine.IsPassThroughField(decision.FieldName))
        {
          Add(NullField, decision.FieldName, 1);
        }
      }
    }

    return totals
            .Select(total => new SubtaskCount(total.Key.Counter, total.Key.Label, total.Value))
            .OrderBy(count => count.Counter, StringComparer.Ordinal)
            .ThenBy(count => count.Label, StringComparer.Ordinal)
            .ToArray();
  }
}

/// <summary>
/// Resolves metadata values per file copy: for the revision of each work item, one resolution
/// and one provenance document, and the minnex item values that follow the file copy it shows. A
/// pending revision is resolved too; its values reach the minnex item when a check activates it. A
/// discarded or damaged revision is left as it is. Each lane reads the resolution ruleset once. A
/// batch reads its files and their evidence with one query each, maps and resolves them in memory,
/// and the batch commit writes the rows inside the engine write transaction.
/// </summary>
public sealed class ResolveMetadataStageExecutor : IBatchStageExecutor
{
  internal const string MissingRawMetadataReason = "Missing raw metadata";
  internal const string DiscoveredFileNotFoundMessage = "Discovered file not found";

  private static readonly StageLaneProfile Profile = new(64, 2);
  private readonly ImportDiscoveryRepository discoveryRepository;
  private readonly MetadataResolutionEngine resolutionEngine;
  private readonly Func<DateTimeOffset> clock;

  public ResolveMetadataStageExecutor(string databasePath, Func<DateTimeOffset>? utcNow = null)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    discoveryRepository = new ImportDiscoveryRepository(databasePath, clock);
    resolutionEngine = new MetadataResolutionEngine(clock);
  }

  public StageId StageId => PipelineReferenceStages.ResolveMetadataStageId;

  /// <summary>Receives the minnex item of each resolved file copy, once its values committed.</summary>
  internal ILibraryChangeSink? LibraryChanges { get; init; }

  /// <summary>
  /// Receives the minnex items to resolve again when a commit changed the path date evidence they
  /// were resolved with: a folder or name group's verdict (<see cref="PathTimeStore.Refresh"/>), a
  /// folder's series or a camera's proof (<see cref="FileNameTimeStore.Outdated"/>).
  /// </summary>
  internal EngineDerivationRequests? Derivations { get; init; }

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    using var connection = PipelineSqlite.OpenRead(context.DatabasePath);
    var rules = ResolutionRulesetRepository.GetRules(connection);
    return new ResolveLane(this, context.DatabasePath, context.JobId, context.SubtaskId, rules, DatePrefixEnabled(context.JobParams));
  }

  private sealed class ResolveLane : IStageLane
  {
    private readonly ResolveMetadataStageExecutor executor;
    private readonly string databasePath;
    private readonly string jobId;
    private readonly string subtaskId;
    private readonly IReadOnlyList<ResolutionRule> rules;
    private readonly bool datePrefixEnabled;

    public ResolveLane(
        ResolveMetadataStageExecutor executor,
        string databasePath,
        string jobId,
        string subtaskId,
        IReadOnlyList<ResolutionRule> rules,
        bool datePrefixEnabled)
    {
      this.executor = executor;
      this.databasePath = databasePath;
      this.jobId = jobId;
      this.subtaskId = subtaskId;
      this.rules = rules;
      this.datePrefixEnabled = datePrefixEnabled;
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      ArgumentNullException.ThrowIfNull(items);
      cancellationToken.ThrowIfCancellationRequested();

      IReadOnlyDictionary<string, DiscoveredFileRow> filesByItemId;
      IReadOnlyList<(string ItemId, DiscoveredFileRow File)> otherCopies;
      IReadOnlyDictionary<string, ResolutionInput> inputsByFileId;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        filesByItemId = executor.discoveryRepository.LoadDiscoveredFiles(connection, jobId, items);
        otherCopies = ImportDiscoveryRepository.ReadOtherCopies(connection, jobId, items, filesByItemId);
        inputsByFileId = ResolutionFieldBatchReader.Read(connection, filesByItemId.Values.Concat(otherCopies.Select(copy => copy.File)).ToArray());
      }

      var outcomes = new List<ItemResolution>(items.Count);
      foreach (var item in items)
      {
        if (cancellationToken.IsCancellationRequested)
        {
          // The items not resolved yet get no result and return to ready.
          break;
        }

        if (!filesByItemId.TryGetValue(item.ItemId, out var file))
        {
          outcomes.Add(ItemResolution.Finished(item.ItemId, new StageExecutionResult(false, ErrorMessage: DiscoveredFileNotFoundMessage)));
          continue;
        }

        if (file.RevisionState is null or FileCopyRevisions.Damaged)
        {
          // A revision that failed its checks or was discarded is never resolved.
          outcomes.Add(ItemResolution.Finished(item.ItemId, UnresolvedResult(file)));
          continue;
        }

        if (!inputsByFileId.TryGetValue(file.RevisionId, out var input))
        {
          outcomes.Add(ItemResolution.Finished(item.ItemId, new StageExecutionResult(false, BlockedReason: MissingRawMetadataReason)));
          continue;
        }

        var resolution = executor.resolutionEngine.Resolve(input.Candidates, rules);
        var captureTime = FileCaptureTimes.From(resolution.Decisions.GetValueOrDefault("captured_at"), file.RelativePath);
        var nameTime = FileNameTimeStore.RowOf(file, input.PathTime, input.CameraKey, captureTime, input.NameTimeTrusted);
        var member = input.PathTime is { } pathTime ? PathTimes.Member(file, pathTime, captureTime) : null;
        outcomes.Add(new ItemResolution(item.ItemId, file, input.EvidenceVersion, resolution, null, nameTime, member));
      }

      // The other copies of a minnex item a derivation names are resolved beside the one it shows;
      // their resolutions are written with the item's, and only the item has a result.
      foreach (var (itemId, copy) in otherCopies)
      {
        if (cancellationToken.IsCancellationRequested || copy.RevisionState is null or FileCopyRevisions.Damaged || !inputsByFileId.TryGetValue(copy.RevisionId, out var input))
        {
          continue;
        }

        var resolution = executor.resolutionEngine.Resolve(input.Candidates, rules);
        var captureTime = FileCaptureTimes.From(resolution.Decisions.GetValueOrDefault("captured_at"), copy.RelativePath);
        var nameTime = FileNameTimeStore.RowOf(copy, input.PathTime, input.CameraKey, captureTime, input.NameTimeTrusted);
        var member = input.PathTime is { } pathTime ? PathTimes.Member(copy, pathTime, captureTime) : null;
        outcomes.Add(new ItemResolution(itemId, copy, input.EvidenceVersion, resolution, null, nameTime, member, OtherCopy: true));
      }

      // The commit keeps no state between calls: a writer that applies it again after a rollback
      // reads the evidence versions again and adds the counters of that call only.
      return command =>
      {
        var results = new List<StageItemResult>(outcomes.Count);
        var materialized = new List<FileCopyResolution>(outcomes.Count);
        var nameTimeFolders = new List<string>();
        var nameTimeCameras = new List<string>();
        var touchedUnits = new HashSet<string>(StringComparer.Ordinal);
        var resolvedAt = SourceFolders.FormatTimestamp(executor.clock());
        foreach (var outcome in outcomes)
        {
          if (outcome.Result is not null)
          {
            results.Add(new StageItemResult(outcome.ItemId, outcome.Result));
            continue;
          }

          // Evidence replaced since the lane read it gives no result: the engine releases the item,
          // and a lane resolves it again from the new evidence. A revision a check settled since is
          // resolved again from its new state.
          var state = RevisionChecks.Read(command, outcome.File!.RevisionId);
          if (MetadataEvidenceStore.ReadVersion(command, outcome.File.RevisionId) != outcome.EvidenceVersion
              || state is null
              || state.State != outcome.File.RevisionState
              || state.FileCopyId != outcome.File.FileCopyId)
          {
            continue;
          }

          var resolved = FileCopyResolutionStore.Write(command, outcome.File, outcome.Resolution!, datePrefixEnabled, outcome.EvidenceVersion, jobId, resolvedAt);
          materialized.Add(resolved);
          CopyFileFactsStore.ForgetIfTimeChanged(command, outcome.File.FileCopyId, outcome.File.RevisionId, FileCaptureTimes.From(outcome.Resolution!.Decisions.GetValueOrDefault("captured_at"), outcome.File.RelativePath));
          FileNameTimeStore.Write(command, outcome.File.RevisionId, outcome.NameTime);
          touchedUnits.UnionWith(PathTimeStore.Write(command, outcome.File.RevisionId, outcome.File.FileCopyId, outcome.Member));
          if (FileNameTimes.HasLeadingNumber(PathKeys.Split(outcome.File.RelativePath).Name))
          {
            // A leading number can change its folder's series, and a camera time its camera's proof.
            nameTimeFolders.Add(outcome.File.FileCopyId);
            if (outcome.NameTime is { CameraAgrees: not null, CameraKey: { } cameraKey })
            {
              nameTimeCameras.Add(cameraKey);
            }
          }

          if (outcome.OtherCopy)
          {
            continue;
          }

          var minnexItemId = outcome.File.MinnexItemId;
          var changes = executor.LibraryChanges;
          results.Add(new StageItemResult(
              outcome.ItemId,
              CompletedResult(resolved, outcome.Resolution!),
              changes is null ? null : () => changes.Publish(new LibraryChange(new[] { minnexItemId }, LibraryChangeCause.Import))));
        }

        SubtaskCounts.Add(command, subtaskId, ResolutionCounters.Of(materialized));

        // The verdicts of the groups this commit changed follow their counts; files resolved under
        // another verdict, series or camera proof than holds now are resolved again.
        var outdated = new SortedSet<string>(PathTimeStore.Refresh(command, touchedUnits, resolvedAt), StringComparer.Ordinal);
        if (nameTimeFolders.Count > 0)
        {
          var lookup = new PathTimeLookup(command);
          outdated.UnionWith(FileNameTimeStore.Outdated(
              command,
              FoldersOf(command, nameTimeFolders),
              nameTimeCameras,
              row => PathTimes.Read(row.EvidencePath, new PathTimeFacts(row.SourceFolderId, row.FolderKey, null, row.CameraKey, Array.Empty<string>()), lookup).Time is not null));
        }

        if (outdated.Count > 0 && executor.Derivations is { } derivations && results.Count > 0)
        {
          var requested = derivations.Save(command, EngineDerivationRequests.FileNameTimes, outdated, EngineReason.OfJob(command, jobId, EngineDerivationRequests.FileNameTimes));
          var last = results[^1];
          results[^1] = last with { AfterCommit = CopyStageSupport.Then(last.AfterCommit, requested) };
        }

        return results;
      };
    }

    public void Dispose()
    {
    }
  }

  /// <summary>
  /// An item resolved in memory from one evidence version and waiting for materialization, with
  /// its file-name time evidence and its path date member row, or its final result.
  /// </summary>
  private sealed record ItemResolution(
      string ItemId,
      DiscoveredFileRow? File,
      int EvidenceVersion,
      MetadataResolutionResult? Resolution,
      StageExecutionResult? Result,
      FileNameTimeRow? NameTime = null,
      PathTimeMember? Member = null,
      bool OtherCopy = false)
  {
    public static ItemResolution Finished(string itemId, StageExecutionResult result) => new(itemId, null, 0, null, result);
  }

  /// <summary>The folders (source folder and folder key) of the given file copies, read in the caller's transaction.</summary>
  private static IReadOnlyList<(string SourceFolderId, string FolderKey)> FoldersOf(SqliteCommand command, IReadOnlyList<string> fileCopyIds)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT DISTINCT source_folder_id, folder_key FROM file_copies WHERE id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(fileCopyIds));
    var folders = new List<(string, string)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        folders.Add((reader.GetString(0), reader.GetString(1)));
      }
    }

    command.Parameters.Clear();
    return folders;
  }

  /// <summary>The result of an item whose revision is not resolved: its outputs name the file copy, so the item goes on.</summary>
  private static StageExecutionResult UnresolvedResult(DiscoveredFileRow file) => new(
      Success: true,
      OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
      {
        [PipelineReferenceStages.FileCopyResolutionField.Value] = file.FileCopyId,
        [PipelineReferenceStages.MinnexItemValuesField.Value] = file.MinnexItemId,
        [PipelineReferenceStages.ResolutionProvenanceField.Value] = file.RevisionId,
      },
      MinnexItemId: file.MinnexItemId);

  private static StageExecutionResult CompletedResult(FileCopyResolution resolved, MetadataResolutionResult resolution)
  {
    var outputFields = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      [PipelineReferenceStages.FileCopyResolutionField.Value] = resolved.FileCopyId,
      [PipelineReferenceStages.MinnexItemValuesField.Value] = resolved.MinnexItemId,
      [PipelineReferenceStages.ResolutionProvenanceField.Value] = resolved.RevisionId,
    };
    AddIfPresent(outputFields, PipelineReferenceStages.CapturedAtField, resolved.CapturedAt);
    AddIfPresent(outputFields, PipelineReferenceStages.LatitudeField, DecisionValue(resolution, "latitude"));
    AddIfPresent(outputFields, PipelineReferenceStages.LongitudeField, DecisionValue(resolution, "longitude"));
    AddIfPresent(outputFields, PipelineReferenceStages.CameraMakeField, DecisionValue(resolution, "camera_make"));
    AddIfPresent(outputFields, PipelineReferenceStages.CameraModelField, DecisionValue(resolution, "camera_model"));
    AddIfPresent(outputFields, PipelineReferenceStages.DimensionsField, resolved.Dimensions);
    AddIfPresent(outputFields, PipelineReferenceStages.DisplayNameField, resolved.DisplayName);

    return new StageExecutionResult(
        Success: true,
        OutputFields: outputFields,
        Warnings: resolution.Warnings
            .Select(warning => new StageExecutionWarning(warning.WarningType, warning.Message))
            .ToArray(),
        MinnexItemId: resolved.MinnexItemId);
  }

  private static void AddIfPresent(IDictionary<string, string> outputFields, FieldName field, string? value)
  {
    if (!string.IsNullOrEmpty(value))
    {
      outputFields[field.Value] = value;
    }
  }

  private static string? DecisionValue(MetadataResolutionResult resolution, string fieldName) =>
      resolution.Decisions.GetValueOrDefault(fieldName)?.Value;

  private static bool DatePrefixEnabled(JsonElement jobParams)
  {
    if (jobParams.ValueKind != JsonValueKind.Object)
    {
      return true;
    }

    if (jobParams.TryGetProperty("resolution.displayName.datePrefix", out var flatValue)
        && flatValue.ValueKind is JsonValueKind.True or JsonValueKind.False)
    {
      return flatValue.GetBoolean();
    }

    if (jobParams.TryGetProperty("resolution", out var resolution)
        && resolution.ValueKind == JsonValueKind.Object
        && resolution.TryGetProperty("displayName", out var displayName)
        && displayName.ValueKind == JsonValueKind.Object
        && displayName.TryGetProperty("datePrefix", out var datePrefix)
        && (datePrefix.ValueKind is JsonValueKind.True or JsonValueKind.False))
    {
      return datePrefix.GetBoolean();
    }

    return true;
  }
}
