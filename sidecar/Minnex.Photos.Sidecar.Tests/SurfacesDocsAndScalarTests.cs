using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Minnex.Photos.Sidecar;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Surfaces;

/// <summary>
/// Verifies:
/// 1. Offline Scalar API Reference at GET /api/docs, local bundle assets with ETag caching,
///    cookie-authenticated /api/app/surfaces-openapi.json, strict self-only CSP, and zero external URLs.
/// 2. Deterministic documentation generator (minnex-photos docs --out &lt;folder&gt;) with atomic staging,
///    1:1 parity against PhotoCapabilities.Definitions().All and PhotosCli.Commands, and negative completeness checks.
/// </summary>
internal static class SurfacesDocsAndScalarTests
{
  private sealed class DummyCredentials : ICredentialStore
  {
    public string Name => "test-store";

    public string? Get(string target) => null;

    public void Set(string target, string secret)
    {
    }

    public void Delete(string target)
    {
    }
  }

  public static async Task RunAsync()
  {
    await VerifyDeterministicDocsGeneratorAndNegativeCasesAsync();
    await VerifyOfflineScalarApiDocsAndCspAsync();
    Console.WriteLine("Surfaces docs and Scalar API reference tests passed.");
  }

  private static async Task VerifyDeterministicDocsGeneratorAndNegativeCasesAsync()
  {
    var tempRoot = Directory.CreateTempSubdirectory("minnex-docs-gen-").FullName;
    try
    {
      var outA = Path.Combine(tempRoot, "out-a");
      var outB = Path.Combine(tempRoot, "out-b");

      using (var jsonOut = new StringWriter())
      using (var jsonErr = new StringWriter())
      {
        var code = await PhotosCli.RunAsync(new[] { "docs", "--out", outA, "--json" }, new DummyCredentials(), TextReader.Null, jsonOut, jsonErr);
        Require(code == 0, $"minnex-photos docs --out --json must exit 0; got {code}: {jsonErr}");
        var summary = JsonNode.Parse(jsonOut.ToString())!.AsObject();
        Require(summary["capabilities"]!.GetValue<int>() == PhotoCapabilities.Definitions().All.Count,
            $"docs --json must report {PhotoCapabilities.Definitions().All.Count} capabilities.");
        Require(summary["cliCommands"]!.GetValue<int>() == PhotosCli.Commands.Count,
            $"docs --json must report {PhotosCli.Commands.Count} CLI commands.");
        Require(summary["files"]!.AsArray().Count == 5, "docs --json must report 5 generated files.");
      }

      using (var textOut = new StringWriter())
      using (var textErr = new StringWriter())
      {
        var code = await PhotosCli.RunAsync(new[] { "docs", $"--out={outB}" }, new DummyCredentials(), TextReader.Null, textOut, textErr);
        Require(code == 0 && textOut.ToString().Contains("openapi/photos.json", StringComparison.Ordinal),
            $"minnex-photos docs --out=<dir> must exit 0; got {code}: {textErr}");
      }

      var expectedFiles = new[]
      {
        Path.Combine("openapi", "photos.json"),
        "capabilities.md",
        "cli.md",
        "mcp.md",
        "permissions.md",
      };

      foreach (var rel in expectedFiles)
      {
        var bytesA = await File.ReadAllBytesAsync(Path.Combine(outA, rel));
        var bytesB = await File.ReadAllBytesAsync(Path.Combine(outB, rel));
        Require(bytesA.Length > 100, $"Generated file '{rel}' must be non-empty.");
        Require(!(bytesA.Length >= 3 && bytesA[0] == 0xEF && bytesA[1] == 0xBB && bytesA[2] == 0xBF),
            $"Generated file '{rel}' must be UTF-8 without BOM.");
        Require(!Encoding.UTF8.GetString(bytesA).Contains('\r', StringComparison.Ordinal),
            $"Generated file '{rel}' must use LF line endings.");
        var hashA = Convert.ToHexString(SHA256.HashData(bytesA));
        var hashB = Convert.ToHexString(SHA256.HashData(bytesB));
        Require(hashA == hashB, $"Generated file '{rel}' must be deterministic across runs ({hashA} != {hashB}).");
      }

      var allCapabilities = PhotoCapabilities.Definitions().All;
      var openApi = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(outA, "openapi", "photos.json")))!.AsObject();
      var paths = openApi["paths"]!.AsObject();
      Require(paths.Count == allCapabilities.Count,
          $"openapi/photos.json paths count ({paths.Count}) must match registered capabilities ({allCapabilities.Count}).");

      var capabilitiesMd = await File.ReadAllTextAsync(Path.Combine(outA, "capabilities.md"));
      var cliMd = await File.ReadAllTextAsync(Path.Combine(outA, "cli.md"));
      var mcpMd = await File.ReadAllTextAsync(Path.Combine(outA, "mcp.md"));
      var permissionsMd = await File.ReadAllTextAsync(Path.Combine(outA, "permissions.md"));

      foreach (var cap in allCapabilities)
      {
        var pathObj = paths[$"/api/v1/{cap.Id}"]!.AsObject();
        Require(pathObj["post"]?["x-permissions"]?[0]?.GetValue<string>() == cap.PermissionGroup,
            $"openapi/photos.json must include x-permissions [{cap.PermissionGroup}] on POST /api/v1/{cap.Id}.");
        if (!cap.Write)
        {
          Require(pathObj["get"] is JsonObject, $"Read capability '{cap.Id}' must include GET operation in openapi/photos.json.");
        }

        Require(capabilitiesMd.Contains($"### `{cap.Id}`", StringComparison.Ordinal)
            && capabilitiesMd.Contains($"`{cap.ToolName}`", StringComparison.Ordinal),
            $"capabilities.md must include '{cap.Id}' and '{cap.ToolName}'.");
        Require(mcpMd.Contains($"`{cap.ToolName}`", StringComparison.Ordinal)
            && mcpMd.Contains($"`{cap.Id}`", StringComparison.Ordinal),
            $"mcp.md must include '{cap.ToolName}' and '{cap.Id}'.");
        Require(permissionsMd.Contains($"`{cap.Id}`", StringComparison.Ordinal),
            $"permissions.md must include '{cap.Id}'.");
      }

      foreach (var (cmd, use, _) in PhotosCli.Commands)
      {
        Require(cliMd.Contains($"### `minnex-photos {cmd}`", StringComparison.Ordinal)
            && cliMd.Contains($"minnex-photos {use}", StringComparison.Ordinal),
            $"cli.md must include command '{cmd}' and usage '{use}'.");
      }

      // NEGATIVE CASES:
      // 1. Missing --out or --out on wrong command exits with usage code 2.
      using (var errWriter = new StringWriter())
      {
        var missingOut = await PhotosCli.RunAsync(new[] { "docs" }, new DummyCredentials(), TextReader.Null, TextWriter.Null, errWriter);
        Require(missingOut == 2, $"minnex-photos docs without --out must exit 2; got {missingOut}.");
        var wrongCmdOut = await PhotosCli.RunAsync(new[] { "about", "--out", outA }, new DummyCredentials(), TextReader.Null, TextWriter.Null, errWriter);
        Require(wrongCmdOut == 2, $"minnex-photos about --out must exit 2; got {wrongCmdOut}.");
      }

      // 2. --out pointing to a regular file exits with code 1.
      var existingFile = Path.Combine(tempRoot, "not-a-dir.txt");
      await File.WriteAllTextAsync(existingFile, "occupied");
      using (var fileJsonOut = new StringWriter())
      {
        var badTarget = await PhotosCli.RunAsync(new[] { "docs", "--out", existingFile, "--json" }, new DummyCredentials(), TextReader.Null, fileJsonOut, TextWriter.Null);
        Require(badTarget == 1 && JsonNode.Parse(fileJsonOut.ToString())?["error"]?["code"]?.GetValue<string>() == "docs_generation_failed",
            $"docs --out <existingFile> must exit 1 with docs_generation_failed; got {badTarget} {fileJsonOut}.");
      }

      // 3. Omitting a registered capability from capabilities.md causes VerifyGeneratedOutput to fail loudly.
      var tamperedCapDir = Path.Combine(tempRoot, "tampered-cap");
      SurfacesDocsGenerator.Generate(tamperedCapDir);
      var capMdPath = Path.Combine(tamperedCapDir, "capabilities.md");
      await File.WriteAllTextAsync(
          capMdPath,
          (await File.ReadAllTextAsync(capMdPath)).Replace("### `photos.summaries.get`", "### `photos.removed.entry`", StringComparison.Ordinal));
      ExpectThrowsContaining<InvalidOperationException>(
          () => SurfacesDocsGenerator.VerifyGeneratedOutput(tamperedCapDir, allCapabilities, PhotosCli.Commands),
          "photos.summaries.get",
          "VerifyGeneratedOutput must fail when a registered capability is missing from capabilities.md.");

      // 4. Omitting a CLI command from cli.md causes VerifyGeneratedOutput to fail loudly.
      var tamperedCliDir = Path.Combine(tempRoot, "tampered-cli");
      SurfacesDocsGenerator.Generate(tamperedCliDir);
      var cliMdPath = Path.Combine(tamperedCliDir, "cli.md");
      await File.WriteAllTextAsync(
          cliMdPath,
          (await File.ReadAllTextAsync(cliMdPath)).Replace("### `minnex-photos doctor`", "### `minnex-photos omitted`", StringComparison.Ordinal));
      ExpectThrowsContaining<InvalidOperationException>(
          () => SurfacesDocsGenerator.VerifyGeneratedOutput(tamperedCliDir, allCapabilities, PhotosCli.Commands),
          "doctor",
          "VerifyGeneratedOutput must fail when a CLI command is missing from cli.md.");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(tempRoot);
    }
  }

  private static async Task VerifyOfflineScalarApiDocsAndCspAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.AddItem("d1", "2024/06/one.jpg", "2024-06-01T10:00:00");
    var apps = Directory.CreateTempSubdirectory("minnex-scalar-apps-").FullName;
    var state = new Dictionary<string, string> { ["MINNEX_TEST_REQUEST_GUARD"] = "1", ["MINNEX_APPS_DIR"] = apps };
    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot, environment: state);
    var engine = sidecar.Http.BaseAddress!;
    var authority = engine.GetLeftPart(UriPartial.Authority);
    var record = await WaitForRecordAsync(apps);
    var token = (await File.ReadAllTextAsync(record.Running!.TokenFile!)).Trim();
    using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = engine };

    try
    {
      // NEGATIVE CASES: unauthenticated requests and bearer-on-app-route requests are rejected with 401.
      using (var unauthDocs = await http.GetAsync("/api/docs"))
      {
        Require(unauthDocs.StatusCode == HttpStatusCode.Unauthorized,
            $"Unauthenticated GET /api/docs must return 401; got {unauthDocs.StatusCode}.");
      }

      using (var unauthSpec = await http.GetAsync("/api/app/surfaces-openapi.json"))
      {
        Require(unauthSpec.StatusCode == HttpStatusCode.Unauthorized,
            $"Unauthenticated GET /api/app/surfaces-openapi.json must return 401; got {unauthSpec.StatusCode}.");
      }

      using (var bearerSpecReq = new HttpRequestMessage(HttpMethod.Get, "/api/app/surfaces-openapi.json"))
      {
        bearerSpecReq.Headers.Authorization = new("Bearer", token);
        using var bearerSpecResp = await http.SendAsync(bearerSpecReq);
        Require(bearerSpecResp.StatusCode == HttpStatusCode.Unauthorized,
            $"Bearer token must not open cookie-authenticated /api/app/surfaces-openapi.json; got {bearerSpecResp.StatusCode}.");
      }

      // POSITIVE CASE: Cookie-authenticated GET /api/docs serves strict self-only CSP and zero remote URLs.
      using (var docsReq = new HttpRequestMessage(HttpMethod.Get, "/api/docs"))
      {
        docsReq.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");
        docsReq.Headers.Add("Accept", "text/html");
        using var docsResp = await http.SendAsync(docsReq);
        var html = await docsResp.Content.ReadAsStringAsync();
        Require(docsResp.StatusCode == HttpStatusCode.OK
            && docsResp.Content.Headers.ContentType?.MediaType == "text/html",
            $"Authenticated GET /api/docs must return 200 text/html; got {docsResp.StatusCode}.");

        var csp = string.Join("; ", docsResp.Headers.GetValues("Content-Security-Policy"));
        Require(csp.Contains("default-src 'self'", StringComparison.Ordinal)
            && csp.Contains("script-src 'self'", StringComparison.Ordinal)
            && csp.Contains("font-src 'self'", StringComparison.Ordinal)
            && csp.Contains("connect-src 'self'", StringComparison.Ordinal)
            && !csp.Contains("https:", StringComparison.OrdinalIgnoreCase)
            && !csp.Contains("http:", StringComparison.OrdinalIgnoreCase)
            && !csp.Contains("unsafe-eval", StringComparison.OrdinalIgnoreCase),
            $"GET /api/docs CSP must enforce strict self-only origins without external hosts or unsafe-eval; got: {csp}");

        // Negative check: zero remote http:// or https:// URLs exist anywhere in the served HTML.
        Require(!Regex.IsMatch(html, "https?://", RegexOptions.IgnoreCase),
            $"GET /api/docs HTML must contain zero remote URLs; got:\n{html}");
        Require(!Regex.IsMatch(html, "<script(?![^>]*\\bsrc=)", RegexOptions.IgnoreCase),
            "GET /api/docs HTML must contain zero inline <script> blocks so script-src 'self' holds without unsafe-inline.");
        Require(html.Contains("<base href=\"/\">", StringComparison.Ordinal)
            && html.Contains("src=\"api/docs/scalar.js\"", StringComparison.Ordinal)
            && html.Contains("src=\"api/docs/init.js\"", StringComparison.Ordinal),
            "GET /api/docs HTML must load local scalar.js and init.js assets.");
        Require(html.Contains("#faf8f3", StringComparison.OrdinalIgnoreCase)
            && html.Contains("#f5f0e4", StringComparison.OrdinalIgnoreCase)
            && html.Contains("#131110", StringComparison.OrdinalIgnoreCase)
            && html.Contains("#1b1816", StringComparison.OrdinalIgnoreCase),
            "GET /api/docs must apply Minnex warm parchment (#f5f0e4/#faf8f3) and dark espresso (#131110/#1b1816) theme tokens.");
      }

      // Bundled Scalar 1.86.2 standalone script supports ETag / 304 revalidation and initializer script loads cleanly from local origin.
      string? scalarEtag;
      using (var scalarReq = new HttpRequestMessage(HttpMethod.Get, "/api/docs/scalar.js"))
      {
        scalarReq.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");
        using var scalarResp = await http.SendAsync(scalarReq);
        var js = await scalarResp.Content.ReadAsStringAsync();
        scalarEtag = scalarResp.Headers.ETag?.Tag;
        Require(scalarResp.StatusCode == HttpStatusCode.OK
            && scalarResp.Content.Headers.ContentType?.MediaType == "text/javascript"
            && !string.IsNullOrWhiteSpace(scalarEtag)
            && js.Length > 1_000_000
            && js.Contains("createApiReference", StringComparison.Ordinal),
            $"GET /api/docs/scalar.js must serve bundled @scalar/api-reference 1.86.2 standalone.js with ETag; got {scalarResp.StatusCode} ({js.Length} chars, ETag={scalarEtag}).");
      }

      using (var cachedReq = new HttpRequestMessage(HttpMethod.Get, "/api/docs/scalar.js"))
      {
        cachedReq.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");
        cachedReq.Headers.TryAddWithoutValidation("If-None-Match", scalarEtag!);
        using var cachedResp = await http.SendAsync(cachedReq);
        var cachedBody = await cachedResp.Content.ReadAsByteArrayAsync();
        Require(cachedResp.StatusCode == HttpStatusCode.NotModified && cachedBody.Length == 0,
            $"GET /api/docs/scalar.js with matching If-None-Match must return 304 Not Modified with empty body; got {cachedResp.StatusCode} ({cachedBody.Length} bytes).");
      }

      using (var initReq = new HttpRequestMessage(HttpMethod.Get, "/api/docs/init.js"))
      {
        initReq.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");
        using var initResp = await http.SendAsync(initReq);
        var initJs = await initResp.Content.ReadAsStringAsync();
        Require(initResp.StatusCode == HttpStatusCode.OK
            && initJs.Contains("telemetry: false", StringComparison.Ordinal)
            && initJs.Contains("withDefaultFonts: false", StringComparison.Ordinal)
            && initJs.Contains("api/app/surfaces-openapi.json", StringComparison.Ordinal)
            && initJs.Contains("Local API Reference bundle is unavailable", StringComparison.Ordinal)
            && !Regex.IsMatch(initJs, "https?://", RegexOptions.IgnoreCase),
            $"GET /api/docs/init.js must disable telemetry/default fonts, include bundle-unavailable fallback, and contain zero remote URLs; got:\n{initJs}");
      }

      // Cookie-authenticated spec endpoint /api/app/surfaces-openapi.json lists all capabilities with domain tags and x-permissions.
      using (var specReq = new HttpRequestMessage(HttpMethod.Get, "/api/app/surfaces-openapi.json"))
      {
        specReq.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");
        using var specResp = await http.SendAsync(specReq);
        var specText = await specResp.Content.ReadAsStringAsync();
        var spec = JsonNode.Parse(specText)!.AsObject();
        var allCaps = PhotoCapabilities.Definitions().All;
        Require(specResp.StatusCode == HttpStatusCode.OK
            && spec["openapi"]?.GetValue<string>() == "3.1.0"
            && spec["paths"]!.AsObject().Count == allCaps.Count,
            $"GET /api/app/surfaces-openapi.json must return all {allCaps.Count} capabilities.");
        foreach (var tagObj in spec["tags"]!.AsArray().OfType<JsonObject>())
        {
          var desc = tagObj["description"]?.GetValue<string>() ?? string.Empty;
          Require(!desc.EndsWith(" operations.", StringComparison.Ordinal),
              $"Tag '{tagObj["name"]}' must have a dedicated domain description; got '{desc}'.");
        }
      }

      // Subpath /photos/ mount preserves base href and OpenAPI server URL.
      using (var subDocsReq = new HttpRequestMessage(HttpMethod.Get, "/photos/api/docs"))
      {
        subDocsReq.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");
        using var subDocsResp = await http.SendAsync(subDocsReq);
        var subHtml = await subDocsResp.Content.ReadAsStringAsync();
        Require(subDocsResp.StatusCode == HttpStatusCode.OK && subHtml.Contains("<base href=\"/photos/\">", StringComparison.Ordinal),
            $"Subpath /photos/api/docs must inject <base href=\"/photos/\">; got {subDocsResp.StatusCode}.");
      }
    }
    finally
    {
      try
      {
        using var quit = new HttpRequestMessage(HttpMethod.Post, "/api/app/runtime/shutdown")
        {
          Content = new StringContent("""{"reason":"scalar-docs-tests"}""", Encoding.UTF8, "application/json"),
        };
        quit.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");
        quit.Headers.Add("Origin", authority);
        using var _ = await http.SendAsync(quit);
      }
      catch
      {
      }

      await sidecar.StopAsync();
      TestFileSystem.DeleteDirectoryWithRetry(apps);
    }
  }

  private static async Task<AppRecord> WaitForRecordAsync(string apps)
  {
    var deadline = Stopwatch.StartNew();
    while (true)
    {
      if (AppRecord.Read("photos", apps) is { Running: not null } record)
      {
        return record;
      }

      if (deadline.Elapsed > TimeSpan.FromSeconds(30))
      {
        throw new InvalidOperationException("The engine wrote no app record.");
      }

      await Task.Delay(50);
    }
  }

  private static void ExpectThrowsContaining<TException>(Action action, string expectedSubstring, string message)
      where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException ex) when (ex.Message.Contains(expectedSubstring, StringComparison.Ordinal))
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
