using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Client;
using Minnex.Node.Runtime;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static class InferenceEnginesAndNodeControlTests
{
  public static async Task RunAsync()
  {
    await InferenceEnginesLifecycleApiKeyNonEchoAndValidationAsync();
    await BoundedResponseReaderRejectsOversizedNodePayloadsAsync();
    await RemoteNodePackSyncTrayAndDashboardWith080FallbackAsync();
    await PairedViewerCannotAccessInferenceOrNodeControlRoutesAsync();
    Console.WriteLine("InferenceEnginesAndNodeControlTests passed.");
  }

  private static async Task InferenceEnginesLifecycleApiKeyNonEchoAndValidationAsync()
  {
    const string secretKey = "sk-top-secret-never-echo-987654";
    const string utf8Label = "Kjøkken Server · ÆØÅ 日本語";

    var storedBackends = new List<JsonObject>();
    var receivedApiKeys = new List<string?>();
    var currentRoutes = new JsonObject
    {
      ["default"] = new JsonObject { ["kind"] = "auto" },
      ["functions"] = new JsonObject(),
    };

    var nodeBuilder = WebApplication.CreateBuilder();
    nodeBuilder.Logging.ClearProviders();
    nodeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    var nodeApp = nodeBuilder.Build();

    nodeApp.MapGet("/v1/backends", () =>
    {
      var arr = new JsonArray(storedBackends.Select(b => b.DeepClone()).ToArray());
      return Results.Text(new JsonObject { ["items"] = arr }.ToJsonString(), "application/json; charset=utf-8");
    });

    nodeApp.MapPost("/v1/backends/discover", () => Results.Json(new
    {
      items = new object[]
      {
        new
        {
          url = "http://127.0.0.1:11434/v1",
          type = "openai",
          models = new object[]
          {
            new { id = "gemma3:27b", capabilities = new[] { "chat", "vision" } },
          },
        },
        new
        {
          url = "http://127.0.0.1:1234/v1",
          type = "openai",
          models = new object[]
          {
            new { id = "qwen2.5-vl-7b", capabilities = new[] { "chat", "vision" } },
          },
        },
      },
    }));

    nodeApp.MapPost("/v1/backends", async (HttpContext ctx) =>
    {
      var body = (await JsonNode.ParseAsync(ctx.Request.Body)) as JsonObject
          ?? throw new InvalidOperationException("Expected JSON object.");
      var type = (string?)body["type"];
      if (type != "openai")
      {
        return Results.Json(new { error = new { code = "invalid_input", message = "type must be openai", field = "type" } }, statusCode: 400);
      }

      var url = (string?)body["url"] ?? string.Empty;
      if (storedBackends.Any(b => string.Equals((string?)b["url"], url, StringComparison.OrdinalIgnoreCase)))
      {
        return Results.Json(new { error = new { code = "backend_exists", message = "That inference server is already added.", field = "url" } }, statusCode: 409);
      }

      var key = (string?)body["apiKey"];
      receivedApiKeys.Add(key);
      var id = $"b-{storedBackends.Count + 1}";
      var created = new JsonObject
      {
        ["id"] = id,
        ["type"] = "openai",
        ["url"] = url,
        ["label"] = (string?)body["label"] ?? "Server",
        ["local"] = true,
        ["state"] = "connected",
        ["models"] = new JsonArray(
            new JsonObject
            {
              ["id"] = "gemma3:27b",
              ["capabilities"] = new JsonArray("chat", "vision"),
            }),
        ["concurrency"] = body["concurrency"]?.GetValue<long>() ?? 2L,
        ["concurrencyFrom"] = body["concurrency"] is not null ? "user" : "default",
        ["hasKey"] = !string.IsNullOrEmpty(key),
        ["lastProbeAt"] = "2026-12-18T09:00:00Z",
        // Deliberately inject a raw apiKey property into the mock upstream payload to verify sidecar type-level stripping!
        ["apiKey"] = key,
      };
      storedBackends.Add(created);
      return Results.Text(created.ToJsonString(), "application/json; charset=utf-8", statusCode: 201);
    });

    nodeApp.MapDelete("/v1/backends/{id}", (string id) =>
    {
      var removed = storedBackends.RemoveAll(b => (string?)b["id"] == id);
      return removed > 0
          ? Results.NoContent()
          : Results.Json(new { error = new { code = "not_found", message = "Backend not found." } }, statusCode: 404);
    });

    nodeApp.MapGet("/v1/functions", () =>
    {
      var fnRoute = currentRoutes["functions"]?[NodeInferenceEngineManager.DefaultVlmFunctionId]?.DeepClone()
          ?? new JsonObject { ["kind"] = "auto" };
      var payload = new JsonObject
      {
        ["items"] = new JsonArray(new JsonObject
        {
          ["id"] = NodeInferenceEngineManager.DefaultVlmFunctionId,
          ["app"] = "photos",
          ["capabilities"] = new JsonArray("food.recognize"),
          ["lane"] = "background",
          ["runsIn"] = "node",
          ["route"] = fnRoute,
          ["state"] = "ready",
        }),
      };
      return Results.Text(payload.ToJsonString(), "application/json; charset=utf-8");
    });

    nodeApp.MapGet("/v1/routes", () => Results.Text(currentRoutes.ToJsonString(), "application/json; charset=utf-8"));

    nodeApp.MapPut("/v1/routes", async (HttpContext ctx) =>
    {
      var body = (await JsonNode.ParseAsync(ctx.Request.Body)) as JsonObject
          ?? throw new InvalidOperationException("Expected routes JSON object.");
      var defKind = (string?)body["default"]?["kind"];
      if (defKind is not ("auto" or "url"))
      {
        return Results.Json(new { error = new { code = "invalid_input", message = "kind must be auto or url" } }, statusCode: 400);
      }

      if (body["functions"] is JsonObject fns)
      {
        foreach (var (_, routeNode) in fns)
        {
          var rKind = (string?)routeNode?["kind"];
          if (rKind is not ("auto" or "url"))
          {
            return Results.Json(new { error = new { code = "invalid_input", message = "kind must be auto or url" } }, statusCode: 400);
          }
        }
      }

      currentRoutes = (JsonObject)body.DeepClone();
      return Results.Text(currentRoutes.ToJsonString(), "application/json; charset=utf-8");
    });

    await nodeApp.StartAsync();

    var sidecarBuilder = WebApplication.CreateBuilder();
    sidecarBuilder.Logging.ClearProviders();
    sidecarBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    var sidecarApp = sidecarBuilder.Build();
    var nodeEndpoint = NodeEndpoint.ForUrl(new Uri(nodeApp.Urls.First()), "node-token");
    var manager = new NodeInferenceEngineManager(_ => Task.FromResult<NodeEndpoint?>(nodeEndpoint));
    sidecarApp.MapInferenceEngineEndpoints(manager);
    await sidecarApp.StartAsync();

    try
    {
      using var http = new HttpClient { BaseAddress = new Uri(sidecarApp.Urls.First()) };

      // 1. Discover local servers.
      using (var discResp = await http.PostAsJsonAsync("/api/app/setup/backends/discover", new { }))
      {
        Assert(discResp.StatusCode == HttpStatusCode.OK, $"Expected 200 from discover, got {discResp.StatusCode}.");
        var discJson = JsonNode.Parse(await discResp.Content.ReadAsStringAsync())!;
        var items = discJson["items"]!.AsArray();
        Assert(items.Count == 2, $"Expected 2 discovered servers, got {items.Count}.");
        Assert((string?)items[0]!["suggestedLabel"] == "Ollama" && items[0]!["alreadyAdded"]!.GetValue<bool>() == false,
            "Port 11434 should suggest label 'Ollama' and report alreadyAdded=false.");
        Assert((string?)items[1]!["suggestedLabel"] == "LM Studio",
            "Port 1234 should suggest label 'LM Studio'.");
      }

      // 2. Negative URL, credential-in-URL, query-string, type, concurrency, and malformed JSON cases.
      foreach (var badUrl in new[]
      {
        "",
        "not-a-url",
        "ftp://127.0.0.1:11434/v1",
        "file:///etc/passwd",
        "http://admin:hunter2@127.0.0.1:11434/v1",
        "http://127.0.0.1:11434/v1?api_key=leak",
        "http://127.0.0.1:11434/v1#frag",
      })
      {
        using var badResp = await http.PostAsJsonAsync("/api/app/setup/backends", new { url = badUrl });
        var badBody = JsonNode.Parse(await badResp.Content.ReadAsStringAsync())!;
        Assert(badResp.StatusCode == HttpStatusCode.BadRequest
            && (string?)badBody["error"]?["code"] == "invalid_backend_url"
            && (string?)badBody["error"]?["field"] == "url",
            $"Expected 400 invalid_backend_url on '{badUrl}', got {badResp.StatusCode}: {badBody}");
      }

      using (var badTypeResp = await http.PostAsJsonAsync("/api/app/setup/backends", new { url = "http://127.0.0.1:11434/v1", type = "ollama" }))
      {
        var badTypeBody = JsonNode.Parse(await badTypeResp.Content.ReadAsStringAsync())!;
        Assert(badTypeResp.StatusCode == HttpStatusCode.BadRequest && (string?)badTypeBody["error"]?["code"] == "invalid_backend_type",
            "Non-openai backend type must return 400 invalid_backend_type.");
      }

      using (var badConcResp = await http.PostAsJsonAsync("/api/app/setup/backends", new { url = "http://127.0.0.1:11434/v1", concurrency = 0 }))
      {
        var badConcBody = JsonNode.Parse(await badConcResp.Content.ReadAsStringAsync())!;
        Assert(badConcResp.StatusCode == HttpStatusCode.BadRequest && (string?)badConcBody["error"]?["code"] == "invalid_concurrency",
            "Zero concurrency must return 400 invalid_concurrency.");
      }

      using (var malformedReq = new HttpRequestMessage(HttpMethod.Post, "/api/app/setup/backends")
      {
        Content = new StringContent("{not-json", Encoding.UTF8, "application/json"),
      })
      using (var malformedResp = await http.SendAsync(malformedReq))
      {
        var malformedBody = JsonNode.Parse(await malformedResp.Content.ReadAsStringAsync())!;
        Assert(malformedResp.StatusCode == HttpStatusCode.BadRequest && (string?)malformedBody["error"]?["code"] == "invalid_json",
            "Malformed JSON on POST /api/app/setup/backends must return 400 invalid_json.");
      }

      // 3. Add backend with UTF-8 label + API key; verify key reaches Node and is NEVER echoed in any sidecar endpoint!
      string createdId;
      using (var addResp = await http.PostAsJsonAsync("/api/app/setup/backends", new
      {
        url = "http://127.0.0.1:11434/v1/",
        label = utf8Label,
        apiKey = secretKey,
        concurrency = 4,
      }))
      {
        var addRaw = await addResp.Content.ReadAsStringAsync();
        Assert(addResp.StatusCode == HttpStatusCode.Created, $"Expected 201 Created, got {addResp.StatusCode}: {addRaw}");
        Assert(receivedApiKeys.Count == 1 && receivedApiKeys[0] == secretKey, "API key must be forwarded to Minnex.Node.");
        Assert(!addRaw.Contains(secretKey, StringComparison.Ordinal) && !addRaw.Contains("\"apiKey\"", StringComparison.OrdinalIgnoreCase),
            "POST /api/app/setup/backends response must never echo apiKey.");
        var addJson = JsonNode.Parse(addRaw)!;
        createdId = (string)addJson["backend"]!["id"]!;
        Assert((string?)addJson["backend"]?["label"] == utf8Label, "UTF-8 server label must round-trip without corruption.");
        Assert(addJson["backend"]!["hasKey"]!.GetValue<bool>(), "hasKey must be true when an API key was saved.");
      }

      foreach (var readPath in new[] { "/api/app/setup/backends", "/api/app/setup/functions", "/api/app/setup/routes" })
      {
        var raw = await http.GetStringAsync(readPath);
        Assert(!raw.Contains(secretKey, StringComparison.Ordinal) && !raw.Contains("\"apiKey\"", StringComparison.OrdinalIgnoreCase),
            $"GET {readPath} must never expose stored API keys.");
      }

      // Discover now marks http://127.0.0.1:11434/v1 as alreadyAdded=true.
      using (var discAfter = await http.PostAsJsonAsync("/api/app/setup/backends/discover", new { }))
      {
        var discJson = JsonNode.Parse(await discAfter.Content.ReadAsStringAsync())!;
        Assert(discJson["items"]![0]!["alreadyAdded"]!.GetValue<bool>(),
            "Configured URL must be flagged alreadyAdded=true on subsequent discover calls.");
      }

      // 4. Route photos.food-reading to the configured backend + model, plus negative route validation.
      using (var badRouteResp = await http.PutAsJsonAsync("/api/app/setup/routes", new
      {
        functionId = "photos.food-reading",
        route = new { kind = "backend", backend = createdId, model = "gemma3:27b" },
      }))
      {
        Assert(badRouteResp.StatusCode == HttpStatusCode.BadRequest, "Unsupported route kind 'backend' must be rejected with 400.");
      }

      using (var missingBackendRouteResp = await http.PutAsJsonAsync("/api/app/setup/routes", new
      {
        functionId = "photos.food-reading",
        route = new { kind = "url", backend = "b-missing", model = "gemma3:27b" },
      }))
      {
        Assert(missingBackendRouteResp.StatusCode == HttpStatusCode.NotFound, "Routing to an unknown backend ID must return 404.");
      }

      using (var routeResp = await http.PutAsJsonAsync("/api/app/setup/routes", new
      {
        functionId = "photos.food-reading",
        route = new { kind = "url", backend = createdId, model = "gemma3:27b" },
      }))
      {
        var routeRaw = await routeResp.Content.ReadAsStringAsync();
        Assert(routeResp.StatusCode == HttpStatusCode.OK, $"Expected 200 on PUT /api/app/setup/routes, got {routeResp.StatusCode}: {routeRaw}");
        var routeJson = JsonNode.Parse(routeRaw)!;
        var fnRoute = routeJson["routes"]!["functions"]!["photos.food-reading"]!;
        Assert((string?)fnRoute["kind"] == "url" && (string?)fnRoute["backend"] == createdId && (string?)fnRoute["model"] == "gemma3:27b",
            "Function route should point to configured backend and model.");
      }

      // 5. Removing the backend automatically resets the route pointing at it back to automatic.
      using (var delResp = await http.DeleteAsync($"/api/app/setup/backends/{Uri.EscapeDataString(createdId)}"))
      {
        var delRaw = await delResp.Content.ReadAsStringAsync();
        Assert(delResp.StatusCode == HttpStatusCode.OK, $"Expected 200 on DELETE backend, got {delResp.StatusCode}: {delRaw}");
        var delJson = JsonNode.Parse(delRaw)!;
        Assert(delJson["backends"]!["items"]!.AsArray().Count == 0, "Backend list must be empty after removal.");
        Assert(delJson["backends"]!["routes"]!["functions"]!["photos.food-reading"] is null,
            "Dangling function route must be cleared automatically when its backend is removed.");
      }

      // 6. Offline Minnex.Node returns structured reachable=false on GET and 503 on mutations.
      var offlineManager = new NodeInferenceEngineManager(_ => Task.FromResult<NodeEndpoint?>(null), "Minnex Node is stopped.");
      var offlineSnap = await offlineManager.GetSnapshotAsync(CancellationToken.None);
      Assert(!offlineSnap.Reachable && offlineSnap.Items.Count == 0, "Offline GET snapshot must return Reachable=false without throwing.");
      var (offlineAddStatus, _) = await offlineManager.AddBackendAsync(new AddInferenceBackendInput("http://127.0.0.1:11434/v1"), CancellationToken.None);
      Assert(offlineAddStatus == StatusCodes.Status503ServiceUnavailable, "Offline AddBackendAsync must return 503.");
    }
    finally
    {
      await sidecarApp.StopAsync();
      await sidecarApp.DisposeAsync();
      await nodeApp.StopAsync();
      await nodeApp.DisposeAsync();
    }
  }

  private static async Task BoundedResponseReaderRejectsOversizedNodePayloadsAsync()
  {
    var nodeBuilder = WebApplication.CreateBuilder();
    nodeBuilder.Logging.ClearProviders();
    nodeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    var nodeApp = nodeBuilder.Build();
    nodeApp.MapPost("/v1/backends/discover", () =>
    {
      var huge = new string('x', 4096);
      return Results.Text($"{{\"items\":[{{\"url\":\"http://127.0.0.1:11434/v1\",\"type\":\"openai\",\"pad\":\"{huge}\",\"models\":[]}}]}}", "application/json");
    });
    await nodeApp.StartAsync();
    try
    {
      var ep = NodeEndpoint.ForUrl(new Uri(nodeApp.Urls.First()), "tok");
      var manager = new NodeInferenceEngineManager(_ => Task.FromResult<NodeEndpoint?>(ep), maxResponseBytes: 512);
      var (status, _) = await manager.DiscoverAsync(CancellationToken.None);
      Assert(status == StatusCodes.Status502BadGateway, $"Oversized Node payload must fail closed with 502, got {status}.");
    }
    finally
    {
      await nodeApp.StopAsync();
      await nodeApp.DisposeAsync();
    }
  }

  private static async Task RemoteNodePackSyncTrayAndDashboardWith080FallbackAsync()
  {
    var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-node-ctrl-{Guid.NewGuid():N}");
    var nodeStateDir = Path.Combine(tempDir, "node-state");
    var servicesDir = Path.Combine(tempDir, "services");
    var fakeNodeDir = Path.Combine(servicesDir, "node");
    Directory.CreateDirectory(nodeStateDir);
    Directory.CreateDirectory(fakeNodeDir);
    var fakeExeName = OperatingSystem.IsWindows() ? "minnex-node.exe" : "minnex-node";
    await File.WriteAllTextAsync(Path.Combine(fakeNodeDir, fakeExeName), "stub");
    var serviceManifest = new JsonObject
    {
      ["format"] = "minnex.service/1",
      ["app"] = "node",
      ["version"] = "0.8.0",
      ["command"] = fakeExeName,
    };
    await File.WriteAllTextAsync(Path.Combine(fakeNodeDir, "service.json"), serviceManifest.ToJsonString());

    // Verify ResolveEnabledVisionPacks includes vision packs with SHA-256 pins and excludes offline-maps packs.
    var setupState = new SetupPersistedState
    {
      Completed = true,
      SelectedFeatures = [SetupFeatureCatalog.VisualSearch, SetupFeatureCatalog.OfflineMaps, SetupFeatureCatalog.TextOcr],
      SelectedRegions = ["norway"],
    };
    var resolvedPins = NodeRemoteControl.ResolveEnabledVisionPacks(setupState, modelRegistry: null, databasePath: null);
    Assert(resolvedPins.Any(p => p.Id == "siglip2-base-patch16-224" && p.Sha256.Length == 64), "Vision packs must carry 64-hex SHA-256 pins.");
    Assert(resolvedPins.Any(p => p.Id == "pp-ocrv6-small-det"), "Selected OCR packs must be included.");
    Assert(!resolvedPins.Any(p => p.Id.StartsWith("map-", StringComparison.Ordinal) || p.Id.StartsWith("places-", StringComparison.Ordinal)),
        "Offline map and geodata packs must never be pushed to remote compute Nodes.");
    Assert(!resolvedPins.Any(p => p.Id == "image-tag-labels"),
        "Host-only tag vocabulary data pack must not be pushed to remote compute Nodes.");

    // Spin up two mock remote compute peers + one local Minnex.Node:
    // - peerModern supports /node/v1/packs and /node/v1/packs/ensure
    // - peerLegacy080 returns 404 on /node/v1/packs and /node/v1/packs/ensure
    var modernInstalled = false;
    string? modernAuthHeader = null;
    JsonObject? modernEnsureBody = null;
    var modernEnsureMode = "installed";

    var peerModernBuilder = WebApplication.CreateBuilder();
    peerModernBuilder.Logging.ClearProviders();
    peerModernBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    var peerModern = peerModernBuilder.Build();
    peerModern.MapGet("/node/v1/packs", () =>
    {
      var items = modernInstalled
          ? resolvedPins.Select(p => (object)new { id = p.Id, state = "installed" }).ToArray()
          : new object[] { new { id = "siglip2-base-patch16-224", state = "installed" } };
      return Results.Json(new { items });
    });
    peerModern.MapPost("/node/v1/packs/ensure", async (HttpContext ctx) =>
    {
      modernAuthHeader = ctx.Request.Headers.Authorization.ToString();
      modernEnsureBody = (await JsonNode.ParseAsync(ctx.Request.Body)) as JsonObject;
      // The peer contract is exactly { packIds: [...] }: unknown members and a missing packIds are rejected.
      if (modernEnsureBody is null
          || modernEnsureBody.Count != 1
          || modernEnsureBody["packIds"] is not JsonArray)
      {
        return Results.Json(new { error = new { code = "invalid_input", message = "Body must be exactly { packIds: [...] }." } }, statusCode: 400);
      }

      if (modernEnsureMode == "needs_acceptance")
      {
        return Results.Json(new { items = resolvedPins.Select(p => (object)new { id = p.Id, state = "needs_acceptance" }).ToArray() });
      }

      if (modernEnsureMode == "empty")
      {
        return Results.Json(new { items = Array.Empty<object>() });
      }

      if (modernEnsureMode == "partial")
      {
        return Results.Json(new
        {
          items = resolvedPins.Select((p, index) => (object)new { id = p.Id, state = index == 0 ? "installed" : "failed" }).ToArray(),
        });
      }

      modernInstalled = true;
      var items = resolvedPins.Select(p => (object)new { id = p.Id, state = "installed" }).ToArray();
      return Results.Json(new { items });
    });
    await peerModern.StartAsync();

    var peerLegacyBuilder = WebApplication.CreateBuilder();
    peerLegacyBuilder.Logging.ClearProviders();
    peerLegacyBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    var peerLegacy = peerLegacyBuilder.Build();
    peerLegacy.MapGet("/health", () => Results.Json(new { status = "ok" }));
    await peerLegacy.StartAsync();

    var traySupportedOnLocalNode = false;
    var localTrayEnabled = false;
    var cliSupportsOpen = false;

    var localNodeBuilder = WebApplication.CreateBuilder();
    localNodeBuilder.Logging.ClearProviders();
    localNodeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    var localNode = localNodeBuilder.Build();
    localNode.MapGet("/v1/pool", () => Results.Json(new
    {
      queueItems = 12,
      nodes = new object[]
      {
        new { id = "local", isLocal = true, computerName = "Studio Host", ipAddress = "203.0.113.10", enabled = true, online = true, state = "idle", photosPerSec = 0.0 },
        new { id = "peer-modern", isLocal = false, computerName = "Modern GPU Node", ipAddress = "203.0.113.21", enabled = true, online = true, state = "idle", photosPerSec = 0.0 },
        new { id = "peer-080", isLocal = false, computerName = "Legacy 0.8.0 Node", ipAddress = "203.0.113.22", enabled = true, online = true, state = "idle", photosPerSec = 0.0 },
      },
    }));
    localNode.MapGet("/v1/backends", () => Results.Json(new { items = Array.Empty<object>() }));
    localNode.MapGet("/v1/status", () => Results.Json(new { connectedApps = new[] { "Minnex Photos" } }));
    localNode.MapPost("/v1/pool/nodes", async (HttpContext ctx) =>
    {
      var body = (await JsonNode.ParseAsync(ctx.Request.Body))!;
      var name = (string)body["computerName"]!;
      var id = name.Contains("0.8.0", StringComparison.Ordinal) ? "peer-080" : "peer-modern";
      return Results.Json(new { id, computerName = name, ipAddress = (string?)body["address"], enabled = true }, statusCode: 201);
    });
    localNode.MapMethods("/v1/tray", [HttpMethods.Get, HttpMethods.Put], async (HttpContext ctx) =>
    {
      if (!traySupportedOnLocalNode)
      {
        return Results.NotFound(new { error = new { code = "not_found", message = "Not found" } });
      }

      if (HttpMethods.IsPut(ctx.Request.Method))
      {
        var body = (await JsonNode.ParseAsync(ctx.Request.Body))!;
        localTrayEnabled = body["enabled"]!.GetValue<bool>();
      }

      return Results.Json(new { supported = true, enabled = localTrayEnabled });
    });
    await localNode.StartAsync();

    // Write compute-pool.json with bearer credentials pointing to our two loopback mock peers.
    var computePoolJson = new JsonObject
    {
      ["peers"] = new JsonArray(
          new JsonObject
          {
            ["id"] = "peer-modern",
            ["baseUrl"] = peerModern.Urls.First(),
            ["bearerToken"] = "secret-pool-bearer-1",
          },
          new JsonObject
          {
            ["id"] = "peer-080",
            ["baseUrl"] = peerLegacy.Urls.First(),
            ["bearerToken"] = "secret-pool-bearer-2",
          }),
    };
    await File.WriteAllTextAsync(Path.Combine(nodeStateDir, "compute-pool.json"), computePoolJson.ToJsonString());

    var sidecarBuilder = WebApplication.CreateBuilder();
    sidecarBuilder.Logging.ClearProviders();
    sidecarBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    var sidecarApp = sidecarBuilder.Build();
    var localEndpoint = NodeEndpoint.ForUrl(new Uri(localNode.Urls.First()), "local-tok");
    var backend = new SystemNetworkDevicesBackend(
        connectNode: _ => Task.FromResult<NodeEndpoint?>(localEndpoint),
        enabledVisionPacks: _ => Task.FromResult<IReadOnlyList<PoolModelPin>>(resolvedPins),
        nodeStateDirectory: nodeStateDir,
        appsDirectory: Path.Combine(tempDir, "apps"),
        servicesDirectory: servicesDir,
        runOpenCli: (_, _) => Task.FromResult(
            cliSupportsOpen
                ? (0, "http://127.0.0.1:43120/\n", string.Empty)
                : (1, string.Empty, "Unknown argument: open")));
    var networkService = new NetworkDevicesService(Path.Combine(tempDir, "photos-state"), backend);
    await networkService.PairRemoteNodeAsync("Modern GPU Node", "203.0.113.21:34500", "ABCD2345", "RTX 4090", "24 GB", CancellationToken.None);
    await networkService.PairRemoteNodeAsync("Legacy 0.8.0 Node", "203.0.113.22:34500", "EFGH6789", "RTX 3080", "10 GB", CancellationToken.None);
    sidecarApp.MapNetworkDevicesEndpoints(networkService);
    await sidecarApp.StartAsync();

    try
    {
      using var http = new HttpClient { BaseAddress = new Uri(sidecarApp.Urls.First()) };

      // 1. Initial GET /api/app/network/status reports missing packs on modern peer, unsupported on 0.8.0 peer, and unsupported tray on 0.8.0 local Node.
      var status1 = JsonNode.Parse(await http.GetStringAsync("/api/app/network/status"))!;
      var pool1 = status1["computePool"]!;
      Assert(pool1["tray"]!["supported"]!.GetValue<bool>() == false, "0.8.0 local Node must report tray.supported = false.");
      var nodes1 = pool1["nodes"]!.AsArray().OfType<JsonObject>().ToList();
      var modernNode1 = nodes1.First(n => (string?)n["id"] == "peer-modern");
      var legacyNode1 = nodes1.First(n => (string?)n["id"] == "peer-080");
      Assert((string?)modernNode1["packSync"]?["state"] == "missing", $"Modern peer should report missing packs initially; got {modernNode1["packSync"]}.");
      Assert((string?)legacyNode1["packSync"]?["state"] == "unsupported"
          && !string.IsNullOrWhiteSpace((string?)legacyNode1["packSync"]?["hint"]),
          $"Legacy 0.8.0 peer should report packSync.state='unsupported' with actionable hint; got {legacyNode1["packSync"]}.");

      // 2. Negative 0.8.0 mutation cases: sync-packs, tray, and dashboard return HTTP 501 Not Implemented (never 200 false success!).
      using (var legacySyncResp = await http.PostAsJsonAsync("/api/app/network/nodes/peer-080/sync-packs", new { }))
      {
        var legacySyncBody = JsonNode.Parse(await legacySyncResp.Content.ReadAsStringAsync())!;
        Assert(legacySyncResp.StatusCode == HttpStatusCode.NotImplemented
            && (string?)legacySyncBody["error"]?["code"] == "peer_pack_sync_unsupported"
            && !string.IsNullOrWhiteSpace((string?)legacySyncBody["error"]?["hint"]),
            $"0.8.0 peer sync-packs must return 501 with hint; got {legacySyncResp.StatusCode}: {legacySyncBody}");
      }

      using (var legacyTrayResp = await http.PostAsJsonAsync("/api/app/network/compute/tray", new { enabled = true }))
      {
        var legacyTrayBody = JsonNode.Parse(await legacyTrayResp.Content.ReadAsStringAsync())!;
        Assert(legacyTrayResp.StatusCode == HttpStatusCode.NotImplemented
            && (string?)legacyTrayBody["error"]?["code"] == "tray_toggle_unsupported",
            $"0.8.0 tray toggle must return 501 tray_toggle_unsupported; got {legacyTrayResp.StatusCode}: {legacyTrayBody}");
      }

      using (var legacyDashResp = await http.PostAsJsonAsync("/api/app/network/compute/dashboard", new { }))
      {
        var legacyDashBody = JsonNode.Parse(await legacyDashResp.Content.ReadAsStringAsync())!;
        Assert(legacyDashResp.StatusCode == HttpStatusCode.NotImplemented
            && (string?)legacyDashBody["error"]?["code"] == "dashboard_unsupported",
            $"0.8.0 dashboard open must return 501 dashboard_unsupported; got {legacyDashResp.StatusCode}: {legacyDashBody}");
      }

      // 3. Invalid sync-packs targets: this-computer -> 400, unknown node -> 404.
      using (var selfSyncResp = await http.PostAsJsonAsync("/api/app/network/nodes/this-computer/sync-packs", new { }))
      {
        Assert(selfSyncResp.StatusCode == HttpStatusCode.BadRequest, "Syncing packs on this-computer must return 400.");
      }

      using (var missingSyncResp = await http.PostAsJsonAsync("/api/app/network/nodes/node-unknown/sync-packs", new { }))
      {
        Assert(missingSyncResp.StatusCode == HttpStatusCode.NotFound, "Syncing packs on unknown node must return 404.");
      }

      // 4. Positive sync-packs on updated peer + tray toggle and dashboard open on updated local Node.
      using (var modernSyncResp = await http.PostAsJsonAsync("/api/app/network/nodes/peer-modern/sync-packs", new { }))
      {
        var modernSyncRaw = await modernSyncResp.Content.ReadAsStringAsync();
        Assert(modernSyncResp.StatusCode == HttpStatusCode.OK, $"Modern peer sync-packs must return 200, got {modernSyncResp.StatusCode}: {modernSyncRaw}");
        Assert(modernAuthHeader == "Bearer secret-pool-bearer-1", "SyncPeerPacksAsync must authenticate with compute-pool.json bearer token.");
        Assert(modernEnsureBody?["packIds"]?.AsArray().Count == resolvedPins.Count, "SyncPeerPacksAsync must send every active pack id as packIds.");
        var modernSyncJson = JsonNode.Parse(modernSyncRaw)!;
        var refreshedModern = modernSyncJson["status"]!["computePool"]!["nodes"]!.AsArray().OfType<JsonObject>().First(n => (string?)n["id"] == "peer-modern");
        Assert((string?)refreshedModern["packSync"]?["state"] == "synced", "Refreshed status after sync-packs must report state='synced'.");
      }

      // A peer answer that is not a clean install is never reported as a finished sync.
      foreach (var (mode, expectedState) in new[] { ("needs_acceptance", "failed"), ("empty", "failed"), ("partial", "partial") })
      {
        modernEnsureMode = mode;
        using var badSyncResp = await http.PostAsJsonAsync("/api/app/network/nodes/peer-modern/sync-packs", new { });
        var badSyncRaw = await badSyncResp.Content.ReadAsStringAsync();
        Assert(badSyncResp.StatusCode == HttpStatusCode.BadGateway, $"Peer answer '{mode}' must fail with 502, got {badSyncResp.StatusCode}: {badSyncRaw}");
        var badSyncJson = JsonNode.Parse(badSyncRaw)!;
        Assert((string?)badSyncJson["syncState"] == expectedState, $"Peer answer '{mode}' must report syncState '{expectedState}'; got {badSyncRaw}.");
        Assert(badSyncJson["error"]?["message"] is not null, $"Peer answer '{mode}' must carry an error message; got {badSyncRaw}.");
      }

      modernEnsureMode = "installed";

      traySupportedOnLocalNode = true;
      cliSupportsOpen = true;

      using (var trayResp = await http.PostAsJsonAsync("/api/app/network/compute/tray", new { enabled = true }))
      {
        var trayBody = JsonNode.Parse(await trayResp.Content.ReadAsStringAsync())!;
        Assert(trayResp.StatusCode == HttpStatusCode.OK && localTrayEnabled && trayBody["status"]!["computePool"]!["tray"]!["enabled"]!.GetValue<bool>(),
            "Updated Node /v1/tray toggle must succeed and update status.");
      }

      using (var dashResp = await http.PostAsJsonAsync("/api/app/network/compute/dashboard", new { }))
      {
        var dashBody = JsonNode.Parse(await dashResp.Content.ReadAsStringAsync())!;
        Assert(dashResp.StatusCode == HttpStatusCode.OK && (string?)dashBody["dashboardUrl"] == "http://127.0.0.1:43120/",
            "Updated Node minnex-node open must return 200 with dashboardUrl.");
      }
    }
    finally
    {
      await sidecarApp.StopAsync();
      await sidecarApp.DisposeAsync();
      await localNode.StopAsync();
      await localNode.DisposeAsync();
      await peerModern.StopAsync();
      await peerModern.DisposeAsync();
      await peerLegacy.StopAsync();
      await peerLegacy.DisposeAsync();
      try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
  }

  private static async Task PairedViewerCannotAccessInferenceOrNodeControlRoutesAsync()
  {
    var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-guard-296-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    var networkService = new NetworkDevicesService(
        tempDir,
        new SystemNetworkDevicesBackend(connectNode: _ => Task.FromResult<NodeEndpoint?>(null)));

    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var app = builder.Build();
    var launch = EngineLaunch.Unpublished();
    app.UseGatewayPathBase();
    app.UseRouting();
    app.UseRequestGuard(launch, () => true, isPairedDeviceToken: null, allowEdits: () => true, activeLibraryId: null);
    app.MapInferenceEngineEndpoints(new NodeInferenceEngineManager(_ => Task.FromResult<NodeEndpoint?>(null)));
    app.MapNetworkDevicesEndpoints(networkService);
    await app.StartAsync();

    try
    {
      var baseUri = new Uri(app.Urls.First());
      var hostHeader = baseUri.Authority;
      var origin = $"https://{hostHeader}";
      using var http = new HttpClient { BaseAddress = baseUri };

      foreach (var (method, path, hasBody) in new (HttpMethod, string, bool)[]
      {
        (HttpMethod.Get, "/photos/api/app/setup/backends", false),
        (HttpMethod.Post, "/photos/api/app/setup/backends/discover", true),
        (HttpMethod.Post, "/photos/api/app/setup/backends", true),
        (HttpMethod.Put, "/photos/api/app/setup/routes", true),
        (HttpMethod.Post, "/photos/api/app/network/nodes/peer-1/sync-packs", true),
        (HttpMethod.Post, "/photos/api/app/network/compute/tray", true),
        (HttpMethod.Post, "/photos/api/app/network/compute/dashboard", true),
      })
      {
        using var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", launch.Token);
        req.Headers.Add("X-Forwarded-Prefix", "/photos");
        req.Headers.Add("X-Forwarded-Proto", "https");
        req.Headers.Add("X-Forwarded-Host", hostHeader);
        req.Headers.Add("X-Minnex-Gateway-Device", "dev_0000000000000002");
        req.Headers.Add("X-Minnex-Gateway-Grant-Mode", "edit");
        req.Headers.Add("Origin", origin);
        if (hasBody)
        {
          req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        using var resp = await http.SendAsync(req);
        var body = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && (string?)body["error"]?["code"] == "device_scope_forbidden",
            $"Gateway remote viewer must receive 403 device_scope_forbidden on {method} {path}, got {resp.StatusCode}: {body}");
      }
    }
    finally
    {
      await app.StopAsync();
      await app.DisposeAsync();
      try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
  }

  private static void Assert(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException($"InferenceEnginesAndNodeControlTests assertion failed: {message}");
    }
  }
}
