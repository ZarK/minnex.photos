using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Client;
using Minnex.Node.Runtime;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Live AI execution policy governing Scope 1 ("Pause AI for this library") and Scope 2
/// ("Use this computer for AI jobs") across both Minnex.Node dispatch and local in-process executors.
/// </summary>
public interface IAiExecutionPolicy
{
  /// <summary>Scope 1: true when AI work for this library is paused (1 hour or until resumed).</summary>
  bool IsLibraryAiPaused { get; }

  /// <summary>Scope 2: true when this computer is enabled to run local AI jobs.</summary>
  bool IsLocalWorkerEnabled { get; }

  /// <summary>Human-readable reason when Scope 1 pause is active, or null.</summary>
  string? LibraryAiPauseReason { get; }

  /// <summary>Raised whenever Scope 1 pause or Scope 2 local-worker state changes.</summary>
  event Action? Changed;
}

/// <summary>
/// Raised when a compute pool Node rejects or returns a model digest that disagrees with the pinned
/// <see cref="ModelCatalog"/> SHA-256. Never falls back silently or mixes incompatible vectors.
/// </summary>
public sealed class ModelPinMismatchException : Exception
{
  public ModelPinMismatchException(string message)
      : base(message)
  {
  }
}

/// <summary>One upright thumbnail payload for batch <c>library.analyze</c>. Original media files are never placed here.</summary>
public sealed record PoolAnalyzeItem(string Id, byte[] Medium512, byte[]? Large1024 = null);

/// <summary>Pinned model identity and 64-hex SHA-256 digest enforced on every pool request and response.</summary>
public sealed record PoolModelPin(string Id, string Sha256);

/// <summary>Model metadata returned by <c>/v1/pool/analyze</c>.</summary>
public sealed record PoolModelUsed(string Id, string Version, string Sha256, string? Fingerprint = null);

/// <summary>Stage outputs returned for one item from <c>/v1/pool/analyze</c>.</summary>
public sealed record PoolAnalyzeItemResult(string Id, JsonObject Outputs);

/// <summary>Complete batch response from <c>/v1/pool/analyze</c>.</summary>
public sealed record PoolAnalyzeBatchResult(
    IReadOnlyList<PoolAnalyzeItemResult> Results,
    IReadOnlyList<PoolModelUsed> Models,
    IReadOnlyDictionary<string, int> ItemsByNode,
    int FailoverRequeues);

/// <summary>
/// Outcome of a compute-pool batch dispatch. When <see cref="FallbackToLocal"/> is true, a transient pool outage
/// occurred and callers should execute the unfinished items locally in-process via <see cref="ModelRuntime"/>.
/// A deterministic <see cref="ModelPinMismatchException"/> is thrown directly rather than returning fallback.
/// </summary>
public sealed record PoolDispatchOutcome(
    PoolAnalyzeBatchResult? Batch,
    bool FallbackToLocal,
    string? FallbackReason = null,
    bool Paused = false,
    bool LocalWorkerDisabled = false)
{
  public static PoolDispatchOutcome Succeeded(PoolAnalyzeBatchResult batch) => new(batch, false, null, false, false);

  public static PoolDispatchOutcome Fallback(string reason) => new(null, true, reason, false, false);

  public static PoolDispatchOutcome PausedOutcome(string reason) => new(null, false, reason, true, false);

  public static PoolDispatchOutcome LocalWorkerDisabledOutcome(string reason) => new(null, false, reason, false, true);
}

/// <summary>Public status summary of one Node in the compute pool.</summary>
public sealed record PoolNodeSummary(
    string Id,
    bool IsLocal,
    string ComputerName,
    bool Enabled,
    bool Online,
    string State);

/// <summary>Snapshot of <c>GET /v1/pool</c>.</summary>
public sealed record PoolStatusSnapshot(
    string LocalNodeId,
    bool AllowRemoteCompute,
    IReadOnlyList<PoolNodeSummary> Nodes);

/// <summary>
/// Multi-Node compute pool client used by AI pipeline stages. When only <c>This computer</c> is enabled
/// (<see cref="IsRemotePoolActive"/> is false), AI stages run directly in-process via <see cref="ModelRuntime"/>
/// with zero thumbnail HTTP serialization overhead.
/// </summary>
public interface INodeComputePool
{
  /// <summary>
  /// True only when one or more paired non-local <c>Minnex.Node</c> compute Nodes are enabled in the pool.
  /// Returns false when Node is unreachable or only the local machine is enabled.
  /// </summary>
  bool IsRemotePoolActive(CancellationToken cancellationToken = default);

  /// <summary>
  /// Dispatches upright thumbnail batches to <c>POST /v1/pool/analyze</c> with exact SHA-256 <c>ModelPin</c>
  /// enforcement. Throws <see cref="ModelPinMismatchException"/> on digest mismatch; returns
  /// <see cref="PoolDispatchOutcome.FallbackToLocal"/> on transient pool/peer outage.
  /// </summary>
  PoolDispatchOutcome TryAnalyzeBatch(
      IReadOnlyList<PoolAnalyzeItem> items,
      IReadOnlyList<string> stages,
      string lane,
      CancellationToken cancellationToken);
}

/// <summary>
/// Production <see cref="INodeComputePool"/> speaking <c>GET /v1/pool</c> and <c>POST /v1/pool/analyze</c>
/// over <see cref="NodeLink"/>'s local pipe, Unix socket, or HTTP endpoint.
/// </summary>
internal sealed class NodeComputePool : INodeComputePool
{
  public const int MaxBatchItems = 64;
  public const int MaxThumbnailBytes = 8 * 1024 * 1024;

  private static readonly TimeSpan DefaultStatusCacheTtl = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromMinutes(3);
  private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(3);

  private readonly Func<CancellationToken, Task<NodeEndpoint?>> connect;
  private readonly Action<string> lost;
  private readonly TimeSpan statusCacheTtl;
  private readonly TimeSpan requestTimeout;
  private readonly IAiExecutionPolicy? executionPolicy;
  private readonly object statusGate = new();
  private long statusValidUntilTicks;
  private bool cachedRemoteActive;

  public NodeComputePool(
      NodeLink link,
      TimeSpan? statusCacheTtl = null,
      TimeSpan? requestTimeout = null,
      IAiExecutionPolicy? executionPolicy = null)
      : this(
          async ct => (await link.ConnectAsync(ct).ConfigureAwait(false))?.Endpoint,
          link.Lost,
          statusCacheTtl,
          requestTimeout,
          executionPolicy)
  {
    ArgumentNullException.ThrowIfNull(link);
  }

  internal NodeComputePool(
      Func<CancellationToken, Task<NodeEndpoint?>> connect,
      Action<string>? lost = null,
      TimeSpan? statusCacheTtl = null,
      TimeSpan? requestTimeout = null,
      IAiExecutionPolicy? executionPolicy = null)
  {
    this.connect = connect ?? throw new ArgumentNullException(nameof(connect));
    this.lost = lost ?? (_ => { });
    this.statusCacheTtl = statusCacheTtl ?? DefaultStatusCacheTtl;
    this.requestTimeout = requestTimeout ?? DefaultRequestTimeout;
    this.executionPolicy = executionPolicy;
  }

  /// <summary>Maps each <c>library.analyze</c> stage name to its pinned <see cref="ModelCatalog"/> model ids.</summary>
  public static IReadOnlyList<string> StageModelIds(string stage) => stage switch
  {
    "visual" => new[] { ModelCatalog.DefaultImageModelId },
    "sensitivity" => new[] { ModelCatalog.SensitivityDetectorId },
    "copy" => new[] { ModelCatalog.CopyNceId },
    "faces" => new[] { ModelCatalog.YunetFaceDetectorId, ModelCatalog.AuraFaceId, ModelCatalog.FaceLandmarkerId },
    "pets" => new[] { ModelCatalog.YoloxAnimalDetectorId, ModelCatalog.Dinov2SmallId },
    "ocr" => new[] { ModelCatalog.TextDetectorId, ModelCatalog.TextLineOrientationId, ModelCatalog.TextRecognizerId },
    "food" => new[] { ModelCatalog.DefaultImageModelId, ModelCatalog.CalorieKId },
    _ => throw new ArgumentException($"Unknown library.analyze stage '{stage}'.", nameof(stage)),
  };

  /// <summary>Builds exact SHA-256 <see cref="PoolModelPin"/> entries from <see cref="ModelCatalog"/> for the requested stages.</summary>
  public static IReadOnlyDictionary<string, PoolModelPin> BuildModelPins(IReadOnlyList<string> stages)
  {
    ArgumentNullException.ThrowIfNull(stages);
    var pins = new Dictionary<string, PoolModelPin>(StringComparer.Ordinal);
    foreach (var stage in stages)
    {
      foreach (var modelId in StageModelIds(stage))
      {
        if (pins.ContainsKey(modelId))
        {
          continue;
        }

        var definition = ModelCatalog.Find(modelId);
        var pack = definition.Pack ?? throw new InvalidOperationException($"Model '{modelId}' does not declare a pinned pack digest.");
        pins[modelId] = new PoolModelPin(pack.Id, pack.Digest);
      }
    }

    return pins;
  }

  /// <summary>
  /// Verifies that every expected pinned model is present in <paramref name="returnedModels"/> with an exact
  /// matching SHA-256 digest. Throws <see cref="ModelPinMismatchException"/> on any missing or differing digest.
  /// </summary>
  public static void VerifyResponseModels(
      IReadOnlyDictionary<string, PoolModelPin> expectedPins,
      IReadOnlyList<PoolModelUsed> returnedModels)
  {
    ArgumentNullException.ThrowIfNull(expectedPins);
    ArgumentNullException.ThrowIfNull(returnedModels);
    var byId = new Dictionary<string, PoolModelUsed>(StringComparer.Ordinal);
    foreach (var model in returnedModels)
    {
      byId[model.Id] = model;
    }

    foreach (var (modelId, pin) in expectedPins)
    {
      if (!byId.TryGetValue(modelId, out var actual))
      {
        throw new ModelPinMismatchException($"Compute pool response omitted required pinned model '{modelId}' ({pin.Sha256}).");
      }

      if (!string.Equals(actual.Sha256, pin.Sha256, StringComparison.Ordinal))
      {
        throw new ModelPinMismatchException(
            $"Compute pool returned model '{modelId}' with digest '{actual.Sha256}', which does not match pinned SHA-256 '{pin.Sha256}'.");
      }
    }
  }

  /// <summary>Reads normalized upright thumbnail bytes for pool dispatch, rejecting empty or oversized payloads.</summary>
  public static byte[] ReadThumbnailBytes(string tierPath)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(tierPath);
    var info = new FileInfo(tierPath);
    if (!info.Exists)
    {
      throw new FileNotFoundException($"Thumbnail tier does not exist: '{tierPath}'.", tierPath);
    }

    if (info.Length <= 0 || info.Length > MaxThumbnailBytes)
    {
      throw new InvalidDataException($"Thumbnail tier '{tierPath}' size {info.Length} bytes exceeds the {MaxThumbnailBytes}-byte pool limit.");
    }

    return File.ReadAllBytes(tierPath);
  }

  /// <summary>Forces the next <see cref="IsRemotePoolActive"/> check to query <c>GET /v1/pool</c> fresh.</summary>
  public void InvalidateStatusCache()
  {
    lock (statusGate)
    {
      statusValidUntilTicks = 0;
    }
  }

  public bool IsRemotePoolActive(CancellationToken cancellationToken = default)
  {
    if (executionPolicy?.IsLibraryAiPaused == true)
    {
      return false;
    }

    var now = DateTime.UtcNow.Ticks;
    lock (statusGate)
    {
      if (now < statusValidUntilTicks)
      {
        return cachedRemoteActive;
      }
    }

    var active = false;
    try
    {
      var snapshot = GetPoolStatusAsync(cancellationToken).GetAwaiter().GetResult();
      active = snapshot is not null && snapshot.Nodes.Any(node => !node.IsLocal && node.Enabled);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch
    {
      active = false;
    }

    lock (statusGate)
    {
      cachedRemoteActive = active;
      statusValidUntilTicks = DateTime.UtcNow.Ticks + statusCacheTtl.Ticks;
    }

    return active;
  }

  /// <summary>Reads <c>GET /v1/pool</c> from the connected local Minnex.Node; returns null when Node is unreachable.</summary>
  public async Task<PoolStatusSnapshot?> GetPoolStatusAsync(CancellationToken cancellationToken)
  {
    var endpoint = await connect(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return null;
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, StatusTimeout);
      using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/pool");
      request.Headers.Accept.ParseAdd("application/json");
      using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
      if (!response.IsSuccessStatusCode)
      {
        return null;
      }

      var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
      return ParsePoolStatus(JsonNode.Parse(text) as JsonObject);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException or JsonException)
    {
      return null;
    }
  }

  public PoolDispatchOutcome TryAnalyzeBatch(
      IReadOnlyList<PoolAnalyzeItem> items,
      IReadOnlyList<string> stages,
      string lane,
      CancellationToken cancellationToken) =>
      TryAnalyzeBatchAsync(items, stages, lane, cancellationToken).GetAwaiter().GetResult();

  private PoolDispatchOutcome FallbackOrStop(string reason)
  {
    if (executionPolicy?.IsLibraryAiPaused == true)
    {
      return PoolDispatchOutcome.PausedOutcome(executionPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library.");
    }

    if (executionPolicy?.IsLocalWorkerEnabled == false)
    {
      return PoolDispatchOutcome.LocalWorkerDisabledOutcome("This computer is turned off for AI jobs; refusing local fallback.");
    }

    return PoolDispatchOutcome.Fallback(reason);
  }

  public async Task<PoolDispatchOutcome> TryAnalyzeBatchAsync(
      IReadOnlyList<PoolAnalyzeItem> items,
      IReadOnlyList<string> stages,
      string lane,
      CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(items);
    ArgumentNullException.ThrowIfNull(stages);
    if (executionPolicy?.IsLibraryAiPaused == true)
    {
      return PoolDispatchOutcome.PausedOutcome(executionPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library.");
    }

    if (items.Count == 0)
    {
      return PoolDispatchOutcome.Succeeded(new PoolAnalyzeBatchResult(
          Array.Empty<PoolAnalyzeItemResult>(),
          Array.Empty<PoolModelUsed>(),
          new Dictionary<string, int>(StringComparer.Ordinal),
          0));
    }

    if (stages.Count == 0)
    {
      throw new ArgumentException("At least one library.analyze stage is required.", nameof(stages));
    }

    ValidateItems(items);
    var pins = BuildModelPins(stages);
    var endpoint = await connect(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      InvalidateStatusCache();
      return FallbackOrStop("Minnex Node is not reachable.");
    }

    var allResults = new List<PoolAnalyzeItemResult>(items.Count);
    var modelsById = new Dictionary<string, PoolModelUsed>(StringComparer.Ordinal);
    var itemsByNode = new Dictionary<string, int>(StringComparer.Ordinal);
    var totalFailoverRequeues = 0;

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, requestTimeout);
      for (var offset = 0; offset < items.Count; offset += MaxBatchItems)
      {
        if (executionPolicy?.IsLibraryAiPaused == true)
        {
          return PoolDispatchOutcome.PausedOutcome(executionPolicy.LibraryAiPauseReason ?? "AI jobs are paused for this library.");
        }

        var count = Math.Min(MaxBatchItems, items.Count - offset);
        var chunk = items.Skip(offset).Take(count).ToArray();
        var payload = SerializeRequest(chunk, stages, pins, lane);
        using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload))
        {
          Headers = { ContentType = new MediaTypeHeaderValue("application/json") },
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/pool/analyze") { Content = content };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var bodyText = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JsonObject? body = null;
        try
        {
          body = JsonNode.Parse(bodyText) as JsonObject;
        }
        catch (JsonException)
        {
        }

        if (!response.IsSuccessStatusCode)
        {
          var status = (int)response.StatusCode;
          var code = ReadErrorCode(body);
          var message = NodeJobs.ErrorMessage(body) ?? $"Minnex Node /v1/pool/analyze returned HTTP {status}.";
          if (status == (int)HttpStatusCode.Conflict || string.Equals(code, "model_mismatch", StringComparison.Ordinal))
          {
            throw new ModelPinMismatchException(message);
          }

          InvalidateStatusCache();
          return FallbackOrStop(message);
        }

        var parsed = ParseBatchResponse(body);
        VerifyResponseModels(pins, parsed.Models);

        if (parsed.Results.Count != chunk.Length)
        {
          InvalidateStatusCache();
          return FallbackOrStop(
              $"Minnex Node returned {parsed.Results.Count} results for {chunk.Length} items.");
        }

        allResults.AddRange(parsed.Results);
        foreach (var model in parsed.Models)
        {
          modelsById[model.Id] = model;
        }

        foreach (var (nodeId, nodeCount) in parsed.ItemsByNode)
        {
          itemsByNode[nodeId] = itemsByNode.GetValueOrDefault(nodeId) + nodeCount;
        }

        totalFailoverRequeues += parsed.FailoverRequeues;
      }

      return PoolDispatchOutcome.Succeeded(new PoolAnalyzeBatchResult(
          allResults,
          modelsById.Values.ToArray(),
          itemsByNode,
          totalFailoverRequeues));
    }
    catch (ModelPinMismatchException)
    {
      throw;
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException or JsonException or InvalidDataException)
    {
      InvalidateStatusCache();
      lost($"Minnex Node compute pool call failed: {ex.Message}");
      return FallbackOrStop(ex.Message);
    }
  }

  private static void ValidateItems(IReadOnlyList<PoolAnalyzeItem> items)
  {
    foreach (var item in items)
    {
      if (string.IsNullOrWhiteSpace(item.Id))
      {
        throw new ArgumentException("Every pool item requires a non-empty id.", nameof(items));
      }

      if (item.Medium512 is null || item.Medium512.Length == 0 || item.Medium512.Length > MaxThumbnailBytes)
      {
        throw new InvalidDataException($"Pool item '{item.Id}' medium512 thumbnail must be between 1 and {MaxThumbnailBytes} bytes.");
      }

      if (item.Large1024 is { Length: 0 or > MaxThumbnailBytes })
      {
        throw new InvalidDataException($"Pool item '{item.Id}' large1024 thumbnail must be between 1 and {MaxThumbnailBytes} bytes.");
      }
    }
  }

  private static JsonObject SerializeRequest(
      IReadOnlyList<PoolAnalyzeItem> items,
      IReadOnlyList<string> stages,
      IReadOnlyDictionary<string, PoolModelPin> pins,
      string lane)
  {
    var itemsArr = new JsonArray();
    foreach (var item in items)
    {
      var obj = new JsonObject
      {
        ["id"] = item.Id,
        ["medium512"] = Convert.ToBase64String(item.Medium512),
      };
      if (item.Large1024 is not null)
      {
        obj["large1024"] = Convert.ToBase64String(item.Large1024);
      }

      itemsArr.Add(obj);
    }

    var pinsObj = new JsonObject();
    foreach (var (key, pin) in pins)
    {
      pinsObj[key] = new JsonObject
      {
        ["id"] = pin.Id,
        ["sha256"] = pin.Sha256,
      };
    }

    return new JsonObject
    {
      ["sourceApp"] = "photos",
      ["dataCategory"] = DataCategories.MediaVision,
      ["items"] = itemsArr,
      ["stages"] = new JsonArray(stages.Select(stage => (JsonNode?)JsonValue.Create(stage)).ToArray()),
      ["modelPins"] = pinsObj,
      ["lane"] = string.IsNullOrWhiteSpace(lane) ? "background" : lane,
    };
  }

  private static PoolStatusSnapshot? ParsePoolStatus(JsonObject? body)
  {
    if (body is null || body["nodes"] is not JsonArray nodesArr)
    {
      return null;
    }

    var nodes = new List<PoolNodeSummary>(nodesArr.Count);
    foreach (var entry in nodesArr)
    {
      if (entry is not JsonObject obj)
      {
        continue;
      }

      nodes.Add(new PoolNodeSummary(
          (string?)obj["id"] ?? string.Empty,
          obj["isLocal"]?.GetValue<bool>() ?? false,
          (string?)obj["computerName"] ?? string.Empty,
          obj["enabled"]?.GetValue<bool>() ?? false,
          obj["online"]?.GetValue<bool>() ?? false,
          (string?)obj["state"] ?? string.Empty));
    }

    return new PoolStatusSnapshot(
        (string?)body["localNodeId"] ?? "local",
        body["allowRemoteCompute"]?.GetValue<bool>() ?? false,
        nodes);
  }

  private static PoolAnalyzeBatchResult ParseBatchResponse(JsonObject? body)
  {
    if (body is null)
    {
      throw new InvalidDataException("Minnex Node /v1/pool/analyze returned an empty body.");
    }

    if (body["results"] is not JsonArray resultsArr)
    {
      throw new InvalidDataException("Minnex Node /v1/pool/analyze response is missing results.");
    }

    if (body["models"] is not JsonArray modelsArr)
    {
      throw new InvalidDataException("Minnex Node /v1/pool/analyze response is missing models.");
    }

    var results = new List<PoolAnalyzeItemResult>(resultsArr.Count);
    var seenIds = new HashSet<string>(StringComparer.Ordinal);
    foreach (var entry in resultsArr)
    {
      if (entry is not JsonObject obj || (string?)obj["id"] is not { Length: > 0 } id)
      {
        throw new InvalidDataException("Minnex Node /v1/pool/analyze result entry is missing id.");
      }

      if (!seenIds.Add(id))
      {
        throw new InvalidDataException($"Minnex Node /v1/pool/analyze returned duplicate result id '{id}'.");
      }

      var outputs = obj["outputs"] is JsonObject o ? (JsonObject)o.DeepClone() : new JsonObject();
      results.Add(new PoolAnalyzeItemResult(id, outputs));
    }

    var models = new List<PoolModelUsed>(modelsArr.Count);
    foreach (var entry in modelsArr)
    {
      if (entry is not JsonObject obj)
      {
        throw new InvalidDataException("Minnex Node /v1/pool/analyze model entry must be an object.");
      }

      models.Add(new PoolModelUsed(
          (string?)obj["id"] ?? string.Empty,
          (string?)obj["version"] ?? string.Empty,
          (string?)obj["sha256"] ?? string.Empty,
          (string?)obj["fingerprint"]));
    }

    var itemsByNode = new Dictionary<string, int>(StringComparer.Ordinal);
    if (body["itemsByNode"] is JsonObject byNodeObj)
    {
      foreach (var (nodeId, nodeVal) in byNodeObj)
      {
        if (nodeVal is JsonValue v && v.TryGetValue<int>(out var count))
        {
          itemsByNode[nodeId] = count;
        }
      }
    }

    var failoverRequeues = body["failoverRequeues"] is JsonValue fv && fv.TryGetValue<int>(out var requeues) ? requeues : 0;
    return new PoolAnalyzeBatchResult(results, models, itemsByNode, failoverRequeues);
  }

  private static string? ReadErrorCode(JsonObject? body)
  {
    if (body is null)
    {
      return null;
    }

    if (body["error"] is JsonObject inner && NodeJobs.Text(inner["code"]) is { } innerCode)
    {
      return innerCode;
    }

    return NodeJobs.Text(body["code"]);
  }
}

/// <summary>Parses stage-specific outputs returned by <c>/v1/pool/analyze</c> into exact sidecar domain types.</summary>
internal static class PoolOutputParser
{
  public static float[]? ReadVisualEmbedding(JsonObject outputs)
  {
    var embedding = outputs["visual"]?["embedding"] as JsonObject;
    var first = (embedding?["vectors"] as JsonArray)?.FirstOrDefault() as JsonArray;
    return ReadFloatArray(first);
  }

  public static double? ReadSensitivityScore(JsonObject outputs)
  {
    var scoreNode = outputs["sensitivity"]?["score"];
    return scoreNode is JsonValue value && value.TryGetValue<double>(out var score) ? score : null;
  }

  public static float[]? ReadCopyDescriptor(JsonObject outputs) =>
      ReadFloatArray(outputs["copy"]?["descriptor"] as JsonArray);

  public static IReadOnlyList<DetectedFace>? ReadFaces(JsonObject outputs, FacePicture picture, double pixelScale)
  {
    var facesObj = outputs["faces"] as JsonObject;
    JsonArray? facesArr = null;
    if (facesObj?["results"] is JsonArray resultsArr && resultsArr.FirstOrDefault() is JsonObject firstResult)
    {
      facesArr = firstResult["faces"] as JsonArray;
    }
    else
    {
      facesArr = facesObj?["faces"] as JsonArray;
    }

    if (facesArr is null)
    {
      return null;
    }

    var width = Math.Max(1, picture.Width);
    var height = Math.Max(1, picture.Height);
    var faces = new List<DetectedFace>(facesArr.Count);
    foreach (var entry in facesArr)
    {
      if (entry is not JsonObject faceObj)
      {
        return null;
      }

      FaceBox box;
      if (faceObj["normalizedBox"] is JsonArray normBox && normBox.Count == 4)
      {
        if (!TryReadDouble(normBox[0], out var cx)
            || !TryReadDouble(normBox[1], out var cy)
            || !TryReadDouble(normBox[2], out var bw)
            || !TryReadDouble(normBox[3], out var bh)
            || bw <= 0
            || bh <= 0)
        {
          return null;
        }

        box = new FaceBox(cx, cy, bw, bh);
      }
      else if (faceObj["box"] is JsonArray pixelBox && pixelBox.Count == 4)
      {
        if (!TryReadDouble(pixelBox[0], out var rawLeft)
            || !TryReadDouble(pixelBox[1], out var rawTop)
            || !TryReadDouble(pixelBox[2], out var rawW)
            || !TryReadDouble(pixelBox[3], out var rawH)
            || rawW <= 0
            || rawH <= 0)
        {
          return null;
        }

        var left = rawLeft / width;
        var top = rawTop / height;
        var bw = rawW / width;
        var bh = rawH / height;
        box = new FaceBox(left + (bw / 2.0), top + (bh / 2.0), bw, bh);
      }
      else
      {
        return null;
      }

      var landmarks = new float[10];
      var pixelLandmarks = new float[10];
      if (faceObj["normalizedLandmarks"] is JsonArray normLm && normLm.Count == 10)
      {
        for (var i = 0; i < 10; i++)
        {
          if (!TryReadDouble(normLm[i], out var coord))
          {
            return null;
          }

          landmarks[i] = (float)coord;
          pixelLandmarks[i] = i % 2 == 0 ? landmarks[i] * width : landmarks[i] * height;
        }
      }
      else if (faceObj["landmarks"] is JsonArray lmArr && lmArr.Count == 5)
      {
        for (var i = 0; i < 5; i++)
        {
          if (lmArr[i] is not JsonArray pt || pt.Count < 2
              || !TryReadDouble(pt[0], out var pxXVal)
              || !TryReadDouble(pt[1], out var pxYVal))
          {
            return null;
          }

          var pxX = (float)pxXVal;
          var pxY = (float)pxYVal;
          pixelLandmarks[i * 2] = pxX;
          pixelLandmarks[(i * 2) + 1] = pxY;
          landmarks[i * 2] = pxX / width;
          landmarks[(i * 2) + 1] = pxY / height;
        }
      }
      else
      {
        return null;
      }

      var vector = ReadFloatArray(faceObj["vector"] as JsonArray);
      if (vector is null || vector.Length == 0)
      {
        return null;
      }

      if (!TryReadDouble(faceObj["score"], out var score))
      {
        return null;
      }

      var px = faceObj["px"] is JsonValue pxVal && pxVal.TryGetValue<int>(out var exactPx) && exactPx > 0
          ? exactPx
          : (int)Math.Round(Math.Min(box.Width * width, box.Height * height), MidpointRounding.ToEven);
      int sharpness;
      if (faceObj["sharpness"] is JsonValue sharpVal && sharpVal.TryGetValue<int>(out var exactSharp) && exactSharp >= 0)
      {
        sharpness = exactSharp;
      }
      else
      {
        var crop = FaceAlignment.Warp(picture, FaceAlignment.EstimateSimilarity(pixelLandmarks));
        sharpness = (int)Math.Round(FaceAlignment.Sharpness(crop), MidpointRounding.ToEven);
      }

      var yaw = faceObj["yaw"] is JsonValue yawVal && yawVal.TryGetValue<double>(out var exactYaw) && double.IsFinite(exactYaw)
          ? exactYaw
          : FaceAlignment.Yaw(pixelLandmarks);

      faces.Add(new DetectedFace(box, landmarks, px, score, sharpness, yaw, vector));
    }

    return faces;
  }

  public static (IReadOnlyList<Animal> Animals, IReadOnlyList<AnimalBox> Persons)? ReadPets(JsonObject outputs)
  {
    if (outputs["pets"] is not JsonObject petsObj || petsObj["animals"] is not JsonArray animalsArr)
    {
      return null;
    }

    var animals = new List<Animal>(animalsArr.Count);
    foreach (var entry in animalsArr)
    {
      if (entry is not JsonObject obj || obj["box"] is not JsonObject boxObj)
      {
        return null;
      }

      var speciesText = (string?)obj["species"];
      AnimalSpecies species;
      if (string.Equals(speciesText, "cat", StringComparison.OrdinalIgnoreCase))
      {
        species = AnimalSpecies.Cat;
      }
      else if (string.Equals(speciesText, "dog", StringComparison.OrdinalIgnoreCase))
      {
        species = AnimalSpecies.Dog;
      }
      else
      {
        return null;
      }

      if (!TryReadDouble(obj["score"], out var scoreVal)
          || !TryReadDouble(boxObj["x"], out var bx)
          || !TryReadDouble(boxObj["y"], out var by)
          || !TryReadDouble(boxObj["width"], out var bw)
          || !TryReadDouble(boxObj["height"], out var bh)
          || bw <= 0
          || bh <= 0)
      {
        return null;
      }

      var box = new AnimalBox((float)bx, (float)by, (float)bw, (float)bh);
      var embedding = ReadFloatArray(obj["embedding"] as JsonArray);
      if (embedding is null || embedding.Length != PetSchema.EmbeddingValues)
      {
        return null;
      }

      animals.Add(new Animal(species, (float)scoreVal, box, embedding));
    }

    var persons = new List<AnimalBox>();
    if (petsObj["persons"] is JsonNode personsNode)
    {
      if (personsNode is not JsonArray personsArr)
      {
        return null;
      }

      foreach (var entry in personsArr)
      {
        if (entry is not JsonObject pObj
            || !TryReadDouble(pObj["x"], out var px)
            || !TryReadDouble(pObj["y"], out var py)
            || !TryReadDouble(pObj["width"], out var pw)
            || !TryReadDouble(pObj["height"], out var ph)
            || pw <= 0
            || ph <= 0)
        {
          return null;
        }

        persons.Add(new AnimalBox((float)px, (float)py, (float)pw, (float)ph));
      }
    }

    return (animals, persons);
  }

  public static (string? Text, double? Angle)? ReadOcr(JsonObject outputs)
  {
    if (outputs["ocr"] is not JsonObject ocrObj)
    {
      return null;
    }

    JsonObject? first = null;
    if (ocrObj["results"] is JsonArray resultsArr)
    {
      first = resultsArr.FirstOrDefault() as JsonObject;
    }
    else
    {
      first = ocrObj;
    }

    if (first is null)
    {
      return null;
    }

    string? text = null;
    var hasLines = first.ContainsKey("lines");
    var hasText = first.ContainsKey("text");
    if (!hasLines && !hasText)
    {
      return null;
    }

    if (hasLines)
    {
      if (first["lines"] is not JsonArray linesArr)
      {
        return null;
      }

      var parts = new List<string>(linesArr.Count);
      foreach (var lineNode in linesArr)
      {
        string? lineText;
        if (lineNode is JsonObject lo)
        {
          if (lo["text"] is not JsonValue ltv || !ltv.TryGetValue<string>(out lineText))
          {
            return null;
          }
        }
        else if (lineNode is JsonValue lv && lv.TryGetValue<string>(out var rawLine))
        {
          lineText = rawLine;
        }
        else
        {
          return null;
        }

        var trimmed = lineText.Trim();
        if (!string.IsNullOrEmpty(trimmed))
        {
          parts.Add(trimmed);
        }
      }

      text = parts.Count == 0 ? null : string.Join("\n", parts);
    }
    else
    {
      if (first["text"] is not JsonValue tv || !tv.TryGetValue<string>(out var rawText))
      {
        return null;
      }

      var trimmed = rawText.Trim();
      text = trimmed.Length == 0 ? null : trimmed;
    }

    double? angle = null;
    if (first.ContainsKey("angle") && first["angle"] is not null)
    {
      if (!TryReadDouble(first["angle"], out var angleVal))
      {
        return null;
      }

      angle = angleVal;
    }

    return (text, angle);
  }

  private static float[]? ReadFloatArray(JsonArray? array)
  {
    if (array is null)
    {
      return null;
    }

    var values = new float[array.Count];
    for (var i = 0; i < array.Count; i++)
    {
      if (array[i] is not JsonValue v || !v.TryGetValue<float>(out var f) || !float.IsFinite(f))
      {
        return null;
      }

      values[i] = f;
    }

    return values;
  }

  private static bool TryReadDouble(JsonNode? node, out double value)
  {
    if (node is JsonValue v && v.TryGetValue<double>(out var parsed) && double.IsFinite(parsed))
    {
      value = parsed;
      return true;
    }

    value = 0d;
    return false;
  }
}
