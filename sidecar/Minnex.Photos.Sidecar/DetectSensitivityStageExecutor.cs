using System.Globalization;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// detect_sensitivity: the sensitivity detector's reading of each minnex item, a second sensitive
/// signal beside the fast path's zero-shot readings. It reads the <c>medium</c> tier of the revision
/// the minnex item shows and runs the detector on the shared model lane in batches. While the
/// detector is not installed, items complete without a reading and are assessed without it; a
/// minnex item already assessed is assessed again when its reading arrives. A tier that cannot be decoded or reached,
/// and a reading that is not a number, fail their own minnex item with a problem of <see cref="TierProblems"/>, stored
/// with the failed read.
/// </summary>
public sealed class DetectSensitivityStageExecutor : IBatchStageExecutor, IPreparedStageExecutor
{
  public const int StageVersion = 1;

  public const string MissingTierReason = "Missing medium thumbnail tier";

  /// <summary>The output of an item read while the detector is not installed.</summary>
  public const string NotInstalledOutput = "not_installed";

  /// <summary>The output of an item skipped while sensitivity detection is turned off.</summary>
  public const string DisabledOutput = "disabled";

  public const string NotInstalledWarning = "These photos are checked again later.";

  private static readonly StageLaneProfile Profile = new(SensitivityDetector.DefaultBatchSize, MaxLanes: 4);

  private readonly string databasePath;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly LoadedModel<SensitivityDetector> detector;
  private readonly Func<CancellationToken, SensitivityReader> reader;
  private readonly ModelRuntime runtime;
  private readonly SensitivityDerivation? sensitivity;
  private readonly AiChangePublisher changes;

  public DetectSensitivityStageExecutor(string databasePath, ModelRuntime runtime, Func<DateTimeOffset>? utcNow = null)
      : this(databasePath, runtime, null, null, utcNow)
  {
  }

  /// <param name="reader">The detector the stage reads with; the installed detector when not given.</param>
  internal DetectSensitivityStageExecutor(string databasePath, ModelRuntime runtime, SensitivityDerivation? sensitivity, AiChangePublisher? changes, Func<DateTimeOffset>? utcNow = null, Func<CancellationToken, SensitivityReader>? reader = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    ArgumentNullException.ThrowIfNull(runtime);
    this.runtime = runtime;
    this.sensitivity = sensitivity;
    this.changes = changes ?? AiChangePublisher.None;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    detector = new LoadedModel<SensitivityDetector>(token => SensitivityDetector.Load(runtime, runtime.Registry.Verify(ModelCatalog.SensitivityDetectorId, token)));
    this.reader = reader ?? (token => SensitivityReader.Of(detector.Get(token)));
  }

  public StageId StageId => AiStages.DetectSensitivityStageId;

  public StageLaneProfile LaneProfile => Profile;

  /// <summary>Optional multi-Node compute pool; null or inactive keeps execution 100% local in-process.</summary>
  internal INodeComputePool? ComputePool { get; init; }

  /// <summary>Optional live AI execution policy enforcing Scope 1 library pause and Scope 2 local worker toggle.</summary>
  internal IAiExecutionPolicy? AiPolicy { get; init; }

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    var priority = ModelWorkPriority.Background(StageId.Value, context.Priority ?? AiStages.DetectSensitivityPriority);
    return new AiBatchLane((items, cancellationToken) => Execute(items, priority, cancellationToken));
  }

  /// <summary>Opens the detector's session when an import starts, before its first tier is made.</summary>
  public void Prepare()
  {
    if (runtime.UnavailableReason is not null || !IsInstalled(runtime))
    {
      return;
    }

    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      if (!SensitivitySettingsStore.Read(connection).Checking)
      {
        return;
      }
    }
    catch (Microsoft.Data.Sqlite.SqliteException)
    {
      return;
    }

    try
    {
      detector.Get(CancellationToken.None).PrepareSession();
    }
    catch (Exception ex) when (ex is ModelUnavailableException or IOException or InvalidOperationException)
    {
      // The stage's first batch reports why the detector cannot run.
    }
  }

  /// <summary>Whether the detector's files are installed; a damaged file counts as not installed.</summary>
  public static bool IsInstalled(ModelRuntime runtime) =>
      runtime.Registry.Status(ModelCatalog.SensitivityDetectorId).State is ModelInstallState.Installed or ModelInstallState.Verifying or ModelInstallState.Ready;

  private StageBatchCommit Execute(IReadOnlyList<PipelineWorkItem> items, ModelWorkPriority priority, CancellationToken cancellationToken)
  {
    if (AiPolicy?.IsLibraryAiPaused == true)
    {
      var pausedReason = AiPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library.";
      return StageBatch.Results(items.Select(item => new StageItemResult(item.ItemId, AiResults.Blocked(pausedReason))).ToList());
    }

    var results = new List<StageItemResult>(items.Count);
    var pending = new List<(PipelineWorkItem Item, ShownTier Tier)>();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      if (!SensitivitySettingsStore.Read(connection).Checking)
      {
        foreach (var item in items)
        {
          results.Add(new StageItemResult(
              item.ItemId,
              item.MinnexItemId is null
                  ? AiResults.Blocked(AiResults.MissingMinnexItemReason)
                  : Completed(item.MinnexItemId, DisabledOutput)));
        }

        return StageBatch.Results(results);
      }

      foreach (var item in items)
      {
        var tier = item.MinnexItemId is null ? null : ShownTiers.Find(connection, item.MinnexItemId, ThumbnailTiers.Medium);
        if (AiResults.Unreadable(tier) is { } reason)
        {
          results.Add(new StageItemResult(item.ItemId, AiResults.Blocked(reason)));
          continue;
        }

        if (tier!.TierPath is null || tier.RevisionId is null)
        {
          results.Add(new StageItemResult(item.ItemId, AiResults.Blocked(MissingTierReason)));
          continue;
        }

        if (ImageReadingStore.FindSensitivityDetector(connection, tier.MinnexItemId) is { IsRead: true } stored && IsCurrent(stored, tier))
        {
          results.Add(new StageItemResult(item.ItemId, Completed(tier.MinnexItemId, stored.Score!.Value.ToString("R", CultureInfo.InvariantCulture))));
          continue;
        }

        pending.Add((item, tier));
      }
    }

    if (pending.Count == 0)
    {
      return StageBatch.Results(results);
    }

    var readAt = ReferenceStatisticsStore.Format(utcNow());
    if (ComputePool is { } pool && pool.IsRemotePoolActive(cancellationToken))
    {
      if (TryExecuteOnPool(pool, pending, results, readAt, cancellationToken) is { } poolCommit)
      {
        return poolCommit;
      }
    }

    if (AiPolicy?.IsLibraryAiPaused == true)
    {
      var pausedReason = AiPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library.";
      results.AddRange(pending.Select(entry => new StageItemResult(entry.Item.ItemId, AiResults.Blocked(pausedReason))));
      return StageBatch.Results(results);
    }

    if (AiPolicy?.IsLocalWorkerEnabled == false)
    {
      results.AddRange(pending.Select(entry => new StageItemResult(entry.Item.ItemId, AiResults.Blocked("This computer is turned off for AI jobs."))));
      return StageBatch.Results(results);
    }

    SensitivityReader model;
    try
    {
      model = reader(cancellationToken);
    }
    catch (ModelUnavailableException)
    {
      var warning = new StageExecutionWarning("sensitivity_detector_not_installed", NotInstalledWarning);
      results.AddRange(pending.Select(entry => new StageItemResult(entry.Item.ItemId, Completed(entry.Tier.MinnexItemId, NotInstalledOutput) with { Warnings = new[] { warning } })));
      return StageBatch.Results(results);
    }

    var writes = new List<StoredSensitivityDetectorReading>();
    var inputs = new List<float[]>();
    var decoded = new List<(PipelineWorkItem Item, ShownTier Tier)>();
    var decodedItems = new HashSet<string>(StringComparer.Ordinal);
    var duplicates = new List<(PipelineWorkItem Item, string MinnexItemId)>();
    foreach (var (item, tier) in pending)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (decodedItems.Contains(tier.MinnexItemId))
      {
        duplicates.Add((item, tier.MinnexItemId));
        continue;
      }

      try
      {
        inputs.Add(model.Prepare(PhotoPixels.Decode(tier.TierPath!)));
        decoded.Add((item, tier));
        decodedItems.Add(tier.MinnexItemId);
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        // The decoder's own words name the file, so they stay in the stack of the failure.
        var problem = TierProblems.Of(tier.TierPath!, ex);
        writes.Add(Row(tier, ImageReadingStore.FailedState, null, problem, model, readAt));
        results.Add(new StageItemResult(item.ItemId, AiResults.Failed(problem) with { ErrorStack = ex.ToString() }));
      }
    }

    var scores = inputs.Count == 0
        ? Array.Empty<double>()
        : model.Read(inputs, priority, cancellationToken);
    var scoreByItem = new Dictionary<string, double>(StringComparer.Ordinal);
    for (var index = 0; index < decoded.Count; index++)
    {
      var (item, tier) = decoded[index];
      if (index >= scores.Length || !double.IsFinite(scores[index]))
      {
        // A reading that is not a number is the failure of its photo alone: the other readings of the batch are stored.
        writes.Add(Row(tier, ImageReadingStore.FailedState, null, TierProblems.NoNumber, model, readAt));
        results.Add(new StageItemResult(item.ItemId, AiResults.Failed(TierProblems.NoNumber)));
        continue;
      }

      var score = Math.Clamp(scores[index], 0d, 1d);
      scoreByItem[tier.MinnexItemId] = score;
      writes.Add(Row(tier, ImageReadingStore.ReadState, score, null, model, readAt));
      results.Add(new StageItemResult(item.ItemId, Completed(tier.MinnexItemId, score.ToString("R", CultureInfo.InvariantCulture))));
    }

    foreach (var (item, minnexItemId) in duplicates)
    {
      results.Add(new StageItemResult(item.ItemId, scoreByItem.TryGetValue(minnexItemId, out var score)
          ? Completed(minnexItemId, score.ToString("R", CultureInfo.InvariantCulture))
          : AiResults.Failed(TierProblems.NoNumber)));
    }

    var written = writes.Select(write => write.MinnexItemId).ToArray();
    return CommitBatch(writes, results, written);
  }

  private StageBatchCommit? TryExecuteOnPool(
      INodeComputePool pool,
      List<(PipelineWorkItem Item, ShownTier Tier)> pending,
      List<StageItemResult> priorResults,
      string readAt,
      CancellationToken cancellationToken)
  {
    var modelDef = ModelCatalog.Find(ModelCatalog.SensitivityDetectorId);
    var poolItems = new List<PoolAnalyzeItem>(pending.Count);
    var ready = new List<(PipelineWorkItem Item, ShownTier Tier)>(pending.Count);
    var duplicates = new List<(PipelineWorkItem Item, string MinnexItemId)>();
    var readFailed = new List<(PipelineWorkItem Item, ShownTier Tier, string Problem, string Stack)>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    foreach (var (item, tier) in pending)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (!seen.Add(tier.MinnexItemId))
      {
        duplicates.Add((item, tier.MinnexItemId));
        continue;
      }

      try
      {
        var bytes = NodeComputePool.ReadThumbnailBytes(tier.TierPath!);
        poolItems.Add(new PoolAnalyzeItem(tier.MinnexItemId, bytes));
        ready.Add((item, tier));
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        readFailed.Add((item, tier, TierProblems.Of(tier.TierPath!, ex), ex.ToString()));
      }
    }

    PoolDispatchOutcome outcome;
    try
    {
      outcome = pool.TryAnalyzeBatch(poolItems, new[] { "sensitivity" }, "background", cancellationToken);
    }
    catch (ModelPinMismatchException ex)
    {
      var mismatchResults = new List<StageItemResult>(priorResults);
      foreach (var (item, _, problem, stack) in readFailed)
      {
        mismatchResults.Add(new StageItemResult(item.ItemId, AiResults.Failed(problem) with { ErrorStack = stack }));
      }

      foreach (var (item, _) in ready)
      {
        mismatchResults.Add(new StageItemResult(item.ItemId, AiResults.Failed(ex.Message)));
      }

      foreach (var (item, _) in duplicates)
      {
        mismatchResults.Add(new StageItemResult(item.ItemId, AiResults.Failed(ex.Message)));
      }

      return StageBatch.Results(mismatchResults);
    }

    if (outcome.FallbackToLocal || outcome.Batch is null)
    {
      return null;
    }

    var byId = outcome.Batch.Results.ToDictionary(r => r.Id, StringComparer.Ordinal);
    var writes = new List<StoredSensitivityDetectorReading>(pending.Count);
    var results = new List<StageItemResult>(priorResults);
    var scoreByItem = new Dictionary<string, double>(StringComparer.Ordinal);
    foreach (var (item, tier, problem, stack) in readFailed)
    {
      writes.Add(Row(tier, ImageReadingStore.FailedState, null, problem, modelDef.Id, modelDef.Revision, readAt));
      results.Add(new StageItemResult(item.ItemId, AiResults.Failed(problem) with { ErrorStack = stack }));
    }

    foreach (var (item, tier) in ready)
    {
      if (!byId.TryGetValue(tier.MinnexItemId, out var entry))
      {
        return null;
      }

      var raw = PoolOutputParser.ReadSensitivityScore(entry.Outputs);
      if (raw is not { } scoreValue || !double.IsFinite(scoreValue))
      {
        writes.Add(Row(tier, ImageReadingStore.FailedState, null, TierProblems.NoNumber, modelDef.Id, modelDef.Revision, readAt));
        results.Add(new StageItemResult(item.ItemId, AiResults.Failed(TierProblems.NoNumber)));
        continue;
      }

      var score = Math.Clamp(scoreValue, 0d, 1d);
      scoreByItem[tier.MinnexItemId] = score;
      writes.Add(Row(tier, ImageReadingStore.ReadState, score, null, modelDef.Id, modelDef.Revision, readAt));
      results.Add(new StageItemResult(item.ItemId, Completed(tier.MinnexItemId, score.ToString("R", CultureInfo.InvariantCulture))));
    }

    foreach (var (item, minnexItemId) in duplicates)
    {
      results.Add(new StageItemResult(item.ItemId, scoreByItem.TryGetValue(minnexItemId, out var score)
          ? Completed(minnexItemId, score.ToString("R", CultureInfo.InvariantCulture))
          : AiResults.Failed(TierProblems.NoNumber)));
    }

    return CommitBatch(writes, results, writes.Select(write => write.MinnexItemId).ToArray());
  }

  private StageBatchCommit CommitBatch(List<StoredSensitivityDetectorReading> writes, List<StageItemResult> results, string[] written)
  {
    return command =>
    {
      foreach (var write in writes)
      {
        ImageReadingStore.UpsertSensitivityDetector(command, write);
      }

      // A minnex item assessed before its reading existed is assessed again with it.
      var derived = sensitivity is null ? SensitivityChanges.None : sensitivity.Derive(command, EmbedImageStageExecutor.AssessedItems(command, written));
      return AiResults.WithAfterCommit(results, derived.Any ? () => changes.Publish(derived, LibraryChangeCause.Import) : null);
    };
  }

  private static StoredSensitivityDetectorReading Row(ShownTier tier, string state, double? score, string? problem, SensitivityReader model, string readAt) =>
      Row(tier, state, score, problem, model.ModelId, model.ModelRevision, readAt);

  private static StoredSensitivityDetectorReading Row(ShownTier tier, string state, double? score, string? problem, string modelId, string? modelRevision, string readAt) => new(
      tier.MinnexItemId,
      state,
      score,
      problem,
      modelId,
      modelRevision,
      tier.RevisionId!,
      tier.SizeTier,
      tier.TierSha256,
      StageVersion,
      readAt);

  private static bool IsCurrent(StoredSensitivityDetectorReading stored, ShownTier tier) =>
      stored.ModelId == ModelCatalog.SensitivityDetectorId
      && stored.SourceRevisionId == tier.RevisionId
      && stored.SourceTier == tier.SizeTier
      && stored.SourceTierSha256 == tier.TierSha256
      && stored.StageVersion == StageVersion;

  private static StageExecutionResult Completed(string minnexItemId, string score) => AiResults.Completed(minnexItemId, new Dictionary<string, string>(StringComparer.Ordinal)
  {
    [AiStages.SensitivityDetectorScoreField.Value] = score,
  });
}

/// <summary>The detector as the stage reads with it: its model, the input it makes of a picture, and the readings of a batch of inputs in their order.</summary>
internal sealed record SensitivityReader(
    string ModelId,
    string? ModelRevision,
    Func<RgbPixels, float[]> Prepare,
    Func<IReadOnlyList<float[]>, ModelWorkPriority, CancellationToken, double[]> Read)
{
  public static SensitivityReader Of(SensitivityDetector detector) => new(
      detector.Model.Id,
      detector.Model.Definition.Revision,
      detector.Prepare,
      (inputs, priority, cancellationToken) => detector.ReadAsync(inputs, priority, cancellationToken).GetAwaiter().GetResult());
}
