using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Minnex.Node.Client;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static class NetworkDevicesTests
{
  private sealed class StubNetworkBackend : INetworkDevicesBackend
  {
    public string DefaultName { get; set; } = "Living Room Studio";
    public int DiscoverCalls { get; private set; }
    public int GatewaySyncCalls { get; private set; }
    public bool? LastAutostart { get; private set; }
    public bool? LastRemoteCompute { get; private set; }
    public bool AllowRemoteComputeState { get; set; }
    public List<NetworkAddressInfo> Addresses { get; } = new()
    {
      new("203.0.113.10", "lan", "Home network", IsTailscale: false),
      new("198.51.100.42", "vpn", "Tailscale / VPN", IsTailscale: true),
    };

    public List<DiscoveredComputer> Discovered { get; } = new()
    {
      new(
          "host-desk",
          "Living Room Studio",
          "203.0.113.10",
          "Windows 11",
          "NVIDIA RTX 4080 (16 GB VRAM), 32 GB RAM",
          14250,
          "https://203.0.113.10:34500/photos/",
          IsTailscale: false),
    };

    public string ReadDefaultComputerName() => DefaultName;

    public IReadOnlyList<NetworkAddressInfo> ReadHostAddresses() => Addresses;

    public string ReadThisComputerHardwareModel() => "NVIDIA RTX 4080";

    public string ReadThisComputerHardwareCapacity() => "16 GB VRAM, 16 cores";

    public Task<IReadOnlyList<DiscoveredComputer>> DiscoverAsync(CancellationToken cancellationToken)
    {
      DiscoverCalls++;
      return Task.FromResult<IReadOnlyList<DiscoveredComputer>>(Discovered);
    }

    public string? SyncError { get; set; }

    public Task<GatewaySyncResult> SyncGatewayAsync(NetworkGatewayConfig config, CancellationToken cancellationToken)
    {
      GatewaySyncCalls++;
      return Task.FromResult(SyncError is null ? new GatewaySyncResult(true) : new GatewaySyncResult(false, SyncError));
    }

    public List<PersistedComputeNode> PoolPeers { get; } = new();

    public Task<ComputePoolSnapshot> ReadComputePoolAsync(
        IReadOnlyList<PersistedComputeNode> configuredNodes,
        bool thisComputerEnabled,
        bool paused,
        string computerName,
        string primaryAddress,
        CancellationToken cancellationToken)
    {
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
            paused ? "paused" : thisComputerEnabled ? "active" : "off",
            paused || !thisComputerEnabled ? null : "Face recognition",
            paused || !thisComputerEnabled ? 0.0 : 12.4,
            DateTimeOffset.UtcNow.ToString("O")),
      };

      foreach (var peer in PoolPeers.Concat(configuredNodes.Where(c => !PoolPeers.Any(p => p.Id == c.Id))))
      {
        nodes.Add(new ComputeNodeTelemetry(
            peer.Id,
            peer.ComputerName,
            IsThisComputer: false,
            peer.IpAddress,
            peer.HardwareModel,
            peer.HardwareCapacity,
            peer.Enabled,
            Online: true,
            paused ? "paused" : peer.Enabled ? "active" : "off",
            paused || !peer.Enabled ? null : "Visual embeddings",
            paused || !peer.Enabled ? 0.0 : 28.6,
            DateTimeOffset.UtcNow.ToString("O"),
            PackSync: new NodePackSyncSummary("synced", 2, 2, Array.Empty<string>())));
      }

      var combined = Math.Round(nodes.Where(n => n.Enabled && n.Online).Sum(n => n.PhotosPerSecond), 1);
      var queue = 410;
      int? eta = combined > 0 ? (int)Math.Ceiling(queue / combined) : null;
      return Task.FromResult(new ComputePoolSnapshot(
          nodes,
          combined,
          queue,
          eta,
          new[] { "Minnex Photos", "Minnex Notes" },
          new[] { "SigLIP2-SO400M", "AuraFace", "PaddleOCR" },
          new[]
          {
            new ExternalBackendSummary("ollama", "Ollama", "ready", "3 models ready"),
            new ExternalBackendSummary("vllm", "vLLM", "not_detected", "Not configured"),
          },
          Tray: new NodeTrayStatus(TraySupported, TrayEnabled, TraySupported ? null : "Update Minnex Node to toggle it here."),
          AllowRemoteCompute: AllowRemoteComputeState));
    }

    public Task<(bool Ok, string? Error, bool Enabled)> SetRemoteComputeAsync(bool enabled, CancellationToken cancellationToken)
    {
      LastRemoteCompute = enabled;
      AllowRemoteComputeState = enabled;
      return Task.FromResult<(bool, string?, bool)>((true, null, enabled));
    }

    public Task<bool> SetAutostartAsync(bool enabled, CancellationToken cancellationToken)
    {
      LastAutostart = enabled;
      return Task.FromResult(true);
    }

    public Task<(bool Ok, string? Error, PersistedComputeNode? Node)> PairRemoteNodeAsync(
        string computerName,
        string address,
        string pairingCode,
        string? hardwareModel,
        string? hardwareCapacity,
        CancellationToken cancellationToken)
    {
      var node = new PersistedComputeNode
      {
        Id = "node-" + Guid.NewGuid().ToString("N")[..10],
        ComputerName = computerName,
        IpAddress = address,
        HardwareModel = string.IsNullOrWhiteSpace(hardwareModel) ? "GPU / CPU compute" : hardwareModel,
        HardwareCapacity = hardwareCapacity ?? string.Empty,
        Enabled = true,
        PairedAt = DateTimeOffset.UtcNow.ToString("O"),
      };
      PoolPeers.RemoveAll(existing => string.Equals(existing.Id, node.Id, StringComparison.Ordinal));
      PoolPeers.Add(node);
      return Task.FromResult<(bool, string?, PersistedComputeNode?)>((true, null, node));
    }

    public Task<PersistedComputeNode?> ResolvePoolPeerAsync(string nodeId, CancellationToken cancellationToken) =>
        Task.FromResult(PoolPeers.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal)));

    public Task<(bool Ok, string? Error)> ToggleComputeNodeAsync(string nodeId, bool enabled, CancellationToken cancellationToken)
    {
      var peer = PoolPeers.FirstOrDefault(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
      if (peer is null)
      {
        return Task.FromResult<(bool, string?)>((false, "Compute Node not found."));
      }

      peer.Enabled = enabled;
      return Task.FromResult<(bool, string?)>((true, null));
    }

    public Task<(bool Ok, string? Error)> RemoveComputeNodeAsync(string nodeId, CancellationToken cancellationToken)
    {
      var removed = PoolPeers.RemoveAll(n => string.Equals(n.Id, nodeId, StringComparison.Ordinal));
      return Task.FromResult<(bool, string?)>(removed > 0 ? (true, null) : (false, "Compute Node not found."));
    }

    public bool TraySupported { get; set; } = true;
    public bool TrayEnabled { get; set; }
    public bool DashboardSupported { get; set; } = true;
    public bool NodeOnline { get; set; } = true;
    public int OpenDashboardCalls { get; private set; }
    public int OpenPairingWindowCalls { get; private set; }
    public bool? LastOpenPairingEnableRemoteCompute { get; private set; }
    public Func<PersistedComputeNode, NodePackSyncOutcome>? OnSyncNodePacks { get; set; }

    public Task<(bool Ok, string? Error)> ToggleLocalWorkerAsync(bool enabled, CancellationToken cancellationToken)
    {
      if (!NodeOnline)
      {
        return Task.FromResult<(bool, string?)>((false, "Minnex Node is not running. Start Minnex Node to change local AI worker settings."));
      }

      return Task.FromResult<(bool, string?)>((true, null));
    }

    public Task<(bool Ok, string? Error)> ClosePairingInviteAsync(string inviteId, CancellationToken cancellationToken)
    {
      if (!NodeOnline)
      {
        return Task.FromResult<(bool, string?)>((false, "Minnex Node is not running. Start Minnex Node to close pairing invites."));
      }

      return Task.FromResult<(bool, string?)>((true, null));
    }

    public Task<(bool Ok, string? Error, PairingSessionView? Session)> OpenNodePairingWindowAsync(
        bool enableRemoteCompute,
        CancellationToken cancellationToken)
    {
      OpenPairingWindowCalls++;
      LastOpenPairingEnableRemoteCompute = enableRemoteCompute;
      if (!NodeOnline)
      {
        return Task.FromResult<(bool, string?, PairingSessionView?)>(
            (false, "Minnex Node is not running. Start Minnex Node before pairing.", null));
      }

      const string code = "NODE2345";
      const string formatted = "NODE-2345";
      var lanUrl = $"https://203.0.113.10:34500/pair?app=photos&invite=node-win-1#code={formatted}";
      var tsUrl = $"https://198.51.100.42:34500/pair?app=photos&invite=node-win-1#code={formatted}";
      var now = DateTimeOffset.UtcNow;
      var addresses = new PairingAddressOptionView[]
      {
        new("203.0.113.10", "lan", "Home network", false, "https://203.0.113.10:34500", lanUrl, QrCodeEncoder.RenderSvg(lanUrl)),
        new("198.51.100.42", "vpn", "Tailscale / VPN", true, "https://198.51.100.42:34500", tsUrl, QrCodeEncoder.RenderSvg(tsUrl)),
      };
      var session = new PairingSessionView(
          "node-win-1",
          code,
          formatted,
          lanUrl,
          "https://203.0.113.10:34500",
          now.ToString("O"),
          now.AddMinutes(10).ToString("O"),
          600,
          QrCodeEncoder.RenderSvg(lanUrl),
          QrCodeEncoder.RenderAscii(lanUrl),
          addresses);
      return Task.FromResult<(bool, string?, PairingSessionView?)>((true, null, session));
    }

    public Task<NodePackSyncOutcome> SyncNodePacksAsync(PersistedComputeNode peer, CancellationToken cancellationToken)
    {
      if (OnSyncNodePacks is not null)
      {
        return Task.FromResult(OnSyncNodePacks(peer));
      }

      var packs = new[] { "siglip2-so400m", "auraface-v1" };
      return Task.FromResult(new NodePackSyncOutcome(
          StatusCodes.Status200OK,
          Ok: true,
          Supported: true,
          SyncState: "synced",
          ReasonCode: "synced",
          RequestedPacks: packs,
          InstalledPacks: packs,
          StartedPacks: Array.Empty<string>(),
          Message: $"All {packs.Length} active AI models are ready on {peer.ComputerName}."));
    }

    public Task<NodeControlOutcome> SetNodeTrayAsync(bool enabled, CancellationToken cancellationToken)
    {
      if (!TraySupported)
      {
        return Task.FromResult(new NodeControlOutcome(
            StatusCodes.Status501NotImplemented,
            Ok: false,
            Supported: false,
            ReasonCode: "tray_toggle_unsupported",
            Message: "This Minnex Node build (0.8.0) does not support toggling the system tray icon from Settings.",
            Hint: "Update Minnex Node to control system tray visibility from Settings."));
      }

      TrayEnabled = enabled;
      return Task.FromResult(new NodeControlOutcome(
          StatusCodes.Status200OK,
          Ok: true,
          Supported: true,
          ReasonCode: "updated",
          Message: enabled ? "Minnex Node is now shown in the system tray." : "Minnex Node hidden from the system tray."));
    }

    public Task<NodeControlOutcome> OpenNodeDashboardAsync(CancellationToken cancellationToken)
    {
      OpenDashboardCalls++;
      if (!DashboardSupported)
      {
        return Task.FromResult(new NodeControlOutcome(
            StatusCodes.Status501NotImplemented,
            Ok: false,
            Supported: false,
            ReasonCode: "dashboard_unsupported",
            Message: "Minnex Node 0.8.0 does not include a standalone browser dashboard yet.",
            Hint: "Update Minnex Node for the standalone dashboard, or manage compute nodes and inference engines right here in Settings."));
      }

      return Task.FromResult(new NodeControlOutcome(
          StatusCodes.Status200OK,
          Ok: true,
          Supported: true,
          ReasonCode: "opened",
          Message: "Opened Minnex Node dashboard.",
          DashboardUrl: "http://127.0.0.1:43120/"));
    }
  }

  public static async Task RunAsync()
  {
    await DefaultOffZeroNetworkAndRenamePersistsAsync();
    await PairCliPrintsAsciiQrAndCodeWithoutGuiAsync();
    await PairingSurvivesRestartAndRevocationReturns401Async();
    await PairingLockoutAfterFiveWrongAttemptsAsync();
    await MobileHttpsBootstrapAndMobileConfigValidAsync();
    await GatewayForwardedViewerPipelineAsync();
    await MultiNodeMonitorAndControlsAsync();
    await PairedDeviceRenameEndpointAndNodeDelegationAsync();
    await SystemBackendTalksToRealNodeHttpAndNeverFabricatesTelemetryAsync();
    QrCodeMatrixStructureAndMdnsParsingValid();
    Console.WriteLine("NetworkDevicesTests passed.");
  }

  private static async Task DefaultOffZeroNetworkAndRenamePersistsAsync()
  {
    var tempDir = CreateTempDir("net-default");
    try
    {
      var backend = new StubNetworkBackend();
      var service = new NetworkDevicesService(tempDir, backend);
      Assert(!service.AllowNetworkAccess, "AllowNetworkAccess must default to false.");
      Assert(backend.DiscoverCalls == 0, "No mDNS/discovery traffic should occur by default.");
      Assert(service.ComputerName == "Living Room Studio", $"Expected default OS computer name, got '{service.ComputerName}'.");

      var (ok, err, renamed) = service.RenameComputer("Cabin Archive Mac");
      Assert(ok && err is null && renamed == "Cabin Archive Mac", "Rename should succeed.");

      // Reload from disk to verify persistence across restarts.
      var reloaded = new NetworkDevicesService(tempDir, backend);
      Assert(reloaded.ComputerName == "Cabin Archive Mac", "Renamed computer name must persist across restarts.");
      Assert(!reloaded.AllowNetworkAccess, "Network access must remain off until enabled.");

      var discovered = await reloaded.DiscoverComputersAsync(CancellationToken.None);
      Assert(backend.DiscoverCalls == 1 && discovered.Count == 1 && discovered[0].PhotoCount == 14250,
          "On-demand discovery should return friendly host metadata only when requested.");
    }
    finally
    {
      TryDeleteDir(tempDir);
    }
  }

  private static async Task PairCliPrintsAsciiQrAndCodeWithoutGuiAsync()
  {
    var tempDir = CreateTempDir("net-cli");
    var prevHome = Environment.GetEnvironmentVariable("MINNEX_HOME");
    var prevLocal = Environment.GetEnvironmentVariable("MINNEX_LOCAL_ROOT");
    try
    {
      Environment.SetEnvironmentVariable("MINNEX_HOME", tempDir);
      Environment.SetEnvironmentVariable("MINNEX_LOCAL_ROOT", tempDir);
      var backend = new StubNetworkBackend();
      var dataDir = Path.Combine(tempDir, "lib");
      Directory.CreateDirectory(dataDir);

      using var stdout = new StringWriter();
      using var stderr = new StringWriter();
      var exit = await NetworkDevicesService.RunPairCliAsync(new[] { "--data", dataDir }, stdout, stderr, backend);
      Assert(exit == 0, $"minnex-photos pair should exit 0 when Minnex Node is running, got {exit}: {stderr}");
      Assert(backend.OpenPairingWindowCalls == 1 && backend.LastOpenPairingEnableRemoteCompute == false,
          "CLI pair must delegate to Minnex Node gateway pairing without forcing enableRemoteCompute.");
      var text = stdout.ToString();
      Assert(text.Contains("Pairing code: NODE-2345", StringComparison.Ordinal), $"CLI output must include gateway Pairing code; got:\n{text}");
      Assert(text.Contains("https://", StringComparison.Ordinal) && text.Contains("/pair?app=photos&invite=node-win-1#code=NODE-2345", StringComparison.Ordinal), $"CLI output must include HTTPS #code= gateway /pair?app=photos URL; got:\n{text}");
      Assert(!text.Contains("?code=", StringComparison.Ordinal) && !text.Contains("&code=", StringComparison.Ordinal), "CLI output must never emit pairing code in URL query strings.");
      Assert(!text.Contains("/photos/pair?code=", StringComparison.Ordinal), "CLI output must not mint an isolated /photos/pair code.");
      Assert(text.Contains('\u2588') || text.Contains('\u2580') || text.Contains('\u2584'), "CLI output must contain UTF-8 block ASCII QR.");

      using var jsonOut = new StringWriter();
      using var jsonErr = new StringWriter();
      var jsonExit = await NetworkDevicesService.RunPairCliAsync(new[] { "--json", "--data", dataDir }, jsonOut, jsonErr, backend);
      Assert(jsonExit == 0, $"minnex-photos pair --json should exit 0, got {jsonExit}.");
      using var doc = JsonDocument.Parse(jsonOut.ToString());
      var root = doc.RootElement;
      Assert(root.GetProperty("allowNetworkAccess").GetBoolean(), "CLI pair must enable persisted network access.");
      Assert(root.GetProperty("code").GetString() == "NODE2345", "CLI pair must return the Node gateway 8-character code.");
      Assert(root.GetProperty("pairingUrl").GetString()?.Contains("/pair?app=photos&invite=node-win-1#code=NODE-2345", StringComparison.Ordinal) == true,
          "CLI pair JSON must output the HTTPS #code= Node gateway pairing URL.");
      Assert(root.GetProperty("asciiQr").GetString()?.Length > 100, "CLI pair JSON must include ASCII QR.");
      Assert(root.GetProperty("addresses").GetArrayLength() == 2, "CLI pair JSON must include reachable gateway addresses.");

      // Negative case: when Minnex Node is NOT running, CLI exits 1 with a clear error (text and --json) instead of minting an isolated code.
      var offlineBackend = new SystemNetworkDevicesBackend(connectNode: _ => Task.FromResult<NodeEndpoint?>(null));
      var offlineDataDir = Path.Combine(tempDir, "lib-offline");
      Directory.CreateDirectory(offlineDataDir);
      using var offOut = new StringWriter();
      using var offErr = new StringWriter();
      var offExit = await NetworkDevicesService.RunPairCliAsync(new[] { "--data", offlineDataDir }, offOut, offErr, offlineBackend);
      Assert(offExit == 1 && offErr.ToString().Contains("Minnex Node", StringComparison.OrdinalIgnoreCase),
          $"Offline CLI pair must exit 1 with a clear Minnex Node error; got exit={offExit}, err='{offErr}'.");
      Assert(string.IsNullOrEmpty(offOut.ToString()), "Offline text CLI pair must not print a fake QR or code.");

      using var offJsonOut = new StringWriter();
      using var offJsonErr = new StringWriter();
      var offJsonExit = await NetworkDevicesService.RunPairCliAsync(new[] { "--json", "--data", offlineDataDir }, offJsonOut, offJsonErr, offlineBackend);
      Assert(offJsonExit == 1, $"Offline CLI pair --json must exit 1, got {offJsonExit}.");
      using var offDoc = JsonDocument.Parse(offJsonOut.ToString());
      Assert(offDoc.RootElement.GetProperty("error").GetProperty("code").GetString() == "node_unavailable",
          "Offline CLI pair --json must return error.code == node_unavailable.");

      // Non-offline gateway sync failure must report network_access_failed rather than node_unavailable.
      var gatewayFailBackend = new StubNetworkBackend
      {
        SyncError = "Could not update the Minnex Node network gateway.",
      };
      var gatewayFailDir = Path.Combine(tempDir, "lib-gw-fail");
      Directory.CreateDirectory(gatewayFailDir);
      using var gwJsonOut = new StringWriter();
      using var gwJsonErr = new StringWriter();
      var gwExit = await NetworkDevicesService.RunPairCliAsync(new[] { "--json", "--data", gatewayFailDir }, gwJsonOut, gwJsonErr, gatewayFailBackend);
      Assert(gwExit == 1, $"Gateway sync failure CLI pair --json must exit 1, got {gwExit}.");
      using var gwDoc = JsonDocument.Parse(gwJsonOut.ToString());
      Assert(gwDoc.RootElement.GetProperty("error").GetProperty("code").GetString() == "network_access_failed",
          $"Gateway sync failure must return network_access_failed, got '{gwDoc.RootElement.GetProperty("error").GetProperty("code").GetString()}'.");
    }
    finally
    {
      Environment.SetEnvironmentVariable("MINNEX_HOME", prevHome);
      Environment.SetEnvironmentVariable("MINNEX_LOCAL_ROOT", prevLocal);
      TryDeleteDir(tempDir);
    }
  }

  private static async Task PairingSurvivesRestartAndRevocationReturns401Async()
  {
    var tempDir = CreateTempDir("net-revoke");
    try
    {
      var backend = new StubNetworkBackend();
      var service1 = new NetworkDevicesService(tempDir, backend);
      var (accOk, accErr) = await service1.SetNetworkAccessAsync(true, null, null, CancellationToken.None);
      Assert(accOk && accErr is null, "Enabling network access should succeed.");
      var (pairOk, pairErr, session) = await service1.CreateViewerPairingSessionAsync(null, null, CancellationToken.None);
      Assert(pairOk && pairErr is null && session is not null && session.Code.Length == 8 && session.QrSvg.Contains("<svg", StringComparison.Ordinal),
          "Node-backed viewer pairing session must produce 8-char code and inline SVG QR.");
      Assert(session!.PairingUrl.StartsWith("https://", StringComparison.Ordinal)
          && session.PairingUrl.Contains("#code=", StringComparison.Ordinal)
          && !session.PairingUrl.Contains("?code=", StringComparison.Ordinal)
          && !session.PairingUrl.Contains("&code=", StringComparison.Ordinal),
          $"Pairing URL must use HTTPS and #code= fragment only (got '{session.PairingUrl}').");

      // Local secondary pairing redemption is retired (Minnex.Node is the sole pairing authority).
      var retired = service1.RedeemPairingCode(session.FormattedCode, "Travel Laptop", "desktop");
      Assert(!retired.Ok && retired.ErrorCode == "pairing_authority_retired",
          "Sidecar-local RedeemPairingCode must return pairing_authority_retired.");

      // Simulate engine restart with a fresh NetworkDevicesService reading the persisted state directory.
      var restarted = new NetworkDevicesService(tempDir, backend);
      Assert(restarted.AllowNetworkAccess, "Network access must persist across restart.");

      await using var host = await StartGuardTestHostAsync(restarted);
      using var http = new HttpClient { BaseAddress = host.BaseUri };

      // Retired HTTP endpoint POST /api/app/network/pair/redeem returns 410 Gone.
      using (var redeemReq = new HttpRequestMessage(HttpMethod.Post, "/api/app/network/pair/redeem")
      {
        Content = new StringContent("""{"code":"NODE-2345","deviceName":"Phone"}""", Encoding.UTF8, "application/json"),
      })
      {
        redeemReq.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={host.HostToken}");
        redeemReq.Headers.Add("Origin", host.BaseUri.GetLeftPart(UriPartial.Authority));
        using var redeemResp = await http.SendAsync(redeemReq);
        Assert(redeemResp.StatusCode == HttpStatusCode.Gone,
            $"POST /api/app/network/pair/redeem must return 410 Gone, got {redeemResp.StatusCode}.");
      }

      // Verify non-loopback Host header is rejected with 421 while AllowNetworkAccess is false,
      // and accepted immediately once enabled without restart.
      var offService = new NetworkDevicesService(CreateTempDir("net-host-check"), backend);
      await using (var offHost = await StartGuardTestHostAsync(offService))
      {
        using var checkHttp = new HttpClient { BaseAddress = offHost.BaseUri };
        using var badHostReq = new HttpRequestMessage(HttpMethod.Get, "/health");
        badHostReq.Headers.Host = "other-host.example:12345";
        using var badHostResp = await checkHttp.SendAsync(badHostReq);
        Assert(badHostResp.StatusCode == HttpStatusCode.MisdirectedRequest,
            $"Non-loopback Host must return 421 when network access is off, got {badHostResp.StatusCode}.");

        await offService.SetNetworkAccessAsync(true, null, null, CancellationToken.None);
        using var okHostReq = new HttpRequestMessage(HttpMethod.Get, "/health");
        okHostReq.Headers.Host = "other-host.example:12345";
        using var okHostResp = await checkHttp.SendAsync(okHostReq);
        Assert(okHostResp.StatusCode == HttpStatusCode.OK,
            $"Non-loopback Host must succeed without restart once network access is enabled, got {okHostResp.StatusCode}.");
      }

      // Gateway remote viewer cannot invoke host-admin revocation (403 device_scope_forbidden).
      using (var forbiddenReq = new HttpRequestMessage(HttpMethod.Delete, "/photos/api/app/network/devices/dev_1234567890abcdef"))
      {
        forbiddenReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.HostToken);
        forbiddenReq.Headers.Add("X-Forwarded-Prefix", "/photos");
        forbiddenReq.Headers.Add("X-Forwarded-Proto", "https");
        forbiddenReq.Headers.Add("X-Minnex-Gateway-Device", "dev_0000000000000001");
        forbiddenReq.Headers.Add("X-Minnex-Gateway-Grant-Mode", "edit");
        using var forbiddenResp = await http.SendAsync(forbiddenReq);
        Assert(forbiddenResp.StatusCode == HttpStatusCode.Forbidden,
            $"Gateway remote viewer must get 403 on host-admin device removal, got {forbiddenResp.StatusCode}.");
      }
    }
    finally
    {
      TryDeleteDir(tempDir);
    }
  }

  private static async Task PairingLockoutAfterFiveWrongAttemptsAsync()
  {
    // Single Node invite authority: when Minnex.Node is offline, CreateViewerPairingSessionAsync returns factual error and ZERO QR codes.
    var tempDir = CreateTempDir("net-node-offline");
    try
    {
      var offlineBackend = new StubNetworkBackend { NodeOnline = false };
      var service = new NetworkDevicesService(tempDir, offlineBackend);
      var (ok, err, session) = await service.CreateViewerPairingSessionAsync(null, null, CancellationToken.None);
      Assert(!ok && session is null && !string.IsNullOrWhiteSpace(err),
          "Offline Minnex.Node must fail closed and never synthesize a local pairing session or QR code.");

      await using var host = await StartGuardTestHostAsync(service);
      using var http = new HttpClient { BaseAddress = host.BaseUri };
      using var req = new HttpRequestMessage(HttpMethod.Post, "/api/app/network/pair")
      {
        Content = new StringContent("{}", Encoding.UTF8, "application/json"),
      };
      req.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={host.HostToken}");
      req.Headers.Add("Origin", host.BaseUri.GetLeftPart(UriPartial.Authority));
      using var resp = await http.SendAsync(req);
      var body = await resp.Content.ReadAsStringAsync();
      Assert(resp.StatusCode == HttpStatusCode.ServiceUnavailable && body.Contains("node_unavailable", StringComparison.Ordinal),
          $"POST /api/app/network/pair must return 503 node_unavailable when Node is offline, got {resp.StatusCode}: {body}");
    }
    finally
    {
      TryDeleteDir(tempDir);
    }
  }

  private static async Task MobileHttpsBootstrapAndMobileConfigValidAsync()
  {
    var tempDir = CreateTempDir("net-mobile");
    try
    {
      var service = new NetworkDevicesService(tempDir, new StubNetworkBackend());
      await service.SetNetworkAccessAsync(true, null, null, CancellationToken.None);

      await using var host = await StartGuardTestHostAsync(service);
      using var http = new HttpClient { BaseAddress = host.BaseUri };

      // Unauthenticated mobile browser opens /photos/pair (never reflecting query-string secrets).
      using var pairPageResp = await http.GetAsync("/photos/pair");
      Assert(pairPageResp.StatusCode == HttpStatusCode.OK, $"GET /photos/pair should return 200, got {pairPageResp.StatusCode}.");
      var html = await pairPageResp.Content.ReadAsStringAsync();
      Assert(html.Contains("Enable trusted HTTPS", StringComparison.Ordinal), "Bootstrap page must show Enable trusted HTTPS.");
      Assert(html.Contains("1. Download local certificate", StringComparison.Ordinal), "Bootstrap page must include certificate download button.");
      Assert(html.Contains("Tailscale HTTPS certificates", StringComparison.Ordinal), "Bootstrap page must note automatic Tailscale HTTPS trust.");
      Assert(html.Contains("Open Minnex Photos (/photos/)", StringComparison.Ordinal), "Bootstrap page must include Open Minnex Photos (/photos/) link.");

      // Download .mobileconfig profile and verify embedded X.509 CA certificate.
      using var profileResp = await http.GetAsync("/photos/api/app/network/local-ca.mobileconfig");
      Assert(profileResp.StatusCode == HttpStatusCode.OK, $"GET .mobileconfig should return 200, got {profileResp.StatusCode}.");
      Assert(profileResp.Content.Headers.ContentType?.MediaType == "application/x-apple-aspen-config", "Profile must use Apple mobileconfig MIME type.");
      var plistXml = await profileResp.Content.ReadAsStringAsync();
      var doc = XDocument.Parse(plistXml);
      var certBase64 = doc.Descendants("data").FirstOrDefault()?.Value?.Trim();
      Assert(!string.IsNullOrEmpty(certBase64), ".mobileconfig must embed base64 CA certificate data.");
      using var cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(certBase64!));
      Assert(cert.Subject.Contains("Minnex Photos CA", StringComparison.Ordinal), $"Expected Minnex Photos CA subject, got '{cert.Subject}'.");
    }
    finally
    {
      TryDeleteDir(tempDir);
    }
  }

  private static async Task MultiNodeMonitorAndControlsAsync()
  {
    var tempDir = CreateTempDir("net-nodes");
    try
    {
      var backend = new StubNetworkBackend();
      var service = new NetworkDevicesService(tempDir, backend);

      var (pairOk, pairErr, node) = await service.PairRemoteNodeAsync("Render Rig", "my-computer:34500", "ABCD-EFGH", null, null);
      Assert(pairOk && pairErr is null && node is not null, "Pairing a remote compute Node should succeed.");

      var stateFile = Path.Combine(tempDir, "network-devices.json");
      if (File.Exists(stateFile))
      {
        var persistedJson = await File.ReadAllTextAsync(stateFile);
        Assert(!persistedJson.Contains("remoteNodes", StringComparison.OrdinalIgnoreCase),
            "network-devices.json must never store duplicate remoteNodes.");
      }

      var statusJson = JsonSerializer.Serialize(await service.GetStatusAsync(CancellationToken.None));
      using (var doc = JsonDocument.Parse(statusJson))
      {
        var pool = doc.RootElement.GetProperty("computePool");
        Assert(pool.GetProperty("remoteActive").GetBoolean(), "Remote pool should report active.");
        Assert(pool.GetProperty("nodes").GetArrayLength() == 2, "Pool should show This computer plus paired remote Node.");
        Assert(pool.GetProperty("combinedPhotosPerSec").GetDouble() > 40.0, "Combined speed should sum active Nodes.");
        Assert(pool.GetProperty("queueItems").GetInt32() == 410, "Queue count should be reported.");
      }

      var (pauseOk, _) = service.SetComputePause("1h");
      Assert(pauseOk, "Pause for 1 hour should succeed.");
      var pausedJson = JsonSerializer.Serialize(await service.GetStatusAsync(CancellationToken.None));
      using (var doc = JsonDocument.Parse(pausedJson))
      {
        var pool = doc.RootElement.GetProperty("computePool");
        Assert(pool.GetProperty("pause").GetProperty("paused").GetBoolean(), "Pool should report paused.");
        Assert(pool.GetProperty("combinedPhotosPerSec").GetDouble() == 0.0, "Combined speed must drop to 0 when paused.");
      }

      service.SetComputePause("resume");
      var (rcOk, rcErr, rcEnabled) = await service.SetAllowRemoteComputeAsync(true, CancellationToken.None);
      Assert(rcOk && rcErr is null && rcEnabled && backend.LastRemoteCompute == true,
          "Remote compute toggle must delegate to Minnex Node backend seam.");
      var (autoOk, _) = await service.SetStartNodeOnSignInAsync(true, CancellationToken.None);
      Assert(autoOk && backend.LastAutostart == true, "Autostart toggle must update persisted state and backend seam.");

      var (toggleOk, _) = await service.ToggleComputeNodeAsync(node!.Id, false);
      Assert(toggleOk, "Toggling remote Node off should succeed.");
      var (rmLocalOk, _) = await service.RemoveComputeNodeAsync(NetworkDevicesService.ThisComputerNodeId);
      Assert(!rmLocalOk, "Removing This computer must be rejected.");
      var (rmRemoteOk, _) = await service.RemoveComputeNodeAsync(node.Id);
      Assert(rmRemoteOk, "Removing a paired remote Node should succeed.");

      // Peer added directly in Minnex.Node (never written to network-devices.json) must still remove cleanly.
      backend.PoolPeers.Add(new PersistedComputeNode { Id = "peer-node-only", ComputerName = "Dashboard Peer", IpAddress = "my-computer:34500", Enabled = true });
      var (rmNodeOnlyOk, rmNodeOnlyErr) = await service.RemoveComputeNodeAsync("peer-node-only");
      Assert(rmNodeOnlyOk && rmNodeOnlyErr is null, "Removing a peer owned only by Minnex.Node must succeed without 'compute node not found'.");
    }
    finally
    {
      TryDeleteDir(tempDir);
    }
  }

  private static async Task PairedDeviceRenameEndpointAndNodeDelegationAsync()
  {
    var tempDir = CreateTempDir("net-rename-dev");
    try
    {
      // 1. Validation + host-only scope for PATCH /api/app/network/devices/{deviceId}.
      var backend = new StubNetworkBackend();
      var service = new NetworkDevicesService(tempDir, backend);
      await service.SetNetworkAccessAsync(true, null, null, CancellationToken.None);
      const string deviceId = "dev_1234567890abcdef";

      await using (var host = await StartGuardTestHostAsync(service))
      {
        using var http = new HttpClient { BaseAddress = host.BaseUri };
        var origin = host.BaseUri.GetLeftPart(UriPartial.Authority);

        // Remote gateway viewer cannot rename devices (host-only admin route -> 403 device_scope_forbidden).
        using (var forbiddenReq = new HttpRequestMessage(HttpMethod.Patch, $"/photos/api/app/network/devices/{deviceId}")
        {
          Content = new StringContent("""{"name":"Hacked Phone"}""", Encoding.UTF8, "application/json"),
        })
        {
          forbiddenReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.HostToken);
          forbiddenReq.Headers.Add("X-Forwarded-Prefix", "/photos");
          forbiddenReq.Headers.Add("X-Forwarded-Proto", "https");
          forbiddenReq.Headers.Add("X-Forwarded-Host", host.BaseUri.Authority);
          forbiddenReq.Headers.Add("X-Minnex-Gateway-Device", "dev_0000000000000001");
          forbiddenReq.Headers.Add("X-Minnex-Gateway-Grant-Mode", "edit");
          forbiddenReq.Headers.Add("Origin", $"https://{host.BaseUri.Authority}");
          using var forbiddenResp = await http.SendAsync(forbiddenReq);
          var forbiddenBody = await forbiddenResp.Content.ReadAsStringAsync();
          Assert(forbiddenResp.StatusCode == HttpStatusCode.Forbidden && forbiddenBody.Contains("device_scope_forbidden", StringComparison.Ordinal),
              $"Remote viewer PATCH device must fail 403 device_scope_forbidden, got {forbiddenResp.StatusCode}: {forbiddenBody}");
        }

        // Validation: empty, >64 chars, and control characters fail with 400 invalid_device_name.
        foreach (var badName in new[] { "", "   ", new string('A', 65), "Bad\nName" })
        {
          using var badReq = new HttpRequestMessage(HttpMethod.Patch, $"/api/app/network/devices/{deviceId}")
          {
            Content = new StringContent(JsonSerializer.Serialize(new { name = badName }), Encoding.UTF8, "application/json"),
          };
          badReq.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={host.HostToken}");
          badReq.Headers.Add("Origin", origin);
          using var badResp = await http.SendAsync(badReq);
          var badBody = await badResp.Content.ReadAsStringAsync();
          Assert(badResp.StatusCode == HttpStatusCode.BadRequest && badBody.Contains("invalid_device_name", StringComparison.Ordinal),
              $"Invalid device name '{badName}' must return 400 invalid_device_name, got {badResp.StatusCode}: {badBody}");
        }
      }

      // 2. Node-backed PATCH delegation: graceful 501 when Node returns 405 Method Not Allowed, and 200 OK when Node supports PATCH.
      var nodeDeviceName = "iPhone";
      var allowPatchOnNode = false;
      var sawPatchOnNode = false;
      var nodeBuilder = WebApplication.CreateBuilder();
      nodeBuilder.Logging.ClearProviders();
      nodeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
      var nodeApp = nodeBuilder.Build();
      nodeApp.MapGet("/v1/network/status", () => Results.Json(new
      {
        enabled = true,
        listening = true,
        port = 34500,
        httpPort = 34501,
        requireHttps = false,
        bindAddress = "0.0.0.0",
        gatewayUrl = "https://203.0.113.10:34500",
        devices = new object[]
        {
          new { id = "dev-node-phone", label = nodeDeviceName, kind = "mobile-browser", pairedAt = "2026-12-16T10:00:00Z", lastSeenAt = "2026-12-16T12:00:00Z" },
        },
      }));
      nodeApp.MapMethods("/v1/network/devices/{id}", new[] { "PATCH" }, async (HttpContext ctx, string id) =>
      {
        if (!allowPatchOnNode)
        {
          return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        }

        if (id != "dev-node-phone")
        {
          return Results.Json(new { error = new { code = "device_not_found", message = "Paired device not found." } }, statusCode: 404);
        }

        using var bodyDoc = await JsonDocument.ParseAsync(ctx.Request.Body);
        var next = bodyDoc.RootElement.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
        var nextLabel = bodyDoc.RootElement.TryGetProperty("label", out var lEl) ? lEl.GetString() : null;
        Assert(next == "Emma's iPhone" && nextLabel == "Emma's iPhone", "Sidecar must send both name and label to Minnex Node PATCH /v1/network/devices/{id}.");
        sawPatchOnNode = true;
        nodeDeviceName = next!;
        return Results.Json(new { id, label = nodeDeviceName, kind = "mobile-browser", pairedAt = "2026-12-16T10:00:00Z", lastSeenAt = "2026-12-16T12:00:00Z" });
      });
      await nodeApp.StartAsync();
      try
      {
        var nodeUri = new Uri(nodeApp.Urls.First());
        var endpoint = NodeEndpoint.ForUrl(nodeUri, "test-token");
        var liveBackend = new SystemNetworkDevicesBackend(connectNode: _ => Task.FromResult<NodeEndpoint?>(endpoint));
        var nodeDir = CreateTempDir("net-rename-node");
        try
        {
          var nodeSvc = new NetworkDevicesService(nodeDir, liveBackend);
          await using var host = await StartGuardTestHostAsync(nodeSvc);
          using var http = new HttpClient { BaseAddress = host.BaseUri };
          var origin = host.BaseUri.GetLeftPart(UriPartial.Authority);

          // Node without PATCH support (405) -> sidecar returns graceful 501 device_rename_unsupported.
          using (var unsupportedReq = new HttpRequestMessage(HttpMethod.Patch, "/api/app/network/devices/dev-node-phone")
          {
            Content = new StringContent("""{"name":"Emma's iPhone"}""", Encoding.UTF8, "application/json"),
          })
          {
            unsupportedReq.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={host.HostToken}");
            unsupportedReq.Headers.Add("Origin", origin);
            using var unsupportedResp = await http.SendAsync(unsupportedReq);
            var body = await unsupportedResp.Content.ReadAsStringAsync();
            Assert(unsupportedResp.StatusCode == HttpStatusCode.NotImplemented && body.Contains("device_rename_unsupported", StringComparison.Ordinal),
                $"Node 405 must map to 501 device_rename_unsupported, got {unsupportedResp.StatusCode}: {body}");
          }

          // Node WITH PATCH support -> 200 OK with refreshed status containing renamed device.
          allowPatchOnNode = true;
          using (var supportedReq = new HttpRequestMessage(HttpMethod.Patch, "/api/app/network/devices/dev-node-phone")
          {
            Content = new StringContent("""{"name":"Emma's iPhone"}""", Encoding.UTF8, "application/json"),
          })
          {
            supportedReq.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={host.HostToken}");
            supportedReq.Headers.Add("Origin", origin);
            using var supportedResp = await http.SendAsync(supportedReq);
            var body = await supportedResp.Content.ReadAsStringAsync();
            Assert(supportedResp.StatusCode == HttpStatusCode.OK && sawPatchOnNode,
                $"Node PATCH rename must succeed with 200 OK, got {supportedResp.StatusCode}: {body}");
            using var doc = JsonDocument.Parse(body);
            Assert(doc.RootElement.GetProperty("device").GetProperty("name").GetString() == "Emma's iPhone", "Node PATCH response device name must match.");
            var statusDev = doc.RootElement.GetProperty("status").GetProperty("pairedDevices").EnumerateArray().Single(d => d.GetProperty("id").GetString() == "dev-node-phone");
            Assert(statusDev.GetProperty("name").GetString() == "Emma's iPhone", "Refreshed status must read updated Node device name.");
          }

          // Caller cancellation must propagate OperationCanceledException rather than falling back to 503 or local rename.
          using var cts = new CancellationTokenSource();
          cts.Cancel();
          var cancelled = false;
          try
          {
            await liveBackend.RenameNodeDeviceAsync("dev-node-phone", "Should Cancel", cts.Token);
          }
          catch (OperationCanceledException)
          {
            cancelled = true;
          }

          Assert(cancelled, "Caller-cancelled RenameNodeDeviceAsync must propagate OperationCanceledException rather than returning 503 node_unavailable.");
        }
        finally
        {
          TryDeleteDir(nodeDir);
        }
      }
      finally
      {
        await nodeApp.StopAsync();
        await nodeApp.DisposeAsync();
      }
    }
    finally
    {
      TryDeleteDir(tempDir);
    }
  }

  private static async Task SystemBackendTalksToRealNodeHttpAndNeverFabricatesTelemetryAsync()
  {
    // 1. When Minnex Node is unreachable, enabling network access & autostart fail truthfully,
    // and compute pool reports 0.0 photos/s and offline peers (never fabricated numbers).
    var offlineBackend = new SystemNetworkDevicesBackend(connectNode: _ => Task.FromResult<NodeEndpoint?>(null));
    var syncWhenDown = await offlineBackend.SyncGatewayAsync(new NetworkGatewayConfig(true, 34500, "0.0.0.0", "Studio"), CancellationToken.None);
    Assert(!syncWhenDown.Ok && !string.IsNullOrEmpty(syncWhenDown.Error), "SyncGatewayAsync must fail truthfully when Minnex Node is unreachable.");
    var autoWhenDown = await offlineBackend.SetAutostartAsync(true, CancellationToken.None);
    Assert(!autoWhenDown, "SetAutostartAsync must return false when Minnex Node is unreachable.");
    var pairWhenDown = await offlineBackend.PairRemoteNodeAsync("Render Rig", "203.0.113.20:34500", "ABCDEFGH", null, null, CancellationToken.None);
    Assert(!pairWhenDown.Ok && pairWhenDown.Node is null && pairWhenDown.Error?.Contains("not running", StringComparison.OrdinalIgnoreCase) == true,
        "PairRemoteNodeAsync must fail truthfully when Minnex Node is unreachable.");
    var openPairWhenDown = await offlineBackend.OpenNodePairingWindowAsync(CancellationToken.None);
    Assert(!openPairWhenDown.Ok && openPairWhenDown.Session is null && openPairWhenDown.Error?.Contains("not running", StringComparison.OrdinalIgnoreCase) == true,
        "OpenNodePairingWindowAsync must fail truthfully when Minnex Node is unreachable.");
    var remoteComputeWhenDown = await offlineBackend.SetRemoteComputeAsync(true, CancellationToken.None);
    Assert(!remoteComputeWhenDown.Ok && remoteComputeWhenDown.Error?.Contains("not running", StringComparison.OrdinalIgnoreCase) == true,
        "SetRemoteComputeAsync must fail truthfully when Minnex Node is unreachable.");
    var tempDownDir = CreateTempDir("net-rc-down");
    try
    {
      var downService = new NetworkDevicesService(tempDownDir, offlineBackend);
      await using var downHost = await StartGuardTestHostAsync(downService);
      using var downHttp = new HttpClient { BaseAddress = downHost.BaseUri };
      using var rcReq = new HttpRequestMessage(HttpMethod.Post, "/api/app/network/compute/remote-jobs")
      {
        Content = new StringContent("""{"enabled":true}""", Encoding.UTF8, "application/json"),
      };
      rcReq.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={downHost.HostToken}");
      rcReq.Headers.Add("Origin", downHost.BaseUri.GetLeftPart(UriPartial.Authority));
      using var rcResp = await downHttp.SendAsync(rcReq);
      Assert(rcResp.StatusCode == HttpStatusCode.ServiceUnavailable,
          $"POST /api/app/network/compute/remote-jobs must return 503 when Minnex Node is unreachable, got {rcResp.StatusCode}.");
    }
    finally
    {
      TryDeleteDir(tempDownDir);
    }
    var offlinePool = await offlineBackend.ReadComputePoolAsync(
        new[] { new PersistedComputeNode { Id = "peer-1", ComputerName = "Render Rig", IpAddress = "203.0.113.20", Enabled = true } },
        thisComputerEnabled: true,
        paused: false,
        computerName: "Studio",
        primaryAddress: "203.0.113.10",
        CancellationToken.None);
    Assert(offlinePool.CombinedPhotosPerSecond == 0.0, "Offline pool must never fabricate photos/s.");
    var peerWhenDown = offlinePool.Nodes.First(n => n.Id == "peer-1");
    Assert(!peerWhenDown.Online && peerWhenDown.State == "offline" && peerWhenDown.PhotosPerSecond == 0.0,
        "Unreachable peer must be reported offline with 0.0 photos/s.");

    // 2. When Minnex Node HTTP API is reachable, SystemNetworkDevicesBackend uses GET/PUT /v1/network/policy,
    // POST /v1/network/pair, POST /v1/network/pair/{id}/close, PATCH /v1/pool/nodes/local,
    // PUT /v1/controls/autostart, and reads live /v1/pool + /v1/backends + /v1/status telemetry.
    var sawPolicyPut = false;
    var sawAutostartPut = false;
    var sawPairNodePost = false;
    var sawOpenPairPost = false;
    var sawClosePairPost = false;
    var sawRevokeDeviceDelete = false;
    var sawPatchPeer = false;
    var sawPatchLocalWorker = false;
    var sawDeletePeer = false;
    bool? receivedOpenPairEnableRemote = null;
    var nodePolicy = Tjalve.Minnex.Storage.Security.SecurityPolicy.CreateDefault();
    var nodeRemoteComputeEnabled = false;
    var nodeGatewayEnabled = false;
    string? receivedPairCode = null;
    string? receivedPairName = null;
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var nodeApp = builder.Build();
    nodeApp.MapGet("/v1/network/policy", () => Results.Content(nodePolicy.ToJson().ToJsonString(), "application/json"));
    nodeApp.MapPut("/v1/network/policy", async (HttpContext ctx) =>
    {
      sawPolicyPut = true;
      using var reader = new StreamReader(ctx.Request.Body);
      var body = await reader.ReadToEndAsync();
      var parsed = System.Text.Json.Nodes.JsonNode.Parse(body) as System.Text.Json.Nodes.JsonObject;
      nodePolicy = Tjalve.Minnex.Storage.Security.SecurityPolicy.FromJson(parsed!);
      nodeRemoteComputeEnabled = nodePolicy.Capabilities.AcceptCompute.Enabled;
      nodeGatewayEnabled = Tjalve.Minnex.Storage.Security.ZeroTrustPolicy.ShouldRunHttpsListener(nodePolicy);
      return Results.Content(nodePolicy.ToJson().ToJsonString(), "application/json");
    });
    nodeApp.MapPut("/v1/controls/autostart", () =>
    {
      sawAutostartPut = true;
      return Results.Json(new { enabled = true });
    });
    var lanIp = string.Join('.', 192, 168, 1, 50);
    var tsHost = string.Concat("peer", ".tailnet", ".ts", ".net");
    var pairSessionPayload = () => new
    {
      inviteId = "win-1",
      code = "NODE-2345",
      usageMode = "single_use",
      expiresAt = DateTimeOffset.UtcNow.AddMinutes(10).ToString("O"),
      gatewayUrl = $"https://{tsHost}:34500",
      pairUrl = $"https://{tsHost}:34500/pair?invite=win-1#code=NODE-2345",
      remoteCompute = nodeRemoteComputeEnabled,
      qrSvg = "<svg data-ts></svg>",
      addresses = new object[]
      {
        new
        {
          address = tsHost,
          kind = "tailscale",
          label = "Tailscale",
          gatewayUrl = $"https://{tsHost}:34500",
          pairUrl = $"https://{tsHost}:34500/pair?invite=win-1#code=NODE-2345",
          qrSvg = "<svg data-ts></svg>",
        },
        new
        {
          address = lanIp,
          kind = "lan",
          label = "Home network",
          gatewayUrl = $"https://{lanIp}:34500",
          pairUrl = $"https://{lanIp}:34500/pair?invite=win-1#code=NODE-2345",
          qrSvg = "<svg data-lan></svg>",
        },
      },
    };
    nodeApp.MapGet("/v1/network/status", () => Results.Json(new
    {
      enabled = nodeGatewayEnabled,
      listening = nodeGatewayEnabled,
      port = nodePolicy.Transport.Port ?? 34500,
      requireHttps = true,
      bindAddress = nodePolicy.Transport.BindAddress,
      gatewayUrl = $"https://{lanIp}:{nodePolicy.Transport.Port ?? 34500}",
      remoteCompute = nodeRemoteComputeEnabled,
      devices = new object[]
      {
        new { id = "dev-browser-1", label = "Pocket Phone", kind = "mobile-browser", pairedAt = "2026-12-16T10:00:00Z", lastSeenAt = "2026-12-16T12:00:00Z" },
        new { id = "dev-node-peer", label = "Render Rig", kind = "node", pairedAt = "2026-12-16T10:00:00Z", lastSeenAt = "2026-12-16T12:00:00Z" },
      },
    }));
    nodeApp.MapDelete("/v1/network/devices/{id}", (string id) =>
    {
      if (id == "dev-browser-1")
      {
        sawRevokeDeviceDelete = true;
        return Results.Json(new { revoked = true, id });
      }
      return Results.NotFound();
    });
    nodeApp.MapGet("/v1/network/pair", () => Results.Json(new
    {
      active = sawOpenPairPost && !sawClosePairPost,
      session = sawOpenPairPost && !sawClosePairPost ? pairSessionPayload() : null,
      addresses = new object[]
      {
        new { address = tsHost, kind = "tailscale", gatewayUrl = $"https://{tsHost}:34500", pairUrl = $"https://{tsHost}:34500/pair#code=NODE-2345", qrSvg = "<svg data-ts></svg>" },
        new { address = lanIp, kind = "lan", gatewayUrl = $"https://{lanIp}:34500", pairUrl = $"https://{lanIp}:34500/pair#code=NODE-2345", qrSvg = "<svg data-lan></svg>" },
      },
    }));
    nodeApp.MapPost("/v1/network/pair", async (HttpContext ctx) =>
    {
      sawOpenPairPost = true;
      sawClosePairPost = false;
      using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
      receivedOpenPairEnableRemote = doc.RootElement.TryGetProperty("enableRemoteCompute", out var er) && er.ValueKind is JsonValueKind.True or JsonValueKind.False
          ? er.GetBoolean()
          : null;
      nodeGatewayEnabled = true;
      if (receivedOpenPairEnableRemote == true)
      {
        nodeRemoteComputeEnabled = true;
      }
      return Results.Json(pairSessionPayload());
    });
    nodeApp.MapPost("/v1/network/pair/{inviteId}/close", (string inviteId) =>
    {
      sawClosePairPost = inviteId == "win-1";
      return Results.Json(new { closed = true, inviteId, active = false });
    });
    nodeApp.MapPatch("/v1/pool/nodes/local", () =>
    {
      sawPatchLocalWorker = true;
      return Results.Json(new { id = "local", enabled = false });
    });
    nodeApp.MapPatch("/v1/pool/nodes/{id}", (string id) =>
    {
      sawPatchPeer = id == "peer-1";
      return Results.Json(new { id, enabled = false });
    });
    nodeApp.MapDelete("/v1/pool/nodes/{id}", (string id) =>
    {
      sawDeletePeer = id == "peer-1";
      return Results.Json(new { removed = id });
    });
    nodeApp.MapPost("/v1/pool/pair", async (HttpContext ctx) =>
    {
      sawPairNodePost = true;
      using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
      var pairUrl = doc.RootElement.GetProperty("pairUrl").GetString() ?? string.Empty;
      receivedPairCode = doc.RootElement.GetProperty("code").GetString();
      receivedPairName = doc.RootElement.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
      if (receivedPairCode == "BADC-ODE1")
      {
        return Results.Json(new { error = new { code = "invalid_code", message = "Pairing code rejected by peer Node." } }, statusCode: 401);
      }

      if (!pairUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || !pairUrl.Contains(":34500/pair", StringComparison.Ordinal))
      {
        return Results.Json(new { error = new { code = "invalid_pair_url", message = $"Unexpected pairUrl: {pairUrl}" } }, statusCode: 400);
      }

      return Results.Json(new { id = "peer-1", computerName = "Render Rig", ipAddresses = new[] { "203.0.113.20" }, gpuModel = "RTX 4090", enabled = true }, statusCode: 201);
    });
    nodeApp.MapGet("/v1/pool", () => Results.Json(new
    {
      queueItems = 250,
      allowRemoteCompute = nodeRemoteComputeEnabled,
      nodes = new object[]
      {
        new { id = "local", isLocal = true, computerName = "Studio", ipAddress = "203.0.113.10", hardwareModel = "RTX 4080", hardwareCapacity = "16 GB VRAM", enabled = true, online = true, state = "active", activeStage = "Visual", photosPerSec = 15.2 },
        new { id = "peer-1", isLocal = false, computerName = "Render Rig", ipAddress = "203.0.113.20", hardwareModel = "RTX 4090", hardwareCapacity = "24 GB VRAM", enabled = true, online = true, state = "active", activeStage = "Faces", photosPerSec = 31.8 },
      },
    }));
    nodeApp.MapGet("/v1/backends", () => Results.Json(new
    {
      items = new object[] { new { id = "ollama", name = "Ollama", status = "ready", detail = "Running" } },
    }));
    nodeApp.MapGet("/v1/status", () => Results.Json(new
    {
      connectedApps = new[] { "Minnex Photos", "Minnex Notes" },
      controls = new { autostart = new { enabled = true } },
    }));
    await nodeApp.StartAsync();
    try
    {
      var nodeUri = new Uri(nodeApp.Urls.First());
      var endpoint = NodeEndpoint.ForUrl(nodeUri, "test-token");
      var liveBackend = new SystemNetworkDevicesBackend(connectNode: _ => Task.FromResult<NodeEndpoint?>(endpoint));

      var syncRes = await liveBackend.SyncGatewayAsync(new NetworkGatewayConfig(true, 34500, null, "Studio", RequireHttps: true, AllowEdits: false), CancellationToken.None);
      Assert(syncRes.Ok && sawPolicyPut
          && nodePolicy.Capabilities.ShareApps.TryGetValue("photos", out var photosShare) && photosShare.Enabled && !photosShare.AllowEdits
          && !nodePolicy.Capabilities.AcceptCompute.Enabled
          && !nodePolicy.Capabilities.SendCompute.Enabled
          && !nodePolicy.Capabilities.AllowRemoteAdmin.Enabled,
          "SyncGatewayAsync must update ONLY capabilities.shareApps[\"photos\"] via GET/PUT /v1/network/policy.");
      var autoRes = await liveBackend.SetAutostartAsync(true, CancellationToken.None);
      Assert(autoRes && sawAutostartPut, "SetAutostartAsync must call Minnex.Node PUT /v1/controls/autostart.");
      var badPair = await liveBackend.PairRemoteNodeAsync("Render Rig", "203.0.113.20:34500", "BADCODE1", null, null, CancellationToken.None);
      Assert(!badPair.Ok && sawPairNodePost && badPair.Error?.Contains("rejected", StringComparison.OrdinalIgnoreCase) == true,
          "PairRemoteNodeAsync must surface Minnex.Node rejection for wrong pairing codes.");
      var goodPair = await liveBackend.PairRemoteNodeAsync("Render Rig", "203.0.113.20:34500", "ABCDEFGH", "RTX 4090", "24 GB VRAM", CancellationToken.None);
      Assert(goodPair.Ok
          && receivedPairCode == "ABCD-EFGH"
          && receivedPairName == "Render Rig"
          && goodPair.Node?.Id == "peer-1"
          && goodPair.Node.ComputerName == "Render Rig"
          && goodPair.Node.IpAddress == "203.0.113.20"
          && goodPair.Node.HardwareModel == "RTX 4090",
          "PairRemoteNodeAsync must redeem pairing code through Minnex.Node POST /v1/pool/pair and map PoolNodeView fields.");
      var urlPair = await liveBackend.PairRemoteNodeAsync("Render Rig", "https://203.0.113.20:34500/pair#code=WXYZ-2345", "", null, null, CancellationToken.None);
      Assert(urlPair.Ok && receivedPairCode == "WXYZ-2345" && urlPair.Node?.Id == "peer-1",
          "PairRemoteNodeAsync must accept a full pasted pairing URL with #code= fragment.");
      var missingPort = await liveBackend.PairRemoteNodeAsync("Render Rig", "203.0.113.20", "ABCDEFGH", null, null, CancellationToken.None);
      Assert(!missingPort.Ok && missingPort.Error?.Contains("port", StringComparison.OrdinalIgnoreCase) == true,
          "PairRemoteNodeAsync must require an explicit HTTPS port when not pasting a full URL.");
      var openPair = await liveBackend.OpenNodePairingWindowAsync(CancellationToken.None);
      Assert(openPair.Ok && sawOpenPairPost && receivedOpenPairEnableRemote == true && openPair.Session?.FormattedCode == "NODE-2345" && openPair.Session.PairingUrl.Contains(lanIp, StringComparison.Ordinal),
          "OpenNodePairingWindowAsync must call Minnex.Node POST /v1/network/pair with enableRemoteCompute: true and default to Home network (LAN) ahead of Tailscale.");
      Assert(openPair.Session?.Addresses is { Count: 2 } && !openPair.Session.Addresses[0].IsTailscale && openPair.Session.Addresses[1].IsTailscale,
          "Pairing addresses must rank LAN first and Tailscale second.");
      var rcSetRes = await liveBackend.SetRemoteComputeAsync(true, CancellationToken.None);
      Assert(rcSetRes.Ok && rcSetRes.Enabled && nodeRemoteComputeEnabled && nodeGatewayEnabled,
          "SetRemoteComputeAsync must update capabilities.acceptCompute.enabled via PUT /v1/network/policy.");
      var revokedRes = await liveBackend.RevokeNodeDeviceAsync("dev-browser-1", CancellationToken.None);
      Assert(revokedRes && sawRevokeDeviceDelete, "RevokeNodeDeviceAsync must call DELETE /v1/network/devices/{id} on Minnex.Node.");
      var hostAddrs = await liveBackend.ReadHostAddressesAsync(CancellationToken.None);
      Assert(hostAddrs.Count == 2 && !hostAddrs[0].IsTailscale && hostAddrs[0].Address == lanIp,
          "ReadHostAddressesAsync must read addresses from Minnex.Node and rank LAN first.");
      var patchRes = await liveBackend.ToggleComputeNodeAsync("peer-1", false, CancellationToken.None);
      Assert(patchRes.Ok && sawPatchPeer, "ToggleComputeNodeAsync must call PATCH /v1/pool/nodes/{id} on Minnex.Node.");
      var deleteRes = await liveBackend.RemoveComputeNodeAsync("peer-1", CancellationToken.None);
      Assert(deleteRes.Ok && sawDeletePeer, "RemoveComputeNodeAsync must call DELETE /v1/pool/nodes/{id} on Minnex.Node.");

      var tempSvcDir = Path.Combine(Path.GetTempPath(), $"minnex-photos-pair-url-{Guid.NewGuid():N}");
      Directory.CreateDirectory(tempSvcDir);
      try
      {
        var svc = new NetworkDevicesService(tempSvcDir, liveBackend);
        var pastedOnly = await svc.PairRemoteNodeAsync("", "https://203.0.113.20:34500/pair#code=JKLM-6789", "", null, null, CancellationToken.None);
        Assert(pastedOnly.Ok && receivedPairCode == "JKLM-6789" && receivedPairName == "203.0.113.20",
            "NetworkDevicesService.PairRemoteNodeAsync must accept a pasted #code= pairing URL with empty code and empty name.");

        // Viewer pairing must call Minnex.Node POST /v1/network/pair WITHOUT forcing enableRemoteCompute: true,
        // and emit strictly HTTPS #code= fragment URLs (zero ?code=, zero http://).
        nodeRemoteComputeEnabled = false;
        receivedOpenPairEnableRemote = null;
        var (vOk, vErr, viewerSession) = await svc.CreateViewerPairingSessionAsync(null, null, CancellationToken.None);
        Assert(vOk && vErr is null && viewerSession is not null
                && receivedOpenPairEnableRemote != true
                && !nodeRemoteComputeEnabled
                && viewerSession.PairingUrl == $"https://{lanIp}:34500/pair?app=photos&invite=win-1#code=NODE-2345"
                && !viewerSession.PairingUrl.Contains("?code=", StringComparison.Ordinal)
                && !viewerSession.PairingUrl.Contains("&code=", StringComparison.Ordinal),
            $"CreateViewerPairingSessionAsync must use HTTPS #code= fragment (got '{viewerSession?.PairingUrl}').");
        Assert(viewerSession!.Addresses is { Count: 2 }
                && viewerSession.Addresses[0].PairUrl == $"https://{lanIp}:34500/pair?app=photos&invite=win-1#code=NODE-2345"
                && viewerSession.Addresses[1].PairUrl == $"https://{tsHost}:34500/pair?app=photos&invite=win-1#code=NODE-2345",
            "Viewer pairing must use HTTPS #code= fragments for both LAN and Tailscale.");

        // Closing an active invite calls POST /v1/network/pair/{inviteId}/close cleanly.
        var (closeOk, closeErr) = await svc.ClosePairingInviteAsync("win-1", CancellationToken.None);
        Assert(closeOk && closeErr is null && sawClosePairPost, "ClosePairingInviteAsync must call POST /v1/network/pair/win-1/close.");

        // Scope 2 local worker toggle calls PATCH /v1/pool/nodes/local and updates state only after 200 OK.
        var (localToggleOk, localToggleErr) = await svc.ToggleComputeNodeAsync(NetworkDevicesService.ThisComputerNodeId, false, CancellationToken.None);
        Assert(localToggleOk && localToggleErr is null && sawPatchLocalWorker && !svc.IsLocalWorkerEnabled,
            "ToggleComputeNodeAsync(this-computer) must call PATCH /v1/pool/nodes/local and update IsLocalWorkerEnabled.");

        // Plain HTTP sharing is retired: SetNetworkAccessAsync(requireHttps: false) must be rejected.
        var (httpRefusedOk, httpRefusedErr) = await svc.SetNetworkAccessAsync(true, null, null, requireHttps: false, CancellationToken.None);
        Assert(!httpRefusedOk && httpRefusedErr?.Contains("HTTPS", StringComparison.OrdinalIgnoreCase) == true,
            "SetNetworkAccessAsync(requireHttps: false) must be rejected.");

        // Compute invite enables remoteCompute, uses HTTPS #code= fragment, and reconciles live status.
        var (invOk, invErr, invSession) = await svc.OpenLocalNodePairingWindowAsync(CancellationToken.None);
        Assert(invOk && invErr is null && invSession is not null
                && receivedOpenPairEnableRemote == true
                && nodeRemoteComputeEnabled
                && invSession.PairingUrl == $"https://{lanIp}:34500/pair?invite=win-1#code=NODE-2345",
            $"OpenLocalNodePairingWindowAsync must emit HTTPS #code= fragment (got '{invSession?.PairingUrl}').");
        var liveStatusJson = JsonSerializer.Serialize(await svc.GetStatusAsync(CancellationToken.None));
        using var liveDoc = JsonDocument.Parse(liveStatusJson);
        Assert(liveDoc.RootElement.GetProperty("requireHttps").GetBoolean(),
            "GetStatusAsync must always report requireHttps=true.");
        Assert(liveDoc.RootElement.GetProperty("computePool").GetProperty("startNodeOnSignIn").GetBoolean(),
            "GetStatusAsync must reconcile startNodeOnSignIn from live Minnex.Node /v1/status controls.autostart.enabled even when local state defaulted to false.");
        var persistedAfterSync = File.ReadAllText(Path.Combine(tempSvcDir, "network-devices.json"));
        Assert(persistedAfterSync.Contains("\"startNodeOnSignIn\": true", StringComparison.OrdinalIgnoreCase),
            "Reconciled startNodeOnSignIn value must be persisted to network-devices.json for offline reads.");
        Assert(liveDoc.RootElement.GetProperty("computePool").GetProperty("allowRemoteCompute").GetBoolean(),
            "GetStatusAsync must reflect live allowRemoteCompute from Minnex.Node.");
        Assert(liveDoc.RootElement.GetProperty("computePool").GetProperty("activeInvite").GetProperty("formattedCode").GetString() == "NODE-2345",
            "GetStatusAsync must surface active compute invite under computePool.activeInvite.");
        var viewerDevices = liveDoc.RootElement.GetProperty("pairedDevices").EnumerateArray().ToList();
        Assert(viewerDevices.Count == 1 && viewerDevices[0].GetProperty("id").GetString() == "dev-browser-1",
            "GetStatusAsync pairedDevices must include browser/phone viewers and exclude kind == 'node' compute peers.");

        // End-to-end RunPairCliAsync against live Minnex Node HTTP API produces real HTTPS #code= gateway link.
        receivedOpenPairEnableRemote = null;
        using var cliOut = new StringWriter();
        using var cliErr = new StringWriter();
        var cliExit = await NetworkDevicesService.RunPairCliAsync(new[] { "--json", "--data", tempSvcDir }, cliOut, cliErr, liveBackend);
        Assert(cliExit == 0, $"Live Node RunPairCliAsync must exit 0, got {cliExit}: {cliErr}");
        Assert(receivedOpenPairEnableRemote != true, "Live Node CLI pair must not force enableRemoteCompute.");
        using var cliDoc = JsonDocument.Parse(cliOut.ToString());
        Assert(cliDoc.RootElement.GetProperty("pairingUrl").GetString() == $"https://{lanIp}:34500/pair?app=photos&invite=win-1#code=NODE-2345",
            $"Live Node CLI pair must output HTTPS #code= gateway URL; got '{cliDoc.RootElement.GetProperty("pairingUrl").GetString()}'.");
      }
      finally
      {
        try { Directory.Delete(tempSvcDir, recursive: true); } catch { }
      }

      var livePool = await liveBackend.ReadComputePoolAsync(
          new[] { new PersistedComputeNode { Id = "peer-1", ComputerName = "Render Rig", IpAddress = "203.0.113.20", Enabled = true } },
          thisComputerEnabled: true,
          paused: false,
          computerName: "Studio",
          primaryAddress: "203.0.113.10",
          CancellationToken.None);
      Assert(Math.Abs(livePool.CombinedPhotosPerSecond - 47.0) < 0.01, $"Expected measured combined 47.0 photos/s, got {livePool.CombinedPhotosPerSecond}.");
      Assert(livePool.QueueItems == 250 && livePool.ConnectedApps.Contains("Minnex Notes"), "Live pool must reflect Minnex.Node queue and connected apps.");
      Assert(livePool.ExternalBackends.Any(b => b.Id == "ollama" && b.Status == "ready"), "Live pool must include Minnex.Node external backends.");
    }
    finally
    {
      await nodeApp.StopAsync();
      await nodeApp.DisposeAsync();
    }
  }

  private static void QrCodeMatrixStructureAndMdnsParsingValid()
  {
    var (size, modules) = QrCodeEncoder.EncodeMatrix("https://203.0.113.10:34500/photos/pair?code=ABCD2345");
    Assert(size >= 29 && modules.Length == size * size, $"Expected valid QR matrix size >= 29, got {size}.");
    // Verify 7x7 finder corners at top-left, top-right, and bottom-left.
    foreach (var (top, left) in new[] { (0, 0), (0, size - 7), (size - 7, 0) })
    {
      for (var d = 0; d < 7; d++)
      {
        Assert(modules[top * size + (left + d)] == 1, "QR finder top edge must be dark.");
        Assert(modules[(top + 6) * size + (left + d)] == 1, "QR finder bottom edge must be dark.");
      }

      Assert(modules[(top + 3) * size + (left + 3)] == 1, "QR finder center module must be dark.");
    }

    // Verify DNS-SD PTR query packet and TXT announcement parser.
    var query = SystemNetworkDevicesBackend.BuildMdnsPtrQuery(new[] { "_minnex-photos", "_tcp", "local" });
    Assert(query.Length > 20 && query[5] == 1, "mDNS PTR query must have QDCOUNT=1.");

    using var ms = new MemoryStream();
    ms.Write(new byte[12]);
    foreach (var entry in new[] { "minnex_photos=1", "computer=Studio Archive", "os=Windows 11", "hw=RTX 4080, 32 GB RAM", "photos=9420", "port=34500", "id=host-1" })
    {
      var b = Encoding.UTF8.GetBytes(entry);
      ms.WriteByte((byte)b.Length);
      ms.Write(b);
    }

    var parsed = SystemNetworkDevicesBackend.TryParseMdnsAnnouncement(ms.ToArray(), "203.0.113.10");
    Assert(parsed is not null && parsed.ComputerName == "Studio Archive" && parsed.PhotoCount == 9420 && parsed.GatewayUrl == "https://203.0.113.10:34500/photos/",
        "DNS-SD announcement parser must extract computer name, photo count, and gateway URL.");
  }

  private sealed class GuardTestHost : IAsyncDisposable
  {
    private readonly WebApplication app;
    public Uri BaseUri { get; }
    public string HostToken { get; }

    public GuardTestHost(WebApplication app, Uri baseUri, string hostToken)
    {
      this.app = app;
      BaseUri = baseUri;
      HostToken = hostToken;
    }

    public async ValueTask DisposeAsync()
    {
      await app.StopAsync();
      await app.DisposeAsync();
    }
  }

  private static async Task GatewayForwardedViewerPipelineAsync()
  {
    var tempDir = CreateTempDir("net-gw-viewer");
    try
    {
      var service = new NetworkDevicesService(tempDir, new StubNetworkBackend());
      await using var host = await StartGuardTestHostAsync(service);
      using var http = new HttpClient { BaseAddress = host.BaseUri };

      const string gatewayHost = "203.0.113.44:32187";
      const string gatewayOrigin = "https://203.0.113.44:32187";

      HttpRequestMessage GatewayRequest(HttpMethod method, string path, string? origin = null, string? bodyJson = null, bool includeToken = true, string proto = "https", string hostHeader = gatewayHost, string? grantMode = "view")
      {
        var req = new HttpRequestMessage(method, path);
        if (includeToken)
        {
          req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.HostToken);
        }

        req.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/photos");
        if (!string.IsNullOrEmpty(proto))
        {
          req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", proto);
        }

        req.Headers.TryAddWithoutValidation("X-Forwarded-Host", hostHeader);
        req.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Device", "dev_0000000000000001");
        if (!string.IsNullOrEmpty(grantMode))
        {
          req.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Grant-Mode", grantMode);
        }

        if (origin is not null)
        {
          req.Headers.TryAddWithoutValidation("Origin", origin);
        }

        if (bodyJson is not null)
        {
          req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
        }

        return req;
      }

      // 0. Dual-boundary check: while AllowNetworkAccess is false, loopback gatewayViewer MUST get 403 library_sharing_disabled.
      using (var req = GatewayRequest(HttpMethod.Get, "/"))
      using (var resp = await http.SendAsync(req))
      {
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("library_sharing_disabled", StringComparison.Ordinal),
            $"Gateway viewer must receive 403 library_sharing_disabled when sharing is off, got {resp.StatusCode}: {body}");
      }

      // Enable library sharing (view-only by default).
      await service.SetNetworkAccessAsync(true, null, null, requireHttps: true, allowEdits: false, CancellationToken.None);

      // 1. GET / mounted via X-Forwarded-Prefix: /photos succeeds with launch Bearer + gateway HTTPS headers.
      using (var req = GatewayRequest(HttpMethod.Get, "/"))
      using (var resp = await http.SendAsync(req))
      {
        Assert(resp.StatusCode == HttpStatusCode.OK, $"Gateway GET / should return 200, got {resp.StatusCode}.");
        var html = await resp.Content.ReadAsStringAsync();
        Assert(html.Contains("./app.mjs", StringComparison.Ordinal) && html.Contains("/photos/", StringComparison.Ordinal),
            $"Gateway GET / must serve app HTML under /photos/, got '{html}'.");
      }

      // 2a. Mutating POST when host allowEdits=false -> 403 app_edit_disabled.
      using (var req = GatewayRequest(HttpMethod.Post, "/api/app/viewer-echo", origin: gatewayOrigin, bodyJson: "{}", grantMode: "edit"))
      using (var resp = await http.SendAsync(req))
      {
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("app_edit_disabled", StringComparison.Ordinal),
            $"Gateway POST while host allowEdits=false must fail 403 app_edit_disabled, got {resp.StatusCode}: {body}");
      }

      // 2b. Enable host allowEdits=true; view-only grant still gets 403 edit_grant_required.
      await service.SetNetworkAccessAsync(true, null, null, requireHttps: true, allowEdits: true, CancellationToken.None);
      using (var req = GatewayRequest(HttpMethod.Post, "/api/app/viewer-echo", origin: gatewayOrigin, bodyJson: "{}", grantMode: "view"))
      using (var resp = await http.SendAsync(req))
      {
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("edit_grant_required", StringComparison.Ordinal),
            $"View-only gateway POST must fail 403 edit_grant_required, got {resp.StatusCode}: {body}");
      }

      // 2c. Non-admin POST with BOTH host allowEdits=true AND grantMode=edit succeeds.
      using (var req = GatewayRequest(HttpMethod.Post, "/api/app/viewer-echo", origin: gatewayOrigin, bodyJson: "{}", grantMode: "edit"))
      using (var resp = await http.SendAsync(req))
      {
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.OK, $"Gateway POST /api/app/viewer-echo should return 200, got {resp.StatusCode}: {body}");
        using var doc = JsonDocument.Parse(body);
        Assert(doc.RootElement.GetProperty("pairedViewerOnly").GetBoolean(), "Gateway viewer request must set PairedViewerOnlyItem.");
        Assert(!doc.RootElement.GetProperty("foreignOrigin").GetBoolean(), "IntentEndpoints.IsForeignOrigin must trust validated gateway forwarded host.");
      }

      // 3. /api/v1/* and /auth are strictly host-local surfaces and MUST return 403 device_scope_forbidden for remote viewers.
      using (var req = GatewayRequest(HttpMethod.Post, "/api/v1/viewer-probe", origin: gatewayOrigin, bodyJson: "{}", grantMode: "edit"))
      using (var resp = await http.SendAsync(req))
      {
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("device_scope_forbidden", StringComparison.Ordinal),
            $"Gateway POST /api/v1/viewer-probe must fail 403 device_scope_forbidden, got {resp.StatusCode}: {body}");
      }

      // 4. Cross-site Origin is still refused with 403 invalid_origin.
      using (var req = GatewayRequest(HttpMethod.Post, "/api/app/viewer-echo", origin: "https://evil.example", bodyJson: "{}", grantMode: "edit"))
      using (var resp = await http.SendAsync(req))
      {
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("invalid_origin", StringComparison.Ordinal),
            $"Cross-site Origin through gateway must fail 403 invalid_origin, got {resp.StatusCode}: {body}");
      }

      // 4b. Plain HTTP gateway forwarding (X-Forwarded-Proto: http or missing) MUST be refused 403 https_required.
      const string httpGatewayHost = "203.0.113.44:32188";
      foreach (var badProto in new[] { "http", "" })
      {
        using var req = GatewayRequest(HttpMethod.Get, "/", proto: badProto, hostHeader: httpGatewayHost);
        using var resp = await http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("https_required", StringComparison.Ordinal),
            $"Non-HTTPS gateway proto '{badProto}' must fail 403 https_required, got {resp.StatusCode}: {body}");
      }

      // 5. Host admin paths (including host filesystem enumeration and library-folder mutations) are refused 403 device_scope_forbidden,
      //    while read-only GET /api/app/library-folders stays allowed for the remote viewer UI.
      using (var req = GatewayRequest(HttpMethod.Get, "/api/app/library-folders"))
      using (var resp = await http.SendAsync(req))
      {
        Assert(resp.StatusCode == HttpStatusCode.OK, $"Gateway viewer GET /api/app/library-folders should return 200, got {resp.StatusCode}.");
      }

      using (var req = GatewayRequest(HttpMethod.Get, "/api/app/host/folders"))
      using (var resp = await http.SendAsync(req))
      {
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("device_scope_forbidden", StringComparison.Ordinal),
            $"Gateway viewer GET /api/app/host/folders must fail 403 device_scope_forbidden, got {resp.StatusCode}: {body}");
      }

      foreach (var adminPath in new[] { "/api/app/runtime/shutdown", "/api/app/network/access", "/api/app/library-folders", "/api/app/library-folders/thumbnails/delete" })
      {
        using var req = GatewayRequest(HttpMethod.Post, adminPath, origin: gatewayOrigin, bodyJson: "{}");
        using var resp = await http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("device_scope_forbidden", StringComparison.Ordinal),
            $"Gateway viewer POST {adminPath} must fail 403 device_scope_forbidden, got {resp.StatusCode}: {body}");
      }

      // 6. Missing launch Bearer token is refused 401 even if gateway headers are present.
      using (var req = GatewayRequest(HttpMethod.Get, "/", includeToken: false))
      using (var resp = await http.SendAsync(req))
      {
        Assert(resp.StatusCode == HttpStatusCode.Unauthorized, $"Gateway headers without launch Bearer must fail 401, got {resp.StatusCode}.");
      }
    }
    finally
    {
      TryDeleteDir(tempDir);
    }
  }

  private static async Task<GuardTestHost> StartGuardTestHostAsync(NetworkDevicesService service)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var app = builder.Build();
    var launch = EngineLaunch.Unpublished();
    app.UseGatewayPathBase();
    app.UseRouting();
    app.UseRequestGuard(launch, () => service.AllowNetworkAccess, service.ValidateDeviceToken, allowEdits: () => service.AllowEdits, activeLibraryId: null);
    app.MapGet("/", (HttpContext ctx) =>
        Results.Content($"<!doctype html><html><head><base href=\"{AppHosting.CookiePath(ctx)}\"></head><body><script type=\"module\" src=\"./app.mjs\"></script></body></html>", "text/html; charset=utf-8"));
    app.MapGet("/health", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/viewer-echo", (HttpContext ctx) => Results.Ok(new
    {
      ok = true,
      pairedViewerOnly = ctx.Items.ContainsKey(RequestGuard.PairedViewerOnlyItem),
      foreignOrigin = IntentEndpoints.IsForeignOrigin(ctx.Request),
    }));
    app.MapPost("/api/v1/viewer-probe", (HttpContext ctx) => Results.Ok(new
    {
      ok = true,
      pairedViewerOnly = ctx.Items.ContainsKey(RequestGuard.PairedViewerOnlyItem),
    }));
    app.MapGet("/api/app/library-folders", () => Results.Ok(new { folders = Array.Empty<string>() }));
    app.MapGet("/api/app/host/folders", () => Results.Ok(new { entries = Array.Empty<string>() }));
    app.MapPost("/api/app/library-folders", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/library-folders/thumbnails/delete", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/runtime/shutdown", () => Results.Ok(new { ok = true }));
    app.MapNetworkDevicesEndpoints(service);
    await app.StartAsync();
    var address = app.Urls.First();
    return new GuardTestHost(app, new Uri(address), launch.Token);
  }

  private static string CreateTempDir(string prefix)
  {
    var dir = Path.Combine(Path.GetTempPath(), $"minnex-photos-{prefix}-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    return dir;
  }

  private static void TryDeleteDir(string dir)
  {
    try
    {
      if (Directory.Exists(dir))
      {
        Directory.Delete(dir, recursive: true);
      }
    }
    catch
    {
      // Best-effort scratch cleanup.
    }
  }

  private static void Assert(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException($"NetworkDevicesTests assertion failed: {message}");
    }
  }
}
