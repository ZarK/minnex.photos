using System.Net;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// The engine as the app's host (AM20): it serves the app's files with the content security policy
/// and every view's address as the app's page, keeps unknown API paths as JSON errors, lists the
/// folders of its own computer, and lets another computer in only with the access key.
/// </summary>
internal static class AppHostingTests
{
  public static async Task RunAsync()
  {
    await ServesTheAppNextToTheApiAsync();
    await SubpathRoutingAndForwardedPrefixValidationAsync();
    await OtherComputersNeedTheAccessKeyAsync();
    await TheAccessKeyStaysOutOfTheOutputAsync();
    AccessKeysPersistAndCanBeRenewed();
    TheHostWatchesNoConfigurationFile();
    await ARenewedKeyStopsTheOldOneOnARunningEngineAsync();
    Console.WriteLine("App hosting tests passed.");
  }

  private static void TheHostWatchesNoConfigurationFile()
  {
    var builder = EngineHost.CreateBuilder([]);
    var sources = ((IConfigurationBuilder)builder.Configuration).Sources.OfType<FileConfigurationSource>().ToArray();
    Require(sources.Length > 0, "The host reads its configuration files, so this test looks at the right sources.");
    Require(sources.All(source => !source.ReloadOnChange), "No configuration file is watched: a rename in the working directory must not be able to end the engine.");
  }

  private static async Task ServesTheAppNextToTheApiAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.AddItem("h1", "2024/a.jpg", "2024-04-01T12:00:00");
    var appRoot = Path.Combine(Path.GetTempPath(), $"minnex-app-{Guid.NewGuid():N}");
    Directory.CreateDirectory(Path.Combine(appRoot, "shell"));
    File.WriteAllText(Path.Combine(appRoot, "index.html"), "<!doctype html><title>app</title>");
    File.WriteAllText(Path.Combine(appRoot, "shell", "shell.mjs"), "export const shell = 1;");
    var browsed = Path.Combine(appRoot, "browse");
    Directory.CreateDirectory(Path.Combine(browsed, "Summer"));
    Directory.CreateDirectory(Path.Combine(browsed, ".cache"));
    try
    {
      using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot, environment: new Dictionary<string, string> { ["MINNEX_APP_ROOT"] = appRoot });
      var http = sidecar.Http;

      using var page = await http.GetAsync("/");
      Require(page.StatusCode == HttpStatusCode.OK && (await page.Content.ReadAsStringAsync()).Contains("<title>app</title>", StringComparison.Ordinal), "The engine serves the app's page at /.");
      Require(page.Headers.TryGetValues("Content-Security-Policy", out var policy) && policy.Single() == AppHosting.ContentSecurityPolicy, "The app's page carries the content security policy.");

      using var module = await http.GetAsync("/shell/shell.mjs");
      Require(module.Content.Headers.ContentType?.MediaType == "text/javascript", $"Modules are served as JavaScript; got {module.Content.Headers.ContentType}.");

      using var view = await http.GetAsync("/people/person_1");
      Require(view.StatusCode == HttpStatusCode.OK && (await view.Content.ReadAsStringAsync()).Contains("<title>app</title>", StringComparison.Ordinal), "A view's address answers with the app's page.");

      using var missingFile = await http.GetAsync("/shell/missing.mjs");
      Require(missingFile.StatusCode == HttpStatusCode.NotFound, "A missing file of the app is a 404, not the page.");

      using var unknownApi = await http.GetAsync("/api/app/no-such-route");
      var error = JsonNode.Parse(await unknownApi.Content.ReadAsStringAsync())!["error"]!;
      Require(unknownApi.StatusCode == HttpStatusCode.NotFound && error["code"]!.GetValue<string>() == "not_found", "Unknown API paths stay JSON errors.");

      var roots = JsonNode.Parse(await http.GetStringAsync("/api/app/host/folders"))!;
      Require(roots["folders"]!.AsArray().Count > 0, "The folder browser starts at the computer's roots.");
      Require(roots["platform"]!.GetValue<string>() is "windows" or "macos" or "linux", "The folder browser reports the host platform.");
      var home = JsonNode.Parse(await http.GetStringAsync("/api/app/host/folders?path=~"))!;
      var reportedHome = roots["home"]?.GetValue<string>();
      if (!string.IsNullOrWhiteSpace(reportedHome) && Directory.Exists(reportedHome))
      {
        Require(home["path"]!.GetValue<string>() == Path.GetFullPath(reportedHome), "path=~ resolves to the engine host's home directory.");
        Require(home["home"]!.GetValue<string>() == reportedHome, "The response carries the home directory path.");
      }
      Require(home["platform"]!.GetValue<string>() == roots["platform"]!.GetValue<string>(), "path=~ carries the host platform.");
      Require(home["systemChooser"] is not null, "path=~ reports systemChooser availability.");
      var inside = JsonNode.Parse(await http.GetStringAsync($"/api/app/host/folders?path={Uri.EscapeDataString(browsed)}"))!;
      var names = inside["folders"]!.AsArray().Select(folder => folder!["name"]!.GetValue<string>()).ToArray();
      Require(names.SequenceEqual(new[] { "Summer" }), $"The folder browser lists the visible folders; got {string.Join(", ", names)}.");
      Require(inside["parent"]!.GetValue<string>() == Path.GetFullPath(appRoot), "A listing names its parent folder.");
      using var nowhere = await http.GetAsync($"/api/app/host/folders?path={Uri.EscapeDataString(Path.Combine(browsed, "gone"))}");
      Require(nowhere.StatusCode == HttpStatusCode.NotFound, "A folder that does not exist is a 404.");
    }
    finally
    {
      Directory.Delete(appRoot, recursive: true);
    }
  }

  private static async Task SubpathRoutingAndForwardedPrefixValidationAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.AddItem("h1", "2024/a.jpg", "2024-04-01T12:00:00");
    var appRoot = Path.Combine(Path.GetTempPath(), $"minnex-subpath-{Guid.NewGuid():N}");
    Directory.CreateDirectory(Path.Combine(appRoot, "shell"));
    File.WriteAllText(Path.Combine(appRoot, "index.html"), "<!doctype html><html lang=\"en\"><head><title>app</title></head><body></body></html>");
    File.WriteAllText(Path.Combine(appRoot, "shell", "shell.mjs"), "export const shell = 1;");
    File.WriteAllText(Path.Combine(appRoot, "manifest.webmanifest"), """{"name":"Minnex Photos","start_url":"./","scope":"./","display":"standalone"}""");
    try
    {
      using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot, environment: new Dictionary<string, string> { ["MINNEX_APP_ROOT"] = appRoot });
      using var noRedirect = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = sidecar.Http.BaseAddress };

      using var bare = await noRedirect.GetAsync("/photos");
      Require(bare.StatusCode == HttpStatusCode.Redirect && bare.Headers.Location?.ToString() == "/photos/", $"GET /photos redirects to /photos/; got {bare.StatusCode} {bare.Headers.Location}.");

      using var rootPage = await noRedirect.GetAsync("/");
      var rootHtml = await rootPage.Content.ReadAsStringAsync();
      Require(rootPage.StatusCode == HttpStatusCode.OK && rootHtml.Contains("<base href=\"/\">", StringComparison.Ordinal), $"Root index injects <base href=\"/\">; got:\n{rootHtml}");

      using var subpathPage = await noRedirect.GetAsync("/photos/");
      var subpathHtml = await subpathPage.Content.ReadAsStringAsync();
      Require(subpathPage.StatusCode == HttpStatusCode.OK && subpathHtml.Contains("<base href=\"/photos/\">", StringComparison.Ordinal), $"Subpath index injects <base href=\"/photos/\">; got:\n{subpathHtml}");
      Require(subpathPage.Headers.TryGetValues("Content-Security-Policy", out var csp) && csp.Single() == AppHosting.ContentSecurityPolicy, "Subpath index carries the content security policy.");

      using var deepSpa = await noRedirect.GetAsync("/photos/people/person_1");
      var deepHtml = await deepSpa.Content.ReadAsStringAsync();
      Require(deepSpa.StatusCode == HttpStatusCode.OK && deepHtml.Contains("<base href=\"/photos/\">", StringComparison.Ordinal), "Deep SPA routes under /photos/ serve index.html with <base href=\"/photos/\">.");

      using var module = await noRedirect.GetAsync("/photos/shell/shell.mjs");
      Require(module.StatusCode == HttpStatusCode.OK && module.Content.Headers.ContentType?.MediaType == "text/javascript", "Subpath serves JS modules.");

      using var manifest = await noRedirect.GetAsync("/photos/manifest.webmanifest");
      Require(manifest.StatusCode == HttpStatusCode.OK && manifest.Content.Headers.ContentType?.MediaType == "application/manifest+json", $"Subpath serves manifest.webmanifest; got {manifest.StatusCode} {manifest.Content.Headers.ContentType}.");

      using var health = await noRedirect.GetAsync("/photos/api/app/health");
      Require(health.StatusCode == HttpStatusCode.OK, "Subpath serves /photos/api/app/health.");

      using var unknownApi = await noRedirect.GetAsync("/photos/api/app/no-such-route");
      var unknownJson = JsonNode.Parse(await unknownApi.Content.ReadAsStringAsync())!["error"]!;
      Require(unknownApi.StatusCode == HttpStatusCode.NotFound && unknownJson["code"]!.GetValue<string>() == "not_found", "Unknown subpath API paths return JSON 404.");

      // Reverse proxy loopback forwarding with X-Forwarded-Prefix: /photos.
      using var proxiedReq = new HttpRequestMessage(HttpMethod.Get, "/");
      proxiedReq.Headers.Add(AppHosting.ForwardedPrefixHeader, "/photos");
      using var proxiedPage = await noRedirect.SendAsync(proxiedReq);
      var proxiedHtml = await proxiedPage.Content.ReadAsStringAsync();
      Require(proxiedPage.StatusCode == HttpStatusCode.OK && proxiedHtml.Contains("<base href=\"/photos/\">", StringComparison.Ordinal), "Loopback X-Forwarded-Prefix: /photos injects <base href=\"/photos/\">.");

      using var proxiedApiReq = new HttpRequestMessage(HttpMethod.Get, "/api/app/health");
      proxiedApiReq.Headers.Add(AppHosting.ForwardedPrefixHeader, "/photos");
      using var proxiedApi = await noRedirect.SendAsync(proxiedApiReq);
      Require(proxiedApi.StatusCode == HttpStatusCode.OK, "Loopback X-Forwarded-Prefix: /photos routes /api/app/health.");

      using var proxiedItemReq = new HttpRequestMessage(HttpMethod.Get, "/api/app/minnex-items");
      proxiedItemReq.Headers.Add(AppHosting.ForwardedPrefixHeader, "/photos");
      using var proxiedItem = await noRedirect.SendAsync(proxiedItemReq);
      var itemBody = JsonNode.Parse(await proxiedItem.Content.ReadAsStringAsync())!;
      var contentUrl = itemBody["items"]?[0]?["contentUrl"]?.GetValue<string>();
      Require(proxiedItem.StatusCode == HttpStatusCode.OK && contentUrl is not null && contentUrl.StartsWith("/photos/api/app/minnex-items/", StringComparison.Ordinal),
          $"Proxied item response returns /photos-prefixed origin-relative URLs; got {proxiedItem.StatusCode} {itemBody.ToJsonString()}.");

      // Forged/malformed X-Forwarded-Prefix values must fail loudly with 400.
      foreach (var badPrefix in new[] { "/admin", "/photos/../admin", "//evil.example", "http://evil.example/photos", "", "/photos, /admin" })
      {
        using var badReq = new HttpRequestMessage(HttpMethod.Get, "/api/app/health");
        badReq.Headers.Add(AppHosting.ForwardedPrefixHeader, badPrefix);
        using var badRes = await noRedirect.SendAsync(badReq);
        var badErr = JsonNode.Parse(await badRes.Content.ReadAsStringAsync())!["error"]!;
        Require(badRes.StatusCode == HttpStatusCode.BadRequest && badErr["code"]!.GetValue<string>() == "invalid_forwarded_prefix",
            $"Malformed X-Forwarded-Prefix '{badPrefix}' must be rejected with 400 invalid_forwarded_prefix; got {badRes.StatusCode}.");
      }

      // Non-loopback X-Forwarded-Prefix must fail loudly with 403, and /photos access-key cookies must scope to Path=/photos/.
      var nonLoopbackForwarded = await RunWithGatewayAsync(null, IPAddress.Parse("192.168.1.20"), "/api/app/health", forwardedPrefix: "/photos");
      Require(nonLoopbackForwarded.StatusCode == StatusCodes.Status403Forbidden, $"Non-loopback X-Forwarded-Prefix must return 403; got {nonLoopbackForwarded.StatusCode}.");

      var keyDir = Path.Combine(Path.GetTempPath(), $"minnex-key-subpath-{Guid.NewGuid():N}");
      Directory.CreateDirectory(keyDir);
      try
      {
        var key = AccessKey.LoadOrCreate(new MemoryCredentialStore(), keyDir);
        var link = await RunWithGatewayAsync(key, IPAddress.Parse("192.168.1.20"), "/photos/people", query: $"?key={key.Text}&tab=faces");
        Require(link.StatusCode == StatusCodes.Status302Found && link.Headers.Location.ToString() == "/photos/people?tab=faces",
            $"Subpath key link redirects inside /photos; got {link.StatusCode} {link.Headers.Location}.");
        var setCookie = link.Headers.SetCookie.ToString();
        Require(setCookie.Contains("path=/photos/", StringComparison.OrdinalIgnoreCase), $"Subpath access-key cookie must scope to Path=/photos/; got {setCookie}.");
      }
      finally
      {
        Directory.Delete(keyDir, recursive: true);
      }
    }
    finally
    {
      Directory.Delete(appRoot, recursive: true);
    }
  }

  private static async Task<HttpResponse> RunWithGatewayAsync(AccessKey? key, IPAddress remote, string path, string query = "", string? forwardedPrefix = null)
  {
    var services = new ServiceCollection().AddLogging().BuildServiceProvider();
    var builder = new ApplicationBuilder(services);
    builder.UseGatewayPathBase();
    builder.UseAccessKey(key);
    builder.Run(context =>
    {
      context.Response.StatusCode = StatusCodes.Status200OK;
      return Task.CompletedTask;
    });
    var context = new DefaultHttpContext { RequestServices = services };
    context.Connection.RemoteIpAddress = remote;
    context.Request.Method = HttpMethods.Get;
    context.Request.Path = path;
    context.Request.QueryString = new QueryString(query.Length > 0 ? query : null);
    if (forwardedPrefix is not null)
    {
      context.Request.Headers[AppHosting.ForwardedPrefixHeader] = forwardedPrefix;
    }

    context.Response.Body = new MemoryStream();
    await builder.Build()(context);
    return context.Response;
  }

  /// <summary>
  /// With network serving on, a device opens the link with the key in its query. The engine's output, which the
  /// desktop app and logs keep, never holds the key: not when it starts, and not for the requests it answers.
  /// </summary>
  private static async Task TheAccessKeyStaysOutOfTheOutputAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var appRoot = Path.Combine(Path.GetTempPath(), $"minnex-app-{Guid.NewGuid():N}");
    Directory.CreateDirectory(appRoot);
    File.WriteAllText(Path.Combine(appRoot, "index.html"), "<!doctype html><title>app</title>");
    try
    {
      // A key an earlier engine kept in the library folder moves into the credential store (here the test host's own).
      var keyFile = Path.Combine(IntentSidecarProcess.LibraryFolderOf(library.DatabasePath), AccessKey.FileName);
      var key = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
      File.WriteAllText(keyFile, key);
      using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot, environment: new Dictionary<string, string>
      {
        ["MINNEX_APP_ROOT"] = appRoot,
        ["MINNEX_ALLOW_EXTERNAL_BINDING"] = "1",
      });
      Require(!File.Exists(keyFile), "The key file in the library folder is gone once the key is in the credential store.");
      using var page = await sidecar.Http.GetAsync($"/?{AccessKey.QueryName}={key}");
      Require(page.StatusCode == HttpStatusCode.OK, $"The link opens the app; got {(int)page.StatusCode}.");
      using var view = await sidecar.Http.GetAsync($"/people?{AccessKey.QueryName}={key}&tab=faces");
      using var api = await sidecar.Http.GetAsync($"/api/app/health?{AccessKey.QueryName}={key}");
      using var missing = await sidecar.Http.GetAsync($"/api/app/no-such-route?{AccessKey.QueryName}={key}");
      await sidecar.StopAsync();
      Require(sidecar.Output.Length > 0 && !sidecar.Output.Contains(key, StringComparison.Ordinal), $"The engine's output holds no access key:\n{sidecar.Output}");
    }
    finally
    {
      Directory.Delete(appRoot, recursive: true);
    }
  }

  private static async Task OtherComputersNeedTheAccessKeyAsync()
  {
    var directory = Path.Combine(Path.GetTempPath(), $"minnex-key-{Guid.NewGuid():N}");
    Directory.CreateDirectory(directory);
    try
    {
      var key = AccessKey.LoadOrCreate(new MemoryCredentialStore(), directory);

      var fromLoopback = await RunAsync(key, IPAddress.Loopback, "/api/app/health");
      Require(fromLoopback.StatusCode == StatusCodes.Status200OK, "The engine's own computer needs no key.");

      var off = await RunAsync((AccessKey?)null, IPAddress.Parse("192.168.1.20"), "/api/app/health");
      Require(off.StatusCode == StatusCodes.Status403Forbidden, "With network serving off, another computer is refused.");

      var without = await RunAsync(key, IPAddress.Parse("192.168.1.20"), "/api/app/health");
      Require(without.StatusCode == StatusCodes.Status401Unauthorized, "Another computer without the key is refused.");

      var wrong = await RunAsync(key, IPAddress.Parse("192.168.1.20"), "/", query: "?key=not-the-key");
      Require(wrong.StatusCode == StatusCodes.Status401Unauthorized, "A wrong key is refused.");

      var link = await RunAsync(key, IPAddress.Parse("192.168.1.20"), "/people", query: $"?key={key.Text}&tab=faces");
      Require(link.StatusCode == StatusCodes.Status302Found && link.Headers.Location.ToString() == "/people?tab=faces", $"The key link sets the cookie and drops the key from the address; got {link.StatusCode} {link.Headers.Location}.");
      var cookie = link.Headers.SetCookie.ToString();
      Require(cookie.Contains($"{AccessKey.CookieName}={key.Text}", StringComparison.Ordinal) && cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase) && cookie.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase), $"The cookie is HttpOnly and SameSite=Strict: {cookie}.");

      var withCookie = await RunAsync(key, IPAddress.Parse("192.168.1.20"), "/api/app/health", cookie: key.Text);
      Require(withCookie.StatusCode == StatusCodes.Status200OK, "The cookie lets the device in.");

      var withBearer = await RunAsync(key, IPAddress.Parse("::ffff:192.168.1.20"), "/api/app/health", bearer: key.Text);
      Require(withBearer.StatusCode == StatusCodes.Status200OK, "API clients send the key as a bearer token.");
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  private static void AccessKeysPersistAndCanBeRenewed()
  {
    var directory = Path.Combine(Path.GetTempPath(), $"minnex-key-{Guid.NewGuid():N}");
    var other = Path.Combine(Path.GetTempPath(), $"minnex-key-{Guid.NewGuid():N}");
    Directory.CreateDirectory(directory);
    try
    {
      var store = new MemoryCredentialStore();
      Require(AccessKey.Find(store, directory) is null, "A library without a key has none to show.");
      var first = AccessKey.LoadOrCreate(store, directory);
      Require(first.Text.Length >= 40, "A key carries 32 random bytes.");
      Require(!File.Exists(Path.Combine(directory, AccessKey.FileName)), "The key is not written into the library folder.");
      Require(AccessKey.LoadOrCreate(store, directory).Text == first.Text, "The key persists across starts.");
      Require(AccessKey.Find(store, directory)?.Text == first.Text, "The key can be shown.");
      Require(AccessKey.LoadOrCreate(store, other).Text != first.Text, "Another library folder has a key of its own.");
      var renewed = AccessKey.Renew(store, directory);
      Require(renewed.Text != first.Text && AccessKey.LoadOrCreate(store, directory).Text == renewed.Text, "Renewing replaces the key.");

      var moved = Path.Combine(Path.GetTempPath(), $"minnex-key-{Guid.NewGuid():N}");
      Directory.CreateDirectory(moved);
      var old = new string('k', 43);
      File.WriteAllText(Path.Combine(moved, AccessKey.FileName), old + Environment.NewLine);
      Require(AccessKey.LoadOrCreate(store, moved).Text == old, "A key from the old key file is kept, so devices that have it keep working.");
      Require(!File.Exists(Path.Combine(moved, AccessKey.FileName)), "The old key file is removed once the store holds its key.");
      Require(store.Get(AccessKey.StoreName(moved)) == old, "The store holds the old key under the library's name.");
      Directory.Delete(moved, recursive: true);
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  /// <summary>Runs the access-key gate for one request from <paramref name="remote"/>, with a handler that answers 200.</summary>
  /// <summary>
  /// A running engine reads the key again from the store, so after <c>access-key renew</c> the old key, its links and
  /// its cookies are refused, and the new key lets devices in, without a restart.
  /// </summary>
  private static async Task ARenewedKeyStopsTheOldOneOnARunningEngineAsync()
  {
    var directory = Path.Combine(Path.GetTempPath(), $"minnex-key-{Guid.NewGuid():N}");
    Directory.CreateDirectory(directory);
    try
    {
      var store = new MemoryCredentialStore();
      var old = AccessKey.LoadOrCreate(store, directory);
      var now = DateTimeOffset.UnixEpoch;
      var source = new AccessKeySource(store, directory, old, TimeSpan.FromSeconds(5), () => now);
      var other = IPAddress.Parse("192.168.1.20");
      Require((await RunAsync(source, other, "/api/app/health", cookie: old.Text)).StatusCode == StatusCodes.Status200OK, "The key the engine started with lets a device in.");

      var renewed = AccessKey.Renew(store, directory);
      now = now.AddSeconds(6);
      Require((await RunAsync(source, other, "/api/app/health", cookie: old.Text)).StatusCode == StatusCodes.Status401Unauthorized, "After a renew, the old key's cookie is refused by the running engine.");
      Require((await RunAsync(source, other, "/", query: $"?key={old.Text}")).StatusCode == StatusCodes.Status401Unauthorized, "After a renew, the old link is refused.");
      Require((await RunAsync(source, other, "/api/app/health", bearer: renewed.Text)).StatusCode == StatusCodes.Status200OK, "The new key lets a device in without a restart.");
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }

  private static Task<HttpResponse> RunAsync(AccessKeySource source, IPAddress remote, string path, string query = "", string? cookie = null, string? bearer = null) =>
      RunAsync(() => source.Current, remote, path, query, cookie, bearer);

  private static Task<HttpResponse> RunAsync(AccessKey? key, IPAddress remote, string path, string query = "", string? cookie = null, string? bearer = null) =>
      RunAsync(key is null ? null : () => key, remote, path, query, cookie, bearer);

  private static async Task<HttpResponse> RunAsync(Func<AccessKey>? key, IPAddress remote, string path, string query = "", string? cookie = null, string? bearer = null)
  {
    var services = new ServiceCollection().AddLogging().BuildServiceProvider();
    var builder = new ApplicationBuilder(services);
    builder.UseAccessKey(key);
    builder.Run(context =>
    {
      context.Response.StatusCode = StatusCodes.Status200OK;
      return Task.CompletedTask;
    });
    var context = new DefaultHttpContext { RequestServices = services };
    context.Connection.RemoteIpAddress = remote;
    context.Request.Method = HttpMethods.Get;
    context.Request.Path = path;
    context.Request.QueryString = new QueryString(query.Length > 0 ? query : null);
    context.Response.Body = new MemoryStream();
    if (cookie is not null)
    {
      context.Request.Headers.Cookie = $"{AccessKey.CookieName}={cookie}";
    }

    if (bearer is not null)
    {
      context.Request.Headers.Authorization = $"Bearer {bearer}";
    }

    await builder.Build()(context);
    return context.Response;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
