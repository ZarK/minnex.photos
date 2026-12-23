using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Minnex.Node.Client;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Tjalve.Minnex.Storage;

/// <summary>Peer TLS pinning, peer addresses, Node controls, inference route safety, pool peer sync, and the clean default library reset.</summary>
internal static class NodeControlSafetyTests
{
  public static async Task RunAsync()
  {
    PinnedPeersAlwaysVerifyTheCertificatePin();
    await PinnedHttpsPeerConnectsOnlyWithTheMatchingPinAsync();
    PeerAddressesResolveBareAndBracketedIpv6();
    await OutputDrainIsBoundedAfterTheProcessExitsAsync();
    EnsureResponseReportsUnreportedPacksInBothShapes();
    await TrayPostFallbackReadsItsOwnErrorBodyAsync();
    BackendIdsRejectPathTraversal();
    await RouteAlsoTargetsAreValidatedAndRemovalStripsThemAsync();
    NonBooleanPoolFieldsDoNotThrow();
    await SyncPacksFallsBackToComputePoolPeersAndReadsNeverStartNodeAsync();
    await RemoteComputeDisabledReturnsClearHintInsteadOfAuthErrorAsync();
    ALocationsFileNamingTheDefaultFolderStartsFreshWhenItIsDeleted();
    Console.WriteLine("NodeControlSafetyTests passed.");
  }

  private static void PinnedPeersAlwaysVerifyTheCertificatePin()
  {
    using var rsa = RSA.Create(2048);
    var request = new CertificateRequest("CN=minnex-peer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    var pinHex = Convert.ToHexString(SHA256.HashData(cert.RawData));

    var pin = NodeRemoteControl.TryParseCertPin(pinHex);
    Assert(pin is not null, "A 64-hex SHA-256 pin must parse.");
    Assert(NodeRemoteControl.TryParseCertPin(pinHex.ToLowerInvariant()) is not null, "Lowercase pins must parse.");
    Assert(NodeRemoteControl.CertificateMatchesPin(cert, pin!), "The pinned certificate must match its pin.");
    // The callback must not dispose the SslStream-owned certificate.
    Assert(cert.RawData.Length > 0 && cert.Subject.Contains("minnex-peer", StringComparison.Ordinal), "The certificate must remain usable after pin verification.");

    var wrong = (byte[])pin!.Clone();
    wrong[0] ^= 0xFF;
    Assert(!NodeRemoteControl.CertificateMatchesPin(cert, wrong), "A CA-trusted or any other certificate with a different hash must be rejected.");
    Assert(!NodeRemoteControl.CertificateMatchesPin(null, pin!), "A missing certificate must be rejected.");

    foreach (var invalid in new[] { "zz", pinHex[..63], pinHex + "0", new string('g', 64), " " })
    {
      Assert(NodeRemoteControl.TryParseCertPin(invalid) is null, $"Invalid pin '{invalid}' must fail closed (null).");
    }
  }

  private static async Task PinnedHttpsPeerConnectsOnlyWithTheMatchingPinAsync()
  {
    using var rsa = RSA.Create(2048);
    var request = new CertificateRequest("CN=minnex-peer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    using var cert = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    var pinHex = Convert.ToHexStringLower(SHA256.HashData(cert.RawData));

    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(cert)));
    var peer = builder.Build();
    peer.MapGet("/node/v1/packs", () => Results.Text("{\"items\":[{\"id\":\"pack-x\",\"state\":\"installed\"}]}", "application/json"));
    await peer.StartAsync();
    var root = Path.Combine(Path.GetTempPath(), $"minnex-pin-{Guid.NewGuid():N}");
    Directory.CreateDirectory(root);
    try
    {
      var baseUrl = peer.Urls.First();
      var pins = new[] { new PoolModelPin("pack-x", "sha256:0") };
      var record = new PersistedComputeNode { Id = "tls-peer", ComputerName = "TLS peer", IpAddress = "127.0.0.1" };
      async Task<string> ProbeWithPinAsync(string pin)
      {
        await File.WriteAllTextAsync(Path.Combine(root, "compute-pool.json"), new JsonObject
        {
          ["peers"] = new JsonArray(new JsonObject { ["id"] = "tls-peer", ["baseUrl"] = baseUrl, ["tlsCertSha256"] = pin }),
        }.ToJsonString());
        var summary = await NodeRemoteControl.ProbePeerPacksAsync(record, peerOnline: true, pins, root);
        return summary.State;
      }

      var matching = await ProbeWithPinAsync(pinHex);
      Assert(matching == "synced", $"The matching pin must connect to the HTTPS peer; got {matching}.");
      var wrongPin = pinHex[..^1] + (pinHex[^1] == '0' ? '1' : '0');
      var mismatched = await ProbeWithPinAsync(wrongPin);
      Assert(mismatched == "unknown", $"A different pin must refuse the HTTPS peer; got {mismatched}.");
      var invalid = await ProbeWithPinAsync("not-a-sha256-pin");
      Assert(invalid == "unknown", $"An invalid pin must fail closed; got {invalid}.");
    }
    finally
    {
      await peer.StopAsync();
      await peer.DisposeAsync();
      try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
  }

  private static void PeerAddressesResolveBareAndBracketedIpv6()
  {
    var cases = new (string Input, string? Expected)[]
    {
      ("::1", "https://[::1]:34500"),
      ("2001:db8::1", "https://[2001:db8::1]:34500"),
      ("[::1]", "https://[::1]:34500"),
      ("[::1]:34501", "https://[::1]:34501"),
      ("203.0.113.20", "https://203.0.113.20:34500"),
      ("gpu-box.example:4000", "https://gpu-box.example:4000"),
      ("gpu-box", "https://gpu-box:34500"),
      ("[::1", null),
      ("[::1]x", null),
      ("not:an:ipv6:zz", null),
    };
    foreach (var (input, expected) in cases)
    {
      var actual = NodeRemoteControl.BuildDefaultPeerUrl(input);
      Assert(actual == expected, $"BuildDefaultPeerUrl('{input}') expected '{expected}', got '{actual}'.");
    }

    var bare = NodeRemoteControl.TryResolvePeerConnection(new PersistedComputeNode { Id = "p", ComputerName = "p", IpAddress = "::1" }, null);
    Assert(bare is not null && bare.BaseUri.Host == "[::1]" && bare.BaseUri.Port == 34500, $"Bare IPv6 must resolve to [::1]:34500; got {bare?.BaseUri}.");
    var bracketed = NodeRemoteControl.TryResolvePeerConnection(new PersistedComputeNode { Id = "p", ComputerName = "p", IpAddress = "[::1]:34501" }, null);
    Assert(bracketed is not null && bracketed.BaseUri.Port == 34501, $"Bracketed IPv6 with port must keep its port; got {bracketed?.BaseUri}.");
  }

  private static async Task OutputDrainIsBoundedAfterTheProcessExitsAsync()
  {
    // A launched browser that inherits the pipes keeps them open forever.
    var neverCompletes = new TaskCompletionSource<string>().Task;
    var started = DateTime.UtcNow;
    var (stdout, stderr) = await NodeRemoteControl.DrainProcessOutputsAsync(neverCompletes, new TaskCompletionSource<string>().Task, TimeSpan.FromMilliseconds(400));
    var elapsed = DateTime.UtcNow - started;
    Assert(stdout == string.Empty && stderr == string.Empty, "A drain that times out returns empty output instead of failing.");
    // Two sequential 400 ms waits would take at least 800 ms.
    Assert(elapsed < TimeSpan.FromMilliseconds(750), $"Both outputs share one grace period; took {elapsed}.");
    Assert(NodeRemoteControl.ProcessOutputDrainGrace <= TimeSpan.FromSeconds(1), "The drain grace period must be short.");

    var (done, partial) = await NodeRemoteControl.DrainProcessOutputsAsync(Task.FromResult("http://127.0.0.1:43120/"), neverCompletes, TimeSpan.FromMilliseconds(250));
    Assert(done == "http://127.0.0.1:43120/" && partial == string.Empty, "Completed output is kept when the other stream stays open.");

    var (faulted, ok) = await NodeRemoteControl.DrainProcessOutputsAsync(Task.FromException<string>(new IOException("pipe broke")), Task.FromResult("err"), TimeSpan.FromMilliseconds(250));
    Assert(faulted == string.Empty && ok == "err", "A failed read must not throw after the process exited.");
  }

  private static void EnsureResponseReportsUnreportedPacksInBothShapes()
  {
    var required = new[] { "pack-a", "pack-b" };
    var listShape = NodeRemoteControl.ParseEnsureResponse("GPU", required, new JsonObject
    {
      ["items"] = new JsonArray(new JsonObject { ["id"] = "pack-a", ["state"] = "installed" }),
    });
    Assert(!listShape.Ok && listShape.SyncState == "partial", $"items shape must count unreported pack-b as failed; got {listShape.SyncState}.");

    var legacyShape = NodeRemoteControl.ParseEnsureResponse("GPU", required, new JsonObject
    {
      ["installedPacks"] = new JsonArray("pack-a"),
    });
    Assert(!legacyShape.Ok && legacyShape.SyncState == "partial" && legacyShape.Message.Contains("pack-b", StringComparison.Ordinal),
        $"installedPacks shape must also count unreported pack-b as failed; got {legacyShape.SyncState}: {legacyShape.Message}.");

    var complete = NodeRemoteControl.ParseEnsureResponse("GPU", required, new JsonObject
    {
      ["installedPacks"] = new JsonArray("pack-a"),
      ["startedPacks"] = new JsonArray("pack-b"),
    });
    Assert(complete.Ok && complete.SyncState == "installing", $"A response that reports every pack must succeed; got {complete.SyncState}.");
  }

  private static async Task TrayPostFallbackReadsItsOwnErrorBodyAsync()
  {
    var postStatus = 500;
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var node = builder.Build();
    node.MapPut("/v1/tray", () => Results.StatusCode(405));
    node.MapPost("/v1/tray", () => postStatus == 500
        ? Results.Json(new { error = new { code = "tray_failed", message = "The tray icon could not be shown." } }, statusCode: 500)
        : Results.StatusCode(postStatus));
    await node.StartAsync();
    try
    {
      var endpoint = NodeEndpoint.ForUrl(new Uri(node.Urls.First()), "tok");
      var failed = await NodeRemoteControl.SetTrayEnabledAsync(endpoint, true);
      Assert(failed.StatusCode == StatusCodes.Status502BadGateway && failed.ReasonCode == "tray_update_failed"
          && failed.Message.Contains("could not be shown", StringComparison.Ordinal),
          $"405 -> POST 500 must report the POST error body; got {failed.StatusCode} {failed.ReasonCode}: {failed.Message}");

      postStatus = 404;
      var unsupported = await NodeRemoteControl.SetTrayEnabledAsync(endpoint, true);
      Assert(unsupported.StatusCode == StatusCodes.Status501NotImplemented && unsupported.ReasonCode == "tray_toggle_unsupported",
          $"405 -> POST 404 must report unsupported; got {unsupported.StatusCode} {unsupported.ReasonCode}.");
    }
    finally
    {
      await node.StopAsync();
      await node.DisposeAsync();
    }
  }

  private static void BackendIdsRejectPathTraversal()
  {
    foreach (var bad in new[] { ".", "..", "a/b", "a\\b", "..\\x", "", " ", "a b", "a\nb", new string('a', 121) })
    {
      Assert(!NodeInferenceEngineManager.IsSafeBackendId(bad), $"Backend id '{bad}' must be rejected.");
    }

    foreach (var good in new[] { "b-1", "ollama", "lmstudio_2", "vllm.example", "host:1234" })
    {
      Assert(NodeInferenceEngineManager.IsSafeBackendId(good), $"Backend id '{good}' must be accepted.");
    }
  }

  private static async Task RouteAlsoTargetsAreValidatedAndRemovalStripsThemAsync()
  {
    var backends = new List<string> { "b-1", "b-2" };
    var routes = new JsonObject
    {
      ["default"] = new JsonObject { ["kind"] = "auto" },
      ["functions"] = new JsonObject(),
    };
    var routesGetStatus = 200;
    var routesPutStatus = 200;
    var deleteCalls = 0;
    JsonObject? lastPut = null;

    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var node = builder.Build();
    node.MapGet("/v1/backends", () => Results.Text(new JsonObject
    {
      ["items"] = new JsonArray(backends.Select(id => (JsonNode)new JsonObject
      {
        ["id"] = id,
        ["type"] = "openai",
        ["url"] = $"http://127.0.0.1:1/{id}",
        ["label"] = id,
        ["local"] = true,
        ["state"] = "connected",
        ["models"] = new JsonArray(new JsonObject { ["id"] = "m", ["capabilities"] = new JsonArray("chat") }),
        ["concurrency"] = 2L,
        ["concurrencyFrom"] = "default",
        ["hasKey"] = false,
      }).ToArray()),
    }.ToJsonString(), "application/json"));
    node.MapGet("/v1/functions", () => Results.Text("{\"items\":[]}", "application/json"));
    node.MapGet("/v1/routes", () => routesGetStatus == 200
        ? Results.Text(routes.ToJsonString(), "application/json")
        : Results.Json(new { error = new { code = "broken", message = "routes unavailable" } }, statusCode: routesGetStatus));
    node.MapPut("/v1/routes", async (HttpContext ctx) =>
    {
      var body = (JsonObject)(await JsonNode.ParseAsync(ctx.Request.Body))!;
      lastPut = body;
      if (routesPutStatus != 200)
      {
        return Results.Json(new { error = new { code = "rejected", message = "routes rejected" } }, statusCode: routesPutStatus);
      }

      routes = (JsonObject)body.DeepClone();
      return Results.Text(routes.ToJsonString(), "application/json");
    });
    node.MapDelete("/v1/backends/{id}", (string id) =>
    {
      deleteCalls++;
      return backends.Remove(id) ? Results.NoContent() : Results.StatusCode(404);
    });
    await node.StartAsync();
    try
    {
      var endpoint = NodeEndpoint.ForUrl(new Uri(node.Urls.First()), "tok");
      var manager = new NodeInferenceEngineManager(_ => Task.FromResult<NodeEndpoint?>(endpoint));

      InferenceRouteInput Route(params InferenceRouteTarget[] also) => new("url", "b-1", "m", null, also);
      var (nullStatus, _) = await manager.UpdateRoutesAsync(new UpdateInferenceRoutesInput(Default: Route(new InferenceRouteTarget[] { null! })), CancellationToken.None);
      Assert(nullStatus == StatusCodes.Status400BadRequest, $"also: [null] must return 400, not 500; got {nullStatus}.");
      var (unknownStatus, _) = await manager.UpdateRoutesAsync(new UpdateInferenceRoutesInput(Default: Route(new InferenceRouteTarget("b-404", "m"))), CancellationToken.None);
      Assert(unknownStatus == StatusCodes.Status404NotFound, $"also with an unknown backend must return 404; got {unknownStatus}.");
      var (modelStatus, _) = await manager.UpdateRoutesAsync(new UpdateInferenceRoutesInput(Default: Route(new InferenceRouteTarget("b-2", " "))), CancellationToken.None);
      Assert(modelStatus == StatusCodes.Status400BadRequest, $"also with an empty model must return 400; got {modelStatus}.");
      foreach (var badLimit in new long[] { 0, 257 })
      {
        var (concStatus, _) = await manager.UpdateRoutesAsync(new UpdateInferenceRoutesInput(Default: Route(new InferenceRouteTarget("b-2", "m", badLimit))), CancellationToken.None);
        Assert(concStatus == StatusCodes.Status400BadRequest, $"also concurrency {badLimit} must return 400; got {concStatus}.");
      }

      Assert(lastPut is null, "Rejected routes must never reach Minnex Node.");
      var (okStatus, _) = await manager.UpdateRoutesAsync(new UpdateInferenceRoutesInput(Default: Route(new InferenceRouteTarget(" b-2 ", " m ", 4))), CancellationToken.None);
      Assert(okStatus == StatusCodes.Status200OK, $"A valid also target must be accepted; got {okStatus}.");
      var sentAlso = lastPut?["default"]?["also"]?.AsArray();
      Assert(sentAlso is { Count: 1 } && (string?)sentAlso[0]!["backend"] == "b-2" && (string?)sentAlso[0]!["model"] == "m",
          $"also targets must be sanitized before reaching Node; got {lastPut?["default"]}.");

      // Path traversal never reaches DELETE.
      var (dotStatus, _) = await manager.RemoveBackendAsync("..", CancellationToken.None);
      Assert(dotStatus == StatusCodes.Status400BadRequest && deleteCalls == 0, $"Removing '..' must return 400 without DELETE; got {dotStatus}.");

      // GET /v1/routes failure stops the removal.
      routesGetStatus = 500;
      var (getFail, _) = await manager.RemoveBackendAsync("b-2", CancellationToken.None);
      Assert(getFail != StatusCodes.Status200OK && deleteCalls == 0, $"A failed GET /v1/routes must stop the removal; got {getFail}, deletes={deleteCalls}.");
      routesGetStatus = 200;

      // PUT /v1/routes failure stops the removal.
      routesPutStatus = 500;
      var (putFail, _) = await manager.RemoveBackendAsync("b-2", CancellationToken.None);
      Assert(putFail != StatusCodes.Status200OK && deleteCalls == 0, $"A failed PUT /v1/routes must stop the removal; got {putFail}, deletes={deleteCalls}.");
      routesPutStatus = 200;

      // Removal strips the backend from Default.Also.
      var (removed, _) = await manager.RemoveBackendAsync("b-2", CancellationToken.None);
      Assert(removed == StatusCodes.Status200OK && deleteCalls == 1, $"Removing b-2 must succeed; got {removed}.");
      Assert((string?)routes["default"]?["backend"] == "b-1" && routes["default"]?["also"] is null,
          $"Default route must keep b-1 and drop b-2 from also; got {routes["default"]}.");
    }
    finally
    {
      await node.StopAsync();
      await node.DisposeAsync();
    }
  }

  private static void NonBooleanPoolFieldsDoNotThrow()
  {
    Assert(SystemNetworkDevicesBackend.TryReadBool(JsonValue.Create(true)) == true, "true reads as true.");
    Assert(SystemNetworkDevicesBackend.TryReadBool(JsonValue.Create(false)) == false, "false reads as false.");
    Assert(SystemNetworkDevicesBackend.TryReadBool(JsonValue.Create("yes")) is null, "A string is not a boolean.");
    Assert(SystemNetworkDevicesBackend.TryReadBool(JsonValue.Create(1)) is null, "A number is not a boolean.");
    Assert(SystemNetworkDevicesBackend.TryReadBool(new JsonObject()) is null, "An object is not a boolean.");
    Assert(SystemNetworkDevicesBackend.TryReadBool(null) is null, "Missing is null.");
  }

  private static async Task SyncPacksFallsBackToComputePoolPeersAndReadsNeverStartNodeAsync()
  {
    var root = Path.Combine(Path.GetTempPath(), $"minnex-pool-peer-{Guid.NewGuid():N}");
    var nodeState = Path.Combine(root, "node-state");
    Directory.CreateDirectory(nodeState);
    var ensureHits = 0;
    string? ensureAuth = null;
    var peerBuilder = WebApplication.CreateBuilder();
    peerBuilder.Logging.ClearProviders();
    peerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    var peerApp = peerBuilder.Build();
    peerApp.MapPost("/node/v1/packs/ensure", (HttpContext ctx) =>
    {
      Interlocked.Increment(ref ensureHits);
      ensureAuth = ctx.Request.Headers.Authorization.ToString();
      return Results.Text("{\"installedPacks\":[\"pack-x\"]}", "application/json");
    });
    await peerApp.StartAsync();
    try
    {
      await File.WriteAllTextAsync(Path.Combine(nodeState, "compute-pool.json"), new JsonObject
      {
        ["peers"] = new JsonArray(new JsonObject
        {
          ["id"] = "pool-only-peer",
          ["computerName"] = "Pool GPU",
          ["baseUrl"] = peerApp.Urls.First(),
          ["bearerToken"] = "pool-bearer",
          ["enabled"] = "not-a-bool",
        }),
      }.ToJsonString());

      var connectCalls = 0;
      var probeCalls = 0;
      var visionCalls = 0;
      var backend = new SystemNetworkDevicesBackend(
          connectNode: _ =>
          {
            Interlocked.Increment(ref connectCalls);
            return Task.FromResult<NodeEndpoint?>(null);
          },
          enabledVisionPacks: _ =>
          {
            Interlocked.Increment(ref visionCalls);
            return Task.FromResult<IReadOnlyList<PoolModelPin>>(new[] { new PoolModelPin("pack-x", "sha256:0") });
          },
          nodeStateDirectory: nodeState,
          probeNode: _ =>
          {
            Interlocked.Increment(ref probeCalls);
            return Task.FromResult<NodeEndpoint?>(null);
          });

      var resolved = await backend.ResolvePoolPeerAsync("pool-only-peer", CancellationToken.None);
      Assert(resolved is { ComputerName: "Pool GPU", Enabled: true }, $"Peers in compute-pool.json must resolve; got {resolved?.ComputerName}.");

      var service = new NetworkDevicesService(Path.Combine(root, "photos-state"), backend);
      var outcome = await service.SyncRemoteNodePacksAsync("pool-only-peer", CancellationToken.None);
      Assert(outcome.Ok && outcome.SyncState == "synced" && ensureHits == 1 && ensureAuth == "Bearer pool-bearer",
          $"A compute-pool peer not in network-devices.json must sync through its pool credentials; got {outcome.StatusCode} {outcome.ReasonCode}, hits={ensureHits}, auth={ensureAuth}.");
      var missing = await service.SyncRemoteNodePacksAsync("nowhere", CancellationToken.None);
      Assert(missing.StatusCode == StatusCodes.Status404NotFound, $"Unknown peers still return 404; got {missing.StatusCode}.");

      connectCalls = 0;
      await backend.ReadComputePoolAsync(Array.Empty<PersistedComputeNode>(), true, false, "This PC", "127.0.0.1", CancellationToken.None);
      Assert(connectCalls == 0 && probeCalls > 0, $"Reading the compute pool must use the non-starting probe; connect={connectCalls}, probe={probeCalls}.");
      Assert(visionCalls > 0, "Enabled vision packs are read asynchronously.");
    }
    finally
    {
      await peerApp.StopAsync();
      await peerApp.DisposeAsync();
      try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
  }

  private static async Task RemoteComputeDisabledReturnsClearHintInsteadOfAuthErrorAsync()
  {
    var mode = "remote_disabled";
    var peerBuilder = WebApplication.CreateBuilder();
    peerBuilder.Logging.ClearProviders();
    peerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
    var peerApp = peerBuilder.Build();
    IResult Reply() => mode switch
    {
      "remote_disabled" => Results.Json(new { error = new { code = "remote_compute_disabled", message = "Remote AI jobs are disabled here." } }, statusCode: 403),
      "auth_failed" => Results.Json(new { error = new { code = "unauthorized", message = "Invalid bearer token." } }, statusCode: 401),
      _ => Results.Json(new { error = new { code = "forbidden_policy", message = "Blocked by policy." } }, statusCode: 403),
    };
    peerApp.MapGet("/node/v1/packs", Reply);
    peerApp.MapPost("/node/v1/packs/ensure", Reply);
    await peerApp.StartAsync();
    try
    {
      var peer = new PersistedComputeNode
      {
        Id = "peer-rc",
        ComputerName = "Studio GPU",
        IpAddress = peerApp.Urls.First(),
        Enabled = true,
      };
      var required = new[] { new PoolModelPin("siglip2-base-patch16-224", "sha256:0") };

      // 1. HTTP 403 remote_compute_disabled must report remote_disabled with actionable hint, NEVER credential rejection.
      var probed = await NodeRemoteControl.ProbePeerPacksAsync(peer, peerOnline: true, required, nodeStateDirectory: null);
      Assert(probed.State == "remote_disabled" && probed.Hint?.Contains("Accept AI jobs from my other computers", StringComparison.Ordinal) == true && probed.Hint.Contains("Compute Pool", StringComparison.Ordinal),
          $"ProbePeerPacksAsync on 403 remote_compute_disabled must return remote_disabled; got {probed.State}: {probed.Hint}.");

      var synced = await NodeRemoteControl.SyncPeerPacksAsync(peer, required, nodeStateDirectory: null);
      Assert(!synced.Ok
          && synced.ReasonCode == "remote_compute_disabled"
          && synced.SyncState == "remote_disabled"
          && synced.Message.Contains("AI compute sharing is turned off on Studio GPU", StringComparison.Ordinal)
          && !synced.Message.Contains("credential", StringComparison.OrdinalIgnoreCase)
          && synced.Hint?.Contains("Accept AI jobs from my other computers", StringComparison.Ordinal) == true
          && synced.Hint.Contains("Compute Pool", StringComparison.Ordinal),
          $"SyncPeerPacksAsync on 403 remote_compute_disabled must report remote_compute_disabled; got {synced.ReasonCode}/{synced.SyncState}: {synced.Message} ({synced.Hint}).");

      // 2. HTTP 401 must still report peer_auth_failed with credential rejection message.
      mode = "auth_failed";
      var unauth = await NodeRemoteControl.SyncPeerPacksAsync(peer, required, nodeStateDirectory: null);
      Assert(!unauth.Ok
          && unauth.ReasonCode == "peer_auth_failed"
          && unauth.Message.Contains("rejected the compute pool credential", StringComparison.Ordinal),
          $"SyncPeerPacksAsync on 401 must still report peer_auth_failed; got {unauth.ReasonCode}: {unauth.Message}.");
    }
    finally
    {
      await peerApp.StopAsync();
      await peerApp.DisposeAsync();
    }
  }

  private static void ALocationsFileNamingTheDefaultFolderStartsFreshWhenItIsDeleted()
  {
    var home = Path.Combine(Path.GetTempPath(), $"minnex-loc-default-{Guid.NewGuid():N}");
    try
    {
      var env = new Dictionary<string, string?>
      {
        ["LOCALAPPDATA"] = Path.Combine(home, "local"),
        ["XDG_CONFIG_HOME"] = Path.Combine(home, "config"),
      };
      var defaultData = Path.Combine(home, "Minnex", "Photos");
      var locPath = MinnexStorage.LocationsFilePath(MinnexStorage.CurrentPlatform, env, home);
      LocationsFile.SetAppLocations(locPath, LibraryLocation.AppId, data: defaultData);
      var input = new MinnexPathsInput
      {
        App = LibraryLocation.AppId,
        Platform = MinnexStorage.CurrentPlatform,
        Env = env,
        Home = home,
        Locations = LocationsFile.Read(locPath),
      };
      var folders = LibraryLocation.Resolve(input).Folders!;
      Assert(folders.Source == DataSource.Default, $"locations.json naming ~/Minnex/Photos is the default folder; got {folders.Source}.");
      LibraryLocation.Prepare(folders);
      Assert(Directory.Exists(defaultData), "A deleted default ~/Minnex/Photos is recreated as a fresh library.");

      var custom = Path.Combine(home, "ExternalDrive", "Photos");
      LocationsFile.SetAppLocations(locPath, LibraryLocation.AppId, data: custom);
      var customFolders = LibraryLocation.Resolve(new MinnexPathsInput
      {
        App = LibraryLocation.AppId,
        Platform = MinnexStorage.CurrentPlatform,
        Env = env,
        Home = home,
        Locations = LocationsFile.Read(locPath),
      }).Folders!;
      Assert(customFolders.Source == DataSource.Locations, "A custom folder keeps its Locations source.");
      var threw = false;
      try
      {
        LibraryLocation.Prepare(customFolders);
      }
      catch (DataFolderException ex) when (ex.Code == "missing")
      {
        threw = true;
      }

      Assert(threw && !Directory.Exists(custom), "A missing custom/external folder still stops the engine without making an empty folder.");
    }
    finally
    {
      try { Directory.Delete(home, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
  }

  private static void Assert(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
