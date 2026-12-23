using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Surfaces;

/// <summary>
/// Ephemeral pinned loopback TLS HTTP/2 (<c>h2</c>) listener alongside the plain loopback HTTP listener:
/// verifies ALPN HTTP/2 negotiation, strict scheme-aware <see cref="RequestGuard"/> origin checks,
/// strict <c>minnex.app/1</c> app-record conformance, companion <c>.tls</c> file + <c>MINNEX_READY</c> handshake,
/// and HTTP/1.1 CLI/API compatibility.
/// </summary>
internal static class LoopbackHttp2Tests
{
  private static readonly HashSet<string> AllowedRunningKeys = new(StringComparer.Ordinal)
  {
    "pid",
    "startedAt",
    "url",
    "tokenFile",
    "socket",
  };

  public static async Task RunAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.AddItem("h2-1", "2024/05/a.jpg", "2024-05-01T12:00:00");
    var apps = Directory.CreateTempSubdirectory("minnex-h2-apps-").FullName;
    var state = new Dictionary<string, string>
    {
      ["MINNEX_TEST_REQUEST_GUARD"] = "1",
      ["MINNEX_APPS_DIR"] = apps,
    };

    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot, environment: state);
    var httpBase = sidecar.Http.BaseAddress!;
    var record = await WaitForRecordAsync(apps);
    var running = record.Running ?? throw new InvalidOperationException("App record is missing running info.");
    var tokenFile = running.TokenFile!;
    var token = (await File.ReadAllTextAsync(tokenFile)).Trim();

    try
    {
      // 1. Verify <apps>/photos.json conforms strictly to minnex.app/1 (no extra keys on running).
      Require(running.Url == httpBase.GetLeftPart(UriPartial.Authority),
          $"App record url must keep the loopback HTTP endpoint {httpBase.GetLeftPart(UriPartial.Authority)}; got {running.Url}.");
      var rawRecord = JsonNode.Parse(await File.ReadAllTextAsync(AppRecord.PathOf("photos", apps)))!.AsObject();
      var rawRunning = rawRecord["running"]!.AsObject();
      var extraKeys = rawRunning.Select(kv => kv.Key).Where(key => !AllowedRunningKeys.Contains(key)).ToArray();
      Require(extraKeys.Length == 0,
          $"AppRecord running object must stay strictly within minnex.app/1 keys; found unexpected keys: {string.Join(", ", extraKeys)}.");

      // 2. Verify companion ${tokenFile}.tls, MINNEX_READY, and ReadyLineOfRunningEngine carry tlsUrl + certSha256.
      var tlsFile = EngineLaunch.TlsEndpointFileOf(tokenFile);
      Require(File.Exists(tlsFile), $"Companion TLS endpoint file must exist at {tlsFile}.");
      var tlsFileJson = JsonNode.Parse(await File.ReadAllTextAsync(tlsFile))!.AsObject();
      var tlsUrl = tlsFileJson["tlsUrl"]?.GetValue<string>();
      var certSha256 = tlsFileJson["certSha256"]?.GetValue<string>();
      Require(tlsFileJson["pid"]?.GetValue<int>() == running.Pid, "Companion .tls file pid must match running.pid.");
      Require(!string.IsNullOrWhiteSpace(tlsUrl) && tlsUrl.StartsWith("https://127.0.0.1:", StringComparison.Ordinal),
          $"Companion .tls file must publish loopback https://127.0.0.1:<port> tlsUrl; got {tlsUrl}.");
      Require(!string.IsNullOrWhiteSpace(certSha256) && certSha256.Length == 64,
          $"Companion .tls file must publish 64-hex certSha256; got {certSha256}.");

      var readyLine = sidecar.Output
          .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
          .FirstOrDefault(line => line.StartsWith("MINNEX_READY ", StringComparison.Ordinal));
      Require(readyLine is not null, $"Engine output must include MINNEX_READY line:\n{sidecar.Output}");
      var readyJson = JsonNode.Parse(readyLine!["MINNEX_READY ".Length..])!.AsObject();
      Require(readyJson["url"]?.GetValue<string>() == running.Url, "MINNEX_READY url matches AppRecord.");
      Require(readyJson["tlsUrl"]?.GetValue<string>() == tlsUrl, "MINNEX_READY tlsUrl matches companion .tls file.");
      Require(readyJson["certSha256"]?.GetValue<string>() == certSha256, "MINNEX_READY certSha256 matches companion .tls file.");

      var folders = new LibraryFolders(
          new MinnexPaths(
              Data: IntentSidecarProcess.LibraryFolderOf(library.DatabasePath),
              Archive: Path.Combine(IntentSidecarProcess.SystemFolderOf(library.DatabasePath), "archive"),
              Cache: IntentSidecarProcess.CacheFolderOf(library.DatabasePath),
              Logs: Path.Combine(IntentSidecarProcess.SystemFolderOf(library.DatabasePath), "logs"),
              State: IntentSidecarProcess.StateFolderOf(library.DatabasePath),
              Apps: apps,
              Packs: PackStoreRoot.Resolve()),
          DataSource.Default);
      var adoptedReadyLine = EngineLaunch.ReadyLineOfRunningEngine(folders);
      Require(adoptedReadyLine is not null, "ReadyLineOfRunningEngine must build a ready line from the running AppRecord.");
      var adoptedJson = JsonNode.Parse(adoptedReadyLine!["MINNEX_READY ".Length..])!.AsObject();
      Require(adoptedJson["tlsUrl"]?.GetValue<string>() == tlsUrl && adoptedJson["certSha256"]?.GetValue<string>() == certSha256,
          $"ReadyLineOfRunningEngine must carry tlsUrl and certSha256 from companion .tls file; got {adoptedReadyLine}.");

      var tlsBase = new Uri(tlsUrl!);
      var expectedSha = Convert.FromHexString(certSha256!);
      using var h2Handler = new SocketsHttpHandler
      {
        UseCookies = false,
        UseProxy = false,
        AllowAutoRedirect = false,
        EnableMultipleHttp2Connections = true,
        SslOptions = new SslClientAuthenticationOptions
        {
          EnabledSslProtocols = SslProtocols.None,
          RemoteCertificateValidationCallback = (_, cert, _, _) =>
              cert is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(cert.GetRawCertData()), expectedSha),
        },
      };
      using var h2Client = new HttpClient(h2Handler)
      {
        BaseAddress = tlsBase,
        Timeout = TimeSpan.FromSeconds(30),
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
      };

      // 3. Pinned TLS endpoint negotiates HTTP/2 (2.0) and multiplexes concurrent requests.
      var healthResults = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
      {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/health")
        {
          Version = h2Client.DefaultRequestVersion,
          VersionPolicy = h2Client.DefaultVersionPolicy,
        };
        using var response = await h2Client.SendAsync(request);
        return (response.StatusCode, response.Version);
      }));
      foreach (var (status, version) in healthResults)
      {
        Require(status == HttpStatusCode.OK, $"GET /health over loopback TLS must return 200; got {status}.");
        Require(version == HttpVersion.Version20, $"Loopback TLS must negotiate HTTP/2 (2.0); got {version}.");
      }

      // 4. Mutating POST over HTTPS with matching Origin: https://127.0.0.1:<tlsPort> succeeds through RequestGuard.
      using (var okPost = new HttpRequestMessage(HttpMethod.Post, "/api/app/query")
      {
        Content = new StringContent("""{"stacks":false}""", Encoding.UTF8, "application/json"),
        Version = h2Client.DefaultRequestVersion,
        VersionPolicy = h2Client.DefaultVersionPolicy,
      })
      {
        okPost.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");
        okPost.Headers.Add("Origin", tlsUrl);
        using var response = await h2Client.SendAsync(okPost);
        Require(response.StatusCode == HttpStatusCode.OK,
            $"POST /api/app/query with Origin {tlsUrl} on HTTPS listener must succeed; got {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}.");
        Require(response.Version == HttpVersion.Version20, $"POST /api/app/query over TLS must negotiate HTTP/2; got {response.Version}.");
      }

      // 5. Mismatched scheme Origin: http://127.0.0.1:<tlsPort> on HTTPS listener is rejected with 403 invalid_origin.
      var wrongSchemeOnHttps = $"http://127.0.0.1:{tlsBase.Port}";
      using (var badPost = new HttpRequestMessage(HttpMethod.Post, "/api/app/query")
      {
        Content = new StringContent("""{"stacks":false}""", Encoding.UTF8, "application/json"),
        Version = h2Client.DefaultRequestVersion,
        VersionPolicy = h2Client.DefaultVersionPolicy,
      })
      {
        badPost.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");
        badPost.Headers.Add("Origin", wrongSchemeOnHttps);
        using var response = await h2Client.SendAsync(badPost);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        Require(response.StatusCode == HttpStatusCode.Forbidden && body?["error"]?["code"]?.GetValue<string>() == "invalid_origin",
            $"Mismatched Origin '{wrongSchemeOnHttps}' on HTTPS port must return 403 invalid_origin; got {(int)response.StatusCode} {body?.ToJsonString()}.");
      }

      // 6. Plain HTTP/1.1 listener continues serving CLI/API and rejects https:// Origin on HTTP port.
      using var http1Client = new HttpClient(new SocketsHttpHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false })
      {
        BaseAddress = httpBase,
        Timeout = TimeSpan.FromSeconds(30),
        DefaultRequestVersion = HttpVersion.Version11,
      };
      using (var cliCapabilities = new HttpRequestMessage(HttpMethod.Get, "/api/v1"))
      {
        cliCapabilities.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http1Client.SendAsync(cliCapabilities);
        Require(response.StatusCode == HttpStatusCode.OK && response.Version == HttpVersion.Version11,
            $"Plain HTTP/1.1 CLI/API request must remain compatible; got {(int)response.StatusCode} HTTP/{response.Version}.");
      }

      var wrongSchemeOnHttp = $"https://127.0.0.1:{httpBase.Port}";
      using (var badHttpPost = new HttpRequestMessage(HttpMethod.Post, "/api/app/query")
      {
        Content = new StringContent("""{"stacks":false}""", Encoding.UTF8, "application/json"),
      })
      {
        badHttpPost.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");
        badHttpPost.Headers.Add("Origin", wrongSchemeOnHttp);
        using var response = await http1Client.SendAsync(badHttpPost);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        Require(response.StatusCode == HttpStatusCode.Forbidden && body?["error"]?["code"]?.GetValue<string>() == "invalid_origin",
            $"Mismatched Origin '{wrongSchemeOnHttp}' on HTTP port must return 403 invalid_origin; got {(int)response.StatusCode} {body?.ToJsonString()}.");
      }

      // 7. A stale/mismatched pid in the companion .tls file is ignored by ReadyLineOfRunningEngine.
      var originalTlsContent = await File.ReadAllTextAsync(tlsFile);
      try
      {
        var staleTls = new JsonObject
        {
          ["pid"] = running.Pid + 99999,
          ["tlsUrl"] = tlsUrl,
          ["certSha256"] = certSha256,
        };
        PrivateFile.Write(tlsFile, staleTls.ToJsonString() + "\n");
        var staleAdopted = EngineLaunch.ReadyLineOfRunningEngine(folders);
        Require(staleAdopted is not null, "ReadyLineOfRunningEngine still returns HTTP url when .tls pid does not match.");
        var staleAdoptedJson = JsonNode.Parse(staleAdopted!["MINNEX_READY ".Length..])!.AsObject();
        Require(staleAdoptedJson["tlsUrl"] is null && staleAdoptedJson["certSha256"] is null,
            $"ReadyLineOfRunningEngine must ignore companion .tls with mismatched pid; got {staleAdopted}.");
      }
      finally
      {
        PrivateFile.Write(tlsFile, originalTlsContent);
      }

      // 8. Graceful shutdown over authenticated loopback TLS stops the engine and cleans up the companion .tls file.
      using (var shutdown = new HttpRequestMessage(HttpMethod.Post, "/api/app/runtime/shutdown")
      {
        Content = new StringContent("""{"reason":"loopback-http2-tests"}""", Encoding.UTF8, "application/json"),
        Version = h2Client.DefaultRequestVersion,
        VersionPolicy = h2Client.DefaultVersionPolicy,
      })
      {
        shutdown.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");
        shutdown.Headers.Add("Origin", tlsUrl);
        using var response = await h2Client.SendAsync(shutdown);
        Require(response.StatusCode == HttpStatusCode.OK,
            $"Authenticated POST /api/app/runtime/shutdown over loopback TLS must succeed; got {(int)response.StatusCode}.");
      }

      await sidecar.StopAsync();
      Require(!File.Exists(tlsFile), $"Stopping the sidecar must delete companion TLS file {tlsFile}.");
      Console.WriteLine("Loopback HTTP/2 transport tests passed.");
    }
    finally
    {
      try { Directory.Delete(apps, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
  }

  private static async Task<AppRecord> WaitForRecordAsync(string apps)
  {
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
    while (DateTime.UtcNow < deadline)
    {
      if (AppRecord.Read("photos", apps) is { Running: not null } record)
      {
        return record;
      }

      await Task.Delay(50);
    }

    throw new InvalidOperationException("The engine did not write its app record in time.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
