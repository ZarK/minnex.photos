// Deterministic surface documentation generator for Minnex Photos.
// Produces openapi/photos.json, capabilities.md, cli.md, mcp.md, and permissions.md directly from
// live PhotoCapabilities.Definitions() and PhotosCli.Commands.

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

internal sealed record GeneratedDocsSummary(
    string OutputDirectory,
    int CapabilityCount,
    int CliCommandCount,
    IReadOnlyList<string> Files);

internal static class SurfacesDocsGenerator
{
  private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
  private static readonly JsonSerializerOptions PrettyJson = new()
  {
    WriteIndented = true,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
  };

  private static readonly IReadOnlyDictionary<string, string> PermissionDescriptions = new Dictionary<string, string>(StringComparer.Ordinal)
  {
    [PhotoPermissionGroup.Read] = "Search photos, places, trips, routes, days, meals, albums, people counts, previews, settings, and job status.",
    [PhotoPermissionGroup.Import] = "Add folders, inspect candidate folders, manage watched folders, import tracks, undo imports, and control jobs.",
    [PhotoPermissionGroup.Organize] = "Create or edit albums, dates, places, titles, captions, keywords, rotation, copies, stacks, clutter, and sensitivity.",
    [PhotoPermissionGroup.People] = "Create, rename, merge, hide, or remove people and pets, review face batches, and link contacts.",
    [PhotoPermissionGroup.Export] = "Preview and start non-destructive folder and sidecar exports.",
    [PhotoPermissionGroup.Admin] = "Change settings, manage AI and map packs, configure network and compute nodes, delete thumbnails, or reset the library.",
  };

  public static GeneratedDocsSummary Generate(
      string outputDirectory,
      IReadOnlyList<PhotoCapability>? capabilities = null,
      IReadOnlyList<(string Command, string Use, string Help)>? commands = null)
  {
    if (string.IsNullOrWhiteSpace(outputDirectory))
    {
      throw new ArgumentException("Output directory path is required.", nameof(outputDirectory));
    }

    var fullOut = Path.GetFullPath(outputDirectory);
    if (File.Exists(fullOut))
    {
      throw new IOException($"Output path '{fullOut}' is an existing file, not a folder.");
    }

    var allCapabilities = capabilities ?? PhotoCapabilities.Definitions().All;
    var allCommands = commands ?? PhotosCli.Commands;

    var parentDir = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(fullOut));
    if (string.IsNullOrWhiteSpace(parentDir))
    {
      parentDir = Path.GetTempPath();
    }

    Directory.CreateDirectory(parentDir);
    var stagingRoot = Path.Combine(parentDir, $".minnex-docs-staging-{Guid.NewGuid():N}");
    try
    {
      var stagingOpenApiDir = Path.Combine(stagingRoot, "openapi");
      Directory.CreateDirectory(stagingOpenApiDir);

      var openApiJson = NormalizeLf(EngineSurfaces.OpenApi(allCapabilities).ToJsonString(PrettyJson)) + "\n";
      WriteUtf8(Path.Combine(stagingOpenApiDir, "photos.json"), openApiJson);
      WriteUtf8(Path.Combine(stagingRoot, "capabilities.md"), BuildCapabilitiesMarkdown(allCapabilities));
      WriteUtf8(Path.Combine(stagingRoot, "cli.md"), BuildCliMarkdown(allCommands));
      WriteUtf8(Path.Combine(stagingRoot, "mcp.md"), BuildMcpMarkdown(allCapabilities));
      WriteUtf8(Path.Combine(stagingRoot, "permissions.md"), BuildPermissionsMarkdown(allCapabilities));

      VerifyGeneratedOutput(stagingRoot, allCapabilities, allCommands);

      Directory.CreateDirectory(fullOut);
      Directory.CreateDirectory(Path.Combine(fullOut, "openapi"));
      foreach (var relPath in new[]
      {
        Path.Combine("openapi", "photos.json"),
        "capabilities.md",
        "cli.md",
        "mcp.md",
        "permissions.md",
      })
      {
        File.Move(Path.Combine(stagingRoot, relPath), Path.Combine(fullOut, relPath), overwrite: true);
      }

      VerifyGeneratedOutput(fullOut, allCapabilities, allCommands);
    }
    finally
    {
      if (Directory.Exists(stagingRoot))
      {
        try
        {
          Directory.Delete(stagingRoot, recursive: true);
        }
        catch (IOException)
        {
        }
      }
    }

    return new GeneratedDocsSummary(
        fullOut,
        allCapabilities.Count,
        allCommands.Count,
        new[]
        {
          "openapi/photos.json",
          "capabilities.md",
          "cli.md",
          "mcp.md",
          "permissions.md",
        });
  }

  public static void VerifyGeneratedOutput(
      string outputDirectory,
      IReadOnlyList<PhotoCapability> expectedCapabilities,
      IReadOnlyList<(string Command, string Use, string Help)> expectedCommands)
  {
    ArgumentNullException.ThrowIfNull(expectedCapabilities);
    ArgumentNullException.ThrowIfNull(expectedCommands);

    var fullOut = Path.GetFullPath(outputDirectory);
    var openApiPath = Path.Combine(fullOut, "openapi", "photos.json");
    var capabilitiesPath = Path.Combine(fullOut, "capabilities.md");
    var cliPath = Path.Combine(fullOut, "cli.md");
    var mcpPath = Path.Combine(fullOut, "mcp.md");
    var permissionsPath = Path.Combine(fullOut, "permissions.md");

    foreach (var requiredFile in new[] { openApiPath, capabilitiesPath, cliPath, mcpPath, permissionsPath })
    {
      if (!File.Exists(requiredFile))
      {
        throw new InvalidOperationException($"Generated documentation verification failed: missing file '{requiredFile}'.");
      }
    }

    var openApi = JsonNode.Parse(File.ReadAllText(openApiPath, Encoding.UTF8)) as JsonObject
        ?? throw new InvalidOperationException("Generated openapi/photos.json is not a valid JSON object.");
    if (openApi["openapi"]?.GetValue<string>() != "3.1.0")
    {
      throw new InvalidOperationException("Generated openapi/photos.json does not declare OpenAPI 3.1.0.");
    }

    var paths = openApi["paths"] as JsonObject
        ?? throw new InvalidOperationException("Generated openapi/photos.json is missing 'paths'.");
    var capabilitiesMd = File.ReadAllText(capabilitiesPath, Encoding.UTF8);
    var cliMd = File.ReadAllText(cliPath, Encoding.UTF8);
    var mcpMd = File.ReadAllText(mcpPath, Encoding.UTF8);
    var permissionsMd = File.ReadAllText(permissionsPath, Encoding.UTF8);

    foreach (var group in PhotoPermissionGroup.All)
    {
      if (!permissionsMd.Contains($"## `{group}`", StringComparison.Ordinal))
      {
        throw new InvalidOperationException($"Generated permissions.md is missing permission group section '{group}'.");
      }
    }

    foreach (var capability in expectedCapabilities)
    {
      var routeKey = $"/api/v1/{capability.Id}";
      if (paths[routeKey] is not JsonObject pathObj || pathObj["post"] is not JsonObject)
      {
        throw new InvalidOperationException($"Generated openapi/photos.json is missing POST route for capability '{capability.Id}'.");
      }

      if (!capability.Write && pathObj["get"] is not JsonObject)
      {
        throw new InvalidOperationException($"Generated openapi/photos.json is missing GET route for read capability '{capability.Id}'.");
      }

      if (!capabilitiesMd.Contains($"### `{capability.Id}`", StringComparison.Ordinal))
      {
        throw new InvalidOperationException($"Generated capabilities.md is missing capability '{capability.Id}'.");
      }

      if (!mcpMd.Contains($"`{capability.ToolName}`", StringComparison.Ordinal)
          || !mcpMd.Contains($"`{capability.Id}`", StringComparison.Ordinal))
      {
        throw new InvalidOperationException($"Generated mcp.md is missing MCP tool '{capability.ToolName}' ('{capability.Id}').");
      }

      if (!permissionsMd.Contains($"`{capability.Id}`", StringComparison.Ordinal))
      {
        throw new InvalidOperationException($"Generated permissions.md is missing capability '{capability.Id}'.");
      }
    }

    foreach (var entry in expectedCommands)
    {
      if (!cliMd.Contains($"### `minnex-photos {entry.Command}`", StringComparison.Ordinal)
          || !cliMd.Contains($"minnex-photos {entry.Use}", StringComparison.Ordinal))
      {
        throw new InvalidOperationException($"Generated cli.md is missing CLI command '{entry.Command}'.");
      }
    }
  }

  private static string BuildCapabilitiesMarkdown(IReadOnlyList<PhotoCapability> capabilities)
  {
    var sb = new StringBuilder(32768);
    sb.Append("# Minnex Photos Capabilities Reference\n\n");
    sb.Append("Generated deterministically from `PhotoCapabilities.Definitions()`.\n\n");
    sb.Append($"Total registered capabilities: **{capabilities.Count.ToString(CultureInfo.InvariantCulture)}**.\n\n");

    var tags = capabilities.Select(c => c.Tag).Distinct(StringComparer.Ordinal).ToArray();
    sb.Append("## Domain Tags\n\n");
    sb.Append("| Domain Tag | Capabilities | Description |\n");
    sb.Append("| --- | ---: | --- |\n");
    foreach (var tag in tags)
    {
      var count = capabilities.Count(c => string.Equals(c.Tag, tag, StringComparison.Ordinal));
      sb.Append($"| {EscapeCell(tag)} | {count.ToString(CultureInfo.InvariantCulture)} | {EscapeCell(EngineSurfaces.DescribeTag(tag))} |\n");
    }

    sb.Append("\n## Summary by Permission Group\n\n");
    sb.Append("| Permission Group | Read | Write | Total |\n");
    sb.Append("| --- | ---: | ---: | ---: |\n");
    foreach (var group in PhotoPermissionGroup.All)
    {
      var inGroup = capabilities.Where(c => string.Equals(c.PermissionGroup, group, StringComparison.Ordinal)).ToArray();
      var reads = inGroup.Count(c => !c.Write);
      var writes = inGroup.Count(c => c.Write);
      sb.Append($"| `{group}` | {reads.ToString(CultureInfo.InvariantCulture)} | {writes.ToString(CultureInfo.InvariantCulture)} | {inGroup.Length.ToString(CultureInfo.InvariantCulture)} |\n");
    }

    foreach (var tag in tags)
    {
      sb.Append($"\n## {tag}\n\n");
      sb.Append($"{EngineSurfaces.DescribeTag(tag)}\n");
      foreach (var capability in capabilities.Where(c => string.Equals(c.Tag, tag, StringComparison.Ordinal)))
      {
        var methods = capability.Write ? "`POST`" : "`GET`, `POST`";
        sb.Append($"\n### `{capability.Id}`\n\n");
        sb.Append($"- **Title:** {capability.Title}\n");
        sb.Append($"- **Kind:** `{capability.Kind}`\n");
        sb.Append($"- **Permission group:** `{capability.PermissionGroup}`\n");
        sb.Append($"- **HTTP endpoint:** {methods} `/api/v1/{capability.Id}`\n");
        sb.Append($"- **CLI invocation:** `minnex-photos call {capability.Id}`\n");
        sb.Append($"- **MCP tool:** `{capability.ToolName}`\n\n");
        sb.Append($"{capability.Description}\n\n");

        var inputSchema = capability.InputSchema();
        var props = inputSchema["properties"] as JsonObject;
        var requiredSet = (inputSchema["required"] as JsonArray ?? new JsonArray())
            .Select(n => n?.GetValue<string>() ?? string.Empty)
            .ToHashSet(StringComparer.Ordinal);
        if (props is { Count: > 0 })
        {
          sb.Append("#### Input Fields\n\n");
          sb.Append("| Field | Type | Required | Description |\n");
          sb.Append("| --- | --- | --- | --- |\n");
          foreach (var (name, propNode) in props)
          {
            var propObj = propNode as JsonObject;
            var typeLabel = DescribeSchemaType(propObj);
            var reqLabel = requiredSet.Contains(name) ? "Yes" : "No";
            var desc = propObj?["description"]?.GetValue<string>() ?? string.Empty;
            sb.Append($"| `{EscapeCell(name)}` | `{EscapeCell(typeLabel)}` | {reqLabel} | {EscapeCell(desc)} |\n");
          }
        }
        else
        {
          sb.Append("#### Input Fields\n\nAccepts an empty JSON object `{}`.\n");
        }

        var outProps = capability.OutputSchema()["properties"] as JsonObject;
        if (outProps is { Count: > 0 })
        {
          var fieldList = string.Join(", ", outProps.Select(p => $"`{p.Key}`"));
          sb.Append($"\n#### Output Fields\n\n{fieldList}\n");
        }
      }
    }

    return sb.ToString();
  }

  private static string BuildCliMarkdown(IReadOnlyList<(string Command, string Use, string Help)> commands)
  {
    var sb = new StringBuilder(8192);
    sb.Append("# Minnex Photos CLI Reference\n\n");
    sb.Append("Generated deterministically from `PhotosCli.Commands`.\n\n");
    sb.Append("Without a command, `minnex-photos` runs the local Minnex Photos engine. With a command, it acts as a CLI client or documentation tool.\n\n");

    sb.Append("## Commands Overview\n\n");
    sb.Append("| Command | Usage | Description |\n");
    sb.Append("| --- | --- | --- |\n");
    foreach (var (command, use, help) in commands)
    {
      sb.Append($"| `{EscapeCell(command)}` | `minnex-photos {EscapeCell(use)}` | {EscapeCell(help)} |\n");
    }

    sb.Append("\n## Command Details\n");
    foreach (var (command, use, help) in commands)
    {
      sb.Append($"\n### `minnex-photos {command}`\n\n");
      sb.Append("```text\n");
      sb.Append($"minnex-photos {use}\n");
      sb.Append("```\n\n");
      sb.Append($"{help}\n");
    }

    sb.Append("\n## Common Flags and Exit Codes\n\n");
    sb.Append("| Flag | Applies To | Description |\n");
    sb.Append("| --- | --- | --- |\n");
    sb.Append("| `--allow <groups>` | `call`, `mcp` | Comma-separated permission groups (`read`, `import`, `organize`, `people`, `export`, `admin`, or `all`) allowed for this invocation. |\n");
    sb.Append("| `--json` | `call`, `capabilities`, `about`, `doctor`, `pair`, `docs`, `search`, `add` | Formats command output or surface errors as structured JSON. |\n");
    sb.Append("| `--out <folder>` | `docs` | Target folder where `openapi/photos.json` and Markdown reference files are written. |\n");
    sb.Append("| `--data <folder>` | `pair`, `access-key`, engine | Overrides the active Photos library data folder for this process. |\n");
    sb.Append("| `--require-bundled-tools` | `doctor` | Fails when media tools resolve from system `PATH` rather than bundled binaries. |\n");
    sb.Append("| `--help`, `-h` | all commands | Prints command usage and help text. |\n\n");
    sb.Append("### Exit Codes\n\n");
    sb.Append("- `0`: Command succeeded.\n");
    sb.Append("- `1`: Capability error, missing dependency, or runtime check failure.\n");
    sb.Append("- `2`: Invalid CLI usage or invalid flag value.\n");

    return sb.ToString();
  }

  private static string BuildMcpMarkdown(IReadOnlyList<PhotoCapability> capabilities)
  {
    var sb = new StringBuilder(16384);
    sb.Append("# Minnex Photos MCP Server Reference\n\n");
    sb.Append("Generated deterministically from `PhotoCapabilities.Definitions()` and `McpServer`.\n\n");
    sb.Append("## Stdio Setup\n\n");
    sb.Append("```json\n");
    sb.Append("{\n");
    sb.Append("  \"mcpServers\": {\n");
    sb.Append("    \"minnex-photos\": {\n");
    sb.Append("      \"command\": \"minnex-photos\",\n");
    sb.Append("      \"args\": [\n");
    sb.Append("        \"mcp\"\n");
    sb.Append("      ]\n");
    sb.Append("    }\n");
    sb.Append("  }\n");
    sb.Append("}\n");
    sb.Append("```\n\n");
    sb.Append("By default, `minnex-photos mcp` follows the host computer's `surfaces.mcpPermissions` setting (`read` enabled by default). Pass `--allow <groups>` (for example `minnex-photos mcp --allow read,organize`) to override the allowed permission groups for that MCP server process.\n\n");

    sb.Append("## MCP Tools\n\n");
    sb.Append("| MCP Tool | Capability ID | Permission | Domain Tag | `readOnlyHint` | `destructiveHint` | `idempotentHint` | `openWorldHint` | Title |\n");
    sb.Append("| --- | --- | --- | --- | --- | --- | --- | --- | --- |\n");
    foreach (var capability in capabilities)
    {
      var annotations = capability.Tool()["annotations"]!.AsObject();
      var ro = BoolText(annotations["readOnlyHint"]);
      var dest = BoolText(annotations["destructiveHint"]);
      var idem = BoolText(annotations["idempotentHint"]);
      var ow = BoolText(annotations["openWorldHint"]);
      sb.Append($"| `{capability.ToolName}` | `{capability.Id}` | `{capability.PermissionGroup}` | {EscapeCell(capability.Tag)} | `{ro}` | `{dest}` | `{idem}` | `{ow}` | {EscapeCell(capability.Title)} |\n");
    }

    return sb.ToString();
  }

  private static string BuildPermissionsMarkdown(IReadOnlyList<PhotoCapability> capabilities)
  {
    var sb = new StringBuilder(16384);
    sb.Append("# Minnex Photos Surface Permission Groups\n\n");
    sb.Append("Generated deterministically from `PhotoPermissionGroup` and `PhotoCapabilities.Definitions()`.\n\n");

    sb.Append("## Canonical Permission Groups and Defaults\n\n");
    sb.Append("| Permission Group | Default on MCP (`surfaces.mcpPermissions`) | Default on Local HTTP API (`surfaces.apiPermissions`) | Purpose |\n");
    sb.Append("| --- | --- | --- | --- |\n");
    foreach (var group in PhotoPermissionGroup.All)
    {
      var mcpDefault = PhotoPermissionGroup.DefaultMcp.Contains(group, StringComparer.Ordinal) ? "Enabled" : "Disabled";
      var apiDefault = PhotoPermissionGroup.DefaultApi.Contains(group, StringComparer.Ordinal) ? "Enabled" : "Disabled";
      var purpose = PermissionDescriptions.TryGetValue(group, out var desc) ? desc : string.Empty;
      sb.Append($"| `{group}` | {mcpDefault} | {apiDefault} | {EscapeCell(purpose)} |\n");
    }

    sb.Append("\n## Enforcement Rules\n\n");
    sb.Append("- **MCP (`minnex-photos mcp`):** `tools/list` exposes only capabilities in active MCP permission groups, and `tools/call` rejects disabled groups with `forbidden`.\n");
    sb.Append("- **Local HTTP API (`/api/v1/{id}`):** Requires `Authorization: Bearer <launch-token>` and enforces `surfaces.apiPermissions` (`403 forbidden` with `field: \"permission\"` when disabled).\n");
    sb.Append("- **CLI (`minnex-photos call`):** Uses `surfaces.apiPermissions` by default, or overrides allowed groups for a single local invocation when `--allow <groups>` is passed.\n");
    sb.Append("- **Paired remote viewer boundary:** Paired remote viewer tokens are always refused with `403 device_scope_forbidden` on `admin` capabilities and `photos.networks.get`.\n");

    foreach (var group in PhotoPermissionGroup.All)
    {
      var inGroup = capabilities.Where(c => string.Equals(c.PermissionGroup, group, StringComparison.Ordinal)).ToArray();
      sb.Append($"\n## `{group}`\n\n");
      if (PermissionDescriptions.TryGetValue(group, out var desc))
      {
        sb.Append($"{desc}\n\n");
      }

      sb.Append("| Capability ID | MCP Tool | Kind | Domain Tag | Title |\n");
      sb.Append("| --- | --- | --- | --- | --- |\n");
      foreach (var capability in inGroup)
      {
        sb.Append($"| `{capability.Id}` | `{capability.ToolName}` | `{capability.Kind}` | {EscapeCell(capability.Tag)} | {EscapeCell(capability.Title)} |\n");
      }
    }

    return sb.ToString();
  }

  private static string DescribeSchemaType(JsonObject? schema)
  {
    if (schema is null)
    {
      return "any";
    }

    if (schema["enum"] is JsonArray enumValues && enumValues.Count > 0)
    {
      return "enum(" + string.Join(" | ", enumValues.Select(v => v?.ToString() ?? string.Empty)) + ")";
    }

    if (schema["type"] is JsonValue singleType && singleType.GetValueKind() == JsonValueKind.String)
    {
      var t = singleType.GetValue<string>();
      if (t == "array" && schema["items"] is JsonObject itemsObj)
      {
        return $"array<{DescribeSchemaType(itemsObj)}>";
      }

      return t;
    }

    if (schema["type"] is JsonArray unionTypes)
    {
      return string.Join(" | ", unionTypes.Select(v => v?.ToString() ?? string.Empty));
    }

    return "any";
  }

  private static string BoolText(JsonNode? node) =>
      node?.GetValue<bool>() == true ? "true" : "false";

  private static string EscapeCell(string text) =>
      text.Replace("|", "\\|", StringComparison.Ordinal)
          .Replace("\r\n", " ", StringComparison.Ordinal)
          .Replace("\n", " ", StringComparison.Ordinal)
          .Trim();

  private static string NormalizeLf(string text) =>
      text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

  private static void WriteUtf8(string path, string content) =>
      File.WriteAllText(path, NormalizeLf(content), Utf8NoBom);
}
