using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Minnex.Node.Client;

namespace Minnex.Photos.Sidecar;

/// <summary>Model advertised by an external OpenAI-compatible inference engine registered in Minnex.Node.</summary>
public sealed record InferenceBackendModel(
    string Id,
    IReadOnlyList<string> Capabilities);

/// <summary>
/// Sanitized view of an external OpenAI-compatible inference backend registered in Minnex.Node.
/// Stored API keys are never represented or echoed here; <see cref="HasKey"/> indicates credential presence only.
/// </summary>
public sealed record InferenceBackendItem(
    string Id,
    string Type,
    string Url,
    string Label,
    bool Local,
    string State,
    IReadOnlyList<InferenceBackendModel> Models,
    long Concurrency,
    string? ConcurrencyFrom,
    bool HasKey,
    string? LastProbeAt);

/// <summary>One local OpenAI-compatible inference server detected on ports 11434, 1234, 8080, or 8000.</summary>
public sealed record DiscoveredInferenceBackend(
    string Url,
    string Type,
    string SuggestedLabel,
    bool AlreadyAdded,
    IReadOnlyList<InferenceBackendModel> Models);

/// <summary>Secondary server target sharing calls on a function route.</summary>
public sealed record InferenceRouteTarget(
    string Backend,
    string Model,
    long? Concurrency = null);

/// <summary>Routing configuration for the default route or one registered function (<c>auto</c> or <c>url</c>).</summary>
public sealed record InferenceRouteInfo(
    string Kind,
    string? Backend = null,
    string? Model = null,
    long? Concurrency = null,
    IReadOnlyList<InferenceRouteTarget>? Also = null);

/// <summary>State and active route of one function registered with Minnex.Node (such as <c>photos.food-reading</c>).</summary>
public sealed record InferenceFunctionInfo(
    string Id,
    string App,
    IReadOnlyList<string> Capabilities,
    string Lane,
    string RunsIn,
    InferenceRouteInfo Route,
    string State,
    string? Reason);

/// <summary>Complete routing table returned by Minnex.Node <c>/v1/routes</c>.</summary>
public sealed record InferenceRoutesSnapshot(
    InferenceRouteInfo Default,
    IReadOnlyDictionary<string, InferenceRouteInfo> Functions);

/// <summary>Snapshot of external inference backends, registered functions, and routes for Settings -&gt; AI &amp; models.</summary>
public sealed record InferenceEnginesSnapshot(
    bool Reachable,
    string NodeState,
    string? Problem,
    IReadOnlyList<InferenceBackendItem> Items,
    IReadOnlyList<InferenceFunctionInfo> Functions,
    InferenceRoutesSnapshot Routes)
{
  public static InferenceEnginesSnapshot Offline(string nodeState, string problem) => new(
      Reachable: false,
      NodeState: nodeState,
      Problem: problem,
      Items: Array.Empty<InferenceBackendItem>(),
      Functions: Array.Empty<InferenceFunctionInfo>(),
      Routes: new InferenceRoutesSnapshot(
          new InferenceRouteInfo("auto"),
          new Dictionary<string, InferenceRouteInfo>(StringComparer.Ordinal)));
}

/// <summary>Request payload to register an OpenAI-compatible inference server in Minnex.Node.</summary>
public sealed record AddInferenceBackendInput(
    string? Url,
    string? Type = null,
    string? Label = null,
    string? ApiKey = null,
    long? Concurrency = null);

/// <summary>Route payload submitted to <c>PUT /api/app/setup/routes</c>.</summary>
public sealed record InferenceRouteInput(
    string? Kind,
    string? Backend = null,
    string? Model = null,
    long? Concurrency = null,
    IReadOnlyList<InferenceRouteTarget>? Also = null);

/// <summary>Request payload updating either a single function route or the complete Minnex.Node routing table.</summary>
public sealed record UpdateInferenceRoutesInput(
    string? FunctionId = null,
    InferenceRouteInput? Route = null,
    InferenceRouteInput? Default = null,
    Dictionary<string, InferenceRouteInput>? Functions = null);

/// <summary>Seam over Minnex.Node backend discovery, registration, removal, and function routing.</summary>
public interface IInferenceEngineManager
{
  Task<InferenceEnginesSnapshot> GetSnapshotAsync(CancellationToken cancellationToken);

  Task<(int StatusCode, object Body)> DiscoverAsync(CancellationToken cancellationToken);

  Task<(int StatusCode, object Body)> AddBackendAsync(AddInferenceBackendInput input, CancellationToken cancellationToken);

  Task<(int StatusCode, object Body)> RemoveBackendAsync(string backendId, CancellationToken cancellationToken);

  Task<(int StatusCode, object Body)> UpdateRoutesAsync(UpdateInferenceRoutesInput input, CancellationToken cancellationToken);
}

/// <summary>
/// Proxies Minnex.Node <c>/v1/backends</c>, <c>/v1/backends/discover</c>, <c>/v1/functions</c>, and <c>/v1/routes</c>
/// with strict boundary validation, bounded response reads, and guaranteed API-key non-echo.
/// </summary>
internal sealed partial class NodeInferenceEngineManager : IInferenceEngineManager
{
  public const string DefaultVlmFunctionId = $"{NodeLink.AppId}.{NodeLink.FoodReading}";
  public const int MaxUrlLength = 512;
  public const int MaxLabelLength = 80;
  public const int MaxApiKeyLength = 4096;
  public const long MaxConcurrency = 256;
  public const int MaxNodeResponseBytes = 1_048_576;

  private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan DiscoverTimeout = TimeSpan.FromSeconds(10);
  private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

  private readonly Func<CancellationToken, Task<(NodeEndpoint? Endpoint, string NodeState, string? Problem)>> probeRead;
  private readonly Func<CancellationToken, Task<(NodeEndpoint? Endpoint, string? Problem)>> connectWrite;
  private readonly int maxResponseBytes;

  public NodeInferenceEngineManager(NodeLink nodeLink, bool useNode, int maxResponseBytes = MaxNodeResponseBytes)
  {
    ArgumentNullException.ThrowIfNull(nodeLink);
    this.maxResponseBytes = maxResponseBytes;
    if (!useNode)
    {
      probeRead = _ => Task.FromResult<(NodeEndpoint?, string, string?)>((null, NodePacks.Off, "Minnex Node is disabled in this run."));
      connectWrite = _ => Task.FromResult<(NodeEndpoint?, string?)>((null, "Minnex Node is disabled in this run."));
      return;
    }

    probeRead = ProbeLocalNodeAsync;
    connectWrite = async ct =>
    {
      var api = await nodeLink.ConnectAsync(ct).ConfigureAwait(false);
      return api is not null
          ? (api.Endpoint, null)
          : (null, nodeLink.Problem ?? "Minnex Node is not running.");
    };
  }

  internal NodeInferenceEngineManager(
      Func<CancellationToken, Task<NodeEndpoint?>> connectEndpoint,
      string? offlineProblem = null,
      int maxResponseBytes = MaxNodeResponseBytes)
  {
    ArgumentNullException.ThrowIfNull(connectEndpoint);
    this.maxResponseBytes = maxResponseBytes;
    var message = offlineProblem ?? "Minnex Node is not running.";
    probeRead = async ct =>
    {
      var ep = await connectEndpoint(ct).ConfigureAwait(false);
      return ep is not null ? (ep, NodePacks.Running, null) : (null, NodePacks.NotRunning, message);
    };
    connectWrite = async ct =>
    {
      var ep = await connectEndpoint(ct).ConfigureAwait(false);
      return ep is not null ? (ep, null) : (null, message);
    };
  }

  [GeneratedRegex(@"^[a-z][a-z0-9]*\.[a-z][a-z0-9-]*$", RegexOptions.CultureInvariant)]
  private static partial Regex FunctionIdPattern();

  public static bool TryValidateBackendUrl(
      string? rawUrl,
      out string normalizedUrl,
      out Uri? parsedUri,
      out string errorMessage)
  {
    normalizedUrl = string.Empty;
    parsedUri = null;
    var trimmed = rawUrl?.Trim() ?? string.Empty;
    if (trimmed.Length == 0)
    {
      errorMessage = "Enter a server URL, such as http://127.0.0.1:11434/v1.";
      return false;
    }

    if (trimmed.Length > MaxUrlLength || trimmed.Any(char.IsControl))
    {
      errorMessage = $"Server URL must be a valid http:// or https:// address of at most {MaxUrlLength} characters.";
      return false;
    }

    if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
        || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        || string.IsNullOrWhiteSpace(uri.Host))
    {
      errorMessage = "Enter a valid http:// or https:// server URL, such as http://127.0.0.1:11434/v1.";
      return false;
    }

    if (!string.IsNullOrEmpty(uri.UserInfo))
    {
      errorMessage = "Do not include credentials in the server URL. Enter the API key in the API key field instead.";
      return false;
    }

    if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
    {
      errorMessage = "Server URL must not include a query string or fragment.";
      return false;
    }

    parsedUri = uri;
    normalizedUrl = trimmed.TrimEnd('/');
    if (uri.AbsolutePath == "/")
    {
      normalizedUrl = $"{uri.Scheme}://{uri.Authority}";
    }

    errorMessage = string.Empty;
    return true;
  }

  public static string SuggestServerLabel(Uri uri) => uri.Port switch
  {
    11434 => "Ollama",
    1234 => "LM Studio",
    8080 => "llama.cpp",
    8000 => "vLLM",
    _ => uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}",
  };

  public static bool TryValidateAddInput(
      AddInferenceBackendInput? input,
      out string normalizedUrl,
      out string normalizedType,
      out string normalizedLabel,
      out string? normalizedApiKey,
      out long? concurrency,
      out string errorCode,
      out string errorField,
      out string errorMessage)
  {
    normalizedUrl = string.Empty;
    normalizedType = "openai";
    normalizedLabel = string.Empty;
    normalizedApiKey = null;
    concurrency = null;
    errorCode = string.Empty;
    errorField = string.Empty;
    errorMessage = string.Empty;

    if (input is null)
    {
      errorCode = "invalid_input";
      errorField = "url";
      errorMessage = "Provide a server URL to add an inference server.";
      return false;
    }

    if (!TryValidateBackendUrl(input.Url, out normalizedUrl, out var uri, out var urlError))
    {
      errorCode = "invalid_backend_url";
      errorField = "url";
      errorMessage = urlError;
      return false;
    }

    var rawType = string.IsNullOrWhiteSpace(input.Type) ? "openai" : input.Type.Trim();
    if (!string.Equals(rawType, "openai", StringComparison.Ordinal))
    {
      errorCode = "invalid_backend_type";
      errorField = "type";
      errorMessage = $"Unsupported backend type '{rawType}'. Only OpenAI-compatible ('openai') servers are supported.";
      return false;
    }

    normalizedType = "openai";

    var cleanLabel = string.IsNullOrWhiteSpace(input.Label) ? SuggestServerLabel(uri!) : input.Label.Trim();
    if (cleanLabel.Length > MaxLabelLength || cleanLabel.Any(char.IsControl))
    {
      errorCode = "invalid_label";
      errorField = "label";
      errorMessage = $"Display name must be 1 to {MaxLabelLength} printable characters.";
      return false;
    }

    normalizedLabel = cleanLabel;

    if (!string.IsNullOrWhiteSpace(input.ApiKey))
    {
      var trimmedKey = input.ApiKey.Trim();
      if (trimmedKey.Length > MaxApiKeyLength || trimmedKey.Any(ch => ch is '\r' or '\n' or '\0'))
      {
        errorCode = "invalid_api_key";
        errorField = "apiKey";
        errorMessage = "API key contains invalid control characters or exceeds the maximum length.";
        return false;
      }

      normalizedApiKey = trimmedKey;
    }

    if (input.Concurrency is { } limit)
    {
      if (limit < 1 || limit > MaxConcurrency)
      {
        errorCode = "invalid_concurrency";
        errorField = "concurrency";
        errorMessage = $"Concurrency limit must be between 1 and {MaxConcurrency}.";
        return false;
      }

      concurrency = limit;
    }

    return true;
  }

  public async Task<InferenceEnginesSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
  {
    var (endpoint, nodeState, problem) = await probeRead(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return InferenceEnginesSnapshot.Offline(nodeState, problem ?? "Minnex Node is not running.");
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, ReadTimeout);
      return await ReadSnapshotFromClientAsync(http, cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (InvalidDataException)
    {
      throw;
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      return InferenceEnginesSnapshot.Offline(NodePacks.NotAnswering, $"Minnex Node did not answer: {ex.Message}");
    }
  }

  public async Task<(int StatusCode, object Body)> DiscoverAsync(CancellationToken cancellationToken)
  {
    var (endpoint, problem) = await connectWrite(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return ErrorResponse(
          StatusCodes.Status503ServiceUnavailable,
          "node_unavailable",
          problem ?? "Minnex Node is not running. Start Minnex Node to scan for local inference servers.");
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, DiscoverTimeout);
      var (discStatus, discObj) = await SendNodeJsonAsync(http, HttpMethod.Post, "/v1/backends/discover", null, cancellationToken).ConfigureAwait(false);
      if (discStatus != StatusCodes.Status200OK || discObj is null)
      {
        return MapNodeFailure(discStatus, discObj, "Minnex Node could not scan local inference ports.");
      }

      var snapshot = await ReadSnapshotFromClientAsync(http, cancellationToken).ConfigureAwait(false);
      var configuredUrls = snapshot.Items
          .Select(item => NormalizeComparableUrl(item.Url))
          .ToHashSet(StringComparer.OrdinalIgnoreCase);

      var itemsArr = discObj["items"] as JsonArray
          ?? throw new InvalidDataException("Minnex Node /v1/backends/discover response is missing an 'items' array.");
      var discovered = new List<DiscoveredInferenceBackend>(itemsArr.Count);
      foreach (var entry in itemsArr)
      {
        if (entry is not JsonObject obj)
        {
          throw new InvalidDataException("Minnex Node /v1/backends/discover item must be a JSON object.");
        }

        var url = RequireNonEmptyString(obj, "url", "/v1/backends/discover");
        var type = RequireNonEmptyString(obj, "type", "/v1/backends/discover");
        var models = ParseModelsArray(obj["models"], "/v1/backends/discover");
        var label = Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            ? SuggestServerLabel(parsed)
            : "Local server";
        var alreadyAdded = configuredUrls.Contains(NormalizeComparableUrl(url));
        discovered.Add(new DiscoveredInferenceBackend(url, type, label, alreadyAdded, models));
      }

      return (StatusCodes.Status200OK, new
      {
        reachable = true,
        items = discovered,
        backends = snapshot,
      });
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (InvalidDataException ex)
    {
      return ErrorResponse(StatusCodes.Status502BadGateway, "invalid_node_response", ex.Message);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      return ErrorResponse(StatusCodes.Status503ServiceUnavailable, "node_unavailable", $"Could not reach Minnex Node: {ex.Message}");
    }
  }

  public async Task<(int StatusCode, object Body)> AddBackendAsync(AddInferenceBackendInput input, CancellationToken cancellationToken)
  {
    if (!TryValidateAddInput(
        input,
        out var normalizedUrl,
        out var normalizedType,
        out var normalizedLabel,
        out var normalizedApiKey,
        out var concurrency,
        out var errorCode,
        out var errorField,
        out var errorMessage))
    {
      return ErrorResponse(StatusCodes.Status400BadRequest, errorCode, errorMessage, field: errorField);
    }

    var (endpoint, problem) = await connectWrite(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return ErrorResponse(
          StatusCodes.Status503ServiceUnavailable,
          "node_unavailable",
          problem ?? "Minnex Node is not running. Start Minnex Node before adding an inference server.");
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, WriteTimeout);
      var payload = new JsonObject
      {
        ["url"] = normalizedUrl,
        ["type"] = normalizedType,
        ["label"] = normalizedLabel,
      };
      if (normalizedApiKey is not null)
      {
        payload["apiKey"] = normalizedApiKey;
      }

      if (concurrency is { } limit)
      {
        payload["concurrency"] = limit;
      }

      var (status, body) = await SendNodeJsonAsync(http, HttpMethod.Post, "/v1/backends", payload, cancellationToken).ConfigureAwait(false);
      if (status is not (StatusCodes.Status201Created or StatusCodes.Status200OK) || body is null)
      {
        return MapNodeFailure(status, body, "Minnex Node rejected the inference server.");
      }

      var created = ParseBackendObject(body, "/v1/backends");
      var snapshot = await ReadSnapshotFromClientAsync(http, cancellationToken).ConfigureAwait(false);
      return (StatusCodes.Status201Created, new
      {
        backend = created,
        backends = snapshot,
      });
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (InvalidDataException ex)
    {
      return ErrorResponse(StatusCodes.Status502BadGateway, "invalid_node_response", ex.Message);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      return ErrorResponse(StatusCodes.Status503ServiceUnavailable, "node_unavailable", $"Could not reach Minnex Node: {ex.Message}");
    }
  }

  public async Task<(int StatusCode, object Body)> RemoveBackendAsync(string backendId, CancellationToken cancellationToken)
  {
    var cleanId = backendId?.Trim() ?? string.Empty;
    if (!IsSafeBackendId(cleanId))
    {
      return ErrorResponse(StatusCodes.Status400BadRequest, "invalid_backend_id", "Provide a valid backend identifier.", field: "backendId");
    }

    var (endpoint, problem) = await connectWrite(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return ErrorResponse(
          StatusCodes.Status503ServiceUnavailable,
          "node_unavailable",
          problem ?? "Minnex Node is not running.");
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, WriteTimeout);
      // Reset any function or default route pointing at this backend to automatic routing before deleting it.
      var (routesStatus, currentRoutesObj) = await SendNodeJsonAsync(http, HttpMethod.Get, "/v1/routes", null, cancellationToken).ConfigureAwait(false);
      if (routesStatus != StatusCodes.Status200OK && routesStatus != StatusCodes.Status404NotFound)
      {
        return MapNodeFailure(routesStatus, currentRoutesObj, $"Could not read routes before removing inference server '{cleanId}'.");
      }

      if (routesStatus == StatusCodes.Status200OK)
      {
        if (currentRoutesObj is null)
        {
          throw new InvalidDataException("Minnex Node /v1/routes returned an empty response.");
        }

        var currentRoutes = ParseRoutesObject(currentRoutesObj);
        var defaultPointsHere = string.Equals(currentRoutes.Default.Backend, cleanId, StringComparison.Ordinal);
        var nextDefault = defaultPointsHere ? new InferenceRouteInfo("auto") : currentRoutes.Default;
        var changedRoutes = defaultPointsHere;
        if (!defaultPointsHere && currentRoutes.Default.Also is { Count: > 0 } defaultAlso)
        {
          var filteredDefaultAlso = defaultAlso.Where(t => !string.Equals(t.Backend, cleanId, StringComparison.Ordinal)).ToArray();
          if (filteredDefaultAlso.Length != defaultAlso.Count)
          {
            changedRoutes = true;
            nextDefault = currentRoutes.Default with { Also = filteredDefaultAlso.Length > 0 ? filteredDefaultAlso : null };
          }
        }

        var remainingFunctions = new Dictionary<string, InferenceRouteInfo>(StringComparer.Ordinal);
        foreach (var (fnId, route) in currentRoutes.Functions)
        {
          if (string.Equals(route.Backend, cleanId, StringComparison.Ordinal))
          {
            changedRoutes = true;
            continue;
          }

          var filteredAlso = route.Also?.Where(t => !string.Equals(t.Backend, cleanId, StringComparison.Ordinal)).ToArray();
          if (route.Also is not null && filteredAlso!.Length != route.Also.Count)
          {
            changedRoutes = true;
            remainingFunctions[fnId] = route with { Also = filteredAlso.Length > 0 ? filteredAlso : null };
          }
          else
          {
            remainingFunctions[fnId] = route;
          }
        }

        if (changedRoutes)
        {
          var cleanedRoutes = new InferenceRoutesSnapshot(nextDefault, remainingFunctions);
          var (putStatus, putBody) = await SendNodeJsonAsync(http, HttpMethod.Put, "/v1/routes", SerializeRoutes(cleanedRoutes), cancellationToken).ConfigureAwait(false);
          if (putStatus != StatusCodes.Status200OK)
          {
            return MapNodeFailure(putStatus, putBody, $"Could not detach routes from inference server '{cleanId}' before removing it.");
          }
        }
      }

      var (delStatus, delBody) = await SendNodeJsonAsync(
          http,
          HttpMethod.Delete,
          $"/v1/backends/{Uri.EscapeDataString(cleanId)}",
          null,
          cancellationToken).ConfigureAwait(false);
      if (delStatus is not (StatusCodes.Status204NoContent or StatusCodes.Status200OK))
      {
        return MapNodeFailure(delStatus, delBody, $"Could not remove inference server '{cleanId}'.");
      }

      var snapshot = await ReadSnapshotFromClientAsync(http, cancellationToken).ConfigureAwait(false);
      return (StatusCodes.Status200OK, new
      {
        removed = cleanId,
        backends = snapshot,
      });
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (InvalidDataException ex)
    {
      return ErrorResponse(StatusCodes.Status502BadGateway, "invalid_node_response", ex.Message);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      return ErrorResponse(StatusCodes.Status503ServiceUnavailable, "node_unavailable", $"Could not reach Minnex Node: {ex.Message}");
    }
  }

  public async Task<(int StatusCode, object Body)> UpdateRoutesAsync(UpdateInferenceRoutesInput input, CancellationToken cancellationToken)
  {
    if (input is null || (input.Route is null && input.Default is null && input.Functions is null))
    {
      return ErrorResponse(
          StatusCodes.Status400BadRequest,
          "invalid_route",
          "Specify either functionId + route, or default + functions.");
    }

    if (input.Route is not null && (input.Default is not null || input.Functions is not null))
    {
      return ErrorResponse(
          StatusCodes.Status400BadRequest,
          "invalid_route",
          "Provide either functionId + route or a full routes table, not both.");
    }

    string? singleFunctionId = null;
    if (input.Route is not null)
    {
      singleFunctionId = string.IsNullOrWhiteSpace(input.FunctionId) ? DefaultVlmFunctionId : input.FunctionId.Trim();
      if (!FunctionIdPattern().IsMatch(singleFunctionId))
      {
        return ErrorResponse(
            StatusCodes.Status400BadRequest,
            "invalid_function_id",
            $"'{singleFunctionId}' is not a valid function identifier (expected app.function, such as photos.food-reading).",
            field: "functionId");
      }
    }

    var (endpoint, problem) = await connectWrite(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return ErrorResponse(
          StatusCodes.Status503ServiceUnavailable,
          "node_unavailable",
          problem ?? "Minnex Node is not running.");
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, WriteTimeout);
      var currentSnapshot = await ReadSnapshotFromClientAsync(http, cancellationToken).ConfigureAwait(false);
      var knownBackends = currentSnapshot.Items.ToDictionary(b => b.Id, StringComparer.Ordinal);

      InferenceRoutesSnapshot nextRoutes;
      if (input.Route is not null && singleFunctionId is not null)
      {
        if (!TryValidateRouteInput(input.Route, knownBackends, out var validatedRoute, out var routeCode, out var routeField, out var routeError, out var routeStatus))
        {
          return ErrorResponse(routeStatus, routeCode, routeError, field: routeField);
        }

        var updatedFunctions = new Dictionary<string, InferenceRouteInfo>(currentSnapshot.Routes.Functions, StringComparer.Ordinal);
        if (validatedRoute.Kind == "auto")
        {
          updatedFunctions.Remove(singleFunctionId);
        }
        else
        {
          updatedFunctions[singleFunctionId] = validatedRoute;
        }

        nextRoutes = new InferenceRoutesSnapshot(currentSnapshot.Routes.Default, updatedFunctions);
      }
      else
      {
        var defaultInput = input.Default ?? new InferenceRouteInput("auto");
        if (!TryValidateRouteInput(defaultInput, knownBackends, out var validatedDefault, out var defCode, out var defField, out var defError, out var defStatus))
        {
          return ErrorResponse(defStatus, defCode, defError, field: defField);
        }

        var updatedFunctions = new Dictionary<string, InferenceRouteInfo>(StringComparer.Ordinal);
        if (input.Functions is not null)
        {
          foreach (var (fnId, fnInput) in input.Functions)
          {
            if (string.IsNullOrWhiteSpace(fnId) || !FunctionIdPattern().IsMatch(fnId))
            {
              return ErrorResponse(
                  StatusCodes.Status400BadRequest,
                  "invalid_function_id",
                  $"'{fnId}' is not a valid function identifier.",
                  field: "functions");
            }

            if (!TryValidateRouteInput(fnInput, knownBackends, out var validatedFn, out var fnCode, out var fnField, out var fnError, out var fnStatus))
            {
              return ErrorResponse(fnStatus, fnCode, fnError, field: fnField);
            }

            if (validatedFn.Kind != "auto")
            {
              updatedFunctions[fnId] = validatedFn;
            }
          }
        }

        nextRoutes = new InferenceRoutesSnapshot(validatedDefault, updatedFunctions);
      }

      var (putStatus, putBody) = await SendNodeJsonAsync(
          http,
          HttpMethod.Put,
          "/v1/routes",
          SerializeRoutes(nextRoutes),
          cancellationToken).ConfigureAwait(false);
      if (putStatus != StatusCodes.Status200OK || putBody is null)
      {
        return MapNodeFailure(putStatus, putBody, "Minnex Node rejected the routing update.");
      }

      var refreshed = await ReadSnapshotFromClientAsync(http, cancellationToken).ConfigureAwait(false);
      return (StatusCodes.Status200OK, new
      {
        routes = refreshed.Routes,
        backends = refreshed,
      });
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (InvalidDataException ex)
    {
      return ErrorResponse(StatusCodes.Status502BadGateway, "invalid_node_response", ex.Message);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      return ErrorResponse(StatusCodes.Status503ServiceUnavailable, "node_unavailable", $"Could not reach Minnex Node: {ex.Message}");
    }
  }

  private static bool TryValidateRouteInput(
      InferenceRouteInput? input,
      IReadOnlyDictionary<string, InferenceBackendItem> knownBackends,
      out InferenceRouteInfo validated,
      out string errorCode,
      out string errorField,
      out string errorMessage,
      out int statusCode)
  {
    validated = new InferenceRouteInfo("auto");
    errorCode = string.Empty;
    errorField = string.Empty;
    errorMessage = string.Empty;
    statusCode = StatusCodes.Status400BadRequest;

    if (input is null || string.IsNullOrWhiteSpace(input.Kind))
    {
      errorCode = "invalid_route_kind";
      errorField = "kind";
      errorMessage = "Route kind is required ('auto' or 'url').";
      return false;
    }

    var kind = input.Kind.Trim();
    if (kind == "auto")
    {
      validated = new InferenceRouteInfo("auto");
      return true;
    }

    if (kind != "url")
    {
      errorCode = "invalid_route_kind";
      errorField = "kind";
      errorMessage = $"Unsupported route kind '{kind}'. Use 'auto' or 'url'.";
      return false;
    }

    var backendId = input.Backend?.Trim() ?? string.Empty;
    if (backendId.Length == 0)
    {
      errorCode = "invalid_route";
      errorField = "backend";
      errorMessage = "Choose an inference server when route kind is 'url'.";
      return false;
    }

    if (!knownBackends.ContainsKey(backendId))
    {
      errorCode = "backend_not_found";
      errorField = "backend";
      errorMessage = $"Inference server '{backendId}' is not configured.";
      statusCode = StatusCodes.Status404NotFound;
      return false;
    }

    var model = input.Model?.Trim() ?? string.Empty;
    if (model.Length == 0 || model.Length > 200 || model.Any(char.IsControl))
    {
      errorCode = "invalid_route";
      errorField = "model";
      errorMessage = "Choose a model name when route kind is 'url'.";
      return false;
    }

    long? concurrency = null;
    if (input.Concurrency is { } limit)
    {
      if (limit < 1 || limit > MaxConcurrency)
      {
        errorCode = "invalid_concurrency";
        errorField = "concurrency";
        errorMessage = $"Route concurrency limit must be between 1 and {MaxConcurrency}.";
        return false;
      }

      concurrency = limit;
    }

    List<InferenceRouteTarget>? also = null;
    if (input.Also is { Count: > 0 })
    {
      also = new List<InferenceRouteTarget>(input.Also.Count);
      for (var i = 0; i < input.Also.Count; i++)
      {
        var target = input.Also[i];
        var field = $"also[{i}]";
        if (target is null)
        {
          errorCode = "invalid_route";
          errorField = field;
          errorMessage = "Each additional server must be an object with a backend and model.";
          return false;
        }

        var targetBackend = target.Backend?.Trim() ?? string.Empty;
        if (targetBackend.Length == 0)
        {
          errorCode = "invalid_route";
          errorField = $"{field}.backend";
          errorMessage = "Choose an inference server for each additional server.";
          return false;
        }

        if (!knownBackends.ContainsKey(targetBackend))
        {
          errorCode = "backend_not_found";
          errorField = $"{field}.backend";
          errorMessage = $"Inference server '{targetBackend}' is not configured.";
          statusCode = StatusCodes.Status404NotFound;
          return false;
        }

        var targetModel = target.Model?.Trim() ?? string.Empty;
        if (targetModel.Length == 0 || targetModel.Length > 200 || targetModel.Any(char.IsControl))
        {
          errorCode = "invalid_route";
          errorField = $"{field}.model";
          errorMessage = "Choose a model name for each additional server.";
          return false;
        }

        if (target.Concurrency is { } targetLimit && (targetLimit < 1 || targetLimit > MaxConcurrency))
        {
          errorCode = "invalid_concurrency";
          errorField = $"{field}.concurrency";
          errorMessage = $"Route concurrency limit must be between 1 and {MaxConcurrency}.";
          return false;
        }

        also.Add(new InferenceRouteTarget(targetBackend, targetModel, target.Concurrency));
      }
    }

    validated = new InferenceRouteInfo("url", backendId, model, concurrency, also);
    return true;
  }

  /// <summary>Backend IDs are path segments in <c>/v1/backends/{id}</c>: reject '.', '..', separators, and other unsafe characters.</summary>
  internal static bool IsSafeBackendId(string? backendId) =>
      !string.IsNullOrEmpty(backendId) && BackendIdPattern().IsMatch(backendId);

  [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9._:-]{0,119}\z", RegexOptions.CultureInvariant)]
  private static partial Regex BackendIdPattern();

  private async Task<InferenceEnginesSnapshot> ReadSnapshotFromClientAsync(HttpClient http, CancellationToken cancellationToken)
  {
    var (backendsStatus, backendsObj) = await SendNodeJsonAsync(http, HttpMethod.Get, "/v1/backends", null, cancellationToken).ConfigureAwait(false);
    if (backendsStatus != StatusCodes.Status200OK || backendsObj is null)
    {
      throw new InvalidDataException($"Minnex Node /v1/backends returned HTTP {backendsStatus}.");
    }

    var itemsArr = backendsObj["items"] as JsonArray
        ?? throw new InvalidDataException("Minnex Node /v1/backends response is missing an 'items' array.");
    var backends = new List<InferenceBackendItem>(itemsArr.Count);
    foreach (var entry in itemsArr)
    {
      if (entry is not JsonObject bObj)
      {
        throw new InvalidDataException("Minnex Node /v1/backends item must be a JSON object.");
      }

      backends.Add(ParseBackendObject(bObj, "/v1/backends"));
    }

    var functions = new List<InferenceFunctionInfo>();
    var (fnStatus, fnObj) = await SendNodeJsonAsync(http, HttpMethod.Get, "/v1/functions", null, cancellationToken).ConfigureAwait(false);
    if (fnStatus == StatusCodes.Status200OK && fnObj is not null)
    {
      var fnArr = fnObj["items"] as JsonArray
          ?? throw new InvalidDataException("Minnex Node /v1/functions response is missing an 'items' array.");
      foreach (var entry in fnArr)
      {
        if (entry is not JsonObject fObj)
        {
          throw new InvalidDataException("Minnex Node /v1/functions item must be a JSON object.");
        }

        functions.Add(ParseFunctionObject(fObj));
      }
    }

    var routes = new InferenceRoutesSnapshot(
        new InferenceRouteInfo("auto"),
        new Dictionary<string, InferenceRouteInfo>(StringComparer.Ordinal));
    var (routesStatus, routesObj) = await SendNodeJsonAsync(http, HttpMethod.Get, "/v1/routes", null, cancellationToken).ConfigureAwait(false);
    if (routesStatus == StatusCodes.Status200OK && routesObj is not null)
    {
      routes = ParseRoutesObject(routesObj);
    }

    return new InferenceEnginesSnapshot(
        Reachable: true,
        NodeState: NodePacks.Running,
        Problem: null,
        Items: backends,
        Functions: functions,
        Routes: routes);
  }

  private async Task<(int StatusCode, JsonObject? Body)> SendNodeJsonAsync(
      HttpClient http,
      HttpMethod method,
      string path,
      JsonObject? requestBody,
      CancellationToken cancellationToken)
  {
    using var request = new HttpRequestMessage(method, path);
    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    if (requestBody is not null)
    {
      request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(requestBody.ToJsonString()))
      {
        Headers = { ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } },
      };
    }

    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    var status = (int)response.StatusCode;
    if (status == StatusCodes.Status204NoContent)
    {
      return (status, null);
    }

    var bytes = await ReadBoundedBytesAsync(response.Content, maxResponseBytes, path, cancellationToken).ConfigureAwait(false);
    if (bytes.Length == 0)
    {
      return (status, null);
    }

    JsonNode? parsed;
    try
    {
      parsed = JsonNode.Parse(bytes);
    }
    catch (JsonException ex)
    {
      throw new InvalidDataException($"Minnex Node {path} returned malformed JSON: {ex.Message}", ex);
    }

    if (parsed is not JsonObject obj)
    {
      throw new InvalidDataException($"Minnex Node {path} returned a non-object JSON payload.");
    }

    return (status, obj);
  }

  internal static async Task<byte[]> ReadBoundedBytesAsync(
      HttpContent content,
      int maxBytes,
      string sourceLabel,
      CancellationToken cancellationToken)
  {
    if (content.Headers.ContentLength is { } declaredLength && declaredLength > maxBytes)
    {
      throw new InvalidDataException($"Response from {sourceLabel} ({declaredLength} bytes) exceeds the {maxBytes}-byte safety limit.");
    }

    await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
    using var ms = new MemoryStream();
    var buffer = new byte[8192];
    while (true)
    {
      var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
      if (read == 0)
      {
        break;
      }

      if (ms.Length + read > maxBytes)
      {
        throw new InvalidDataException($"Response from {sourceLabel} exceeded the {maxBytes}-byte safety limit.");
      }

      ms.Write(buffer, 0, read);
    }

    return ms.ToArray();
  }

  private static InferenceBackendItem ParseBackendObject(JsonObject obj, string source)
  {
    var id = RequireNonEmptyString(obj, "id", source);
    var type = RequireNonEmptyString(obj, "type", source);
    var url = RequireNonEmptyString(obj, "url", source);
    var label = RequireNonEmptyString(obj, "label", source);
    var local = RequireBool(obj, "local", source);
    var state = RequireNonEmptyString(obj, "state", source);
    var models = ParseModelsArray(obj["models"], source);
    var concurrency = RequireLong(obj, "concurrency", source);
    var concurrencyFrom = OptionalString(obj, "concurrencyFrom");
    var hasKey = RequireBool(obj, "hasKey", source);
    var lastProbeAt = OptionalString(obj, "lastProbeAt");

    return new InferenceBackendItem(
        id,
        type,
        url,
        label,
        local,
        state,
        models,
        concurrency,
        concurrencyFrom,
        hasKey,
        lastProbeAt);
  }

  private static IReadOnlyList<InferenceBackendModel> ParseModelsArray(JsonNode? node, string source)
  {
    if (node is not JsonArray arr)
    {
      throw new InvalidDataException($"Minnex Node {source} payload is missing a 'models' array.");
    }

    var list = new List<InferenceBackendModel>(arr.Count);
    foreach (var item in arr)
    {
      if (item is not JsonObject mObj)
      {
        throw new InvalidDataException($"Minnex Node {source} model entry must be a JSON object.");
      }

      var id = RequireNonEmptyString(mObj, "id", source);
      var capsNode = mObj["capabilities"];
      var caps = new List<string>();
      if (capsNode is JsonArray capsArr)
      {
        foreach (var cap in capsArr)
        {
          if (cap is JsonValue cv && cv.GetValueKind() == JsonValueKind.String && cv.GetValue<string>() is { Length: > 0 } capText)
          {
            caps.Add(capText);
          }
        }
      }

      list.Add(new InferenceBackendModel(id, caps));
    }

    return list;
  }

  private static InferenceFunctionInfo ParseFunctionObject(JsonObject obj)
  {
    var id = RequireNonEmptyString(obj, "id", "/v1/functions");
    var app = RequireNonEmptyString(obj, "app", "/v1/functions");
    var lane = RequireNonEmptyString(obj, "lane", "/v1/functions");
    var runsIn = RequireNonEmptyString(obj, "runsIn", "/v1/functions");
    var state = RequireNonEmptyString(obj, "state", "/v1/functions");
    var reason = OptionalString(obj, "reason");
    var caps = new List<string>();
    if (obj["capabilities"] is JsonArray capsArr)
    {
      foreach (var entry in capsArr)
      {
        if (entry is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is { Length: > 0 } text)
        {
          caps.Add(text);
        }
      }
    }

    var routeObj = obj["route"] as JsonObject
        ?? throw new InvalidDataException($"Minnex Node /v1/functions entry '{id}' is missing a 'route' object.");
    return new InferenceFunctionInfo(
        id,
        app,
        caps,
        lane,
        runsIn,
        ParseRouteObject(routeObj, "/v1/functions"),
        state,
        reason);
  }

  private static InferenceRoutesSnapshot ParseRoutesObject(JsonObject obj)
  {
    var defaultObj = obj["default"] as JsonObject
        ?? throw new InvalidDataException("Minnex Node /v1/routes response is missing 'default'.");
    var functionsObj = obj["functions"] as JsonObject
        ?? throw new InvalidDataException("Minnex Node /v1/routes response is missing 'functions'.");

    var functions = new Dictionary<string, InferenceRouteInfo>(StringComparer.Ordinal);
    foreach (var (fnId, fnNode) in functionsObj)
    {
      if (fnNode is not JsonObject routeObj)
      {
        throw new InvalidDataException($"Minnex Node /v1/routes function '{fnId}' must be a JSON object.");
      }

      functions[fnId] = ParseRouteObject(routeObj, "/v1/routes");
    }

    return new InferenceRoutesSnapshot(ParseRouteObject(defaultObj, "/v1/routes"), functions);
  }

  private static InferenceRouteInfo ParseRouteObject(JsonObject obj, string source)
  {
    var kind = RequireNonEmptyString(obj, "kind", source);
    var backend = OptionalString(obj, "backend");
    var model = OptionalString(obj, "model");
    long? concurrency = obj["concurrency"] is JsonValue cv && cv.TryGetValue<long>(out var parsedLimit) ? parsedLimit : null;
    List<InferenceRouteTarget>? also = null;
    if (obj["also"] is JsonArray alsoArr && alsoArr.Count > 0)
    {
      also = new List<InferenceRouteTarget>(alsoArr.Count);
      foreach (var item in alsoArr)
      {
        if (item is JsonObject targetObj)
        {
          var targetBackend = RequireNonEmptyString(targetObj, "backend", source);
          var targetModel = RequireNonEmptyString(targetObj, "model", source);
          long? targetConcurrency = targetObj["concurrency"] is JsonValue tcv && tcv.TryGetValue<long>(out var tcl) ? tcl : null;
          also.Add(new InferenceRouteTarget(targetBackend, targetModel, targetConcurrency));
        }
      }
    }

    return new InferenceRouteInfo(kind, backend, model, concurrency, also);
  }

  private static JsonObject SerializeRoutes(InferenceRoutesSnapshot routes)
  {
    var functionsObj = new JsonObject();
    foreach (var (fnId, route) in routes.Functions)
    {
      functionsObj[fnId] = SerializeRoute(route);
    }

    return new JsonObject
    {
      ["default"] = SerializeRoute(routes.Default),
      ["functions"] = functionsObj,
    };
  }

  private static JsonObject SerializeRoute(InferenceRouteInfo route)
  {
    var obj = new JsonObject { ["kind"] = route.Kind };
    if (route.Kind == "url")
    {
      if (!string.IsNullOrEmpty(route.Backend))
      {
        obj["backend"] = route.Backend;
      }

      if (!string.IsNullOrEmpty(route.Model))
      {
        obj["model"] = route.Model;
      }

      if (route.Concurrency is { } limit)
      {
        obj["concurrency"] = limit;
      }

      if (route.Also is { Count: > 0 })
      {
        obj["also"] = new JsonArray(route.Also.Select(target =>
        {
          var targetObj = new JsonObject
          {
            ["backend"] = target.Backend,
            ["model"] = target.Model,
          };
          if (target.Concurrency is { } targetLimit)
          {
            targetObj["concurrency"] = targetLimit;
          }

          return (JsonNode)targetObj;
        }).ToArray());
      }
    }

    return obj;
  }

  private static async Task<(NodeEndpoint? Endpoint, string NodeState, string? Problem)> ProbeLocalNodeAsync(CancellationToken cancellationToken)
  {
    ServiceLauncher.Probe found;
    try
    {
      found = await ServiceLauncher.ProbeAsync(
          Minnex.Node.Client.MinnexFolders.For("node").Apps,
          "node",
          TimeSpan.FromSeconds(2),
          cancellationToken).ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      return (null, NodePacks.NotRunning, $"Minnex Node could not be checked: {ex.Message}");
    }

    if (found.State is "unresponsive" or "draining")
    {
      return (null, NodePacks.NotAnswering, "Minnex Node is running but did not answer.");
    }

    if (found is not { State: "running", Endpoint: { } endpoint })
    {
      return (null, NodePacks.NotRunning, "Minnex Node is not running.");
    }

    return (endpoint, NodePacks.Running, null);
  }

  private static string NormalizeComparableUrl(string url) => url.Trim().TrimEnd('/');

  private static string RequireNonEmptyString(JsonObject obj, string key, string source)
  {
    if (obj[key] is JsonValue val && val.GetValueKind() == JsonValueKind.String && val.GetValue<string>() is { Length: > 0 } text)
    {
      return text;
    }

    throw new InvalidDataException($"Minnex Node {source} payload is missing required string '{key}'.");
  }

  private static string? OptionalString(JsonObject obj, string key) =>
      obj[key] is JsonValue val && val.GetValueKind() == JsonValueKind.String && val.GetValue<string>() is { Length: > 0 } text
          ? text
          : null;

  private static bool RequireBool(JsonObject obj, string key, string source)
  {
    if (obj[key] is JsonValue val && val.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
    {
      return val.GetValue<bool>();
    }

    throw new InvalidDataException($"Minnex Node {source} payload is missing required boolean '{key}'.");
  }

  private static long RequireLong(JsonObject obj, string key, string source)
  {
    if (obj[key] is JsonValue val && val.GetValueKind() == JsonValueKind.Number && val.TryGetValue<long>(out var num))
    {
      return num;
    }

    throw new InvalidDataException($"Minnex Node {source} payload is missing required integer '{key}'.");
  }

  private static (int StatusCode, object Body) MapNodeFailure(int nodeStatus, JsonObject? nodeBody, string fallbackMessage)
  {
    var errObj = nodeBody?["error"] as JsonObject;
    var code = OptionalString(errObj ?? new JsonObject(), "code") ?? "node_error";
    var message = OptionalString(errObj ?? new JsonObject(), "message") ?? fallbackMessage;
    var field = OptionalString(errObj ?? new JsonObject(), "field");
    var hint = OptionalString(errObj ?? new JsonObject(), "hint");
    var mappedStatus = nodeStatus is >= 400 and <= 599 ? nodeStatus : StatusCodes.Status502BadGateway;
    return ErrorResponse(mappedStatus, code, message, field, hint);
  }

  private static (int StatusCode, object Body) ErrorResponse(
      int statusCode,
      string code,
      string message,
      string? field = null,
      string? hint = null) =>
      (statusCode, new
      {
        error = new
        {
          code,
          message,
          field,
          hint,
        },
      });
}
