using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Client;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Tjalve.Minnex.Storage.Security;

internal static class ZeroTrustAndLifecycleTests
{
  public static async Task RunAsync()
  {
    await RequestGuardDualBoundaryAndEncodingEnforcementAsync();
    await DecoupledPolicySingleAuthorityAndFileMode0600Async();
    await ThreeHonestAiScopesAndMediaVisionPrivacyTagAsync();
    await AboutCatalogPreservesUpdatesV2SecurityFieldsAsync();
    Console.WriteLine("ZeroTrustAndLifecycleTests passed.");
  }

  private static async Task RequestGuardDualBoundaryAndEncodingEnforcementAsync()
  {
    var sharingEnabled = true;
    var allowEdits = false;
    const string activeLibraryId = "lib_0123456789abcdef";

    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var app = builder.Build();
    var launch = EngineLaunch.Unpublished();
    app.UseGatewayPathBase();
    app.UseRouting();
    app.UseRequestGuard(
        launch,
        serveNetwork: () => sharingEnabled,
        isPairedDeviceToken: null,
        allowEdits: () => allowEdits,
        activeLibraryId: () => activeLibraryId);

    app.MapGet("/api/app/items/{*slug}", (string slug) => Results.Ok(new { slug }));
    app.MapPost("/api/app/items/favorite", () => Results.Ok(new { favorited = true }));
    app.MapGet("/auth", () => Results.Ok(new { auth = true }));
    app.MapGet("/api/v1", () => Results.Ok(new { capabilities = Array.Empty<string>() }));
    app.MapPost("/api/v1/auth/code", () => Results.Ok(new { code = "secret" }));
    app.MapPost("/api/app/network/access", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/network/pair/{inviteId}/close", (string inviteId) => Results.Ok(new { closed = inviteId }));
    app.MapPost("/api/app/setup/check-location", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/setup/complete", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/setup/features/{featureId}/install", (string featureId) => Results.Ok(new { featureId }));
    app.MapPost("/api/app/folders/look", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/discovery/scan", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/imports/{jobId}/show-in-folder", (string jobId) => Results.Ok(new { jobId }));
    await app.StartAsync();
    try
    {
      var baseUri = new Uri(app.Urls.First());
      var gatewayHost = "203.0.113.10:34500";
      var gatewayOrigin = $"https://{gatewayHost}";
      using var http = new HttpClient { BaseAddress = baseUri };

      HttpRequestMessage GatewayReq(
          HttpMethod method,
          string path,
          string? proto = "https",
          string? grantMode = "view",
          string? libraryHeader = activeLibraryId,
          string? bodyJson = null)
      {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", launch.Token);
        req.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/photos");
        if (proto is not null) req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", proto);
        req.Headers.TryAddWithoutValidation("X-Forwarded-Host", gatewayHost);
        req.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Device", "dev_0000000000000001");
        if (grantMode is not null) req.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Grant-Mode", grantMode);
        if (libraryHeader is not null) req.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Library", libraryHeader);
        if (method != HttpMethod.Get && method != HttpMethod.Head)
        {
          req.Headers.TryAddWithoutValidation("Origin", gatewayOrigin);
        }

        if (bodyJson is not null)
        {
          req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
        }

        return req;
      }

      // 1. Live sharing toggle off -> instant 403 library_sharing_disabled over loopback gateway, while local desktop stays 200 OK.
      sharingEnabled = false;
      using (var req = GatewayReq(HttpMethod.Get, "/api/app/items/hello"))
      using (var resp = await http.SendAsync(req))
      {
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("library_sharing_disabled", StringComparison.Ordinal),
            $"Disabled sharing must return 403 library_sharing_disabled over loopback gateway, got {resp.StatusCode}: {body}");
      }

      using (var localReq = new HttpRequestMessage(HttpMethod.Get, "/api/app/items/hello"))
      {
        localReq.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={launch.Token}");
        using var localResp = await http.SendAsync(localReq);
        Assert(localResp.StatusCode == HttpStatusCode.OK,
            $"Local desktop session must stay 200 OK when sharing is off, got {localResp.StatusCode}.");
      }

      sharingEnabled = true;

      // 2. X-Forwarded-Proto must be https (403 https_required otherwise).
      foreach (var badProto in new string?[] { null, "", "http" })
      {
        using var req = GatewayReq(HttpMethod.Get, "/api/app/items/hello", proto: badProto);
        using var resp = await http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("https_required", StringComparison.Ordinal),
            $"Non-HTTPS X-Forwarded-Proto '{badProto}' must fail 403 https_required, got {resp.StatusCode}: {body}");
      }

      // 3. X-Minnex-Gateway-Library enforcement: mismatch -> 403 grant_missing; matching ID and "*" -> 200 OK.
      using (var wrongLib = GatewayReq(HttpMethod.Get, "/api/app/items/hello", libraryHeader: "lib_other0000000000"))
      using (var resp = await http.SendAsync(wrongLib))
      {
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("grant_missing", StringComparison.Ordinal),
            $"Mismatched X-Minnex-Gateway-Library must fail 403 grant_missing, got {resp.StatusCode}: {body}");
      }

      foreach (var okLib in new[] { activeLibraryId, "*" })
      {
        using var req = GatewayReq(HttpMethod.Get, "/api/app/items/hello", libraryHeader: okLib);
        using var resp = await http.SendAsync(req);
        Assert(resp.StatusCode == HttpStatusCode.OK, $"Matching library header '{okLib}' must return 200, got {resp.StatusCode}.");
      }

      // 4. Benign literal %25 in item slug succeeds (does NOT falsely trigger encoding rejection).
      using (var benignReq = GatewayReq(HttpMethod.Get, "/api/app/items/100%25-done"))
      using (var benignResp = await http.SendAsync(benignReq))
      {
        Assert(benignResp.StatusCode == HttpStatusCode.OK,
            $"Benign %25 path must succeed, got {benignResp.StatusCode}.");
      }

      // 5. All host-admin paths (including /auth, /api/v1/*, setup, filesystem, pair close, and 3-pass encoded variants)
      //    MUST return 403 device_scope_forbidden even for a view-only viewer (checked BEFORE allowEdits).
      var forbiddenPaths = new (HttpMethod Method, string Path, string? Body)[]
      {
        (HttpMethod.Get, "/auth", null),
        (HttpMethod.Get, "/api/v1", null),
        (HttpMethod.Post, "/api/v1/auth/code", "{}"),
        (HttpMethod.Post, "/api/app/network/access", "{}"),
        (HttpMethod.Post, "/api/app/network/pair/inv_1/close", "{}"),
        (HttpMethod.Post, "/api/app/setup/check-location", "{}"),
        (HttpMethod.Post, "/api/app/setup/complete", "{}"),
        (HttpMethod.Post, "/api/app/setup/features/faces/install", "{}"),
        (HttpMethod.Post, "/api/app/folders/look", "{}"),
        (HttpMethod.Post, "/api/app/discovery/scan", "{}"),
        (HttpMethod.Post, "/api/app/imports/job-1/show-in-folder", "{}"),
        (HttpMethod.Post, "/%2561pi/app/network/access", "{}"),
        (HttpMethod.Post, "/%252561pi/app/network/access", "{}"),
        (HttpMethod.Post, "/api/app//network/./access", "{}"),
      };
      foreach (var (method, path, bodyJson) in forbiddenPaths)
      {
        using var req = GatewayReq(method, path, grantMode: "view", bodyJson: bodyJson);
        using var resp = await http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("device_scope_forbidden", StringComparison.Ordinal),
            $"Host-admin path {method} {path} must return 403 device_scope_forbidden (even when view-only), got {resp.StatusCode}: {body}");
      }

      // 6. Dual mutation gates on non-admin write: require BOTH allowEdits == true AND grantMode == "edit".
      allowEdits = false;
      using (var req = GatewayReq(HttpMethod.Post, "/api/app/items/favorite", grantMode: "edit", bodyJson: "{}"))
      using (var resp = await http.SendAsync(req))
      {
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("app_edit_disabled", StringComparison.Ordinal),
            $"allowEdits=false must fail 403 app_edit_disabled, got {resp.StatusCode}: {body}");
      }

      allowEdits = true;
      using (var req = GatewayReq(HttpMethod.Post, "/api/app/items/favorite", grantMode: "view", bodyJson: "{}"))
      using (var resp = await http.SendAsync(req))
      {
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("edit_grant_required", StringComparison.Ordinal),
            $"grantMode=view must fail 403 edit_grant_required, got {resp.StatusCode}: {body}");
      }

      using (var req = GatewayReq(HttpMethod.Post, "/api/app/items/favorite", grantMode: "edit", bodyJson: "{}"))
      using (var resp = await http.SendAsync(req))
      {
        Assert(resp.StatusCode == HttpStatusCode.OK,
            $"allowEdits=true + grantMode=edit must return 200 OK, got {resp.StatusCode}.");
      }
    }
    finally
    {
      await app.StopAsync();
      await app.DisposeAsync();
    }
  }

  private static async Task DecoupledPolicySingleAuthorityAndFileMode0600Async()
  {
    var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-zt-policy-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);

    // Seed Node policy with Study already shared and acceptCompute disabled; enabling/disabling Photos must never alter Study or acceptCompute.
    var initialShares = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal)
    {
      ["study"] = new ShareAppEntry(true, "study", null, AllowEdits: true, ShareGeneration: 3),
    };
    var currentPolicy = SecurityPolicy.CreateDefault() with
    {
      Capabilities = SecurityCapabilities.Default() with { ShareApps = initialShares },
    };
    string? lastUsageMode = null;
    string? lastClosedInvite = null;

    var nodeBuilder = WebApplication.CreateBuilder();
    nodeBuilder.Logging.ClearProviders();
    nodeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    var nodeApp = nodeBuilder.Build();
    nodeApp.MapGet("/v1/network/policy", () => Results.Content(currentPolicy.ToJson().ToJsonString(), "application/json"));
    nodeApp.MapPut("/v1/network/policy", async (HttpContext ctx) =>
    {
      using var reader = new StreamReader(ctx.Request.Body);
      var parsed = JsonNode.Parse(await reader.ReadToEndAsync()) as JsonObject;
      currentPolicy = SecurityPolicy.FromJson(parsed!);
      return Results.Content(currentPolicy.ToJson().ToJsonString(), "application/json");
    });
    nodeApp.MapPost("/v1/network/pair", async (HttpContext ctx) =>
    {
      using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
      lastUsageMode = doc.RootElement.GetProperty("usageMode").GetString();
      return Results.Json(new
      {
        inviteId = "inv_single_1",
        code = "ABCD-2345",
        usageMode = lastUsageMode,
        expiresAt = DateTimeOffset.UtcNow.AddMinutes(10).ToString("O"),
        gatewayUrl = "https://203.0.113.10:34500",
        pairUrl = "https://203.0.113.10:34500/pair?app=photos&invite=inv_single_1#code=ABCD-2345",
        qrSvg = "<svg></svg>",
      });
    });
    nodeApp.MapPost("/v1/network/pair/{inviteId}/close", (string inviteId) =>
    {
      lastClosedInvite = inviteId;
      return Results.Json(new { closed = true, inviteId, active = false });
    });
    nodeApp.MapGet("/v1/network/status", () => Results.Json(new
    {
      enabled = ZeroTrustPolicy.ShouldRunHttpsListener(currentPolicy),
      listening = ZeroTrustPolicy.ShouldRunHttpsListener(currentPolicy),
      port = 34500,
      requireHttps = true,
      bindAddress = currentPolicy.Transport.BindAddress,
      gatewayUrl = "https://203.0.113.10:34500",
      remoteCompute = currentPolicy.Capabilities.AcceptCompute.Enabled,
      devices = Array.Empty<object>(),
    }));
    await nodeApp.StartAsync();

    try
    {
      var endpoint = NodeEndpoint.ForUrl(new Uri(nodeApp.Urls.First()), "node-token");
      var backend = new SystemNetworkDevicesBackend(connectNode: _ => Task.FromResult<NodeEndpoint?>(endpoint));
      var service = new NetworkDevicesService(tempDir, backend);

      // Default BindAddress is null (not "0.0.0.0"), RequireHttps is true.
      var initialStatus = JsonDocument.Parse(JsonSerializer.Serialize(await service.GetStatusAsync(CancellationToken.None))).RootElement;
      Assert(initialStatus.GetProperty("bindAddress").ValueKind == JsonValueKind.Null,
          "Default bindAddress must be null (automatic), not 0.0.0.0.");
      Assert(initialStatus.GetProperty("requireHttps").GetBoolean(), "RequireHttps must default true.");

      // Enabling Photos sharing modifies ONLY capabilities.shareApps["photos"] (preserves Study, acceptCompute=false, sendCompute=false, allowRemoteAdmin=false).
      var (ok, err) = await service.SetNetworkAccessAsync(true, null, null, requireHttps: true, allowEdits: true, CancellationToken.None);
      Assert(ok && err is null, $"Enabling Photos sharing should succeed: {err}");
      Assert(currentPolicy.Capabilities.ShareApps["photos"].Enabled && currentPolicy.Capabilities.ShareApps["photos"].AllowEdits,
          "shareApps[\"photos\"] must reflect enabled=true, allowEdits=true.");
      Assert(currentPolicy.Capabilities.ShareApps["study"].Enabled && currentPolicy.Capabilities.ShareApps["study"].ShareGeneration == 3,
          "Toggling Photos sharing must never disturb Study sharing.");
      Assert(!currentPolicy.Capabilities.AcceptCompute.Enabled && !currentPolicy.Capabilities.SendCompute.Enabled && !currentPolicy.Capabilities.AllowRemoteAdmin.Enabled,
          "Toggling Photos sharing must never enable acceptCompute, sendCompute, or allowRemoteAdmin.");

      // State file must be mode 0600 on Unix.
      var stateFile = Path.Combine(tempDir, "network-devices.json");
      if (!OperatingSystem.IsWindows())
      {
        var mode = File.GetUnixFileMode(stateFile);
        Assert(mode == (UnixFileMode.UserRead | UnixFileMode.UserWrite),
            $"network-devices.json must be mode 0600, got {mode}.");
      }

      // Default viewer invite uses single_use, HTTPS, and #code= fragment (zero ?code=).
      var (p1Ok, _, p1) = await service.CreateViewerPairingSessionAsync(null, null, CancellationToken.None);
      Assert(p1Ok && p1 is not null && lastUsageMode == InviteUsageModes.SingleUse,
          $"Default invite usageMode must be single_use, got '{lastUsageMode}'.");
      var check1 = ZeroTrustPolicy.InspectPairUrl(p1!.PairingUrl);
      Assert(check1.Valid && !check1.QueryContainsCode && check1.FragmentContainsCode,
          $"Viewer pairing URL failed InspectPairUrl: '{p1.PairingUrl}'.");

      // Multi-device window invite + explicit Close invite.
      var (p2Ok, _, p2) = await service.CreateViewerPairingSessionAsync(InviteUsageModes.MultiDeviceWindow, null, CancellationToken.None);
      Assert(p2Ok && p2 is not null && lastUsageMode == InviteUsageModes.MultiDeviceWindow,
          "Explicit multi_device_window usageMode must be forwarded to Node.");
      var (closeOk, closeErr) = await service.ClosePairingInviteAsync(p2!.Id, CancellationToken.None);
      Assert(closeOk && closeErr is null && lastClosedInvite == "inv_single_1",
          $"ClosePairingInviteAsync must close invite on Node, got {closeErr}.");
    }
    finally
    {
      await nodeApp.StopAsync();
      await nodeApp.DisposeAsync();
      try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
  }

  private static async Task ThreeHonestAiScopesAndMediaVisionPrivacyTagAsync()
  {
    var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-zt-scopes-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);

    var nodeOnline = true;
    var localWorkerCalls = 0;
    var analyzeCalls = 0;
    string? lastAnalyzeSourceApp = null;
    string? lastAnalyzeDataCategory = null;
    var currentPolicy = SecurityPolicy.CreateDefault();

    var nodeBuilder = WebApplication.CreateBuilder();
    nodeBuilder.Logging.ClearProviders();
    nodeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    var nodeApp = nodeBuilder.Build();
    nodeApp.MapGet("/v1/network/policy", () =>
        nodeOnline ? Results.Content(currentPolicy.ToJson().ToJsonString(), "application/json") : Results.StatusCode(503));
    nodeApp.MapPut("/v1/network/policy", async (HttpContext ctx) =>
    {
      if (!nodeOnline) return Results.StatusCode(503);
      using var reader = new StreamReader(ctx.Request.Body);
      currentPolicy = SecurityPolicy.FromJson((JsonObject)JsonNode.Parse(await reader.ReadToEndAsync())!);
      return Results.Content(currentPolicy.ToJson().ToJsonString(), "application/json");
    });
    nodeApp.MapPatch("/v1/pool/nodes/local", () =>
    {
      if (!nodeOnline) return Results.StatusCode(503);
      localWorkerCalls++;
      return Results.Json(new { id = "local", enabled = false });
    });
    nodeApp.MapGet("/v1/pool", () => Results.Json(new
    {
      nodes = new object[]
      {
        new { id = "peer-1", isLocal = false, enabled = true, online = true, state = "active" },
      },
    }));
    var expectedPins = NodeComputePool.BuildModelPins(new[] { "visual" });
    nodeApp.MapPost("/v1/pool/analyze", async (HttpContext ctx) =>
    {
      analyzeCalls++;
      using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
      lastAnalyzeSourceApp = doc.RootElement.TryGetProperty("sourceApp", out var sa) ? sa.GetString() : null;
      lastAnalyzeDataCategory = doc.RootElement.TryGetProperty("dataCategory", out var dc) ? dc.GetString() : null;
      return Results.Json(new
      {
        models = expectedPins.Select(kv => new { id = kv.Key, version = "1", sha256 = kv.Value.Sha256 }).ToArray(),
        results = new object[]
        {
          new { id = "item-1", outputs = new { visual = new { embedding = new float[] { 1f, 0f } } } },
        },
        itemsByNode = new Dictionary<string, int> { ["peer-1"] = 1 },
        failoverRequeues = 0,
      });
    });
    await nodeApp.StartAsync();

    try
    {
      var endpoint = NodeEndpoint.ForUrl(new Uri(nodeApp.Urls.First()), "node-token");
      var backend = new SystemNetworkDevicesBackend(connectNode: _ => Task.FromResult(nodeOnline ? endpoint : null));
      var service = new NetworkDevicesService(tempDir, backend);
      var changedEvents = 0;
      service.Changed += () => changedEvents++;

      // Scope 2 offline honesty: when Node is offline, toggling local worker fails and leaves state untouched!
      nodeOnline = false;
      var (offToggleOk, _) = await service.ToggleComputeNodeAsync(NetworkDevicesService.ThisComputerNodeId, false, CancellationToken.None);
      Assert(!offToggleOk && service.IsLocalWorkerEnabled,
          "Scope 2 toggle must fail cleanly without mutating IsLocalWorkerEnabled when Node is offline.");

      // Scope 3 offline honesty: fails cleanly without mutating state when Node is offline.
      var (offRcOk, _, _) = await service.SetAllowRemoteComputeAsync(true, CancellationToken.None);
      Assert(!offRcOk && !currentPolicy.Capabilities.AcceptCompute.Enabled,
          "Scope 3 toggle must fail cleanly when Node is offline.");

      // Scope 2 confirmed online: calls PATCH /v1/pool/nodes/local and updates state + fires Changed ONLY on 200 OK.
      nodeOnline = true;
      var (onToggleOk, onToggleErr) = await service.ToggleComputeNodeAsync(NetworkDevicesService.ThisComputerNodeId, false, CancellationToken.None);
      Assert(onToggleOk && onToggleErr is null && localWorkerCalls == 1 && !service.IsLocalWorkerEnabled && changedEvents == 1,
          "Scope 2 confirmed toggle must call PATCH /v1/pool/nodes/local, flip IsLocalWorkerEnabled, and fire Changed.");

      // Governor blocks local AI execution when Scope 2 is disabled and no remote pool is active (zero silent local fallback!).
      var emptyParams = JsonDocument.Parse("{}").RootElement;
      var governorNoRemote = new PipelineResourceGovernor(aiExecutionPolicy: service, hasActiveRemotePool: () => false);
      var blockedSubtask = governorNoRemote.EvaluateSubtask(new PipelineResourceContext(
          "job-1",
          "sub-1",
          new StageId("embed_image"),
          PipelineExecutionClass.ModelBoundBatch,
          emptyParams,
          DateTimeOffset.UtcNow));
      Assert(!blockedSubtask.CanProceed && blockedSubtask.Warnings.Any(w => w.Message.Contains("turned off", StringComparison.OrdinalIgnoreCase)),
          $"Scope 2 off without remote pool must hold AI stages in governor, got CanProceed={blockedSubtask.CanProceed}.");

      // Re-enable Scope 2 and test outbound compute privacy tag + Scope 1 pause!
      await service.ToggleComputeNodeAsync(NetworkDevicesService.ThisComputerNodeId, true, CancellationToken.None);
      var pool = new NodeComputePool(
          connect: _ => Task.FromResult<NodeEndpoint?>(endpoint),
          executionPolicy: service);
      var batch = new[] { new PoolAnalyzeItem("item-1", new byte[] { 1, 2, 3, 4 }) };

      // Active (unpaused): NodeComputePool dispatches with sourceApp="photos" and dataCategory="media_vision"!
      var activeDispatch = pool.TryAnalyzeBatch(batch, new[] { "visual" }, "background", CancellationToken.None);
      Assert(activeDispatch.Batch is not null && !activeDispatch.FallbackToLocal && !activeDispatch.Paused && analyzeCalls == 1,
          $"Expected active pool dispatch to succeed, got Fallback={activeDispatch.FallbackToLocal} Reason={activeDispatch.FallbackReason}.");
      Assert(lastAnalyzeSourceApp == "photos" && lastAnalyzeDataCategory == DataCategories.MediaVision,
          $"Outbound Photos compute must send sourceApp='photos' and dataCategory='media_vision', got '{lastAnalyzeSourceApp}' / '{lastAnalyzeDataCategory}'.");

      // Scope 1 pause (persisted across restart): halts BOTH Node dispatch AND local executors/governor with ZERO FallbackToLocal!
      var (pauseOk, _) = service.SetComputePause("until-resumed");
      Assert(pauseOk && service.IsLibraryAiPaused, "Scope 1 pause must set IsLibraryAiPaused.");

      // Verify persistence across restart!
      var restarted = new NetworkDevicesService(tempDir, backend);
      Assert(restarted.IsLibraryAiPaused, "Scope 1 pause must persist across sidecar restart.");

      var pausedPool = new NodeComputePool(
          connect: _ => Task.FromResult<NodeEndpoint?>(endpoint),
          executionPolicy: restarted);
      var pausedDispatch = pausedPool.TryAnalyzeBatch(batch, new[] { "visual" }, "background", CancellationToken.None);
      Assert(pausedDispatch.Paused && !pausedDispatch.FallbackToLocal && analyzeCalls == 1,
          $"Scope 1 paused dispatch must return Paused with ZERO Node calls and ZERO FallbackToLocal, got Paused={pausedDispatch.Paused} Fallback={pausedDispatch.FallbackToLocal} (calls={analyzeCalls}).");

      var governorWithRemote = new PipelineResourceGovernor(aiExecutionPolicy: restarted, hasActiveRemotePool: () => true);
      var pausedEval = governorWithRemote.EvaluateSubtask(new PipelineResourceContext(
          "job-1",
          "sub-2",
          new StageId("recognize_meal"),
          PipelineExecutionClass.ProviderBound,
          emptyParams,
          DateTimeOffset.UtcNow));
      Assert(!pausedEval.CanProceed && pausedEval.Warnings.Any(w => w.Message.Contains("paused", StringComparison.OrdinalIgnoreCase)),
          $"Scope 1 pause must hold recognize_meal even when remote pool exists, got CanProceed={pausedEval.CanProceed}.");

      // Scope 2 off with NO remote pool -> NodeComputePool returns LocalWorkerDisabled (NEVER FallbackToLocal!).
      restarted.SetComputePause("resume");
      await restarted.ToggleComputeNodeAsync(NetworkDevicesService.ThisComputerNodeId, false, CancellationToken.None);
      var offlineNodePool = new NodeComputePool(
          connect: _ => Task.FromResult<NodeEndpoint?>(null),
          executionPolicy: restarted);
      var localOffDispatch = offlineNodePool.TryAnalyzeBatch(batch, new[] { "visual" }, "background", CancellationToken.None);
      Assert(localOffDispatch.LocalWorkerDisabled && !localOffDispatch.FallbackToLocal,
          $"Scope 2 off without remote pool must return LocalWorkerDisabled (not FallbackToLocal), got LocalWorkerDisabled={localOffDispatch.LocalWorkerDisabled} Fallback={localOffDispatch.FallbackToLocal}.");

      // Scope 3 toggles ONLY capabilities.acceptCompute.enabled independently of sharing & Scope 1/2.
      var (rcOk, rcErr, rcVal) = await restarted.SetAllowRemoteComputeAsync(true, CancellationToken.None);
      Assert(rcOk && rcErr is null && rcVal && currentPolicy.Capabilities.AcceptCompute.Enabled,
          "Scope 3 must enable capabilities.acceptCompute.enabled via /v1/network/policy.");
      Assert(!currentPolicy.Capabilities.ShareApps.ContainsKey("photos"),
          "Enabling Scope 3 acceptCompute must not enable Photos library sharing.");
      Assert(!restarted.IsLocalWorkerEnabled, "Enabling Scope 3 must not flip Scope 2 IsLocalWorkerEnabled.");
    }
    finally
    {
      await nodeApp.StopAsync();
      await nodeApp.DisposeAsync();
      try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
  }

  private static Task AboutCatalogPreservesUpdatesV2SecurityFieldsAsync()
  {
    var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-zt-updates-v2-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
      var updatesPath = Path.Combine(tempDir, AboutCatalog.UpdateSettingsFileName);
      var seed = new JsonObject
      {
        ["schema"] = AboutCatalog.UpdateSettingsSchema,
        ["enabled"] = true,
        ["channel"] = "latest",
        ["lastFeedSequence"] = 12,
        ["lastFeedSha256"] = new string('a', 64),
        ["lastRevocationSequence"] = 4,
        ["lastRevocationSha256"] = new string('b', 64),
        ["lastTimestampSequence"] = 9,
        ["lastTimestampSha256"] = new string('c', 64),
        ["cachedRevokedKeyIds"] = new JsonArray("release-2027-revoked"),
        ["cachedRevocationsVerifiedAt"] = "2027-02-01T12:00:00.000Z",
        ["initialCheckSent"] = true,
        ["rolledBackVersions"] = new JsonObject(),
        ["pausedSurfaces"] = new JsonArray(),
      };
      File.WriteAllText(updatesPath, seed.ToJsonString());

      AboutCatalog.RecordRolledBackVersion(tempDir, "0.9.9-bad", "migration_failed", "/tmp/rollback.log");
      var catalog = new AboutCatalog(
          stateDirProvider: () => tempDir,
          stageOneUpdatesProvider: () => true);
      var (ok, _, _) = catalog.UpdateAutoUpdatePreferences(enabled: true, channel: "beta");
      Assert(ok, "UpdateAutoUpdatePreferences should succeed in Stage 1.");

      var saved = (JsonObject)JsonNode.Parse(File.ReadAllText(updatesPath))!;
      Assert((string?)saved["lastFeedSha256"] == new string('a', 64), "lastFeedSha256 must be preserved.");
      Assert((string?)saved["lastRevocationSha256"] == new string('b', 64), "lastRevocationSha256 must be preserved.");
      Assert((int?)saved["lastTimestampSequence"] == 9, "lastTimestampSequence must be preserved.");
      Assert((string?)saved["lastTimestampSha256"] == new string('c', 64), "lastTimestampSha256 must be preserved.");
      Assert((string?)saved["cachedRevocationsVerifiedAt"] == "2027-02-01T12:00:00.000Z", "cachedRevocationsVerifiedAt must be preserved.");
      var revokedArr = saved["cachedRevokedKeyIds"] as JsonArray;
      Assert(revokedArr is { Count: 1 } && (string?)revokedArr[0] == "release-2027-revoked",
          "cachedRevokedKeyIds must be preserved across RecordRolledBackVersion and preference writes.");
      Assert(saved["rolledBackVersions"]?["0.9.9-bad"] is not null, "Rolled-back version must be recorded.");
      return Task.CompletedTask;
    }
    finally
    {
      try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
  }

  private static void Assert(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException($"ZeroTrustAndLifecycleTests assertion failed: {message}");
    }
  }
}
