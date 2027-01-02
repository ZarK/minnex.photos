using System.Collections.Concurrent;
using System.Globalization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The image model as the face attribute reader uses it: face crops squeezed to the model's square
/// input and embedded on the model lane with the priority of the step that reads them, and the attribute
/// prompts embedded on the CPU once, as the preparation the step needs before its first face.
/// </summary>
internal sealed class SiglipFaceAttributeEncoder : IFaceAttributeEncoder
{
  private static readonly ModelWorkPriority PromptPriority = ModelWorkPriority.Preparation(FaceStageContracts.ReadFacesStageId.Value);

  private readonly SiglipImageEncoder images;
  private readonly SiglipTextEncoder texts;
  private readonly CancellationToken cancellationToken;
  private readonly INodeComputePool? computePool;
  private readonly IAiExecutionPolicy? aiPolicy;

  public SiglipFaceAttributeEncoder(ModelRuntime runtime, SiglipModel model, CancellationToken cancellationToken, INodeComputePool? computePool = null, IAiExecutionPolicy? aiPolicy = null)
  {
    images = new SiglipImageEncoder(runtime, model);
    texts = new SiglipTextEncoder(runtime, model);
    this.cancellationToken = cancellationToken;
    this.computePool = computePool;
    this.aiPolicy = aiPolicy;
    ModelVersion = model.Id;
    LogitScale = (float)model.LogitScale;
  }

  public string ModelVersion { get; }

  public float LogitScale { get; }

  public IReadOnlyList<float[]> EmbedImages(IReadOnlyList<FacePicture> crops, ModelWorkPriority priority)
  {
    if (aiPolicy?.IsLibraryAiPaused == true)
    {
      throw new InvalidOperationException(aiPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library.");
    }

    if (crops.Count > 0 && computePool is { } pool && pool.IsRemotePoolActive(cancellationToken))
    {
      var poolItems = new List<PoolAnalyzeItem>(crops.Count);
      for (var i = 0; i < crops.Count; i++)
      {
        var crop = crops[i];
        using var img = NetVips.Image.NewFromMemory(crop.Rgb, crop.Width, crop.Height, 3, NetVips.Enums.BandFormat.Uchar);
        var png = img.PngsaveBuffer();
        poolItems.Add(new PoolAnalyzeItem($"crop_{i}", png));
      }

      var outcome = pool.TryAnalyzeBatch(poolItems, new[] { "visual" }, "background", cancellationToken);
      if (outcome.Paused)
      {
        throw new InvalidOperationException(outcome.FallbackReason ?? "AI jobs are paused for this library.");
      }

      if (!outcome.FallbackToLocal && !outcome.LocalWorkerDisabled && outcome.Batch is { } batch)
      {
        var byId = batch.Results.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var vectors = new float[crops.Count][];
        var complete = true;
        for (var i = 0; i < crops.Count; i++)
        {
          if (!byId.TryGetValue($"crop_{i}", out var res) || PoolOutputParser.ReadVisualEmbedding(res.Outputs) is not { } vector)
          {
            complete = false;
            break;
          }

          vectors[i] = vector;
        }

        if (complete)
        {
          return vectors;
        }
      }
    }

    if (aiPolicy?.IsLocalWorkerEnabled == false)
    {
      throw new InvalidOperationException("This computer is turned off for AI jobs.");
    }

    return images.EmbedAsync(crops.Select(crop => images.Prepare(new RgbPixels(crop.Width, crop.Height, crop.Rgb))).ToList(), priority, cancellationToken)
        .GetAwaiter().GetResult();
  }

  public IReadOnlyList<float[]> EmbedTexts(IReadOnlyList<string> prompts) =>
      texts.EmbedAsync(prompts, PromptPriority, cancellationToken, onCpu: true).GetAwaiter().GetResult();
}

/// <summary>
/// read_faces: reads what each face of 40 px or more shows (40 px at the 1,280 px reference size,
/// scaled to the picture), on the large tier its detection read. The face landmarker reads its
/// expression from a square crop of twice its larger side: how closed each eye is, the smile, the gaze
/// and the head's turn and tilt, or that it fitted no face there (turned away or hidden). The image
/// model reads expression, eyewear, and fallback ordinal age bands from an edge-padded,
/// landmark-deskewed 1.5x square crop; when Tier 2 face-age models are installed, continuous age
/// estimates, uncertainty, and 13-band distributions come from either <c>minnex-face-age-vision-v2</c>
/// (1.8x face crop) or <c>minnex-face-age-head-v2</c> (batched 1.25x and 2.20x SigLIP 2 crops). Each
/// minnex item is read as soon as its faces are detected; a stack that holds it chooses its cover again
/// when the readings are written. Without the landmarker the expressions are recorded as not enabled
/// rather than guessed. A minnex item whose faces were read after their detection with the current
/// models is not read again.
/// </summary>
public sealed class ReadFacesStageExecutor : IBatchStageExecutor
{
  /// <summary>The rule version for stored face attribute readings; increments trigger an indexed incremental re-read.</summary>
  public const int AttributesRuleVersion = 3;

  internal const string FaceAttributesRuleKey = "rules.face_attributes";
  internal const string FaceAttributesModelRuleKey = "rules.face_attributes.model";

  private static readonly IReadOnlyList<string> ChangedDimensions =
      DetectStacksStageExecutor.Dimensions.Append(FaceAgeFacetSource.DimensionKey).Distinct(StringComparer.Ordinal).ToArray();

  internal const string StaleAttributeItemsSql = """
      SELECT minnex_item_id FROM face_readings WHERE attributes_state = 'read' AND attributes_model < $model
      UNION ALL
      SELECT minnex_item_id FROM face_readings WHERE attributes_state = 'read' AND attributes_model > $model
      UNION ALL
      SELECT minnex_item_id FROM face_readings WHERE attributes_state = 'read' AND attributes_model IS NULL;
      """;

  internal const string HasStaleAttributeItemsSql = """
      SELECT 1
      WHERE EXISTS (SELECT 1 FROM face_readings WHERE attributes_state = 'read' AND attributes_model < $model)
         OR EXISTS (SELECT 1 FROM face_readings WHERE attributes_state = 'read' AND attributes_model > $model)
         OR EXISTS (SELECT 1 FROM face_readings WHERE attributes_state = 'read' AND attributes_model IS NULL);
      """;

  public const int ItemsPerBatch = 16;

  /// <summary>Items of a batch that run at once; each crops its faces on its own thread and then waits on the model lane.</summary>
  public const int ItemsInFlight = 4;
  /// <summary>The expression states of a minnex item: its faces were read by the landmarker, or the landmarker is not available.</summary>
  public const string ExpressionRead = "read";
  public const string ExpressionNotEnabled = "not_enabled";

  /// <summary>The expression states of one face: read, or processed and not fitted (turned away or hidden).</summary>
  public const string FaceRead = "read";
  public const string FaceNotFitted = "not_fitted";
  public const string MissingMinnexItemReason = "Missing minnex item";
  public const string MissingTierReason = "Missing thumbnail tier";
  public const string ModelNotInstalledReason = "The image model is not installed";
  public const string ModelFailedReason = "The image model does not match its pinned files";
  public const string LandmarkerUnavailableWarning = "face_landmarker_unavailable";

  private static readonly StageLaneProfile Profile = new(ItemsPerBatch, 4);

  /// <summary>
  /// The attribute readers of this stage's model runtime by image model; each embeds its prompts once. The readers and
  /// the landmarker serve the lanes of every job, and each lane asks the model lane with its own job's priority.
  /// </summary>
  private sealed record CachedAgeMode(long Epoch, long CheckedAtMs, bool HasEncoder, ActiveAgeMode Mode);

  private const long AgeModeCacheTtlMs = 2_000;
  private static long ageModelEpoch;

  private readonly ConcurrentDictionary<string, Lazy<(FaceAttributeReader Reader, IFaceAttributeEncoder Encoder)>> readers = new(StringComparer.Ordinal);
  private readonly string databasePath;
  private readonly ModelRuntime runtime;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly object landmarkerGate = new();
  private readonly object ageEstimatorGate = new();
  private FaceExpressionReader? landmarker;
  private FaceAgeHeadEstimator? ageHeadEstimator;
  private FaceAgeVisionEstimator? ageVisionEstimator;
  private CachedAgeMode? cachedAgeMode;

  public ReadFacesStageExecutor(string databasePath, ModelRuntime runtime, Func<DateTimeOffset>? utcNow = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(runtime);
    this.databasePath = databasePath;
    this.runtime = runtime;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  public StageId StageId => FaceStageContracts.ReadFacesStageId;

  public StageLaneProfile LaneProfile => Profile;

  /// <summary>What stack covers read of the minnex items; without it a stack keeps its cover until its sweep runs again.</summary>
  internal IItemReadings? ItemReadings { get; init; }

  /// <summary>The engine's change sink, told of the minnex items whose readings or stack cover changed.</summary>
  internal ILibraryChangeSink? LibraryChanges { get; init; }

  /// <summary>Optional multi-Node compute pool; null or inactive keeps execution 100% local in-process.</summary>
  internal INodeComputePool? ComputePool { get; init; }

  /// <summary>Optional live AI execution policy enforcing Scope 1 library pause and Scope 2 local worker toggle.</summary>
  internal IAiExecutionPolicy? AiPolicy { get; init; }

  /// <summary>Test-only attribute encoder factory; null in production composition.</summary>
  internal Func<IFaceAttributeEncoder>? AttributeEncoderFactory { get; init; }

  /// <summary>Test-only Tier 2 face-age head estimator callback; null in production composition.</summary>
  internal Func<IReadOnlyList<FaceAgeHeadInput>, ModelWorkPriority, CancellationToken, FaceAgeReading[]>? AgeHeadEstimatorOverride { get; init; }

  /// <summary>Test-only Tier 2 face-age vision estimator callback; null in production composition.</summary>
  internal Func<FacePicture, IReadOnlyList<FaceAttributeTarget>, ModelWorkPriority, CancellationToken, FaceAgeReading[]>? AgeVisionEstimatorOverride { get; init; }

  /// <summary>Resolves the highest-priority installed Tier 2 face age model ID (vision-v2 &gt; head-v2 &gt; null fallback).</summary>
  public static string? ResolveActiveAgeModelId(ModelRegistry? registry)
  {
    if (registry is null)
    {
      return null;
    }

    if (IsModelInstalled(registry, ModelCatalog.FaceAgeVisionId))
    {
      return ModelCatalog.FaceAgeVisionId;
    }

    if (IsModelInstalled(registry, ModelCatalog.FaceAgeHeadId))
    {
      return ModelCatalog.FaceAgeHeadId;
    }

    return null;
  }

  private static bool IsModelInstalled(ModelRegistry registry, string modelId)
  {
    var state = registry.Status(modelId).State;
    return state is ModelInstallState.Installed or ModelInstallState.Ready;
  }

  /// <summary>The expected <c>face_readings.attributes_model</c> value for <paramref name="imageModelId"/> and optional Tier 2 age pack.</summary>
  public static string ExpectedAttributesModel(string imageModelId, string? activeAgeModelId = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(imageModelId);
    return string.IsNullOrWhiteSpace(activeAgeModelId)
        ? $"{imageModelId}/{FaceAttributeReader.ReaderVersion}"
        : $"{imageModelId}+{activeAgeModelId}/v{AttributesRuleVersion}";
  }

  /// <summary>
  /// Checks the persisted rule version, active model string in <c>library_settings</c>, and an O(log N) covering-index
  /// <see cref="HasStaleAttributeItems"/> probe so clean unchanged startups skip in under 1 ms while switching between
  /// fallback, head-v2, and vision-v2 (or recovering interrupted/raced reads) queues all stale items.
  /// </summary>
  internal static void RequestStaleIfVersionChanged(
      string databasePath,
      string imageModelId,
      EngineDerivationRequests derivations,
      ModelRegistry? registry = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentException.ThrowIfNullOrWhiteSpace(imageModelId);
    ArgumentNullException.ThrowIfNull(derivations);
    InvalidateAgeModeCache();
    var activeAgeModelId = ResolveActiveAgeModelId(registry);
    var expectedModel = ExpectedAttributesModel(imageModelId, activeAgeModelId);
    IReadOnlyList<string> items;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      var storedVersion = CameraQuirkVersions.ReadRuleVersion(connection, FaceAttributesRuleKey);
      var storedModel = ReadRuleString(connection, FaceAttributesModelRuleKey);
      if (storedVersion == AttributesRuleVersion
          && string.Equals(storedModel, expectedModel, StringComparison.Ordinal)
          && !HasStaleAttributeItems(connection, expectedModel))
      {
        return;
      }

      items = StaleAttributeItems(connection, expectedModel);
    }

    if (items.Count > 0)
    {
      derivations.Request(
          EngineDerivationRequests.FaceAttributes,
          items,
          EngineReason.ForRules(EngineDerivationRequests.FaceAttributes, "face_attributes", AttributesRuleVersion));
    }

    CameraQuirkVersions.WriteRuleVersion(databasePath, FaceAttributesRuleKey, AttributesRuleVersion);
    WriteRuleString(databasePath, FaceAttributesModelRuleKey, expectedModel);
  }

  /// <summary>Returns true if at least one face-read item has a stored model different from <paramref name="expectedModel"/>.</summary>
  internal static bool HasStaleAttributeItems(SqliteConnection connection, string expectedModel)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(expectedModel);
    using var command = connection.CreateCommand();
    command.CommandText = HasStaleAttributeItemsSql;
    command.Parameters.AddWithValue("$model", expectedModel);
    return command.ExecuteScalar() is not null and not DBNull;
  }

  private static string? ReadRuleString(SqliteConnection connection, string key)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT value FROM library_settings WHERE key = $key;";
    command.Parameters.AddWithValue("$key", key);
    if (command.ExecuteScalar() is not string raw)
    {
      return null;
    }

    try
    {
      return System.Text.Json.JsonSerializer.Deserialize<string>(raw);
    }
    catch (System.Text.Json.JsonException)
    {
      return raw;
    }
  }

  private static void WriteRuleString(string databasePath, string key, string value)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        INSERT INTO library_settings (key, value, change_id, updated_at)
        VALUES ($key, $value, 'engine', strftime('%Y-%m-%dT%H:%M:%fZ', 'now'))
        ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
        """;
    command.Parameters.AddWithValue("$key", key);
    command.Parameters.AddWithValue("$value", System.Text.Json.JsonSerializer.Serialize(value));
    command.ExecuteNonQuery();
    PipelineSqlite.NoteCommit(connection, databasePath);
  }

  /// <summary>Finds face-read items whose stored attribute model differs from <paramref name="expectedModel"/> via indexed covering range seeks.</summary>
  internal static IReadOnlyList<string> StaleAttributeItems(SqliteConnection connection, string expectedModel)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentException.ThrowIfNullOrWhiteSpace(expectedModel);
    using var command = connection.CreateCommand();
    command.CommandText = StaleAttributeItemsSql;
    command.Parameters.AddWithValue("$model", expectedModel);
    using var reader = command.ExecuteReader();
    var items = new List<string>();
    while (reader.Read())
    {
      items.Add(reader.GetString(0));
    }

    items.Sort(StringComparer.Ordinal);
    return items;
  }

  /// <summary>Invalidates cached active face-age mode across all open read_faces lanes.</summary>
  internal static void InvalidateAgeModeCache() => Interlocked.Increment(ref ageModelEpoch);

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    var priority = ModelWorkPriority.Background(context.StageId.Value, context.Priority ?? FaceStageContracts.CreateReadFacesContract().DefaultPriority);
    var cause = CopyStageSupport.ChangeCauseOf(databasePath, context.JobId);
    var opening = new object();
    var initialized = false;
    FaceAttributeReader? reader = null;
    IFaceAttributeEncoder? encoder = null;
    string? unavailable = null;
    (FaceExpressionReader? Reader, string? Unavailable)? expressions = null;
    return new ItemLane(
        (item, cancellationToken) =>
        {
          if (AiPolicy?.IsLibraryAiPaused == true)
          {
            return new ItemOutcome(new StageExecutionResult(Success: false, BlockedReason: AiPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library."));
          }

          if (AiPolicy?.IsLocalWorkerEnabled == false && ComputePool?.IsRemotePoolActive(cancellationToken) != true)
          {
            return new ItemOutcome(new StageExecutionResult(Success: false, BlockedReason: "This computer is turned off for AI jobs."));
          }

          if (!Volatile.Read(ref initialized))
          {
            lock (opening)
            {
              if (!initialized)
              {
                expressions ??= Landmarker(cancellationToken);
                if (reader is null && unavailable is null)
                {
                  if (AttributeEncoderFactory is { } encoderFactory)
                  {
                    encoder = encoderFactory();
                    reader = new FaceAttributeReader(encoder);
                  }
                  else
                  {
                    try
                    {
                      var model = SiglipModel.Load(runtime.Registry.Verify(runtime.Options.ImageModelId, cancellationToken));
                      var pair = readers.GetOrAdd(model.Id, _ => new Lazy<(FaceAttributeReader, IFaceAttributeEncoder)>(() =>
                      {
                        var siglipEncoder = new SiglipFaceAttributeEncoder(runtime, model, CancellationToken.None, ComputePool, AiPolicy);
                        return (new FaceAttributeReader(siglipEncoder), siglipEncoder);
                      })).Value;
                      reader = pair.Reader;
                      encoder = pair.Encoder;
                    }
                    catch (ModelUnavailableException ex)
                    {
                      unavailable = ex.State == ModelInstallState.NotInstalled ? ModelNotInstalledReason : ModelFailedReason;
                    }
                  }
                }

                Volatile.Write(ref initialized, true);
              }
            }
          }

          var currentAgeMode = reader is not null ? ResolveAgeMode(encoder, cancellationToken) : ActiveAgeMode.Fallback;
          return Read(item, reader, encoder, currentAgeMode, unavailable, expressions!.Value, priority, cause, cancellationToken);
        },
        ItemsInFlight);
  }

  private ActiveAgeMode ResolveAgeMode(IFaceAttributeEncoder? encoder, CancellationToken cancellationToken)
  {
    if (AgeVisionEstimatorOverride is { } visionOverride)
    {
      return ActiveAgeMode.Vision(ModelCatalog.FaceAgeVisionId, visionOverride);
    }

    if (AgeHeadEstimatorOverride is { } headOverride && encoder is not null)
    {
      return ActiveAgeMode.Head(ModelCatalog.FaceAgeHeadId, headOverride);
    }

    var hasEncoder = encoder is not null;
    var epoch = Volatile.Read(ref ageModelEpoch);
    var nowMs = Environment.TickCount64;
    var cached = Volatile.Read(ref cachedAgeMode);
    if (cached is not null
        && cached.Epoch == epoch
        && cached.HasEncoder == hasEncoder
        && nowMs - cached.CheckedAtMs < AgeModeCacheTtlMs)
    {
      return cached.Mode;
    }

    lock (ageEstimatorGate)
    {
      epoch = Volatile.Read(ref ageModelEpoch);
      nowMs = Environment.TickCount64;
      cached = Volatile.Read(ref cachedAgeMode);
      if (cached is not null
          && cached.Epoch == epoch
          && cached.HasEncoder == hasEncoder
          && nowMs - cached.CheckedAtMs < AgeModeCacheTtlMs)
      {
        return cached.Mode;
      }

      var resolved = ResolveAgeModeUncachedLocked(encoder, cancellationToken);
      Volatile.Write(ref cachedAgeMode, new CachedAgeMode(epoch, Environment.TickCount64, hasEncoder, resolved));
      return resolved;
    }
  }

  private ActiveAgeMode ResolveAgeModeUncachedLocked(IFaceAttributeEncoder? encoder, CancellationToken cancellationToken)
  {
    // Priority 1: Optional high-precision vision-v2 model.
    if (IsModelInstalled(runtime.Registry, ModelCatalog.FaceAgeVisionId))
    {
      var vision = OpenVisionEstimatorLocked(cancellationToken);
      if (vision is not null)
      {
        return ActiveAgeMode.Vision(vision.ModelId, (pic, targets, prio, ct) => vision.Estimate(pic, targets, prio, ct));
      }
    }
    else
    {
      ageVisionEstimator = null;
    }

    // Priority 2: Standard multi-scale head-v2 model (requires encoder for batched 1.25x + 2.20x SigLIP2 crops).
    if (encoder is not null && IsModelInstalled(runtime.Registry, ModelCatalog.FaceAgeHeadId))
    {
      var head = OpenHeadEstimatorLocked(cancellationToken);
      if (head is not null)
      {
        return ActiveAgeMode.Head(head.ModelId, (inputs, prio, ct) => head.Estimate(inputs, prio, ct));
      }
    }
    else
    {
      ageHeadEstimator = null;
    }

    return ActiveAgeMode.Fallback;
  }

  private FaceAgeVisionEstimator? OpenVisionEstimatorLocked(CancellationToken cancellationToken)
  {
    if (ageVisionEstimator is not null)
    {
      return ageVisionEstimator;
    }

    try
    {
      ageVisionEstimator = FaceAgeVisionEstimator.Open(runtime, cancellationToken);
      return ageVisionEstimator;
    }
    catch (ModelUnavailableException)
    {
      return null;
    }
  }

  private FaceAgeHeadEstimator? OpenHeadEstimatorLocked(CancellationToken cancellationToken)
  {
    if (ageHeadEstimator is not null)
    {
      return ageHeadEstimator;
    }

    try
    {
      ageHeadEstimator = FaceAgeHeadEstimator.Open(runtime, cancellationToken);
      return ageHeadEstimator;
    }
    catch (ModelUnavailableException)
    {
      return null;
    }
  }

  /// <summary>
  /// The face landmarker, translated from its pinned bundle once per stage, or none with the reason
  /// when it is not installed or does not match its pins. Each lane asks again while it is
  /// unavailable, so a bundle installed while the engine runs is read from the next job on.
  /// </summary>
  private (FaceExpressionReader? Reader, string? Unavailable) Landmarker(CancellationToken cancellationToken)
  {
    lock (landmarkerGate)
    {
      if (landmarker is null)
      {
        try
        {
          landmarker = new FaceExpressionReader(runtime, FaceLandmarkerModel.Load(runtime, runtime.Registry.Verify(ModelCatalog.FaceLandmarkerId, cancellationToken)));
        }
        catch (ModelUnavailableException ex)
        {
          return (null, ex.Message);
        }
      }

      return (landmarker, null);
    }
  }

  private ItemOutcome Read(
      PipelineWorkItem item,
      FaceAttributeReader? reader,
      IFaceAttributeEncoder? encoder,
      ActiveAgeMode ageMode,
      string? unavailable,
      (FaceExpressionReader? Reader, string? Unavailable) expressions,
      ModelWorkPriority priority,
      LibraryChangeCause cause,
      CancellationToken cancellationToken)
  {
    if (string.IsNullOrWhiteSpace(item.MinnexItemId))
    {
      return new ItemOutcome(Blocked(MissingMinnexItemReason));
    }

    ReadPlan? plan;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      plan = ReadPlanOf(connection, item.MinnexItemId);
    }

    if (plan is null)
    {
      return new ItemOutcome(Blocked(MissingMinnexItemReason));
    }

    var imageModelId = encoder?.ModelVersion ?? BaseImageModelId(reader?.ModelVersion);
    var model = imageModelId is null
        ? reader?.ModelVersion
        : ExpectedAttributesModel(imageModelId, ageMode.AgeModelId);
    var expressionState = expressions.Reader is null ? ExpressionNotEnabled : ExpressionRead;
    var warnings = expressions.Reader is null
        ? new[] { new StageExecutionWarning(LandmarkerUnavailableWarning, "The face landmarker is not available; face expressions are not read.", new { reason = expressions.Unavailable }) }
        : Array.Empty<StageExecutionWarning>();
    if (plan.ReadAt is not null && plan.ReadDetectedAt == plan.DetectedAt && plan.ReadModel == model && plan.ExpressionState == expressionState)
    {
      return new ItemOutcome(Completed(plan.MinnexItemId, plan.Faces.Count, expressionState) with { Warnings = warnings });
    }

    var now = MinnexItems.FormatTimestamp(utcNow());
    if (plan.DetectedAt is null || plan.Faces.Count == 0)
    {
      // Nothing to read: no detection yet counts as no faces until detection gives some.
      var none = new ReadingWrite(plan, "no_faces", model, Array.Empty<(string, IReadOnlyList<FaceAttributeReading>)>(), expressionState, expressions.Reader?.ModelId, Array.Empty<(string, FaceExpression)>(), null, now);
      return Outcome(Completed(plan.MinnexItemId, 0, expressionState) with { Warnings = warnings }, none, cause);
    }

    if (reader is null)
    {
      return new ItemOutcome(Blocked(unavailable ?? ModelNotInstalledReason));
    }

    if (plan.TierPath is null)
    {
      return new ItemOutcome(Blocked(MissingTierReason));
    }

    FacePicture picture;
    try
    {
      picture = PhotoPixels.Face(plan.TierPath, cancellationToken);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      // An unreadable picture is recorded with its error; its faces stay not processed.
      var failed = new ReadingWrite(plan, "failed", model, Array.Empty<(string, IReadOnlyList<FaceAttributeReading>)>(), expressionState, expressions.Reader?.ModelId, Array.Empty<(string, FaceExpression)>(), ex.Message, now);
      return Outcome(Completed(plan.MinnexItemId, 0, expressionState) with { Warnings = warnings }, failed, cause);
    }

    var readable = plan.Faces.Where(face => face.Px >= FaceAttributeReader.MinimumPixels * face.PixelScale).ToList();
    var boxes = readable.Select(face => face.Box).ToList();
    var targets = readable.Select(face => new FaceAttributeTarget(face.Box, face.Landmarks)).ToList();
    IReadOnlyList<IReadOnlyList<FaceAttributeReading>> attributes;
    try
    {
      attributes = ReadFaceAttributes(picture, readable, targets, reader, encoder, ageMode, priority, cancellationToken);
    }
    catch (ModelPinMismatchException ex)
    {
      return new ItemOutcome(new StageExecutionResult(Success: false, ErrorMessage: ex.Message));
    }
    var read = expressions.Reader?.Read(picture, boxes, priority, cancellationToken);
    var write = new ReadingWrite(
        plan,
        "read",
        model,
        readable.Select((face, index) => (face.Id, attributes[index])).ToList(),
        expressionState,
        expressions.Reader?.ModelId,
        read is null ? Array.Empty<(string, FaceExpression)>() : readable.Select((face, index) => (face.Id, read[index])).ToList(),
        null,
        now);
    return Outcome(Completed(plan.MinnexItemId, readable.Count, expressionState) with { Warnings = warnings }, write, cause);
  }

  private static IReadOnlyList<IReadOnlyList<FaceAttributeReading>> ReadFaceAttributes(
      FacePicture picture,
      IReadOnlyList<PlannedFace> readable,
      IReadOnlyList<FaceAttributeTarget> targets,
      FaceAttributeReader reader,
      IFaceAttributeEncoder? encoder,
      ActiveAgeMode ageMode,
      ModelWorkPriority priority,
      CancellationToken cancellationToken)
  {
    if (readable.Count == 0)
    {
      return Array.Empty<IReadOnlyList<FaceAttributeReading>>();
    }

    // Priority 1: Dedicated ConvNeXt-Base vision-v2 age estimator (1.8x deskewed crops) + SigLIP2 expression/eyewear.
    if (ageMode.EstimateVision is { } estimateVision)
    {
      var baseAttributes = reader.Read(picture, targets, priority);
      var ageReadings = estimateVision(picture, targets, priority, cancellationToken);
      var merged = new IReadOnlyList<FaceAttributeReading>[readable.Count];
      for (var i = 0; i < readable.Count; i++)
      {
        merged[i] = ageReadings[i].MergeInto(baseAttributes[i]);
      }

      return merged;
    }

    // Priority 2: Multi-scale head-v2 estimator — batch 1.25x + 2.20x crops in ONE SigLIP2 call,
    // reuse 1.25x embeddings for expression/eyewear classification (zero redundant SigLIP2 passes).
    if (ageMode.EstimateHead is { } estimateHead && encoder is not null)
    {
      var allCrops = new List<FacePicture>(readable.Count * 2);
      for (var i = 0; i < readable.Count; i++)
      {
        allCrops.Add(FaceAttributeReader.Crop(picture, targets[i], FaceAgeHeadEstimator.TightCropScale));
        allCrops.Add(FaceAttributeReader.Crop(picture, targets[i], FaceAgeHeadEstimator.ContextCropScale));
      }

      var embeddings = encoder.EmbedImages(allCrops, priority);
      if (embeddings.Count != allCrops.Count)
      {
        throw new InvalidOperationException($"The attribute encoder gave {embeddings.Count} image vectors for {allCrops.Count} crops.");
      }

      var headInputs = new FaceAgeHeadInput[readable.Count];
      var baseAttributes = new IReadOnlyList<FaceAttributeReading>[readable.Count];
      for (var i = 0; i < readable.Count; i++)
      {
        var tightEmb = embeddings[i * 2];
        var contextEmb = embeddings[(i * 2) + 1];
        baseAttributes[i] = reader.Classify(tightEmb);
        headInputs[i] = new FaceAgeHeadInput(tightEmb, contextEmb, readable[i].AuraFaceEmbedding);
      }

      var ageReadings = estimateHead(headInputs, priority, cancellationToken);
      var merged = new IReadOnlyList<FaceAttributeReading>[readable.Count];
      for (var i = 0; i < readable.Count; i++)
      {
        merged[i] = ageReadings[i].MergeInto(baseAttributes[i]);
      }

      return merged;
    }

    // Priority 3: Zero-shot SigLIP 2 fallback.
    return reader.Read(picture, targets, priority);
  }

  private static string? BaseImageModelId(string? readerModelVersion)
  {
    if (string.IsNullOrWhiteSpace(readerModelVersion))
    {
      return null;
    }

    var slash = readerModelVersion.LastIndexOf('/');
    return slash > 0 ? readerModelVersion[..slash] : readerModelVersion;
  }

  /// <summary>The outcome that writes the readings, chooses the covers of the item's stacks again and then tells the library.</summary>
  private ItemOutcome Outcome(StageExecutionResult result, ReadingWrite write, LibraryChangeCause cause)
  {
    IReadOnlyList<string> changed = Array.Empty<string>();
    return new ItemOutcome(
        result,
        command => changed = Write(command, write, ItemReadings),
        () =>
        {
          if (changed.Count > 0)
          {
            LibraryChanges?.Publish(new LibraryChange(changed, cause, ChangedDimensions));
          }
        });
  }

  /// <summary>
  /// Writes a minnex item's readings, replacing the ones of its faces, unless its faces were detected
  /// again since they were read, and chooses the covers of the stacks that hold it again. Returns the
  /// minnex item and the members of the stacks that hold it, or none when nothing was written.
  /// </summary>
  private static IReadOnlyList<string> Write(SqliteCommand command, ReadingWrite write, IItemReadings? readings)
  {
    var plan = write.Plan;
    var detectedAt = FaceRecords.Scalar(command, "SELECT detected_at FROM face_detections WHERE minnex_item_id = $id;", ("$id", plan.MinnexItemId)) as string;
    if (detectedAt != plan.DetectedAt)
    {
      return Array.Empty<string>();
    }

    foreach (var face in plan.Faces)
    {
      FaceRecords.Execute(command, "DELETE FROM face_attributes WHERE face_id = $id;", ("$id", face.Id));
      FaceRecords.Execute(command, "DELETE FROM face_expressions WHERE face_id = $id;", ("$id", face.Id));
    }

    foreach (var (faceId, attributes) in write.Attributes)
    {
      var expression = attributes.First(reading => reading.Attribute == "expression");
      var age = attributes.First(reading => reading.Attribute == "age");
      var eyewear = attributes.First(reading => reading.Attribute == "eyewear");
      double? ageEst = age.AgeEst is { } est && float.IsFinite(est) ? est : null;
      double? ageSd = age.AgeSd is { } sd && float.IsFinite(sd) ? sd : null;
      byte[]? ageProbs = age.AgeProbs is { Length: > 0 } probs && probs.Length == FaceAttributeLabels.AgeBands.Count
          ? FaceAttributeReader.QuantizeAgeProbs(probs)
          : null;
      FaceRecords.Execute(
          command,
          """
          INSERT INTO face_attributes (face_id, model, expression, expression_p, age, age_p, age_est, age_sd, age_probs, eyewear, eyewear_p, read_at)
          SELECT $id, $model, $expression, $expressionP, $age, $ageP, $ageEst, $ageSd, $ageProbs, $eyewear, $eyewearP, $now
          WHERE EXISTS (SELECT 1 FROM faces WHERE id = $id AND state = 'current');
          """,
          ("$id", faceId),
          ("$model", write.Model),
          ("$expression", expression.Value),
          ("$expressionP", expression.Probability),
          ("$age", age.Value),
          ("$ageP", age.Probability),
          ("$ageEst", ageEst),
          ("$ageSd", ageSd),
          ("$ageProbs", ageProbs),
          ("$eyewear", eyewear.Value),
          ("$eyewearP", eyewear.Probability),
          ("$now", write.Now));
    }

    foreach (var (faceId, expression) in write.Expressions)
    {
      var reading = expression.Reading;
      FaceRecords.Execute(
          command,
          """
          INSERT INTO face_expressions (face_id, model, state, blink_left, blink_right, smile, sideways, up, turn, tilt, read_at)
          SELECT $id, $model, $state, $blinkLeft, $blinkRight, $smile, $sideways, $up, $turn, $tilt, $now
          WHERE EXISTS (SELECT 1 FROM faces WHERE id = $id AND state = 'current');
          """,
          ("$id", faceId),
          ("$model", write.ExpressionModel),
          ("$state", reading is null ? FaceNotFitted : FaceRead),
          ("$blinkLeft", reading?.BlinkLeft),
          ("$blinkRight", reading?.BlinkRight),
          ("$smile", reading?.Smile),
          ("$sideways", reading?.Sideways),
          ("$up", reading?.Up),
          ("$turn", reading?.Turn),
          ("$tilt", reading?.Tilt),
          ("$now", write.Now));
    }

    FaceRecords.Execute(
        command,
        """
        INSERT INTO face_readings (minnex_item_id, revision_id, detected_at, attributes_state, attributes_model, expression_state, error, read_at)
        VALUES ($id, $revision, $detectedAt, $state, $model, $expression, $error, $now)
        ON CONFLICT (minnex_item_id) DO UPDATE SET revision_id = excluded.revision_id, detected_at = excluded.detected_at,
            attributes_state = excluded.attributes_state, attributes_model = excluded.attributes_model,
            expression_state = excluded.expression_state, error = excluded.error, read_at = excluded.read_at;
        """,
        ("$id", plan.MinnexItemId),
        ("$revision", plan.RevisionId),
        ("$detectedAt", plan.DetectedAt),
        ("$state", write.State),
        ("$model", write.Model),
        ("$expression", write.ExpressionState),
        ("$error", write.Error),
        ("$now", write.Now));

    var stacks = StackStore.StacksOf(command.Connection!, new[] { plan.MinnexItemId }, command.Transaction);
    if (stacks.Count == 0)
    {
      return new[] { plan.MinnexItemId };
    }

    // Every member's stack view shows whether this item's faces are read, so all of them changed.
    StackSweep.RefreshCovers(command, stacks, readings);
    return StackStore.MemberTimes(command.Connection!, command.Transaction, stacks)
        .Select(member => member.MinnexItemId)
        .Append(plan.MinnexItemId)
        .Distinct(StringComparer.Ordinal)
        .ToArray();
  }

  /// <summary>A minnex item's current detected faces, the tier they were detected on and the state of their readings.</summary>
  private static ReadPlan? ReadPlanOf(SqliteConnection connection, string minnexItemId)
  {
    var id = MinnexItems.ResolveId(connection, minnexItemId);
    if (id is null)
    {
      return null;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT d.revision_id, d.detected_at, t.file_path, r.detected_at, r.attributes_model, r.read_at, r.expression_state
        FROM minnex_items AS m
        LEFT JOIN face_detections AS d ON d.minnex_item_id = m.id AND d.state IN ('detected', 'no_faces')
        LEFT JOIN thumbnail_artifacts AS t ON t.revision_id = d.revision_id AND t.size_tier = 'large'
        LEFT JOIN face_readings AS r ON r.minnex_item_id = m.id
        WHERE m.id = $id AND m.state = 'active';
        """;
    command.Parameters.AddWithValue("$id", id);
    string? revisionId, detectedAt, tierPath, readDetectedAt, readModel, readAt, expressionState;
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read())
      {
        return null;
      }

      revisionId = reader.IsDBNull(0) ? null : reader.GetString(0);
      detectedAt = reader.IsDBNull(1) ? null : reader.GetString(1);
      tierPath = reader.IsDBNull(2) ? null : LibraryFiles.FullPath(LibraryFiles.Folder(connection), reader.GetString(2));
      readDetectedAt = reader.IsDBNull(3) ? null : reader.GetString(3);
      readModel = reader.IsDBNull(4) ? null : reader.GetString(4);
      readAt = reader.IsDBNull(5) ? null : reader.GetString(5);
      expressionState = reader.IsDBNull(6) ? null : reader.GetString(6);
    }

    using var faces = connection.CreateCommand();
    faces.CommandText = ReadPlanFacesSql;
    faces.Parameters.AddWithValue("$id", id);
    faces.Parameters.AddWithValue("$auraModel", ModelCatalog.AuraFaceId);
    var list = new List<PlannedFace>();
    using (var reader = faces.ExecuteReader())
    {
      while (reader.Read())
      {
        float[]? landmarks = null;
        if (!reader.IsDBNull(5))
        {
          var raw = (byte[])reader.GetValue(5);
          if (raw.Length == 10 * sizeof(float))
          {
            landmarks = FaceRecords.Landmarks(raw);
          }
        }

        float[]? auraEmbedding = null;
        if (!reader.IsDBNull(8))
        {
          auraEmbedding = DecodeNormalizedAuraEmbedding((byte[])reader.GetValue(8));
        }

        list.Add(new PlannedFace(
            reader.GetString(0),
            new FaceBox(reader.GetDouble(1), reader.GetDouble(2), reader.GetDouble(3), reader.GetDouble(4)),
            landmarks,
            reader.GetInt32(6),
            reader.GetDouble(7),
            auraEmbedding));
      }
    }

    return new ReadPlan(id, revisionId, detectedAt, tierPath, readDetectedAt, readModel, readAt, expressionState, list);
  }

  internal const string ReadPlanFacesSql = """
      SELECT f.id, f.box_x, f.box_y, f.box_w, f.box_h, f.landmarks, f.px, COALESCE(f.pixel_scale, 1), fe.vector
      FROM faces AS f
      LEFT JOIN face_embeddings AS fe ON fe.face_ordinal = f.ordinal AND fe.model = $auraModel
      WHERE f.minnex_item_id = $id AND f.detection_source = 'auto' AND f.state = 'current' AND f.kind = 'person'
      ORDER BY f.ordinal;
      """;

  /// <summary>Converts a stored quantized 512-byte int8 AuraFace embedding into an L2-normalized float[512] vector.</summary>
  internal static float[]? DecodeNormalizedAuraEmbedding(byte[]? raw)
  {
    if (raw is null || raw.Length != FaceAgeHeadEstimator.AuraFaceDimensions)
    {
      return null;
    }

    var values = new float[FaceAgeHeadEstimator.AuraFaceDimensions];
    var sumSq = 0.0;
    for (var i = 0; i < values.Length; i++)
    {
      var v = (sbyte)raw[i] / 127f;
      values[i] = v;
      sumSq += (double)v * v;
    }

    if (!(sumSq > 0.0) || !double.IsFinite(sumSq))
    {
      return null;
    }

    var inv = (float)(1.0 / Math.Sqrt(sumSq));
    for (var i = 0; i < values.Length; i++)
    {
      values[i] *= inv;
    }

    return values;
  }

  private static StageExecutionResult Completed(string minnexItemId, int faces, string expressionState)
  {
    var count = faces.ToString(CultureInfo.InvariantCulture);
    return new StageExecutionResult(
        Success: true,
        OutputFields: new Dictionary<string, string>(StringComparer.Ordinal)
        {
          [FaceStageContracts.FaceAttributesField.Value] = count,
          [FaceStageContracts.FaceExpressionField.Value] = expressionState == ExpressionRead ? count : ExpressionNotEnabled,
        },
        MinnexItemId: minnexItemId);
  }

  private static StageExecutionResult Blocked(string reason) => new(Success: false, BlockedReason: reason);

  private sealed record ActiveAgeMode(
      string? AgeModelId,
      Func<IReadOnlyList<FaceAgeHeadInput>, ModelWorkPriority, CancellationToken, FaceAgeReading[]>? EstimateHead,
      Func<FacePicture, IReadOnlyList<FaceAttributeTarget>, ModelWorkPriority, CancellationToken, FaceAgeReading[]>? EstimateVision)
  {
    public static readonly ActiveAgeMode Fallback = new(null, null, null);

    public static ActiveAgeMode Head(
        string modelId,
        Func<IReadOnlyList<FaceAgeHeadInput>, ModelWorkPriority, CancellationToken, FaceAgeReading[]> estimator) =>
        new(modelId, estimator, null);

    public static ActiveAgeMode Vision(
        string modelId,
        Func<FacePicture, IReadOnlyList<FaceAttributeTarget>, ModelWorkPriority, CancellationToken, FaceAgeReading[]> estimator) =>
        new(modelId, null, estimator);
  }

  private sealed record PlannedFace(string Id, FaceBox Box, float[]? Landmarks, int Px, double PixelScale, float[]? AuraFaceEmbedding);

  private sealed record ReadPlan(
      string MinnexItemId,
      string? RevisionId,
      string? DetectedAt,
      string? TierPath,
      string? ReadDetectedAt,
      string? ReadModel,
      string? ReadAt,
      string? ExpressionState,
      IReadOnlyList<PlannedFace> Faces);

  private sealed record ReadingWrite(
      ReadPlan Plan,
      string State,
      string? Model,
      IReadOnlyList<(string FaceId, IReadOnlyList<FaceAttributeReading> Readings)> Attributes,
      string ExpressionState,
      string? ExpressionModel,
      IReadOnlyList<(string FaceId, FaceExpression Expression)> Expressions,
      string? Error,
      string Now);
}
