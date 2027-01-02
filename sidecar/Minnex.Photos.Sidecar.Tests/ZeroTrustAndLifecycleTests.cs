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
    await LiveNodePolicyDualBoundaryAndScopedLibraryEnforcementAsync();
    await DecoupledPolicySingleAuthorityAndFileMode0600Async();
    await ConcurrentScopedPolicyPatchAndPutConflictRetryAsync();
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
    app.MapGet("/api/app/network/status", () => Results.Ok(new { activePairing = new { code = "SECRET-1234" } }));
    app.MapGet("/api/app/network/discover", () => Results.Ok(new { computers = Array.Empty<object>() }));
    app.MapGet("/api/app/network/local-ca.mobileconfig", () => Results.Text("ca-profile"));
    app.MapPost("/api/app/network/local-ca.mobileconfig", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/network/access", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/network/pair/{inviteId}/close", (string inviteId) => Results.Ok(new { closed = inviteId }));
    app.MapGet("/api/app/setup/status", () => Results.Ok(new { ok = true }));
    app.MapGet("/api/app/setup/onboarding", () => Results.Ok(new { ok = true }));
    app.MapGet("/api/app/setup/downloads", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/setup/check", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/setup/check-location", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/setup/complete", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/setup/features/{featureId}/install", (string featureId) => Results.Ok(new { featureId }));
    app.MapPost("/api/app/folders/look", () => Results.Ok(new { ok = true }));
    app.MapGet("/api/app/folders/look/{lookId}/samples/{index:int}", (string lookId, int index) => Results.Ok(new { lookId, index }));
    app.MapPost("/api/app/folders/watch", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/folders/download", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/imports", () => Results.Created("/api/app/imports/1", new { ok = true }));
    app.MapPost("/api/app/exports", () => Results.Created("/api/app/exports/1", new { ok = true }));
    app.MapPost("/api/app/exports/preview", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/jobs", () => Results.Created("/api/app/jobs/1", new { ok = true }));
    app.MapPost("/api/app/jobs/pause-all", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/tracks/import", () => Results.Ok(new { ok = true }));
    app.MapPost("/api/app/maps/detail/download", () => Results.Ok(new { ok = true }));
    app.MapGet("/api/app/library-folders/migration-backups", () => Results.Ok(new { backups = Array.Empty<object>() }));
    app.MapPost("/api/app/apps/{id}/open", (string id) => Results.Ok(new { id }));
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

      // 5. All host-admin & host-filesystem paths (including /auth, /api/v1/*, /api/app/network/*,
      //    setup, imports, exports, folders, jobs, tracks/import, maps/detail, library-folders/*, apps/*,
      //    and 1/2/3-pass encoded variants) MUST return 403 device_scope_forbidden under BOTH read-only
      //    (allowEdits=false, grant=view) AND edit (allowEdits=true, grant=edit) — checked BEFORE allowEdits.
      var forbiddenPaths = new (HttpMethod Method, string Path, string? Body)[]
      {
        (HttpMethod.Get, "/auth", null),
        (HttpMethod.Get, "/api/v1", null),
        (HttpMethod.Post, "/api/v1/auth/code", "{}"),
        (HttpMethod.Get, "/api/app/network/status", null),
        (HttpMethod.Get, "/api/app/network/discover", null),
        (HttpMethod.Post, "/api/app/network/local-ca.mobileconfig", "{}"),
        (HttpMethod.Post, "/api/app/network/access", "{}"),
        (HttpMethod.Post, "/api/app/network/pair/inv_1/close", "{}"),
        (HttpMethod.Get, "/api/app/setup/status", null),
        (HttpMethod.Get, "/api/app/setup/onboarding", null),
        (HttpMethod.Get, "/api/app/setup/downloads", null),
        (HttpMethod.Post, "/api/app/setup/check", "{}"),
        (HttpMethod.Post, "/api/app/setup/check-location", "{}"),
        (HttpMethod.Post, "/api/app/setup/complete", "{}"),
        (HttpMethod.Post, "/api/app/setup/features/faces/install", "{}"),
        (HttpMethod.Post, "/api/app/folders/look", "{}"),
        (HttpMethod.Get, "/api/app/folders/look/look_1/samples/0", null),
        (HttpMethod.Post, "/api/app/folders/watch", "{}"),
        (HttpMethod.Post, "/api/app/folders/download", "{}"),
        (HttpMethod.Post, "/api/app/imports", "{}"),
        (HttpMethod.Post, "/api/app/exports", "{}"),
        (HttpMethod.Post, "/api/app/exports/preview", "{}"),
        (HttpMethod.Post, "/api/app/jobs", "{}"),
        (HttpMethod.Post, "/api/app/jobs/pause-all", "{}"),
        (HttpMethod.Post, "/api/app/tracks/import", "{}"),
        (HttpMethod.Post, "/api/app/maps/detail/download", "{}"),
        (HttpMethod.Get, "/api/app/library-folders/migration-backups", null),
        (HttpMethod.Post, "/api/app/apps/study/open", "{}"),
        (HttpMethod.Post, "/api/app/discovery/scan", "{}"),
        (HttpMethod.Post, "/api/app/imports/job-1/show-in-folder", "{}"),
        (HttpMethod.Get, "/api/app/network/%73tatus", null),
        (HttpMethod.Post, "/%2561pi/app/network/access", "{}"),
        (HttpMethod.Post, "/%252561pi/app/network/access", "{}"),
        (HttpMethod.Get, "/api/app/items/../network/status", null),
        (HttpMethod.Post, "/api/app//network/./access", "{}"),
      };
      foreach (var (edits, mode) in new[] { (false, "view"), (true, "edit") })
      {
        allowEdits = edits;
        foreach (var (method, path, bodyJson) in forbiddenPaths)
        {
          using var req = GatewayReq(method, path, grantMode: mode, bodyJson: bodyJson);
          using var resp = await http.SendAsync(req);
          var body = await resp.Content.ReadAsStringAsync();
          Assert(resp.StatusCode == HttpStatusCode.Forbidden && body.Contains("device_scope_forbidden", StringComparison.Ordinal),
              $"Host-admin path {method} {path} (allowEdits={edits}, grant={mode}) must return 403 device_scope_forbidden, got {resp.StatusCode}: {body}");
        }
      }

      // Mobile CA bootstrap remains allowed over GET only.
      using (var caReq = GatewayReq(HttpMethod.Get, "/api/app/network/local-ca.mobileconfig", grantMode: "view"))
      using (var caResp = await http.SendAsync(caReq))
      {
        Assert(caResp.StatusCode == HttpStatusCode.OK,
            $"GET /api/app/network/local-ca.mobileconfig must remain allowed for CA bootstrap, got {caResp.StatusCode}.");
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

  private static async Task LiveNodePolicyDualBoundaryAndScopedLibraryEnforcementAsync()
  {
    const string activeLibraryId = "lib_scoped_abcdef01";
    var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-zt-livepolicy-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);

    // Seed STALE local network-devices.json with allowNetworkAccess=true & allowEdits=true to prove
    // RequestGuard enforces live Minnex.Node /v1/network/policy (NOT stale local state!).
    File.WriteAllText(
        Path.Combine(tempDir, "network-devices.json"),
        """{"allowNetworkAccess":true,"allowEdits":true,"requireHttps":true}""");

    var policyCalls = 0;
    var delayPolicyGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var holdFirstProbe = false;
    var livePolicy = SecurityPolicy.CreateDefault() with
    {
      Capabilities = SecurityCapabilities.Default() with
      {
        ShareApps = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal)
        {
          // Broad "photos" enabled, but scoped "photos:<activeLibraryId>" takes precedence!
          ["photos"] = new ShareAppEntry(true, "photos", null, AllowEdits: false, ShareGeneration: 1),
          [$"photos:{activeLibraryId}"] = new ShareAppEntry(true, "photos", activeLibraryId, AllowEdits: true, ShareGeneration: 4),
        },
      },
    };

    var nodeBuilder = WebApplication.CreateBuilder();
    nodeBuilder.Logging.ClearProviders();
    nodeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    var nodeApp = nodeBuilder.Build();
    nodeApp.MapGet("/v1/network/policy", async () =>
    {
      Interlocked.Increment(ref policyCalls);
      if (Volatile.Read(ref holdFirstProbe))
      {
        await delayPolicyGate.Task;
      }

      return Results.Content(livePolicy.ToJson().ToJsonString(), "application/json");
    });
    nodeApp.MapGet("/v1/network/status", () => Results.Json(new { enabled = true, listening = true, port = 34500 }));
    await nodeApp.StartAsync();

    WebApplication? photosApp = null;
    try
    {
      var nodeUri = new Uri(nodeApp.Urls.First());
      var nodeEndpoint = NodeEndpoint.ForUrl(nodeUri, "test-node-token");
      var nodeReachable = true;
      var backend = new SystemNetworkDevicesBackend(
          installedModels: () => Array.Empty<string>(),
          connectNode: _ => Task.FromResult<NodeEndpoint?>(nodeReachable ? nodeEndpoint : null),
          probeNode: _ => Task.FromResult<NodeEndpoint?>(nodeReachable ? nodeEndpoint : null));
      var service = new NetworkDevicesService(tempDir, backend, activeLibraryId: activeLibraryId);

      // Concurrent probes coalesce into 1 HTTP call to Minnex.Node!
      Volatile.Write(ref holdFirstProbe, true);
      var concurrentTasks = Enumerable.Range(0, 6)
          .Select(_ => service.ResolveLiveSharePolicyAsync(isGatewayViewer: true))
          .ToArray();
      await Task.Delay(40);
      delayPolicyGate.TrySetResult();
      var snapshots = await Task.WhenAll(concurrentTasks);
      Volatile.Write(ref holdFirstProbe, false);
      Assert(policyCalls == 1, $"Concurrent live policy probes must coalesce into 1 GET /v1/network/policy call, got {policyCalls}.");
      Assert(snapshots.All(s => s.Enabled && s.AllowEdits && s.ShareGeneration == 4),
          "Scoped shareApps['photos:<activeLibraryId>'] must override broad 'photos' entry.");

      // Mount real RequestGuard + MapNetworkDevicesEndpoints wired to live ResolveLiveSharePolicyAsync.
      var photosBuilder = WebApplication.CreateBuilder();
      photosBuilder.Logging.ClearProviders();
      photosBuilder.WebHost.UseUrls("http://127.0.0.1:0");
      photosApp = photosBuilder.Build();
      var launch = EngineLaunch.Unpublished();
      photosApp.UseGatewayPathBase();
      photosApp.UseRouting();
      photosApp.UseRequestGuard(
          launch,
          serveNetwork: () => service.AllowNetworkAccess,
          isPairedDeviceToken: null,
          allowEdits: () => service.AllowEdits,
          activeLibraryId: () => activeLibraryId,
          resolveLivePolicy: (isGateway, ct) => service.ResolveLiveSharePolicyAsync(isGateway, ct));
      photosApp.MapNetworkDevicesEndpoints(service);
      photosApp.MapGet("/api/app/items/ok", () => Results.Ok(new { ok = true }));
      photosApp.MapPost("/api/app/items/favorite", () => Results.Ok(new { favorited = true }));
      await photosApp.StartAsync();

      using var http = new HttpClient { BaseAddress = new Uri(photosApp.Urls.First()) };
      var gwHost = "203.0.113.10:34500";
      HttpRequestMessage Gw(HttpMethod method, string path, string? shareGen = "4", string grant = "edit")
      {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", launch.Token);
        req.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/photos");
        req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        req.Headers.TryAddWithoutValidation("X-Forwarded-Host", gwHost);
        req.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Device", "dev_0000000000000001");
        req.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Grant-Mode", grant);
        req.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Library", activeLibraryId);
        if (shareGen is not null)
        {
          req.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Share-Generation", shareGen);
        }

        if (method != HttpMethod.Get)
        {
          req.Headers.TryAddWithoutValidation("Origin", $"https://{gwHost}");
          req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        return req;
      }

      // 1. Live scoped library allows read + edit at current shareGeneration=4, while /api/app/network/status is blocked!
      using (var okResp = await http.SendAsync(Gw(HttpMethod.Post, "/api/app/items/favorite", shareGen: "4", grant: "edit")))
      {
        Assert(okResp.StatusCode == HttpStatusCode.OK, $"Expected 200 for scoped library edit at shareGen=4, got {okResp.StatusCode}.");
      }

      using (var statusLeakResp = await http.SendAsync(Gw(HttpMethod.Get, "/api/app/network/status", shareGen: "4", grant: "view")))
      {
        var body = await statusLeakResp.Content.ReadAsStringAsync();
        Assert(statusLeakResp.StatusCode == HttpStatusCode.Forbidden && body.Contains("device_scope_forbidden", StringComparison.Ordinal),
            $"Real MapNetworkDevicesEndpoints /api/app/network/status must return 403 device_scope_forbidden, got {statusLeakResp.StatusCode}: {body}");
      }

      // 2. Stale X-Minnex-Gateway-Share-Generation (< 4) -> immediate 403 library_sharing_disabled!
      using (var staleGenResp = await http.SendAsync(Gw(HttpMethod.Get, "/api/app/items/ok", shareGen: "3", grant: "view")))
      {
        var body = await staleGenResp.Content.ReadAsStringAsync();
        Assert(staleGenResp.StatusCode == HttpStatusCode.Forbidden && body.Contains("library_sharing_disabled", StringComparison.Ordinal),
            $"Stale shareGeneration 3 < 4 must return 403 library_sharing_disabled, got {staleGenResp.StatusCode}: {body}");
      }

      // 3. Disabling scoped photos:<activeLibraryId> on Minnex.Node IMMEDIATELY blocks gatewayViewer despite stale local allowNetworkAccess=true!
      livePolicy = livePolicy with
      {
        Capabilities = livePolicy.Capabilities with
        {
          ShareApps = new Dictionary<string, ShareAppEntry>(livePolicy.Capabilities.ShareApps, StringComparer.Ordinal)
          {
            [$"photos:{activeLibraryId}"] = new ShareAppEntry(false, "photos", activeLibraryId, AllowEdits: false, ShareGeneration: 5),
          },
        },
      };
      using (var disabledResp = await http.SendAsync(Gw(HttpMethod.Get, "/api/app/items/ok", shareGen: "5", grant: "view")))
      {
        var body = await disabledResp.Content.ReadAsStringAsync();
        Assert(disabledResp.StatusCode == HttpStatusCode.Forbidden && body.Contains("library_sharing_disabled", StringComparison.Ordinal),
            $"Disabling scoped library on Minnex.Node must immediately return 403 library_sharing_disabled, got {disabledResp.StatusCode}: {body}");
      }

      // 4. Re-enable on Node, then make Node unreachable -> fails closed (403 library_sharing_disabled) despite stale local allowNetworkAccess=true!
      livePolicy = livePolicy with
      {
        Capabilities = livePolicy.Capabilities with
        {
          ShareApps = new Dictionary<string, ShareAppEntry>(livePolicy.Capabilities.ShareApps, StringComparer.Ordinal)
          {
            [$"photos:{activeLibraryId}"] = new ShareAppEntry(true, "photos", activeLibraryId, AllowEdits: true, ShareGeneration: 6),
          },
        },
      };
      nodeReachable = false;
      using (var offlineResp = await http.SendAsync(Gw(HttpMethod.Get, "/api/app/items/ok", shareGen: "6", grant: "view")))
      {
        var body = await offlineResp.Content.ReadAsStringAsync();
        Assert(offlineResp.StatusCode == HttpStatusCode.Forbidden && body.Contains("library_sharing_disabled", StringComparison.Ordinal),
            $"Unreachable Minnex.Node on gatewayViewer must fail closed with 403 library_sharing_disabled, got {offlineResp.StatusCode}: {body}");
      }
    }
    finally
    {
      if (photosApp is not null)
      {
        await photosApp.StopAsync();
        await photosApp.DisposeAsync();
      }

      await nodeApp.StopAsync();
      await nodeApp.DisposeAsync();
      try { Directory.Delete(tempDir, recursive: true); } catch { }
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

      // Enabling Scope 3 toggles ONLY capabilities.acceptCompute.enabled independently of sharing & Scope 1/2.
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

  private static async Task ConcurrentScopedPolicyPatchAndPutConflictRetryAsync()
  {
    const string scopedLibraryId = "lib_atomic_patch_01";
    var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-zt-atomic-patch-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);

    var policyGate = new object();
    var shareFloors = new Dictionary<string, long>(StringComparer.Ordinal);
    var peerFloors = new Dictionary<string, long>(StringComparer.Ordinal);
    var currentPolicy = SecurityPolicy.CreateDefault() with
    {
      PolicyVersion = 2,
      Capabilities = SecurityCapabilities.Default() with
      {
        ShareApps = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal)
        {
          ["study"] = new ShareAppEntry(true, "study", null, AllowEdits: true, ShareGeneration: 3),
          [$"photos:{scopedLibraryId}"] = new ShareAppEntry(true, "photos", scopedLibraryId, AllowEdits: false, ShareGeneration: 5),
        },
        SendCompute = new SendComputeCapability(true, [DataCategories.HealthMedical]),
      },
    };
    string? committedComputerName = "Initial Studio";
    var patchBodies = new List<JsonObject>();
    var putAttempts = 0;
    var legacySettingsPuts = 0;
    var legacyRemoteComputePuts = 0;
    int? patchForcedStatus = null;
    int? getForcedStatus = null;
    var injectConcurrentStudyMutationOnGet = false;
    var injectConcurrentAcceptAppsMutationOnGet = false;
    var forceAllPutsConflict = false;

    void RecordFloors(SecurityPolicy policy)
    {
      foreach (var (k, v) in policy.Capabilities.ShareApps)
      {
        if (!shareFloors.TryGetValue(k, out var prev) || v.ShareGeneration > prev) shareFloors[k] = v.ShareGeneration;
      }
      foreach (var (k, v) in policy.OutboundPeers)
      {
        if (!peerFloors.TryGetValue(k, out var prev) || v.PeerGeneration > prev) peerFloors[k] = v.PeerGeneration;
      }
    }

    var nodeBuilder = WebApplication.CreateBuilder();
    nodeBuilder.Logging.ClearProviders();
    nodeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    var nodeApp = nodeBuilder.Build();

    nodeApp.MapGet("/v1/network/policy", () =>
    {
      if (getForcedStatus is { } forcedGet)
      {
        return Results.StatusCode(forcedGet);
      }

      SecurityPolicy snapshot;
      lock (policyGate)
      {
        snapshot = currentPolicy;
        if (injectConcurrentStudyMutationOnGet)
        {
          injectConcurrentStudyMutationOnGet = false;
          // Simulate Study concurrently mutating shareApps["study"] AFTER Photos took its GET snapshot!
          RecordFloors(currentPolicy);
          var studyPatch = new JsonObject
          {
            ["capabilities"] = new JsonObject
            {
              ["shareApps"] = new JsonObject
              {
                ["study"] = new JsonObject
                {
                  ["enabled"] = false,
                  ["app"] = "study",
                  ["libraryId"] = null,
                  ["allowEdits"] = false,
                },
              },
            },
          };
          currentPolicy = ZeroTrustPolicy.ApplyPatch(currentPolicy, studyPatch, shareFloors, peerFloors);
          RecordFloors(currentPolicy);
        }

        if (injectConcurrentAcceptAppsMutationOnGet)
        {
          injectConcurrentAcceptAppsMutationOnGet = false;
          // Simulate another client setting acceptCompute.allowedApps = ["study"] between Photos' GET and PATCH!
          RecordFloors(currentPolicy);
          var acceptPatch = new JsonObject
          {
            ["capabilities"] = new JsonObject
            {
              ["acceptCompute"] = new JsonObject
              {
                ["allowedApps"] = new JsonArray("study"),
              },
            },
          };
          currentPolicy = ZeroTrustPolicy.ApplyPatch(currentPolicy, acceptPatch, shareFloors, peerFloors);
          RecordFloors(currentPolicy);
        }
      }

      return Results.Content(snapshot.ToJson().ToJsonString(), "application/json");
    });

    nodeApp.MapPatch("/v1/network/policy", async (HttpContext ctx) =>
    {
      if (patchForcedStatus is { } forcedPatch)
      {
        if (forcedPatch is StatusCodes.Status400BadRequest or StatusCodes.Status500InternalServerError)
        {
          return Results.Json(
              new { error = new { code = "policy_rejected", message = $"Simulated PATCH rejection ({forcedPatch})." } },
              statusCode: forcedPatch);
        }

        return Results.StatusCode(forcedPatch);
      }

      using var reader = new StreamReader(ctx.Request.Body);
      var patchObj = (JsonObject)JsonNode.Parse(await reader.ReadToEndAsync())!;
      lock (policyGate)
      {
        patchBodies.Add((JsonObject)JsonNode.Parse(patchObj.ToJsonString())!);
        RecordFloors(currentPolicy);
        try
        {
          currentPolicy = ZeroTrustPolicy.ApplyPatch(currentPolicy, patchObj, shareFloors, peerFloors);
        }
        catch (ZeroTrustPolicyException ex)
        {
          return Results.Json(
              new { error = new { code = ex.Code, message = ex.Message, field = ex.Field } },
              statusCode: ex.Status);
        }

        RecordFloors(currentPolicy);
        if (patchObj.TryGetPropertyValue("computerName", out var cn) && cn is not null && cn.GetValueKind() == JsonValueKind.String)
        {
          committedComputerName = cn.GetValue<string>().Trim();
        }

        return Results.Content(currentPolicy.ToJson().ToJsonString(), "application/json");
      }
    });

    nodeApp.MapPut("/v1/network/policy", async (HttpContext ctx) =>
    {
      using var reader = new StreamReader(ctx.Request.Body);
      var parsed = SecurityPolicy.FromJson((JsonObject)JsonNode.Parse(await reader.ReadToEndAsync())!);
      lock (policyGate)
      {
        putAttempts++;
        if (forceAllPutsConflict || parsed.PolicyVersion != currentPolicy.PolicyVersion)
        {
          return Results.Json(
              new
              {
                error = new
                {
                  code = "policy_version_conflict",
                  message = $"Stale policyVersion {parsed.PolicyVersion}; current is {currentPolicy.PolicyVersion}.",
                },
              },
              statusCode: StatusCodes.Status409Conflict);
        }

        RecordFloors(currentPolicy);
        currentPolicy = ZeroTrustPolicy.NormalizeGenerations(currentPolicy, parsed, shareFloors, peerFloors);
        RecordFloors(currentPolicy);
        return Results.Content(currentPolicy.ToJson().ToJsonString(), "application/json");
      }
    });

    nodeApp.MapPut("/v1/network/computer-name", async (HttpContext ctx) =>
    {
      using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
      if (doc.RootElement.TryGetProperty("computerName", out var cn))
      {
        lock (policyGate) committedComputerName = cn.GetString();
      }
      return Results.Json(new { ok = true });
    });

    nodeApp.MapPut("/v1/network/settings", async (HttpContext ctx) =>
    {
      using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
      Assert(doc.RootElement.GetProperty("requireHttps").GetBoolean(),
          "Legacy PUT /v1/network/settings fallback must still enforce requireHttps=true.");
      lock (policyGate) legacySettingsPuts++;
      return Results.Json(new { gatewayUrl = "https://203.0.113.10:34500" });
    });

    nodeApp.MapPut("/v1/controls/remote-compute", async (HttpContext ctx) =>
    {
      using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
      var en = doc.RootElement.GetProperty("enabled").GetBoolean();
      lock (policyGate) legacyRemoteComputePuts++;
      return Results.Json(new { allowRemoteCompute = en });
    });

    nodeApp.MapGet("/v1/network/status", () =>
    {
      lock (policyGate)
      {
        return Results.Json(new
        {
          enabled = ZeroTrustPolicy.ShouldRunHttpsListener(currentPolicy),
          listening = ZeroTrustPolicy.ShouldRunHttpsListener(currentPolicy),
          port = currentPolicy.Transport.Port ?? 34500,
          requireHttps = true,
          bindAddress = currentPolicy.Transport.BindAddress,
          gatewayUrl = "https://203.0.113.10:34500",
          remoteCompute = currentPolicy.Capabilities.AcceptCompute.Enabled,
          devices = Array.Empty<object>(),
        });
      }
    });

    await nodeApp.StartAsync();
    try
    {
      var endpoint = NodeEndpoint.ForUrl(new Uri(nodeApp.Urls.First()), "node-token");
      var backend = new SystemNetworkDevicesBackend(connectNode: _ => Task.FromResult<NodeEndpoint?>(endpoint));
      var service = new NetworkDevicesService(tempDir, backend, activeLibraryId: scopedLibraryId);

      // 1. Concurrent Study + Photos PATCH: inject a concurrent Study disable right after Photos reads GET (to detect
      //    scoped "photos:<libraryId>") and before Photos sends PATCH. Photos' strictly scoped PATCH must NEVER resend
      //    "study" (keeping study.enabled == false!) while disabling photos:<libraryId> cleanly with zero 409 conflicts!
      injectConcurrentStudyMutationOnGet = true;
      var (offOk, offErr) = await service.SetNetworkAccessAsync(false, 35500, null, requireHttps: true, allowEdits: false, CancellationToken.None);
      Assert(offOk && offErr is null, $"Scoped PATCH disable must succeed cleanly under concurrent Study mutation: {offErr}");
      Assert(putAttempts == 0 && patchBodies.Count == 1,
          $"Expected 1 PATCH and 0 PUT calls on primary path, got PATCH={patchBodies.Count}, PUT={putAttempts}.");

      var firstPatch = patchBodies[0];
      var patchedShares = (JsonObject)firstPatch["capabilities"]!["shareApps"]!;
      Assert(patchedShares.Count == 1 && patchedShares.ContainsKey($"photos:{scopedLibraryId}") && !patchedShares.ContainsKey("study"),
          $"Photos PATCH payload must contain ONLY 'photos:{scopedLibraryId}' and never sibling 'study'; got {patchedShares.ToJsonString()}");
      var patchedCaps = (JsonObject)firstPatch["capabilities"]!;
      Assert(patchedCaps.Count == 1,
          $"Photos SyncGatewayAsync PATCH capabilities must contain ONLY shareApps; got {patchedCaps.ToJsonString()}");
      Assert(!currentPolicy.Capabilities.ShareApps[$"photos:{scopedLibraryId}"].Enabled
          && currentPolicy.Capabilities.ShareApps[$"photos:{scopedLibraryId}"].ShareGeneration == 6,
          "Disabling scoped Photos share via PATCH must flip enabled=false and bump shareGeneration 5 -> 6.");
      Assert(!currentPolicy.Capabilities.ShareApps["study"].Enabled
          && currentPolicy.Capabilities.ShareApps["study"].ShareGeneration == 4,
          "Concurrent Study disable must NOT be overwritten by Photos PATCH.");
      Assert(currentPolicy.Capabilities.SendCompute.Enabled && currentPolicy.Transport.Port == 35500,
          "Unmentioned sendCompute must stay intact while requested transport port updates.");
      Assert(!string.IsNullOrWhiteSpace(committedComputerName) && committedComputerName != "Initial Studio",
          "SyncGatewayAsync PATCH must update computerName.");

      // Reverse direction: while Photos sharing is disabled (enabled == false), Study patches shareApps["study"] back ON;
      // disabled shareApps["photos:<libraryId>"].enabled MUST stay false!
      lock (policyGate)
      {
        var studyEnablePatch = new JsonObject
        {
          ["capabilities"] = new JsonObject
          {
            ["shareApps"] = new JsonObject
            {
              ["study"] = new JsonObject
              {
                ["enabled"] = true,
                ["app"] = "study",
                ["libraryId"] = null,
                ["allowEdits"] = true,
              },
            },
          },
        };
        currentPolicy = ZeroTrustPolicy.ApplyPatch(currentPolicy, studyEnablePatch, shareFloors, peerFloors);
      }
      Assert(!currentPolicy.Capabilities.ShareApps[$"photos:{scopedLibraryId}"].Enabled
          && currentPolicy.Capabilities.ShareApps["study"].Enabled,
          "Study PATCH must preserve disabled Photos shareApps entry (enabled == false).");

      // 2. SetRemoteComputeAsync atomic PATCH + expectedPolicyVersion TOCTOU guard on default allowlists:
      //    First verify concurrent allowedApps=["study"] mutation between GET (empty allowlists) and PATCH hits 409 on
      //    expectedPolicyVersion, retries GET, sees allowedApps is now non-empty, and preserves ["study"] while still
      //    defaulting empty allowedDataCategories to ["media_vision"]!
      injectConcurrentAcceptAppsMutationOnGet = true;
      var (rcToctouOk, rcToctouErr, rcToctouVal) = await service.SetAllowRemoteComputeAsync(true, CancellationToken.None);
      Assert(rcToctouOk && rcToctouErr is null && rcToctouVal && putAttempts == 0 && patchBodies.Count == 3,
          $"SetAllowRemoteComputeAsync(true) must retry PATCH on expectedPolicyVersion 409 without falling back to PUT (PATCH={patchBodies.Count}, PUT={putAttempts}, err={rcToctouErr}).");
      Assert(patchBodies[1].ContainsKey("expectedPolicyVersion")
          && currentPolicy.Capabilities.AcceptCompute.Enabled
          && currentPolicy.Capabilities.AcceptCompute.AllowedApps.Values.SequenceEqual(["study"])
          && currentPolicy.Capabilities.AcceptCompute.AllowedDataCategories.Values.SequenceEqual([DataCategories.MediaVision]),
          "Concurrent allowedApps=['study'] must not be clobbered by default ['photos'] when SetRemoteComputeAsync retries on 409.");

      // Reset acceptCompute to cold-start empty defaults and verify normal default scope population (["photos"] + ["media_vision"]).
      lock (policyGate)
      {
        currentPolicy = currentPolicy with
        {
          Capabilities = currentPolicy.Capabilities with
          {
            AcceptCompute = AcceptComputeCapability.Default(),
          },
        };
      }
      var (rcOnOk, rcOnErr, rcOnVal) = await service.SetAllowRemoteComputeAsync(true, CancellationToken.None);
      Assert(rcOnOk && rcOnErr is null && rcOnVal && putAttempts == 0,
          $"SetAllowRemoteComputeAsync(true) must use PATCH: {rcOnErr}");
      var rcOnPatch = patchBodies[^1];
      Assert(((JsonObject)rcOnPatch["capabilities"]!).Count == 1
          && rcOnPatch["capabilities"]!["acceptCompute"] is JsonObject,
          $"SetRemoteComputeAsync PATCH must mutate ONLY capabilities.acceptCompute; got {rcOnPatch.ToJsonString()}");
      Assert(currentPolicy.Capabilities.AcceptCompute.Enabled
          && currentPolicy.Capabilities.AcceptCompute.AllowedApps.Values.SequenceEqual(["photos"])
          && currentPolicy.Capabilities.AcceptCompute.AllowedDataCategories.Values.SequenceEqual([DataCategories.MediaVision]),
          "SetRemoteComputeAsync(true) must populate default photos + media_vision scopes when allowlists were empty.");
      Assert(!currentPolicy.Capabilities.ShareApps[$"photos:{scopedLibraryId}"].Enabled
          && currentPolicy.Capabilities.ShareApps["study"].Enabled,
          "SetRemoteComputeAsync PATCH must leave shareApps 100% untouched.");

      // Customize acceptCompute.allowedApps on Node to ["photos", "study"], disable via PATCH, then verify PATCH rejection (400/500):
      lock (policyGate)
      {
        currentPolicy = currentPolicy with
        {
          Capabilities = currentPolicy.Capabilities with
          {
            AcceptCompute = currentPolicy.Capabilities.AcceptCompute with
            {
              AllowedApps = ScopeAllowList.Of(["photos", "study"]),
            },
          },
        };
      }
      var (rcOffOk, rcOffErr, rcOffVal) = await service.SetAllowRemoteComputeAsync(false, CancellationToken.None);
      Assert(rcOffOk && rcOffErr is null && !rcOffVal,
          $"SetAllowRemoteComputeAsync(false) must use PATCH: {rcOffErr}");
      var rcOffAccept = (JsonObject)patchBodies[^1]["capabilities"]!["acceptCompute"]!;
      Assert(rcOffAccept.Count == 1 && (bool?)rcOffAccept["enabled"] == false,
          $"SetRemoteComputeAsync(false) PATCH must send ONLY enabled=false; got {rcOffAccept.ToJsonString()}");

      // 3. Negative PATCH rejection (400 / 500): MUST surface Node error, perform ZERO PUT fallbacks, and leave local state unchanged!
      foreach (var rejectStatus in new[] { StatusCodes.Status400BadRequest, StatusCodes.Status500InternalServerError })
      {
        patchForcedStatus = rejectStatus;
        putAttempts = 0;
        var (rejSyncOk, rejSyncErr) = await service.SetNetworkAccessAsync(true, 35500, null, requireHttps: true, allowEdits: true, CancellationToken.None);
        Assert(!rejSyncOk && putAttempts == 0 && !service.AllowNetworkAccess
            && rejSyncErr?.Contains($"Simulated PATCH rejection ({rejectStatus})", StringComparison.Ordinal) == true,
            $"PATCH {rejectStatus} on SyncGatewayAsync must fail closed with 0 PUT attempts and unchanged AllowNetworkAccess (err='{rejSyncErr}').");

        var (rejRcOk, rejRcErr, _) = await service.SetAllowRemoteComputeAsync(true, CancellationToken.None);
        Assert(!rejRcOk && putAttempts == 0
            && rejRcErr?.Contains($"Simulated PATCH rejection ({rejectStatus})", StringComparison.Ordinal) == true,
            $"PATCH {rejectStatus} on SetRemoteComputeAsync must fail closed with 0 PUT attempts (err='{rejRcErr}').");
      }
      patchForcedStatus = null;

      // 4. Fallback PUT /v1/network/policy with 409 Conflict retry across BOTH 404 NotFound and 405 MethodNotAllowed:
      foreach (var unsupportedStatus in new[] { StatusCodes.Status404NotFound, StatusCodes.Status405MethodNotAllowed })
      {
        patchForcedStatus = unsupportedStatus;
        lock (policyGate)
        {
          currentPolicy = currentPolicy with
          {
            Capabilities = currentPolicy.Capabilities with
            {
              ShareApps = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal)
              {
                ["study"] = new ShareAppEntry(true, "study", null, AllowEdits: true, ShareGeneration: 10),
                [$"photos:{scopedLibraryId}"] = new ShareAppEntry(false, "photos", scopedLibraryId, AllowEdits: false, ShareGeneration: 10),
              },
              AcceptCompute = new AcceptComputeCapability(
                  Enabled: false,
                  AllowedApps: ScopeAllowList.Of(["photos", "study"]),
                  AllowedDataCategories: ScopeAllowList.Of([DataCategories.MediaVision])),
            },
          };
        }

        putAttempts = 0;
        injectConcurrentStudyMutationOnGet = true; // Study flips true -> false between Photos' GET and first PUT!
        var (fbSyncOk, fbSyncErr) = await service.SetNetworkAccessAsync(true, 35500, null, requireHttps: true, allowEdits: true, CancellationToken.None);
        Assert(fbSyncOk && fbSyncErr is null && putAttempts == 2,
            $"Fallback PUT (PATCH={unsupportedStatus}) must retry cleanly after 409 Conflict (expected 2 PUT attempts, got {putAttempts}; err={fbSyncErr}).");
        Assert(currentPolicy.Capabilities.ShareApps[$"photos:{scopedLibraryId}"].Enabled
            && currentPolicy.Capabilities.ShareApps[$"photos:{scopedLibraryId}"].AllowEdits
            && !currentPolicy.Capabilities.ShareApps["study"].Enabled,
            $"409 retry on SyncGatewayAsync fallback PUT (PATCH={unsupportedStatus}) must preserve concurrent Study disable.");

        // Reset Study to enabled=true and acceptCompute to enabled=false (with custom ["photos", "study"] allowlist),
        // then inject concurrent Study disable on GET so SetRemoteComputeAsync(true) fallback PUT must truly transition
        // acceptCompute false -> true while preserving BOTH custom ["photos", "study"] AND concurrent Study disable!
        lock (policyGate)
        {
          var resetShares = new Dictionary<string, ShareAppEntry>(currentPolicy.Capabilities.ShareApps, StringComparer.Ordinal)
          {
            ["study"] = new ShareAppEntry(true, "study", null, AllowEdits: true, ShareGeneration: 12),
          };
          currentPolicy = currentPolicy with
          {
            Capabilities = currentPolicy.Capabilities with { ShareApps = resetShares },
          };
        }
        putAttempts = 0;
        injectConcurrentStudyMutationOnGet = true;
        var (fbRcOk, fbRcErr, fbRcVal) = await service.SetAllowRemoteComputeAsync(true, CancellationToken.None);
        Assert(fbRcOk && fbRcErr is null && fbRcVal && putAttempts == 2,
            $"SetRemoteComputeAsync fallback PUT (PATCH={unsupportedStatus}) must retry cleanly after 409 Conflict (expected 2 PUT attempts, got {putAttempts}; err={fbRcErr}).");
        Assert(currentPolicy.Capabilities.AcceptCompute.Enabled
            && currentPolicy.Capabilities.AcceptCompute.AllowedApps.Values.SequenceEqual(["photos", "study"])
            && !currentPolicy.Capabilities.ShareApps["study"].Enabled,
            $"SetRemoteComputeAsync 409 retry (PATCH={unsupportedStatus}) must transition acceptCompute to enabled, keep custom allowlist, and retain concurrent Study disable.");
      }

      // Exhausted 409 retries (3 consecutive 409 responses: initial + 2 retries) must fail cleanly without infinite loop.
      patchForcedStatus = StatusCodes.Status405MethodNotAllowed;
      putAttempts = 0;
      forceAllPutsConflict = true;
      var (exhaustOk, exhaustErr) = await service.SetNetworkAccessAsync(false, 35500, null, requireHttps: true, allowEdits: false, CancellationToken.None);
      Assert(!exhaustOk && putAttempts == 3 && exhaustErr?.Contains("Stale policyVersion", StringComparison.Ordinal) == true,
          $"Exhausted 409 retries must stop after 3 PUT attempts and surface Node error (attempts={putAttempts}, err='{exhaustErr}').");
      forceAllPutsConflict = false;

      // 5. Legacy Node without /v1/network/policy at all (both PATCH and GET return 404 or 405) falls through to
      //    PUT /v1/network/settings and PUT /v1/controls/remote-compute cleanly!
      foreach (var legacyStatus in new[] { StatusCodes.Status404NotFound, StatusCodes.Status405MethodNotAllowed })
      {
        patchForcedStatus = legacyStatus;
        getForcedStatus = legacyStatus;
        putAttempts = 0;
        var prevSettingsPuts = legacySettingsPuts;
        var prevRcPuts = legacyRemoteComputePuts;

        var (legSyncOk, legSyncErr) = await service.SetNetworkAccessAsync(true, 35500, null, requireHttps: true, allowEdits: false, CancellationToken.None);
        Assert(legSyncOk && legSyncErr is null && putAttempts == 0 && legacySettingsPuts == prevSettingsPuts + 1,
            $"Legacy fallback ({legacyStatus}) must call PUT /v1/network/settings (err={legSyncErr}).");

        var (legRcOk, legRcErr, legRcVal) = await service.SetAllowRemoteComputeAsync(false, CancellationToken.None);
        Assert(legRcOk && legRcErr is null && !legRcVal && putAttempts == 0 && legacyRemoteComputePuts == prevRcPuts + 1,
            $"Legacy fallback ({legacyStatus}) must call PUT /v1/controls/remote-compute (err={legRcErr}).");
      }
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

      AboutCatalog.RecordRolledBackVersion(tempDir, "0.9.9-bad", "migration_failed", "/tmp/rollback.log", fromVersion: "0.9.8");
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
      Assert(saved["rolledBackVersions"]?["0.9.9-bad"] is JsonObject rbEntry
          && (string?)rbEntry["fromVersion"] == "0.9.8"
          && (string?)rbEntry["reason"] == "migration_failed"
          && !string.IsNullOrWhiteSpace((string?)rbEntry["rolledBackAt"]),
          $"Rolled-back version must persist fromVersion + reason + rolledBackAt for cross-runtime round-trip; got {saved["rolledBackVersions"]?.ToJsonString()}.");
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
