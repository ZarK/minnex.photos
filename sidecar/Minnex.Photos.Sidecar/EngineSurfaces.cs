// The routes of the surfaces contract: /health, /auth, the local Scalar API reference at /api/docs, and the capability API at /api/v1.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

internal static class EngineSurfaces
{
  public const string CliTokenHeader = "X-Minnex-Cli-Token";
  public const string SurfaceAllowHeader = "X-Minnex-Surface-Allow";
  public const string ScalarVersion = "1.86.2";

  private sealed record ScalarBundleAsset(byte[] Bytes, string ETag);

  private static readonly string[] ReadMethods = { HttpMethods.Get, HttpMethods.Head };
  private static readonly object ScalarBundleGate = new();
  private static ScalarBundleAsset? cachedScalarBundle;

  public static IEndpointRouteBuilder MapEngineSurfaces(
      this IEndpointRouteBuilder app,
      EngineLaunch launch,
      PhotoCapabilities capabilities,
      string? databasePath = null)
  {
    app.MapMethods("/health", ReadMethods, () => Results.Json(new
    {
      status = "ok",
      app = LibraryLocation.AppId,
      version = EngineLaunch.Version,
      wireProtocolVersion = 2,
      minClientVersion = "0.9.7",
      maxClientVersion = (string?)null,
    }));
    app.MapPost("/api/v1/auth/code", () => Results.Json(new { code = launch.NewCode() }));
    app.MapGet("/auth", (HttpContext context) =>
    {
      if (!launch.TakeCode(context.Request.Query["code"].ToString()))
      {
        return Results.Json(new { error = new { code = "unauthorized", message = "This code was used or is too old. Run minnex-photos open again." } }, statusCode: StatusCodes.Status401Unauthorized);
      }

      var basePath = AppHosting.CookiePath(context);
      context.Response.Cookies.Append(EngineLaunch.TokenCookie, launch.Token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = basePath });
      var next = context.Request.Query["next"].ToString();
      var destination = string.Equals(next, "api/docs", StringComparison.Ordinal)
          ? $"{basePath}api/docs"
          : basePath;
      return Results.Redirect(destination);
    });

    app.MapMethods("/api/v1", ReadMethods, (HttpContext context) => Results.Json(new
    {
      app = LibraryLocation.AppId,
      version = EngineLaunch.Version,
      permissions = new
      {
        mcp = IntentSettings.ReadHostPermissions(databasePath, LibraryHost.Id, IntentSettings.McpPermissions),
        api = IntentSettings.ReadHostPermissions(databasePath, LibraryHost.Id, IntentSettings.ApiPermissions),
      },
      capabilities = capabilities.All.Select(capability => new
      {
        id = capability.Id,
        title = capability.Title,
        kind = capability.Kind,
        permission = capability.PermissionGroup,
        tag = capability.Tag,
        description = capability.Description,
      }),
      openapi = $"{context.Request.PathBase}/api/v1/openapi.json",
    }));
    app.MapMethods("/api/v1/openapi.json", ReadMethods, () => Results.Text(OpenApi(capabilities.All).ToJsonString(), "application/json"));
    app.MapMethods("/api/app/surfaces-openapi.json", ReadMethods, (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      context.Response.Headers.XContentTypeOptions = "nosniff";
      var serverUrl = context.Request.PathBase.HasValue ? context.Request.PathBase.Value! : "/";
      var spec = OpenApi(capabilities.All, serverBaseUrl: serverUrl, includeScalarBadges: true);
      return Results.Text(spec.ToJsonString(), "application/json; charset=utf-8");
    });
    app.MapMethods("/api/docs", ReadMethods, async (HttpContext context) =>
    {
      var basePath = AppHosting.CookiePath(context);
      var bytes = Encoding.UTF8.GetBytes(BuildApiDocsHtml(basePath));
      var headers = context.Response.Headers;
      headers.CacheControl = "no-store";
      headers.XContentTypeOptions = "nosniff";
      headers["Referrer-Policy"] = "no-referrer";
      headers.ContentSecurityPolicy = AppHosting.ContentSecurityPolicy;
      context.Response.ContentType = "text/html; charset=utf-8";
      context.Response.ContentLength = bytes.Length;
      if (!HttpMethods.IsHead(context.Request.Method))
      {
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
      }
    });
    app.MapMethods("/api/docs/scalar.js", ReadMethods, async (HttpContext context) =>
    {
      var asset = GetScalarBundleAsset();
      if (asset is null)
      {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new
        {
          error = new
          {
            code = "bundle_unavailable",
            message = "Bundled @scalar/api-reference asset could not be located.",
          },
        }, context.RequestAborted);
        return;
      }

      var headers = context.Response.Headers;
      headers.CacheControl = "private, no-cache";
      headers.ETag = asset.ETag;
      headers.XContentTypeOptions = "nosniff";
      headers["Referrer-Policy"] = "no-referrer";
      if (context.Request.Headers.IfNoneMatch.Any(tag =>
          string.Equals(tag?.Trim(), "*", StringComparison.Ordinal)
          || string.Equals(tag?.Trim(), asset.ETag, StringComparison.Ordinal)))
      {
        context.Response.StatusCode = StatusCodes.Status304NotModified;
        return;
      }

      context.Response.ContentType = "text/javascript; charset=utf-8";
      context.Response.ContentLength = asset.Bytes.Length;
      if (!HttpMethods.IsHead(context.Request.Method))
      {
        await context.Response.Body.WriteAsync(asset.Bytes, context.RequestAborted);
      }
    });
    app.MapMethods("/api/docs/init.js", ReadMethods, async (HttpContext context) =>
    {
      var bytes = Encoding.UTF8.GetBytes(ApiDocsInitScript);
      var headers = context.Response.Headers;
      headers.CacheControl = "no-store";
      headers.XContentTypeOptions = "nosniff";
      headers["Referrer-Policy"] = "no-referrer";
      context.Response.ContentType = "text/javascript; charset=utf-8";
      context.Response.ContentLength = bytes.Length;
      if (!HttpMethods.IsHead(context.Request.Method))
      {
        await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
      }
    });
    app.MapMethods("/api/docs/standalone.js.map", ReadMethods, (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-cache";
      context.Response.Headers.XContentTypeOptions = "nosniff";
      return Results.Text("{\"version\":3,\"sources\":[],\"mappings\":\"\"}", "application/json; charset=utf-8");
    });
    app.MapMethods("/api/v1/{id}", new[] { HttpMethods.Get, HttpMethods.Head, HttpMethods.Post }, async (HttpContext context, string id) =>
    {
      try
      {
        var capability = capabilities.Find(id) ?? throw new CapabilityProblem($"There is no capability {id}.", "unknown_capability");
        var post = HttpMethods.IsPost(context.Request.Method);
        if (!post && capability.Write)
        {
          throw new CapabilityProblem($"{id} changes the library: POST it.", "method_not_allowed");
        }

        if (context.Items.ContainsKey(RequestGuard.PairedViewerOnlyItem)
            && (capability.PermissionGroup == PhotoPermissionGroup.Admin
                || capability.Id is "photos.networks.get" or "photos.backends.list"))
        {
          return Results.Json(
              new { error = new { code = "device_scope_forbidden", message = "Host management actions must be performed on the host computer.", field = "permission" } },
              statusCode: StatusCodes.Status403Forbidden);
        }

        if (!IsAllowedOnApi(context, launch, databasePath, capability.PermissionGroup))
        {
          throw new CapabilityProblem(
              $"Capability '{capability.Id}' requires the '{capability.PermissionGroup}' permission group.",
              "forbidden",
              field: "permission",
              hint: $"Enable the '{capability.PermissionGroup}' permission group in Settings.");
        }

        JsonObject input;
        if (post)
        {
          using var body = new StreamReader(context.Request.Body);
          input = PhotoCapability.ParseInput(await body.ReadToEndAsync(context.RequestAborted));
        }
        else
        {
          input = capability.InputOfQuery(context.Request.Query.Select(pair => KeyValuePair.Create(pair.Key, pair.Value.ToArray())));
        }

        capability.Check(input);
        return Results.Text((await capability.Run(input, context.RequestAborted)).ToJsonString(), "application/json");
      }
      catch (CapabilityProblem problem)
      {
        var surface = problem.Surface();
        return Results.Text(surface.Body().ToJsonString(), "application/json", statusCode: surface.Status);
      }
    });
    return app;
  }

  internal static bool IsAllowedOnApi(HttpContext context, EngineLaunch launch, string? databasePath, string requiredGroup)
  {
    if (HasValidCliOverride(context, launch, requiredGroup))
    {
      return true;
    }

    var allowed = IntentSettings.ReadHostPermissions(databasePath, LibraryHost.Id, IntentSettings.ApiPermissions);
    return allowed.Contains(requiredGroup, StringComparer.Ordinal);
  }

  private static bool HasValidCliOverride(HttpContext context, EngineLaunch launch, string requiredGroup)
  {
    if (!AppHosting.IsLoopback(context))
    {
      return false;
    }

    if (launch.TokenFile is not null)
    {
      var authorization = context.Request.Headers.Authorization.ToString();
      var bearer = authorization.StartsWith("Bearer ", StringComparison.Ordinal)
          ? authorization["Bearer ".Length..].Trim()
          : null;
      if (!launch.IsToken(bearer))
      {
        return false;
      }
    }

    var cliToken = context.Request.Headers[CliTokenHeader].ToString();
    if (string.IsNullOrEmpty(cliToken) || !launch.IsCliToken(cliToken))
    {
      return false;
    }

    var allowHeader = context.Request.Headers[SurfaceAllowHeader].ToString();
    return PhotoPermissionGroup.TryParseAllowFlag(allowHeader, out var allowed, out _)
        && allowed.Contains(requiredGroup, StringComparer.Ordinal);
  }

  /// <summary>OpenAPI 3.1 for every capability: POST for each, and GET for each read.</summary>
  internal static JsonObject OpenApi(
      IReadOnlyList<PhotoCapability> capabilities,
      string? serverBaseUrl = null,
      bool includeScalarBadges = false)
  {
    var errorResponseRef = new JsonObject
    {
      ["content"] = new JsonObject
      {
        ["application/json"] = new JsonObject
        {
          ["schema"] = new JsonObject { ["$ref"] = "#/components/schemas/SurfaceError" },
        },
      },
    };
    JsonObject ErrorResponse(string description)
    {
      var response = (JsonObject)errorResponseRef.DeepClone();
      response["description"] = description;
      return response;
    }

    var tagNames = capabilities.Select(capability => capability.Tag).Distinct(StringComparer.Ordinal).ToArray();
    var tags = new JsonArray(tagNames.Select(tag => (JsonNode)new JsonObject
    {
      ["name"] = tag,
      ["description"] = DescribeTag(tag),
    }).ToArray());

    var paths = new JsonObject();
    foreach (var capability in capabilities)
    {
      JsonObject Operation(string suffix, JsonObject extra)
      {
        var operation = new JsonObject
        {
          ["operationId"] = capability.ToolName + suffix,
          ["summary"] = capability.Title,
          ["description"] = capability.Description,
          ["tags"] = new JsonArray(capability.Tag),
          ["x-permissions"] = new JsonArray(capability.PermissionGroup),
          ["responses"] = new JsonObject
          {
            ["200"] = new JsonObject
            {
              ["description"] = "The output of the capability.",
              ["content"] = new JsonObject
              {
                ["application/json"] = new JsonObject
                {
                  ["schema"] = capability.OutputSchema(),
                },
              },
            },
            ["400"] = ErrorResponse("Invalid input field, type, or JSON payload."),
            ["401"] = ErrorResponse("Missing or invalid launch bearer token."),
            ["403"] = ErrorResponse("Capability permission group is disabled or request origin is invalid."),
            ["404"] = ErrorResponse("Capability or requested library record was not found."),
          },
        };
        foreach (var (name, value) in extra)
        {
          operation[name] = value?.DeepClone();
        }

        if (includeScalarBadges)
        {
          operation["x-badges"] = new JsonArray(new JsonObject
          {
            ["name"] = $"permission: {capability.PermissionGroup}",
          });
        }

        return operation;
      }

      var path = new JsonObject
      {
        ["post"] = Operation(string.Empty, new JsonObject
        {
          ["requestBody"] = new JsonObject
          {
            ["required"] = capability.RequiredNames.Count > 0,
            ["content"] = new JsonObject
            {
              ["application/json"] = new JsonObject
              {
                ["schema"] = capability.InputSchema(),
              },
            },
          },
        }),
      };
      if (!capability.Write)
      {
        var parameters = new JsonArray();
        foreach (var (propName, propNode) in capability.Properties)
        {
          if (propName == "input" || propNode is not JsonObject propSchema)
          {
            continue;
          }

          var schemaCopy = (JsonObject)propSchema.DeepClone();
          var propDescription = schemaCopy["description"]?.GetValue<string>();
          schemaCopy.Remove("description");
          var parameter = new JsonObject
          {
            ["name"] = propName,
            ["in"] = "query",
            ["required"] = capability.RequiredNames.Contains(propName, StringComparer.Ordinal),
            ["schema"] = schemaCopy,
          };
          if (!string.IsNullOrEmpty(propDescription))
          {
            parameter["description"] = propDescription;
          }

          parameters.Add(parameter);
        }

        parameters.Add(new JsonObject
        {
          ["name"] = "input",
          ["in"] = "query",
          ["required"] = false,
          ["description"] = "The input as a JSON object, or pass one query parameter for each field.",
          ["schema"] = new JsonObject { ["type"] = "string" },
        });

        path["get"] = Operation("_get", new JsonObject
        {
          ["parameters"] = parameters,
        });
      }

      paths[$"/api/v1/{capability.Id}"] = path;
    }

    var surfaceErrorSchema = new JsonObject
    {
      ["type"] = "object",
      ["additionalProperties"] = false,
      ["required"] = new JsonArray("error"),
      ["properties"] = new JsonObject
      {
        ["error"] = new JsonObject
        {
          ["type"] = "object",
          ["additionalProperties"] = false,
          ["required"] = new JsonArray("code", "message"),
          ["properties"] = new JsonObject
          {
            ["code"] = new JsonObject { ["type"] = "string" },
            ["message"] = new JsonObject { ["type"] = "string" },
            ["field"] = new JsonObject { ["type"] = "string" },
            ["hint"] = new JsonObject { ["type"] = "string" },
          },
        },
      },
    };

    var doc = new JsonObject
    {
      ["openapi"] = "3.1.0",
      ["info"] = new JsonObject
      {
        ["title"] = EngineLaunch.AppName,
        ["version"] = EngineLaunch.Version,
        ["description"] = "Local offline capability API for Minnex Photos. Authenticate `/api/v1` requests with `Authorization: Bearer <token>`.",
      },
      ["tags"] = tags,
      ["components"] = new JsonObject
      {
        ["securitySchemes"] = new JsonObject
        {
          ["launchToken"] = new JsonObject { ["type"] = "http", ["scheme"] = "bearer" },
        },
        ["schemas"] = new JsonObject
        {
          ["SurfaceError"] = surfaceErrorSchema,
        },
      },
      ["security"] = new JsonArray(new JsonObject { ["launchToken"] = new JsonArray() }),
      ["paths"] = paths,
    };
    if (!string.IsNullOrEmpty(serverBaseUrl))
    {
      doc["servers"] = new JsonArray(new JsonObject { ["url"] = serverBaseUrl });
    }

    return doc;
  }

  internal static string DescribeTag(string tag) => tag switch
  {
    PhotoCapabilities.LibraryTag => "Library summaries, photo and video search, item details, facets, and preview images.",
    PhotoCapabilities.AlbumsTag => "Fixed and smart albums, album folders, and special calendar events.",
    PhotoCapabilities.ItemsTag => "Item dates, places, titles, captions, keywords, rotation, sensitivity, clutter, copies, stacks, derivatives, and undo history.",
    PhotoCapabilities.PeopleTag => "Named people, yearly counts, face review, pets, and cross-app contact links.",
    PhotoCapabilities.PlacesAndTripsTag => "Places, trips, day summaries, and multi-stop trip routes.",
    PhotoCapabilities.MealsTag => "Recognized meals, food photos, items, and nutrition readings.",
    PhotoCapabilities.ImportsAndJobsTag => "Folder inspection, imports, watched folders, workout tracks, background pipeline jobs, and job controls.",
    PhotoCapabilities.ExportsTag => "Non-destructive folder and sidecar export previews, starts, and status reports.",
    PhotoCapabilities.AdminTag => "Library and host settings, AI and map packs, network pairing, compute nodes, and storage maintenance.",
    _ => $"{tag} operations.",
  };

  internal static string BuildApiDocsHtml(string basePath = "/")
  {
    var safeBase = string.IsNullOrEmpty(basePath) ? "/" : basePath;
    return $$"""
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <base href="{{safeBase}}">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>Minnex Photos · Local API Reference</title>
  <link rel="stylesheet" href="ui/tokens.css">
  <style>
    :root, .light-mode {
      --minnex-docs-bg: #faf8f3;
      --minnex-docs-surface: #f5f0e4;
      --minnex-docs-surface-alt: #ece4d2;
      --minnex-docs-ink: #2a2118;
      --minnex-docs-muted: #6b5e4c;
      --minnex-docs-line: rgba(42, 33, 24, 0.14);
      --minnex-docs-accent: #7d5610;
      --minnex-docs-accent-bg: rgba(169, 118, 27, 0.14);
      --scalar-font: 'Inter', system-ui, -apple-system, sans-serif;
      --scalar-font-code: ui-monospace, 'Cascadia Code', 'SFMono-Regular', Menlo, Consolas, monospace;
      --scalar-background-1: #faf8f3;
      --scalar-background-2: #f5f0e4;
      --scalar-background-3: #ece4d2;
      --scalar-background-accent: rgba(169, 118, 27, 0.13);
      --scalar-color-1: #2a2118;
      --scalar-color-2: #5c4f3f;
      --scalar-color-3: #635645;
      --scalar-color-accent: #7d5610;
      --scalar-border-color: rgba(42, 33, 24, 0.14);
      --scalar-sidebar-background-1: #f5f0e4;
      --scalar-sidebar-color-1: #2a2118;
      --scalar-sidebar-color-2: #6b5e4c;
      --scalar-sidebar-color-active: #7d5610;
      --scalar-sidebar-item-hover-background: rgba(42, 33, 24, 0.06);
      --scalar-sidebar-item-active-background: rgba(169, 118, 27, 0.14);
      --scalar-sidebar-border-color: rgba(42, 33, 24, 0.13);
    }
    .dark-mode {
      --minnex-docs-bg: #131110;
      --minnex-docs-surface: #1b1816;
      --minnex-docs-surface-alt: #25211e;
      --minnex-docs-ink: #f2ece1;
      --minnex-docs-muted: #c5baa8;
      --minnex-docs-line: rgba(242, 236, 225, 0.13);
      --minnex-docs-accent: #e0ae4e;
      --minnex-docs-accent-bg: rgba(217, 164, 65, 0.17);
      --scalar-background-1: #131110;
      --scalar-background-2: #1b1816;
      --scalar-background-3: #25211e;
      --scalar-background-accent: rgba(217, 164, 65, 0.16);
      --scalar-color-1: #f2ece1;
      --scalar-color-2: #c5baa8;
      --scalar-color-3: #b0a391;
      --scalar-color-accent: #e0ae4e;
      --scalar-border-color: rgba(242, 236, 225, 0.13);
      --scalar-sidebar-background-1: #1b1816;
      --scalar-sidebar-color-1: #f2ece1;
      --scalar-sidebar-color-2: #c5baa8;
      --scalar-sidebar-color-active: #e0ae4e;
      --scalar-sidebar-item-hover-background: rgba(242, 236, 225, 0.06);
      --scalar-sidebar-item-active-background: rgba(217, 164, 65, 0.17);
      --scalar-sidebar-border-color: rgba(242, 236, 225, 0.12);
    }
    html, body {
      margin: 0;
      padding: 0;
      background: var(--minnex-docs-bg);
      color: var(--minnex-docs-ink);
      font-family: var(--scalar-font);
    }
    .minnex-docs-bar {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      justify-content: space-between;
      gap: 0.75rem 1.25rem;
      padding: 0.65rem 1.25rem;
      background: var(--minnex-docs-surface);
      border-bottom: 1px solid var(--minnex-docs-line);
    }
    .minnex-docs-brand {
      display: flex;
      align-items: baseline;
      gap: 0.65rem;
    }
    .minnex-docs-brand strong {
      font-family: 'Literata', Georgia, serif;
      font-size: 1.05rem;
      font-weight: 600;
      color: var(--minnex-docs-ink);
    }
    .minnex-docs-brand span {
      font-size: 0.82rem;
      color: var(--minnex-docs-muted);
    }
    .minnex-docs-nav {
      display: flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 0.5rem;
    }
    .minnex-docs-pill {
      display: inline-flex;
      align-items: center;
      padding: 0.18rem 0.5rem;
      border-radius: 999px;
      font-family: var(--scalar-font-code);
      font-size: 0.72rem;
      background: var(--minnex-docs-accent-bg);
      color: var(--minnex-docs-accent);
      border: 1px solid var(--minnex-docs-line);
    }
    .minnex-docs-back {
      display: inline-flex;
      align-items: center;
      padding: 0.34rem 0.72rem;
      border-radius: 0.42rem;
      font-size: 0.82rem;
      font-weight: 500;
      text-decoration: none;
      color: var(--minnex-docs-ink);
      background: var(--minnex-docs-bg);
      border: 1px solid var(--minnex-docs-line);
    }
    .minnex-docs-back:hover {
      border-color: var(--minnex-docs-accent);
    }
    .minnex-docs-back:focus-visible {
      outline: 2px solid var(--minnex-docs-accent);
      outline-offset: 2px;
    }
    .minnex-docs-unavailable {
      max-width: 38rem;
      margin: 3rem auto;
      padding: 1.25rem 1.5rem;
      border-radius: 0.65rem;
      background: var(--minnex-docs-surface);
      border: 1px solid var(--minnex-docs-line);
      color: var(--minnex-docs-ink);
      line-height: 1.55;
    }
  </style>
</head>
<body>
  <header class="minnex-docs-bar" data-testid="minnex-docs-header">
    <div class="minnex-docs-brand">
      <strong>Minnex Photos</strong>
      <span>Local API Reference · Offline OpenAPI 3.1 (Scalar {{ScalarVersion}})</span>
    </div>
    <nav class="minnex-docs-nav" aria-label="Permission groups and navigation">
      <span class="minnex-docs-pill">read</span>
      <span class="minnex-docs-pill">import</span>
      <span class="minnex-docs-pill">organize</span>
      <span class="minnex-docs-pill">people</span>
      <span class="minnex-docs-pill">export</span>
      <span class="minnex-docs-pill">admin</span>
      <a class="minnex-docs-back" href="./" data-testid="minnex-docs-back">Back to Minnex Photos</a>
    </nav>
  </header>
  <main id="api-reference-root" data-testid="scalar-api-reference"></main>
  <script src="api/docs/scalar.js"></script>
  <script src="api/docs/init.js"></script>
</body>
</html>
""";
  }

  private const string ApiDocsUnavailableNotice =
    "Local API Reference bundle is unavailable. Rebuild or reinstall Minnex Photos to restore offline documentation.";

  private static readonly string ApiDocsInitScript = string.Join(
    "\n",
    "(() => {",
    "  const prefersDark = typeof window.matchMedia === \"function\"",
    "    && window.matchMedia(\"(prefers-color-scheme: dark)\").matches;",
    "  document.body.classList.toggle(\"dark-mode\", prefersDark);",
    "  document.body.classList.toggle(\"light-mode\", !prefersDark);",
    "  if (window.Scalar && typeof window.Scalar.createApiReference === \"function\") {",
    "    window.Scalar.createApiReference(\"#api-reference-root\", {",
    "      url: \"api/app/surfaces-openapi.json\",",
    "      telemetry: false,",
    "      withDefaultFonts: false,",
    "      agent: { disabled: true },",
    "      showDeveloperTools: \"never\",",
    "      hideClientButton: true,",
    "      showExtensions: [\"x-permissions\"],",
    "      showBadgesInSidebar: true,",
    "      darkMode: prefersDark,",
    "    });",
    "  } else {",
    "    const root = document.getElementById(\"api-reference-root\");",
    "    if (root) {",
    "      const notice = document.createElement(\"p\");",
    "      notice.className = \"minnex-docs-unavailable\";",
    "      notice.setAttribute(\"role\", \"alert\");",
    $"      notice.textContent = \"{ApiDocsUnavailableNotice}\";",
    "      root.replaceChildren(notice);",
    "    }",
    "  }",
    "})();");

  private static ScalarBundleAsset? GetScalarBundleAsset()
  {
    if (cachedScalarBundle is { } existing)
    {
      return existing;
    }

    lock (ScalarBundleGate)
    {
      if (cachedScalarBundle is { } locked)
      {
        return locked;
      }

      var bytes = LoadScalarBundleBytes();
      if (bytes is null)
      {
        return null;
      }

      var digest = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
      var asset = new ScalarBundleAsset(bytes, $"\"{ScalarVersion}-{digest[..16]}\"");
      cachedScalarBundle = asset;
      return asset;
    }
  }

  private static byte[]? LoadScalarBundleBytes()
  {
    var relativeVendor = Path.Combine("vendor", $"scalar-api-reference-{ScalarVersion}", "standalone.js");
    var appRoot = Environment.GetEnvironmentVariable("MINNEX_APP_ROOT") is { Length: > 0 } envRoot
        ? envRoot
        : AppHosting.FindAppRoot();
    if (!string.IsNullOrWhiteSpace(appRoot))
    {
      var candidate = Path.Combine(appRoot, relativeVendor);
      if (File.Exists(candidate))
      {
        return File.ReadAllBytes(candidate);
      }
    }

    var baseCandidate = Path.Combine(AppContext.BaseDirectory, "app", relativeVendor);
    return File.Exists(baseCandidate) ? File.ReadAllBytes(baseCandidate) : null;
  }
}
