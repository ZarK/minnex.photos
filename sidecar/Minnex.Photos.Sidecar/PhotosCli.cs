// The minnex-photos command (surfaces contract). Without a command the program is the engine; with one it is a client
// of the running engine, which it starts when it is stopped: the engine stays the one process that opens the library.

using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Photos.Sidecar;

internal static class PhotosCli
{
  private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

  internal static IReadOnlyList<(string Command, string Use, string Help)> Commands { get; } = new[]
  {
    ("search", "search <words>", "Finds photos by what they show. Prints each photo with its id, day and place."),
    ("add", "add <folder>", "Adds the photos in a folder to the library. The engine reads the folder in the background."),
    ("open", "open", "Starts the app and opens it in the browser."),
    ("call", "call <id> [<json> | -] [--allow <groups>] [--json]", "Runs a capability with JSON (or - for standard input) and prints JSON. --allow accepts read, import, organize, people, export, admin, or all."),
    ("capabilities", "capabilities [--json]", "Lists the capabilities with permission groups and tags. With --json, includes input and output schemas."),
    ("about", "about [--json]", "Shows the name, version, app id, license, notices and data folder."),
    ("doctor", "doctor [--json] [--require-bundled-tools]", "Checks the folders, the sync warnings, the app record, the token file, and bundled media tools."),
    ("docs", "docs --out <folder> [--json]", "Writes deterministic OpenAPI 3.1.0 and Markdown surface reference documentation to a folder."),
    (McpServer.CommandName, $"{McpServer.CommandName} [--allow <groups>]", "Starts the MCP server on standard input and output. --allow accepts read, import, organize, people, export, admin, or all."),
    ("pair", "pair [--json] [--data <folder>]", "Enables network access and prints an ASCII QR code and 8-character pairing code."),
    (AccessKeyCommand.CommandName, $"{AccessKeyCommand.CommandName} [renew] [--data <folder>]", "Shows or replaces the key other devices open the library with."),
  };

  /// <summary>Whether the arguments are a command, not options of the engine.</summary>
  public static bool IsCommand(string[] args) => args.Length > 0 && (!args[0].StartsWith("--", StringComparison.Ordinal) || args[0] == "--help");

  public static async Task<int> RunAsync(string[] args, ICredentialStore credentials, TextReader input, TextWriter output, TextWriter error)
  {
    var json = false;
    var requireBundledTools = false;
    string? rawAllow = null;
    var hasAllowFlag = false;
    string? outDirectory = null;
    var hasOutFlag = false;
    var wordsList = new List<string>();

    for (var i = 0; i < args.Length; i++)
    {
      var arg = args[i];
      if (arg == "--json")
      {
        json = true;
      }
      else if (arg == "--require-bundled-tools")
      {
        requireBundledTools = true;
      }
      else if (arg == "--out")
      {
        hasOutFlag = true;
        if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
        {
          await error.WriteLineAsync("Pass an output folder after --out: minnex-photos docs --out <folder>.");
          return 2;
        }

        outDirectory = args[++i];
      }
      else if (arg.StartsWith("--out=", StringComparison.Ordinal))
      {
        hasOutFlag = true;
        outDirectory = arg["--out=".Length..].Trim();
        if (string.IsNullOrWhiteSpace(outDirectory))
        {
          await error.WriteLineAsync("Pass a non-empty output folder: minnex-photos docs --out <folder>.");
          return 2;
        }
      }
      else if (arg == "--allow")
      {
        hasAllowFlag = true;
        if (i + 1 >= args.Length)
        {
          _ = PhotoPermissionGroup.TryParseAllowFlag(null, out _, out var missingError);
          await error.WriteLineAsync(missingError);
          return 2;
        }

        rawAllow = rawAllow is null ? args[++i] : $"{rawAllow},{args[++i]}";
      }
      else if (arg.StartsWith("--allow=", StringComparison.Ordinal))
      {
        hasAllowFlag = true;
        var part = arg["--allow=".Length..];
        rawAllow = rawAllow is null ? part : $"{rawAllow},{part}";
      }
      else
      {
        wordsList.Add(arg);
      }
    }

    var words = wordsList.ToArray();
    var command = words.Length > 0 ? words[0] : "--help";
    if (command is "--help" or "help" or "-h")
    {
      await output.WriteLineAsync(Usage(words.Length > 1 ? words[1] : null));
      return 0;
    }

    if (words.Skip(1).Contains("--help", StringComparer.Ordinal))
    {
      await output.WriteLineAsync(Usage(command));
      return 0;
    }

    IReadOnlyList<string>? allowOverride = null;
    if (hasAllowFlag)
    {
      if (command is not (McpServer.CommandName or "call"))
      {
        await error.WriteLineAsync($"--allow applies only to '{McpServer.CommandName}' and 'call'.");
        await error.WriteLineAsync(Usage(Commands.Any(entry => entry.Command == command) ? command : null));
        return 2;
      }

      if (!PhotoPermissionGroup.TryParseAllowFlag(rawAllow, out var parsedAllow, out var allowError))
      {
        await error.WriteLineAsync(allowError);
        return 2;
      }

      allowOverride = parsedAllow;
    }

    if (hasOutFlag && command != "docs")
    {
      await error.WriteLineAsync("--out applies only to 'docs'.");
      await error.WriteLineAsync(Usage(Commands.Any(entry => entry.Command == command) ? command : null));
      return 2;
    }

    try
    {
      switch (command)
      {
        case McpServer.CommandName when words.Length == 1:
          McpServer server = allowOverride is not null
              ? new McpServer(
                  (capability, arguments, token) => EngineClient.CallWithCliAllowAsync(capability.Id, arguments, allowOverride, token),
                  allowOverride)
              : new McpServer(
                  (capability, arguments, token) => EngineClient.CallWithCliAllowAsync(capability.Id, arguments, new[] { capability.PermissionGroup }, token),
                  EngineClient.McpPermissionsAsync);
          await server.ServeAsync(input, output).ConfigureAwait(false);
          return 0;
        case "pair":
          return await NetworkDevicesService.RunPairCliAsync(args[1..], output, error).ConfigureAwait(false);
        case AccessKeyCommand.CommandName:
          return AccessKeyCommand.Run(args[1..], credentials, output, error);
        case "capabilities" when words.Length == 1:
          return Capabilities(json, output);
        case "about" when words.Length == 1:
          return About(json, output);
        case "doctor" when words.Length == 1:
          return await DoctorAsync(json, requireBundledTools, output).ConfigureAwait(false);
        case "docs" when words.Length == 1:
          return await DocsAsync(outDirectory, json, output, error).ConfigureAwait(false);
        case "open" when words.Length == 1:
          return await OpenAsync(output).ConfigureAwait(false);
        case "call" when words.Length is 2 or 3:
          await output.WriteLineAsync((await CallAsync(words[1], words.Length == 3 ? words[2] : "{}", input, allowOverride).ConfigureAwait(false))?.ToJsonString(Pretty) ?? "null");
          return 0;
        case "search" when words.Length > 1:
          return Printed(await CallAsync("photos.photos.search", new JsonObject { ["meaning"] = string.Join(' ', words[1..]) }.ToJsonString(), input, null).ConfigureAwait(false), json, output, PhotoLines);
        case "add" when words.Length == 2:
          return Printed(await CallAsync("photos.imports.start", new JsonObject { ["folder"] = Path.GetFullPath(words[1]) }.ToJsonString(), input, null).ConfigureAwait(false), json, output, node => new[] { node?["summary"]?.GetValue<string>() ?? string.Empty });
        default:
          await error.WriteLineAsync(Usage(Commands.Any(entry => entry.Command == command) ? command : null));
          return 2;
      }
    }
    catch (CapabilityProblem problem)
    {
      if (json)
      {
        await output.WriteLineAsync(problem.Surface().Body().ToJsonString());
      }
      else
      {
        await error.WriteLineAsync(problem.Message);
      }

      return 1;
    }
  }

  private static string Usage(string? command)
  {
    if (Commands.FirstOrDefault(entry => entry.Command == command) is { Command: not null } one)
    {
      return $"Use: minnex-photos {one.Use}\n\n{one.Help}";
    }

    return "Use: minnex-photos <command>\n\n" + string.Join('\n', Commands.Select(entry => $"  {entry.Use,-52} {entry.Help}"))
        + "\n\nWithout a command the program is the engine of the app. `minnex-photos <command> --help` shows one command.";
  }

  private static async Task<JsonNode?> CallAsync(string id, string inputText, TextReader input, IReadOnlyList<string>? allowOverride)
  {
    var capability = PhotoCapabilities.Definitions().Find(id) ?? throw new CapabilityProblem($"There is no capability {id}. Run minnex-photos capabilities.", "unknown_capability");
    if (allowOverride is not null && !allowOverride.Contains(capability.PermissionGroup, StringComparer.Ordinal))
    {
      throw new CapabilityProblem(
          $"Capability '{capability.Id}' requires the '{capability.PermissionGroup}' permission group.",
          "forbidden",
          field: "permission",
          hint: $"Pass --allow {capability.PermissionGroup} or --allow all.");
    }

    var arguments = PhotoCapability.ParseInput(inputText == "-" ? await input.ReadToEndAsync().ConfigureAwait(false) : inputText);
    capability.Check(arguments);
    return allowOverride is not null
        ? await EngineClient.CallWithCliAllowAsync(id, arguments, allowOverride, CancellationToken.None).ConfigureAwait(false)
        : await EngineClient.CallAsync(id, arguments, CancellationToken.None).ConfigureAwait(false);
  }

  private static int Printed(JsonNode? value, bool json, TextWriter output, Func<JsonNode?, IEnumerable<string>> lines)
  {
    if (json)
    {
      output.WriteLine(value?.ToJsonString(Pretty) ?? "null");
    }
    else
    {
      foreach (var line in lines(value))
      {
        output.WriteLine(line);
      }
    }

    return 0;
  }

  private static IEnumerable<string> PhotoLines(JsonNode? page)
  {
    var items = page?["items"] as JsonArray ?? new JsonArray();
    yield return $"{page?["total"]?.GetValue<int>() ?? items.Count} photos";
    foreach (var item in items)
    {
      yield return string.Join("  ", new[] { item?["id"]?.GetValue<string>(), item?["takenAt"]?.GetValue<string>(), item?["place"]?.GetValue<string>() }.Where(part => part is not null));
    }
  }

  private static int Capabilities(bool json, TextWriter output)
  {
    var all = PhotoCapabilities.Definitions().All;
    if (json)
    {
      output.WriteLine(new JsonArray(all.Select(capability => (JsonNode)new JsonObject
      {
        ["id"] = capability.Id,
        ["title"] = capability.Title,
        ["kind"] = capability.Kind,
        ["permission"] = capability.PermissionGroup,
        ["tag"] = capability.Tag,
        ["description"] = capability.Description,
        ["input"] = capability.InputSchema(),
        ["output"] = capability.OutputSchema(),
      }).ToArray()).ToJsonString(Pretty));
    }
    else
    {
      foreach (var capability in all)
      {
        output.WriteLine($"{capability.Id,-26} {capability.Kind,-6} {capability.PermissionGroup,-9} [{capability.Tag}] {capability.Title}");
      }
    }

    return 0;
  }

  private static int About(bool json, TextWriter output)
  {
    var catalog = new AboutCatalog();
    var snapshot = catalog.BuildSnapshot();
    if (json)
    {
      var components = new JsonArray(snapshot.Components.Select(c => (JsonNode)new JsonObject
      {
        ["id"] = c.Id,
        ["name"] = c.Name,
        ["category"] = c.Category,
        ["version"] = c.Version,
        ["purpose"] = c.Purpose,
        ["license"] = c.License,
        ["source"] = c.Source,
        ["delivery"] = c.Delivery,
        ["status"] = c.Status,
        ["attribution"] = c.Attribution,
      }).ToArray());
      var about = new JsonObject
      {
        ["name"] = snapshot.Name,
        ["version"] = snapshot.Version,
        ["engineVersion"] = snapshot.EngineVersion,
        ["nodeVersion"] = snapshot.NodeVersion,
        ["userVersion"] = snapshot.UserVersion,
        ["app"] = snapshot.AppId,
        ["license"] = snapshot.License,
        ["evaluationNotice"] = snapshot.EvaluationNotice,
        ["notices"] = components,
        ["components"] = components.DeepClone(),
        ["data"] = snapshot.DataFolder,
      };
      output.WriteLine(about.ToJsonString(Pretty));
      return 0;
    }

    output.WriteLine($"{snapshot.Name} {snapshot.Version} (Engine {snapshot.EngineVersion}, Minnex Node {snapshot.NodeVersion}, Minnex User {snapshot.UserVersion})");
    output.WriteLine($"App id: {snapshot.AppId}");
    output.WriteLine($"License: {snapshot.License}");
    output.WriteLine(snapshot.EvaluationNotice);
    output.WriteLine($"Data folder: {snapshot.DataFolder ?? "not set"}");
    output.WriteLine();
    output.WriteLine("Components, tools, models, fonts, and datasets:");
    foreach (var c in snapshot.Components)
    {
      output.WriteLine($"  [{c.Category}] {c.Name} ({c.Version}) - {c.License} - {c.Purpose} ({c.Source})");
    }

    return 0;
  }

  private static async Task<int> DoctorAsync(bool json, bool requireBundledTools, TextWriter output)
  {
    var checks = new JsonArray();
    var failed = false;
    void Add(string id, string status, string message)
    {
      failed |= status == "fail";
      checks.Add(new JsonObject { ["id"] = id, ["status"] = status, ["message"] = message });
    }

    var location = LibraryLocation.Resolve();
    if (location.Folders is { } folders)
    {
      Add("folders", Directory.Exists(folders.Data) ? "pass" : "warn", $"The library folder is {folders.Data}.");
    }
    else
    {
      Add("folders", "fail", location.Problem ?? "The library folder is not known.");
    }

    foreach (var notice in location.Notices)
    {
      Add("folders.sync", "warn", notice);
    }

    var found = await MinnexAppDiscovery.DiscoverAsync(LibraryLocation.AppId).ConfigureAwait(false);
    Add("record", found.State == AppState.NotInstalled ? "warn" : "pass", found.State == AppState.NotInstalled ? "There is no app record yet: the engine has not run." : $"The app record says the app is {found.State.ToString().ToLowerInvariant()}.");
    if (found.Record?.Running is { TokenFile: { } tokenFile } && found.State == AppState.Running)
    {
      Add("token", File.Exists(tokenFile) ? "pass" : "fail", File.Exists(tokenFile) ? "The token file is there." : $"The token file {tokenFile} is missing.");
    }

    foreach (var tool in ProbeMediaTools())
    {
      var source = FormatToolSource(tool.Source);
      var meetsBundled = tool.Available && (!requireBundledTools || tool.Source == MetadataToolSource.Bundled);
      var status = meetsBundled
          ? "pass"
          : (requireBundledTools || tool.Source == MetadataToolSource.Override ? "fail" : "warn");
      failed |= status == "fail";
      var message = meetsBundled
          ? $"{tool.ToolName} {tool.Version} ({source}: {tool.ResolvedPath})."
          : (tool.Available
              ? $"{tool.ToolName} resolved from {source} instead of bundled tools ({tool.ResolvedPath})."
              : (tool.Error ?? $"{tool.ToolName} is unavailable."));
      checks.Add(new JsonObject
      {
        ["id"] = $"tools.{tool.ToolName}",
        ["status"] = status,
        ["source"] = source,
        ["path"] = tool.ResolvedPath,
        ["version"] = tool.Version,
        ["message"] = message,
      });
    }

    if (json)
    {
      output.WriteLine(checks.ToJsonString(Pretty));
    }
    else
    {
      foreach (var check in checks)
      {
        output.WriteLine($"{check!["status"]!.GetValue<string>().ToUpperInvariant(),-5} {check["message"]!.GetValue<string>()}");
      }
    }

    return failed ? 1 : 0;
  }

  internal static IReadOnlyList<MetadataToolAvailability> ProbeMediaTools(
      MetadataToolLocator? locator = null,
      Func<string, string?>? getEnvironmentVariable = null)
  {
    var readEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    var resolvedLocator = locator ?? new MetadataToolLocator(new DefaultExternalProcessLauncher(), readEnv);
    var extraction = MetadataExtractionToolOptions.FromEnvironment(readEnv);
    var decode = MediaDecodeToolOptions.FromEnvironment(readEnv);
    return new[]
    {
      resolvedLocator.Probe("exiftool", extraction.ExiftoolPath, "-ver"),
      resolvedLocator.Probe("ffprobe", extraction.FfprobePath, "-version"),
      resolvedLocator.Probe("ffmpeg", decode.FfmpegPath, "-version"),
      resolvedLocator.Probe("magick", decode.MagickPath, "-version"),
      resolvedLocator.Probe("dcraw_emu", decode.DcrawEmuPath, versionArgument: null, acceptVersionExit: ProductionMediaDecodeAdapter.IsValidDcrawEmuProbe),
    };
  }

  internal static string FormatToolSource(MetadataToolSource source) => source switch
  {
    MetadataToolSource.Override => "override",
    MetadataToolSource.Bundled => "bundled",
    MetadataToolSource.SystemPath => "system_path",
    MetadataToolSource.PlatformDefault => "platform_default",
    _ => "missing",
  };

  private static async Task<int> DocsAsync(string? outDirectory, bool json, TextWriter output, TextWriter error)
  {
    if (string.IsNullOrWhiteSpace(outDirectory))
    {
      await error.WriteLineAsync(Usage("docs"));
      return 2;
    }

    try
    {
      var summary = SurfacesDocsGenerator.Generate(outDirectory);
      if (json)
      {
        var payload = new JsonObject
        {
          ["outputDirectory"] = summary.OutputDirectory,
          ["capabilities"] = summary.CapabilityCount,
          ["cliCommands"] = summary.CliCommandCount,
          ["files"] = new JsonArray(summary.Files.Select(f => (JsonNode)f).ToArray()),
        };
        await output.WriteLineAsync(payload.ToJsonString(Pretty));
      }
      else
      {
        await output.WriteLineAsync($"Generated {summary.Files.Count} surface reference files in {summary.OutputDirectory} ({summary.CapabilityCount} capabilities, {summary.CliCommandCount} CLI commands):");
        foreach (var file in summary.Files)
        {
          await output.WriteLineAsync($"  {file}");
        }
      }

      return 0;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
    {
      if (json)
      {
        var err = new JsonObject
        {
          ["error"] = new JsonObject
          {
            ["code"] = "docs_generation_failed",
            ["message"] = ex.Message,
          },
        };
        await output.WriteLineAsync(err.ToJsonString());
      }
      else
      {
        await error.WriteLineAsync(ex.Message);
      }

      return 1;
    }
  }

  private static async Task<int> OpenAsync(TextWriter output)
  {
    using var client = await EngineClient.ConnectAsync(CancellationToken.None).ConfigureAwait(false);
    var answer = await EngineClient.SurfaceAsync(() => client.SendAsync(HttpMethod.Post, "/api/v1/auth/code")).ConfigureAwait(false);
    var url = new Uri(client.BaseAddress, $"/auth?code={answer?["code"]?.GetValue<string>()}").ToString();
    await output.WriteLineAsync(client.BaseAddress.ToString());
    using var browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    return 0;
  }
}

/// <summary>The running engine, as a client finds it through the app record.</summary>
internal static class EngineClient
{
  /// <summary>How long a client waits for an engine that it started.</summary>
  private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);

  /// <summary>Runs a capability at the engine, and starts the engine when it is stopped.</summary>
  public static async Task<JsonNode?> CallAsync(string id, JsonObject input, CancellationToken token)
  {
    using var client = await ConnectAsync(token).ConfigureAwait(false);
    return await SurfaceAsync(() => client.CallAsync(id, input, token)).ConfigureAwait(false);
  }

  /// <summary>Runs a capability at the engine on behalf of a local CLI/MCP process with an explicit allowed group list.</summary>
  public static async Task<JsonNode?> CallWithCliAllowAsync(string id, JsonObject input, IReadOnlyList<string> allowedGroups, CancellationToken token)
  {
    using var client = await ConnectAsync(token).ConfigureAwait(false);
    if (client.Record.Running?.TokenFile is not { } tokenFile)
    {
      return await SurfaceAsync(() => client.CallAsync(id, input, token)).ConfigureAwait(false);
    }

    var cliTokenFile = EngineLaunch.CliTokenFileOf(tokenFile);
    var (launchToken, cliToken) = await SurfaceAsync(async () =>
    {
      if (!File.Exists(cliTokenFile))
      {
        throw new CapabilityProblem("The running engine has no local CLI override token; restart the Minnex Photos engine to use --allow.", "unavailable");
      }

      var readLaunch = (await File.ReadAllTextAsync(tokenFile, token).ConfigureAwait(false)).Trim();
      var readCli = (await File.ReadAllTextAsync(cliTokenFile, token).ConfigureAwait(false)).Trim();
      return (readLaunch, readCli);
    }).ConfigureAwait(false);

    using var http = new HttpClient { BaseAddress = client.BaseAddress, Timeout = TimeSpan.FromMinutes(2) };
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", launchToken);
    http.DefaultRequestHeaders.TryAddWithoutValidation(EngineSurfaces.CliTokenHeader, cliToken);
    http.DefaultRequestHeaders.TryAddWithoutValidation(EngineSurfaces.SurfaceAllowHeader, string.Join(',', allowedGroups));
    using var content = new StringContent(input.ToJsonString(), Encoding.UTF8, "application/json");
    using var response = await SurfaceAsync(() => http.PostAsync(
        $"/api/v1/{Uri.EscapeDataString(id)}",
        content,
        token)).ConfigureAwait(false);
    var text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
    JsonNode? body = null;
    if (!string.IsNullOrEmpty(text))
    {
      try
      {
        body = JsonNode.Parse(text);
      }
      catch (JsonException) when (!response.IsSuccessStatusCode)
      {
        body = null;
      }
      catch (JsonException)
      {
        throw new CapabilityProblem("The engine returned invalid JSON.", "unavailable");
      }
    }

    if (!response.IsSuccessStatusCode)
    {
      throw CapabilityProblem.Of(body, $"The engine answered {(int)response.StatusCode}.");
    }

    return body;
  }

  /// <summary>Reads the persisted MCP permission groups from the running engine, failing closed when malformed.</summary>
  public static async Task<IReadOnlyList<string>> McpPermissionsAsync(CancellationToken token)
  {
    try
    {
      using var client = await ConnectAsync(token).ConfigureAwait(false);
      var descriptor = await SurfaceAsync(() => client.CapabilitiesAsync(token)).ConfigureAwait(false);
      if (descriptor?["permissions"]?["mcp"] is JsonArray array)
      {
        return PhotoPermissionGroup.Normalize(array.Select(node => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : string.Empty));
      }

      return Array.Empty<string>();
    }
    catch (CapabilityProblem)
    {
      if (LibraryLocation.Resolve().Folders is { } folders)
      {
        return IntentSettings.ReadHostPermissions(folders.DatabasePath, LibraryHost.Id, IntentSettings.McpPermissions);
      }

      return Array.Empty<string>();
    }
  }

  /// <summary>A client of the running engine; a stopped engine is started first, and one that is starting is waited for.</summary>
  public static async Task<MinnexAppClient> ConnectAsync(CancellationToken token)
  {
    var found = await DiscoverAsync(token).ConfigureAwait(false);
    if (found.State != AppState.Running)
    {
      Start();
      var until = DateTime.UtcNow + StartTimeout;
      while (found.State != AppState.Running)
      {
        if (DateTime.UtcNow > until)
        {
          throw new CapabilityProblem("Minnex Photos did not start in time. Open Minnex Photos, then ask again.", "unavailable");
        }

        await Task.Delay(250, token).ConfigureAwait(false);
        found = await DiscoverAsync(token).ConfigureAwait(false);
      }
    }

    return await SurfaceAsync(() => MinnexAppDiscovery.ConnectAsync(LibraryLocation.AppId, cancellationToken: token)).ConfigureAwait(false);
  }

  private static Task<Discovery> DiscoverAsync(CancellationToken token) =>
      SurfaceAsync(() => MinnexAppDiscovery.DiscoverAsync(LibraryLocation.AppId, cancellationToken: token));

  /// <summary>Runs a call of the storage client; its errors become the problems of the surfaces.</summary>
  public static async Task<T> SurfaceAsync<T>(Func<Task<T>> call)
  {
    try
    {
      return await call().ConfigureAwait(false);
    }
    catch (SurfaceException ex)
    {
      throw new CapabilityProblem(ex.Message, ex.Code, ex.Field, ex.Hint);
    }
    catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
    {
      throw new CapabilityProblem($"Minnex Photos could not be reached: {ex.Message}", "unavailable");
    }
  }

  private static void Start()
  {
    var program = Environment.ProcessPath ?? throw new CapabilityProblem("The path of this program is not known.", "unavailable");
    // On its own: it outlives this command and must hold no pipe of whoever runs this command. On Windows only the shell
    // starts a program without passing on the handles of this process; elsewhere the shell would open a viewer.
    var start = new ProcessStartInfo(program) { WorkingDirectory = Path.GetDirectoryName(program) };
    start.ArgumentList.Add(EngineLaunch.StopWhenIdleOption);
    if (OperatingSystem.IsWindows())
    {
      start.UseShellExecute = true;
      start.WindowStyle = ProcessWindowStyle.Hidden;
    }
    else
    {
      start.UseShellExecute = false;
      start.RedirectStandardInput = true;
      start.RedirectStandardOutput = true;
      start.RedirectStandardError = true;
    }

    using var engine = Process.Start(start) ?? throw new CapabilityProblem("Minnex Photos could not be started.", "unavailable");
  }
}
