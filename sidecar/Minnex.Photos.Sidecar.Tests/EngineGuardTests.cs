using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Minnex.Photos.Sidecar;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Surfaces;

/// <summary>
/// The surfaces contract on a real engine with the request checks on: the app record and the token of a launch, the checks
/// in their order, the cookie of the app's own routes, and the `mcp` and `call` commands, which find the engine through
/// the record alone.
/// </summary>
internal static class EngineGuardTests
{
  public static async Task RunAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.AddItem("m1", "2024/03/a.jpg", "2024-03-02T09:00:00");
    var apps = Directory.CreateTempSubdirectory("minnex-guard-apps-").FullName;
    var state = new Dictionary<string, string> { ["MINNEX_TEST_REQUEST_GUARD"] = "1", ["MINNEX_APPS_DIR"] = apps };
    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot, environment: state);
    var engine = sidecar.Http.BaseAddress!;
    var record = await WaitForRecordAsync(apps);
    var token = await File.ReadAllTextAsync(record.Running!.TokenFile!);
    using var plain = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = engine };
    try
    {
      Require(record.Running.Url == engine.GetLeftPart(UriPartial.Authority) && engine.Port != 44741, $"The record names the port the OS gave; got {record.Running.Url}.");
      Require(record.Mcp is { Args: ["mcp"] } && Path.IsPathRooted(record.Executable), "The record names the program and its mcp command.");
      Require(token.Length == 43, "The token is 32 bytes in base64url.");

      var expectedVersion = EngineLaunch.Version;
      Require(Regex.IsMatch(expectedVersion, @"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$") && expectedVersion != "1.0.0",
          $"EngineLaunch.Version must be a valid non-default SemVer string, got '{expectedVersion}'.");

      var health = await SendAsync(plain, HttpMethod.Get, "/health");
      Require(health.Status == HttpStatusCode.OK && health.Body!["app"]!.GetValue<string>() == "photos" && health.Body["version"]!.GetValue<string>() == expectedVersion, $"GET /health answers without a token and reports version {expectedVersion}.");
      Require((await SendAsync(plain, HttpMethod.Get, "/health", request => request.Headers.Host = "rebind.example")).Status == HttpStatusCode.MisdirectedRequest, "Another Host gets 421, also on /health.");

      Require((await SendAsync(plain, HttpMethod.Get, "/api/v1")).Code == "unauthorized", "/api/v1 needs the token.");
      Require((await SendAsync(plain, HttpMethod.Get, "/api/v1", Cookie(token))).Code == "unauthorized", "/api/v1 never takes the cookie.");
      var listed = await SendAsync(plain, HttpMethod.Get, "/api/v1", Bearer(token));
      var listedCaps = listed.Body!["capabilities"]!.AsArray();
      Require(listedCaps.Any(capability => capability!["id"]!.GetValue<string>() == "photos.photos.search"), $"GET /api/v1 lists the capabilities; got {listed.Body.ToJsonString()}.");
      Require(listedCaps.All(capability => PhotoPermissionGroup.IsValid(capability!["permission"]?.GetValue<string>()) && !string.IsNullOrWhiteSpace(capability["tag"]?.GetValue<string>())),
          $"GET /api/v1 includes permission and tag on every capability; got {listed.Body.ToJsonString()}.");
      Require((await SendAsync(plain, HttpMethod.Get, "/api/v1/photos.nothing.unknown", Bearer(token))).Code == "unknown_capability", "An unknown id gets 404 unknown_capability.");
      Require((await SendAsync(plain, HttpMethod.Get, "/api/v1/photos.imports.start", Bearer(token))).Code == "method_not_allowed", "A write is not a GET.");
      Require((await SendAsync(plain, HttpMethod.Get, "/api/v1/photos.exports.start", Bearer(token))).Code == "method_not_allowed", "Starting an export is not a GET.");
      var openApi = await SendAsync(plain, HttpMethod.Get, "/api/v1/openapi.json", Bearer(token));
      Require(openApi.Body!["openapi"]!.GetValue<string>() == "3.1.0" && openApi.Body["paths"]!["/api/v1/photos.imports.start"]!["get"] is null, "OpenAPI is 3.1.0, with GET only for reads.");
      Require(openApi.Body["paths"]!["/api/v1/photos.exports.start"]!["get"] is null && openApi.Body["paths"]!["/api/v1/photos.exports.start"]!["post"] is not null, "OpenAPI has no GET for starting an export.");
      Require(openApi.Body["tags"] is JsonArray { Count: > 0 } topTags && topTags.All(tag => !string.IsNullOrWhiteSpace(tag?["name"]?.GetValue<string>())),
          $"OpenAPI declares top-level domain tags; got {openApi.Body["tags"]?.ToJsonString()}.");
      Require(openApi.Body["components"]?["schemas"]?["SurfaceError"] is JsonObject, "OpenAPI declares SurfaceError component schema.");
      foreach (var capability in PhotoCapabilities.Definitions().All)
      {
        var pathItem = openApi.Body["paths"]![$"/api/v1/{capability.Id}"]!.AsObject();
        var postOp = pathItem["post"]!.AsObject();
        Require(postOp["tags"]!.AsArray().Single()!.GetValue<string>() == capability.Tag, $"POST {capability.Id} has domain tag {capability.Tag}.");
        Require(postOp["x-permissions"]!.AsArray().Single()!.GetValue<string>() == capability.PermissionGroup, $"POST {capability.Id} has x-permissions [{capability.PermissionGroup}].");
        Require(postOp["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["type"]!.GetValue<string>() == "object", $"POST {capability.Id} has 200 object response schema.");
        foreach (var status in new[] { "400", "401", "403", "404" })
        {
          Require(postOp["responses"]![status]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>() == "#/components/schemas/SurfaceError",
              $"POST {capability.Id} declares {status} SurfaceError response.");
        }

        if (!capability.Write)
        {
          var getOp = pathItem["get"]!.AsObject();
          Require(getOp["tags"]!.AsArray().Single()!.GetValue<string>() == capability.Tag
              && getOp["x-permissions"]!.AsArray().Single()!.GetValue<string>() == capability.PermissionGroup
              && getOp["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["type"]!.GetValue<string>() == "object",
              $"GET {capability.Id} declares tag, x-permissions, and 200 response schema.");
          var paramNames = getOp["parameters"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
          Require(paramNames.Contains("input") && capability.Properties.All(prop => paramNames.Contains(prop.Key)),
              $"GET {capability.Id} unpacks every input property alongside 'input'; got {string.Join(", ", paramNames)}.");
        }
      }

      Require((await SendAsync(plain, HttpMethod.Post, "/api/v1/photos.summaries.get", Json("{}"), Bearer(token), Origin("http://evil.example"))).Code == "invalid_origin", "Another Origin gets 403.");
      Require((await SendAsync(plain, HttpMethod.Post, "/api/v1/photos.summaries.get", Text("{}"), Bearer(token))).Code == "unsupported_media_type", "A text body gets 415.");
      var unknownField = await SendAsync(plain, HttpMethod.Post, "/api/v1/photos.days.get", Json("""{"date":"2024-01-01","nope":1}"""), Bearer(token));
      Require(unknownField.Code == "invalid_input" && unknownField.Body!["error"]!["field"]!.GetValue<string>() == "nope", "An unknown field gets the error body.");
      var summary = await SendAsync(plain, HttpMethod.Get, "/api/v1/photos.summaries.get", Bearer(token));
      Require(summary.Status == HttpStatusCode.OK && summary.Body!["photosAndVideos"] is not null, $"A read runs with GET through the guarded routes; got {summary.Body?.ToJsonString()}.");

      Require((await SendAsync(plain, HttpMethod.Get, "/api/app/ready")).Code == "unauthorized", "The app's routes need the cookie.");
      Require((await SendAsync(plain, HttpMethod.Get, "/api/app/ready", Bearer(token))).Code == "unauthorized", "The app's routes do not take the bearer token.");
      Require((await SendAsync(plain, HttpMethod.Get, "/api/app/ready", Cookie(token))).Status == HttpStatusCode.OK, "The cookie opens the app's routes.");
      Require((await SendAsync(plain, HttpMethod.Post, "/api/app/query", Json("{}"), Cookie(token))).Code == "invalid_origin", "A change on the app's routes must have the Origin.");
      Require((await SendAsync(plain, HttpMethod.Post, "/api/app/query", Json("""{"stacks":false}"""), Cookie(token), Origin(engine.GetLeftPart(UriPartial.Authority)))).Status == HttpStatusCode.OK, "With its own Origin it runs.");

      var code = (await SendAsync(plain, HttpMethod.Post, "/api/v1/auth/code", Bearer(token))).Body!["code"]!.GetValue<string>();
      using var signIn = await plain.GetAsync($"/auth?code={code}");
      var cookie = signIn.Headers.GetValues("Set-Cookie").Single();
      Require(signIn.StatusCode == HttpStatusCode.Redirect && cookie.StartsWith($"{EngineLaunch.TokenCookie}={token}", StringComparison.Ordinal) && cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase) && cookie.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase), $"A code sets the cookie; got {signIn.StatusCode} {cookie}.");
      using var again = await plain.GetAsync($"/auth?code={code}");
      Require(again.StatusCode == HttpStatusCode.Unauthorized, "A code works one time.");

      // /auth?code=...&next=api/docs redirects strictly to api/docs while rejecting arbitrary/external next values.
      var docsCode = (await SendAsync(plain, HttpMethod.Post, "/api/v1/auth/code", Bearer(token))).Body!["code"]!.GetValue<string>();
      using var docsSignIn = await plain.GetAsync($"/auth?code={docsCode}&next=api/docs");
      var docsCookie = docsSignIn.Headers.GetValues("Set-Cookie").Single();
      Require(docsSignIn.StatusCode == HttpStatusCode.Redirect
          && docsSignIn.Headers.Location?.ToString() == "/api/docs"
          && docsCookie.StartsWith($"{EngineLaunch.TokenCookie}={token}", StringComparison.Ordinal),
          $"/auth?next=api/docs must set the cookie and redirect to /api/docs; got {docsSignIn.StatusCode} {docsSignIn.Headers.Location}.");

      foreach (var badNext in new[] { "https://evil.example", "//evil.example", "/api/docs", "../etc" })
      {
        var badCode = (await SendAsync(plain, HttpMethod.Post, "/api/v1/auth/code", Bearer(token))).Body!["code"]!.GetValue<string>();
        using var badSignIn = await plain.GetAsync($"/auth?code={badCode}&next={Uri.EscapeDataString(badNext)}");
        Require(badSignIn.StatusCode == HttpStatusCode.Redirect && badSignIn.Headers.Location?.ToString() == "/",
            $"/auth must ignore untrusted next='{badNext}' and redirect strictly to /; got {badSignIn.StatusCode} {badSignIn.Headers.Location}.");
      }

      // Subpath /photos/ preserves RequestGuard host/origin checks and scopes auth cookies to /photos/.
      var subpathHealth = await SendAsync(plain, HttpMethod.Get, "/photos/health");
      Require(subpathHealth.Status == HttpStatusCode.OK && subpathHealth.Body!["app"]!.GetValue<string>() == "photos" && subpathHealth.Body["version"]!.GetValue<string>() == expectedVersion, $"GET /photos/health answers without a token and reports version {expectedVersion}.");
      Require((await SendAsync(plain, HttpMethod.Get, "/health", request =>
      {
        request.Headers.Add(AppHosting.ForwardedPrefixHeader, "/photos");
        request.Headers.Host = "rebind.example";
      })).Status == HttpStatusCode.MisdirectedRequest, "X-Forwarded-Prefix never bypasses Host validation.");
      Require((await SendAsync(plain, HttpMethod.Post, "/api/app/query", Json("""{"stacks":false}"""), Cookie(token), Origin("http://evil.example"), request =>
      {
        request.Headers.Add(AppHosting.ForwardedPrefixHeader, "/photos");
      })).Code == "invalid_origin", "X-Forwarded-Prefix never bypasses Origin validation.");

      var subpathCode = (await SendAsync(plain, HttpMethod.Post, "/photos/api/v1/auth/code", Bearer(token))).Body!["code"]!.GetValue<string>();
      using var subpathSignIn = await plain.GetAsync($"/photos/auth?code={subpathCode}");
      var subpathCookie = subpathSignIn.Headers.GetValues("Set-Cookie").Single();
      Require(subpathSignIn.StatusCode == HttpStatusCode.Redirect
          && subpathSignIn.Headers.Location?.ToString() == "/photos/"
          && subpathCookie.Contains("path=/photos/", StringComparison.OrdinalIgnoreCase),
          $"Subpath /photos/auth scopes cookie to /photos/ and redirects to /photos/; got {subpathSignIn.StatusCode} {subpathSignIn.Headers.Location} {subpathCookie}.");

      var commands = new CommandLine(state);
      var call = await commands.RunAsync(new[] { "call", "photos.summaries.get", "{}" }, null);
      Require(call.Code == 0 && JsonNode.Parse(call.Output)!["photosAndVideos"] is not null, $"call reaches the engine through the app record; got {call.Code} {call.Output} {call.Error}.");
      var unknown = await commands.RunAsync(new[] { "call", "photos.nothing.unknown", "{}", "--json" }, null);
      Require(unknown.Code == 1 && JsonNode.Parse(unknown.Output)!["error"]!["code"]!.GetValue<string>() == "unknown_capability", $"An unknown capability exits 1 with the body; got {unknown.Code} {unknown.Output}.");
      Require((await commands.RunAsync(new[] { "no-such-command" }, null)).Code == 2, "A usage error exits 2.");
      var capabilities = await commands.RunAsync(new[] { "capabilities", "--json" }, null);
      var parsedCapabilities = JsonNode.Parse(capabilities.Output)!.AsArray();
      Require(parsedCapabilities.All(capability =>
          capability!["input"] is JsonObject
          && capability["output"] is JsonObject
          && PhotoPermissionGroup.IsValid(capability["permission"]?.GetValue<string>())
          && !string.IsNullOrWhiteSpace(capability["tag"]?.GetValue<string>())),
          "capabilities --json includes permission, tag, input schema, and output schema.");
      var capabilitiesTable = await commands.RunAsync(new[] { "capabilities" }, null);
      Require(capabilitiesTable.Code == 0
          && capabilitiesTable.Output.Contains("photos.exports.start", StringComparison.Ordinal)
          && capabilitiesTable.Output.Contains("export", StringComparison.Ordinal)
          && capabilitiesTable.Output.Contains("[Exports]", StringComparison.Ordinal),
          $"capabilities table output shows permission and tag; got {capabilitiesTable.Output}");
      var about = await commands.RunAsync(new[] { "about", "--json" }, null);
      var aboutJson = JsonNode.Parse(about.Output)!;
      Require(aboutJson["app"]!.GetValue<string>() == "photos" && aboutJson["version"]!.GetValue<string>() == expectedVersion, $"about --json names the app and version {expectedVersion}.");
      var help = await commands.RunAsync(new[] { "add", "--help" }, null);
      Require(help.Code == 0 && help.Output.Contains("add <folder>", StringComparison.Ordinal), "Each command has its help text.");
      var dryRun = await commands.RunAsync(new[] { "call", "photos.imports.start", new JsonObject { ["folder"] = library.SourceRoot, ["dryRun"] = true }.ToJsonString() }, null);
      Require(dryRun.Code == 0 && JsonNode.Parse(dryRun.Output)!["summary"] is not null, $"A dry run checks the folder; got {dryRun.Code} {dryRun.Error}.");

      await SendAsync(plain, HttpMethod.Post, "/api/app/intent/people.create", Json("""{"targets":[],"payload":{"name":"Alex Example"},"surface":"people_page"}"""), Cookie(token), Origin(engine.GetLeftPart(UriPartial.Authority)));
      var contact = new JsonObject { ["app"] = "contacts", ["kind"] = "person", ["id"] = "ct_1" };
      var link = await commands.RunAsync(new[] { "call", "photos.people.link", new JsonObject { ["person"] = "Alex Example", ["contact"] = contact.DeepClone() }.ToJsonString() }, null);
      Require(link.Code == 0, $"A person links to a reference in another app; got {link.Output} {link.Error}.");
      var years = await commands.RunAsync(new[] { "call", "photos.people.years", new JsonObject { ["contact"] = contact.DeepClone() }.ToJsonString() }, null);
      Require(years.Code == 0 && JsonNode.Parse(years.Output)!["person"]!.GetValue<string>() == "Alex Example" && JsonNode.Parse(years.Output)!["years"] is JsonArray, $"The reference finds the person and the years; got {years.Output} {years.Error}.");
      var nobody = await commands.RunAsync(new[] { "call", "photos.people.years", """{"contact":{"app":"contacts","kind":"person","id":"ct_0"}}""", "--json" }, null);
      Require(nobody.Code == 1 && JsonNode.Parse(nobody.Output)!["error"]!["code"]!.GetValue<string>() == "not_found", $"A reference to nobody is not_found; got {nobody.Output}.");

      var mcp = await commands.RunAsync(new[] { "mcp" }, string.Join('\n',
          """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""",
          """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
          "not json",
          """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"photos_summaries_get","arguments":{}}}"""));
      var lines = mcp.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => JsonNode.Parse(line)!).ToArray();
      Require(mcp.Code == 0 && lines.Length == 3, $"mcp answers each request on its own line and nothing else; got {mcp.Output}.");
      Require(lines[0]["result"]!["serverInfo"]!["name"]!.GetValue<string>() == "minnex-photos" && lines[1]["error"]!["code"]!.GetValue<int>() == -32700, "mcp answers initialize, and a parse error for a line that is not JSON.");
      Require(JsonNode.Parse(lines[2]["result"]!["content"]![0]!["text"]!.GetValue<string>())!["photosAndVideos"] is not null, "mcp tools answer through the running engine.");

      // Unpacked object query parameter on GET /api/v1/photos.people.years works end-to-end.
      var unpackedYears = await SendAsync(plain, HttpMethod.Get, $"/api/v1/photos.people.years?contact={Uri.EscapeDataString(contact.ToJsonString())}", Bearer(token));
      Require(unpackedYears.Status == HttpStatusCode.OK && unpackedYears.Body!["person"]?.GetValue<string>() == "Alex Example",
          $"Unpacked object GET query parameter executes cleanly; got {unpackedYears.Status} {unpackedYears.Body?.ToJsonString()}.");

      // Invalid --allow values exit fast with code 2 and list all six valid permission groups.
      foreach (var badArgs in new[]
      {
        new[] { "mcp", "--allow", "bogus" },
        new[] { "call", "photos.summaries.get", "--allow", "bogus" },
        new[] { "mcp", "--allow=" },
        new[] { "mcp", "--allow" },
      })
      {
        var badAllow = await commands.RunAsync(badArgs, null);
        Require(badAllow.Code == 2 && PhotoPermissionGroup.All.All(group => badAllow.Error.Contains(group, StringComparison.Ordinal)),
            $"Invalid --allow ({string.Join(' ', badArgs)}) must exit 2 and list all six groups; got {badAllow.Code}: {badAllow.Error}");
      }

      // Restrict surfaces.apiPermissions to ["read"] and verify 403 forbidden on disabled API groups + forged CLI headers.
      var ownOrigin = engine.GetLeftPart(UriPartial.Authority);
      var setApiReadOnly = await SendAsync(
          plain,
          HttpMethod.Post,
          "/api/app/intent/settings.set",
          Json("""{"targets":[],"payload":{"key":"surfaces.apiPermissions","value":["read"]},"surface":"settings"}"""),
          Cookie(token),
          Origin(ownOrigin));
      Require(setApiReadOnly.Status == HttpStatusCode.OK, $"Updating surfaces.apiPermissions succeeds; got {setApiReadOnly.Status} {setApiReadOnly.Body?.ToJsonString()}.");

      var blockedPost = await SendAsync(
          plain,
          HttpMethod.Post,
          "/api/v1/photos.people.link",
          Json(new JsonObject { ["person"] = "Alex Example", ["contact"] = contact.DeepClone(), ["dryRun"] = true }.ToJsonString()),
          Bearer(token));
      Require(blockedPost.Status == HttpStatusCode.Forbidden
          && blockedPost.Code == "forbidden"
          && blockedPost.Body!["error"]!["field"]?.GetValue<string>() == "permission"
          && blockedPost.Body["error"]!["hint"]?.GetValue<string>() == "Enable the 'people' permission group in Settings.",
          $"Disabled API group returns HTTP 403 forbidden with expected hint; got {blockedPost.Status} {blockedPost.Body?.ToJsonString()}.");

      // Forged CLI override headers on HTTP must not bypass surfaces.apiPermissions.
      var forgedOverride = await SendAsync(
          plain,
          HttpMethod.Post,
          "/api/v1/photos.people.link",
          Json(new JsonObject { ["person"] = "Alex Example", ["contact"] = contact.DeepClone(), ["dryRun"] = true }.ToJsonString()),
          Bearer(token),
          request =>
          {
            request.Headers.Add(EngineSurfaces.CliTokenHeader, "forged_cli_token_value");
            request.Headers.Add(EngineSurfaces.SurfaceAllowHeader, "all");
          });
      Require(forgedOverride.Status == HttpStatusCode.Forbidden && forgedOverride.Code == "forbidden",
          $"Forged CLI override header is rejected with 403 forbidden; got {forgedOverride.Status} {forgedOverride.Body?.ToJsonString()}.");

      // CLI `call` without --allow follows surfaces.apiPermissions (blocked), whereas `--allow people` overrides for that invocation.
      var cliBlocked = await commands.RunAsync(new[] { "call", "photos.people.link", new JsonObject { ["person"] = "Alex Example", ["contact"] = contact.DeepClone(), ["dryRun"] = true }.ToJsonString(), "--json" }, null);
      Require(cliBlocked.Code == 1 && JsonNode.Parse(cliBlocked.Output)!["error"]!["code"]!.GetValue<string>() == "forbidden",
          $"CLI call without --allow respects disabled API permission; got {cliBlocked.Code} {cliBlocked.Output}.");

      var cliAllowed = await commands.RunAsync(new[] { "call", "photos.people.link", new JsonObject { ["person"] = "Alex Example", ["contact"] = contact.DeepClone(), ["dryRun"] = true }.ToJsonString(), "--allow", "people" }, null);
      Require(cliAllowed.Code == 0 && JsonNode.Parse(cliAllowed.Output)!["summary"] is not null,
          $"CLI call --allow people overrides persisted API restriction; got {cliAllowed.Code} {cliAllowed.Output} {cliAllowed.Error}.");

      // CLI `call --allow people` narrows access so `read` capability is forbidden for that invocation.
      var cliNarrow = await commands.RunAsync(new[] { "call", "photos.summaries.get", "{}", "--allow", "people", "--json" }, null);
      Require(cliNarrow.Code == 1 && JsonNode.Parse(cliNarrow.Output)!["error"]!["code"]!.GetValue<string>() == "forbidden",
          $"CLI call --allow people rejects read capability; got {cliNarrow.Code} {cliNarrow.Output}.");

      // Persisted surfaces.mcpPermissions enables write tools in `minnex-photos mcp` even while surfaces.apiPermissions is ["read"].
      var setMcpPeople = await SendAsync(
          plain,
          HttpMethod.Post,
          "/api/app/intent/settings.set",
          Json("""{"targets":[],"payload":{"key":"surfaces.mcpPermissions","value":["read","people"]},"surface":"settings"}"""),
          Cookie(token),
          Origin(ownOrigin));
      Require(setMcpPeople.Status == HttpStatusCode.OK, "Updating surfaces.mcpPermissions succeeds.");

      var mcpPersisted = await commands.RunAsync(new[] { "mcp" }, string.Join('\n',
          """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""",
          new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
              ["name"] = "photos_people_link",
              ["arguments"] = new JsonObject { ["person"] = "Alex Example", ["contact"] = contact.DeepClone(), ["dryRun"] = true },
            },
          }.ToJsonString(),
          """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"photos_exports_start","arguments":{"folder":"C:\\Exports","view":{}}}}"""));
      var mcpPersistedLines = mcpPersisted.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(line => JsonNode.Parse(line)!).ToArray();
      Require(mcpPersisted.Code == 0 && mcpPersistedLines.Length == 3, $"mcp with persisted settings returns 3 lines; got {mcpPersisted.Output}.");
      var listedMcpNames = mcpPersistedLines[0]["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
      Require(listedMcpNames.Contains("photos_people_link") && !listedMcpNames.Contains("photos_exports_start"),
          $"Persisted surfaces.mcpPermissions exposes people tool and hides export tool; got {string.Join(", ", listedMcpNames)}.");
      Require(mcpPersistedLines[1]["result"]?["isError"] is null, $"Permitted MCP people tool succeeds; got {mcpPersistedLines[1].ToJsonString()}.");
      Require(mcpPersistedLines[2]["result"]!["isError"]!.GetValue<bool>()
          && JsonNode.Parse(mcpPersistedLines[2]["result"]!["content"]![0]!["text"]!.GetValue<string>())!["error"]!["code"]!.GetValue<string>() == "forbidden",
          $"Disabled MCP export tool returns forbidden; got {mcpPersistedLines[2].ToJsonString()}.");

      // `minnex-photos mcp --allow import` overrides persisted surfaces.mcpPermissions for that invocation.
      var mcpOverridden = await commands.RunAsync(new[] { "mcp", "--allow", "import" }, """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
      var overriddenTools = JsonNode.Parse(mcpOverridden.Output.Trim())!["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
      Require(overriddenTools.Contains("photos_imports_start") && !overriddenTools.Contains("photos_summaries_get") && !overriddenTools.Contains("photos_people_link"),
          $"mcp --allow import exposes only import tools; got {string.Join(", ", overriddenTools)}.");

      // Re-enabling all API permissions restores HTTP POST /api/v1/{id}.
      await SendAsync(
          plain,
          HttpMethod.Post,
          "/api/app/intent/settings.set",
          Json("""{"targets":[],"payload":{"key":"surfaces.apiPermissions","value":["read","import","organize","people","export","admin"]},"surface":"settings"}"""),
          Cookie(token),
          Origin(ownOrigin));
      var restoredPost = await SendAsync(
          plain,
          HttpMethod.Post,
          "/api/v1/photos.people.link",
          Json(new JsonObject { ["person"] = "Alex Example", ["contact"] = contact.DeepClone(), ["dryRun"] = true }.ToJsonString()),
          Bearer(token));
      Require(restoredPost.Status == HttpStatusCode.OK, $"Re-enabling people on API allows POST /api/v1/photos.people.link; got {restoredPost.Status} {restoredPost.Body?.ToJsonString()}.");

      // Single Node invite authority: when Minnex Node is offline, enabling sharing or opening an invite fails closed
      // (503 node_unavailable), and the retired local /api/app/network/pair/redeem route requires host auth (401)
      // and returns 410 Gone when authenticated.
      var offlineAccess = await SendAsync(plain, HttpMethod.Post, "/api/app/network/access", Json("""{"enabled":true}"""), Cookie(token), Origin(ownOrigin));
      Require(offlineAccess.Status == HttpStatusCode.ServiceUnavailable && offlineAccess.Code == "node_unavailable",
          $"Enabling sharing without Minnex Node must return 503 node_unavailable; got {offlineAccess.Status} {offlineAccess.Body?.ToJsonString()}.");
      var offlinePair = await SendAsync(plain, HttpMethod.Post, "/api/app/network/pair", Json("{}"), Cookie(token), Origin(ownOrigin));
      Require(offlinePair.Status == HttpStatusCode.ServiceUnavailable && offlinePair.Code == "node_unavailable",
          $"Opening pairing invite without Minnex Node must return 503 node_unavailable; got {offlinePair.Status} {offlinePair.Body?.ToJsonString()}.");
      var unauthRedeem = await SendAsync(plain, HttpMethod.Post, "/api/app/network/pair/redeem", Json("""{"code":"ABCD-EFGH","deviceName":"Phone","deviceKind":"mobile-browser"}"""), Origin(ownOrigin));
      Require(unauthRedeem.Status == HttpStatusCode.Unauthorized,
          $"Unauthenticated POST /api/app/network/pair/redeem must return 401; got {unauthRedeem.Status}.");
      var retiredRedeem = await SendAsync(plain, HttpMethod.Post, "/api/app/network/pair/redeem", Json("""{"code":"ABCD-EFGH","deviceName":"Phone","deviceKind":"mobile-browser"}"""), Cookie(token), Origin(ownOrigin));
      Require(retiredRedeem.Status == HttpStatusCode.Gone,
          $"Retired POST /api/app/network/pair/redeem must return 410 Gone; got {retiredRedeem.Status} {retiredRedeem.Body?.ToJsonString()}.");

      // Gateway remote viewer is immediately blocked (403 library_sharing_disabled) while sharing is off.
      Action<HttpRequestMessage> GatewayViewer(string grantMode = "edit") => request =>
      {
        Bearer(token)(request);
        request.Headers.Add("X-Forwarded-Prefix", "/photos");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-Host", engine.Authority);
        request.Headers.Add("X-Minnex-Gateway-Device", "dev_0000000000000001");
        request.Headers.Add("X-Minnex-Gateway-Grant-Mode", grantMode);
        request.Headers.Add("Origin", $"https://{engine.Authority}");
      };

      var blockedWhileSharingOff = await SendAsync(
          plain,
          HttpMethod.Post,
          "/photos/api/app/intent/settings.set",
          Json("""{"targets":[],"payload":{"key":"surfaces.apiPermissions","value":["read","admin"]},"surface":"settings"}"""),
          GatewayViewer("edit"));
      Require(blockedWhileSharingOff.Status == HttpStatusCode.Forbidden && blockedWhileSharingOff.Code == "library_sharing_disabled",
          $"Gateway remote viewer must receive 403 library_sharing_disabled while sharing is off; got {blockedWhileSharingOff.Status} {blockedWhileSharingOff.Body?.ToJsonString()}.");

      // Even with library sharing + remote edits enabled, a gateway remote viewer cannot mutate host surface permission settings (403 device_scope_forbidden).
      var networkStateDir = IntentSidecarProcess.StateFolderOf(library.DatabasePath);
      Directory.CreateDirectory(networkStateDir);
      var networkStateFile = Path.Combine(networkStateDir, "network-devices.json");
      await File.WriteAllTextAsync(networkStateFile, """{"allowNetworkAccess":true,"allowEdits":true,"requireHttps":true}""");
      File.SetLastWriteTimeUtc(networkStateFile, DateTime.UtcNow.AddSeconds(5));

      var pairedEscalate = await SendAsync(
          plain,
          HttpMethod.Post,
          "/photos/api/app/intent/settings.set",
          Json("""{"targets":[],"payload":{"key":"surfaces.apiPermissions","value":["read","admin"]},"surface":"settings"}"""),
          GatewayViewer("edit"));
      Require(pairedEscalate.Status == HttpStatusCode.Forbidden && pairedEscalate.Body?["error"]?["code"]?.GetValue<string>() == "device_scope_forbidden",
          $"Gateway remote viewer cannot alter host surface permissions; got {pairedEscalate.Status} {pairedEscalate.Body?.ToJsonString()}.");

      var pairedPaddedEscalate = await SendAsync(
          plain,
          HttpMethod.Post,
          "/photos/api/app/intent/settings.set",
          Json("""{"targets":[],"payload":{"key":" surfaces.mcpPermissions ","value":["read","import","organize","people","export","admin"]},"surface":"settings"}"""),
          GatewayViewer("edit"));
      Require(pairedPaddedEscalate.Status == HttpStatusCode.Forbidden && pairedPaddedEscalate.Body?["error"]?["code"]?.GetValue<string>() == "device_scope_forbidden",
          $"Gateway remote viewer cannot bypass surface permission guard with padded key; got {pairedPaddedEscalate.Status} {pairedPaddedEscalate.Body?.ToJsonString()}.");
    }
    finally
    {
      using var quit = new HttpRequestMessage(HttpMethod.Post, "/api/app/runtime/shutdown") { Content = Json("""{"reason":"guard-tests"}""").Content };
      Cookie(token)(quit);
      Origin(engine.GetLeftPart(UriPartial.Authority))(quit);
      using var _ = await plain.SendAsync(quit);
      await sidecar.StopAsync();
    }

    Require(AppRecord.Read("photos", apps) is { Running: null }, "A stopped engine says so in the record.");
    VerifyAppRecordIsolationPolicy();
    await RunVariableLibraryWithoutAppsDirAsync();
    await RunDisableAppRecordEnvGuardAsync();
    Console.WriteLine("Engine guard tests passed.");
  }

  private static void VerifyAppRecordIsolationPolicy()
  {
    var defaultApps = "/Users/example/Library/Application Support/Minnex/Apps";
    var scratchApps = "/tmp/minnex-test-apps";
    var emptyEnv = new Dictionary<string, string?>();

    Require(EngineLaunch.ShouldPublishAppRecord(DataSource.Default, defaultApps, emptyEnv, defaultApps, "darwin"),
        "Default user library publishes the app record when no isolation guard is set.");
    Require(EngineLaunch.ShouldPublishAppRecord(DataSource.Locations, defaultApps, emptyEnv, defaultApps, "darwin"),
        "Configured Locations library publishes the app record when no isolation guard is set.");

    // Explicit MINNEX_DISABLE_APP_RECORD always blocks publishing, even with a custom MINNEX_APPS_DIR.
    foreach (var truthy in new[] { "1", "true", "TRUE", "yes", "on" })
    {
      Require(!EngineLaunch.ShouldPublishAppRecord(
              DataSource.Default,
              scratchApps,
              new Dictionary<string, string?> { [EngineLaunch.DisableAppRecordVariable] = truthy, ["MINNEX_APPS_DIR"] = scratchApps },
              defaultApps,
              "darwin"),
          $"MINNEX_DISABLE_APP_RECORD={truthy} must always skip writing Apps/photos.json.");
    }

    // Isolated library sources (--data, MINNEX_PHOTOS_HOME, MINNEX_HOME) never write to the global default Apps folder.
    foreach (var isolatedSource in new[] { DataSource.Flag, DataSource.Variable, DataSource.MinnexHome })
    {
      Require(!EngineLaunch.ShouldPublishAppRecord(isolatedSource, defaultApps, emptyEnv, defaultApps, "darwin"),
          $"{isolatedSource} without MINNEX_APPS_DIR must not publish global Apps/photos.json.");
      Require(!EngineLaunch.ShouldPublishAppRecord(
              isolatedSource,
              defaultApps,
              new Dictionary<string, string?> { ["MINNEX_APPS_DIR"] = defaultApps },
              defaultApps,
              "darwin"),
          $"{isolatedSource} with MINNEX_APPS_DIR pointing at the default user Apps folder must not clobber global Apps/photos.json.");
      Require(EngineLaunch.ShouldPublishAppRecord(
              isolatedSource,
              scratchApps,
              new Dictionary<string, string?> { ["MINNEX_APPS_DIR"] = scratchApps },
              defaultApps,
              "darwin"),
          $"{isolatedSource} with an explicit scratch MINNEX_APPS_DIR may publish into that scratch directory.");
    }

    // MINNEX_LOCAL_ROOT only relocates cache/logs/state, so the user's real default/Locations library still publishes Apps/photos.json.
    foreach (var realSource in new[] { DataSource.Default, DataSource.Locations })
    {
      Require(EngineLaunch.ShouldPublishAppRecord(
              realSource,
              defaultApps,
              new Dictionary<string, string?> { ["MINNEX_LOCAL_ROOT"] = "/var/cache/minnex-photos" },
              defaultApps,
              "linux"),
          $"{realSource} with MINNEX_LOCAL_ROOT must still publish Apps/photos.json.");
    }
  }

  private static async Task RunDisableAppRecordEnvGuardAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.AddItem("m1", "2024/03/a.jpg", "2024-03-02T09:00:00");
    var apps = Directory.CreateTempSubdirectory("minnex-disabled-apps-").FullName;
    var recordPath = AppRecord.PathOf("photos", apps);
    var sentinel = new JsonObject
    {
      ["format"] = AppRecord.FormatName,
      ["app"] = "photos",
      ["name"] = EngineLaunch.AppName,
      ["kind"] = "app",
      ["version"] = EngineLaunch.Version,
      ["executable"] = Environment.ProcessPath ?? "minnex-photos",
      ["running"] = new JsonObject
      {
        ["pid"] = 999999,
        ["startedAt"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
        ["url"] = "http://127.0.0.1:44998",
        ["tokenFile"] = Path.Combine(apps, "sentinel.token"),
      },
    };
    await File.WriteAllTextAsync(recordPath, sentinel.ToJsonString());

    var state = new Dictionary<string, string>
    {
      ["MINNEX_TEST_REQUEST_GUARD"] = "1",
      ["MINNEX_APPS_DIR"] = apps,
      [EngineLaunch.DisableAppRecordVariable] = "1",
    };
    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot, environment: state);
    var engine = sidecar.Http.BaseAddress!;
    var authority = engine.GetLeftPart(UriPartial.Authority);
    using var plain = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = engine };
    string? token = null;
    try
    {
      var readyLine = await WaitForReadyLineAsync(sidecar);
      var readyJson = JsonNode.Parse(readyLine["MINNEX_READY ".Length..])!.AsObject();
      var tokenFile = readyJson["tokenFile"]?.GetValue<string>();
      Require(!string.IsNullOrEmpty(tokenFile) && File.Exists(tokenFile), $"MINNEX_DISABLE_APP_RECORD=1 still emits MINNEX_READY with tokenFile; got {readyLine}.");
      token = (await File.ReadAllTextAsync(tokenFile!)).Trim();
      Require((await SendAsync(plain, HttpMethod.Get, "/api/app/ready", Cookie(token))).Status == HttpStatusCode.OK,
          "Sidecar started with MINNEX_DISABLE_APP_RECORD=1 serves /api/app/ready with its isolated token.");

      var duringRun = AppRecord.Read("photos", apps);
      Require(duringRun?.Running is { Url: "http://127.0.0.1:44998", Pid: 999999 },
          "MINNEX_DISABLE_APP_RECORD=1 must never overwrite an existing Apps/photos.json even when MINNEX_APPS_DIR is set.");
    }
    finally
    {
      if (token is not null)
      {
        using var quit = new HttpRequestMessage(HttpMethod.Post, "/api/app/runtime/shutdown") { Content = Json("""{"reason":"disable-app-record-test"}""").Content };
        Cookie(token)(quit);
        Origin(authority)(quit);
        using var _ = await plain.SendAsync(quit);
      }

      await sidecar.StopAsync();
    }

    try
    {
      var afterStop = AppRecord.Read("photos", apps);
      Require(afterStop?.Running is { Url: "http://127.0.0.1:44998", Pid: 999999 },
          "Stopping a MINNEX_DISABLE_APP_RECORD=1 engine must never clear or modify Apps/photos.json.");
    }
    finally
    {
      try { Directory.Delete(apps, recursive: true); } catch { }
    }
  }

  private static async Task RunVariableLibraryWithoutAppsDirAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.AddItem("m1", "2024/03/a.jpg", "2024-03-02T09:00:00");
    var defaultApps = IntentSidecarProcess.DefaultAppsFolderOf(library.DatabasePath);
    var defaultRecordPath = AppRecord.PathOf("photos", defaultApps);
    if (File.Exists(defaultRecordPath))
    {
      File.Delete(defaultRecordPath);
    }

    var state = new Dictionary<string, string> { ["MINNEX_TEST_REQUEST_GUARD"] = "1" };
    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot, environment: state, setAppsDir: false);
    var engine = sidecar.Http.BaseAddress!;
    var authority = engine.GetLeftPart(UriPartial.Authority);
    using var plain = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = engine };
    string? token = null;
    try
    {
      var readyLine = await WaitForReadyLineAsync(sidecar);
      var readyJson = JsonNode.Parse(readyLine["MINNEX_READY ".Length..])!.AsObject();
      var readyUrl = readyJson["url"]?.GetValue<string>();
      var tokenFile = readyJson["tokenFile"]?.GetValue<string>();
      Require(readyJson["app"]?.GetValue<string>() == "photos", $"MINNEX_READY names app photos; got {readyLine}.");
      Require(readyUrl == authority && engine.Port != 0, $"MINNEX_READY names the bound port; got {readyUrl}, expected {authority}.");
      Require(!string.IsNullOrEmpty(tokenFile) && Path.IsPathRooted(tokenFile) && File.Exists(tokenFile), $"MINNEX_READY names an existing token file; got {tokenFile}.");

      token = (await File.ReadAllTextAsync(tokenFile!)).Trim();
      Require(token.Length == 43, "The token for a MINNEX_PHOTOS_HOME start is 32 bytes in base64url.");
      Require(!readyLine.Contains(token, StringComparison.Ordinal), "MINNEX_READY never includes the raw token.");
      Require(sidecar.Output.Contains($"Minnex Photos listens at {authority}. Open it once with {authority}/auth?code=", StringComparison.Ordinal), $"A MINNEX_PHOTOS_HOME start still prints the browser start link; got:\n{sidecar.Output}");

      Require((await SendAsync(plain, HttpMethod.Get, "/api/app/ready")).Code == "unauthorized", "Unauthenticated /api/app/ready is rejected on a MINNEX_PHOTOS_HOME start.");
      Require((await SendAsync(plain, HttpMethod.Get, "/api/app/ready", Bearer(token))).Code == "unauthorized", "/api/app/ready rejects bearer tokens on a MINNEX_PHOTOS_HOME start.");
      Require((await SendAsync(plain, HttpMethod.Get, "/api/app/ready", Cookie(token))).Status == HttpStatusCode.OK, "The token from MINNEX_READY opens /api/app/ready with the cookie.");

      Require(AppRecord.Read("photos", defaultApps) is null, "A MINNEX_PHOTOS_HOME start without MINNEX_APPS_DIR writes no app record.");

      // Write a sentinel app record in the default apps folder with this process's PID to prove Stopped() never touches it.
      Directory.CreateDirectory(defaultApps);
      var sentinel = new JsonObject
      {
        ["format"] = AppRecord.FormatName,
        ["app"] = "photos",
        ["name"] = EngineLaunch.AppName,
        ["kind"] = "app",
        ["version"] = EngineLaunch.Version,
        ["executable"] = Environment.ProcessPath ?? "minnex-photos",
        ["running"] = new JsonObject
        {
          ["pid"] = sidecar.ProcessId,
          ["startedAt"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
          ["url"] = "http://127.0.0.1:44999",
          ["tokenFile"] = tokenFile,
        },
      };
      await File.WriteAllTextAsync(defaultRecordPath, sentinel.ToJsonString());
    }
    finally
    {
      if (token is not null)
      {
        using var quit = new HttpRequestMessage(HttpMethod.Post, "/api/app/runtime/shutdown") { Content = Json("""{"reason":"guard-variable-tests"}""").Content };
        Cookie(token)(quit);
        Origin(authority)(quit);
        using var _ = await plain.SendAsync(quit);
      }

      await sidecar.StopAsync();
    }

    try
    {
      var preserved = AppRecord.Read("photos", defaultApps);
      Require(preserved?.Running is { Url: "http://127.0.0.1:44999" } && preserved.Running.Pid == sidecar.ProcessId, "Stopping a MINNEX_PHOTOS_HOME engine without MINNEX_APPS_DIR does not clear or alter another engine's app record.");
    }
    finally
    {
      if (File.Exists(defaultRecordPath))
      {
        File.Delete(defaultRecordPath);
      }
    }
  }

  private static async Task<string> WaitForReadyLineAsync(IntentSidecarProcess sidecar)
  {
    var deadline = Stopwatch.StartNew();
    while (true)
    {
      foreach (var line in sidecar.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
      {
        if (line.StartsWith("MINNEX_READY ", StringComparison.Ordinal))
        {
          return line;
        }
      }

      if (deadline.Elapsed > TimeSpan.FromSeconds(30))
      {
        throw new InvalidOperationException($"The engine printed no MINNEX_READY line. Output:\n{sidecar.Output}");
      }

      await Task.Delay(50);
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

  private static Action<HttpRequestMessage> Bearer(string token) => request => request.Headers.Authorization = new("Bearer", token);

  private static Action<HttpRequestMessage> Cookie(string token) => request => request.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");

  private static Action<HttpRequestMessage> Origin(string origin) => request => request.Headers.Add("Origin", origin);

  private static (Action<HttpRequestMessage> Apply, HttpContent Content) Json(string text)
  {
    var content = new StringContent(text, Encoding.UTF8, "application/json");
    return (request => request.Content = content, content);
  }

  private static Action<HttpRequestMessage> Text(string text) => request => request.Content = new StringContent(text, Encoding.UTF8, "text/plain");

  private static Task<(HttpStatusCode Status, string? Code, JsonNode? Body)> SendAsync(HttpClient client, HttpMethod method, string path, params Action<HttpRequestMessage>[] changes) =>
      SendAsync(client, method, path, null, changes);

  private static Task<(HttpStatusCode Status, string? Code, JsonNode? Body)> SendAsync(HttpClient client, HttpMethod method, string path, (Action<HttpRequestMessage> Apply, HttpContent Content) body, params Action<HttpRequestMessage>[] changes) =>
      SendAsync(client, method, path, body.Apply, changes);

  private static async Task<(HttpStatusCode Status, string? Code, JsonNode? Body)> SendAsync(HttpClient client, HttpMethod method, string path, Action<HttpRequestMessage>? body, Action<HttpRequestMessage>[] changes)
  {
    using var request = new HttpRequestMessage(method, path);
    body?.Invoke(request);
    foreach (var change in changes)
    {
      change(request);
    }

    using var response = await client.SendAsync(request);
    var text = await response.Content.ReadAsStringAsync();
    var json = text.StartsWith('{') ? JsonNode.Parse(text) : null;
    return (response.StatusCode, json?["error"]?["code"]?.GetValue<string>(), json);
  }

  /// <summary>The test host as minnex-photos: its commands are the product's.</summary>
  private sealed class CommandLine(IReadOnlyDictionary<string, string> environment)
  {
    public async Task<(int Code, string Output, string Error)> RunAsync(IReadOnlyList<string> arguments, string? input)
    {
      var startInfo = new ProcessStartInfo("dotnet")
      {
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        StandardOutputEncoding = Encoding.UTF8,
      };
      startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Minnex.Photos.Sidecar.TestHost.dll"));
      foreach (var argument in arguments)
      {
        startInfo.ArgumentList.Add(argument);
      }

      foreach (var (name, value) in environment)
      {
        startInfo.Environment[name] = value;
      }

      using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The command did not start.");
      if (input is not null)
      {
        await process.StandardInput.WriteLineAsync(input);
      }

      process.StandardInput.Close();
      var output = process.StandardOutput.ReadToEndAsync();
      var error = process.StandardError.ReadToEndAsync();
      await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
      return (process.ExitCode, await output, await error);
    }
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
