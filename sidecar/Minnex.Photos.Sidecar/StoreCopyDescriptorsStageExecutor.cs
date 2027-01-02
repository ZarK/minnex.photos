using Minnex.Node.Runtime;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// store_copy_descriptors: computes and stores one int8 copy-detection descriptor per minnex item from the
/// <c>medium</c> tier of the revision it shows. Items whose stored descriptor already matches the current model,
/// source revision, tier, tier SHA-256 and stage version complete without reading any tier.
/// </summary>
public sealed class StoreCopyDescriptorsStageExecutor : IBatchStageExecutor, IPreparedStageExecutor
{
  public const int StageVersion = 1;
  public const string MissingTierReason = "Missing medium thumbnail tier";
  public const string ModelNotInstalledReason = "The copy-detection model is not installed";
  public const string ModelFailedReason = "The copy-detection model does not match its pinned file";

  private static readonly int PrepareParallelism = Math.Clamp(Environment.ProcessorCount / 8, 1, 4);

  private readonly string databasePath;
  private readonly ICopyDescriptorEncoder encoder;
  private readonly Func<DateTimeOffset> utcNow;

  public StoreCopyDescriptorsStageExecutor(string databasePath, ICopyDescriptorEncoder encoder, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(encoder);
    this.databasePath = databasePath;
    this.encoder = encoder;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    LaneProfile = new StageLaneProfile(2 * CopyDescriptorEncoder.BatchSize, MaxLanes: 4);
  }

  public StageId StageId => CopyDescriptorStageContracts.StoreCopyDescriptorsStageId;

  public StageLaneProfile LaneProfile { get; }

  public string ModelId => encoder.ModelId;

  internal ILibraryChangeSink? LibraryChanges { get; init; }

  /// <summary>Optional multi-Node compute pool; null or inactive keeps execution 100% local in-process.</summary>
  internal INodeComputePool? ComputePool { get; init; }

  /// <summary>Optional live AI execution policy enforcing Scope 1 library pause and Scope 2 local worker toggle.</summary>
  internal IAiExecutionPolicy? AiPolicy { get; init; }

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    var priority = ModelWorkPriority.Background(StageId.Value, context.Priority ?? CopyDescriptorStageContracts.StoreCopyDescriptorsPriority);
    return new AiBatchLane((items, cancellationToken) => Execute(items, priority, cancellationToken));
  }

  public void Prepare()
  {
    if (encoder.Unavailable is not null)
    {
      return;
    }

    try
    {
      encoder.PrepareSession();
    }
    catch (Exception ex) when (ex is ModelUnavailableException or IOException or InvalidOperationException)
    {
      // The first batch reports why the model cannot run.
    }
  }

  private StageBatchCommit Execute(IReadOnlyList<PipelineWorkItem> items, ModelWorkPriority priority, CancellationToken cancellationToken)
  {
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

        if (CopyDescriptorStore.Find(connection, tier.MinnexItemId) is { IsRead: true } stored && IsCurrent(stored, tier))
        {
          results.Add(new StageItemResult(item.ItemId, Completed(tier.MinnexItemId)));
          continue;
        }

        pending.Add((item, tier));
      }
    }

    if (AiPolicy?.IsLibraryAiPaused == true)
    {
      var pausedReason = AiPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library.";
      return StageBatch.Results(items.Select(item => new StageItemResult(item.ItemId, AiResults.Blocked(pausedReason))).ToList());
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

    if (encoder.Unavailable is { } unavailable)
    {
      results.AddRange(pending.Select(entry => new StageItemResult(entry.Item.ItemId, AiResults.Blocked(unavailable))));
      return StageBatch.Results(results);
    }

    try
    {
      encoder.EnsureReady(cancellationToken);
    }
    catch (ModelUnavailableException ex)
    {
      var blockedReason = UnavailableReason(ex);
      results.AddRange(pending.Select(entry => new StageItemResult(entry.Item.ItemId, AiResults.Blocked(blockedReason))));
      return StageBatch.Results(results);
    }

    var decodedPixels = new (RgbPixels? Pixels, string? Problem)[unique.Count];
    Parallel.For(0, unique.Count, new ParallelOptions { MaxDegreeOfParallelism = PrepareParallelism, CancellationToken = cancellationToken }, index =>
    {
      try
      {
        decodedPixels[index] = (PhotoPixels.DecodeLanczos3Square(unique[index].Tier.TierPath!, CopyDescriptorEncoder.InputSize), null);
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        decodedPixels[index] = (null, TierProblems.Of(unique[index].Tier.TierPath!, ex));
      }
    });

    var writes = new List<StoredCopyDescriptor>(unique.Count);
    var pictures = new List<RgbPixels>(unique.Count);
    var decoded = new List<(PipelineWorkItem Item, ShownTier Tier)>(unique.Count);
    var failedByItem = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var index = 0; index < unique.Count; index++)
    {
      var (item, tier) = unique[index];
      var (pixels, problem) = decodedPixels[index];
      if (pixels is null)
      {
        writes.Add(new StoredCopyDescriptor(
            tier.MinnexItemId,
            CopyDescriptorStore.FailedState,
            ModelId,
            CopyDescriptorEncoder.Dimensions,
            null,
            problem,
            tier.RevisionId!,
            tier.SizeTier,
            tier.TierSha256,
            StageVersion,
            readAt));
        failedByItem[tier.MinnexItemId] = problem!;
        results.Add(new StageItemResult(item.ItemId, AiResults.Failed(problem!)));
        continue;
      }

      pictures.Add(pixels);
      decoded.Add((item, tier));
    }

    float[][] descriptors;
    try
    {
      descriptors = pictures.Count == 0
          ? Array.Empty<float[]>()
          : encoder.Describe(pictures, priority, cancellationToken);
    }
    catch (ModelUnavailableException ex)
    {
      var blockedReason = UnavailableReason(ex);
      results.AddRange(decoded.Select(entry => new StageItemResult(entry.Item.ItemId, AiResults.Blocked(blockedReason))));
      foreach (var (item, minnexItemId) in duplicates)
      {
        results.Add(new StageItemResult(item.ItemId, failedByItem.TryGetValue(minnexItemId, out var problem)
            ? AiResults.Failed(problem)
            : AiResults.Blocked(blockedReason)));
      }

      return CommitWrites(writes, results, Array.Empty<string>());
    }

    if (descriptors.Length != decoded.Count)
    {
      throw new InvalidDataException($"The copy-detection encoder returned {descriptors.Length} descriptors for {decoded.Count} pictures.");
    }

    var writtenIds = new List<string>(decoded.Count);
    for (var index = 0; index < decoded.Count; index++)
    {
      var (item, tier) = decoded[index];
      var vector = descriptors[index];
      if (vector is null || vector.Length != CopyDescriptorEncoder.Dimensions)
      {
        throw new InvalidDataException($"The copy-detection encoder returned a descriptor of length {vector?.Length ?? 0}; expected {CopyDescriptorEncoder.Dimensions}.");
      }

      writes.Add(new StoredCopyDescriptor(
          tier.MinnexItemId,
          CopyDescriptorStore.ReadState,
          ModelId,
          vector.Length,
          ImageEmbeddingMath.Quantize(vector),
          null,
          tier.RevisionId!,
          tier.SizeTier,
          tier.TierSha256,
          StageVersion,
          readAt));
      writtenIds.Add(tier.MinnexItemId);
      results.Add(new StageItemResult(item.ItemId, Completed(tier.MinnexItemId)));
    }

    foreach (var (item, minnexItemId) in duplicates)
    {
      results.Add(new StageItemResult(item.ItemId, failedByItem.TryGetValue(minnexItemId, out var problem)
          ? AiResults.Failed(problem)
          : Completed(minnexItemId)));
    }

    return CommitWrites(writes, results, writtenIds);
  }

  private StageBatchCommit? TryExecuteOnPool(
      INodeComputePool pool,
      List<(PipelineWorkItem Item, ShownTier Tier)> unique,
      List<(PipelineWorkItem Item, string MinnexItemId)> duplicates,
      List<StageItemResult> priorResults,
      string readAt,
      CancellationToken cancellationToken)
  {
    var poolItems = new List<PoolAnalyzeItem>(unique.Count);
    var ready = new List<(PipelineWorkItem Item, ShownTier Tier)>(unique.Count);
    var readFailed = new List<(PipelineWorkItem Item, ShownTier Tier, string Problem)>();
    foreach (var (item, tier) in unique)
    {
      cancellationToken.ThrowIfCancellationRequested();
      try
      {
        var bytes = NodeComputePool.ReadThumbnailBytes(tier.TierPath!);
        poolItems.Add(new PoolAnalyzeItem(tier.MinnexItemId, bytes));
        ready.Add((item, tier));
      }
      catch (Exception ex) when (ex is not OperationCanceledException)
      {
        readFailed.Add((item, tier, TierProblems.Of(tier.TierPath!, ex)));
      }
    }

    PoolDispatchOutcome outcome;
    try
    {
      outcome = pool.TryAnalyzeBatch(poolItems, new[] { "copy" }, "background", cancellationToken);
    }
    catch (ModelPinMismatchException ex)
    {
      var mismatchResults = new List<StageItemResult>(priorResults);
      foreach (var (item, _, problem) in readFailed)
      {
        mismatchResults.Add(new StageItemResult(item.ItemId, AiResults.Failed(problem)));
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
    var writes = new List<StoredCopyDescriptor>(unique.Count);
    var results = new List<StageItemResult>(priorResults);
    var failedByItem = new Dictionary<string, string>(StringComparer.Ordinal);
    var writtenIds = new List<string>(ready.Count);
    foreach (var (item, tier, problem) in readFailed)
    {
      writes.Add(new StoredCopyDescriptor(tier.MinnexItemId, CopyDescriptorStore.FailedState, ModelId, CopyDescriptorEncoder.Dimensions, null, problem, tier.RevisionId!, tier.SizeTier, tier.TierSha256, StageVersion, readAt));
      failedByItem[tier.MinnexItemId] = problem;
      results.Add(new StageItemResult(item.ItemId, AiResults.Failed(problem)));
    }

    foreach (var (item, tier) in ready)
    {
      if (!byId.TryGetValue(tier.MinnexItemId, out var entry) || PoolOutputParser.ReadCopyDescriptor(entry.Outputs) is not { } vector || vector.Length != CopyDescriptorEncoder.Dimensions)
      {
        return null;
      }

      writes.Add(new StoredCopyDescriptor(tier.MinnexItemId, CopyDescriptorStore.ReadState, ModelId, vector.Length, ImageEmbeddingMath.Quantize(vector), null, tier.RevisionId!, tier.SizeTier, tier.TierSha256, StageVersion, readAt));
      writtenIds.Add(tier.MinnexItemId);
      results.Add(new StageItemResult(item.ItemId, Completed(tier.MinnexItemId)));
    }

    foreach (var (item, minnexItemId) in duplicates)
    {
      results.Add(new StageItemResult(item.ItemId, failedByItem.TryGetValue(minnexItemId, out var problem)
          ? AiResults.Failed(problem)
          : Completed(minnexItemId)));
    }

    return CommitWrites(writes, results, writtenIds);
  }

  private StageBatchCommit CommitWrites(List<StoredCopyDescriptor> writes, List<StageItemResult> results, IReadOnlyList<string> writtenIds)
  {
    return command =>
    {
      foreach (var write in writes)
      {
        CopyDescriptorStore.Write(command, write);
      }

      Action? afterCommit = writtenIds.Count > 0 && LibraryChanges is { } sink
          ? () => sink.Publish(new LibraryChange(writtenIds, LibraryChangeCause.Import, Array.Empty<string>()))
          : null;
      return AiResults.WithAfterCommit(results, afterCommit);
    };
  }

  private bool IsCurrent(StoredCopyDescriptor stored, ShownTier tier) =>
      stored.ModelId == ModelId
      && stored.SourceRevisionId == tier.RevisionId
      && stored.SourceTier == tier.SizeTier
      && stored.SourceTierSha256 == tier.TierSha256
      && stored.StageVersion == StageVersion;

  private StageExecutionResult Completed(string minnexItemId) => AiResults.Completed(minnexItemId, new Dictionary<string, string>(StringComparer.Ordinal)
  {
    [CopyDescriptorStageContracts.CopyDescriptorField.Value] = ModelId,
  });

  private static string UnavailableReason(ModelUnavailableException ex) =>
      ex.State == ModelInstallState.NotInstalled ? ModelNotInstalledReason : ModelFailedReason;
}
