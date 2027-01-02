using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Minnex.Node.Client;
using Minnex.Photos.Pipeline;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Photos.Sidecar;

/// <summary>One active network address exposed by this computer for paired access.</summary>
public sealed record NetworkAddressInfo(
    string Address,
    string Kind,
    string Label,
    bool IsTailscale = false);

/// <summary>A Minnex Photos computer found by on-demand discovery while Connect to another computer is open.</summary>
public sealed record DiscoveredComputer(
    string Id,
    string ComputerName,
    string IpAddress,
    string OsName,
    string HardwareSummary,
    int PhotoCount,
    string GatewayUrl,
    bool IsTailscale = false);

/// <summary>A paired compute Node's live hardware and throughput telemetry.</summary>
public sealed record ComputeNodeTelemetry(
    string Id,
    string ComputerName,
    bool IsThisComputer,
    string IpAddress,
    string HardwareModel,
    string HardwareCapacity,
    bool Enabled,
    bool Online,
    string State,
    string? ActiveStage,
    double PhotosPerSecond,
    string? LastSeenAt,
    NodePackSyncSummary? PackSync = null);

/// <summary>Live external LLM backend summary reported by Minnex.Node.</summary>
public sealed record ExternalBackendSummary(
    string Id,
    string Name,
    string Status,
    string? Detail);

/// <summary>A paired device entry reported by Minnex.Node (<c>GET /v1/network/status</c>).</summary>
public sealed record NodePairedDeviceInfo(
    string Id,
    string Name,
    string Kind,
    string PairedAt,
    string LastActiveAt);

/// <summary>Live TLS 1.3 and PQC pairing protocol posture reported by Minnex.Node.</summary>
public sealed record TransportSecuritySnapshot(
    string? TlsProtocol,
    string? TlsKeyExchangeGroup,
    bool PostQuantumTlsActive,
    string? PairingProtocol,
    IReadOnlyList<string>? SupportedPairingProtocols = null);

/// <summary>Live gateway, pairing, and paired-device snapshot read from Minnex.Node.</summary>
public sealed record NodeNetworkStatusSnapshot(
    bool Available,
    bool GatewayEnabled,
    bool GatewayListening,
    int? Port,
    string? BindAddress,
    string? GatewayUrl,
    bool RemoteCompute,
    PairingSessionView? ActivePairing,
    IReadOnlyList<NodePairedDeviceInfo> PairedDevices,
    int? HttpPort = null,
    bool RequireHttps = true,
    TransportSecuritySnapshot? TransportSecurity = null,
    bool? PhotosShared = null,
    bool? PhotosAllowEdits = null);

/// <summary>Aggregate compute pool telemetry read from Minnex.Node or a test backend.</summary>
public sealed record ComputePoolSnapshot(
    IReadOnlyList<ComputeNodeTelemetry> Nodes,
    double CombinedPhotosPerSecond,
    int QueueItems,
    int? EtaSeconds,
    IReadOnlyList<string> ConnectedApps,
    IReadOnlyList<string> InstalledModels,
    IReadOnlyList<ExternalBackendSummary> ExternalBackends,
    NodeTrayStatus? Tray = null,
    bool? AllowRemoteCompute = null,
    bool? AutostartEnabled = null,
    NodeUpdateStatus? NodeUpdateStatus = null);

/// <summary>Live sharing authorization snapshot resolved from Minnex.Node <c>GET /v1/network/policy</c>.</summary>
public sealed record LiveSharePolicySnapshot(
    bool Enabled,
    bool AllowEdits,
    long ShareGeneration = 0);

/// <summary>Gateway configuration synchronized with Minnex.Node when network access changes.</summary>
public sealed record NetworkGatewayConfig(
    bool Enabled,
    int Port,
    string? BindAddress,
    string ComputerName,
    bool RequireHttps = true,
    bool AllowEdits = false,
    string? LibraryId = null);

/// <summary>Result of synchronizing the shared HTTPS gateway with Minnex.Node.</summary>
public sealed record GatewaySyncResult(
    bool Ok,
    string? Error = null,
    string? GatewayBaseUrl = null);

/// <summary>Result of renaming a paired viewer device.</summary>
public sealed record RenameDeviceOutcome(
    int StatusCode,
    bool Ok,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    string? Name = null);

/// <summary>
/// Platform and Minnex.Node seam for <see cref="NetworkDevicesService"/>. Production enumerates active NICs,
/// inspects local hardware, and bridges to Minnex.Node; tests inject deterministic doubles so neither host NICs
/// nor user OS autostart folders are touched.
/// </summary>
public interface INetworkDevicesBackend
{
  string ReadDefaultComputerName();

  IReadOnlyList<NetworkAddressInfo> ReadHostAddresses();

  Task<IReadOnlyList<NetworkAddressInfo>> ReadHostAddressesAsync(CancellationToken cancellationToken) =>
      Task.FromResult(ReadHostAddresses());

  string ReadThisComputerHardwareModel();

  string ReadThisComputerHardwareCapacity();

  Task<IReadOnlyList<DiscoveredComputer>> DiscoverAsync(CancellationToken cancellationToken);

  Task<GatewaySyncResult> SyncGatewayAsync(NetworkGatewayConfig config, CancellationToken cancellationToken);

  Task<ComputePoolSnapshot> ReadComputePoolAsync(
      IReadOnlyList<PersistedComputeNode> configuredNodes,
      bool thisComputerEnabled,
      bool paused,
      string computerName,
      string primaryAddress,
      CancellationToken cancellationToken);

  Task<bool> SetAutostartAsync(bool enabled, CancellationToken cancellationToken);

  Task<(bool Ok, string? Error, PersistedComputeNode? Node)> PairRemoteNodeAsync(
      string computerName,
      string address,
      string pairingCode,
      string? hardwareModel,
      string? hardwareCapacity,
      CancellationToken cancellationToken);
  Task<(bool Ok, string? Error, PairingSessionView? Session)> OpenNodePairingWindowAsync(
      CancellationToken cancellationToken) =>
      Task.FromResult<(bool Ok, string? Error, PairingSessionView? Session)>((false, "Minnex Node is not available in this backend.", null));

  Task<(bool Ok, string? Error, PairingSessionView? Session)> OpenNodePairingWindowAsync(
      bool enableRemoteCompute,
      CancellationToken cancellationToken) =>
      OpenNodePairingWindowAsync(cancellationToken);

  Task<(bool Ok, string? Error, PairingSessionView? Session)> OpenScopedPairingAsync(
      ScopedPairRequest request,
      CancellationToken cancellationToken) =>
      OpenNodePairingWindowAsync(request.EnableRemoteCompute, cancellationToken);

  Task<(bool Ok, string? Error)> ClosePairingInviteAsync(
      string inviteId,
      CancellationToken cancellationToken) =>
      Task.FromResult<(bool Ok, string? Error)>((false, "Minnex Node is not available in this backend."));

  Task<(bool Ok, string? Error)> ToggleLocalWorkerAsync(
      bool enabled,
      CancellationToken cancellationToken) =>
      ToggleComputeNodeAsync("local", enabled, cancellationToken);

  Task<(bool Ok, string? Error, bool Enabled)> SetRemoteComputeAsync(
      bool enabled,
      CancellationToken cancellationToken) =>
      Task.FromResult<(bool Ok, string? Error, bool Enabled)>((false, "Minnex Node is not available in this backend.", false));

  Task<NodeNetworkStatusSnapshot?> ReadNodeNetworkStatusAsync(CancellationToken cancellationToken) =>
      Task.FromResult<NodeNetworkStatusSnapshot?>(null);

  Task<NodeNetworkStatusSnapshot?> ReadNodeNetworkStatusAsync(string? activeLibraryId, CancellationToken cancellationToken) =>
      ReadNodeNetworkStatusAsync(cancellationToken);

  /// <summary>
  /// Resolves live sharing authorization directly from Minnex.Node (<c>GET /v1/network/policy</c>).
  /// Returns <c>null</c> only when Minnex.Node integration is not configured on this backend; otherwise returns
  /// an authoritative snapshot failing closed (<c>Enabled: false</c>) if Node is unreachable or denies sharing.
  /// </summary>
  Task<LiveSharePolicySnapshot?> ResolveLiveSharePolicyAsync(string? activeLibraryId, CancellationToken cancellationToken) =>
      Task.FromResult<LiveSharePolicySnapshot?>(null);

  Task<bool> RevokeNodeDeviceAsync(string deviceId, CancellationToken cancellationToken) =>
      Task.FromResult(false);

  Task<RenameDeviceOutcome> RenameNodeDeviceAsync(string deviceId, string name, CancellationToken cancellationToken) =>
      Task.FromResult(new RenameDeviceOutcome(
          StatusCodes.Status501NotImplemented,
          Ok: false,
          ErrorCode: "device_rename_unsupported",
          ErrorMessage: "This Minnex Node build does not support renaming paired devices yet."));

  Task<NodePackSyncOutcome> SyncNodePacksAsync(
      PersistedComputeNode peer,
      CancellationToken cancellationToken);

  Task<NodeControlOutcome> SetNodeTrayAsync(
      bool enabled,
      CancellationToken cancellationToken);

  Task<NodeControlOutcome> OpenNodeDashboardAsync(CancellationToken cancellationToken);

  /// <summary>Resolves a compute pool peer known to Minnex Node (<c>compute-pool.json</c> or live <c>/v1/pool</c>).</summary>
  Task<PersistedComputeNode?> ResolvePoolPeerAsync(string nodeId, CancellationToken cancellationToken) =>
      Task.FromResult<PersistedComputeNode?>(null);

  Task<(bool Ok, string? Error)> ToggleComputeNodeAsync(string nodeId, bool enabled, CancellationToken cancellationToken) =>
      Task.FromResult<(bool Ok, string? Error)>((false, "Minnex Node is not available in this backend."));

  Task<(bool Ok, string? Error)> RemoveComputeNodeAsync(string nodeId, CancellationToken cancellationToken) =>
      Task.FromResult<(bool Ok, string? Error)>((false, "Minnex Node is not available in this backend."));
}

/// <summary>Persisted remote compute Node entry stored in <c>network-devices.json</c>.</summary>
public sealed class PersistedComputeNode
{
  public string Id { get; set; } = string.Empty;

  public string ComputerName { get; set; } = string.Empty;

  public string IpAddress { get; set; } = string.Empty;

  public string HardwareModel { get; set; } = "CPU compute";

  public string HardwareCapacity { get; set; } = string.Empty;

  public bool Enabled { get; set; } = true;

  public string PairedAt { get; set; } = string.Empty;
}

/// <summary>Persisted paired desktop or mobile device credential metadata.</summary>
public sealed class PersistedPairedDevice
{
  public string Id { get; set; } = string.Empty;

  public string Name { get; set; } = string.Empty;

  public string Kind { get; set; } = "browser";

  public string TokenHash { get; set; } = string.Empty;

  public string PairedAt { get; set; } = string.Empty;

  public string LastActiveAt { get; set; } = string.Empty;

  public string? RevokedAt { get; set; }
}

/// <summary>Persisted short-lived 8-character pairing session (shared between engine and CLI).</summary>
public sealed class PersistedPairingSession
{
  public string Id { get; set; } = string.Empty;

  public string Code { get; set; } = string.Empty;

  public string CreatedAt { get; set; } = string.Empty;

  public string ExpiresAt { get; set; } = string.Empty;

  public int FailedAttempts { get; set; }

  public bool Invalidated { get; set; }
}

/// <summary>JSON state file persisted atomically under the library state directory.</summary>
public sealed class NetworkDevicesState
{
  public int Version { get; set; } = 1;

  public string? ComputerName { get; set; }

  public bool AllowNetworkAccess { get; set; }

  public int GatewayPort { get; set; }

  public string? BindAddress { get; set; }

  public bool HasCustomGatewayOverride { get; set; }

  public bool RequireHttps { get; set; } = true;

  public bool AllowEdits { get; set; }

  public bool ThisComputerComputeEnabled { get; set; } = true;

  public bool AllowRemoteCompute { get; set; }

  public bool StartNodeOnSignIn { get; set; }

  public bool ComputePausedIndefinitely { get; set; }

  public string? ComputePausedUntil { get; set; }

  public PersistedPairingSession? ActivePairing { get; set; }

  public List<PersistedPairedDevice> PairedDevices { get; set; } = new();
}

/// <summary>Production backend reading real machine identity, active network interfaces, hardware facts, on-demand mDNS, and Minnex.Node HTTP APIs.</summary>
internal sealed class SystemNetworkDevicesBackend : INetworkDevicesBackend
{
  private static readonly TimeSpan NodeTimeout = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan DiscoveryWindow = TimeSpan.FromMilliseconds(900);
  private static readonly IPAddress MdnsMulticastAddress = IPAddress.Parse("224.0.0.251");
  private const int MdnsPort = 5353;

  private readonly IPipelineHardwareFactsProvider hardware;
  private readonly Func<CancellationToken, Task<NodeEndpoint?>>? connectNode;
  private readonly Func<IReadOnlyList<string>> installedModels;
  private readonly Func<int> activeQueueItems;
  private readonly Func<CancellationToken, Task<IReadOnlyList<PoolModelPin>>> enabledVisionPacks;
  private readonly Func<CancellationToken, Task<NodeEndpoint?>>? probeNode;
  private readonly string? nodeStateDirectory;
  private readonly string? appsDirectory;
  private readonly string? servicesDirectory;
  private readonly Func<ServiceCopy, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>>? runOpenCli;

  public SystemNetworkDevicesBackend(
      IPipelineHardwareFactsProvider? hardware = null,
      Func<IReadOnlyList<string>>? installedModels = null,
      Func<int>? activeQueueItems = null,
      Func<CancellationToken, Task<NodeEndpoint?>>? connectNode = null,
      Func<CancellationToken, Task<IReadOnlyList<PoolModelPin>>>? enabledVisionPacks = null,
      string? nodeStateDirectory = null,
      string? appsDirectory = null,
      string? servicesDirectory = null,
      Func<ServiceCopy, CancellationToken, Task<(int ExitCode, string Stdout, string Stderr)>>? runOpenCli = null,
      Func<CancellationToken, Task<NodeEndpoint?>>? probeNode = null)
  {
    this.hardware = hardware ?? new DefaultPipelineHardwareFactsProvider();
    this.installedModels = installedModels ?? (() => Array.Empty<string>());
    this.activeQueueItems = activeQueueItems ?? (() => 0);
    this.connectNode = connectNode;
    this.probeNode = probeNode;
    this.enabledVisionPacks = enabledVisionPacks ?? (_ => Task.FromResult<IReadOnlyList<PoolModelPin>>(Array.Empty<PoolModelPin>()));
    this.nodeStateDirectory = nodeStateDirectory;
    this.appsDirectory = appsDirectory;
    this.servicesDirectory = servicesDirectory;
    this.runOpenCli = runOpenCli;
  }

  public string ReadDefaultComputerName()
  {
    var name = Environment.MachineName?.Trim();
    return string.IsNullOrWhiteSpace(name) ? "This computer" : name;
  }

  public IReadOnlyList<NetworkAddressInfo> ReadHostAddresses() => Array.Empty<NetworkAddressInfo>();

  public async Task<IReadOnlyList<NetworkAddressInfo>> ReadHostAddressesAsync(CancellationToken cancellationToken)
  {
    // Minnex.Node is the single source of truth for reachable host addresses; never duplicate NIC scanning here.
    var endpoint = await TryProbeNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return Array.Empty<NetworkAddressInfo>();
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      var pairObj = await TryGetJsonAsync(http, "/v1/network/pair", cancellationToken).ConfigureAwait(false);
      var options = ParseNodeAddressOptions(pairObj?["addresses"] as JsonArray);
      if (options.Count == 0)
      {
        return Array.Empty<NetworkAddressInfo>();
      }

      return options
          .Select(o => new NetworkAddressInfo(o.Address, o.IsTailscale ? "vpn" : "lan", o.Label, o.IsTailscale))
          .ToList();
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
    {
      Console.Error.WriteLine($"Could not read host addresses from Minnex Node: {ex.Message}");
      return Array.Empty<NetworkAddressInfo>();
    }
  }

  public string ReadThisComputerHardwareModel()
  {
    try
    {
      var facts = hardware.Detect();
      if (facts.HasGpu)
      {
        return $"Hardware GPU + {RuntimeInformation.OSArchitecture} CPU ({facts.CpuCores} threads)";
      }

      if (facts.CpuCores > 0)
      {
        return $"{RuntimeInformation.OSArchitecture} CPU ({facts.CpuCores} threads)";
      }
    }
    catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or InvalidOperationException)
    {
      Console.Error.WriteLine($"Could not detect local hardware model: {ex.Message}");
    }

    return $"{RuntimeInformation.OSArchitecture} CPU ({Environment.ProcessorCount} threads)";
  }

  public string ReadThisComputerHardwareCapacity()
  {
    try
    {
      var facts = hardware.Detect();
      if (facts.AvailableMemoryBytes > 0)
      {
        var gb = Math.Max(1, Math.Round(facts.AvailableMemoryBytes / (1024.0 * 1024.0 * 1024.0)));
        return $"{facts.CpuCores} cores, {gb:0} GB RAM";
      }

      return $"{facts.CpuCores} cores";
    }
    catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or InvalidOperationException)
    {
      Console.Error.WriteLine($"Could not detect local hardware capacity: {ex.Message}");
      return $"{Environment.ProcessorCount} cores";
    }
  }

  public async Task<IReadOnlyList<DiscoveredComputer>> DiscoverAsync(CancellationToken cancellationToken)
  {
    // On-demand discovery runs only when explicitly invoked by the open Connect to another computer screen.
    // Offline validation disables multicast sockets explicitly via MINNEX_DISABLE_NETWORK=1.
    if (Environment.GetEnvironmentVariable("MINNEX_DISABLE_NETWORK") == "1")
    {
      return Array.Empty<DiscoveredComputer>();
    }

    return await ProbeMdnsOnceAsync(cancellationToken).ConfigureAwait(false);
  }

  public async Task<GatewaySyncResult> SyncGatewayAsync(NetworkGatewayConfig config, CancellationToken cancellationToken)
  {
    if (!config.RequireHttps)
    {
      return new GatewaySyncResult(false, "Authenticated HTTPS is mandatory for library sharing.");
    }

    var endpoint = await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      if (!config.Enabled)
      {
        return new GatewaySyncResult(true);
      }

      return new GatewaySyncResult(false, "Minnex Node is not running. Start Minnex Node to share this library on your network.");
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      var scopedKey = !string.IsNullOrWhiteSpace(config.LibraryId) ? $"photos:{config.LibraryId.Trim()}" : null;
      SecurityPolicy? prefetchedPolicy = null;
      var useScopedKey = false;
      var policyEndpointUnsupported = false;

      // When an active libraryId is known, inspect GET /v1/network/policy solely to determine whether a scoped
      // "photos:<libraryId>" share entry is already configured on Minnex.Node — never resending sibling entries.
      if (scopedKey is not null)
      {
        using var getPolicyReq = new HttpRequestMessage(HttpMethod.Get, "/v1/network/policy");
        getPolicyReq.Headers.Accept.ParseAdd("application/json");
        using var getPolicyResp = await http.SendAsync(getPolicyReq, cancellationToken).ConfigureAwait(false);
        if (getPolicyResp.IsSuccessStatusCode)
        {
          var policyText = await getPolicyResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
          prefetchedPolicy = SecurityPolicy.FromJson(TryParseJsonObject(policyText));
          useScopedKey = prefetchedPolicy.Capabilities.ShareApps.ContainsKey(scopedKey);
        }
        else if (getPolicyResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
          policyEndpointUnsupported = true;
        }
        else
        {
          var errText = await getPolicyResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
          return new GatewaySyncResult(false, TryReadErrorMessage(errText) ?? $"Minnex Node policy read failed ({(int)getPolicyResp.StatusCode}).");
        }
      }

      if (!policyEndpointUnsupported)
      {
        var shareKey = useScopedKey ? scopedKey! : "photos";
        var shareLibraryId = useScopedKey ? config.LibraryId!.Trim() : null;
        var shareEntryPatch = new JsonObject
        {
          ["enabled"] = config.Enabled,
          ["app"] = "photos",
          ["libraryId"] = shareLibraryId,
          ["allowEdits"] = config.AllowEdits,
        };
        var transportPatch = new JsonObject
        {
          ["requireHttps"] = true,
          ["bindAddress"] = string.IsNullOrWhiteSpace(config.BindAddress) ? null : config.BindAddress.Trim(),
        };
        if (config.Port >= 1024)
        {
          transportPatch["port"] = config.Port;
        }

        var patchPayload = new JsonObject
        {
          ["capabilities"] = new JsonObject
          {
            ["shareApps"] = new JsonObject
            {
              [shareKey] = shareEntryPatch,
            },
          },
          ["transport"] = transportPatch,
        };
        var trimmedComputerName = string.IsNullOrWhiteSpace(config.ComputerName) ? null : config.ComputerName.Trim();
        var includedComputerNameInPatch = trimmedComputerName is { Length: >= 1 and <= 120 } && !trimmedComputerName.Any(char.IsControl);
        if (includedComputerNameInPatch)
        {
          patchPayload["computerName"] = trimmedComputerName;
        }

        using var patchReq = new HttpRequestMessage(HttpMethod.Patch, "/v1/network/policy")
        {
          Content = new StringContent(patchPayload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using var patchResp = await http.SendAsync(patchReq, cancellationToken).ConfigureAwait(false);
        if (patchResp.IsSuccessStatusCode)
        {
          if (!includedComputerNameInPatch && !string.IsNullOrWhiteSpace(config.ComputerName))
          {
            await TrySyncComputerNameBestEffortAsync(http, config.ComputerName, cancellationToken).ConfigureAwait(false);
          }

          var statusAfter = await TryGetJsonAsync(http, "/v1/network/status", cancellationToken).ConfigureAwait(false);
          return new GatewaySyncResult(true, GatewayBaseUrl: TryReadString(statusAfter?["gatewayUrl"]));
        }

        if (patchResp.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed))
        {
          var patchErrText = await patchResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
          var msg = TryReadErrorMessage(patchErrText) ?? $"Minnex Node rejected network security policy ({(int)patchResp.StatusCode}).";
          return new GatewaySyncResult(false, msg);
        }

        // Compatibility fallback for servers that expose GET + PUT /v1/network/policy without PATCH,
        // retrying up to 2 times on 409 Conflict (policy_version_conflict).
        for (var attempt = 0; attempt <= 2; attempt++)
        {
          SecurityPolicy currentPolicy;
          if (attempt == 0 && prefetchedPolicy is not null)
          {
            currentPolicy = prefetchedPolicy;
            prefetchedPolicy = null;
          }
          else
          {
            using var getPolicyReq = new HttpRequestMessage(HttpMethod.Get, "/v1/network/policy");
            getPolicyReq.Headers.Accept.ParseAdd("application/json");
            using var getPolicyResp = await http.SendAsync(getPolicyReq, cancellationToken).ConfigureAwait(false);
            if (getPolicyResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
              policyEndpointUnsupported = true;
              break;
            }

            if (!getPolicyResp.IsSuccessStatusCode)
            {
              var errText = await getPolicyResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
              return new GatewaySyncResult(false, TryReadErrorMessage(errText) ?? $"Minnex Node policy read failed ({(int)getPolicyResp.StatusCode}).");
            }

            var policyText = await getPolicyResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            currentPolicy = SecurityPolicy.FromJson(TryParseJsonObject(policyText));
          }

          var nextShareApps = new Dictionary<string, ShareAppEntry>(currentPolicy.Capabilities.ShareApps, StringComparer.Ordinal);
          var fallbackShareKey = scopedKey is not null && nextShareApps.ContainsKey(scopedKey) ? scopedKey : "photos";
          var fallbackLibraryId = string.Equals(fallbackShareKey, scopedKey, StringComparison.Ordinal) ? config.LibraryId!.Trim() : null;
          var previousEntry = nextShareApps.TryGetValue(fallbackShareKey, out var existing) ? existing : null;
          var nextGen = previousEntry is not null && (previousEntry.Enabled != config.Enabled || previousEntry.AllowEdits != config.AllowEdits)
              ? previousEntry.ShareGeneration + 1
              : (previousEntry?.ShareGeneration ?? 1);
          nextShareApps[fallbackShareKey] = new ShareAppEntry(
              Enabled: config.Enabled,
              App: "photos",
              LibraryId: fallbackLibraryId,
              AllowEdits: config.AllowEdits,
              ShareGeneration: nextGen);
          var nextTransport = currentPolicy.Transport with
          {
            RequireHttps = true,
            Port = config.Port >= 1024 ? config.Port : currentPolicy.Transport.Port,
            BindAddress = string.IsNullOrWhiteSpace(config.BindAddress) ? null : config.BindAddress.Trim(),
          };
          var updatedPolicy = currentPolicy with
          {
            Capabilities = currentPolicy.Capabilities with { ShareApps = nextShareApps },
            Transport = nextTransport,
          };
          using var putPolicyReq = new HttpRequestMessage(HttpMethod.Put, "/v1/network/policy")
          {
            Content = new StringContent(updatedPolicy.ToJson().ToJsonString(), Encoding.UTF8, "application/json"),
          };
          using var putPolicyResp = await http.SendAsync(putPolicyReq, cancellationToken).ConfigureAwait(false);
          if (putPolicyResp.IsSuccessStatusCode)
          {
            if (!string.IsNullOrWhiteSpace(config.ComputerName))
            {
              await TrySyncComputerNameBestEffortAsync(http, config.ComputerName, cancellationToken).ConfigureAwait(false);
            }

            var statusAfter = await TryGetJsonAsync(http, "/v1/network/status", cancellationToken).ConfigureAwait(false);
            return new GatewaySyncResult(true, GatewayBaseUrl: TryReadString(statusAfter?["gatewayUrl"]));
          }

          if (putPolicyResp.StatusCode == HttpStatusCode.Conflict && attempt < 2)
          {
            continue;
          }

          var putText = await putPolicyResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
          var msg = TryReadErrorMessage(putText) ?? $"Minnex Node rejected network security policy ({(int)putPolicyResp.StatusCode}).";
          return new GatewaySyncResult(false, msg);
        }
      }

      // Compatibility fallback for older Minnex Node builds without /v1/network/policy (still enforces requireHttps: true).
      var payload = new JsonObject
      {
        ["enabled"] = config.Enabled,
        ["port"] = config.Port,
        ["computerName"] = config.ComputerName,
        ["requireHttps"] = true,
      };
      if (!string.IsNullOrWhiteSpace(config.BindAddress))
      {
        payload["bindAddress"] = config.BindAddress.Trim();
      }

      using var request = new HttpRequestMessage(HttpMethod.Put, "/v1/network/settings")
      {
        Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
      };
      using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
      var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
      if (!response.IsSuccessStatusCode)
      {
        var msg = TryReadErrorMessage(text) ?? $"Minnex Node rejected network gateway settings ({(int)response.StatusCode}).";
        return new GatewaySyncResult(false, msg);
      }

      var body = TryParseJsonObject(text);
      var gatewayUrl = (string?)body?["gatewayUrl"];
      return new GatewaySyncResult(true, GatewayBaseUrl: gatewayUrl);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException or ZeroTrustPolicyException)
    {
      return new GatewaySyncResult(false, $"Could not reach Minnex Node gateway: {ex.Message}");
    }
  }

  private static async Task TrySyncComputerNameBestEffortAsync(HttpClient http, string computerName, CancellationToken cancellationToken)
  {
    try
    {
      using var nameReq = new HttpRequestMessage(HttpMethod.Put, "/v1/network/computer-name")
      {
        Content = new StringContent(new JsonObject { ["computerName"] = computerName }.ToJsonString(), Encoding.UTF8, "application/json"),
      };
      using var _ = await http.SendAsync(nameReq, cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception)
    {
      // Best-effort computer name sync on fallback servers.
    }
  }

  public async Task<ComputePoolSnapshot> ReadComputePoolAsync(
      IReadOnlyList<PersistedComputeNode> configuredNodes,
      bool thisComputerEnabled,
      bool paused,
      string computerName,
      string primaryAddress,
      CancellationToken cancellationToken)
  {
    var queue = Math.Max(0, activeQueueItems());
    var models = installedModels();
    // Reading status is read-only: it must never start Minnex Node.
    var endpoint = await TryProbeNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is not null)
    {
      var live = await TryReadLiveComputePoolAsync(
          endpoint,
          configuredNodes,
          thisComputerEnabled,
          paused,
          computerName,
          primaryAddress,
          queue,
          models,
          cancellationToken).ConfigureAwait(false);
      if (live is not null)
      {
        return live;
      }
    }

    // When Minnex Node is unreachable, report truthful idle/offline status with zero fabricated throughput.
    var localState = paused
        ? "paused"
        : !thisComputerEnabled
            ? "off"
            : "idle";
    var nodes = new List<ComputeNodeTelemetry>
    {
      new(
          NetworkDevicesService.ThisComputerNodeId,
          computerName,
          IsThisComputer: true,
          primaryAddress,
          ReadThisComputerHardwareModel(),
          ReadThisComputerHardwareCapacity(),
          thisComputerEnabled,
          Online: true,
          localState,
          ActiveStage: null,
          PhotosPerSecond: 0.0,
          LastSeenAt: null),
    };

    var requiredPacks = await enabledVisionPacks(cancellationToken).ConfigureAwait(false);
    var requiredIds = requiredPacks.Select(p => p.Id).ToArray();
    foreach (var peer in configuredNodes)
    {
      var offlineSummary = new NodePackSyncSummary(
          "offline",
          requiredIds.Length,
          0,
          requiredIds,
          "Compute Node is offline.");
      nodes.Add(new ComputeNodeTelemetry(
          peer.Id,
          peer.ComputerName,
          IsThisComputer: false,
          peer.IpAddress,
          peer.HardwareModel,
          peer.HardwareCapacity,
          peer.Enabled,
          Online: false,
          State: !peer.Enabled ? "off" : "offline",
          ActiveStage: null,
          PhotosPerSecond: 0.0,
          LastSeenAt: null,
          PackSync: offlineSummary));
    }

    var externalBackends = new List<ExternalBackendSummary>
    {
      new("ollama", "Ollama", "not_detected", "Minnex Node not connected"),
      new("vllm", "vLLM", "not_detected", "Minnex Node not connected"),
    };

    return new ComputePoolSnapshot(
        nodes,
        CombinedPhotosPerSecond: 0.0,
        QueueItems: queue,
        EtaSeconds: null,
        ConnectedApps: new[] { "Minnex Photos" },
        InstalledModels: models,
        ExternalBackends: externalBackends,
        Tray: new NodeTrayStatus(false, false, "Start Minnex Node to configure system tray visibility."));
  }

  public async Task<bool> SetAutostartAsync(bool enabled, CancellationToken cancellationToken)
  {
    var endpoint = await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return false;
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      var payload = new JsonObject { ["enabled"] = enabled };
      using var request = new HttpRequestMessage(HttpMethod.Put, "/v1/controls/autostart")
      {
        Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
      };
      using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
      return response.IsSuccessStatusCode;
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      Console.Error.WriteLine($"Could not update Minnex Node autostart: {ex.Message}");
      return false;
    }
  }

  internal static bool TryNormalizePeerPairRequest(
      string? rawAddress,
      string? rawCode,
      out string pairUrl,
      out string formattedCode,
      out string? error)
  {
    pairUrl = string.Empty;
    formattedCode = string.Empty;
    error = null;

    var trimmedAddress = rawAddress?.Trim() ?? string.Empty;
    if (trimmedAddress.Length == 0)
    {
      error = "Enter the Node ip:port address or paste its pairing link.";
      return false;
    }

    var candidate = trimmedAddress.Contains("://", StringComparison.Ordinal)
        ? trimmedAddress
        : $"https://{trimmedAddress}";
    if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
    {
      error = "Enter a valid address (for example my-computer:34500) or full https:// pairing link.";
      return false;
    }

    if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
    {
      error = "Pairing URL must use https://.";
      return false;
    }

    if (!string.IsNullOrEmpty(uri.UserInfo))
    {
      error = "Pairing URL must not include embedded credentials.";
      return false;
    }

    if (uri.Port is 80 or 443 or <= 0)
    {
      error = "Include the remote computer's HTTPS port (for example my-computer:34500) or paste the full pairing link.";
      return false;
    }

    var codeCandidate = rawCode;
    // Prefer secret-safe #code= fragment; fall back to legacy ?code= only when parsing pasted older links.
    if (string.IsNullOrWhiteSpace(codeCandidate) && !string.IsNullOrEmpty(uri.Fragment))
    {
      foreach (var part in uri.Fragment.TrimStart('#').Split('&', StringSplitOptions.RemoveEmptyEntries))
      {
        var kv = part.Split('=', 2);
        if (kv.Length == 2 && string.Equals(kv[0], "code", StringComparison.OrdinalIgnoreCase))
        {
          codeCandidate = Uri.UnescapeDataString(kv[1]);
          break;
        }
      }
    }

    if (string.IsNullOrWhiteSpace(codeCandidate) && !string.IsNullOrEmpty(uri.Query))
    {
      foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
      {
        var kv = part.Split('=', 2);
        if (kv.Length == 2 && string.Equals(kv[0], "code", StringComparison.OrdinalIgnoreCase))
        {
          codeCandidate = Uri.UnescapeDataString(kv[1]);
          break;
        }
      }
    }

    var cleanCode = new string((codeCandidate ?? string.Empty)
        .Trim()
        .ToUpperInvariant()
        .Where(ch => ch != '-' && ch != ' ')
        .ToArray());
    if (cleanCode.Length != 8)
    {
      error = "Enter the 8-character pairing code from that computer, or paste a pairing link containing #code=.";
      return false;
    }

    formattedCode = $"{cleanCode[..4]}-{cleanCode[4..]}";
    var authority = uri.GetLeftPart(UriPartial.Authority);
    pairUrl = ZeroTrustPolicy.BuildBrowserPairUrl(authority, app: null, inviteId: null, formattedCode);
    return true;
  }

  public async Task<(bool Ok, string? Error, PersistedComputeNode? Node)> PairRemoteNodeAsync(
      string computerName,
      string address,
      string pairingCode,
      string? hardwareModel,
      string? hardwareCapacity,
      CancellationToken cancellationToken)
  {
    if (!TryNormalizePeerPairRequest(address, pairingCode, out var pairUrl, out var formattedCode, out var parseError))
    {
      return (false, parseError, null);
    }

    var endpoint = await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return (false, "Minnex Node is not running. Start Minnex Node to pair a remote compute Node.", null);
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      var payload = new JsonObject
      {
        ["pairUrl"] = pairUrl,
        ["code"] = formattedCode,
      };
      if (!string.IsNullOrWhiteSpace(computerName))
      {
        payload["name"] = computerName.Trim();
      }

      using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/pool/pair")
      {
        Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
      };
      using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
      var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
      if (!response.IsSuccessStatusCode)
      {
        var msg = TryReadErrorMessage(text) ?? $"Minnex Node rejected compute Node pairing ({(int)response.StatusCode}).";
        return (false, msg, null);
      }

      var body = TryParseJsonObject(text);
      var id = (string?)body?["id"];
      var resolvedAddress = (string?)body?["ipAddress"]
          ?? (body?["ipAddresses"] is JsonArray ips && ips.Count > 0 ? (string?)ips[0] : null)
          ?? (string?)body?["address"]
          ?? (Uri.TryCreate(pairUrl, UriKind.Absolute, out var parsedUri) ? parsedUri.Authority : address);
      var resolvedHardware = (string?)body?["hardwareModel"]
          ?? (string?)body?["gpuModel"]
          ?? (string.IsNullOrWhiteSpace(hardwareModel) ? "GPU / CPU compute" : hardwareModel.Trim());
      var resolvedCapacity = (string?)body?["hardwareCapacity"]
          ?? (string.IsNullOrWhiteSpace(hardwareCapacity) ? string.Empty : hardwareCapacity.Trim());
      var resolvedName = (string?)body?["computerName"] is { Length: > 0 } cn
          ? cn
          : (string?)body?["name"] is { Length: > 0 } nm
              ? nm
              : computerName;
      var node = new PersistedComputeNode
      {
        Id = !string.IsNullOrWhiteSpace(id) ? id : "node-" + Guid.NewGuid().ToString("N")[..10],
        ComputerName = resolvedName,
        IpAddress = resolvedAddress,
        HardwareModel = resolvedHardware,
        HardwareCapacity = resolvedCapacity,
        Enabled = TryReadBool(body?["enabled"]) ?? true,
        PairedAt = DateTimeOffset.UtcNow.ToString("O"),
      };
      return (true, null, node);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      return (false, $"Could not reach Minnex Node to pair compute Node: {ex.Message}", null);
    }
  }

  public Task<(bool Ok, string? Error, PairingSessionView? Session)> OpenNodePairingWindowAsync(
      CancellationToken cancellationToken) =>
      OpenNodePairingWindowAsync(enableRemoteCompute: true, cancellationToken);

  public Task<(bool Ok, string? Error, PairingSessionView? Session)> OpenNodePairingWindowAsync(
      bool enableRemoteCompute,
      CancellationToken cancellationToken)
  {
    var grants = enableRemoteCompute
        ? new[] { ApprovedGrantTemplate.ComputeSubmit(ScopeAllowList.Of(["photos"]), ScopeAllowList.Of([DataCategories.MediaVision])) }
        : new[] { ApprovedGrantTemplate.AppView("photos") };
    var req = new ScopedPairRequest(
        ApprovedGrants: grants,
        UsageMode: InviteUsageModes.SingleUse,
        TtlSeconds: 600,
        App: enableRemoteCompute ? null : "photos",
        EnableRemoteCompute: enableRemoteCompute);
    return OpenScopedPairingAsync(req, cancellationToken);
  }

  public async Task<(bool Ok, string? Error, PairingSessionView? Session)> OpenScopedPairingAsync(
      ScopedPairRequest pairRequest,
      CancellationToken cancellationToken)
  {
    var endpoint = await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return (false, "Minnex Node is not running. Start Minnex Node to open a pairing invite.", null);
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/network/pair")
      {
        Content = new StringContent(pairRequest.ToJson().ToJsonString(), Encoding.UTF8, "application/json"),
      };
      using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
      var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
      if (!response.IsSuccessStatusCode)
      {
        var msg = TryReadErrorMessage(text) ?? $"Minnex Node could not open a pairing invite ({(int)response.StatusCode}).";
        return (false, msg, null);
      }

      var body = TryParseJsonObject(text);
      var session = ParseNodePairingSession(body);
      if (session is null)
      {
        return (false, "Minnex Node returned an incomplete pairing session.", null);
      }

      return (true, null, session);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      return (false, $"Could not reach Minnex Node to open a pairing invite: {ex.Message}", null);
    }
  }

  public async Task<(bool Ok, string? Error)> ClosePairingInviteAsync(
      string inviteId,
      CancellationToken cancellationToken)
  {
    if (string.IsNullOrWhiteSpace(inviteId))
    {
      return (false, "Invite ID is required.");
    }

    var endpoint = await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return (false, "Minnex Node is not running. Start Minnex Node to close pairing invites.");
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      using var request = new HttpRequestMessage(HttpMethod.Post, $"/v1/network/pair/{Uri.EscapeDataString(inviteId.Trim())}/close");
      using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
      if (response.IsSuccessStatusCode)
      {
        return (true, null);
      }

      var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
      return (false, TryReadErrorMessage(text) ?? $"Minnex Node could not close invite ({(int)response.StatusCode}).");
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      return (false, $"Could not reach Minnex Node to close invite: {ex.Message}");
    }
  }

  public async Task<(bool Ok, string? Error)> ToggleLocalWorkerAsync(
      bool enabled,
      CancellationToken cancellationToken)
  {
    var endpoint = await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return (false, "Minnex Node is not running. Start Minnex Node to change local AI worker settings.");
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      var payload = new JsonObject { ["enabled"] = enabled };
      using var request = new HttpRequestMessage(HttpMethod.Patch, "/v1/pool/nodes/local")
      {
        Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
      };
      using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
      if (response.IsSuccessStatusCode)
      {
        return (true, null);
      }

      var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
      return (false, TryReadErrorMessage(text) ?? $"Minnex Node rejected local AI worker update ({(int)response.StatusCode}).");
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      return (false, $"Could not reach Minnex Node to update local AI worker: {ex.Message}");
    }
  }

  public async Task<(bool Ok, string? Error, bool Enabled)> SetRemoteComputeAsync(
      bool enabled,
      CancellationToken cancellationToken)
  {
    var endpoint = await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return (false, "Minnex Node is not running. Start Minnex Node to change AI compute sharing.", false);
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      SecurityPolicy? prefetchedPolicy = null;
      var policyEndpointUnsupported = false;
      var needsDefaultApps = false;
      var needsDefaultCategories = false;

      // When enabling acceptCompute, inspect GET /v1/network/policy solely to determine whether default
      // Photos/media_vision scopes are needed when allowlists are empty — never resending shareApps or transport.
      if (enabled)
      {
        using var getPolicyReq = new HttpRequestMessage(HttpMethod.Get, "/v1/network/policy");
        getPolicyReq.Headers.Accept.ParseAdd("application/json");
        using var getPolicyResp = await http.SendAsync(getPolicyReq, cancellationToken).ConfigureAwait(false);
        if (getPolicyResp.IsSuccessStatusCode)
        {
          var policyText = await getPolicyResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
          prefetchedPolicy = SecurityPolicy.FromJson(TryParseJsonObject(policyText));
          var currentAccept = prefetchedPolicy.Capabilities.AcceptCompute;
          needsDefaultApps = !currentAccept.AllowedApps.IsWildcard && currentAccept.AllowedApps.Values.Count == 0;
          needsDefaultCategories = !currentAccept.AllowedDataCategories.IsWildcard && currentAccept.AllowedDataCategories.Values.Count == 0;
        }
        else if (getPolicyResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
          policyEndpointUnsupported = true;
        }
        else
        {
          var errText = await getPolicyResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
          return (false, TryReadErrorMessage(errText) ?? $"Minnex Node policy read failed ({(int)getPolicyResp.StatusCode}).", false);
        }
      }

      if (!policyEndpointUnsupported)
      {
        var acceptPatch = new JsonObject
        {
          ["enabled"] = enabled,
        };
        if (enabled)
        {
          if (needsDefaultApps)
          {
            acceptPatch["allowedApps"] = new JsonArray("photos");
          }

          if (needsDefaultCategories)
          {
            acceptPatch["allowedDataCategories"] = new JsonArray(DataCategories.MediaVision);
          }
        }

        var patchPayload = new JsonObject
        {
          ["capabilities"] = new JsonObject
          {
            ["acceptCompute"] = acceptPatch,
          },
        };
        using var patchReq = new HttpRequestMessage(HttpMethod.Patch, "/v1/network/policy")
        {
          Content = new StringContent(patchPayload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        using var patchResp = await http.SendAsync(patchReq, cancellationToken).ConfigureAwait(false);
        if (patchResp.IsSuccessStatusCode)
        {
          return (true, null, enabled);
        }

        if (patchResp.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed))
        {
          var patchErrText = await patchResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
          var msg = TryReadErrorMessage(patchErrText) ?? $"Minnex Node rejected AI compute sharing update ({(int)patchResp.StatusCode}).";
          return (false, msg, false);
        }

        // Compatibility fallback for servers exposing GET + PUT /v1/network/policy without PATCH,
        // retrying up to 2 times on 409 Conflict (policy_version_conflict).
        for (var attempt = 0; attempt <= 2; attempt++)
        {
          SecurityPolicy currentPolicy;
          if (attempt == 0 && prefetchedPolicy is not null)
          {
            currentPolicy = prefetchedPolicy;
            prefetchedPolicy = null;
          }
          else
          {
            using var getPolicyReq = new HttpRequestMessage(HttpMethod.Get, "/v1/network/policy");
            getPolicyReq.Headers.Accept.ParseAdd("application/json");
            using var getPolicyResp = await http.SendAsync(getPolicyReq, cancellationToken).ConfigureAwait(false);
            if (getPolicyResp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
              policyEndpointUnsupported = true;
              break;
            }

            if (!getPolicyResp.IsSuccessStatusCode)
            {
              var errText = await getPolicyResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
              return (false, TryReadErrorMessage(errText) ?? $"Minnex Node policy read failed ({(int)getPolicyResp.StatusCode}).", false);
            }

            var policyText = await getPolicyResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            currentPolicy = SecurityPolicy.FromJson(TryParseJsonObject(policyText));
          }

          var currentAccept = currentPolicy.Capabilities.AcceptCompute;
          var nextApps = enabled && !currentAccept.AllowedApps.IsWildcard && currentAccept.AllowedApps.Values.Count == 0
              ? ScopeAllowList.Of(["photos"])
              : currentAccept.AllowedApps;
          var nextCategories = enabled && !currentAccept.AllowedDataCategories.IsWildcard && currentAccept.AllowedDataCategories.Values.Count == 0
              ? ScopeAllowList.Of([DataCategories.MediaVision])
              : currentAccept.AllowedDataCategories;
          var updatedPolicy = currentPolicy with
          {
            Capabilities = currentPolicy.Capabilities with
            {
              AcceptCompute = new AcceptComputeCapability(enabled, nextApps, nextCategories),
            },
          };
          using var putPolicyReq = new HttpRequestMessage(HttpMethod.Put, "/v1/network/policy")
          {
            Content = new StringContent(updatedPolicy.ToJson().ToJsonString(), Encoding.UTF8, "application/json"),
          };
          using var putPolicyResp = await http.SendAsync(putPolicyReq, cancellationToken).ConfigureAwait(false);
          if (putPolicyResp.IsSuccessStatusCode)
          {
            return (true, null, enabled);
          }

          if (putPolicyResp.StatusCode == HttpStatusCode.Conflict && attempt < 2)
          {
            continue;
          }

          var putText = await putPolicyResp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
          var msg = TryReadErrorMessage(putText) ?? $"Minnex Node rejected AI compute sharing update ({(int)putPolicyResp.StatusCode}).";
          return (false, msg, false);
        }
      }

      // Compatibility fallback for older Node builds without /v1/network/policy (never touches library sharing).
      var payload = new JsonObject { ["enabled"] = enabled };
      using var request = new HttpRequestMessage(HttpMethod.Put, "/v1/controls/remote-compute")
      {
        Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
      };
      using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
      var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
      if (!response.IsSuccessStatusCode)
      {
        var msg = TryReadErrorMessage(text) ?? $"Minnex Node rejected AI compute sharing update ({(int)response.StatusCode}).";
        return (false, msg, false);
      }

      var body = TryParseJsonObject(text);
      var applied = TryReadBool(body?["allowRemoteCompute"]) ?? enabled;
      return (true, null, applied);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException or ZeroTrustPolicyException)
    {
      return (false, $"Could not reach Minnex Node to update AI compute sharing: {ex.Message}", false);
    }
  }

  internal static ShareAppEntry? ResolvePhotosShareEntry(SecurityPolicy policy, string? activeLibraryId)
  {
    if (!string.IsNullOrWhiteSpace(activeLibraryId)
        && policy.Capabilities.ShareApps.TryGetValue($"photos:{activeLibraryId.Trim()}", out var scopedEntry))
    {
      return scopedEntry;
    }

    return policy.Capabilities.ShareApps.TryGetValue("photos", out var appEntry) ? appEntry : null;
  }

  public Task<NodeNetworkStatusSnapshot?> ReadNodeNetworkStatusAsync(CancellationToken cancellationToken) =>
      ReadNodeNetworkStatusAsync(activeLibraryId: null, cancellationToken);

  public async Task<NodeNetworkStatusSnapshot?> ReadNodeNetworkStatusAsync(string? activeLibraryId, CancellationToken cancellationToken)
  {
    // Reading status is read-only: it must never start Minnex Node.
    var endpoint = await TryProbeNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return null;
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      var statusObj = await TryGetJsonAsync(http, "/v1/network/status", cancellationToken).ConfigureAwait(false);
      var pairObj = await TryGetJsonAsync(http, "/v1/network/pair", cancellationToken).ConfigureAwait(false);
      var policyObj = await TryGetJsonAsync(http, "/v1/network/policy", cancellationToken).ConfigureAwait(false);
      if (statusObj is null && pairObj is null && policyObj is null)
      {
        return null;
      }

      bool? photosShared = null;
      bool? photosAllowEdits = null;
      bool? policyAcceptCompute = null;
      int? policyPort = null;
      string? policyBind = null;
      if (policyObj is not null)
      {
        try
        {
          var parsedPolicy = SecurityPolicy.FromJson(policyObj);
          policyAcceptCompute = parsedPolicy.Capabilities.AcceptCompute.Enabled;
          policyPort = parsedPolicy.Transport.Port;
          policyBind = parsedPolicy.Transport.BindAddress;
          var photosEntry = ResolvePhotosShareEntry(parsedPolicy, activeLibraryId);
          if (photosEntry is not null)
          {
            photosShared = photosEntry.Enabled;
            photosAllowEdits = photosEntry.AllowEdits;
          }
          else
          {
            photosShared = false;
            photosAllowEdits = false;
          }
        }
        catch (ZeroTrustPolicyException)
        {
          // Ignore malformed optional policy response and rely on statusObj.
        }
      }

      var devices = new List<NodePairedDeviceInfo>();
      if (statusObj?["devices"] is JsonArray devArr)
      {
        foreach (var entry in devArr)
        {
          if (entry is not JsonObject obj)
          {
            continue;
          }

          var id = TryReadString(obj["id"]);
          if (string.IsNullOrWhiteSpace(id))
          {
            continue;
          }

          var name = TryReadString(obj["label"]) ?? TryReadString(obj["name"]) ?? id;
          var kind = TryReadString(obj["kind"]) ?? "browser";
          var pairedAt = TryReadString(obj["pairedAt"]) ?? string.Empty;
          var lastActiveAt = TryReadString(obj["lastSeenAt"]) ?? TryReadString(obj["lastActiveAt"]) ?? pairedAt;
          devices.Add(new NodePairedDeviceInfo(id, name, kind, pairedAt, lastActiveAt));
        }
      }

      PairingSessionView? activePairing = null;
      if (TryReadBool(pairObj?["active"]) == true && pairObj?["session"] is JsonObject sessionObj)
      {
        activePairing = ParseNodePairingSession(sessionObj);
      }

      var transportSecurity = ParseTransportSecurity(statusObj, pairObj);

      return new NodeNetworkStatusSnapshot(
          Available: true,
          GatewayEnabled: TryReadBool(statusObj?["enabled"]) ?? (photosShared == true || policyAcceptCompute == true),
          GatewayListening: TryReadBool(statusObj?["listening"]) ?? false,
          Port: TryReadInt(statusObj?["port"]) ?? policyPort,
          BindAddress: TryReadString(statusObj?["bindAddress"]) ?? policyBind,
          GatewayUrl: TryReadString(statusObj?["gatewayUrl"]),
          RemoteCompute: policyAcceptCompute ?? TryReadBool(statusObj?["remoteCompute"]) ?? false,
          ActivePairing: activePairing,
          PairedDevices: devices,
          HttpPort: null,
          RequireHttps: true,
          TransportSecurity: transportSecurity,
          PhotosShared: photosShared,
          PhotosAllowEdits: photosAllowEdits);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
    {
      Console.Error.WriteLine($"Could not read Minnex Node network status: {ex.Message}");
      return null;
    }
  }

  public async Task<LiveSharePolicySnapshot?> ResolveLiveSharePolicyAsync(string? activeLibraryId, CancellationToken cancellationToken)
  {
    if (connectNode is null && probeNode is null)
    {
      return null;
    }

    var endpoint = await TryProbeNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      // Fail closed when Minnex.Node is configured but unreachable.
      return new LiveSharePolicySnapshot(Enabled: false, AllowEdits: false, ShareGeneration: 0);
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, TimeSpan.FromSeconds(3));
      using var req = new HttpRequestMessage(HttpMethod.Get, "/v1/network/policy");
      req.Headers.Accept.ParseAdd("application/json");
      using var resp = await http.SendAsync(req, cancellationToken).ConfigureAwait(false);
      if (resp.IsSuccessStatusCode)
      {
        var text = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var parsedPolicy = SecurityPolicy.FromJson(TryParseJsonObject(text));
        var entry = ResolvePhotosShareEntry(parsedPolicy, activeLibraryId);
        return entry is null
            ? new LiveSharePolicySnapshot(Enabled: false, AllowEdits: false, ShareGeneration: 0)
            : new LiveSharePolicySnapshot(Enabled: entry.Enabled, AllowEdits: entry.AllowEdits, ShareGeneration: entry.ShareGeneration);
      }

      if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
      {
        var status = await TryGetJsonAsync(http, "/v1/network/status", cancellationToken).ConfigureAwait(false);
        var enabled = TryReadBool(status?["enabled"]) == true;
        return new LiveSharePolicySnapshot(Enabled: enabled, AllowEdits: false, ShareGeneration: 0);
      }

      return new LiveSharePolicySnapshot(Enabled: false, AllowEdits: false, ShareGeneration: 0);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException or JsonException or ZeroTrustPolicyException)
    {
      return new LiveSharePolicySnapshot(Enabled: false, AllowEdits: false, ShareGeneration: 0);
    }
  }

  public async Task<bool> RevokeNodeDeviceAsync(string deviceId, CancellationToken cancellationToken)
  {
    if (string.IsNullOrWhiteSpace(deviceId))
    {
      return false;
    }

    var endpoint = await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return false;
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      using var request = new HttpRequestMessage(HttpMethod.Delete, $"/v1/network/devices/{Uri.EscapeDataString(deviceId)}");
      using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
      return response.IsSuccessStatusCode;
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      Console.Error.WriteLine($"Could not revoke paired device '{deviceId}' on Minnex Node: {ex.Message}");
      return false;
    }
  }

  public async Task<RenameDeviceOutcome> RenameNodeDeviceAsync(string deviceId, string name, CancellationToken cancellationToken)
  {
    if (string.IsNullOrWhiteSpace(deviceId))
    {
      return new RenameDeviceOutcome(
          StatusCodes.Status400BadRequest,
          Ok: false,
          ErrorCode: "invalid_device_id",
          ErrorMessage: "Paired device id is required.");
    }

    var endpoint = await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return new RenameDeviceOutcome(
          StatusCodes.Status503ServiceUnavailable,
          Ok: false,
          ErrorCode: "node_unavailable",
          ErrorMessage: "Minnex Node is not running. Start Minnex Node to rename paired devices.");
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      var payload = new JsonObject
      {
        ["name"] = name,
        ["label"] = name,
      };
      using var request = new HttpRequestMessage(HttpMethod.Patch, $"/v1/network/devices/{Uri.EscapeDataString(deviceId)}")
      {
        Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
      };
      using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
      var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
      if (response.IsSuccessStatusCode)
      {
        var body = TryParseJsonObject(text);
        var resolved = TryReadString(body?["label"]) ?? TryReadString(body?["name"]) ?? name;
        return new RenameDeviceOutcome(StatusCodes.Status200OK, Ok: true, Name: resolved);
      }

      if (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
      {
        return new RenameDeviceOutcome(
            StatusCodes.Status501NotImplemented,
            Ok: false,
            ErrorCode: "device_rename_unsupported",
            ErrorMessage: "This Minnex Node build does not support renaming paired devices yet. Update Minnex Node to rename paired devices.");
      }

      if (response.StatusCode == HttpStatusCode.NotFound)
      {
        var body = TryParseJsonObject(text);
        var errCode = TryReadString(body?["error"]?["code"]);
        if (errCode is "not_found" or "device_not_found")
        {
          return new RenameDeviceOutcome(
              StatusCodes.Status404NotFound,
              Ok: false,
              ErrorCode: "device_not_found",
              ErrorMessage: TryReadErrorMessage(text) ?? "Paired device not found.");
        }

        return new RenameDeviceOutcome(
            StatusCodes.Status501NotImplemented,
            Ok: false,
            ErrorCode: "device_rename_unsupported",
            ErrorMessage: "This Minnex Node build does not support renaming paired devices yet. Update Minnex Node to rename paired devices.");
      }

      if (response.StatusCode == HttpStatusCode.BadRequest)
      {
        return new RenameDeviceOutcome(
            StatusCodes.Status400BadRequest,
            Ok: false,
            ErrorCode: "invalid_device_name",
            ErrorMessage: TryReadErrorMessage(text) ?? "Invalid device name.");
      }

      return new RenameDeviceOutcome(
          (int)response.StatusCode,
          Ok: false,
          ErrorCode: "device_rename_failed",
          ErrorMessage: TryReadErrorMessage(text) ?? $"Minnex Node could not rename the paired device ({(int)response.StatusCode}).");
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
    {
      return new RenameDeviceOutcome(
          StatusCodes.Status503ServiceUnavailable,
          Ok: false,
          ErrorCode: "node_unavailable",
          ErrorMessage: $"Could not reach Minnex Node to rename the paired device: {ex.Message}");
    }
  }

  private static PairingSessionView? ParseNodePairingSession(JsonObject? body)
  {
    if (body is null)
    {
      return null;
    }

    var code = (string?)body["code"];
    var addresses = ParseNodeAddressOptions(body["addresses"] as JsonArray);
    var primaryOption = addresses.FirstOrDefault();
    var pairUrl = primaryOption?.PairUrl ?? (string?)body["pairUrl"] ?? (string?)body["pairingUrl"];
    var gatewayUrl = primaryOption?.GatewayUrl ?? (string?)body["gatewayUrl"] ?? string.Empty;
    if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(pairUrl))
    {
      return null;
    }

    var cleanCode = new string(code.Trim().ToUpperInvariant().Where(ch => ch != '-' && ch != ' ').ToArray());
    var formattedCode = cleanCode.Length == 8 ? $"{cleanCode[..4]}-{cleanCode[4..]}" : code.Trim();
    var now = DateTimeOffset.UtcNow;
    var expiresAt = DateTimeOffset.TryParse((string?)body["expiresAt"], out var parsedExpiry)
        ? parsedExpiry
        : now.AddMinutes(10);
    var remainingSeconds = Math.Max(0, (int)Math.Ceiling((expiresAt - now).TotalSeconds));
    var qrSvg = !string.IsNullOrWhiteSpace(primaryOption?.QrSvg)
        ? primaryOption.QrSvg
        : (string?)body["qrSvg"] ?? string.Empty;
    var qrAscii = (string?)body["qrAscii"] ?? string.Empty;
    var usageMode = TryReadString(body["usageMode"]) ?? InviteUsageModes.SingleUse;
    return new PairingSessionView(
        Id: (string?)body["inviteId"] ?? (string?)body["windowId"] ?? (string?)body["id"] ?? "node-pair-" + Guid.NewGuid().ToString("N")[..10],
        Code: cleanCode,
        FormattedCode: formattedCode,
        PairingUrl: pairUrl,
        GatewayUrl: gatewayUrl,
        CreatedAt: now.ToString("O"),
        ExpiresAt: expiresAt.ToString("O"),
        RemainingSeconds: remainingSeconds,
        QrSvg: qrSvg,
        QrAscii: qrAscii,
        Addresses: addresses.Count > 0 ? addresses : null,
        UsageMode: usageMode);
  }

  public async Task<(bool Ok, string? Error)> ToggleComputeNodeAsync(string nodeId, bool enabled, CancellationToken cancellationToken)
  {
    var endpoint = await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return (false, "Minnex Node is not running. Start Minnex Node to update compute peers.");
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      var payload = new JsonObject { ["enabled"] = enabled };
      using var request = new HttpRequestMessage(HttpMethod.Patch, $"/v1/pool/nodes/{Uri.EscapeDataString(nodeId)}")
      {
        Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
      };
      using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
      if (response.IsSuccessStatusCode)
      {
        return (true, null);
      }

      var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
      var msg = TryReadErrorMessage(text) ?? (response.StatusCode == HttpStatusCode.NotFound
          ? "Compute Node not found."
          : $"Minnex Node rejected compute peer update ({(int)response.StatusCode}).");
      return (false, msg);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      return (false, $"Could not reach Minnex Node to update compute peer: {ex.Message}");
    }
  }

  public async Task<(bool Ok, string? Error)> RemoveComputeNodeAsync(string nodeId, CancellationToken cancellationToken)
  {
    var endpoint = await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return (false, "Minnex Node is not running. Start Minnex Node to remove compute peers.");
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      using var request = new HttpRequestMessage(HttpMethod.Delete, $"/v1/pool/nodes/{Uri.EscapeDataString(nodeId)}");
      using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
      if (response.IsSuccessStatusCode)
      {
        return (true, null);
      }

      var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
      var msg = TryReadErrorMessage(text) ?? (response.StatusCode == HttpStatusCode.NotFound
          ? "Compute Node not found."
          : $"Minnex Node could not remove compute peer ({(int)response.StatusCode}).");
      return (false, msg);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
    {
      return (false, $"Could not reach Minnex Node to remove compute peer: {ex.Message}");
    }
  }

  internal static IReadOnlyList<PairingAddressOptionView> ParseNodeAddressOptions(JsonArray? arr)
  {
    if (arr is null || arr.Count == 0)
    {
      return Array.Empty<PairingAddressOptionView>();
    }

    var options = new List<PairingAddressOptionView>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var item in arr)
    {
      if (item is not JsonObject obj)
      {
        continue;
      }

      var address = (string?)obj["address"];
      if (string.IsNullOrWhiteSpace(address) || !seen.Add(address.Trim()))
      {
        continue;
      }

      var rawKind = ((string?)obj["kind"] ?? "lan").Trim().ToLowerInvariant();
      var isTailscale = rawKind is "tailscale" or "vpn"
          || address.Trim().EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase);
      var kind = isTailscale ? "tailscale" : "lan";
      var rawLabel = ((string?)obj["label"])?.Trim();
      var label = !string.IsNullOrEmpty(rawLabel) ? rawLabel : (isTailscale ? "Tailscale" : "Home network");
      var gatewayUrl = (string?)obj["gatewayUrl"] ?? string.Empty;
      var pairUrl = (string?)obj["pairUrl"] ?? (string?)obj["pairingUrl"] ?? string.Empty;
      var qrSvg = (string?)obj["qrSvg"] ?? string.Empty;
      var viewerUrl = (string?)obj["viewerUrl"];
      var viewerPairUrl = (string?)obj["viewerPairUrl"];
      var viewerQrSvg = (string?)obj["viewerQrSvg"];
      options.Add(new PairingAddressOptionView(address.Trim(), kind, label, isTailscale, gatewayUrl, pairUrl, qrSvg, viewerUrl, viewerPairUrl, viewerQrSvg));
    }

    // Home network (LAN) must always be the default primary address ahead of Tailscale.
    return options
        .OrderBy(o => o.IsTailscale ? 1 : 0)
        .ToList();
  }

  public async Task<NodePackSyncOutcome> SyncNodePacksAsync(PersistedComputeNode peer, CancellationToken cancellationToken)
  {
    var requiredPacks = await enabledVisionPacks(cancellationToken).ConfigureAwait(false);
    return await NodeRemoteControl.SyncPeerPacksAsync(peer, requiredPacks, ResolveNodeStateDirectory(), cancellationToken: cancellationToken).ConfigureAwait(false);
  }

  public async Task<PersistedComputeNode?> ResolvePoolPeerAsync(string nodeId, CancellationToken cancellationToken)
  {
    if (string.IsNullOrWhiteSpace(nodeId))
    {
      return null;
    }

    var stateDir = ResolveNodeStateDirectory();
    if (!string.IsNullOrWhiteSpace(stateDir))
    {
      var poolFile = Path.Combine(stateDir, "compute-pool.json");
      if (File.Exists(poolFile))
      {
        try
        {
          var parsed = JsonNode.Parse(await File.ReadAllTextAsync(poolFile, cancellationToken).ConfigureAwait(false)) as JsonObject;
          if (parsed?["peers"] is JsonArray peersArr)
          {
            foreach (var item in peersArr)
            {
              if (item is JsonObject obj && string.Equals(TryReadString(obj["id"]), nodeId, StringComparison.Ordinal))
              {
                return new PersistedComputeNode
                {
                  Id = nodeId,
                  ComputerName = TryReadString(obj["computerName"]) ?? TryReadString(obj["name"]) ?? nodeId,
                  IpAddress = TryReadString(obj["ipAddress"]) ?? TryReadString(obj["address"]) ?? TryReadString(obj["baseUrl"]) ?? string.Empty,
                  HardwareModel = TryReadString(obj["hardwareModel"]) ?? "GPU / CPU compute",
                  HardwareCapacity = TryReadString(obj["hardwareCapacity"]) ?? string.Empty,
                  Enabled = TryReadBool(obj["enabled"]) ?? true,
                };
              }
            }
          }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
      }
    }

    var endpoint = await TryProbeNodeAsync(cancellationToken).ConfigureAwait(false);
    if (endpoint is null)
    {
      return null;
    }

    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      var poolObj = await TryGetJsonAsync(http, "/v1/pool", cancellationToken).ConfigureAwait(false);
      if (poolObj?["nodes"] is not JsonArray nodeArr)
      {
        return null;
      }

      foreach (var entry in nodeArr)
      {
        if (entry is not JsonObject obj || (TryReadBool(obj["isLocal"]) ?? false))
        {
          continue;
        }

        if (string.Equals(TryReadString(obj["id"]), nodeId, StringComparison.Ordinal))
        {
          return new PersistedComputeNode
          {
            Id = nodeId,
            ComputerName = TryReadString(obj["computerName"]) ?? nodeId,
            IpAddress = ResolvePoolNodeIpAddress(obj, string.Empty),
            HardwareModel = ResolvePoolNodeHardwareModel(obj, "GPU / CPU compute"),
            HardwareCapacity = ResolvePoolNodeHardwareCapacity(obj, string.Empty),
            Enabled = TryReadBool(obj["enabled"]) ?? true,
          };
        }
      }
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
    {
      Console.Error.WriteLine($"Could not read live Minnex Node pool to resolve '{nodeId}': {ex.Message}");
    }

    return null;
  }

  private async Task<NodeEndpoint?> TryProbeNodeAsync(CancellationToken cancellationToken)
  {
    if (probeNode is null)
    {
      return await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    }

    try
    {
      return await probeNode(cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException or NodeApiException)
    {
      Console.Error.WriteLine($"Could not look for Minnex Node: {ex.Message}");
      return null;
    }
  }

  /// <summary>Reads a JSON boolean; returns null for missing or non-boolean values instead of throwing.</summary>
  internal static bool? TryReadBool(JsonNode? node) =>
      node is JsonValue v
          ? v.GetValueKind() switch
          {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
          }
          : null;

  private static string? TryReadString(JsonNode? node) =>
      node is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is { Length: > 0 } s ? s : null;

  public async Task<NodeControlOutcome> SetNodeTrayAsync(bool enabled, CancellationToken cancellationToken)
  {
    var endpoint = await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    return await NodeRemoteControl.SetTrayEnabledAsync(endpoint, enabled, cancellationToken).ConfigureAwait(false);
  }

  public async Task<NodeControlOutcome> OpenNodeDashboardAsync(CancellationToken cancellationToken)
  {
    var endpoint = await TryConnectNodeAsync(cancellationToken).ConfigureAwait(false);
    return await NodeRemoteControl.OpenDashboardAsync(
        endpoint,
        appsDirectory,
        servicesDirectory,
        runOpenCli,
        cancellationToken).ConfigureAwait(false);
  }

  private string? ResolveNodeStateDirectory() =>
      !string.IsNullOrWhiteSpace(nodeStateDirectory) ? nodeStateDirectory : Minnex.Node.Client.MinnexFolders.For("node").State;

  private async Task<NodeEndpoint?> TryConnectNodeAsync(CancellationToken cancellationToken)
  {
    if (connectNode is null)
    {
      return null;
    }

    try
    {
      return await connectNode(cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException or NodeApiException)
    {
      Console.Error.WriteLine($"Could not connect to Minnex Node: {ex.Message}");
      return null;
    }
  }

  private async Task<ComputePoolSnapshot?> TryReadLiveComputePoolAsync(
      NodeEndpoint endpoint,
      IReadOnlyList<PersistedComputeNode> configuredNodes,
      bool thisComputerEnabled,
      bool paused,
      string computerName,
      string primaryAddress,
      int fallbackQueue,
      IReadOnlyList<string> fallbackModels,
      CancellationToken cancellationToken)
  {
    try
    {
      using var http = NodeJobs.CreateHttpClient(endpoint, NodeTimeout);
      var poolObj = await TryGetJsonAsync(http, "/v1/pool", cancellationToken).ConfigureAwait(false);
      if (poolObj is null)
      {
        return null;
      }

      var backendsObj = await TryGetJsonAsync(http, "/v1/backends", cancellationToken).ConfigureAwait(false);
      var statusObj = await TryGetJsonAsync(http, "/v1/status", cancellationToken).ConfigureAwait(false);

      var nodes = new List<ComputeNodeTelemetry>();
      var seenPeerIds = new HashSet<string>(StringComparer.Ordinal);

      if (poolObj["nodes"] is JsonArray nodeArr)
      {
        foreach (var entry in nodeArr)
        {
          if (entry is not JsonObject obj)
          {
            continue;
          }

          var isSelf = TryReadBool(obj["isLocal"]) ?? false;
          var id = isSelf ? NetworkDevicesService.ThisComputerNodeId : ((string?)obj["id"] ?? string.Empty);
          if (string.IsNullOrWhiteSpace(id))
          {
            continue;
          }

          if (!isSelf)
          {
            seenPeerIds.Add(id);
          }

          var nodeOnline = TryReadBool(obj["online"]) ?? false;
          var nodeEnabled = TryReadBool(obj["enabled"]) ?? (isSelf ? thisComputerEnabled : true);
          var measuredSpeed = TryReadDouble(obj["itemsPerSecond"])
              ?? TryReadDouble(obj["photosPerSec"])
              ?? TryReadDouble(obj["photosPerSecond"])
              ?? 0.0;
          if (!nodeOnline || !nodeEnabled || paused)
          {
            measuredSpeed = 0.0;
          }

          var nodeState = paused
              ? "paused"
              : !nodeEnabled
                  ? "off"
                  : !nodeOnline
                      ? "offline"
                      : ((string?)obj["state"] is { Length: > 0 } st ? st : (measuredSpeed > 0 ? "active" : "idle"));

          nodes.Add(new ComputeNodeTelemetry(
              id,
              (string?)obj["computerName"] is { Length: > 0 } cn ? cn : (isSelf ? computerName : id),
              IsThisComputer: isSelf,
              ResolvePoolNodeIpAddress(obj, isSelf ? primaryAddress : string.Empty),
              ResolvePoolNodeHardwareModel(obj, isSelf ? ReadThisComputerHardwareModel() : "GPU / CPU compute"),
              ResolvePoolNodeHardwareCapacity(obj, isSelf ? ReadThisComputerHardwareCapacity() : string.Empty),
              nodeEnabled,
              nodeOnline,
              nodeState,
              paused || !nodeOnline || !nodeEnabled ? null : (string?)obj["activeStage"],
              Math.Round(measuredSpeed, 1),
              (string?)obj["lastSeenAt"]));
        }
      }

      if (!nodes.Any(n => n.IsThisComputer))
      {
        nodes.Insert(0, new ComputeNodeTelemetry(
            NetworkDevicesService.ThisComputerNodeId,
            computerName,
            IsThisComputer: true,
            primaryAddress,
            ReadThisComputerHardwareModel(),
            ReadThisComputerHardwareCapacity(),
            thisComputerEnabled,
            Online: true,
            paused ? "paused" : thisComputerEnabled ? "idle" : "off",
            ActiveStage: null,
            PhotosPerSecond: 0.0,
            LastSeenAt: null));
      }

      foreach (var peer in configuredNodes)
      {
        if (seenPeerIds.Contains(peer.Id))
        {
          continue;
        }

        nodes.Add(new ComputeNodeTelemetry(
            peer.Id,
            peer.ComputerName,
            IsThisComputer: false,
            peer.IpAddress,
            peer.HardwareModel,
            peer.HardwareCapacity,
            peer.Enabled,
            Online: false,
            State: !peer.Enabled ? "off" : "offline",
            ActiveStage: null,
            PhotosPerSecond: 0.0,
            LastSeenAt: null));
      }

      var requiredPacks = await enabledVisionPacks(cancellationToken).ConfigureAwait(false);
      var resolvedNodeStateDir = ResolveNodeStateDirectory();
      var configuredById = configuredNodes
          .GroupBy(p => p.Id, StringComparer.Ordinal)
          .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
      // Probe peers concurrently so N slow peers cost one probe timeout, not N.
      var probes = new List<Task>();
      for (var i = 0; i < nodes.Count; i++)
      {
        var item = nodes[i];
        if (item.IsThisComputer)
        {
          continue;
        }

        var index = i;
        var peerRecord = configuredById.TryGetValue(item.Id, out var existing)
            ? existing
            : new PersistedComputeNode
            {
              Id = item.Id,
              ComputerName = item.ComputerName,
              IpAddress = item.IpAddress,
              HardwareModel = item.HardwareModel,
              HardwareCapacity = item.HardwareCapacity,
              Enabled = item.Enabled,
            };
        probes.Add(ProbeIntoAsync(index, item, peerRecord));
      }

      async Task ProbeIntoAsync(int index, ComputeNodeTelemetry item, PersistedComputeNode peerRecord)
      {
        var summary = await NodeRemoteControl.ProbePeerPacksAsync(
            peerRecord,
            item.Online,
            requiredPacks,
            resolvedNodeStateDir,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        nodes[index] = item with { PackSync = summary };
      }

      await Task.WhenAll(probes).ConfigureAwait(false);

      var trayStatus = await NodeRemoteControl.ReadTrayStatusAsync(endpoint, cancellationToken).ConfigureAwait(false);
      var summedSpeed = Math.Round(nodes.Where(n => n.Enabled && n.Online).Sum(n => n.PhotosPerSecond), 1);
      var reportedCombined = paused ? 0.0 : (TryReadDouble(poolObj["combinedItemsPerSecond"]) ?? TryReadDouble(poolObj["combinedPhotosPerSec"]) ?? 0.0);
      var combined = Math.Round(reportedCombined > 0.0 ? reportedCombined : summedSpeed, 1);
      var queue = TryReadInt(poolObj["remainingQueueItems"]) ?? TryReadInt(poolObj["queueItems"]) ?? TryReadInt(statusObj?["queueLength"]) ?? fallbackQueue;
      var reportedEta = TryReadDouble(poolObj["estimatedRemainingSeconds"]) ?? TryReadDouble(poolObj["etaSeconds"]);
      int? eta = reportedEta is > 0
          ? (int)Math.Ceiling(reportedEta.Value)
          : (queue > 0 && combined > 0.1 ? (int)Math.Ceiling(queue / combined) : null);

      var connectedApps = ReadStringArray(statusObj?["connectedApps"])
          ?? ReadStringArray(poolObj["connectedApps"])
          ?? new[] { "Minnex Photos" };
      var installedModelList = ReadStringArray(poolObj["installedModels"]) ?? fallbackModels;

      var externalBackends = new List<ExternalBackendSummary>();
      if (backendsObj?["items"] is JsonArray backendArr)
      {
        foreach (var b in backendArr)
        {
          if (b is JsonObject bObj)
          {
            var bId = (string?)bObj["id"] ?? "backend";
            var bName = (string?)bObj["label"] ?? (string?)bObj["name"] ?? bId;
            var bStatus = (string?)bObj["state"] ?? (string?)bObj["status"] ?? "not_detected";
            var bDetail = (string?)bObj["detail"] ?? (string?)bObj["url"];
            externalBackends.Add(new ExternalBackendSummary(bId, bName, bStatus, bDetail));
          }
        }
      }

      if (externalBackends.Count == 0)
      {
        externalBackends.Add(new ExternalBackendSummary("ollama", "Ollama", "not_detected", "Not running on this computer"));
        externalBackends.Add(new ExternalBackendSummary("vllm", "vLLM", "not_detected", "Not configured"));
      }

      var allowRemoteCompute = TryReadBool(poolObj["allowRemoteCompute"])
          ?? TryReadBool(statusObj?["remoteCompute"]);
      bool? autostartEnabled = null;
      if (statusObj?["controls"] is JsonObject controlsObj
          && controlsObj["autostart"] is JsonObject autostartObj)
      {
        autostartEnabled = TryReadBool(autostartObj["enabled"]);
      }

      NodeUpdateStatus? nodeUpdateStatus = null;
      if (statusObj?["updateStatus"] is JsonObject updateStatusObj)
      {
        try
        {
          nodeUpdateStatus = JsonSerializer.Deserialize<NodeUpdateStatus>(
              updateStatusObj.ToJsonString(),
              new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
          nodeUpdateStatus = null;
        }
      }

      return new ComputePoolSnapshot(
          nodes,
          combined,
          queue,
          eta,
          connectedApps,
          installedModelList,
          externalBackends,
          Tray: trayStatus,
          AllowRemoteCompute: allowRemoteCompute,
          AutostartEnabled: autostartEnabled,
          NodeUpdateStatus: nodeUpdateStatus);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException or JsonException)
    {
      Console.Error.WriteLine($"Could not read live Minnex Node pool status: {ex.Message}");
      return null;
    }
  }

  private static async Task<IReadOnlyList<DiscoveredComputer>> ProbeMdnsOnceAsync(CancellationToken cancellationToken)
  {
    var results = new Dictionary<string, DiscoveredComputer>(StringComparer.OrdinalIgnoreCase);
    try
    {
      using var udp = new UdpClient(AddressFamily.InterNetwork);
      udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
      udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));
      var query = BuildMdnsPtrQuery(new[] { "_minnex-photos", "_tcp", "local" });
      await udp.SendAsync(query, query.Length, new IPEndPoint(MdnsMulticastAddress, MdnsPort)).ConfigureAwait(false);

      using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      deadline.CancelAfter(DiscoveryWindow);
      while (!deadline.IsCancellationRequested)
      {
        UdpReceiveResult packet;
        try
        {
          packet = await udp.ReceiveAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
          break;
        }

        if (TryParseMdnsAnnouncement(packet.Buffer, packet.RemoteEndPoint.Address.ToString()) is { } computer)
        {
          results[computer.Id] = computer;
        }
      }
    }
    catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException or PlatformNotSupportedException)
    {
      Console.Error.WriteLine($"On-demand local discovery probe could not complete: {ex.Message}");
    }

    return results.Values.ToArray();
  }

  private static string ResolvePoolNodeIpAddress(JsonObject obj, string fallback)
  {
    var direct = TryReadString(obj["ipAddress"]) ?? TryReadString(obj["address"]);
    if (!string.IsNullOrWhiteSpace(direct))
    {
      return direct;
    }

    if (obj["ipAddresses"] is JsonArray arr)
    {
      string? first = null;
      foreach (var item in arr)
      {
        var candidate = TryReadString(item);
        if (string.IsNullOrWhiteSpace(candidate))
        {
          continue;
        }

        first ??= candidate;
        if (!candidate.StartsWith("127.", StringComparison.Ordinal) && !string.Equals(candidate, "::1", StringComparison.Ordinal))
        {
          return candidate;
        }
      }

      if (!string.IsNullOrWhiteSpace(first))
      {
        return first;
      }
    }

    return fallback;
  }

  private static string ResolvePoolNodeHardwareModel(JsonObject obj, string fallback) =>
      TryReadString(obj["hardwareModel"])
      ?? TryReadString(obj["hardware"])
      ?? TryReadString(obj["gpuModel"])
      ?? TryReadString(obj["cpuModel"])
      ?? fallback;

  private static string ResolvePoolNodeHardwareCapacity(JsonObject obj, string fallback)
  {
    var direct = TryReadString(obj["hardwareCapacity"]) ?? TryReadString(obj["vram"]);
    if (!string.IsNullOrWhiteSpace(direct))
    {
      return direct;
    }

    var vramBytes = TryReadDouble(obj["gpuVramBytes"]);
    if (vramBytes is > 0)
    {
      var gb = vramBytes.Value / (1024d * 1024d * 1024d);
      return $"{Math.Round(gb):0} GB VRAM";
    }

    var ramBytes = TryReadDouble(obj["systemMemoryBytes"]);
    if (ramBytes is > 0)
    {
      var gb = ramBytes.Value / (1024d * 1024d * 1024d);
      return $"{Math.Round(gb):0} GB RAM";
    }

    return fallback;
  }

  internal static byte[] BuildMdnsPtrQuery(string[] labels)
  {
    using var ms = new MemoryStream(64);
    // DNS header: ID=0, Flags=0, QDCOUNT=1, ANCOUNT=0, NSCOUNT=0, ARCOUNT=0
    ms.Write(new byte[] { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
    foreach (var label in labels)
    {
      var bytes = Encoding.ASCII.GetBytes(label);
      ms.WriteByte((byte)bytes.Length);
      ms.Write(bytes);
    }

    ms.WriteByte(0); // root terminator
    ms.Write(new byte[] { 0, 12, 0, 1 }); // QTYPE=PTR (12), QCLASS=IN (1)
    return ms.ToArray();
  }

  internal static DiscoveredComputer? TryParseMdnsAnnouncement(byte[] packet, string senderIp)
  {
    // Parse TXT key=value pairs from DNS-SD response packets (RFC 6763).
    if (packet.Length < 12)
    {
      return null;
    }

    var text = Encoding.UTF8.GetString(packet);
    if (!text.Contains("minnex_photos=", StringComparison.OrdinalIgnoreCase)
        && !text.Contains("computer=", StringComparison.OrdinalIgnoreCase))
    {
      return null;
    }

    var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 12; i < packet.Length; i++)
    {
      var len = packet[i];
      if (len < 3 || i + 1 + len > packet.Length)
      {
        continue;
      }

      var candidate = Encoding.UTF8.GetString(packet, i + 1, len);
      var eq = candidate.IndexOf('=');
      if (eq > 0 && eq < candidate.Length - 1)
      {
        var key = candidate[..eq];
        if (key is "computer" or "os" or "hw" or "photos" or "port" or "id" or "tailscale")
        {
          fields[key] = candidate[(eq + 1)..];
        }
      }
    }

    if (!fields.TryGetValue("computer", out var name) || string.IsNullOrWhiteSpace(name))
    {
      return null;
    }

    var port = fields.TryGetValue("port", out var pText) && int.TryParse(pText, out var parsedPort) && parsedPort is >= 1024 and <= 65535
        ? parsedPort
        : 34500;
    var photoCount = fields.TryGetValue("photos", out var cText) && int.TryParse(cText, out var parsedCount) && parsedCount >= 0
        ? parsedCount
        : 0;
    var id = fields.TryGetValue("id", out var rawId) && !string.IsNullOrWhiteSpace(rawId) ? rawId : $"host-{senderIp}";
    return new DiscoveredComputer(
        id,
        name,
        senderIp,
        fields.GetValueOrDefault("os", "Desktop"),
        fields.GetValueOrDefault("hw", "Minnex Photos host"),
        photoCount,
        $"https://{senderIp}:{port}/photos/",
        IsTailscale: fields.GetValueOrDefault("tailscale") == "1");
  }

  private static async Task<JsonObject?> TryGetJsonAsync(HttpClient http, string path, CancellationToken cancellationToken)
  {
    using var request = new HttpRequestMessage(HttpMethod.Get, path);
    request.Headers.Accept.ParseAdd("application/json");
    using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
    if (!response.IsSuccessStatusCode)
    {
      return null;
    }

    var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    return TryParseJsonObject(text);
  }

  private static JsonObject? TryParseJsonObject(string? text)
  {
    if (string.IsNullOrWhiteSpace(text))
    {
      return null;
    }

    try
    {
      return JsonNode.Parse(text) as JsonObject;
    }
    catch (JsonException)
    {
      return null;
    }
  }

  private static string? TryReadErrorMessage(string? text)
  {
    var obj = TryParseJsonObject(text);
    return (string?)obj?["error"]?["message"] ?? (string?)obj?["message"];
  }

  private static double? TryReadDouble(JsonNode? node)
  {
    if (node is null)
    {
      return null;
    }

    try
    {
      return node.GetValue<double>();
    }
    catch (InvalidOperationException)
    {
      return null;
    }
  }

  private static int? TryReadInt(JsonNode? node)
  {
    if (node is null)
    {
      return null;
    }

    try
    {
      return node.GetValue<int>();
    }
    catch (InvalidOperationException)
    {
      return null;
    }
  }

  private static TransportSecuritySnapshot? ParseTransportSecurity(JsonObject? statusObj, JsonObject? pairObj)
  {
    var nested = statusObj?["transportSecurity"] as JsonObject;
    var tlsProtocol = TryReadString(nested?["tlsProtocol"])
        ?? TryReadString(statusObj?["tlsProtocol"]);
    var tlsGroup = TryReadString(nested?["tlsKeyExchangeGroup"])
        ?? TryReadString(statusObj?["tlsKeyExchangeGroup"])
        ?? TryReadString(statusObj?["tlsKeyExchange"]);
    var pqcActive = TryReadBool(nested?["postQuantumTlsActive"])
        ?? TryReadBool(statusObj?["postQuantumTlsActive"])
        ?? (!string.IsNullOrWhiteSpace(tlsGroup)
            && (tlsGroup.Contains("MLKEM", StringComparison.OrdinalIgnoreCase)
                || tlsGroup.Contains("Kyber", StringComparison.OrdinalIgnoreCase)));
    var pairingProtocol = TryReadString(nested?["pairingProtocol"])
        ?? TryReadString(statusObj?["pairingProtocol"])
        ?? TryReadString(pairObj?["pairingProtocol"])
        ?? TryReadString(pairObj?["session"]?["pairingProtocol"]);
    var supportedProtocols = ReadStringArray(nested?["supportedPairingProtocols"])
        ?? ReadStringArray(statusObj?["supportedPairingProtocols"])
        ?? ReadStringArray(pairObj?["supportedPairingProtocols"]);

    if (tlsProtocol is null && tlsGroup is null && pairingProtocol is null && supportedProtocols is null && !pqcActive)
    {
      return null;
    }

    return new TransportSecuritySnapshot(
        TlsProtocol: tlsProtocol,
        TlsKeyExchangeGroup: tlsGroup,
        PostQuantumTlsActive: pqcActive,
        PairingProtocol: pairingProtocol,
        SupportedPairingProtocols: supportedProtocols);
  }

  private static IReadOnlyList<string>? ReadStringArray(JsonNode? node)
  {
    if (node is not JsonArray arr)
    {
      return null;
    }

    var list = new List<string>(arr.Count);
    foreach (var item in arr)
    {
      if ((string?)item is { Length: > 0 } value)
      {
        list.Add(value);
      }
    }

    return list;
  }

}

/// <summary>One ranked pairing address option returned by Minnex.Node (Home network LAN first, Tailscale optional).</summary>
public sealed record PairingAddressOptionView(
    string Address,
    string Kind,
    string Label,
    bool IsTailscale,
    string GatewayUrl,
    string PairUrl,
    string QrSvg,
    string? ViewerUrl = null,
    string? ViewerPairUrl = null,
    string? ViewerQrSvg = null);

/// <summary>Result of redeeming an 8-character pairing code.</summary>
public sealed record PairingRedeemResult(
    bool Ok,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    PersistedPairedDevice? Device = null,
    string? DeviceToken = null,
    string? RedirectUrl = null);

/// <summary>Result of creating a new pairing session.</summary>
public sealed record PairingSessionView(
    string Id,
    string Code,
    string FormattedCode,
    string PairingUrl,
    string GatewayUrl,
    string CreatedAt,
    string ExpiresAt,
    int RemainingSeconds,
    string QrSvg,
    string QrAscii,
    IReadOnlyList<PairingAddressOptionView>? Addresses = null,
    string UsageMode = InviteUsageModes.SingleUse);

/// <summary>
/// Manages editable computer name, shared gateway access (off by default), Minnex.Node single-authority
/// pairing invites, per-device credentials with immediate revocation, mobile HTTPS bootstrap (.mobileconfig),
/// on-demand discovery, three honest AI execution scopes, and the embedded multi-Node compute pool monitor.
/// </summary>
public sealed class NetworkDevicesService : IAiExecutionPolicy
{
  public const string DeviceCookieName = "minnex_photos_device";
  public const string ThisComputerNodeId = "this-computer";
  public const int MaxPairingFailedAttempts = 5;
  public static readonly TimeSpan PairingCodeLifetime = TimeSpan.FromMinutes(10);

  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    WriteIndented = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  };

  private readonly string stateDirectory;
  private readonly string stateFilePath;
  private readonly string caCertPath;
  private readonly INetworkDevicesBackend backend;
  private readonly Func<DateTimeOffset> clock;
  private readonly string? activeLibraryId;
  private readonly object gate = new();
  private NetworkDevicesState state;
  private DateTime lastFileWriteUtc;
  private string? activeNodePairingWindowId;
  private string? activeNodePairingPurpose;
  private Task<LiveSharePolicySnapshot?>? inflightLivePolicyProbe;

  public NetworkDevicesService(
      string stateDirectory,
      INetworkDevicesBackend? backend = null,
      Func<DateTimeOffset>? clock = null,
      string? activeLibraryId = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(stateDirectory);
    this.stateDirectory = stateDirectory;
    stateFilePath = Path.Combine(stateDirectory, "network-devices.json");
    caCertPath = Path.Combine(stateDirectory, "local-ca.cer");
    this.backend = backend ?? new SystemNetworkDevicesBackend();
    this.clock = clock ?? (() => DateTimeOffset.UtcNow);
    this.activeLibraryId = string.IsNullOrWhiteSpace(activeLibraryId) ? null : activeLibraryId.Trim();
    state = LoadStateLocked();
  }

  /// <summary>
  /// Resolves live sharing authorization for remote viewers by coalescing concurrent in-flight
  /// <c>GET /v1/network/policy</c> probes to Minnex.Node. Fails closed when Minnex.Node denies sharing
  /// or is unreachable; falls back to local persisted sharing state only when Minnex.Node is not configured.
  /// </summary>
  public async Task<LiveSharePolicySnapshot> ResolveLiveSharePolicyAsync(
      bool isGatewayViewer,
      CancellationToken cancellationToken = default)
  {
    Task<LiveSharePolicySnapshot?> probeTask;
    lock (gate)
    {
      if (inflightLivePolicyProbe is null)
      {
        inflightLivePolicyProbe = ProbeLivePolicyOnceAsync();
      }

      probeTask = inflightLivePolicyProbe;
    }

    LiveSharePolicySnapshot? live;
    try
    {
      live = await probeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception)
    {
      return new LiveSharePolicySnapshot(Enabled: false, AllowEdits: false, ShareGeneration: 0);
    }

    if (live is not null)
    {
      return live;
    }

    // Backend has no Minnex.Node integration configured (offline unit/integration test host).
    return new LiveSharePolicySnapshot(AllowNetworkAccess, AllowEdits, ShareGeneration: 0);
  }

  private async Task<LiveSharePolicySnapshot?> ProbeLivePolicyOnceAsync()
  {
    try
    {
      return await backend.ResolveLiveSharePolicyAsync(activeLibraryId, CancellationToken.None).ConfigureAwait(false);
    }
    finally
    {
      lock (gate)
      {
        inflightLivePolicyProbe = null;
      }
    }
  }

  /// <summary>Raised when Scope 1 pause or Scope 2 local worker availability changes.</summary>
  public event Action? Changed;

  /// <summary>Whether network access from other devices is currently enabled (false by default).</summary>
  public bool AllowNetworkAccess
  {
    get
    {
      lock (gate)
      {
        ReloadIfChangedLocked();
        return state.AllowNetworkAccess;
      }
    }
  }

  /// <summary>Whether paired remote viewers are allowed to make non-admin edits to this library (false by default).</summary>
  public bool AllowEdits
  {
    get
    {
      lock (gate)
      {
        ReloadIfChangedLocked();
        return state.AllowEdits;
      }
    }
  }

  /// <inheritdoc />
  public bool IsLibraryAiPaused
  {
    get
    {
      lock (gate)
      {
        ReloadIfChangedLocked();
        return IsLibraryAiPausedLocked(clock());
      }
    }
  }

  /// <inheritdoc />
  public bool IsLocalWorkerEnabled
  {
    get
    {
      lock (gate)
      {
        ReloadIfChangedLocked();
        return state.ThisComputerComputeEnabled;
      }
    }
  }

  /// <inheritdoc />
  public string? LibraryAiPauseReason
  {
    get
    {
      lock (gate)
      {
        ReloadIfChangedLocked();
        var now = clock();
        if (state.ComputePausedIndefinitely)
        {
          return "AI jobs are paused for this library until resumed.";
        }

        if (DateTimeOffset.TryParse(state.ComputePausedUntil, out var until) && until > now)
        {
          return $"AI jobs are paused for this library until {until:HH:mm} UTC.";
        }

        return null;
      }
    }
  }

  /// <summary>Current persisted friendly computer name, defaulting to the OS friendly computer name.</summary>
  public string ComputerName
  {
    get
    {
      lock (gate)
      {
        ReloadIfChangedLocked();
        return EffectiveComputerNameLocked();
      }
    }
  }

  /// <summary>Validates a per-device credential token in constant time; returns false immediately if revoked.</summary>
  public bool ValidateDeviceToken(string? candidate)
  {
    if (string.IsNullOrWhiteSpace(candidate))
    {
      return false;
    }

    var candidateHash = HashToken(candidate.Trim());
    var candidateBytes = Encoding.UTF8.GetBytes(candidateHash);

    lock (gate)
    {
      ReloadIfChangedLocked();
      foreach (var device in state.PairedDevices)
      {
        if (!string.IsNullOrEmpty(device.RevokedAt) || string.IsNullOrEmpty(device.TokenHash))
        {
          continue;
        }

        var storedBytes = Encoding.UTF8.GetBytes(device.TokenHash);
        if (storedBytes.Length == candidateBytes.Length
            && CryptographicOperations.FixedTimeEquals(storedBytes, candidateBytes))
        {
          var now = clock();
          if (!DateTimeOffset.TryParse(device.LastActiveAt, out var last) || (now - last) > TimeSpan.FromMinutes(1))
          {
            device.LastActiveAt = now.ToString("O");
            SaveStateLocked();
          }

          return true;
        }
      }
    }

    return false;
  }

  /// <summary>Updates the friendly computer name immediately and persists it to disk.</summary>
  public (bool Ok, string? Error, string ComputerName) RenameComputer(string? rawName)
  {
    var trimmed = rawName?.Trim() ?? string.Empty;
    if (trimmed.Length == 0)
    {
      return (false, "Enter a computer name.", ComputerName);
    }

    if (trimmed.Length > 64)
    {
      return (false, "Computer name must be 64 characters or fewer.", ComputerName);
    }

    lock (gate)
    {
      ReloadIfChangedLocked();
      state.ComputerName = trimmed;
      SaveStateLocked();
      return (true, null, trimmed);
    }
  }

  /// <summary>Enables or disables shared library access without requiring environment variables or restart.</summary>
  public Task<(bool Ok, string? Error)> SetNetworkAccessAsync(
      bool enabled,
      int? customPort,
      string? bindAddress,
      CancellationToken cancellationToken) =>
      SetNetworkAccessAsync(enabled, customPort, bindAddress, requireHttps: null, allowEdits: null, cancellationToken);

  /// <summary>Enables or disables shared library access (authenticated HTTPS is mandatory).</summary>
  public Task<(bool Ok, string? Error)> SetNetworkAccessAsync(
      bool enabled,
      int? customPort,
      string? bindAddress,
      bool? requireHttps,
      CancellationToken cancellationToken) =>
      SetNetworkAccessAsync(enabled, customPort, bindAddress, requireHttps, allowEdits: null, cancellationToken);

  /// <summary>
  /// Enables or disables Photos library sharing via Minnex.Node's decoupled <c>shareApps["photos"]</c> policy
  /// without altering <c>acceptCompute</c>, <c>sendCompute</c>, <c>allowRemoteAdmin</c>, or other apps.
  /// </summary>
  public async Task<(bool Ok, string? Error)> SetNetworkAccessAsync(
      bool enabled,
      int? customPort,
      string? bindAddress,
      bool? requireHttps,
      bool? allowEdits,
      CancellationToken cancellationToken)
  {
    if (requireHttps == false)
    {
      return (false, "Authenticated HTTPS is mandatory for library sharing.");
    }

    NetworkGatewayConfig config;
    lock (gate)
    {
      ReloadIfChangedLocked();
      if (customPort.HasValue && (customPort.Value < 1024 || customPort.Value > 65535))
      {
        return (false, "Choose a port between 1024 and 65535.");
      }

      var port = customPort ?? (state.GatewayPort >= 1024 ? state.GatewayPort : AllocateDefaultPort(stateDirectory));
      string? bind;
      if (bindAddress is null)
      {
        bind = string.IsNullOrWhiteSpace(state.BindAddress) ? null : state.BindAddress.Trim();
      }
      else if (string.IsNullOrWhiteSpace(bindAddress))
      {
        bind = null;
      }
      else
      {
        bind = bindAddress.Trim();
        if (!IsValidBindAddress(bind))
        {
          return (false, "Enter a valid bind address such as an IP address on this computer, or leave it blank for automatic selection.");
        }
      }

      var nextAllowEdits = allowEdits ?? state.AllowEdits;
      config = new NetworkGatewayConfig(enabled, port, bind, EffectiveComputerNameLocked(), RequireHttps: true, AllowEdits: nextAllowEdits, LibraryId: activeLibraryId);
    }

    var sync = await backend.SyncGatewayAsync(config, cancellationToken).ConfigureAwait(false);
    if (!sync.Ok)
    {
      return (false, sync.Error ?? "Could not update library sharing on Minnex Node.");
    }

    lock (gate)
    {
      ReloadIfChangedLocked();
      state.AllowNetworkAccess = config.Enabled;
      state.GatewayPort = config.Port;
      state.BindAddress = config.BindAddress;
      state.RequireHttps = true;
      state.AllowEdits = config.AllowEdits;
      state.HasCustomGatewayOverride = customPort.HasValue || !string.IsNullOrWhiteSpace(config.BindAddress);
      if (!config.Enabled)
      {
        state.ActivePairing = null;
        if (string.Equals(activeNodePairingPurpose, "viewer", StringComparison.Ordinal))
        {
          activeNodePairingWindowId = null;
          activeNodePairingPurpose = null;
        }
      }

      SaveStateLocked();
    }

    return (true, null);
  }

  /// <summary>
  /// Opens a scoped library viewer pairing invite strictly through Minnex.Node (<c>POST /v1/network/pair</c>).
  /// Never generates a sidecar-local fallback QR code when Minnex.Node is offline.
  /// </summary>
  public Task<(bool Ok, string? Error, PairingSessionView? Session)> CreateViewerPairingSessionAsync(
      string? usageMode = null,
      bool? allowEdits = null,
      CancellationToken cancellationToken = default) =>
      TryCreateNodeViewerPairingSessionAsync(usageMode, allowEdits, cancellationToken);

  /// <summary>
  /// Opens a single-use library viewer pairing session directly through Minnex.Node's gateway.
  /// </summary>
  public Task<(bool Ok, string? Error, PairingSessionView? Session)> TryCreateNodeViewerPairingSessionAsync(
      CancellationToken cancellationToken = default) =>
      TryCreateNodeViewerPairingSessionAsync(InviteUsageModes.SingleUse, allowEdits: null, cancellationToken);

  /// <summary>
  /// Opens a scoped library viewer pairing session directly through Minnex.Node's gateway without
  /// falling back to a sidecar-local code that the gateway would reject.
  /// </summary>
  public async Task<(bool Ok, string? Error, PairingSessionView? Session)> TryCreateNodeViewerPairingSessionAsync(
      string? usageMode,
      bool? allowEdits,
      CancellationToken cancellationToken = default)
  {
    var normalizedMode = string.IsNullOrWhiteSpace(usageMode) ? InviteUsageModes.SingleUse : usageMode.Trim();
    if (!InviteUsageModes.IsValid(normalizedMode))
    {
      return (false, "Unsupported invite mode. Use single_use or multi_device_window.", null);
    }

    bool effectiveAllowEdits;
    lock (gate)
    {
      ReloadIfChangedLocked();
      effectiveAllowEdits = allowEdits ?? state.AllowEdits;
    }

    var grants = effectiveAllowEdits
        ? new[] { ApprovedGrantTemplate.AppView("photos"), ApprovedGrantTemplate.AppEdit("photos") }
        : new[] { ApprovedGrantTemplate.AppView("photos") };
    var pairRequest = new ScopedPairRequest(
        ApprovedGrants: grants,
        UsageMode: normalizedMode,
        TtlSeconds: (int)PairingCodeLifetime.TotalSeconds,
        App: "photos",
        EnableRemoteCompute: false);

    var (ok, error, nodeSession) = await backend.OpenScopedPairingAsync(pairRequest, cancellationToken).ConfigureAwait(false);
    if (!ok || nodeSession is null)
    {
      return (false, error ?? "Minnex Node is not running. Start Minnex Node to pair a device.", null);
    }

    string computerName;
    lock (gate)
    {
      ReloadIfChangedLocked();
      computerName = EffectiveComputerNameLocked();
      activeNodePairingWindowId = nodeSession.Id;
      activeNodePairingPurpose = "viewer";
      state.ActivePairing = new PersistedPairingSession
      {
        Id = nodeSession.Id,
        Code = NormalizeCode(nodeSession.Code),
        CreatedAt = nodeSession.CreatedAt,
        ExpiresAt = nodeSession.ExpiresAt,
        FailedAttempts = 0,
        Invalidated = false,
      };
      SaveStateLocked();
    }

    return (true, null, WithPhotosViewerUrls(nodeSession with { UsageMode = normalizedMode }, computerName));
  }

  /// <summary>Closes an active pairing invite immediately on Minnex.Node.</summary>
  public async Task<(bool Ok, string? Error)> ClosePairingInviteAsync(
      string inviteId,
      CancellationToken cancellationToken = default)
  {
    if (string.IsNullOrWhiteSpace(inviteId))
    {
      return (false, "Invite ID is required.");
    }

    var trimmedId = inviteId.Trim();
    var (ok, error) = await backend.ClosePairingInviteAsync(trimmedId, cancellationToken).ConfigureAwait(false);
    if (!ok)
    {
      return (false, error ?? "Could not close pairing invite on Minnex Node.");
    }

    lock (gate)
    {
      ReloadIfChangedLocked();
      if (string.Equals(activeNodePairingWindowId, trimmedId, StringComparison.Ordinal))
      {
        activeNodePairingWindowId = null;
        activeNodePairingPurpose = null;
      }

      if (string.Equals(state.ActivePairing?.Id, trimmedId, StringComparison.Ordinal))
      {
        state.ActivePairing = null;
        SaveStateLocked();
      }
    }

    return (true, null);
  }

  /// <summary>Retired local pairing redemption endpoint; Minnex.Node is the sole pairing authority.</summary>
  public PairingRedeemResult RedeemPairingCode(string? rawCode, string? deviceName, string? deviceKind) =>
      new(false, "pairing_authority_retired", "Device pairing is managed exclusively by Minnex Node (/pair/redeem).");

  /// <summary>Renames one paired viewer device via Minnex.Node (or locally when paired directly to the sidecar).</summary>
  public async Task<RenameDeviceOutcome> RenameDeviceAsync(
      string deviceId,
      string? rawName,
      CancellationToken cancellationToken = default)
  {
    if (string.IsNullOrWhiteSpace(deviceId))
    {
      return new RenameDeviceOutcome(
          StatusCodes.Status400BadRequest,
          Ok: false,
          ErrorCode: "invalid_device_id",
          ErrorMessage: "Paired device id is required.");
    }

    var trimmed = rawName?.Trim() ?? string.Empty;
    if (trimmed.Length == 0)
    {
      return new RenameDeviceOutcome(
          StatusCodes.Status400BadRequest,
          Ok: false,
          ErrorCode: "invalid_device_name",
          ErrorMessage: "Enter a device name.");
    }

    if (trimmed.Length > 64)
    {
      return new RenameDeviceOutcome(
          StatusCodes.Status400BadRequest,
          Ok: false,
          ErrorCode: "invalid_device_name",
          ErrorMessage: "Device name must be 64 characters or fewer.");
    }

    if (trimmed.Any(char.IsControl))
    {
      return new RenameDeviceOutcome(
          StatusCodes.Status400BadRequest,
          Ok: false,
          ErrorCode: "invalid_device_name",
          ErrorMessage: "Device name cannot contain control characters.");
    }

    var nodeOutcome = await backend.RenameNodeDeviceAsync(deviceId, trimmed, cancellationToken).ConfigureAwait(false);
    if (nodeOutcome.Ok)
    {
      var resolvedName = string.IsNullOrWhiteSpace(nodeOutcome.Name) ? trimmed : nodeOutcome.Name.Trim();
      RenameLocalDevice(deviceId, resolvedName);
      return new RenameDeviceOutcome(StatusCodes.Status200OK, Ok: true, Name: resolvedName);
    }

    if (nodeOutcome.StatusCode == StatusCodes.Status501NotImplemented)
    {
      var nodeStatus = await backend.ReadNodeNetworkStatusAsync(cancellationToken).ConfigureAwait(false);
      var ownedByNode = nodeStatus?.PairedDevices.Any(d => string.Equals(d.Id, deviceId, StringComparison.Ordinal)) == true;
      if (ownedByNode)
      {
        return nodeOutcome;
      }
    }

    if (RenameLocalDevice(deviceId, trimmed))
    {
      return new RenameDeviceOutcome(StatusCodes.Status200OK, Ok: true, Name: trimmed);
    }

    return nodeOutcome;
  }

  private bool RenameLocalDevice(string deviceId, string name)
  {
    lock (gate)
    {
      ReloadIfChangedLocked();
      var device = state.PairedDevices.FirstOrDefault(d =>
          string.Equals(d.Id, deviceId, StringComparison.Ordinal)
          && string.IsNullOrEmpty(d.RevokedAt)
          && !string.Equals(d.Kind, "node", StringComparison.OrdinalIgnoreCase));
      if (device is null)
      {
        return false;
      }

      device.Name = name;
      SaveStateLocked();
      return true;
    }
  }

  /// <summary>Revokes one paired viewer device on Minnex.Node and locally so subsequent requests receive 401.</summary>
  public async Task<bool> RevokeDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
  {
    if (string.IsNullOrWhiteSpace(deviceId))
    {
      return false;
    }

    var nodeRevoked = await backend.RevokeNodeDeviceAsync(deviceId, cancellationToken).ConfigureAwait(false);
    var localRevoked = RevokeDevice(deviceId);
    return nodeRevoked || localRevoked;
  }

  /// <summary>Revokes one paired device immediately so subsequent requests with its credential receive 401.</summary>
  public bool RevokeDevice(string deviceId)
  {
    if (string.IsNullOrWhiteSpace(deviceId))
    {
      return false;
    }

    lock (gate)
    {
      ReloadIfChangedLocked();
      var device = state.PairedDevices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.Ordinal) && string.IsNullOrEmpty(d.RevokedAt));
      if (device is null)
      {
        return false;
      }

      device.RevokedAt = clock().ToString("O");
      device.TokenHash = string.Empty;
      SaveStateLocked();
      return true;
    }
  }

  /// <summary>Runs on-demand discovery only when called by the open Connect to another computer screen.</summary>
  public Task<IReadOnlyList<DiscoveredComputer>> DiscoverComputersAsync(CancellationToken cancellationToken) =>
      backend.DiscoverAsync(cancellationToken);

  /// <summary>Toggles Scope 2 local AI worker (confirmed by Minnex.Node) or a remote compute peer toggle.</summary>
  public async Task<(bool Ok, string? Error)> ToggleComputeNodeAsync(string nodeId, bool enabled, CancellationToken cancellationToken = default)
  {
    if (string.Equals(nodeId, ThisComputerNodeId, StringComparison.Ordinal))
    {
      // Scope 2 honest control: call Minnex.Node PATCH /v1/pool/nodes/local first and update state ONLY on confirmed 200 OK.
      var (ok, error) = await backend.ToggleLocalWorkerAsync(enabled, cancellationToken).ConfigureAwait(false);
      if (!ok)
      {
        return (false, error ?? "Minnex Node is not running. Start Minnex Node to change local AI worker settings.");
      }

      lock (gate)
      {
        ReloadIfChangedLocked();
        state.ThisComputerComputeEnabled = enabled;
        SaveStateLocked();
      }

      Changed?.Invoke();
      return (true, null);
    }

    return await backend.ToggleComputeNodeAsync(nodeId, enabled, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Opens a 10-minute SPAKE2 compute worker invite on the local Minnex.Node, turning on AI compute sharing.</summary>
  public Task<(bool Ok, string? Error, PairingSessionView? Session)> OpenLocalNodePairingWindowAsync(
      CancellationToken cancellationToken = default) =>
      OpenLocalNodePairingWindowAsync(InviteUsageModes.SingleUse, cancellationToken);

  /// <summary>Opens a scoped compute worker invite (<c>compute:submit</c> for Photos <c>media_vision</c>) on Minnex.Node.</summary>
  public async Task<(bool Ok, string? Error, PairingSessionView? Session)> OpenLocalNodePairingWindowAsync(
      string? usageMode,
      CancellationToken cancellationToken = default)
  {
    var normalizedMode = string.IsNullOrWhiteSpace(usageMode) ? InviteUsageModes.SingleUse : usageMode.Trim();
    if (!InviteUsageModes.IsValid(normalizedMode))
    {
      return (false, "Unsupported invite mode. Use single_use or multi_device_window.", null);
    }

    var pairRequest = new ScopedPairRequest(
        ApprovedGrants: new[]
        {
          ApprovedGrantTemplate.ComputeSubmit(
              ScopeAllowList.Of(["photos"]),
              ScopeAllowList.Of([DataCategories.MediaVision])),
        },
        UsageMode: normalizedMode,
        TtlSeconds: (int)PairingCodeLifetime.TotalSeconds,
        App: null,
        EnableRemoteCompute: true);

    var result = await backend.OpenScopedPairingAsync(pairRequest, cancellationToken).ConfigureAwait(false);
    if (!result.Ok || result.Session is null)
    {
      return result;
    }

    string computerName;
    lock (gate)
    {
      ReloadIfChangedLocked();
      computerName = EffectiveComputerNameLocked();
      activeNodePairingWindowId = result.Session.Id;
      activeNodePairingPurpose = "compute";
      state.AllowRemoteCompute = true;
      SaveStateLocked();
    }

    var sanitized = WithHttpsFragmentUrls(result.Session with { UsageMode = normalizedMode }, computerName, app: null);
    return (true, null, sanitized);
  }

  /// <summary>Pairs a remote Minnex.Node compute machine directly through Minnex.Node (no duplicate RemoteNodes storage).</summary>
  public async Task<(bool Ok, string? Error, PersistedComputeNode? Node)> PairRemoteNodeAsync(
      string? computerName,
      string? address,
      string? pairingCode,
      string? hardwareModel,
      string? hardwareCapacity,
      CancellationToken cancellationToken = default)
  {
    if (!SystemNetworkDevicesBackend.TryNormalizePeerPairRequest(address, pairingCode, out var pairUrl, out var formattedCode, out var parseError))
    {
      return (false, parseError, null);
    }

    var cleanCode = NormalizeCode(formattedCode);
    var cleanName = computerName?.Trim() ?? string.Empty;
    if (cleanName.Length == 0 && Uri.TryCreate(pairUrl, UriKind.Absolute, out var parsedUri))
    {
      cleanName = parsedUri.Host;
    }

    if (cleanName.Length == 0)
    {
      return (false, "Enter the computer name.", null);
    }

    var boundedName = cleanName.Length > 64 ? cleanName[..64] : cleanName;
    var (ok, error, node) = await backend.PairRemoteNodeAsync(
        boundedName,
        address!.Trim(),
        cleanCode,
        hardwareModel,
        hardwareCapacity,
        cancellationToken).ConfigureAwait(false);
    if (!ok || node is null)
    {
      return (false, error ?? "Could not add remote computer.", null);
    }

    node.PairedAt = string.IsNullOrWhiteSpace(node.PairedAt) ? clock().ToString("O") : node.PairedAt;
    return (true, null, node);
  }

  /// <summary>Removes a paired remote compute Node directly through Minnex.Node (This computer cannot be removed).</summary>
  public async Task<(bool Ok, string? Error)> RemoveComputeNodeAsync(string nodeId, CancellationToken cancellationToken = default)
  {
    if (string.Equals(nodeId, ThisComputerNodeId, StringComparison.Ordinal))
    {
      return (false, "This computer cannot be removed. Turn it off instead.");
    }

    return await backend.RemoveComputeNodeAsync(nodeId, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Controls Scope 1 Pause AI for this library: "1h", "until-resumed", or "resume" (persisted across restarts).</summary>
  public (bool Ok, string? Error) SetComputePause(string? mode)
  {
    lock (gate)
    {
      ReloadIfChangedLocked();
      var now = clock();
      switch (mode?.Trim().ToLowerInvariant())
      {
        case "1h":
          state.ComputePausedIndefinitely = false;
          state.ComputePausedUntil = now.AddHours(1).ToString("O");
          break;
        case "indefinite":
        case "until-resumed":
          state.ComputePausedIndefinitely = true;
          state.ComputePausedUntil = null;
          break;
        case "resume":
        case "none":
          state.ComputePausedIndefinitely = false;
          state.ComputePausedUntil = null;
          break;
        default:
          return (false, "Unsupported pause mode. Use 1h, until-resumed, or resume.");
      }

      SaveStateLocked();
    }

    Changed?.Invoke();
    return (true, null);
  }

  /// <summary>Toggles Scope 3 (whether paired computers may run AI jobs on this computer) via Minnex.Node.</summary>
  public async Task<(bool Ok, string? Error, bool Enabled)> SetAllowRemoteComputeAsync(
      bool enabled,
      CancellationToken cancellationToken = default)
  {
    var (ok, error, applied) = await backend.SetRemoteComputeAsync(enabled, cancellationToken).ConfigureAwait(false);
    if (!ok)
    {
      return (false, error ?? "Could not update AI compute sharing on Minnex Node.", false);
    }

    lock (gate)
    {
      ReloadIfChangedLocked();
      state.AllowRemoteCompute = applied;
      if (!applied && string.Equals(activeNodePairingPurpose, "compute", StringComparison.Ordinal))
      {
        activeNodePairingWindowId = null;
        activeNodePairingPurpose = null;
      }

      SaveStateLocked();
    }

    return (true, null, applied);
  }

  /// <summary>Toggles whether Minnex Node starts automatically when signing in.</summary>
  public async Task<(bool Ok, string? Error)> SetStartNodeOnSignInAsync(bool enabled, CancellationToken cancellationToken)
  {
    var applied = await backend.SetAutostartAsync(enabled, cancellationToken).ConfigureAwait(false);
    if (!applied)
    {
      return (false, "Could not update automatic startup on this computer.");
    }

    lock (gate)
    {
      ReloadIfChangedLocked();
      state.StartNodeOnSignIn = enabled;
      SaveStateLocked();
      return (true, null);
    }
  }

  /// <summary>Synchronizes active library vision packs onto a paired remote compute Node.</summary>
  public async Task<NodePackSyncOutcome> SyncRemoteNodePacksAsync(string nodeId, CancellationToken cancellationToken)
  {
    var cleanId = nodeId?.Trim() ?? string.Empty;
    if (string.Equals(cleanId, ThisComputerNodeId, StringComparison.Ordinal))
    {
      return new NodePackSyncOutcome(
          StatusCodes.Status400BadRequest,
          Ok: false,
          Supported: false,
          SyncState: "invalid",
          ReasonCode: "local_node",
          RequestedPacks: Array.Empty<string>(),
          InstalledPacks: Array.Empty<string>(),
          StartedPacks: Array.Empty<string>(),
          Message: "This computer's models are managed in Settings -> AI & models.");
    }

    var peer = await backend.ResolvePoolPeerAsync(cleanId, cancellationToken).ConfigureAwait(false);
    if (peer is null)
    {
      return new NodePackSyncOutcome(
          StatusCodes.Status404NotFound,
          Ok: false,
          Supported: false,
          SyncState: "not_found",
          ReasonCode: "node_not_found",
          RequestedPacks: Array.Empty<string>(),
          InstalledPacks: Array.Empty<string>(),
          StartedPacks: Array.Empty<string>(),
          Message: $"Compute Node '{cleanId}' was not found.");
    }

    return await backend.SyncNodePacksAsync(peer, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Toggles whether Minnex Node displays its system tray / menu bar icon.</summary>
  public Task<NodeControlOutcome> SetNodeTrayAsync(bool enabled, CancellationToken cancellationToken) =>
      backend.SetNodeTrayAsync(enabled, cancellationToken);

  /// <summary>Opens the local Minnex Node browser dashboard.</summary>
  public Task<NodeControlOutcome> OpenNodeDashboardAsync(CancellationToken cancellationToken) =>
      backend.OpenNodeDashboardAsync(cancellationToken);

  /// <summary>Builds the complete Settings -&gt; Network &amp; devices status payload.</summary>
  public async Task<object> GetStatusAsync(CancellationToken cancellationToken)
  {
    string computerName;
    bool allowNetworkAccess;
    bool allowEdits;
    int gatewayPort;
    string? bindAddress;
    bool hasCustomGateway;
    const bool requireHttps = true;
    bool thisComputerEnabled;
    bool allowRemoteCompute;
    bool startNodeOnSignIn;
    bool paused;
    string pauseMode;
    string? pausedUntil;
    string? trackedWindowId;
    string? trackedPurpose;
    var localPairedDevices = new List<(string Id, string Name, string Kind, string PairedAt, string LastActiveAt)>();
    var addresses = (await backend.ReadHostAddressesAsync(cancellationToken).ConfigureAwait(false))
        .OrderBy(a => a.IsTailscale ? 1 : 0)
        .ToList();
    var primaryAddress = addresses.FirstOrDefault()?.Address ?? "127.0.0.1";
    var now = clock();

    lock (gate)
    {
      ReloadIfChangedLocked();
      computerName = EffectiveComputerNameLocked();
      allowNetworkAccess = state.AllowNetworkAccess;
      allowEdits = state.AllowEdits;
      gatewayPort = state.GatewayPort >= 1024 ? state.GatewayPort : AllocateDefaultPort(stateDirectory);
      bindAddress = string.IsNullOrWhiteSpace(state.BindAddress) ? null : state.BindAddress;
      hasCustomGateway = state.HasCustomGatewayOverride;
      thisComputerEnabled = state.ThisComputerComputeEnabled;
      allowRemoteCompute = state.AllowRemoteCompute;
      startNodeOnSignIn = state.StartNodeOnSignIn;
      trackedWindowId = activeNodePairingWindowId;
      trackedPurpose = activeNodePairingPurpose;

      paused = false;
      pauseMode = "none";
      pausedUntil = null;
      if (state.ComputePausedIndefinitely)
      {
        paused = true;
        pauseMode = "until-resumed";
      }
      else if (DateTimeOffset.TryParse(state.ComputePausedUntil, out var until) && until > now)
      {
        paused = true;
        pauseMode = "1h";
        pausedUntil = until.ToString("O");
      }

      foreach (var d in state.PairedDevices)
      {
        if (string.IsNullOrEmpty(d.RevokedAt) && !string.Equals(d.Kind, "node", StringComparison.OrdinalIgnoreCase))
        {
          localPairedDevices.Add((d.Id, d.Name, d.Kind, d.PairedAt, d.LastActiveAt));
        }
      }
    }

    var nodeNetwork = await backend.ReadNodeNetworkStatusAsync(activeLibraryId, cancellationToken).ConfigureAwait(false);
    var pool = await backend.ReadComputePoolAsync(
        Array.Empty<PersistedComputeNode>(),
        thisComputerEnabled,
        paused,
        computerName,
        primaryAddress,
        cancellationToken).ConfigureAwait(false);

    allowRemoteCompute = pool.AllowRemoteCompute ?? nodeNetwork?.RemoteCompute ?? allowRemoteCompute;
    if (pool.AutostartEnabled is bool liveAutostart)
    {
      startNodeOnSignIn = liveAutostart;
      lock (gate)
      {
        if (state.StartNodeOnSignIn != liveAutostart)
        {
          ReloadIfChangedLocked();
          state.StartNodeOnSignIn = liveAutostart;
          SaveStateLocked();
        }
      }
    }

    if (nodeNetwork is { Available: true })
    {
      if (nodeNetwork.PhotosShared is bool livePhotosShared)
      {
        allowNetworkAccess = livePhotosShared;
      }

      if (nodeNetwork.PhotosAllowEdits is bool livePhotosAllowEdits)
      {
        allowEdits = livePhotosAllowEdits;
      }

      if (nodeNetwork.Port is >= 1024 && (!hasCustomGateway || nodeNetwork.GatewayListening))
      {
        gatewayPort = nodeNetwork.Port.Value;
      }

      if (!string.IsNullOrWhiteSpace(nodeNetwork.BindAddress))
      {
        bindAddress = nodeNetwork.BindAddress;
      }
    }

    // Merge authorized library viewers (phones, tablets, browsers) while excluding compute peers (kind == "node").
    var viewersById = new Dictionary<string, object>(StringComparer.Ordinal);
    if (nodeNetwork is { Available: true })
    {
      foreach (var d in nodeNetwork.PairedDevices)
      {
        if (string.Equals(d.Kind, "node", StringComparison.OrdinalIgnoreCase))
        {
          continue;
        }

        viewersById[d.Id] = new
        {
          id = d.Id,
          name = d.Name,
          kind = d.Kind,
          pairedAt = d.PairedAt,
          lastActiveAt = d.LastActiveAt,
        };
      }
    }

    foreach (var d in localPairedDevices)
    {
      viewersById.TryAdd(d.Id, new
      {
        id = d.Id,
        name = d.Name,
        kind = d.Kind,
        pairedAt = d.PairedAt,
        lastActiveAt = d.LastActiveAt,
      });
    }

    var pairedDevices = viewersById.Values.ToList();

    // Single invite authority: never emit local sidecar QR codes when Minnex.Node is offline.
    PairingSessionView? activePairing = null;
    PairingSessionView? activeComputeInvite = null;
    if (nodeNetwork is { Available: true } && nodeNetwork.ActivePairing is { } liveSession)
    {
      var purpose = string.Equals(trackedWindowId, liveSession.Id, StringComparison.Ordinal)
          ? trackedPurpose
          : allowNetworkAccess && !allowRemoteCompute
              ? "viewer"
              : allowRemoteCompute && !allowNetworkAccess
                  ? "compute"
                  : nodeNetwork.RemoteCompute ? "compute" : "viewer";
      if (string.Equals(purpose, "compute", StringComparison.Ordinal))
      {
        activeComputeInvite = WithHttpsFragmentUrls(liveSession, computerName, app: null);
      }
      else if (allowNetworkAccess)
      {
        activePairing = WithPhotosViewerUrls(liveSession, computerName);
      }
    }

    var remoteActive = !paused && pool.Nodes.Any(n => !n.IsThisComputer && n.Enabled && n.Online);
    var gatewayEnabled = nodeNetwork is { Available: true } ? nodeNetwork.GatewayEnabled : allowNetworkAccess;
    var gatewayListening = nodeNetwork is { Available: true } && nodeNetwork.GatewayListening;
    var gatewayUrl = allowNetworkAccess
        ? (nodeNetwork?.GatewayUrl is { Length: > 0 } liveUrl ? $"{liveUrl.TrimEnd('/')}/photos/" : $"https://{primaryAddress}:{gatewayPort}/photos/")
        : null;

    var transportSecurity = nodeNetwork?.TransportSecurity is null ? null : new
    {
      tlsProtocol = nodeNetwork.TransportSecurity.TlsProtocol,
      tlsKeyExchangeGroup = nodeNetwork.TransportSecurity.TlsKeyExchangeGroup,
      postQuantumTlsActive = nodeNetwork.TransportSecurity.PostQuantumTlsActive,
      pairingProtocol = nodeNetwork.TransportSecurity.PairingProtocol,
      supportedPairingProtocols = nodeNetwork.TransportSecurity.SupportedPairingProtocols,
    };

    return new
    {
      computerName,
      addresses = addresses.Select(a => new
      {
        address = a.Address,
        kind = a.Kind,
        label = a.Label,
        isTailscale = a.IsTailscale,
      }),
      allowNetworkAccess,
      allowEdits,
      gatewayEnabled,
      gatewayListening,
      gatewayUrl,
      gatewayPort,
      requireHttps,
      bindAddress,
      hasCustomGateway,
      transportSecurity,
      activePairing = SerializePairingSession(activePairing),
      pairedDevices,
      computePool = new
      {
        remoteActive,
        combinedPhotosPerSec = pool.CombinedPhotosPerSecond,
        queueItems = pool.QueueItems,
        etaSeconds = pool.EtaSeconds,
        connectedApps = pool.ConnectedApps,
        installedModels = pool.InstalledModels,
        externalBackends = pool.ExternalBackends.Select(b => new
        {
          id = b.Id,
          name = b.Name,
          status = b.Status,
          detail = b.Detail,
        }),
        pause = new
        {
          paused,
          mode = pauseMode,
          until = pausedUntil,
        },
        allowRemoteCompute,
        activeInvite = SerializePairingSession(activeComputeInvite),
        startNodeOnSignIn,
        transportSecurity,
        nodeUpdateStatus = pool.NodeUpdateStatus,
        tray = pool.Tray is null ? new
        {
          supported = false,
          enabled = false,
          hint = (string?)null,
        } : new
        {
          supported = pool.Tray.Supported,
          enabled = pool.Tray.Enabled,
          hint = pool.Tray.Hint,
        },
        nodes = pool.Nodes.Select(n => new
        {
          id = n.Id,
          computerName = n.ComputerName,
          isThisComputer = n.IsThisComputer,
          ipAddress = n.IpAddress,
          hardwareModel = n.HardwareModel,
          hardwareCapacity = n.HardwareCapacity,
          enabled = n.Enabled,
          online = n.Online,
          state = n.State,
          activeStage = n.ActiveStage,
          photosPerSec = n.PhotosPerSecond,
          lastSeenAt = n.LastSeenAt,
          packSync = n.PackSync is null ? null : new
          {
            state = n.PackSync.State,
            requiredCount = n.PackSync.RequiredCount,
            installedCount = n.PackSync.InstalledCount,
            missingPacks = n.PackSync.MissingPacks,
            hint = n.PackSync.Hint,
          },
        }),
      },
    };
  }

  /// <summary>Generates a valid Apple .mobileconfig profile embedding this host's local CA certificate.</summary>
  public string BuildMobileConfigPlist()
  {
    var certBytes = EnsureLocalCaCertificateDer();
    var certBase64 = Convert.ToBase64String(certBytes, Base64FormattingOptions.InsertLineBreaks);
    var computerName = ComputerName;
    var rootUuid = DeterministicUuid($"minnex-photos-profile-{stateDirectory}");
    var certUuid = DeterministicUuid($"minnex-photos-ca-{stateDirectory}");

    var doc = new XDocument(
        new XDeclaration("1.0", "UTF-8", null),
        new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
        new XElement("plist",
            new XAttribute("version", "1.0"),
            new XElement("dict",
                new XElement("key", "PayloadContent"),
                new XElement("array",
                    new XElement("dict",
                        new XElement("key", "PayloadCertificateFileName"),
                        new XElement("string", "minnex-photos-ca.cer"),
                        new XElement("key", "PayloadContent"),
                        new XElement("data", certBase64),
                        new XElement("key", "PayloadDescription"),
                        new XElement("string", $"Trusts HTTPS connections to Minnex Photos on {computerName} over your home network."),
                        new XElement("key", "PayloadDisplayName"),
                        new XElement("string", $"Minnex Photos CA ({computerName})"),
                        new XElement("key", "PayloadIdentifier"),
                        new XElement("string", "org.minnex.photos.ca.root"),
                        new XElement("key", "PayloadType"),
                        new XElement("string", "com.apple.security.root"),
                        new XElement("key", "PayloadUUID"),
                        new XElement("string", certUuid),
                        new XElement("key", "PayloadVersion"),
                        new XElement("integer", 1))),
                new XElement("key", "PayloadDescription"),
                new XElement("string", $"Installs the trusted certificate for Minnex Photos on {computerName}."),
                new XElement("key", "PayloadDisplayName"),
                new XElement("string", $"Minnex Photos ({computerName})"),
                new XElement("key", "PayloadIdentifier"),
                new XElement("string", "org.minnex.photos.ca.profile"),
                new XElement("key", "PayloadOrganization"),
                new XElement("string", "Minnex Photos"),
                new XElement("key", "PayloadRemovalDisallowed"),
                new XElement("false"),
                new XElement("key", "PayloadType"),
                new XElement("string", "Configuration"),
                new XElement("key", "PayloadUUID"),
                new XElement("string", rootUuid),
                new XElement("key", "PayloadVersion"),
                new XElement("integer", 1))));

    return doc.Declaration + "\n" + doc.ToString();
  }

  /// <summary>Builds the warm-linen mobile HTTPS bootstrap card HTML for GET /photos/pair.</summary>
  public string BuildMobileBootstrapHtml(string? prefilledCode, string? requestHost, bool isTailscale, string pathBase)
  {
    var name = WebUtility.HtmlEncode(ComputerName);
    var cleanCode = NormalizeCode(prefilledCode);
    var formatted = cleanCode.Length == 8 ? FormatCode(cleanCode) : string.Empty;
    var prefix = string.IsNullOrEmpty(pathBase) ? string.Empty : pathBase.TrimEnd('/');
    var profileUrl = $"{prefix}/api/app/network/local-ca.mobileconfig";
    var openUrl = string.IsNullOrEmpty(prefix) ? "/" : $"{prefix}/";
    var hostLabel = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(requestHost) ? ComputerName : requestHost);
    var tailscaleBanner = isTailscale
        ? "<p class=\"pair-note pair-note-ok\" data-testid=\"mobile-tailscale-note\">Tailscale HTTPS certificates are trusted automatically on this device. No certificate profile is needed.</p>"
        : "<p class=\"pair-note\" data-testid=\"mobile-tailscale-note\">Using Tailscale? Tailscale HTTPS certificates trust automatically without installing a profile.</p>";

    return $$"""
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
  <meta name="theme-color" content="#f6f3ee">
  <title>Enable trusted HTTPS - Minnex Photos</title>
  <style>
    :root { --bg: #f6f3ee; --card: #faf8f3; --ink: #241f1a; --ink-2: #5b5146; --ink-3: #877b6d; --line: #e4ddd2; --accent: #b37820; }
    * { box-sizing: border-box; }
    body { margin: 0; padding: max(1.25rem, env(safe-area-inset-top)) 1rem max(2rem, env(safe-area-inset-bottom)); background: var(--bg); color: var(--ink); font: 15px/1.5 -apple-system, BlinkMacSystemFont, "Segoe UI", system-ui, sans-serif; }
    .pair-shell { max-width: 28rem; margin: 0 auto; display: flex; flex-direction: column; gap: 1rem; }
    .pair-brand { font-size: 0.9375rem; font-weight: 600; letter-spacing: 0.02em; color: var(--ink-2); display: flex; align-items: center; gap: 0.35rem; }
    .pair-dot { width: 0.45rem; height: 0.45rem; border-radius: 50%; background: var(--accent); display: inline-block; }
    .pair-card { background: var(--card); border: 1px solid var(--line); border-radius: 0.875rem; padding: 1.25rem; display: flex; flex-direction: column; gap: 0.875rem; }
    h1 { margin: 0; font: 500 1.625rem/1.2 Georgia, "Times New Roman", serif; color: var(--ink); }
    h2 { margin: 0; font: 600 1rem/1.3 inherit; color: var(--ink); }
    p { margin: 0; color: var(--ink-2); font-size: 0.875rem; }
    ol { margin: 0; padding-left: 1.25rem; display: flex; flex-direction: column; gap: 0.45rem; font-size: 0.875rem; color: var(--ink-2); }
    ol b { color: var(--ink); }
    .pair-btn { display: inline-flex; align-items: center; justify-content: center; width: 100%; min-height: 2.75rem; padding: 0.625rem 1rem; border-radius: 0.625rem; border: 1px solid var(--line); background: var(--bg); color: var(--ink); font: 500 0.9375rem/1.2 inherit; text-decoration: none; cursor: pointer; }
    .pair-btn.primary { background: var(--ink); border-color: var(--ink); color: #fff; }
    .pair-form { display: flex; flex-direction: column; gap: 0.625rem; padding-top: 0.75rem; border-top: 1px solid var(--line); }
    .pair-field { display: flex; flex-direction: column; gap: 0.25rem; font-size: 0.8125rem; color: var(--ink-2); }
    .pair-field input { width: 100%; min-height: 2.75rem; padding: 0.5rem 0.75rem; border-radius: 0.5rem; border: 1px solid var(--line); background: #fff; color: var(--ink); font: 500 1rem/1.3 ui-monospace, Consolas, monospace; letter-spacing: 0.08em; }
    .pair-field input.name-input { font-family: inherit; letter-spacing: normal; font-weight: 400; }
    .pair-note { font-size: 0.8125rem; color: var(--ink-3); padding: 0.625rem 0.75rem; border-radius: 0.5rem; background: var(--bg); border: 1px solid var(--line); }
    .pair-note-ok { color: #246340; border-color: rgba(46, 125, 82, 0.35); background: rgba(46, 125, 82, 0.08); }
    .pair-err { margin: 0; font-size: 0.8125rem; color: #a93b2a; }
    .pair-err[hidden] { display: none; }
    .pair-meta { font-size: 0.7813rem; color: var(--ink-3); }
  </style>
</head>
<body>
  <main class="pair-shell">
    <div class="pair-brand"><span>minnex</span><span class="pair-dot" aria-hidden="true"></span><span>photos</span></div>
    <section class="pair-card" data-testid="mobile-https-bootstrap-card">
      <h1>Enable trusted HTTPS</h1>
      <p>Connect safely to <b>{{name}}</b> on your home network so your phone trusts this computer's encrypted connection.</p>
      <a class="pair-btn primary" href="{{profileUrl}}" download="minnex-photos-ca.mobileconfig" data-testid="mobile-download-cert">1. Download local certificate</a>
      <ol>
        <li>Open <b>Settings</b> on your iPhone or iPad and tap <b>Profile Downloaded</b>, then tap <b>Install</b>.</li>
        <li>Open <b>Settings → General → About → Certificate Trust Settings</b> and turn on full trust for <b>Minnex Photos CA ({{name}})</b>.</li>
        <li>Return here, pair this device with the 8-character code, and open your library.</li>
      </ol>
      {{tailscaleBanner}}
      <form class="pair-form" id="pair-form" data-testid="mobile-pair-form">
        <h2>Pair this device</h2>
        <label class="pair-field">8-character pairing code
          <input id="pair-code" name="code" value="{{formatted}}" placeholder="ABCD-EFGH" autocomplete="one-time-code" required data-testid="mobile-pair-code-input">
        </label>
        <label class="pair-field">Device name
          <input id="pair-name" class="name-input" name="deviceName" value="Mobile browser" placeholder="Phone or tablet name" maxlength="64" data-testid="mobile-pair-device-name">
        </label>
        <p class="pair-err" id="pair-err" role="alert" hidden></p>
        <button type="submit" class="pair-btn primary" data-testid="mobile-pair-submit">Pair and open Minnex Photos</button>
      </form>
      <a class="pair-btn" href="{{openUrl}}" data-testid="mobile-open-photos">Open Minnex Photos (/photos/)</a>
      <p class="pair-meta">Host: {{hostLabel}}</p>
    </section>
  </main>
  <script>
    (function () {
      var form = document.getElementById("pair-form");
      var err = document.getElementById("pair-err");
      var codeInput = document.getElementById("pair-code");
      var nameInput = document.getElementById("pair-name");
      if (!codeInput.value && window.location.hash) {
        var frag = new URLSearchParams(window.location.hash.slice(1));
        var fragCode = frag.get("code");
        if (fragCode) codeInput.value = fragCode;
      }
      form.addEventListener("submit", async function (event) {
        event.preventDefault();
        err.hidden = true;
        err.textContent = "";
        try {
          var response = await fetch("/pair/redeem", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            credentials: "same-origin",
            body: JSON.stringify({ code: codeInput.value, deviceName: nameInput.value || "Mobile browser", deviceKind: "mobile-browser" })
          });
          var body = await response.json().catch(function () { return {}; });
          if (!response.ok) {
            err.textContent = (body && body.error && body.error.message) || "Could not pair this device.";
            err.hidden = false;
            return;
          }
          window.location.assign(body.redirectUrl || "{{openUrl}}");
        } catch (ex) {
          err.textContent = "Connection failed. Check that you are on the same network.";
          err.hidden = false;
        }
      });
    })();
  </script>
</body>
</html>
""";
  }

  /// <summary>
  /// Runs the headless <c>minnex-photos pair</c> CLI subcommand: delegates through Minnex.Node's gateway
  /// pairing so the printed code, URL, and ASCII QR validate at <c>/pair</c>, or returns a clear error
  /// when Minnex.Node is not running.
  /// </summary>
  public static int RunPairCli(
      string[] args,
      TextWriter output,
      TextWriter error,
      INetworkDevicesBackend? backend = null) =>
      RunPairCliAsync(args, output, error, backend, CancellationToken.None).GetAwaiter().GetResult();

  /// <summary>Async implementation of the <c>minnex-photos pair</c> CLI subcommand.</summary>
  public static async Task<int> RunPairCliAsync(
      string[] args,
      TextWriter output,
      TextWriter error,
      INetworkDevicesBackend? backend = null,
      CancellationToken cancellationToken = default)
  {
    var json = false;
    string? dataFolder = null;
    for (var i = 0; i < args.Length; i++)
    {
      if (args[i] == "--json")
      {
        json = true;
      }
      else if (args[i] == "--data" && i + 1 < args.Length)
      {
        dataFolder = args[++i];
      }
      else
      {
        error.WriteLine("Use: minnex-photos pair [--json] [--data <folder>]");
        return 2;
      }
    }

    var resolution = LibraryLocation.Resolve(dataFolder);
    if (resolution.Folders is null)
    {
      error.WriteLine(resolution.Problem ?? "The library folder could not be resolved.");
      return 1;
    }

    using var nodeLink = backend is null ? new NodeLink() : null;
    var effectiveBackend = backend ?? new SystemNetworkDevicesBackend(
        connectNode: nodeLink!.ProbeEndpointAsync,
        probeNode: nodeLink!.ProbeEndpointAsync);
    var service = new NetworkDevicesService(resolution.Folders.Paths.State, effectiveBackend);

    var (accessOk, accessError) = await service.SetNetworkAccessAsync(
        enabled: true,
        customPort: null,
        bindAddress: null,
        cancellationToken: cancellationToken).ConfigureAwait(false);
    if (!accessOk)
    {
      var message = accessError ?? "Minnex Node is not running. Start Minnex Node before running 'minnex-photos pair'.";
      WritePairCliError(ClassifyPairCliErrorCode(accessError, "network_access_failed"), message, json, output, error);
      return 1;
    }

    var (pairOk, pairError, session) = await service.TryCreateNodeViewerPairingSessionAsync(cancellationToken).ConfigureAwait(false);
    if (!pairOk || session is null)
    {
      var message = pairError ?? "Minnex Node is not running. Start Minnex Node before running 'minnex-photos pair'.";
      WritePairCliError(ClassifyPairCliErrorCode(pairError, "pairing_failed"), message, json, output, error);
      return 1;
    }

    if (json)
    {
      output.WriteLine(JsonSerializer.Serialize(new
      {
        computerName = service.ComputerName,
        allowNetworkAccess = true,
        gatewayUrl = session.GatewayUrl,
        pairingUrl = session.PairingUrl,
        code = session.Code,
        formattedCode = session.FormattedCode,
        usageMode = session.UsageMode,
        expiresAt = session.ExpiresAt,
        asciiQr = session.QrAscii,
        addresses = session.Addresses?.Select(a => new
        {
          address = a.Address,
          kind = a.Kind,
          label = a.Label,
          isTailscale = a.IsTailscale,
          gatewayUrl = a.GatewayUrl,
          pairUrl = a.PairUrl,
        }),
      }, JsonOptions));
      return 0;
    }

    output.WriteLine($"Pair a device with {service.ComputerName}");
    output.WriteLine();
    output.WriteLine(session.QrAscii);
    output.WriteLine();
    output.WriteLine($"Pairing code: {session.FormattedCode}");
    output.WriteLine($"Pairing link: {session.PairingUrl}");
    if (session.Addresses is { Count: > 1 })
    {
      foreach (var address in session.Addresses.Where(a => !string.Equals(a.PairUrl, session.PairingUrl, StringComparison.Ordinal)))
      {
        if (!string.IsNullOrWhiteSpace(address.PairUrl))
        {
          output.WriteLine($"{address.Label}: {address.PairUrl}");
        }
      }
    }

    output.WriteLine("This code expires in 10 minutes.");
    return 0;
  }

  private static string ClassifyPairCliErrorCode(string? message, string fallbackCode)
  {
    if (string.IsNullOrWhiteSpace(message)
        || message.Contains("not running", StringComparison.OrdinalIgnoreCase)
        || message.Contains("not available", StringComparison.OrdinalIgnoreCase)
        || message.Contains("not reachable", StringComparison.OrdinalIgnoreCase)
        || message.Contains("Could not reach", StringComparison.OrdinalIgnoreCase))
    {
      return "node_unavailable";
    }

    return fallbackCode;
  }

  private static void WritePairCliError(string code, string message, bool json, TextWriter output, TextWriter error)
  {
    if (json)
    {
      output.WriteLine(JsonSerializer.Serialize(new
      {
        error = new
        {
          code,
          message,
        },
      }, JsonOptions));
    }
    else
    {
      error.WriteLine(message);
    }
  }

  private static string ToHttpsBaseUrl(string rawUrl)
  {
    if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
        && (string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)))
    {
      var authority = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
      return $"https://{authority}";
    }

    return rawUrl;
  }

  private static string BuildHttpsFragmentPairUrl(string rawUrl, string? app, string? inviteId, string formattedCode)
  {
    if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
        && (string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)))
    {
      var authority = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
      var codeValue = !string.IsNullOrWhiteSpace(formattedCode) ? formattedCode : string.Empty;
      if (string.IsNullOrEmpty(codeValue))
      {
        var frag = uri.Fragment.TrimStart('#');
        foreach (var pair in frag.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
          var idx = pair.IndexOf('=');
          if (idx > 0 && string.Equals(pair[..idx], "code", StringComparison.OrdinalIgnoreCase))
          {
            codeValue = Uri.UnescapeDataString(pair[(idx + 1)..]);
            break;
          }
        }
      }

      if (string.IsNullOrEmpty(codeValue))
      {
        var query = uri.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
          var idx = pair.IndexOf('=');
          if (idx > 0 && string.Equals(pair[..idx], "code", StringComparison.OrdinalIgnoreCase))
          {
            codeValue = Uri.UnescapeDataString(pair[(idx + 1)..]);
            break;
          }
        }
      }

      return ZeroTrustPolicy.BuildBrowserPairUrl($"https://{authority}", app, inviteId, codeValue);
    }

    return rawUrl;
  }

  private static PairingSessionView WithPhotosViewerUrls(PairingSessionView session, string computerName) =>
      WithHttpsFragmentUrls(session, computerName, app: "photos");

  private static PairingSessionView WithHttpsFragmentUrls(PairingSessionView session, string computerName, string? app)
  {
    var formatted = !string.IsNullOrWhiteSpace(session.FormattedCode) ? session.FormattedCode : FormatCode(session.Code);
    var inviteId = string.IsNullOrWhiteSpace(session.Id) ? null : session.Id;
    var updatedOptions = session.Addresses?.Select(a =>
    {
      var sourceGatewayUrl = !string.IsNullOrWhiteSpace(a.GatewayUrl) ? a.GatewayUrl : a.PairUrl;
      var updatedUrl = BuildHttpsFragmentPairUrl(sourceGatewayUrl, app, inviteId, formatted);
      var updatedGatewayUrl = ToHttpsBaseUrl(sourceGatewayUrl);
      return a with
      {
        GatewayUrl = updatedGatewayUrl,
        PairUrl = updatedUrl,
        QrSvg = QrCodeEncoder.RenderSvg(updatedUrl, $"Pairing QR code for {computerName}"),
      };
    }).ToList();
    var primaryOption = updatedOptions?.FirstOrDefault();
    var primarySource = !string.IsNullOrWhiteSpace(session.GatewayUrl) ? session.GatewayUrl : session.PairingUrl;
    var primaryUrl = primaryOption?.PairUrl ?? BuildHttpsFragmentPairUrl(primarySource, app, inviteId, formatted);
    var primaryGatewayUrl = primaryOption?.GatewayUrl ?? ToHttpsBaseUrl(primarySource);
    var primaryQrSvg = primaryOption?.QrSvg
        ?? QrCodeEncoder.RenderSvg(primaryUrl, $"Pairing QR code for {computerName}");
    return session with
    {
      PairingUrl = primaryUrl,
      GatewayUrl = primaryGatewayUrl,
      QrSvg = primaryQrSvg,
      QrAscii = QrCodeEncoder.RenderAscii(primaryUrl),
      Addresses = updatedOptions,
    };
  }

  private bool IsLibraryAiPausedLocked(DateTimeOffset now) =>
      state.ComputePausedIndefinitely
      || (DateTimeOffset.TryParse(state.ComputePausedUntil, out var until) && until > now);

  private string EffectiveComputerNameLocked() =>
      string.IsNullOrWhiteSpace(state.ComputerName)
          ? backend.ReadDefaultComputerName()
          : state.ComputerName.Trim();

  private NetworkDevicesState LoadStateLocked()
  {
    try
    {
      if (File.Exists(stateFilePath))
      {
        lastFileWriteUtc = File.GetLastWriteTimeUtc(stateFilePath);
        var json = File.ReadAllText(stateFilePath);
        var parsed = JsonSerializer.Deserialize<NetworkDevicesState>(json, JsonOptions);
        if (parsed is not null)
        {
          parsed.PairedDevices ??= new List<PersistedPairedDevice>();
          parsed.RequireHttps = true;
          if (!parsed.HasCustomGatewayOverride && string.Equals(parsed.BindAddress, "0.0.0.0", StringComparison.Ordinal))
          {
            parsed.BindAddress = null;
          }

          return parsed;
        }
      }
    }
    catch (JsonException ex)
    {
      var backup = $"{stateFilePath}.corrupt.{clock():yyyyMMddHHmmss}";
      try
      {
        File.Copy(stateFilePath, backup, overwrite: true);
        Console.Error.WriteLine($"Could not parse network-devices.json ({ex.Message}); backed up corrupt file to {backup}.");
      }
      catch (IOException backupEx)
      {
        Console.Error.WriteLine($"Could not parse network-devices.json ({ex.Message}) and could not back it up ({backupEx.Message}).");
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      Console.Error.WriteLine($"Could not read network-devices.json: {ex.Message}");
    }

    return new NetworkDevicesState
    {
      AllowNetworkAccess = false,
      GatewayPort = AllocateDefaultPort(stateDirectory),
      BindAddress = null,
      RequireHttps = true,
      AllowEdits = false,
    };
  }

  private void ReloadIfChangedLocked()
  {
    try
    {
      if (!File.Exists(stateFilePath))
      {
        return;
      }

      var mtime = File.GetLastWriteTimeUtc(stateFilePath);
      if (mtime > lastFileWriteUtc)
      {
        state = LoadStateLocked();
      }
    }
    catch (IOException)
    {
      // Keep current in-memory state on transient read error.
    }
  }

  private void SaveStateLocked()
  {
    Directory.CreateDirectory(stateDirectory);
    var temp = stateFilePath + $".{Guid.NewGuid():N}.tmp";
    var json = JsonSerializer.Serialize(state, JsonOptions);
    File.WriteAllText(temp, json, new UTF8Encoding(false));
    if (!OperatingSystem.IsWindows())
    {
      File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    File.Move(temp, stateFilePath, overwrite: true);
    if (!OperatingSystem.IsWindows())
    {
      File.SetUnixFileMode(stateFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    lastFileWriteUtc = File.GetLastWriteTimeUtc(stateFilePath);
  }

  private byte[] EnsureLocalCaCertificateDer()
  {
    lock (gate)
    {
      if (File.Exists(caCertPath))
      {
        try
        {
          var existing = File.ReadAllBytes(caCertPath);
          if (existing.Length > 64)
          {
            return existing;
          }
        }
        catch (IOException)
        {
          // Regenerate if unreadable.
        }
      }

      Directory.CreateDirectory(stateDirectory);
      using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
      var cn = EffectiveComputerNameLocked().Replace(",", " ", StringComparison.Ordinal).Replace("=", " ", StringComparison.Ordinal);
      var req = new CertificateRequest($"CN=Minnex Photos CA ({cn}), O=Minnex Photos", key, HashAlgorithmName.SHA256);
      req.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: true, pathLengthConstraint: 0, critical: true));
      req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
      var now = clock();
      using var cert = req.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(10));
      var der = cert.Export(X509ContentType.Cert);
      var temp = caCertPath + $".{Guid.NewGuid():N}.tmp";
      File.WriteAllBytes(temp, der);
      File.Move(temp, caCertPath, overwrite: true);
      return der;
    }
  }

  private static int AllocateDefaultPort(string seed)
  {
    var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
    var value = BitConverter.ToUInt16(hash, 0);
    // Unprivileged deterministic port in 31400..39999 outside standard ephemeral ranges.
    return 31400 + (value % 8600);
  }

  private static bool IsValidBindAddress(string value) =>
      value is "0.0.0.0" or "::" or "[::]" || IPAddress.TryParse(value, out _);

  private static string NormalizeCode(string? raw)
  {
    if (string.IsNullOrWhiteSpace(raw))
    {
      return string.Empty;
    }

    var sb = new StringBuilder(8);
    foreach (var ch in raw)
    {
      if (char.IsLetterOrDigit(ch))
      {
        sb.Append(char.ToUpperInvariant(ch));
      }
    }

    return sb.ToString();
  }

  private static object? SerializePairingSession(PairingSessionView? session) =>
      session is null ? null : new
      {
        id = session.Id,
        code = session.Code,
        formattedCode = session.FormattedCode,
        pairingUrl = session.PairingUrl,
        gatewayUrl = session.GatewayUrl,
        usageMode = session.UsageMode,
        createdAt = session.CreatedAt,
        expiresAt = session.ExpiresAt,
        remainingSeconds = session.RemainingSeconds,
        qrSvg = session.QrSvg,
        addresses = session.Addresses?.Select(a => new
        {
          address = a.Address,
          kind = a.Kind,
          label = a.Label,
          isTailscale = a.IsTailscale,
          gatewayUrl = a.GatewayUrl,
          pairUrl = a.PairUrl,
          qrSvg = a.QrSvg,
        }),
      };

  private static string FormatCode(string code) =>
      code.Length == 8 ? $"{code[..4]}-{code[4..]}" : code;

  private static string HashToken(string token) =>
      Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

  private static string DeterministicUuid(string seed)
  {
    var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
    Span<byte> guidBytes = stackalloc byte[16];
    bytes.AsSpan(0, 16).CopyTo(guidBytes);
    guidBytes[6] = (byte)((guidBytes[6] & 0x0F) | 0x40);
    guidBytes[8] = (byte)((guidBytes[8] & 0x3F) | 0x80);
    return new Guid(guidBytes).ToString("D").ToUpperInvariant();
  }
}
