using System.Globalization;
using Minnex.Photos.Pipeline;
using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// embed_image: the fast path's image embedding of each minnex item. It reads the <c>medium</c> tier
/// of the revision the minnex item shows, which is already upright, decodes it once for the image
/// model and for the raw sharpness, and runs the model on the shared model lane in batches: on the
/// graphics adapter when there is one, else on the CPU. An item that already has the embedding of
/// that tier from this model completes without reading anything.
/// </summary>
public sealed class EmbedImageStageExecutor : IBatchStageExecutor, IPreparedStageExecutor
{
  public const int StageVersion = 1;

  public const string MissingTierReason = "Missing medium thumbnail tier";

  /// <summary>
  /// Threads that decode and prepare one lane batch. One thread decodes, measures and prepares
  /// about 65 medium tiers a second, and the base model embeds 300 to 400 a second on a desktop
  /// graphics adapter, so up to four threads per lane keep it busy.
  /// </summary>
  private static readonly int PrepareParallelism = Math.Clamp(Environment.ProcessorCount / 8, 1, 4);

  private readonly string databasePath;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly LoadedModel<SiglipImageEncoder> encoder;
  private readonly ModelRuntime runtime;
  private readonly SensitivityDerivation? sensitivity;
  private readonly AiChangePublisher changes;

  public EmbedImageStageExecutor(string databasePath, ModelRuntime runtime, Func<DateTimeOffset>? utcNow = null)
      : this(databasePath, runtime, null, null, utcNow)
  {
  }

  internal EmbedImageStageExecutor(string databasePath, ModelRuntime runtime, SensitivityDerivation? sensitivity, AiChangePublisher? changes, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    ArgumentNullException.ThrowIfNull(runtime);
    this.runtime = runtime;
    this.sensitivity = sensitivity;
    this.changes = changes ?? AiChangePublisher.None;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    ModelId = runtime.Options.ImageModelId;
    var inputSize = ModelCatalog.Find(ModelId).InputSize ?? 224;

    // Two inference batches per lane batch: while one lane waits for the model, another decodes.
    LaneProfile = new StageLaneProfile(2 * SiglipImageEncoder.DefaultBatchSize(inputSize), MaxLanes: 4);
    encoder = new LoadedModel<SiglipImageEncoder>(token => new SiglipImageEncoder(runtime, SiglipModel.Load(runtime.Registry.Verify(ModelId, token))));
  }

  public StageId StageId => AiStages.EmbedImageStageId;

  public StageLaneProfile LaneProfile { get; }

  /// <summary>The image model whose embeddings this stage stores.</summary>
  public string ModelId { get; }

  /// <summary>Optional multi-Node compute pool; null or inactive keeps execution 100% local in-process.</summary>
  internal INodeComputePool? ComputePool { get; init; }

  /// <summary>Optional live AI execution policy enforcing Scope 1 library pause and Scope 2 local worker toggle.</summary>
  internal IAiExecutionPolicy? AiPolicy { get; init; }

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    var priority = ModelWorkPriority.Background(StageId.Value, context.Priority ?? AiStages.EmbedImagePriority);
    return new AiBatchLane((items, cancellationToken) => Execute(items, priority, cancellationToken));
  }

  /// <summary>Opens the image model's session when an import starts, before its first tier is made.</summary>
  public void Prepare()
  {
    if (runtime.UnavailableReason is not null)
    {
      return;
    }

    try
    {
      encoder.Get(CancellationToken.None).PrepareSession();
    }
    catch (Exception ex) when (ex is ModelUnavailableException or IOException or InvalidOperationException)
    {
      // The stage's first batch reports why the model cannot run.
    }
  }

  /// <summary>The pixels a model reads from a tier and the raw sharpness of the same pixels, from one decode.</summary>
  internal static (RgbPixels Pixels, double? Sharpness) Decode(string tierPath, CancellationToken cancellationToken)
  {
    var pixels = PhotoPixels.Decode(tierPath);
    using var image = Image.NewFromMemory(pixels.Data, pixels.Width, pixels.Height, 3, Enums.BandFormat.Uchar);
    return (pixels, ImageReader.StoredSharpness(ImageSharpness.Measure(image, cancellationToken)));
  }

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

        if (ImageReadingStore.FindEmbedding(connection, tier.MinnexItemId) is { IsRead: true } stored && IsCurrent(stored, tier))
        {
          results.Add(new StageItemResult(item.ItemId, Completed(tier.MinnexItemId, stored.SharpnessRaw)));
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
    var unique = new List<(PipelineWorkItem Item, ShownTier Tier)>();
    var duplicates = new List<(PipelineWorkItem Item, string MinnexItemId)>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    foreach (var (item, tier) in pending)
    {
      if (seen.Add(tier.MinnexItemId))
      {
        unique.Add((item, tier));
      }
      else
      {
        duplicates.Add((item, tier.MinnexItemId));
      }
    }

    if (ComputePool is { } pool && pool.IsRemotePoolActive(cancellationToken))
    {
      if (TryExecuteOnPool(pool, unique, duplicates, results, readAt, cancellationToken) is { } poolCommit)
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

    SiglipImageEncoder model;
    try
    {
      model = encoder.Get(cancellationToken);
    }
    catch (ModelUnavailableException ex)
    {
      results.AddRange(pending.Select(entry => new StageItemResult(entry.Item.ItemId, AiResults.Blocked(AiResults.ImageModelReason(ex)))));
      return StageBatch.Results(results);
    }

    // The tiers are decoded and prepared on several threads, so that the lane keeps the model busy.
    var prepared = new (float[]? Input, double? Sharpness, string? Problem)[unique.Count];
    Parallel.For(0, unique.Count, new ParallelOptions { MaxDegreeOfParallelism = PrepareParallelism, CancellationToken = cancellationToken }, index =>
    {
      try
      {
        var (pixels, sharpness) = Decode(unique[index].Tier.TierPath!, cancellationToken);
        prepared[index] = (model.Prepare(pixels), sharpness, null);
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        // The decoder's own words name the file: the stored problem is a fixed sentence (TierProblems).
        prepared[index] = (null, null, TierProblems.Of(unique[index].Tier.TierPath!, ex));
      }
    });

    var writes = new List<StoredImageEmbedding>();
    var inputs = new List<float[]>();
    var decoded = new List<(PipelineWorkItem Item, ShownTier Tier, double? Sharpness)>();
    for (var index = 0; index < unique.Count; index++)
    {
      var (item, tier) = unique[index];
      var (input, sharpness, problem) = prepared[index];
      if (input is null)
      {
        writes.Add(new StoredImageEmbedding(tier.MinnexItemId, ImageReadingStore.FailedState, ModelId, model.Model.Dimension, null, null, problem, tier.RevisionId!, tier.SizeTier, tier.TierSha256, StageVersion, readAt));
        results.Add(new StageItemResult(item.ItemId, AiResults.Failed(problem!)));
        continue;
      }

      inputs.Add(input);
      decoded.Add((item, tier, sharpness));
    }

    var vectors = inputs.Count == 0
        ? Array.Empty<float[]>()
        : model.EmbedAsync(inputs, priority, cancellationToken).GetAwaiter().GetResult();
    for (var index = 0; index < decoded.Count; index++)
    {
      var (item, tier, sharpness) = decoded[index];
      writes.Add(new StoredImageEmbedding(tier.MinnexItemId, ImageReadingStore.ReadState, ModelId, model.Model.Dimension, EmbeddingVectors.Quantize(vectors[index]), sharpness, null, tier.RevisionId!, tier.SizeTier, tier.TierSha256, StageVersion, readAt));
      results.Add(new StageItemResult(item.ItemId, Completed(tier.MinnexItemId, sharpness)));
    }

    foreach (var (item, minnexItemId) in duplicates)
    {
      var first = decoded.FirstOrDefault(entry => entry.Tier.MinnexItemId == minnexItemId);
      results.Add(new StageItemResult(item.ItemId, first.Item is null
          ? AiResults.Failed(TierProblems.Unreadable)
          : Completed(minnexItemId, first.Sharpness)));
    }

    var failed = writes.Where(write => !write.IsRead).Select(write => write.MinnexItemId).ToArray();
    return CommitBatch(writes, results, failed);
  }

  private StageBatchCommit? TryExecuteOnPool(
      INodeComputePool pool,
      List<(PipelineWorkItem Item, ShownTier Tier)> unique,
      List<(PipelineWorkItem Item, string MinnexItemId)> duplicates,
      List<StageItemResult> priorResults,
      string readAt,
      CancellationToken cancellationToken)
  {
    var modelDim = ModelCatalog.Find(ModelId).EmbeddingDimension ?? 768;
    var prepared = new (byte[]? Bytes, double? Sharpness, string? Problem)[unique.Count];
    Parallel.For(0, unique.Count, new ParallelOptions { MaxDegreeOfParallelism = PrepareParallelism, CancellationToken = cancellationToken }, index =>
    {
      try
      {
        var tierPath = unique[index].Tier.TierPath!;
        var bytes = NodeComputePool.ReadThumbnailBytes(tierPath);
        var (_, sharpness) = Decode(tierPath, cancellationToken);
        prepared[index] = (bytes, sharpness, null);
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        prepared[index] = (null, null, TierProblems.Of(unique[index].Tier.TierPath!, ex));
      }
    });

    var poolItems = new List<PoolAnalyzeItem>(unique.Count);
    var ready = new List<(PipelineWorkItem Item, ShownTier Tier, double? Sharpness)>(unique.Count);
    var decodeFailed = new List<(PipelineWorkItem Item, ShownTier Tier, string Problem)>();
    for (var i = 0; i < unique.Count; i++)
    {
      var (item, tier) = unique[i];
      var (bytes, sharpness, problem) = prepared[i];
      if (bytes is null)
      {
        decodeFailed.Add((item, tier, problem!));
        continue;
      }

      poolItems.Add(new PoolAnalyzeItem(tier.MinnexItemId, bytes));
      ready.Add((item, tier, sharpness));
    }

    PoolDispatchOutcome outcome;
    try
    {
      outcome = pool.TryAnalyzeBatch(poolItems, new[] { "visual" }, "background", cancellationToken);
    }
    catch (ModelPinMismatchException ex)
    {
      var mismatchResults = new List<StageItemResult>(priorResults);
      foreach (var (item, _, problem) in decodeFailed)
      {
        mismatchResults.Add(new StageItemResult(item.ItemId, AiResults.Failed(problem)));
      }

      foreach (var (item, _, _) in ready)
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
    var writes = new List<StoredImageEmbedding>(unique.Count);
    var results = new List<StageItemResult>(priorResults);
    var sharpnessByItem = new Dictionary<string, double?>(StringComparer.Ordinal);
    foreach (var (item, tier, problem) in decodeFailed)
    {
      writes.Add(new StoredImageEmbedding(tier.MinnexItemId, ImageReadingStore.FailedState, ModelId, modelDim, null, null, problem, tier.RevisionId!, tier.SizeTier, tier.TierSha256, StageVersion, readAt));
      results.Add(new StageItemResult(item.ItemId, AiResults.Failed(problem)));
    }

    foreach (var (item, tier, sharpness) in ready)
    {
      if (!byId.TryGetValue(tier.MinnexItemId, out var entry) || PoolOutputParser.ReadVisualEmbedding(entry.Outputs) is not { } vector || vector.Length != modelDim)
      {
        return null;
      }

      sharpnessByItem[tier.MinnexItemId] = sharpness;
      writes.Add(new StoredImageEmbedding(tier.MinnexItemId, ImageReadingStore.ReadState, ModelId, vector.Length, EmbeddingVectors.Quantize(vector), sharpness, null, tier.RevisionId!, tier.SizeTier, tier.TierSha256, StageVersion, readAt));
      results.Add(new StageItemResult(item.ItemId, Completed(tier.MinnexItemId, sharpness)));
    }

    foreach (var (item, minnexItemId) in duplicates)
    {
      results.Add(new StageItemResult(item.ItemId, sharpnessByItem.TryGetValue(minnexItemId, out var sharpness)
          ? Completed(minnexItemId, sharpness)
          : AiResults.Failed(TierProblems.Unreadable)));
    }

    var failed = writes.Where(write => !write.IsRead).Select(write => write.MinnexItemId).ToArray();
    return CommitBatch(writes, results, failed);
  }

  private StageBatchCommit CommitBatch(List<StoredImageEmbedding> writes, List<StageItemResult> results, string[] failed)
  {
    return command =>
    {
      foreach (var write in writes)
      {
        ImageReadingStore.UpsertEmbedding(command, write);
      }

      // An item whose new revision could not be read is not assessed any longer.
      var derived = failed.Length > 0 && sensitivity is not null ? sensitivity.Derive(command, AssessedItems(command, failed)) : SensitivityChanges.None;
      return AiResults.WithAfterCommit(results, derived.Any ? () => changes.Publish(derived, LibraryChangeCause.Import) : null);
    };
  }

  private bool IsCurrent(StoredImageEmbedding stored, ShownTier tier) =>
      stored.ModelId == ModelId
      && stored.SourceRevisionId == tier.RevisionId
      && stored.SourceTier == tier.SizeTier
      && stored.SourceTierSha256 == tier.TierSha256
      && stored.StageVersion == StageVersion;

  private StageExecutionResult Completed(string minnexItemId, double? sharpness) => AiResults.Completed(minnexItemId, new Dictionary<string, string>(StringComparer.Ordinal)
  {
    [AiStages.ImageEmbeddingField.Value] = ModelId,
    [AiStages.SharpnessRawField.Value] = sharpness is { } value ? value.ToString("R", CultureInfo.InvariantCulture) : "none",
  });

  /// <summary>The minnex items among <paramref name="minnexItemIds"/> that have an assessment, inside the caller's transaction.</summary>
  internal static IReadOnlyList<string> AssessedItems(Microsoft.Data.Sqlite.SqliteCommand command, IReadOnlyCollection<string> minnexItemIds)
  {
    var assessed = new List<string>();
    ImageReadingStore.ReadByIds(command.Connection!, command.Transaction, "SELECT minnex_item_id FROM item_sensitivity WHERE minnex_item_id IN (SELECT value FROM json_each($ids));", minnexItemIds, reader => assessed.Add(reader.GetString(0)));
    return assessed;
  }
}
