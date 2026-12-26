using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Minnex.Photos.Sidecar;
using Tjalve.Minnex.Storage.Surfaces;

/// <summary>
/// Covers GET /api/app/apps (local + gateway discovery, filtering, sorting) and POST /api/app/apps/{id}/open
/// (loopback one-time auth-code exchange, strict loopback validation, calm 503 when stopped, and 403
/// device_scope_forbidden enforcement for paired remote viewers).
/// </summary>
internal static class InstalledAppsTests
{
  public static async Task RunAsync()
  {
    LoopbackUrlValidationRejectsNonLoopbackAndMalformedUrls();
    await DiscoverAndOpenAppsEndToEndAsync();
    Console.WriteLine("InstalledAppsTests passed.");
  }

  private static void LoopbackUrlValidationRejectsNonLoopbackAndMalformedUrls()
  {
    Assert(InstalledAppsEndpoints.TryValidateLoopbackHttpUrl("http://127.0.0.1:41234", out var ipv4) && ipv4.Port == 41234,
        "http://127.0.0.1:<port> must be accepted.");
    Assert(InstalledAppsEndpoints.TryValidateLoopbackHttpUrl("http://localhost:41234", out var local) && local.Port == 41234,
        "http://localhost:<port> must be accepted.");

    foreach (var bad in new[]
    {
      "",
      "   ",
      "https://127.0.0.1:41234",
      "http://127.0.0.1",
      "http://192.168.1.25:41234",
      "http://evil.example:41234",
      "http://127.0.0.1:41234/path",
      "http://127.0.0.1:41234?x=1",
      "http://127.0.0.1:41234#frag",
      "http://user:pass@127.0.0.1:41234",
      "http://127.0.0.1:0",
      "http://127.0.0.1:70000",
      "file:///etc/passwd",
    })
    {
      Assert(!InstalledAppsEndpoints.TryValidateLoopbackHttpUrl(bad, out _),
          $"Loopback validator must reject '{bad}'.");
    }
  }

  private static async Task DiscoverAndOpenAppsEndToEndAsync()
  {
    var tempDir = Directory.CreateTempSubdirectory("minnex-installed-apps-test-").FullName;
    var appsDir = Path.Combine(tempDir, "apps");
    var stateDir = Path.Combine(tempDir, "state");
    Directory.CreateDirectory(appsDir);
    Directory.CreateDirectory(stateDir);

    const string studyToken = "study_secret_bearer_token_for_test_only_123456";
    const string issuedAuthCode = "study_one_time_code_abc987";
    var studyTokenFile = Path.Combine(stateDir, "study.token");
    await File.WriteAllTextAsync(studyTokenFile, studyToken);

    string? observedBearer = null;
    await using var mockStudy = await StartMockCompanionAppAsync(
        expectedToken: studyToken,
        issuedCode: issuedAuthCode,
        onAuthHeader: header => observedBearer = header);

    // 1. Running companion app (Study).
    AppRecord.Write(new AppRecord(
        App: "study",
        Name: "Minnex Study",
        Kind: "app",
        Version: "0.8.0",
        Executable: "/Applications/Minnex Study.app/Contents/MacOS/Minnex Study",
        Mcp: null,
        Running: new RunningInfo(
            Pid: Environment.ProcessId,
            StartedAt: DateTimeOffset.UtcNow.ToString("O"),
            Url: mockStudy.Origin,
            TokenFile: studyTokenFile,
            Socket: null)), appsDir);

    // 2. Installed but stopped companion app (Finance).
    AppRecord.Write(new AppRecord(
        App: "finance",
        Name: "Minnex Finance",
        Kind: "app",
        Version: "0.2.0",
        Executable: "/Applications/Minnex Finance.app/Contents/MacOS/Minnex Finance",
        Mcp: null,
        Running: null), appsDir);

    // 3. Installed app with stale/dead PID (Calendar).
    AppRecord.Write(new AppRecord(
        App: "calendar",
        Name: "Minnex Calendar",
        Kind: "app",
        Version: "0.1.0",
        Executable: "/Applications/Minnex Calendar.app/Contents/MacOS/Minnex Calendar",
        Mcp: null,
        Running: new RunningInfo(
            Pid: 99999999,
            StartedAt: "2020-01-01T00:00:00.000Z",
            Url: "http://127.0.0.1:49999",
            TokenFile: studyTokenFile,
            Socket: null)), appsDir);

    // 4. Infrastructure services that MUST be excluded from the switcher.
    AppRecord.Write(new AppRecord(
        App: "node",
        Name: "Minnex Node",
        Kind: "service",
        Version: "0.4.0",
        Executable: "/usr/local/bin/minnex-node",
        Mcp: null,
        Running: new RunningInfo(
            Pid: Environment.ProcessId,
            StartedAt: DateTimeOffset.UtcNow.ToString("O"),
            Url: null,
            TokenFile: null,
            Socket: Path.Combine(stateDir, "node.sock"))), appsDir);

    AppRecord.Write(new AppRecord(
        App: "user",
        Name: "Minnex User",
        Kind: "service",
        Version: "0.1.0",
        Executable: "/usr/local/bin/minnex-user",
        Mcp: null,
        Running: null), appsDir);

    // 5. Corrupt JSON file that MUST be silently skipped.
    await File.WriteAllTextAsync(Path.Combine(appsDir, "broken.json"), "{ not valid json");

    try
    {
      var pairedToken = "paired_viewer_device_token_xyz";
      await using var photosHost = await StartPhotosAppsTestHostAsync(
          appsDir: appsDir,
          computerName: "Studio Mac",
          isPairedToken: candidate => string.Equals(candidate, pairedToken, StringComparison.Ordinal));
      using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false })
      {
        BaseAddress = photosHost.BaseUri,
      };
      var ownOrigin = photosHost.BaseUri.GetLeftPart(UriPartial.Authority);

      // A. Local session GET /api/app/apps
      using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/app/apps"))
      {
        req.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={photosHost.LaunchToken}");
        using var resp = await http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.OK, $"Local GET /api/app/apps must return 200, got {resp.StatusCode}: {text}");
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Assert(root.GetProperty("currentApp").GetString() == "photos", "currentApp must be 'photos'.");
        Assert(!root.GetProperty("viaGateway").GetBoolean(), "Local request must have viaGateway=false.");
        Assert(!root.GetProperty("remoteViewer").GetBoolean(), "Local request must have remoteViewer=false.");
        Assert(root.GetProperty("computerName").GetString() == "Studio Mac", "computerName should be exposed.");

        var apps = root.GetProperty("apps").EnumerateArray().ToArray();
        var ids = apps.Select(a => a.GetProperty("id").GetString()!).ToArray();
        Assert(ids.SequenceEqual(new[] { "photos", "study", "calendar", "finance" }),
            $"Expected sorted user apps [photos, study, calendar, finance] excluding services/corrupt; got [{string.Join(", ", ids)}].");

        var photosItem = apps[0];
        Assert(photosItem.GetProperty("current").GetBoolean()
            && photosItem.GetProperty("running").GetBoolean()
            && photosItem.GetProperty("gatewayPath").GetString() == "/photos/"
            && !photosItem.GetProperty("canOpenLocally").GetBoolean(),
            "photos entry must be current, running, /photos/, canOpenLocally=false.");

        var studyItem = apps[1];
        Assert(!studyItem.GetProperty("current").GetBoolean()
            && studyItem.GetProperty("running").GetBoolean()
            && studyItem.GetProperty("name").GetString() == "Minnex Study"
            && studyItem.GetProperty("version").GetString() == "0.8.0"
            && studyItem.GetProperty("gatewayPath").GetString() == "/study/"
            && studyItem.GetProperty("canOpenLocally").GetBoolean(),
            $"study entry must be running and locally openable; got {studyItem.GetRawText()}.");

        var calendarItem = apps[2];
        Assert(!calendarItem.GetProperty("running").GetBoolean() && !calendarItem.GetProperty("canOpenLocally").GetBoolean(),
            "Stale PID app must report running=false, canOpenLocally=false.");

        var financeItem = apps[3];
        Assert(!financeItem.GetProperty("running").GetBoolean() && !financeItem.GetProperty("canOpenLocally").GetBoolean(),
            "Stopped app must report running=false, canOpenLocally=false.");
      }

      // B. Paired remote viewer via gateway GET /api/app/apps (MUST succeed!)
      const string gatewayHost = "studio-mac.ts.net";
      const string gatewayOrigin = "https://studio-mac.ts.net";
      using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/app/apps"))
      {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", photosHost.LaunchToken);
        req.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/photos");
        req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        req.Headers.TryAddWithoutValidation("X-Forwarded-Host", gatewayHost);
        req.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Device", "dev_phone_1");
        using var resp = await http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.OK, $"Gateway viewer GET /api/app/apps must return 200, got {resp.StatusCode}: {text}");
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Assert(root.GetProperty("viaGateway").GetBoolean(), "Gateway request must have viaGateway=true.");
        Assert(root.GetProperty("remoteViewer").GetBoolean(), "Gateway viewer request must have remoteViewer=true.");
        foreach (var item in root.GetProperty("apps").EnumerateArray())
        {
          Assert(!item.GetProperty("canOpenLocally").GetBoolean(),
              $"Gateway viewer must report canOpenLocally=false for {item.GetProperty("id").GetString()}.");
        }
      }

      // C. Local session POST /api/app/apps/study/open -> exchanges 1-time auth code over loopback
      using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/app/apps/study/open"))
      {
        req.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={photosHost.LaunchToken}");
        req.Headers.TryAddWithoutValidation("Origin", ownOrigin);
        req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.OK, $"Local POST /api/app/apps/study/open must return 200, got {resp.StatusCode}: {text}");
        Assert(!text.Contains(studyToken, StringComparison.Ordinal), "Handoff response must never leak the companion app bearer token.");
        Assert(observedBearer == $"Bearer {studyToken}", $"Companion app must receive exact Bearer token; got '{observedBearer}'.");
        using var doc = JsonDocument.Parse(text);
        var handoffUrl = doc.RootElement.GetProperty("url").GetString();
        Assert(handoffUrl == $"{mockStudy.Origin}/auth?code={issuedAuthCode}",
            $"Expected handoff url '{mockStudy.Origin}/auth?code={issuedAuthCode}', got '{handoffUrl}'.");
      }

      // D. Stopped or missing companion app -> calm 503 app_not_running
      foreach (var targetId in new[] { "finance", "calendar", "health" })
      {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/app/apps/{targetId}/open");
        req.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={photosHost.LaunchToken}");
        req.Headers.TryAddWithoutValidation("Origin", ownOrigin);
        req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.ServiceUnavailable && text.Contains("app_not_running", StringComparison.Ordinal),
            $"Stopped/uninstalled app '{targetId}' must return 503 app_not_running, got {resp.StatusCode}: {text}");
      }

      // E. Invalid target ids (self, services, unknown) -> 400 invalid_app_id
      foreach (var badId in new[] { "photos", "node", "user", "unknownapp" })
      {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/app/apps/{badId}/open");
        req.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={photosHost.LaunchToken}");
        req.Headers.TryAddWithoutValidation("Origin", ownOrigin);
        req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.BadRequest && text.Contains("invalid_app_id", StringComparison.Ordinal),
            $"Invalid target '{badId}' must return 400 invalid_app_id, got {resp.StatusCode}: {text}");
      }

      // F. Paired remote viewer via gateway POST /api/app/apps/study/open -> 403 device_scope_forbidden
      using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/app/apps/study/open"))
      {
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", photosHost.LaunchToken);
        req.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", "/photos");
        req.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        req.Headers.TryAddWithoutValidation("X-Forwarded-Host", gatewayHost);
        req.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Device", "dev_phone_1");
        req.Headers.TryAddWithoutValidation("Origin", gatewayOrigin);
        req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && text.Contains("device_scope_forbidden", StringComparison.Ordinal),
            $"Gateway viewer POST /api/app/apps/study/open must fail 403 device_scope_forbidden, got {resp.StatusCode}: {text}");
      }

      // G. Direct paired device cookie POST /api/app/apps/study/open -> 403 device_scope_forbidden
      using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/app/apps/study/open"))
      {
        req.Headers.Add("Cookie", $"{NetworkDevicesService.DeviceCookieName}={pairedToken}");
        req.Headers.TryAddWithoutValidation("Origin", ownOrigin);
        req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.Forbidden && text.Contains("device_scope_forbidden", StringComparison.Ordinal),
            $"Direct paired viewer POST /api/app/apps/study/open must fail 403 device_scope_forbidden, got {resp.StatusCode}: {text}");
      }
    }
    finally
    {
      try
      {
        Directory.Delete(tempDir, recursive: true);
      }
      catch (IOException)
      {
      }
    }
  }

  private sealed class MockCompanionApp(WebApplication app, string origin) : IAsyncDisposable
  {
    public string Origin { get; } = origin;

    public async ValueTask DisposeAsync()
    {
      await app.StopAsync();
      await app.DisposeAsync();
    }
  }

  private static async Task<MockCompanionApp> StartMockCompanionAppAsync(
      string expectedToken,
      string issuedCode,
      Action<string?> onAuthHeader)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var app = builder.Build();
    app.MapPost("/api/v1/auth/code", (HttpContext ctx) =>
    {
      var auth = ctx.Request.Headers.Authorization.ToString();
      onAuthHeader(auth);
      if (!string.Equals(auth, $"Bearer {expectedToken}", StringComparison.Ordinal))
      {
        return Results.Json(new { error = new { code = "unauthorized", message = "Bad token" } }, statusCode: StatusCodes.Status401Unauthorized);
      }

      return Results.Json(new { code = issuedCode });
    });
    await app.StartAsync();
    var origin = app.Urls.First();
    return new MockCompanionApp(app, origin);
  }

  private sealed class PhotosAppsTestHost(WebApplication app, Uri baseUri, string launchToken) : IAsyncDisposable
  {
    public Uri BaseUri { get; } = baseUri;
    public string LaunchToken { get; } = launchToken;

    public async ValueTask DisposeAsync()
    {
      await app.StopAsync();
      await app.DisposeAsync();
    }
  }

  private static async Task<PhotosAppsTestHost> StartPhotosAppsTestHostAsync(
      string appsDir,
      string computerName,
      Func<string?, bool> isPairedToken)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var app = builder.Build();
    var launch = EngineLaunch.Unpublished();
    app.UseGatewayPathBase();
    app.UseRouting();
    app.UseRequestGuard(launch, () => true, isPairedToken);
    app.MapInstalledAppsEndpoints(() => appsDir, () => computerName);
    await app.StartAsync();
    return new PhotosAppsTestHost(app, new Uri(app.Urls.First()), launch.Token);
  }

  private static void Assert(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException($"InstalledAppsTests assertion failed: {message}");
    }
  }
}
