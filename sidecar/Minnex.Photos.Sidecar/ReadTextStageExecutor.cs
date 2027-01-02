using System.Globalization;
using Minnex.Photos.Pipeline;
using NetVips;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Reads the text in each minnex item with the text reader (<see cref="TextReaders"/>, PP-OCRv6 on the
/// model runtime) and stores it with <see cref="TextInPhotoStore"/> and the reader's identity. It
/// reads the largest stored thumbnail tier of the revision the minnex item shows, which is already
/// upright, and never the original. Each lane opens its own reader and reads
/// <see cref="ItemsInFlight"/> items of a batch at once, so the model lane always has the next
/// picture's work ready. Without the text reading models every item is blocked with the reason.
/// An item whose tier is larger than the engine reads gets the error
/// <see cref="TextInPhotoStore.TooLargeError"/> and no text; an item whose reading failed keeps no
/// text and fails its work item.
/// </summary>
public sealed class ReadTextStageExecutor : IBatchStageExecutor
{
  public const int StageVersion = 1;

  /// <summary>The most items a lane claims at once; a lane claims fewer when fewer are ready.</summary>
  public const int ItemsPerBatch = 8;

  /// <summary>
  /// Items of a batch read at once. Each decodes its tier and prepares the models' inputs on its own
  /// thread, then waits on the model lane.
  /// </summary>
  public const int ItemsInFlight = 4;

  public const string MissingTierReason = "Missing thumbnail tier";

  public const string MissingMinnexItemReason = "Missing minnex item";

  public static readonly StageId ReadTextStageId = AiStages.ReadTextStageId;

  public static readonly FieldName OcrTextField = AiStages.OcrTextField;

  /// <summary>The import tiers the reader can read, largest first. The display rendition is made only on first view, so it is never read.</summary>
  private static readonly string[] ReadableTiers = { ThumbnailTiers.Large, ThumbnailTiers.Medium, ThumbnailTiers.Small };

  private static readonly StageLaneProfile Profile = new(ItemsPerBatch, MaxLanes: 4);

  private readonly string databasePath;
  private readonly ModelRuntime runtime;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly AiChangePublisher changes;
  private readonly Func<ModelWorkPriority, TextReaderOpening> openReader;

  public ReadTextStageExecutor(string databasePath, ModelRuntime runtime, Func<DateTimeOffset>? utcNow = null)
      : this(databasePath, runtime, null, utcNow)
  {
  }

  /// <param name="openReader">
  /// Opens a lane's text reader that asks the model lane with the given priority; by default PP-OCRv6 on
  /// <paramref name="runtime"/> (<see cref="TextReaders.Open"/>).
  /// </param>
  internal ReadTextStageExecutor(string databasePath, ModelRuntime runtime, AiChangePublisher? changes, Func<DateTimeOffset>? utcNow = null, Func<ModelWorkPriority, TextReaderOpening>? openReader = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(runtime);
    this.databasePath = databasePath;
    this.runtime = runtime;
    this.changes = changes ?? AiChangePublisher.None;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.openReader = openReader ?? (priority => TextReaders.Open(runtime, priority));
  }

  public StageId StageId => ReadTextStageId;

  public StageLaneProfile LaneProfile => Profile;

  /// <summary>Optional multi-Node compute pool; null or inactive keeps execution 100% local in-process.</summary>
  internal INodeComputePool? ComputePool { get; init; }

  /// <summary>Optional live AI execution policy enforcing Scope 1 library pause and Scope 2 local worker toggle.</summary>
  internal IAiExecutionPolicy? AiPolicy { get; init; }

  /// <summary>Whether the text reading models can be used; it reads file sizes only.</summary>
  public StageAvailabilityStatus Availability() => TextReaders.Availability(runtime.Registry);

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    var priority = ModelWorkPriority.Background(ReadTextStageId.Value, context.Priority ?? AiStages.ReadTextPriority);
    if (ComputePool is null && AiPolicy is null)
    {
      var opening = openReader(priority);
      return opening.Reader is { } reader
              ? new ReadTextLane(reader, (item, cancellationToken) => ReadItem(reader, item, cancellationToken))
              : new ReadTextLane(null, (_, _) => new ItemOutcome(Blocked(opening.UnavailableReason ?? TextReaders.ModelsNotInstalledReason)));
    }

    return new PoolAwareReadTextLane(this, priority);
  }

  private static string CatalogEngineVersion()
  {
    var identity = string.Join(' ', new[] { ModelCatalog.TextDetectorId, ModelCatalog.TextLineOrientationId, ModelCatalog.TextRecognizerId }.Select(id =>
    {
      var def = ModelCatalog.Find(id);
      return def.Revision is { } rev ? $"{def.Id}@{rev[..Math.Min(12, rev.Length)]}" : def.Id;
    }));
    return $"{identity} {PpOcrTextReader.RulesVersion}";
  }

  private StageBatchCommit? TryExecuteOnPool(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
  {
    var pool = ComputePool;
    if (pool is null || !pool.IsRemotePoolActive(cancellationToken))
    {
      return null;
    }

    var engineName = PpOcrTextReader.EngineName;
    var engineVersion = CatalogEngineVersion();
    var languageTag = PpOcrTextReader.Languages;
    var results = new List<StageItemResult>(items.Count);
    var writes = new List<TextInPhotoReading>();
    var changedIds = new List<string>();
    var pending = new List<(PipelineWorkItem Item, string MinnexItemId, StoredTier Tier, byte[] LargeBytes, byte[] MediumBytes)>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    var duplicates = new List<(PipelineWorkItem Item, string MinnexItemId)>();

    using (var mediumConnection = PipelineSqlite.OpenRead(databasePath))
    {
      foreach (var item in items)
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(item.MinnexItemId))
        {
          results.Add(new StageItemResult(item.ItemId, Blocked(MissingMinnexItemReason)));
          continue;
        }

        var (minnexItemId, tier, stored) = FindTier(item.MinnexItemId);
        if (minnexItemId is null)
        {
          results.Add(new StageItemResult(item.ItemId, Blocked(MissingMinnexItemReason)));
          continue;
        }

        if (tier is null)
        {
          results.Add(new StageItemResult(item.ItemId, Blocked(MissingTierReason)));
          continue;
        }

        if (stored is not null
            && stored.SourceRevisionId == tier.RevisionId
            && stored.SourceTier == tier.SizeTier
            && stored.SourceTierSha256 == tier.ContentSha256
            && stored.StageVersion == StageVersion
            && stored.Engine == engineName
            && stored.EngineVersion == engineVersion
            && stored.Languages == languageTag
            && (stored.Error is null || stored.Error == TextInPhotoStore.TooLargeError))
        {
          results.Add(new StageItemResult(item.ItemId, Read(minnexItemId, stored.Error is not null ? "too_large" : stored.Text is null ? "none" : "text")));
          continue;
        }

        if (!seen.Add(minnexItemId))
        {
          duplicates.Add((item, minnexItemId));
          continue;
        }

        try
        {
          var largeBytes = NodeComputePool.ReadThumbnailBytes(tier.FilePath);
          var mediumTier = ShownTiers.Find(mediumConnection, minnexItemId, ThumbnailTiers.Medium);
          var mediumBytes = mediumTier?.TierPath is { } mp && File.Exists(mp)
              ? NodeComputePool.ReadThumbnailBytes(mp)
              : largeBytes;

          pending.Add((item, minnexItemId, tier, largeBytes, mediumBytes));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          writes.Add(new TextInPhotoReading(minnexItemId, null, null, ex.Message, engineName, engineVersion, languageTag, StageVersion, tier.RevisionId, tier.SizeTier, tier.ContentSha256, ThumbnailPaths.FormatUtc(utcNow())));
          changedIds.Add(minnexItemId);
          results.Add(new StageItemResult(item.ItemId, Failed(ex.Message)));
        }
      }
    }

    if (pending.Count == 0)
    {
      return CommitPoolOcr(writes, results, changedIds);
    }

    var poolItems = pending.Select(entry => new PoolAnalyzeItem(entry.MinnexItemId, entry.MediumBytes, entry.LargeBytes)).ToArray();
    PoolDispatchOutcome outcome;
    try
    {
      outcome = pool.TryAnalyzeBatch(poolItems, new[] { "ocr" }, "background", cancellationToken);
    }
    catch (ModelPinMismatchException ex)
    {
      foreach (var entry in pending)
      {
        results.Add(new StageItemResult(entry.Item.ItemId, Failed(ex.Message)));
      }

      foreach (var (item, _) in duplicates)
      {
        results.Add(new StageItemResult(item.ItemId, Failed(ex.Message)));
      }

      return CommitPoolOcr(writes, results, changedIds);
    }

    if (outcome.FallbackToLocal || outcome.Batch is null)
    {
      return null;
    }

    var byId = outcome.Batch.Results.ToDictionary(r => r.Id, StringComparer.Ordinal);
    var outcomeByItem = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var entry in pending)
    {
      if (!byId.TryGetValue(entry.MinnexItemId, out var res) || PoolOutputParser.ReadOcr(res.Outputs) is not { } ocr)
      {
        return null;
      }

      writes.Add(new TextInPhotoReading(
          entry.MinnexItemId,
          ocr.Text,
          ocr.Angle,
          null,
          engineName,
          engineVersion,
          languageTag,
          StageVersion,
          entry.Tier.RevisionId,
          entry.Tier.SizeTier,
          entry.Tier.ContentSha256,
          ThumbnailPaths.FormatUtc(utcNow())));
      changedIds.Add(entry.MinnexItemId);
      var state = ocr.Text is null ? "none" : "text";
      outcomeByItem[entry.MinnexItemId] = state;
      results.Add(new StageItemResult(entry.Item.ItemId, Read(entry.MinnexItemId, state)));
    }

    foreach (var (item, minnexItemId) in duplicates)
    {
      results.Add(new StageItemResult(item.ItemId, Read(minnexItemId, outcomeByItem.GetValueOrDefault(minnexItemId, "none"))));
    }

    return CommitPoolOcr(writes, results, changedIds);
  }

  private StageBatchCommit CommitPoolOcr(List<TextInPhotoReading> writes, List<StageItemResult> results, List<string> changedIds)
  {
    return command =>
    {
      foreach (var reading in writes)
      {
        TextInPhotoStore.Upsert(command, reading);
      }

      Action? afterCommit = changedIds.Count > 0 ? () => changes.Publish(changedIds, LibraryChangeCause.Import) : null;
      return AiResults.WithAfterCommit(results, afterCommit);
    };
  }

  private sealed class PoolAwareReadTextLane : IStageLane
  {
    private readonly ReadTextStageExecutor owner;
    private readonly ModelWorkPriority priority;
    private readonly object gate = new();
    private ReadTextLane? localLane;

    public PoolAwareReadTextLane(ReadTextStageExecutor owner, ModelWorkPriority priority)
    {
      this.owner = owner;
      this.priority = priority;
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      if (owner.AiPolicy?.IsLibraryAiPaused == true)
      {
        var pausedReason = owner.AiPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library.";
        return StageBatch.Results(items.Select(item => new StageItemResult(item.ItemId, Blocked(pausedReason))).ToList());
      }

      if (owner.TryExecuteOnPool(items, cancellationToken) is { } poolCommit)
      {
        return poolCommit;
      }

      if (owner.AiPolicy?.IsLibraryAiPaused == true)
      {
        var pausedReason = owner.AiPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library.";
        return StageBatch.Results(items.Select(item => new StageItemResult(item.ItemId, Blocked(pausedReason))).ToList());
      }

      if (owner.AiPolicy?.IsLocalWorkerEnabled == false)
      {
        return StageBatch.Results(items.Select(item => new StageItemResult(item.ItemId, Blocked("This computer is turned off for AI jobs."))).ToList());
      }

      return GetLocal().ExecuteBatch(items, cancellationToken);
    }

    private ReadTextLane GetLocal()
    {
      lock (gate)
      {
        if (localLane is null)
        {
          var opening = owner.openReader(priority);
          localLane = opening.Reader is { } reader
              ? new ReadTextLane(reader, (item, cancellationToken) => owner.ReadItem(reader, item, cancellationToken))
              : new ReadTextLane(null, (_, _) => new ItemOutcome(Blocked(opening.UnavailableReason ?? TextReaders.ModelsNotInstalledReason)));
        }

        return localLane;
      }
    }

    public void Dispose() => localLane?.Dispose();
  }

  private ItemOutcome ReadItem(ITextReader recognizer, PipelineWorkItem item, CancellationToken cancellationToken)
  {
    if (string.IsNullOrWhiteSpace(item.MinnexItemId))
    {
      return new ItemOutcome(Blocked(MissingMinnexItemReason));
    }

    var (minnexItemId, tier, stored) = FindTier(item.MinnexItemId);
    if (minnexItemId is null)
    {
      return new ItemOutcome(Blocked(MissingMinnexItemReason));
    }

    if (tier is null)
    {
      return new ItemOutcome(Blocked(MissingTierReason));
    }

    // The tier was read with this engine and language already: the item completes without reading it again.
    if (stored is not null
        && stored.SourceRevisionId == tier.RevisionId
        && stored.SourceTier == tier.SizeTier
        && stored.SourceTierSha256 == tier.ContentSha256
        && stored.StageVersion == StageVersion
        && stored.Engine == recognizer.Engine
        && stored.EngineVersion == recognizer.EngineVersion
        && stored.Languages == recognizer.LanguageTag
        && (stored.Error is null || stored.Error == TextInPhotoStore.TooLargeError))
    {
      return new ItemOutcome(Read(minnexItemId, stored.Error is not null ? "too_large" : stored.Text is null ? "none" : "text"));
    }

    string? text = null;
    double? angle = null;
    string? error = null;
    StageExecutionResult result;
    try
    {
      var pixels = TierPixels.ReadBgr(tier.FilePath);
      if (pixels.Width > recognizer.MaxImageDimension || pixels.Height > recognizer.MaxImageDimension)
      {
        error = TextInPhotoStore.TooLargeError;
      }
      else
      {
        var recognition = recognizer.Recognize(pixels, cancellationToken);
        text = JoinLines(recognition.Lines);
        angle = recognition.Angle;
      }

      result = Read(minnexItemId, error is not null ? "too_large" : text is null ? "none" : "text");
    }
    catch (Exception ex) when (ex is not OperationCanceledException && !AiResults.IsModelRuntimeFailure(ex))
    {
      error = ex.Message;
      result = Failed(ex.Message);
    }

    var reading = new TextInPhotoReading(
            minnexItemId,
            text,
            angle,
            error,
            recognizer.Engine,
            recognizer.EngineVersion,
            recognizer.LanguageTag,
            StageVersion,
            tier.RevisionId,
            tier.SizeTier,
            tier.ContentSha256,
            ThumbnailPaths.FormatUtc(utcNow()));
    return new ItemOutcome(result, command => TextInPhotoStore.Upsert(command, reading), () => changes.Publish(new[] { minnexItemId }, LibraryChangeCause.Import));
  }

  private static StageExecutionResult Read(string minnexItemId, string outcome) => new(
      Success: true,
      OutputFields: new Dictionary<string, string>(StringComparer.Ordinal) { [OcrTextField.Value] = outcome },
      MinnexItemId: minnexItemId);

  /// <summary>The non-empty lines joined by line breaks, or null when the engine read no text.</summary>
  internal static string? JoinLines(IReadOnlyList<string> lines)
  {
    var kept = lines.Where(line => !string.IsNullOrWhiteSpace(line)).ToList();
    return kept.Count == 0 ? null : string.Join('\n', kept);
  }

  /// <summary>
  /// The minnex item a work item names now (itself, or the one a merge folded it into), the largest
  /// readable tier of the revision it shows and its stored reading; the id is null for an unknown
  /// minnex item.
  /// </summary>
  private (string? MinnexItemId, StoredTier? Tier, TextInPhotoReading? Stored) FindTier(string minnexItemId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var id = MinnexItems.ResolveId(connection, minnexItemId);
    if (id is null)
    {
      return (null, null, null);
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
                        SELECT tier.revision_id, tier.size_tier, tier.file_path, tier.content_sha256
                        FROM minnex_items AS item
                        JOIN thumbnail_artifacts AS tier ON tier.revision_id = item.shown_revision_id
                        WHERE item.id = $minnexItemId AND tier.size_tier IN ($large, $medium, $small)
                        ORDER BY CASE tier.size_tier WHEN $large THEN 0 WHEN $medium THEN 1 ELSE 2 END
                        LIMIT 1;
                        """;
    command.Parameters.AddWithValue("$minnexItemId", id);
    command.Parameters.AddWithValue("$large", ReadableTiers[0]);
    command.Parameters.AddWithValue("$medium", ReadableTiers[1]);
    command.Parameters.AddWithValue("$small", ReadableTiers[2]);
    StoredTier? tier;
    using (var reader = command.ExecuteReader())
    {
      tier = reader.Read()
          ? new StoredTier(reader.GetString(0), reader.GetString(1), LibraryFiles.FullPath(LibraryFiles.Folder(connection), reader.GetString(2)), reader.IsDBNull(3) ? null : reader.GetString(3))
          : null;
    }

    return (id, tier, TextInPhotoStore.Find(connection, id));
  }

  private static StageExecutionResult Blocked(string reason) =>
          new(Success: false, BlockedReason: reason);

  private static StageExecutionResult Failed(string message) =>
          new(Success: false, ErrorMessage: message);

  private sealed record StoredTier(string RevisionId, string SizeTier, string FilePath, string? ContentSha256);

  /// <summary>One lane: the per-item lane of the engine around a text reader that the lane owns and disposes.</summary>
  private sealed class ReadTextLane : IStageLane
  {
    private readonly IDisposable? recognizer;
    private readonly ItemLane items;

    public ReadTextLane(IDisposable? recognizer, Func<PipelineWorkItem, CancellationToken, ItemOutcome> read)
    {
      this.recognizer = recognizer;
      items = new ItemLane(
          (item, cancellationToken) =>
          {
            cancellationToken.ThrowIfCancellationRequested();
            return read(item, cancellationToken);
          },
          ItemsInFlight);
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken) =>
            this.items.ExecuteBatch(items, cancellationToken);

    public void Dispose() => recognizer?.Dispose();
  }
}

/// <summary>The pixels of a stored tier as the text reader reads them.</summary>
internal static class TierPixels
{
  /// <summary>Decodes a tier file to 8-bit sRGB, flattens transparency on white and orders the channels blue, green, red.</summary>
  public static BgrPixels ReadBgr(string path)
  {
    LibvipsRuntime.EnsureConfigured();
    using var image = LibvipsRuntime.Open(path, Enums.Access.Sequential);
    // To 8-bit sRGB first, so white is 255 whatever the tier's sample format and bands.
    using var srgb = image.Colourspace(Enums.Interpretation.Srgb);
    using var opaque = srgb.HasAlpha() ? srgb.Flatten(background: new[] { 255d, 255d, 255d }) : srgb.Copy();
    using var bytes = opaque.Cast(Enums.BandFormat.Uchar);
    using var blue = bytes[2];
    using var green = bytes[1];
    using var red = bytes[0];
    using var bgr = blue.Bandjoin(green, red);
    var pixels = bgr.WriteToMemory<byte>();
    if (pixels.Length != checked(bgr.Width * bgr.Height * 3))
    {
      throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"The tier decoded to {pixels.Length} bytes, not {bgr.Width} x {bgr.Height} BGR pixels."));
    }

    return new BgrPixels(bgr.Width, bgr.Height, pixels);
  }
}
