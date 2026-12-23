using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Classifies what the camera or app recorded about each file copy revision: its capture profile
/// and frame signals, from the stored evidence only (no metadata tool runs). A batch reads its
/// files and their evidence with one query each, maps and resolves them in memory as resolve does
/// (the same file-name series check), classifies them, and the batch commit writes the rows. A
/// revision whose stored profile came from the same mapping version and evidence version is left
/// as it is. A pending revision is classified too; a damaged or discarded one is not.
/// </summary>
public sealed class ClassifyCaptureStageExecutor : IBatchStageExecutor
{
  public static readonly StageId ClassifyCaptureStageId = CaptureStageContracts.ClassifyCaptureStageId;
  public static readonly FieldName CaptureProfileField = CaptureStageContracts.CaptureProfileField;
  public static readonly FieldName FrameSignalsField = CaptureStageContracts.FrameSignalsField;

  /// <summary>The filter dimensions whose values a capture profile decides.</summary>
  public static readonly IReadOnlyList<string> Dimensions = new[] { "capture", "camera", "origin", "file", "source", "detail" };

  private static readonly StageLaneProfile Profile = new(64, 4);

  private readonly ImportDiscoveryRepository discoveryRepository;
  private readonly MetadataResolutionEngine resolutionEngine;
  private readonly Func<DateTimeOffset> clock;
  private readonly ILibraryChangeSink? changeSink;

  /// <param name="changeSink">Receives the minnex items whose profile changed, after the commit that stored it.</param>
  internal ClassifyCaptureStageExecutor(string databasePath, ILibraryChangeSink? changeSink = null, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    discoveryRepository = new ImportDiscoveryRepository(databasePath, clock);
    resolutionEngine = new MetadataResolutionEngine(clock);
    this.changeSink = changeSink;
  }

  public StageId StageId => ClassifyCaptureStageId;

  public StageLaneProfile LaneProfile => Profile;

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    using var connection = PipelineSqlite.OpenRead(context.DatabasePath);
    var rules = ResolutionRulesetRepository.GetRules(connection);
    return new ClassifyLane(this, context.DatabasePath, context.JobId, rules);
  }

  private sealed class ClassifyLane : IStageLane
  {
    private readonly ClassifyCaptureStageExecutor executor;
    private readonly string databasePath;
    private readonly string jobId;
    private readonly IReadOnlyList<ResolutionRule> rules;

    public ClassifyLane(ClassifyCaptureStageExecutor executor, string databasePath, string jobId, IReadOnlyList<ResolutionRule> rules)
    {
      this.executor = executor;
      this.databasePath = databasePath;
      this.jobId = jobId;
      this.rules = rules;
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      ArgumentNullException.ThrowIfNull(items);
      cancellationToken.ThrowIfCancellationRequested();

      IReadOnlyDictionary<string, DiscoveredFileRow> filesByItemId;
      IReadOnlyList<(string ItemId, DiscoveredFileRow File)> otherCopies;
      IReadOnlyDictionary<string, ResolutionInput> inputsByRevision;
      IReadOnlyDictionary<string, (int MappingVersion, int EvidenceVersion)> stored;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        filesByItemId = executor.discoveryRepository.LoadDiscoveredFiles(connection, jobId, items);
        otherCopies = ImportDiscoveryRepository.ReadOtherCopies(connection, jobId, items, filesByItemId)
            .Where(copy => copy.File.RevisionState is not (null or FileCopyRevisions.Damaged))
            .ToArray();
        var classifiable = filesByItemId.Values.Where(file => file.RevisionState is not (null or FileCopyRevisions.Damaged)).Concat(otherCopies.Select(copy => copy.File)).ToArray();
        stored = CaptureProfileStore.ReadVersions(connection, classifiable.Select(file => file.RevisionId));
        inputsByRevision = ResolutionFieldBatchReader.Read(connection, classifiable);
      }

      var outcomes = new List<Classified>(items.Count);
      foreach (var item in items)
      {
        if (cancellationToken.IsCancellationRequested)
        {
          break;
        }

        if (!filesByItemId.TryGetValue(item.ItemId, out var file))
        {
          outcomes.Add(Classified.Finished(item.ItemId, new StageExecutionResult(false, ErrorMessage: ResolveMetadataStageExecutor.DiscoveredFileNotFoundMessage)));
          continue;
        }

        // The other copies of a minnex item a derivation names are classified beside the one it
        // shows; their profiles are written with the item's, and only the item has a result.
        foreach (var (_, copy) in otherCopies.Where(copy => copy.ItemId == item.ItemId))
        {
          if (inputsByRevision.TryGetValue(copy.RevisionId, out var copyInput)
              && !(stored.TryGetValue(copy.RevisionId, out var copyVersions) && copyVersions == (CaptureProfiles.MappingVersion, copyInput.EvidenceVersion))
              && Classify(item.ItemId, copy, copyInput) is { Result: null } classified)
          {
            outcomes.Add(classified with { OtherCopy = true });
          }
        }

        if (file.RevisionState is null or FileCopyRevisions.Damaged)
        {
          outcomes.Add(Classified.Finished(item.ItemId, Completed(file, "none")));
          continue;
        }

        if (!inputsByRevision.TryGetValue(file.RevisionId, out var input))
        {
          outcomes.Add(Classified.Finished(item.ItemId, new StageExecutionResult(false, BlockedReason: ResolveMetadataStageExecutor.MissingRawMetadataReason)));
          continue;
        }

        if (stored.TryGetValue(file.RevisionId, out var versions) && versions == (CaptureProfiles.MappingVersion, input.EvidenceVersion))
        {
          outcomes.Add(Classified.Finished(item.ItemId, Completed(file, file.RevisionId)));
          continue;
        }

        outcomes.Add(Classify(item.ItemId, file, input));
      }

      return command =>
      {
        var results = new List<StageItemResult>(outcomes.Count);
        var written = new List<string>();
        var classifiedAt = SourceFolders.FormatTimestamp(executor.clock());
        foreach (var outcome in outcomes)
        {
          if (outcome.Result is not null)
          {
            results.Add(new StageItemResult(outcome.ItemId, outcome.Result));
            continue;
          }

          // Evidence replaced since the lane read it gives no result: the engine releases the item
          // and a lane classifies it again from the new evidence.
          if (MetadataEvidenceStore.ReadVersion(command, outcome.File!.RevisionId) != outcome.EvidenceVersion)
          {
            continue;
          }

          CaptureProfileStore.Upsert(command, outcome.File.RevisionId, outcome.EvidenceVersion, outcome.Profile!, outcome.Signals!, classifiedAt);
          written.Add(outcome.File.RevisionId);
          if (!outcome.OtherCopy)
          {
            results.Add(new StageItemResult(outcome.ItemId, Completed(outcome.File, outcome.File.RevisionId)));
          }
        }

        var changed = CaptureProfileStore.MinnexItemsShowing(command, written);
        if (changed.Count > 0)
        {
          CaptureProfileStore.SyncEffectiveScan(command, changed);
        }

        if (executor.changeSink is { } sink && changed.Count > 0 && results.Count > 0)
        {
          var last = results[^1];
          results[^1] = last with
          {
            AfterCommit = Chain(last.AfterCommit, () => sink.Publish(new LibraryChange(changed, LibraryChangeCause.Import, Dimensions))),
          };
        }

        return results;
      };
    }

    /// <summary>The capture profile and frame signals of one revision from its evidence, or the item's failure.</summary>
    private Classified Classify(string itemId, DiscoveredFileRow file, ResolutionInput input)
    {
      try
      {
        var resolution = executor.resolutionEngine.Resolve(input.Candidates, rules);
        var evidence = CaptureEvidence.From(input.Document, file.RelativePath, resolution, file.FileFormat);
        var profile = CaptureProfiles.Classify(evidence);
        var time = FileCaptureTimes.From(resolution.Decisions.GetValueOrDefault("captured_at"), file.RelativePath);
        var signals = FrameSignalReader.Read(evidence.Exiftool, time, cameraFile: profile.Model is not null || profile.OriginKind == CaptureOrigins.Camera, profile.Exposure);
        return new Classified(itemId, file, input.EvidenceVersion, profile, signals, null);
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        return Classified.Finished(itemId, new StageExecutionResult(false, ErrorMessage: ex.Message, ErrorStack: ex.StackTrace));
      }
    }

    public void Dispose()
    {
    }
  }

  private static Action Chain(Action? first, Action second) => first is null ? second : () =>
  {
    first();
    second();
  };

  private static StageExecutionResult Completed(DiscoveredFileRow file, string value) => new(
      Success: true,
      OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
      {
        [CaptureProfileField.Value] = value,
        [FrameSignalsField.Value] = value,
      },
      MinnexItemId: file.MinnexItemId);

  /// <summary>An item classified in memory from one evidence version and waiting for its write, or its final result.</summary>
  private sealed record Classified(
      string ItemId,
      DiscoveredFileRow? File,
      int EvidenceVersion,
      CaptureProfile? Profile,
      FrameSignals? Signals,
      StageExecutionResult? Result,
      bool OtherCopy = false)
  {
    public static Classified Finished(string itemId, StageExecutionResult result) => new(itemId, null, 0, null, null, result);
  }
}
