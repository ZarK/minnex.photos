using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Client;
using Minnex.Node.Runtime;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>Live status of active vision packs on a paired remote compute Node.</summary>
public sealed record NodePackSyncSummary(
    string State,
    int RequiredCount,
    int InstalledCount,
    IReadOnlyList<string> MissingPacks,
    string? Hint = null);

/// <summary>Live status of the local Minnex.Node system tray / menu bar icon.</summary>
public sealed record NodeTrayStatus(
    bool Supported,
    bool Enabled,
    string? Hint = null);

/// <summary>Outcome of <c>POST /api/app/network/nodes/{nodeId}/sync-packs</c>.</summary>
public sealed record NodePackSyncOutcome(
    int StatusCode,
    bool Ok,
    bool Supported,
    string SyncState,
    string ReasonCode,
    IReadOnlyList<string> RequestedPacks,
    IReadOnlyList<string> InstalledPacks,
    IReadOnlyList<string> StartedPacks,
    string Message,
    string? Hint = null);

/// <summary>Outcome of toggling the Minnex.Node tray icon or opening the Minnex.Node dashboard.</summary>
public sealed record NodeControlOutcome(
    int StatusCode,
    bool Ok,
    bool Supported,
    string ReasonCode,
    string Message,
    string? Hint = null,
    string? DashboardUrl = null);

/// <summary>
/// Handles remote compute Node vision pack verification and synchronization (<c>/node/v1/packs</c>,
/// <c>/node/v1/packs/ensure</c>), local Minnex.Node system tray controls (<c>/v1/tray</c>), and local
/// Minnex.Node dashboard launch (<c>minnex-node open</c>) with graceful <c>0.8.0</c> compatibility.
/// </summary>
internal static class NodeRemoteControl
{
  public const int MaxPeerResponseBytes = 1_048_576;
  private static readonly TimeSpan PeerProbeTimeout = TimeSpan.FromSeconds(3);
  private static readonly TimeSpan PeerSyncTimeout = TimeSpan.FromSeconds(15);
  private static readonly TimeSpan LocalControlTimeout = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan DashboardOpenTimeout = TimeSpan.FromSeconds(8);

  private static readonly string[] VisionFeatureIds =
  [
    SetupFeatureCatalog.VisualSearch,
    SetupFeatureCatalog.FacesPets,
    SetupFeatureCatalog.TextOcr,
    SetupFeatureCatalog.Food,
  ];

  internal sealed record PeerConnectionInfo(Uri BaseUri, string? BearerToken, string? TlsCertSha256);

  /// <summary>
  /// Resolves the pinned AI vision model packs enabled on this library (excluding offline map geodata packs).
  /// Combines selected setup vision features, locally installed vision model packs, and the library's
  /// <c>food.analyse</c> setting so paired compute Nodes receive every vision pack this library uses.
  /// </summary>
  public static IReadOnlyList<PoolModelPin> ResolveEnabledVisionPacks(
      SetupPersistedState? setupState,
      ModelRegistry? modelRegistry,
      string? databasePath,
      IReadOnlyCollection<string>? nodeInstalledPackIds = null)
  {
    // Only ONNX model packs run on remote compute peers; host-only data packs (such as image-tag-labels) stay local.
    var visionPackSet = SetupFeatureCatalog.Features
        .Where(f => VisionFeatureIds.Contains(f.Id, StringComparer.Ordinal))
        .SelectMany(f => f.Packs)
        .Select(p => p.Id)
        .Where(id => string.Equals(ModelCatalog.Embedded(id).Kind, "model", StringComparison.OrdinalIgnoreCase))
        .ToHashSet(StringComparer.Ordinal);

    var chosen = new List<string>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    void AddPack(string id)
    {
      if (visionPackSet.Contains(id) && seen.Add(id))
      {
        chosen.Add(id);
      }
    }

    if (setupState?.SelectedFeatures is { Count: > 0 } selectedFeatures)
    {
      foreach (var featureId in selectedFeatures)
      {
        if (!VisionFeatureIds.Contains(featureId, StringComparer.Ordinal))
        {
          continue;
        }

        var spec = SetupFeatureCatalog.FindFeature(featureId);
        if (spec is null)
        {
          continue;
        }

        foreach (var pack in spec.Packs)
        {
          AddPack(pack.Id);
        }
      }
    }

    if (nodeInstalledPackIds is { Count: > 0 })
    {
      foreach (var packId in nodeInstalledPackIds)
      {
        AddPack(packId);
      }
    }

    if (modelRegistry is not null)
    {
      foreach (var model in modelRegistry.List())
      {
        if (model.State is ModelInstallState.Ready or ModelInstallState.Installed)
        {
          AddPack(model.Id);
        }
      }
    }

    if (!string.IsNullOrWhiteSpace(databasePath) && File.Exists(databasePath))
    {
      try
      {
        using var conn = PipelineSqlite.OpenRead(databasePath);
        if (MealSettings.IsOn(conn))
        {
          var foodSpec = SetupFeatureCatalog.FindFeature(SetupFeatureCatalog.Food);
          if (foodSpec is not null)
          {
            foreach (var pack in foodSpec.Packs)
            {
              AddPack(pack.Id);
            }
          }
        }
      }
      catch (SqliteException)
      {
      }
    }

    var pins = new List<PoolModelPin>(chosen.Count);
    foreach (var packId in chosen)
    {
      var manifest = ModelCatalog.Embedded(packId);
      pins.Add(new PoolModelPin(manifest.Id, manifest.Digest));
    }

    return pins;
  }

  /// <summary>Reads <c>compute-pool.json</c> from the Minnex.Node state directory or falls back to the peer's configured address.</summary>
  internal static PeerConnectionInfo? TryResolvePeerConnection(PersistedComputeNode peer, string? nodeStateDirectory)
  {
    if (!string.IsNullOrWhiteSpace(nodeStateDirectory))
    {
      var poolFile = Path.Combine(nodeStateDirectory, "compute-pool.json");
      if (File.Exists(poolFile))
      {
        try
        {
          var parsed = JsonNode.Parse(File.ReadAllText(poolFile)) as JsonObject;
          if (parsed?["peers"] is JsonArray peersArr)
          {
            foreach (var item in peersArr)
            {
              if (item is not JsonObject obj)
              {
                continue;
              }

              var id = (string?)obj["id"];
              if (!string.Equals(id, peer.Id, StringComparison.Ordinal))
              {
                continue;
              }

              var baseUrl = (string?)obj["baseUrl"];
              if (TryParseSafePeerUri(baseUrl, out var poolUri))
              {
                var token = (string?)obj["bearerToken"];
                var certPin = (string?)obj["tlsCertSha256"];
                return new PeerConnectionInfo(poolUri!, token, certPin);
              }
            }
          }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
      }
    }

    var rawAddr = peer.IpAddress?.Trim() ?? string.Empty;
    if (rawAddr.Length == 0)
    {
      return null;
    }

    if (rawAddr.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || rawAddr.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
    {
      return TryParseSafePeerUri(rawAddr, out var directUri)
          ? new PeerConnectionInfo(directUri!, null, null)
          : null;
    }

    var candidate = BuildDefaultPeerUrl(rawAddr);
    return candidate is not null && TryParseSafePeerUri(candidate, out var defaultUri)
        ? new PeerConnectionInfo(defaultUri!, null, null)
        : null;
  }

  /// <summary>Builds an HTTPS peer URL from a host, host:port, bare IPv6, or bracketed IPv6 (with or without port) address.</summary>
  internal static string? BuildDefaultPeerUrl(string rawAddr)
  {
    const int DefaultPeerPort = 34500;
    var addr = rawAddr.Trim();
    if (addr.Length == 0)
    {
      return null;
    }

    if (addr.StartsWith('['))
    {
      var close = addr.IndexOf(']', StringComparison.Ordinal);
      if (close <= 1)
      {
        return null;
      }

      var host = addr[..(close + 1)];
      var rest = addr[(close + 1)..];
      if (rest.Length == 0)
      {
        return $"https://{host}:{DefaultPeerPort}";
      }

      return rest.StartsWith(':') && int.TryParse(rest[1..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var bracketPort) && bracketPort is > 0 and <= 65535
          ? $"https://{host}:{bracketPort}"
          : null;
    }

    var colonCount = addr.Count(c => c == ':');
    if (colonCount > 1)
    {
      // Bare IPv6 literal such as "::1" or "2001:db8::1": it has no port and must be bracketed in a URI.
      return System.Net.IPAddress.TryParse(addr, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
          ? $"https://[{addr}]:{DefaultPeerPort}"
          : null;
    }

    return colonCount == 1
        ? $"https://{addr}"
        : $"https://{addr}:{DefaultPeerPort}";
  }

  internal static bool TryParseSafePeerUri(string? rawUrl, out Uri? uri)
  {
    uri = null;
    if (string.IsNullOrWhiteSpace(rawUrl) || rawUrl.Length > 512 || rawUrl.Any(char.IsControl))
    {
      return false;
    }

    if (!Uri.TryCreate(rawUrl.Trim().TrimEnd('/'), UriKind.Absolute, out var candidate))
    {
      return false;
    }

    if ((candidate.Scheme != Uri.UriSchemeHttp && candidate.Scheme != Uri.UriSchemeHttps)
        || string.IsNullOrWhiteSpace(candidate.Host)
        || !string.IsNullOrEmpty(candidate.UserInfo)
        || !string.IsNullOrEmpty(candidate.Query)
        || !string.IsNullOrEmpty(candidate.Fragment))
    {
      return false;
    }

    uri = candidate;
    return true;
  }

  /// <summary>Checks whether <paramref name="requiredPacks"/> are installed on <paramref name="peer"/> via <c>GET /node/v1/packs</c>.</summary>
  public static async Task<NodePackSyncSummary> ProbePeerPacksAsync(
      PersistedComputeNode peer,
      bool peerOnline,
      IReadOnlyList<PoolModelPin> requiredPacks,
      string? nodeStateDirectory,
      int maxResponseBytes = MaxPeerResponseBytes,
      CancellationToken cancellationToken = default)
  {
    var requiredIds = requiredPacks.Select(p => p.Id).ToArray();
    if (!peerOnline)
    {
      return new NodePackSyncSummary(
          "offline",
          requiredIds.Length,
          0,
          requiredIds,
          "Compute Node is offline.");
    }

    if (requiredIds.Length == 0)
    {
      return new NodePackSyncSummary("synced", 0, 0, Array.Empty<string>(), null);
    }

    var connection = TryResolvePeerConnection(peer, nodeStateDirectory);
    if (connection is null)
    {
      return new NodePackSyncSummary(
          "unknown",
          requiredIds.Length,
          0,
          Array.Empty<string>(),
          "Could not resolve a valid address for this compute Node.");
    }

    try
    {
      using var http = CreatePeerHttpClient(connection, PeerProbeTimeout);
      using var request = new HttpRequestMessage(HttpMethod.Get, "/node/v1/packs");
      request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
      using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
      var status = (int)response.StatusCode;
      if (status is StatusCodes.Status404NotFound or StatusCodes.Status405MethodNotAllowed or StatusCodes.Status501NotImplemented)
      {
        return new NodePackSyncSummary(
            "unsupported",
            requiredIds.Length,
            0,
            Array.Empty<string>(),
            $"Runs an older Minnex Node build (0.8.0) without remote model sync. Update Minnex Node on {peer.ComputerName} or install models there directly.");
      }

      if (status == StatusCodes.Status403Forbidden)
      {
        var (errCode, errMsg) = await TryReadPeerErrorAsync(
            response.Content,
            maxResponseBytes,
            $"{peer.ComputerName} /node/v1/packs",
            cancellationToken).ConfigureAwait(false);
        if (string.Equals(errCode, "remote_compute_disabled", StringComparison.Ordinal))
        {
          return new NodePackSyncSummary(
              "remote_disabled",
              requiredIds.Length,
              0,
              Array.Empty<string>(),
              $"Turn on 'Accept AI jobs from my other computers' in Minnex Photos -> Settings -> Compute Pool on {peer.ComputerName}.");
        }

        return new NodePackSyncSummary(
            "unknown",
            requiredIds.Length,
            0,
            Array.Empty<string>(),
            !string.IsNullOrWhiteSpace(errMsg)
                ? errMsg
                : $"Could not read installed models from {peer.ComputerName} (HTTP 403).");
      }

      if (!response.IsSuccessStatusCode)
      {
        return new NodePackSyncSummary(
            "unknown",
            requiredIds.Length,
            0,
            Array.Empty<string>(),
            $"Could not read installed models from {peer.ComputerName} (HTTP {status}).");
      }

      var bytes = await NodeInferenceEngineManager.ReadBoundedBytesAsync(
          response.Content,
          maxResponseBytes,
          $"{peer.ComputerName} /node/v1/packs",
          cancellationToken).ConfigureAwait(false);
      var body = JsonNode.Parse(bytes) as JsonObject
          ?? throw new InvalidDataException("Peer /node/v1/packs returned a non-object JSON payload.");

      var packStates = ParsePeerPackStates(body);
      var installed = 0;
      var installing = 0;
      var missing = new List<string>();
      foreach (var id in requiredIds)
      {
        if (packStates.TryGetValue(id, out var state))
        {
          if (state == "installed")
          {
            installed++;
            continue;
          }

          if (state == "installing")
          {
            installing++;
            continue;
          }
        }

        missing.Add(id);
      }

      if (installed == requiredIds.Length)
      {
        return new NodePackSyncSummary("synced", requiredIds.Length, installed, Array.Empty<string>(), null);
      }

      if (missing.Count == 0 && installing > 0)
      {
        return new NodePackSyncSummary("installing", requiredIds.Length, installed, Array.Empty<string>(), null);
      }

      return new NodePackSyncSummary("missing", requiredIds.Length, installed, missing, null);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException or JsonException or InvalidDataException)
    {
      return new NodePackSyncSummary(
          "unknown",
          requiredIds.Length,
          0,
          Array.Empty<string>(),
          $"Could not inspect models on {peer.ComputerName}: {ex.Message}");
    }
  }

  /// <summary>Ensures <paramref name="requiredPacks"/> are installed on <paramref name="peer"/> via <c>POST /node/v1/packs/ensure</c>.</summary>
  public static async Task<NodePackSyncOutcome> SyncPeerPacksAsync(
      PersistedComputeNode peer,
      IReadOnlyList<PoolModelPin> requiredPacks,
      string? nodeStateDirectory,
      int maxResponseBytes = MaxPeerResponseBytes,
      CancellationToken cancellationToken = default)
  {
    var requiredIds = requiredPacks.Select(p => p.Id).ToArray();
    if (requiredIds.Length == 0)
    {
      return new NodePackSyncOutcome(
          StatusCodes.Status200OK,
          Ok: true,
          Supported: true,
          SyncState: "synced",
          ReasonCode: "no_packs_required",
          RequestedPacks: Array.Empty<string>(),
          InstalledPacks: Array.Empty<string>(),
          StartedPacks: Array.Empty<string>(),
          Message: $"No AI vision packs are active on this library to sync to {peer.ComputerName}.");
    }

    var connection = TryResolvePeerConnection(peer, nodeStateDirectory);
    if (connection is null)
    {
      return new NodePackSyncOutcome(
          StatusCodes.Status400BadRequest,
          Ok: false,
          Supported: false,
          SyncState: "failed",
          ReasonCode: "invalid_peer_address",
          RequestedPacks: requiredIds,
          InstalledPacks: Array.Empty<string>(),
          StartedPacks: Array.Empty<string>(),
          Message: $"Compute Node '{peer.ComputerName}' does not have a valid network address.");
    }

    var payload = new JsonObject
    {
      ["packIds"] = new JsonArray(requiredIds.Select(id => (JsonNode)id).ToArray()),
    };

    try
    {
      using var http = CreatePeerHttpClient(connection, PeerSyncTimeout);
      using var request = new HttpRequestMessage(HttpMethod.Post, "/node/v1/packs/ensure")
      {
        Content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload.ToJsonString()))
        {
          Headers = { ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } },
        },
      };
      request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
      using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
      var status = (int)response.StatusCode;

      if (status is StatusCodes.Status404NotFound or StatusCodes.Status405MethodNotAllowed or StatusCodes.Status501NotImplemented)
      {
        var fallbackHint = $"Update Minnex Node on {peer.ComputerName}, or install the vision packs directly on that computer with 'minnex-node packs install'.";
        return new NodePackSyncOutcome(
            StatusCodes.Status501NotImplemented,
            Ok: false,
            Supported: false,
            SyncState: "unsupported",
            ReasonCode: "peer_pack_sync_unsupported",
            RequestedPacks: requiredIds,
            InstalledPacks: Array.Empty<string>(),
            StartedPacks: Array.Empty<string>(),
            Message: $"{peer.ComputerName} runs an older Minnex Node build (0.8.0) that does not support remote model sync.",
            Hint: fallbackHint);
      }

      if (status == StatusCodes.Status401Unauthorized)
      {
        return new NodePackSyncOutcome(
            StatusCodes.Status502BadGateway,
            Ok: false,
            Supported: true,
            SyncState: "failed",
            ReasonCode: "peer_auth_failed",
            RequestedPacks: requiredIds,
            InstalledPacks: Array.Empty<string>(),
            StartedPacks: Array.Empty<string>(),
            Message: $"{peer.ComputerName} rejected the compute pool credential.",
            Hint: $"Remove and pair {peer.ComputerName} again in Settings -> Compute Pool.");
      }

      if (status == StatusCodes.Status403Forbidden)
      {
        var (errCode, errMsg) = await TryReadPeerErrorAsync(
            response.Content,
            maxResponseBytes,
            $"{peer.ComputerName} /node/v1/packs/ensure",
            cancellationToken).ConfigureAwait(false);
        if (string.Equals(errCode, "remote_compute_disabled", StringComparison.Ordinal))
        {
          return new NodePackSyncOutcome(
              StatusCodes.Status403Forbidden,
              Ok: false,
              Supported: true,
              SyncState: "remote_disabled",
              ReasonCode: "remote_compute_disabled",
              RequestedPacks: requiredIds,
              InstalledPacks: Array.Empty<string>(),
              StartedPacks: Array.Empty<string>(),
              Message: $"AI compute sharing is turned off on {peer.ComputerName}.",
              Hint: $"Turn on 'Accept AI jobs from my other computers' in Minnex Photos -> Settings -> Compute Pool on {peer.ComputerName}.");
        }

        return new NodePackSyncOutcome(
            StatusCodes.Status502BadGateway,
            Ok: false,
            Supported: true,
            SyncState: "failed",
            ReasonCode: !string.IsNullOrWhiteSpace(errCode) ? errCode : "peer_forbidden",
            RequestedPacks: requiredIds,
            InstalledPacks: Array.Empty<string>(),
            StartedPacks: Array.Empty<string>(),
            Message: !string.IsNullOrWhiteSpace(errMsg)
                ? $"{peer.ComputerName} refused model sync: {errMsg}"
                : $"{peer.ComputerName} refused model sync (HTTP 403).");
      }

      var bytes = await NodeInferenceEngineManager.ReadBoundedBytesAsync(
          response.Content,
          maxResponseBytes,
          $"{peer.ComputerName} /node/v1/packs/ensure",
          cancellationToken).ConfigureAwait(false);

      JsonObject? body;
      try
      {
        body = bytes.Length == 0 ? null : JsonNode.Parse(bytes) as JsonObject;
      }
      catch (JsonException ex)
      {
        throw new InvalidDataException($"Peer {peer.ComputerName} returned malformed JSON from /node/v1/packs/ensure: {ex.Message}", ex);
      }

      if (!response.IsSuccessStatusCode)
      {
        var peerMsg = NodeJobs.ErrorMessage(body?["error"] ?? body) ?? $"Peer returned HTTP {status}.";
        return new NodePackSyncOutcome(
            StatusCodes.Status502BadGateway,
            Ok: false,
            Supported: true,
            SyncState: "failed",
            ReasonCode: "peer_pack_sync_failed",
            RequestedPacks: requiredIds,
            InstalledPacks: Array.Empty<string>(),
            StartedPacks: Array.Empty<string>(),
            Message: $"Could not sync AI models to {peer.ComputerName}: {peerMsg}");
      }

      if (body is null)
      {
        throw new InvalidDataException($"Peer {peer.ComputerName} returned an empty body from /node/v1/packs/ensure.");
      }

      return ParseEnsureResponse(peer.ComputerName, requiredIds, body);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (InvalidDataException ex)
    {
      return new NodePackSyncOutcome(
          StatusCodes.Status502BadGateway,
          Ok: false,
          Supported: true,
          SyncState: "failed",
          ReasonCode: "invalid_peer_response",
          RequestedPacks: requiredIds,
          InstalledPacks: Array.Empty<string>(),
          StartedPacks: Array.Empty<string>(),
          Message: ex.Message);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      return new NodePackSyncOutcome(
          StatusCodes.Status503ServiceUnavailable,
          Ok: false,
          Supported: true,
          SyncState: "offline",
          ReasonCode: "peer_offline",
          RequestedPacks: requiredIds,
          InstalledPacks: Array.Empty<string>(),
          StartedPacks: Array.Empty<string>(),
          Message: $"Could not reach {peer.ComputerName} to sync AI models: {ex.Message}",
          Hint: $"Check that {peer.ComputerName} is online and running Minnex Node.");
    }
  }

  /// <summary>Reads <c>GET /v1/tray</c> from local Minnex.Node, degrading gracefully on older <c>0.8.0</c> builds.</summary>
  public static async Task<NodeTrayStatus> ReadTrayStatusAsync(
      NodeEndpoint? endpoint,
      CancellationToken cancellationToken = default)
  {
    if (endpoint is null)
    {
      return new NodeTrayStatus(false, false, "Start Minnex Node to configure system tray visibility.");
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, LocalControlTimeout);
      using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/tray");
      request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
      using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
      var status = (int)response.StatusCode;
      if (status is StatusCodes.Status404NotFound or StatusCodes.Status405MethodNotAllowed or StatusCodes.Status501NotImplemented)
      {
        var activeFromControls = await TryReadControlsTrayActiveAsync(http, cancellationToken).ConfigureAwait(false);
        return new NodeTrayStatus(
            Supported: false,
            Enabled: activeFromControls,
            Hint: "This Minnex Node build (0.8.0) keeps its default tray state. Update Minnex Node to toggle it here.");
      }

      if (!response.IsSuccessStatusCode)
      {
        return new NodeTrayStatus(false, false, $"Minnex Node returned HTTP {status} for system tray status.");
      }

      var bytes = await NodeInferenceEngineManager.ReadBoundedBytesAsync(
          response.Content,
          MaxPeerResponseBytes,
          "Minnex Node /v1/tray",
          cancellationToken).ConfigureAwait(false);
      var body = JsonNode.Parse(bytes) as JsonObject
          ?? throw new InvalidDataException("Minnex Node /v1/tray returned a non-object JSON payload.");

      var supported = body["supported"] is JsonValue sv && sv.GetValueKind() is JsonValueKind.True or JsonValueKind.False
          ? sv.GetValue<bool>()
          : true;
      var enabled = body["enabled"] is JsonValue ev && ev.GetValueKind() is JsonValueKind.True or JsonValueKind.False
          ? ev.GetValue<bool>()
          : (body["active"] is JsonValue av && av.GetValueKind() == JsonValueKind.True);
      var hint = body["hint"] is JsonValue hv && hv.GetValueKind() == JsonValueKind.String ? hv.GetValue<string>() : null;
      return new NodeTrayStatus(supported, enabled, hint);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException or JsonException or InvalidDataException)
    {
      return new NodeTrayStatus(false, false, $"Could not read Minnex Node system tray status: {ex.Message}");
    }
  }

  /// <summary>Updates <c>PUT /v1/tray</c> on local Minnex.Node, failing truthfully on older <c>0.8.0</c> builds without <c>/v1/tray</c>.</summary>
  public static async Task<NodeControlOutcome> SetTrayEnabledAsync(
      NodeEndpoint? endpoint,
      bool enabled,
      CancellationToken cancellationToken = default)
  {
    if (endpoint is null)
    {
      return new NodeControlOutcome(
          StatusCodes.Status503ServiceUnavailable,
          Ok: false,
          Supported: false,
          ReasonCode: "node_unavailable",
          Message: "Minnex Node is not running. Start Minnex Node to change system tray visibility.");
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, LocalControlTimeout);
      var payload = new JsonObject { ["enabled"] = enabled };
      using var request = new HttpRequestMessage(HttpMethod.Put, "/v1/tray")
      {
        Content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload.ToJsonString()))
        {
          Headers = { ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } },
        },
      };
      request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
      using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
      var status = (int)response.StatusCode;

      if (status == StatusCodes.Status405MethodNotAllowed)
      {
        using var postReq = new HttpRequestMessage(HttpMethod.Post, "/v1/tray")
        {
          Content = new ByteArrayContent(Encoding.UTF8.GetBytes(payload.ToJsonString()))
          {
            Headers = { ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } },
          },
        };
        postReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var postResp = await http.SendAsync(postReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        status = (int)postResp.StatusCode;
        if (postResp.IsSuccessStatusCode)
        {
          return new NodeControlOutcome(
              StatusCodes.Status200OK,
              Ok: true,
              Supported: true,
              ReasonCode: "updated",
              Message: enabled ? "Minnex Node is now shown in the system tray." : "Minnex Node hidden from the system tray.");
        }

        if (IsTrayUnsupportedStatus(status))
        {
          return TrayUnsupportedOutcome();
        }

        // Read the POST error body while postResp is still alive (it is disposed when this block exits).
        return await TrayUpdateFailedOutcomeAsync(postResp.Content, status, cancellationToken).ConfigureAwait(false);
      }

      if (IsTrayUnsupportedStatus(status))
      {
        return TrayUnsupportedOutcome();
      }

      if (!response.IsSuccessStatusCode)
      {
        return await TrayUpdateFailedOutcomeAsync(response.Content, status, cancellationToken).ConfigureAwait(false);
      }

      return new NodeControlOutcome(
          StatusCodes.Status200OK,
          Ok: true,
          Supported: true,
          ReasonCode: "updated",
          Message: enabled ? "Minnex Node is now shown in the system tray." : "Minnex Node hidden from the system tray.");
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      return new NodeControlOutcome(
          StatusCodes.Status503ServiceUnavailable,
          Ok: false,
          Supported: false,
          ReasonCode: "node_unavailable",
          Message: $"Could not reach Minnex Node: {ex.Message}");
    }
  }

  /// <summary>
  /// Opens the local Minnex.Node browser dashboard via <c>POST /v1/dashboard/open</c> when available or by invoking
  /// <c>minnex-node open</c> with a bounded timeout and process-tree cleanup on older or CLI-driven builds.
  /// </summary>
  public static async Task<NodeControlOutcome> OpenDashboardAsync(
      NodeEndpoint? endpoint,
      string? appsDirectory = null,
      string? servicesDirectory = null,
      Func<ServiceCopy, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>>? runOpenCli = null,
      CancellationToken cancellationToken = default)
  {
    if (endpoint is not null)
    {
      try
      {
        using var http = NodeJobs.CreateHttpClient(endpoint, LocalControlTimeout);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/dashboard/open")
        {
          Content = new ByteArrayContent("{}"u8.ToArray())
          {
            Headers = { ContentType = new MediaTypeHeaderValue("application/json") },
          },
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (resp.IsSuccessStatusCode)
        {
          string? url = null;
          var bytes = await NodeInferenceEngineManager.ReadBoundedBytesAsync(resp.Content, MaxPeerResponseBytes, "/v1/dashboard/open", cancellationToken).ConfigureAwait(false);
          if (bytes.Length > 0)
          {
            try
            {
              var obj = JsonNode.Parse(bytes) as JsonObject;
              url = (string?)obj?["url"];
            }
            catch (JsonException)
            {
            }
          }

          return new NodeControlOutcome(
              StatusCodes.Status200OK,
              Ok: true,
              Supported: true,
              ReasonCode: "opened",
              Message: "Opened Minnex Node dashboard.",
              DashboardUrl: url);
        }
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
      {
      }
    }

    var folders = Minnex.Node.Client.MinnexFolders.For("node");
    var appsDir = appsDirectory ?? folders.Apps;
    var servicesDir = servicesDirectory ?? folders.Services;

    var copies = new List<ServiceCopy>(ServiceLauncher.InstalledCopies(servicesDir, "node"));
    try
    {
      if (ServiceLauncher.RecordCopy(ServiceLauncher.ReadAppRecord(appsDir, "node")) is { } fromRecord)
      {
        copies.Add(fromRecord);
      }
    }
    catch (Exception)
    {
    }

    var newest = ServiceLauncher.NewestCopy(copies);
    if (newest is null)
    {
      return new NodeControlOutcome(
          StatusCodes.Status503ServiceUnavailable,
          Ok: false,
          Supported: false,
          ReasonCode: "node_not_installed",
          Message: "Minnex Node is not installed on this computer.",
          Hint: "Start the packaged Minnex Photos desktop app to install Minnex Node.");
    }

    var runner = runOpenCli ?? RunMinnexNodeOpenProcessAsync;
    int exitCode;
    string stdout;
    string stderr;
    try
    {
      (exitCode, stdout, stderr) = await runner(newest, cancellationToken).ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
    {
      return new NodeControlOutcome(
          StatusCodes.Status503ServiceUnavailable,
          Ok: false,
          Supported: true,
          ReasonCode: "dashboard_open_failed",
          Message: $"Minnex Node dashboard could not be started: {ex.Message}",
          Hint: "Start the packaged Minnex Photos desktop app to repair or reinstall Minnex Node.");
    }

    var combined = $"{stdout}\n{stderr}".Trim();
    if (exitCode == 0)
    {
      var firstLine = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
      var url = firstLine is not null && firstLine.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) ? firstLine : null;
      return new NodeControlOutcome(
          StatusCodes.Status200OK,
          Ok: true,
          Supported: true,
          ReasonCode: "opened",
          Message: "Opened Minnex Node dashboard.",
          DashboardUrl: url);
    }

    if (combined.Contains("Unknown argument", StringComparison.OrdinalIgnoreCase)
        || combined.Contains("unrecognized", StringComparison.OrdinalIgnoreCase)
        || combined.Contains("unknown command", StringComparison.OrdinalIgnoreCase))
    {
      return new NodeControlOutcome(
          StatusCodes.Status501NotImplemented,
          Ok: false,
          Supported: false,
          ReasonCode: "dashboard_unsupported",
          Message: $"Minnex Node {newest.Version} does not include a standalone browser dashboard yet.",
          Hint: "Update Minnex Node for the standalone dashboard, or manage compute nodes and inference engines right here in Settings.");
    }

    return new NodeControlOutcome(
        StatusCodes.Status503ServiceUnavailable,
        Ok: false,
        Supported: true,
        ReasonCode: "dashboard_open_failed",
        Message: string.IsNullOrWhiteSpace(combined)
            ? $"Minnex Node exited with code {exitCode} when opening the dashboard."
            : $"Minnex Node dashboard could not be opened: {combined}");
  }

  private static bool IsTrayUnsupportedStatus(int status) =>
      status is StatusCodes.Status404NotFound or StatusCodes.Status405MethodNotAllowed or StatusCodes.Status501NotImplemented;

  private static NodeControlOutcome TrayUnsupportedOutcome() => new(
      StatusCodes.Status501NotImplemented,
      Ok: false,
      Supported: false,
      ReasonCode: "tray_toggle_unsupported",
      Message: "This Minnex Node build (0.8.0) does not support toggling the system tray icon from Settings.",
      Hint: "Update Minnex Node to control system tray visibility from Settings.");

  private static async Task<NodeControlOutcome> TrayUpdateFailedOutcomeAsync(HttpContent content, int status, CancellationToken cancellationToken)
  {
    var errBytes = await NodeInferenceEngineManager.ReadBoundedBytesAsync(content, MaxPeerResponseBytes, "/v1/tray", cancellationToken).ConfigureAwait(false);
    JsonObject? errObj = null;
    try { errObj = errBytes.Length > 0 ? JsonNode.Parse(errBytes) as JsonObject : null; } catch (JsonException) { }
    var msg = NodeJobs.ErrorMessage(errObj?["error"] ?? errObj) ?? $"Minnex Node rejected the tray change (HTTP {status}).";
    return new NodeControlOutcome(
        StatusCodes.Status502BadGateway,
        Ok: false,
        Supported: true,
        ReasonCode: "tray_update_failed",
        Message: msg);
  }

  internal static readonly TimeSpan ProcessOutputDrainGrace = TimeSpan.FromMilliseconds(250);

  private static async Task<(int ExitCode, string Stdout, string Stderr)> RunMinnexNodeOpenProcessAsync(
      ServiceCopy copy,
      CancellationToken cancellationToken)
  {
    var psi = new ProcessStartInfo(copy.Command)
    {
      UseShellExecute = false,
      CreateNoWindow = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      WorkingDirectory = Path.GetDirectoryName(copy.Command) ?? Environment.CurrentDirectory,
      StandardOutputEncoding = Encoding.UTF8,
      StandardErrorEncoding = Encoding.UTF8,
    };
    foreach (var arg in copy.Args)
    {
      psi.ArgumentList.Add(arg);
    }

    psi.ArgumentList.Add("open");

    using var process = Process.Start(psi)
        ?? throw new IOException($"Could not start '{copy.Command} open'.");
    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    deadline.CancelAfter(DashboardOpenTimeout);

    using var drain = new CancellationTokenSource();
    var stdoutTask = process.StandardOutput.ReadToEndAsync(drain.Token);
    var stderrTask = process.StandardError.ReadToEndAsync(drain.Token);
    try
    {
      await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
      drain.Cancel();
      if (!process.HasExited)
      {
        TryKillProcessTree(process);
      }

      if (cancellationToken.IsCancellationRequested)
      {
        throw;
      }

      return (124, string.Empty, "Timed out waiting for 'minnex-node open' to finish.");
    }

    // The CLI has exited. A launched browser or Node child may inherit the pipes and keep them open,
    // so drain both outputs within one short grace period and never kill the launched tree here.
    var (stdout, stderr) = await DrainProcessOutputsAsync(stdoutTask, stderrTask, ProcessOutputDrainGrace).ConfigureAwait(false);
    drain.Cancel();
    return (process.ExitCode, stdout, stderr);
  }

  /// <summary>
  /// Waits up to <paramref name="grace"/> in total for both output reads to finish. A read that is not done, or that
  /// failed, gives an empty string.
  /// </summary>
  internal static async Task<(string Stdout, string Stderr)> DrainProcessOutputsAsync(Task<string> stdoutTask, Task<string> stderrTask, TimeSpan grace)
  {
    var both = Task.WhenAll(stdoutTask, stderrTask);
    await Task.WhenAny(both, Task.Delay(grace)).ConfigureAwait(false);
    return (Completed(stdoutTask), Completed(stderrTask));

    static string Completed(Task<string> read)
    {
      if (read.IsCompletedSuccessfully)
      {
        return read.Result;
      }

      _ = read.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
      return string.Empty;
    }
  }

  private static void TryKillProcessTree(Process process)
  {
    try
    {
      if (!process.HasExited)
      {
        process.Kill(entireProcessTree: true);
      }
    }
    catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
    {
    }
  }

  private static async Task<bool> TryReadControlsTrayActiveAsync(HttpClient http, CancellationToken cancellationToken)
  {
    try
    {
      using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/controls");
      req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
      using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
      if (!resp.IsSuccessStatusCode)
      {
        return false;
      }

      var bytes = await NodeInferenceEngineManager.ReadBoundedBytesAsync(resp.Content, MaxPeerResponseBytes, "/v1/controls", cancellationToken).ConfigureAwait(false);
      var obj = JsonNode.Parse(bytes) as JsonObject;
      return obj?["tray"]?["active"] is JsonValue av && av.GetValueKind() == JsonValueKind.True;
    }
    catch (Exception)
    {
      return false;
    }
  }

  private static Dictionary<string, string> ParsePeerPackStates(JsonObject body)
  {
    var arr = body["items"] as JsonArray
        ?? body["packs"] as JsonArray
        ?? throw new InvalidDataException("Peer /node/v1/packs response is missing an 'items' array.");
    var dict = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var entry in arr)
    {
      if (entry is not JsonObject obj)
      {
        throw new InvalidDataException("Peer /node/v1/packs item must be a JSON object.");
      }

      var id = obj["id"] is JsonValue iv && iv.GetValueKind() == JsonValueKind.String && iv.GetValue<string>() is { Length: > 0 } idText
          ? idText
          : throw new InvalidDataException("Peer /node/v1/packs item is missing required string 'id'.");
      var state = obj["state"] is JsonValue sv && sv.GetValueKind() == JsonValueKind.String && sv.GetValue<string>() is { Length: > 0 } stText
          ? stText
          : throw new InvalidDataException($"Peer /node/v1/packs item '{id}' is missing required string 'state'.");
      dict[id] = state;
    }

    return dict;
  }

  internal static NodePackSyncOutcome ParseEnsureResponse(string computerName, string[] requiredIds, JsonObject body)
  {
    var installed = new List<string>();
    var started = new List<string>();
    var failed = new List<string>();

    if (body["items"] is JsonArray itemsArr || body["packs"] is JsonArray)
    {
      var arr = (body["items"] as JsonArray) ?? (body["packs"] as JsonArray)!;
      foreach (var item in arr)
      {
        if (item is not JsonObject pObj)
        {
          throw new InvalidDataException($"Peer {computerName} /node/v1/packs/ensure item must be a JSON object.");
        }

        var id = pObj["id"] is JsonValue iv && iv.GetValueKind() == JsonValueKind.String && iv.GetValue<string>() is { Length: > 0 } idText
            ? idText
            : throw new InvalidDataException($"Peer {computerName} /node/v1/packs/ensure item is missing 'id'.");
        var state = pObj["state"] is JsonValue sv && sv.GetValueKind() == JsonValueKind.String
            ? sv.GetValue<string>().Replace('_', '-')
            : string.Empty;
        if (state == "installed")
        {
          installed.Add(id);
        }
        else if (state is "installing" or "queued" or "starting")
        {
          started.Add(id);
        }
        else
        {
          // Failed, refused, needs-acceptance, and unknown states are never counted as synced models.
          failed.Add(id);
        }
      }
    }
    else
    {
      ReadStringListInto(body["installedPacks"] ?? body["installed"], installed);
      ReadStringListInto(body["startedPacks"] ?? body["installing"], started);
      ReadStringListInto(body["failedPacks"] ?? body["failed"], failed);
      if (installed.Count == 0 && started.Count == 0 && failed.Count == 0)
      {
        throw new InvalidDataException($"Peer {computerName} /node/v1/packs/ensure response did not report pack states.");
      }
    }

    // A requested pack that the peer never reports is not synced either (enforced for both response shapes).
    var reported = installed.Concat(started).Concat(failed).ToHashSet(StringComparer.Ordinal);
    failed.AddRange(requiredIds.Where(id => !reported.Contains(id)));

    if (failed.Count > 0)
    {
      if (installed.Count > 0 || started.Count > 0)
      {
        return new NodePackSyncOutcome(
            StatusCodes.Status502BadGateway,
            Ok: false,
            Supported: true,
            SyncState: "partial",
            ReasonCode: "partial_peer_pack_sync",
            RequestedPacks: requiredIds,
            InstalledPacks: installed,
            StartedPacks: started,
            Message: $"Synced {installed.Count + started.Count} of {requiredIds.Length} AI models on {computerName}; could not install {string.Join(", ", failed)}.");
      }

      return new NodePackSyncOutcome(
          StatusCodes.Status502BadGateway,
          Ok: false,
          Supported: true,
          SyncState: "failed",
          ReasonCode: "peer_pack_sync_failed",
          RequestedPacks: requiredIds,
          InstalledPacks: installed,
          StartedPacks: started,
          Message: $"Could not install AI models on {computerName}: {string.Join(", ", failed)}.");
    }

    var syncState = started.Count > 0 ? "installing" : "synced";
    var message = started.Count > 0
        ? $"Started syncing {started.Count} AI {(started.Count == 1 ? "model" : "models")} on {computerName} ({installed.Count} already installed)."
        : $"All {installed.Count} active AI {(installed.Count == 1 ? "model is" : "models are")} ready on {computerName}.";

    return new NodePackSyncOutcome(
        StatusCodes.Status200OK,
        Ok: true,
        Supported: true,
        SyncState: syncState,
        ReasonCode: syncState,
        RequestedPacks: requiredIds,
        InstalledPacks: installed,
        StartedPacks: started,
        Message: message);
  }

  private static void ReadStringListInto(JsonNode? node, List<string> target)
  {
    if (node is not JsonArray arr)
    {
      return;
    }

    foreach (var entry in arr)
    {
      if (entry is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is { Length: > 0 } s)
      {
        target.Add(s);
      }
      else if (entry is JsonObject obj && obj["id"] is JsonValue iv && iv.GetValueKind() == JsonValueKind.String && iv.GetValue<string>() is { Length: > 0 } id)
      {
        target.Add(id);
      }
    }
  }

  private static HttpClient CreatePeerHttpClient(PeerConnectionInfo connection, TimeSpan timeout)
  {
    var handler = new SocketsHttpHandler
    {
      UseProxy = false,
      AllowAutoRedirect = false,
    };

    if (!string.IsNullOrWhiteSpace(connection.TlsCertSha256))
    {
      // A configured pin is always enforced, even for CA-trusted certificates; an invalid pin fails closed.
      var expectedPinBytes = TryParseCertPin(connection.TlsCertSha256);
      handler.SslOptions = new SslClientAuthenticationOptions
      {
        RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            expectedPinBytes is not null && CertificateMatchesPin(certificate, expectedPinBytes),
      };
    }

    var client = new HttpClient(handler)
    {
      BaseAddress = connection.BaseUri,
      Timeout = timeout,
    };
    if (!string.IsNullOrWhiteSpace(connection.BearerToken))
    {
      client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", connection.BearerToken);
    }

    return client;
  }

  private static async Task<(string? Code, string? Message)> TryReadPeerErrorAsync(
      HttpContent content,
      int maxResponseBytes,
      string label,
      CancellationToken cancellationToken)
  {
    try
    {
      var bytes = await NodeInferenceEngineManager.ReadBoundedBytesAsync(
          content,
          maxResponseBytes,
          label,
          cancellationToken).ConfigureAwait(false);
      if (bytes.Length == 0)
      {
        return (null, null);
      }

      if (JsonNode.Parse(bytes) is not JsonObject body)
      {
        return (null, null);
      }

      var errObj = body["error"] as JsonObject;
      var code = errObj?["code"] is JsonValue cv && cv.GetValueKind() == JsonValueKind.String
          ? cv.GetValue<string>()
          : null;
      var message = NodeJobs.ErrorMessage(errObj ?? body);
      return (code, message);
    }
    catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
    {
      return (null, null);
    }
  }

  /// <summary>Parses a SHA-256 certificate pin (64 hex chars, optional ':' separators); returns null when invalid.</summary>
  internal static byte[]? TryParseCertPin(string? pin)
  {
    var hex = (pin ?? string.Empty).Trim().Replace(":", string.Empty, StringComparison.Ordinal);
    if (hex.Length != 64 || !hex.All(Uri.IsHexDigit))
    {
      return null;
    }

    return Convert.FromHexString(hex);
  }

  /// <summary>Compares the SHA-256 of the certificate's raw DER bytes against the pin. Does not dispose the certificate (owned by SslStream).</summary>
  internal static bool CertificateMatchesPin(X509Certificate? certificate, byte[] expectedPinBytes)
  {
    if (certificate is null || expectedPinBytes.Length != 32)
    {
      return false;
    }

    var actual = SHA256.HashData(certificate.GetRawCertData());
    return CryptographicOperations.FixedTimeEquals(actual, expectedPinBytes);
  }
}
