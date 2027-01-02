using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static class AboutCatalogTests
{
  private sealed class DummyCredentials : ICredentialStore
  {
    public string Name => "test-store";
    public string? Get(string target) => null;
    public void Set(string target, string secret) { }
    public void Delete(string target) { }
  }

  public static async Task RunAsync()
  {
    await AboutEndpointServesHostAndPairedRemoteDevicesIdenticallyAsync();
    await StageZeroAndStageOneUpdateControlsAsync();
    await CliAboutJsonAndTextIncludeFullCatalogAsync();
    Console.WriteLine("AboutCatalogTests passed.");
  }

  private static async Task AboutEndpointServesHostAndPairedRemoteDevicesIdenticallyAsync()
  {
    var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-photos-about-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
      var catalog = new AboutCatalog(dataFolderProvider: () => tempDir, appsDirProvider: () => tempDir);
      var builder = WebApplication.CreateBuilder();
      builder.Logging.ClearProviders();
      builder.WebHost.UseUrls("http://127.0.0.1:0");
      var app = builder.Build();
      var launch = EngineLaunch.Unpublished();
      app.UseGatewayPathBase();
      app.UseRouting();
      app.UseRequestGuard(launch, () => true, isPairedDeviceToken: null);
      app.MapAboutEndpoints(catalog);
      await app.StartAsync();
      try
      {
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        // 1. Local host session reads /api/app/about
        string hostBody;
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/api/app/about"))
        {
          req.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={launch.Token}");
          using var resp = await http.SendAsync(req);
          Assert(resp.StatusCode == HttpStatusCode.OK, $"Host /api/app/about must return 200, got {resp.StatusCode}.");
          hostBody = await resp.Content.ReadAsStringAsync();
        }

        // 2. Gateway-forwarded remote viewer reads /photos/api/app/about over authenticated HTTPS
        string remoteBody;
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/photos/api/app/about"))
        {
          req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", launch.Token);
          req.Headers.Add("X-Forwarded-Prefix", "/photos");
          req.Headers.Add("X-Forwarded-Proto", "https");
          req.Headers.Add("X-Minnex-Gateway-Device", "dev_0000000000000001");
          req.Headers.Add("X-Minnex-Gateway-Grant-Mode", "view");
          using var resp = await http.SendAsync(req);
          Assert(resp.StatusCode == HttpStatusCode.OK, $"Remote paired /photos/api/app/about must return 200, got {resp.StatusCode}.");
          remoteBody = await resp.Content.ReadAsStringAsync();
        }

        Assert(hostBody == remoteBody, "/api/app/about payload must be identical across local host and paired remote sessions.");

        using var doc = JsonDocument.Parse(hostBody);
        var root = doc.RootElement;
        var expectedVersion = EngineLaunch.Version;
        Assert(Regex.IsMatch(expectedVersion, @"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$") && expectedVersion != "1.0.0",
            $"EngineLaunch.Version must be a valid non-default SemVer string, got '{expectedVersion}'.");
        Assert(root.GetProperty("version").GetString() == expectedVersion, $"/api/app/about version must report '{expectedVersion}', got '{root.GetProperty("version").GetString()}'.");
        Assert(root.GetProperty("engineVersion").GetString() == expectedVersion, $"/api/app/about engineVersion must report '{expectedVersion}', got '{root.GetProperty("engineVersion").GetString()}'.");
        var components = root.GetProperty("components");
        var categories = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var licensesByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in components.EnumerateArray())
        {
          var itemName = item.GetProperty("name").GetString() ?? string.Empty;
          var itemLicense = item.GetProperty("license").GetString() ?? string.Empty;
          categories.Add(item.GetProperty("category").GetString() ?? string.Empty);
          names.Add(itemName);
          licensesByName[itemName] = itemLicense;
          Assert(!string.IsNullOrWhiteSpace(item.GetProperty("purpose").GetString()), "Every component must include a purpose.");
          Assert(!string.IsNullOrWhiteSpace(itemLicense), "Every component must include a license.");
          Assert(!string.IsNullOrWhiteSpace(item.GetProperty("source").GetString()), "Every component must include a source.");
        }

        foreach (var requiredCat in new[] { "app", "tool", "library", "model", "font", "data" })
        {
          Assert(categories.Contains(requiredCat), $"/api/app/about must include category '{requiredCat}'.");
        }

        foreach (var requiredName in new[] { "ExifTool", "FFmpeg and ffprobe", "ImageMagick 7", "LibRaw (dcraw_emu)", "NetVips and libvips", "SigLIP 2", "Minnex Face Age Head v2", "Minnex Face Age Vision v2", "CopyNCE", "Inter", "OpenHolidays API Data", "Open-Meteo" })
        {
          Assert(names.Contains(requiredName), $"/api/app/about must include component '{requiredName}'.");
        }
        Assert(licensesByName["LibRaw (dcraw_emu)"] == "LGPL-2.1-only OR CDDL-1.0", $"LibRaw must report dual LGPL-2.1/CDDL-1.0 license; got '{licensesByName["LibRaw (dcraw_emu)"]}'.");

        Assert(licensesByName["Minnex Face Age Head v2"] == "CC-BY-NC-4.0", $"Minnex Face Age Head v2 must report CC-BY-NC-4.0; got '{licensesByName["Minnex Face Age Head v2"]}'.");
        Assert(licensesByName["Minnex Face Age Vision v2"] == "CC-BY-NC-4.0", $"Minnex Face Age Vision v2 must report CC-BY-NC-4.0; got '{licensesByName["Minnex Face Age Vision v2"]}'.");

        foreach (var item in components.EnumerateArray())
        {
          if (item.GetProperty("name").GetString() == "CopyNCE")
          {
            Assert(item.GetProperty("license").GetString() == "Apache-2.0", "CopyNCE license must be Apache-2.0.");
            Assert(item.GetProperty("source").GetString() == "https://github.com/eddielyc/CopyNCE", "CopyNCE source must be https://github.com/eddielyc/CopyNCE.");
          }
        }

        // 3. Notices markdown download endpoint
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/photos/api/app/about/notices?download=1"))
        {
          req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", launch.Token);
          req.Headers.Add("X-Forwarded-Prefix", "/photos");
          req.Headers.Add("X-Forwarded-Proto", "https");
          req.Headers.Add("X-Minnex-Gateway-Device", "dev_0000000000000001");
          req.Headers.Add("X-Minnex-Gateway-Grant-Mode", "view");
          using var resp = await http.SendAsync(req);
          Assert(resp.StatusCode == HttpStatusCode.OK, $"Notices download must return 200, got {resp.StatusCode}.");
          Assert(resp.Content.Headers.ContentDisposition?.DispositionType == "attachment", "Download query must set Content-Disposition attachment.");
          var md = await resp.Content.ReadAsStringAsync();
          Assert(md.Contains("OpenHolidays (ODbL-1.0)", StringComparison.Ordinal), "Notices markdown must include OpenHolidays attribution.");
          Assert(md.Contains("Open-Meteo.com (CC BY 4.0)", StringComparison.Ordinal), "Notices markdown must include Open-Meteo attribution.");
        }
      }
      finally
      {
        await app.StopAsync();
        await app.DisposeAsync();
      }
    }
    finally
    {
      try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
  }

  private static async Task StageZeroAndStageOneUpdateControlsAsync()
  {
    var tempDir = Path.Combine(Path.GetTempPath(), $"minnex-photos-updates-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    try
    {
      // Stage 0 HTTP server: updates must be null and POST /api/app/about/updates + /check return 409 Conflict.
      var stage0 = new AboutCatalog(
          dataFolderProvider: () => tempDir,
          appsDirProvider: () => tempDir,
          stateDirProvider: () => tempDir,
          stageOneUpdatesProvider: () => false);
      Assert(stage0.BuildSnapshot().Updates is null, "Stage 0 About snapshot must set Updates = null.");
      var s0Write = stage0.UpdateAutoUpdatePreferences(enabled: false, channel: "beta");
      Assert(!s0Write.Ok && s0Write.ErrorCode == "updates_disabled_stage0", "Stage 0 must refuse update preference writes.");

      var s0Builder = WebApplication.CreateBuilder();
      s0Builder.Logging.ClearProviders();
      s0Builder.WebHost.UseUrls("http://127.0.0.1:0");
      var s0App = s0Builder.Build();
      s0App.MapAboutEndpoints(stage0);
      await s0App.StartAsync();
      try
      {
        using var http0 = new HttpClient { BaseAddress = new Uri(s0App.Urls.First()) };
        using var postUpdate0 = await http0.PostAsync(
            "/api/app/about/updates",
            new StringContent("{\"enabled\":false,\"channel\":\"beta\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert(postUpdate0.StatusCode == HttpStatusCode.Conflict, $"Stage 0 POST /api/app/about/updates must return 409, got {postUpdate0.StatusCode}.");

        using var postCheck0 = await http0.PostAsync(
            "/api/app/about/updates/check",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert(postCheck0.StatusCode == HttpStatusCode.Conflict, $"Stage 0 POST /api/app/about/updates/check must return 409, got {postCheck0.StatusCode}.");
      }
      finally
      {
        await s0App.StopAsync();
        await s0App.DisposeAsync();
      }

      // Start a real in-process mock update feed server serving latest.yml (newer 9.9.9) and beta.yml (current version).
      var feedBuilder = WebApplication.CreateBuilder();
      feedBuilder.Logging.ClearProviders();
      feedBuilder.WebHost.UseUrls("http://127.0.0.1:0");
      var feedApp = feedBuilder.Build();
      feedApp.MapGet("/latest.yml", () => Results.Text("version: 9.9.9\npath: Minnex.Photos-9.9.9-windows-x64.exe\n", "text/yaml"));
      feedApp.MapGet("/beta.yml", () => Results.Text($"version: {EngineLaunch.Version}\n", "text/yaml"));
      await feedApp.StartAsync();

      // Stage 1 HTTP server: defaults to enabled + latest, persists minnex.updates/1 in updates.json, queries real feed, rejects unknown channel.
      var stage1 = new AboutCatalog(
          dataFolderProvider: () => tempDir,
          appsDirProvider: () => tempDir,
          stateDirProvider: () => tempDir,
          stageOneUpdatesProvider: () => true,
          updateFeedUrlProvider: () => feedApp.Urls.First(),
          networkDisabledProvider: () => false);
      var initial = stage1.BuildSnapshot().Updates;
      Assert(initial is not null && initial.Stage == 1 && initial.Enabled && initial.Channel == "latest",
          "Stage 1 must expose enabled=true and channel=latest by default.");

      var badChannel = stage1.UpdateAutoUpdatePreferences(null, "nightly");
      Assert(!badChannel.Ok && badChannel.ErrorCode == "invalid_update_channel", "Unsupported update channel must be rejected.");

      var s1Builder = WebApplication.CreateBuilder();
      s1Builder.Logging.ClearProviders();
      s1Builder.WebHost.UseUrls("http://127.0.0.1:0");
      var s1App = s1Builder.Build();
      s1App.MapAboutEndpoints(stage1);
      await s1App.StartAsync();
      try
      {
        using var http1 = new HttpClient { BaseAddress = new Uri(s1App.Urls.First()) };
        // Check latest channel against live feed -> detects newer 9.9.9 update available!
        using var postCheckLatest = await http1.PostAsync(
            "/api/app/about/updates/check",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert(postCheckLatest.StatusCode == HttpStatusCode.OK, $"Stage 1 POST /api/app/about/updates/check must return 200, got {postCheckLatest.StatusCode}.");
        using var checkDoc = JsonDocument.Parse(await postCheckLatest.Content.ReadAsStringAsync());
        var checkObj = checkDoc.RootElement.GetProperty("check");
        Assert(checkObj.GetProperty("status").GetString() == "update_available"
            && checkObj.GetProperty("updateAvailable").GetBoolean()
            && checkObj.GetProperty("latestVersion").GetString() == "9.9.9",
            "Stage 1 update check must query the real feed and detect newer 9.9.9 release.");

        // Switch to beta channel (serving current version) -> detects up_to_date!
        using var switchBeta = await http1.PostAsync(
            "/api/app/about/updates",
            new StringContent("{\"channel\":\"beta\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert(switchBeta.StatusCode == HttpStatusCode.OK, $"Switching to beta must return 200, got {switchBeta.StatusCode}.");

        using var postCheckBeta = await http1.PostAsync(
            "/api/app/about/updates/check",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert(postCheckBeta.StatusCode == HttpStatusCode.OK, $"Beta check must return 200, got {postCheckBeta.StatusCode}.");
        using var betaDoc = JsonDocument.Parse(await postCheckBeta.Content.ReadAsStringAsync());
        var betaObj = betaDoc.RootElement.GetProperty("check");
        Assert(betaObj.GetProperty("status").GetString() == "up_to_date"
            && !betaObj.GetProperty("updateAvailable").GetBoolean(),
            "Stage 1 beta feed matching current version must report up_to_date.");

        // Unconfigured feed must report status=unconfigured (never falsely up_to_date).
        var unconfigured = new AboutCatalog(
            dataFolderProvider: () => tempDir,
            appsDirProvider: () => tempDir,
            stateDirProvider: () => tempDir,
            stageOneUpdatesProvider: () => true,
            updateFeedUrlProvider: () => null,
            networkDisabledProvider: () => false);
        var unconfRes = await unconfigured.CheckForUpdatesAsync();
        Assert(unconfRes.Ok && unconfRes.Result?.Status == "unconfigured" && !unconfRes.Result.UpdateAvailable,
            "Stage 1 without a configured feed must report status=unconfigured.");

        // Offline mode must skip feed requests cleanly.
        var offlineCatalog = new AboutCatalog(
            dataFolderProvider: () => tempDir,
            appsDirProvider: () => tempDir,
            stateDirProvider: () => tempDir,
            stageOneUpdatesProvider: () => true,
            updateFeedUrlProvider: () => feedApp.Urls.First(),
            networkDisabledProvider: () => true);
        var offlineRes = await offlineCatalog.CheckForUpdatesAsync();
        Assert(offlineRes.Ok && offlineRes.Result?.Status == "offline" && !offlineRes.Result.UpdateAvailable,
            "Stage 1 with MINNEX_DISABLE_NETWORK=1 must report status=offline.");

        // Non-2xx feed response must report status=error cleanly.
        var missingFeedCatalog = new AboutCatalog(
            dataFolderProvider: () => tempDir,
            appsDirProvider: () => tempDir,
            stateDirProvider: () => tempDir,
            stageOneUpdatesProvider: () => true,
            updateFeedUrlProvider: () => feedApp.Urls.First().TrimEnd('/') + "/missing",
            networkDisabledProvider: () => false);
        var missingRes = await missingFeedCatalog.CheckForUpdatesAsync();
        Assert(missingRes.Ok && missingRes.Result?.Status == "error" && !missingRes.Result.UpdateAvailable,
            "Stage 1 HTTP 404 feed response must report status=error.");

        // Invalid feed URL must report status=error cleanly.
        var invalidFeedCatalog = new AboutCatalog(
            dataFolderProvider: () => tempDir,
            appsDirProvider: () => tempDir,
            stateDirProvider: () => tempDir,
            stageOneUpdatesProvider: () => true,
            updateFeedUrlProvider: () => "ftp://updates.example/feed",
            networkDisabledProvider: () => false);
        var invalidRes = await invalidFeedCatalog.CheckForUpdatesAsync();
        Assert(invalidRes.Ok && invalidRes.Result?.Status == "error" && !invalidRes.Result.UpdateAvailable,
            "Stage 1 non-http(s) feed URL must report status=error.");

        // Unreachable loopback feed port must return sanitized generic error message without leaking host details.
        var closedPortCatalog = new AboutCatalog(
            dataFolderProvider: () => tempDir,
            appsDirProvider: () => tempDir,
            stateDirProvider: () => tempDir,
            stageOneUpdatesProvider: () => true,
            updateFeedUrlProvider: () => "http://127.0.0.1:1",
            networkDisabledProvider: () => false);
        var closedRes = await closedPortCatalog.CheckForUpdatesAsync();
        Assert(closedRes.Ok && closedRes.Result?.Status == "error" && closedRes.Result.Message == "Update feed could not be reached.",
            $"Unreachable feed must return sanitized message, got '{closedRes.Result?.Message}'.");

        // Numeric prerelease comparison per SemVer 2.0.0 (rc.10 > rc.2).
        Assert(AboutCatalog.IsNewerSemVer("1.0.0-rc.10", "1.0.0-rc.2"), "SemVer rc.10 must be newer than rc.2.");
        Assert(!AboutCatalog.IsNewerSemVer("1.0.0-rc.2", "1.0.0-rc.10"), "SemVer rc.2 must not be newer than rc.10.");

        // doctor --require-bundled-tools must fail (exit 1) when bundled tools are absent in scratch environment.
        using var docOut = new StringWriter();
        using var docErr = new StringWriter();
        var docExit = await PhotosCli.RunAsync(new[] { "doctor", "--json", "--require-bundled-tools" }, new DummyCredentials(), TextReader.Null, docOut, docErr);
        Assert(docExit == 1, $"doctor --require-bundled-tools must exit 1 when bundled tools are absent, got {docExit}.");

        // Disable automatic updates -> check must return 409 Conflict.
        using var postUpdate1 = await http1.PostAsync(
            "/api/app/about/updates",
            new StringContent("{\"enabled\":false,\"channel\":\"beta\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert(postUpdate1.StatusCode == HttpStatusCode.OK, $"Stage 1 POST /api/app/about/updates must return 200, got {postUpdate1.StatusCode}.");

        using var postCheckOff = await http1.PostAsync(
            "/api/app/about/updates/check",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert(postCheckOff.StatusCode == HttpStatusCode.Conflict, $"Stage 1 check when updates disabled must return 409, got {postCheckOff.StatusCode}.");
      }
      finally
      {
        await s1App.StopAsync();
        await s1App.DisposeAsync();
        await feedApp.StopAsync();
        await feedApp.DisposeAsync();
      }

      var updatesFile = Path.Combine(tempDir, AboutCatalog.UpdateSettingsFileName);
      Assert(File.Exists(updatesFile), "Stage 1 preferences must persist to updates.json matching @tjalve/minnex-desktop.");
      using (var savedDoc = JsonDocument.Parse(File.ReadAllText(updatesFile)))
      {
        Assert(savedDoc.RootElement.GetProperty("schema").GetString() == AboutCatalog.UpdateSettingsSchema,
            "updates.json must declare schema minnex.updates/1.");
      }

      var reloaded = new AboutCatalog(
          dataFolderProvider: () => tempDir,
          appsDirProvider: () => tempDir,
          stateDirProvider: () => tempDir,
          stageOneUpdatesProvider: () => true);
      var afterReload = reloaded.BuildSnapshot().Updates;
      Assert(afterReload is not null && !afterReload.Enabled && afterReload.Channel == "beta",
          "Stage 1 update preferences must persist across restarts.");
    }
    finally
    {
      try { Directory.Delete(tempDir, recursive: true); } catch { }
    }
  }

  private static async Task CliAboutJsonAndTextIncludeFullCatalogAsync()
  {
    using var jsonOut = new StringWriter();
    using var jsonErr = new StringWriter();
    var jsonExit = await PhotosCli.RunAsync(new[] { "about", "--json" }, new DummyCredentials(), TextReader.Null, jsonOut, jsonErr);
    Assert(jsonExit == 0, $"minnex-photos about --json should exit 0, got {jsonExit}: {jsonErr}");
    using var doc = JsonDocument.Parse(jsonOut.ToString());
    var root = doc.RootElement;
    var expectedVersion = EngineLaunch.Version;
    Assert(Regex.IsMatch(expectedVersion, @"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$") && expectedVersion != "1.0.0",
        $"EngineLaunch.Version must be a valid non-default SemVer string, got '{expectedVersion}'.");
    Assert(root.GetProperty("version").GetString() == expectedVersion, $"CLI about --json version must report '{expectedVersion}', got '{root.GetProperty("version").GetString()}'.");
    Assert(root.GetProperty("engineVersion").GetString() == expectedVersion, $"CLI about --json engineVersion must report '{expectedVersion}', got '{root.GetProperty("engineVersion").GetString()}'.");
    Assert(root.GetProperty("components").GetArrayLength() >= 20, "CLI about --json must include full components catalog.");
    Assert(root.GetProperty("notices").GetArrayLength() >= 20, "CLI about --json must populate notices array.");
    var hasScalarJson = false;
    foreach (var comp in root.GetProperty("components").EnumerateArray())
    {
      if (comp.GetProperty("name").GetString() == "@scalar/api-reference"
          && comp.GetProperty("version").GetString() == "1.86.2"
          && comp.GetProperty("license").GetString() == "MIT")
      {
        hasScalarJson = true;
        break;
      }
    }

    Assert(hasScalarJson, "CLI about --json must list @scalar/api-reference (1.86.2, MIT).");
    var noticesMarkdown = new AboutCatalog().ReadNoticesMarkdown();
    Assert(noticesMarkdown.Contains("@scalar/api-reference", StringComparison.Ordinal) || noticesMarkdown.Contains("scalar-api-reference", StringComparison.Ordinal),
        "ReadNoticesMarkdown must include @scalar/api-reference.");

    using var textOut = new StringWriter();
    using var textErr = new StringWriter();
    var textExit = await PhotosCli.RunAsync(new[] { "about" }, new DummyCredentials(), TextReader.Null, textOut, textErr);
    Assert(textExit == 0, $"minnex-photos about should exit 0, got {textExit}: {textErr}");
    var text = textOut.ToString();
    Assert(text.Contains(expectedVersion, StringComparison.Ordinal), $"CLI about text output must report version '{expectedVersion}'.");
    Assert(text.Contains("@scalar/api-reference (1.86.2) - MIT", StringComparison.Ordinal), "CLI about text output must list @scalar/api-reference (1.86.2) - MIT.");
    Assert(text.Contains("ExifTool", StringComparison.Ordinal) && text.Contains("LGPL-2.1-or-later", StringComparison.Ordinal) && text.Contains("OpenHolidays API Data", StringComparison.Ordinal),
        "CLI about text output must list tools, LGPL licenses, and datasets.");
  }

  private static void Assert(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException($"AboutCatalogTests assertion failed: {message}");
    }
  }
}
