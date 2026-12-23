using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// The engine as an MCP server (FR-33-002): the protocol, the engine address it accepts, the tools
/// answered by a running engine on a test library, the answer when no engine runs, and the `mcp`
/// command on standard input and output.
/// </summary>
internal static class McpServerTests
{
  public static async Task RunAsync()
  {
    EveryCapabilityDeclaresPermissionTagOutputAndAnnotations();
    PermissionAllowFlagsNormalizeAndRejectUnknownGroups();
    DateRangesBecomeTheFewestDateNodes();
    TripHopsGoFromWhereTheDayBeforeEnded();
    HopsGoTheWayTheirPhotosShow();
    StopsAreNamedByTownAirportOrOwnPlace();
    await SpeaksTheProtocolAsync();
    await EnforcesMcpPermissionGroupsAsync();
    await ToolsSayWhenTheEngineCannotAnswerAsync();
    await ToolsAnswerFromTheRunningEngineAsync();
    Console.WriteLine("MCP server tests passed.");
  }

  private static void EveryCapabilityDeclaresPermissionTagOutputAndAnnotations()
  {
    var all = PhotoCapabilities.Definitions().All;
    Require(all.Count >= 22, $"Expected at least 22 registered capabilities; got {all.Count}.");
    foreach (var capability in all)
    {
      Require(PhotoPermissionGroup.IsValid(capability.PermissionGroup), $"Capability {capability.Id} must declare a valid PermissionGroup; got '{capability.PermissionGroup}'.");
      Require(!string.IsNullOrWhiteSpace(capability.Tag), $"Capability {capability.Id} must declare a non-empty Tag.");
      var output = capability.OutputSchema();
      Require(output["type"]?.GetValue<string>() == "object" && output["properties"] is JsonObject, $"Capability {capability.Id} must declare an object OutputSchema with properties.");
      var tool = capability.Tool();
      var annotations = tool["annotations"] as JsonObject ?? throw new InvalidOperationException($"Capability {capability.Id} tool must declare annotations.");
      Require(annotations["readOnlyHint"]?.GetValue<bool>() == !capability.Write, $"Capability {capability.Id} readOnlyHint must match !Write.");
      Require(annotations["destructiveHint"]?.GetValueKind() is JsonValueKind.True or JsonValueKind.False, $"Capability {capability.Id} must declare boolean destructiveHint.");
      Require(annotations["idempotentHint"]?.GetValueKind() is JsonValueKind.True or JsonValueKind.False, $"Capability {capability.Id} must declare boolean idempotentHint.");
      Require(annotations["openWorldHint"]?.GetValue<bool>() == false, $"Capability {capability.Id} must set openWorldHint false.");
    }

    Require(all.Single(c => c.Id == "photos.exports.preview").PermissionGroup == PhotoPermissionGroup.Export, "photos.exports.preview requires the export permission group.");
    Require(all.Single(c => c.Id == "photos.exports.start").PermissionGroup == PhotoPermissionGroup.Export, "photos.exports.start requires the export permission group.");
    Require(all.Single(c => c.Id == "photos.exports.get").PermissionGroup == PhotoPermissionGroup.Read, "photos.exports.get uses the read permission group.");
    Require(all.Single(c => c.Id == "photos.people.link").PermissionGroup == PhotoPermissionGroup.People, "photos.people.link requires the people permission group.");
    Require(all.Single(c => c.Id == "photos.imports.start").PermissionGroup == PhotoPermissionGroup.Import, "photos.imports.start requires the import permission group.");
    Require(all.Single(c => c.Id == "photos.jobs.cancel") is { PermissionGroup: PhotoPermissionGroup.Import, DestructiveHint: true, IdempotentHint: true }, "photos.jobs.cancel is import, destructive, and idempotent.");
  }

  private static void PermissionAllowFlagsNormalizeAndRejectUnknownGroups()
  {
    Require(PhotoPermissionGroup.TryParseAllowFlag("people,read,people", out var groups, out var error) && error is null && groups.SequenceEqual(new[] { "read", "people" }), "Comma-separated groups normalize in canonical order.");
    Require(PhotoPermissionGroup.TryParseAllowFlag("all", out var allGroups, out _) && allGroups.SequenceEqual(PhotoPermissionGroup.All), "'all' expands to all six canonical groups.");
    foreach (var bad in new[] { "", " ", "bogus", "read,bogus", "read,", "ALL" })
    {
      Require(!PhotoPermissionGroup.TryParseAllowFlag(bad, out _, out var badError) && badError is not null && PhotoPermissionGroup.All.All(group => badError.Contains(group, StringComparison.Ordinal)),
          $"Invalid --allow '{bad}' must fail and list all six valid permission groups; got '{badError}'.");
    }
  }

  private static void DateRangesBecomeTheFewestDateNodes()
  {
    Require(PhotoCapabilities.DateNodes(new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 31)).SequenceEqual(new[] { "date:2024" }), "A whole year is its year node.");
    var mixed = PhotoCapabilities.DateNodes(new DateOnly(2023, 12, 31), new DateOnly(2025, 3, 2));
    Require(mixed.SequenceEqual(new[] { "date:2023-12-31", "date:2024", "date:2025-01", "date:2025-02", "date:2025-03-01", "date:2025-03-02" }), $"A range is days, months and years; got {string.Join(", ", mixed)}.");
    Require(PhotoCapabilities.DateNodes(new DateOnly(2024, 2, 1), new DateOnly(2024, 2, 29)).SequenceEqual(new[] { "date:2024-02" }), "A whole month in a leap year is its month node.");
    RequireThrows<CapabilityProblem>(() => PhotoCapabilities.DateNodes(new DateOnly(2024, 2, 2), new DateOnly(2024, 2, 1)), "A range that ends before it starts is refused.");
  }

  private static void TripHopsGoFromWhereTheDayBeforeEnded()
  {
    var legs = JsonNode.Parse("""
        {"home":{"lat":59.88,"lon":10.61},"days":[
          {"date":"2024-07-01","metres":2000,"stops":[{"lat":45.89,"lon":8.52},{"lat":45.891,"lon":8.521}]},
          {"date":"2024-07-02","metres":0,"stops":[{"lat":45.892,"lon":8.519}]},
          {"date":"2024-07-03","metres":40000,"stops":[{"lat":43.29,"lon":13.71},{"lat":43.35,"lon":13.70},{"lat":43.29,"lon":13.71}]}
        ]}
        """)!.AsObject();
    var (hops, wayHome) = PhotoCapabilities.TripHops(legs);
    Require(hops.Select(hop => hop.Date).SequenceEqual(new[] { "2024-07-01", "2024-07-03" }), $"A day that stayed where the day before ended has no hop; got {string.Join(", ", hops.Select(hop => hop.Date))}.");
    Require(hops[0].Points[0].Home && hops[0].Points.Count == 2, "The first hop starts at home and ends where the day ended.");
    Require(hops[1].Points.Count == 4 && Math.Abs(hops[1].Points[0].Lat - 45.892) < 1e-9, "A hop starts where the day before ended and goes through the day's stops.");
    Require(hops[1].Metres > 500_000 && hops[1].Metres < 600_000, $"A hop's distance is the way to the first stop and the day's own metres; got {hops[1].Metres}.");
    Require(wayHome is { } home && home.Points[^1].Home && home.Date is null, "After the last day comes the way home.");
    var thinned = PhotoCapabilities.Thinned(new JsonArray(Enumerable.Range(0, 1000).Select(i => (JsonNode)i).ToArray()), 300);
    Require(thinned.Count == 300 && thinned[0]!.GetValue<int>() == 0 && thinned[^1]!.GetValue<int>() == 999, "A long path keeps its first and last point.");
  }

  private static void HopsGoTheWayTheirPhotosShow()
  {
    var drive = PhotoCapabilities.HopMode(515_000, new Dictionary<string, int> { ["In a car"] = 159, ["Car"] = 15, ["Airplane window"] = 20 });
    Require(drive.Mode == "car" && drive.Evidence!.Contains("174 photos in a car", StringComparison.Ordinal), $"A long day with mostly car photos is a drive; got {drive}.");
    Require(PhotoCapabilities.HopMode(1_018_000, new Dictionary<string, int> { ["Airport"] = 1 }).Mode == "flight", "A long hop without car photos is a flight.");
    Require(PhotoCapabilities.HopMode(1_563_000, new Dictionary<string, int>()).Mode == "flight", "A long hop without photos that tell is a flight.");
    Require(PhotoCapabilities.HopMode(38_000, new Dictionary<string, int> { ["Sailing"] = 555, ["On a boat"] = 560, ["Car"] = 1 }).Mode == "boat", "A day of sailing photos is a hop by boat.");
    Require(PhotoCapabilities.HopMode(131_000, new Dictionary<string, int> { ["Mountains"] = 34 }).Mode is null, "Photos that show no way of travel tell no mode.");
  }

  private static void StopsAreNamedByTownAirportOrOwnPlace()
  {
    var point = new PhotoCapabilities.HopPoint(45.63, 8.72);
    var airport = JsonNode.Parse("""{"placeHow":"airport","local":"Oslo Airport, Gardermoen (OSL)","town":"Ullensaker"}""")!.AsObject();
    Require(PhotoCapabilities.PointName(airport, point, false) == "Oslo Airport (OSL)", "An airport is named by its short name and code.");
    var island = JsonNode.Parse("""{"local":"Grip","town":"Kristiansund","entities":[{"level":"town","lat":45.0,"lon":8.0}]}""")!.AsObject();
    Require(PhotoCapabilities.PointName(island, point, false) == "Grip", "A stop far from its town's own point is named by its own place.");
    var town = JsonNode.Parse("""{"local":"Aurora","town":"Gallarate","entities":[{"level":"town","lat":45.631,"lon":8.721}]}""")!.AsObject();
    Require(PhotoCapabilities.PointName(town, point, false) == "Gallarate", "A stop in its town is named by the town.");
    var open = JsonNode.Parse("""{"county":"Attica","country":"Greece"}""")!.AsObject();
    Require(PhotoCapabilities.PointName(open, point, true) == "Attica" && PhotoCapabilities.PointName(open, point, false).Length == 0, "Only the ends of a hop fall back to the county.");
  }

  private static async Task SpeaksTheProtocolAsync()
  {
    var server = new McpServer(NoEngine);

    var initialized = await CallAsync(server, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
    Require(initialized["result"]!["protocolVersion"]!.GetValue<string>() == "2025-06-18", "A known protocol version is answered with itself.");
    Require(initialized["result"]!["capabilities"]!["tools"] is JsonObject, "The server offers tools.");
    Require(initialized["result"]!["instructions"]!.GetValue<string>().Contains("Active permission groups: read.", StringComparison.Ordinal), "Default initialize instructions report active read permission group.");
    var newer = await CallAsync(server, """{"jsonrpc":"2.0","id":"a","method":"initialize","params":{"protocolVersion":"2099-01-01"}}""");
    Require(newer["result"]!["protocolVersion"]!.GetValue<string>() == McpServer.ProtocolVersions[^1] && newer["id"]!.GetValue<string>() == "a", "An unknown version is answered with the newest known one, under the request's id.");

    Require(await server.HandleAsync(Parse("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""), CancellationToken.None) is null, "A notification has no answer.");

    var listed = await CallAsync(server, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
    var tools = listed["result"]!["tools"]!.AsArray().Select(tool => tool!.AsObject()).ToList();
    var expectedReadTools = PhotoCapabilities.Definitions()
        .All
        .Where(capability => capability.PermissionGroup == PhotoPermissionGroup.Read)
        .Select(capability => capability.ToolName)
        .ToArray();
    Require(expectedReadTools.Length >= 34 && tools.Select(tool => tool["name"]!.GetValue<string>()).SequenceEqual(expectedReadTools), $"tools/list names only the capabilities in the read permission group by default; got {tools.Count} tools.");
    Require(tools.All(tool => tool["annotations"]!["readOnlyHint"]!.GetValue<bool>() && !tool["annotations"]!["destructiveHint"]!.GetValue<bool>() && tool["annotations"]!["idempotentHint"]!.GetValue<bool>() && tool["inputSchema"]!["type"]!.GetValue<string>() == "object"), "Every default read tool has accurate MCP annotations and an object schema.");
    Require(tools.Single(tool => tool["name"]!.GetValue<string>() == "photos_photos_get")["inputSchema"]!["required"]!.AsArray().Single()!.GetValue<string>() == "id", "get_photo requires the photo id.");

    Require(!tools.Any(tool => tool["name"]!.GetValue<string>() == "photos_imports_start"), "A capability in a disabled permission group is omitted from tools/list.");
    Require(!tools.Any(tool => tool["name"]!.GetValue<string>() is "photos_exports_preview" or "photos_exports_start" or "photos_people_link" or "photos_jobs_pause" or "photos_jobs_resume" or "photos_jobs_cancel"), "Export, people, and import tools are omitted when only read is active.");

    var forbiddenExport = await CallToolAsync(server, "photos_exports_start", """{"folder":"C:\\Exports","view":{}}""");
    Require(forbiddenExport["result"]!["isError"]!.GetValue<bool>(), $"Calling a disabled group tool returns isError true; got {forbiddenExport.ToJsonString()}.");
    var forbiddenError = JsonNode.Parse(Text(forbiddenExport))!["error"]!.AsObject();
    Require(forbiddenError["code"]!.GetValue<string>() == "forbidden"
        && forbiddenError["field"]!.GetValue<string>() == "permission"
        && forbiddenError["message"]!.GetValue<string>().Contains("export", StringComparison.Ordinal)
        && forbiddenError["hint"]!.GetValue<string>().Contains("--allow export", StringComparison.Ordinal)
        && !forbiddenError["hint"]!.GetValue<string>().Contains("Settings", StringComparison.Ordinal),
        $"Disabled fixed-group MCP tool returns code forbidden naming --allow export without Settings; got {forbiddenError.ToJsonString()}.");
    var unknownField = await CallToolAsync(server, "photos_days_get", """{"date":"2024-01-01","nope":1}""");
    Require(unknownField["result"]!["isError"]!.GetValue<bool>() && JsonNode.Parse(Text(unknownField))!["error"]!["code"]!.GetValue<string>() == "invalid_input", $"An unknown field is the error body invalid_input; got {unknownField.ToJsonString()}.");

    var unknownTool = await CallAsync(server, """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"delete_photo","arguments":{}}}""");
    Require(unknownTool["error"]!["code"]!.GetValue<int>() == -32602, "An unknown tool is a parameter error.");
    var unknownMethod = await CallAsync(server, """{"jsonrpc":"2.0","id":4,"method":"resources/write"}""");
    Require(unknownMethod["error"]!["code"]!.GetValue<int>() == -32601, "An unknown method is reported.");
    var badId = await CallAsync(server, """{"jsonrpc":"2.0","id":{"x":1},"method":"ping"}""");
    Require(badId["error"]!["code"]!.GetValue<int>() == -32600 && badId["id"] is null, "An id that is not a string or a number is refused with null response id.");
    var badArgument = await CallAsync(server, """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"photos_days_get","arguments":{"date":"14.06.2025"}}}""");
    Require(badArgument["result"]!["isError"]!.GetValue<bool>() && Text(badArgument).Contains("YYYY-MM-DD", StringComparison.Ordinal), "A wrong argument is a tool error that says what is expected.");
  }

  private static async Task EnforcesMcpPermissionGroupsAsync()
  {
    string? invokedId = null;
    IReadOnlyList<string> dynamicGroups = new[] { PhotoPermissionGroup.Read, PhotoPermissionGroup.People, PhotoPermissionGroup.Export };
    var server = new McpServer(
        (capability, _, _) =>
        {
          invokedId = capability.Id;
          return Task.FromResult<JsonNode?>(new JsonObject { ["changeId"] = "chg_1", ["summary"] = $"Ran {capability.Id}." });
        },
        _ => Task.FromResult(dynamicGroups));

    var init = await CallAsync(server, """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
    Require(init["result"]!["instructions"]!.GetValue<string>().Contains("Active permission groups: read, people, export.", StringComparison.Ordinal),
        $"Initialize instructions list active groups; got {init.ToJsonString()}.");

    var listed = await CallAsync(server, """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
    var toolNames = listed["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
    Require(toolNames.Contains("photos_people_link") && toolNames.Contains("photos_exports_preview") && toolNames.Contains("photos_exports_start") && !toolNames.Contains("photos_imports_start"),
        $"tools/list includes only read, people, and export tools; got {string.Join(", ", toolNames)}.");

    var calledPeople = await CallToolAsync(server, "photos_people_link", """{"person":"Anna","contact":{"app":"contacts","kind":"person","id":"c1"}}""");
    Require(calledPeople["result"]?["isError"] is null && invokedId == "photos.people.link", $"Permitted write tool executes; got {calledPeople.ToJsonString()}.");

    invokedId = null;
    var blockedImport = await CallToolAsync(server, "photos_imports_start", """{"folder":"C:\\Photos"}""");
    Require(blockedImport["result"]!["isError"]!.GetValue<bool>() && invokedId is null, "Disabled import group is rejected before invoking the engine.");
    var blockedErr = JsonNode.Parse(Text(blockedImport))!["error"]!;
    Require(blockedErr["code"]!.GetValue<string>() == "forbidden" && blockedErr["hint"]!.GetValue<string>().Contains("import", StringComparison.Ordinal),
        $"Blocked import error names import group; got {blockedErr.ToJsonString()}.");

    // Empty permission set denies even read tools and reports none in initialize instructions.
    dynamicGroups = Array.Empty<string>();
    var emptyInit = await CallAsync(server, """{"jsonrpc":"2.0","id":3,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
    Require(emptyInit["result"]!["instructions"]!.GetValue<string>().Contains("Active permission groups: none.", StringComparison.Ordinal),
        $"Empty permission set reports none; got {emptyInit.ToJsonString()}.");
    var emptyList = await CallAsync(server, """{"jsonrpc":"2.0","id":4,"method":"tools/list"}""");
    Require(emptyList["result"]!["tools"]!.AsArray().Count == 0, "Empty permission set exposes zero tools.");
    var blockedRead = await CallToolAsync(server, "photos_summaries_get", "{}");
    Require(blockedRead["result"]!["isError"]!.GetValue<bool>() && JsonNode.Parse(Text(blockedRead))!["error"]!["code"]!.GetValue<string>() == "forbidden",
        "Empty permission set rejects read tools with forbidden.");
  }

  private static async Task ToolsSayWhenTheEngineCannotAnswerAsync()
  {
    var answer = await CallAsync(new McpServer(NoEngine), """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"photos_summaries_get","arguments":{}}}""");
    Require(answer["result"]!["isError"]!.GetValue<bool>() && Text(answer).Contains("unavailable", StringComparison.Ordinal), $"Without an engine a tool gives the error body; got {answer.ToJsonString()}.");
  }

  private static async Task ToolsAnswerFromTheRunningEngineAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var march = library.AddItem("m1", "2024/03/a.jpg", "2024-03-02T09:00:00");
    var july = library.AddItem("m2", "2024/07/b.jpg", "2024-07-14T10:30:05");
    var video = library.AddItem("m3", "2024/07/c.mp4", "2024-07-20T18:00:00", mimeType: "video/mp4", durationSeconds: 4);
    library.MarkAllChecked();
    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    try
    {
      var server = new McpServer(AtEngine(sidecar.Http));
      var summary = await WaitForAsync(server, "photos_summaries_get", "{}", value => value["photosAndVideos"]?.GetValue<int>() == 3);
      Require(summary["firstDay"]!.GetValue<string>() == "2024-03-02" && summary["lastDay"]!.GetValue<string>() == "2024-07-20", $"The summary has the first and last day; got {summary.ToJsonString()}.");

      var all = await ToolAsync(server, "photos_photos_search", "{}");
      Require(Ids(all).SequenceEqual(new[] { video.Id, july.Id, march.Id }), $"Without filters the newest photo comes first; got {all.ToJsonString()}.");
      var first = Photos(all).First();
      Require(first["takenAt"]!.GetValue<string>().StartsWith("2024-07-20T18:00:00", StringComparison.Ordinal) && first["kind"]!.GetValue<string>() == "video", $"A photo has its time and kind; got {first.ToJsonString()}.");

      var oldest = await ToolAsync(server, "photos_photos_search", """{"order":"oldest","limit":2}""");
      Require(Ids(oldest).SequenceEqual(new[] { march.Id, july.Id }) && oldest["next"]!.GetValue<string>() == "2" && oldest["total"]!.GetValue<int>() == 3, $"Pages are in the order asked, with the next cursor; got {oldest.ToJsonString()}.");
      var rest = await ToolAsync(server, "photos_photos_search", """{"order":"oldest","limit":2,"cursor":"2"}""");
      Require(Ids(rest).SequenceEqual(new[] { video.Id }) && rest["next"] is null, "The last page has no next cursor.");

      var inJuly = await ToolAsync(server, "photos_photos_search", """{"from":"2024-07-01","to":"2024-07-31"}""");
      Require(Ids(inJuly).ToHashSet().SetEquals(new[] { july.Id, video.Id }), $"from and to keep the days between them; got {inJuly.ToJsonString()}.");
      var videos = await ToolAsync(server, "photos_photos_search", """{"kind":"video"}""");
      Require(Ids(videos).SequenceEqual(new[] { video.Id }), $"kind video keeps the videos; got {videos.ToJsonString()}.");
      var stills = await ToolAsync(server, "photos_photos_search", """{"kind":"photo","from":"2024-07-01"}""");
      Require(Ids(stills).SequenceEqual(new[] { july.Id }), $"Filters combine; got {stills.ToJsonString()}.");

      var day = await ToolAsync(server, "photos_days_get", """{"date":"2024-03-02"}""");
      Require(day["date"]!.GetValue<string>() == "2024-03-02" && Ids(day["photos"]!.AsObject()).SequenceEqual(new[] { march.Id }), $"get_day has the day's photos; got {day.ToJsonString()}.");

      var photo = await CallToolAsync(server, "photos_photos_get", new JsonObject { ["id"] = july.Id }.ToJsonString());
      var content = photo["result"]!["content"]!.AsArray();
      var detail = JsonNode.Parse(content[0]!["text"]!.GetValue<string>())!;
      Require(detail["id"]!.GetValue<string>() == july.Id && detail["takenAt"]!.GetValue<string>().StartsWith("2024-07-14T10:30:05", StringComparison.Ordinal), $"get_photo has the photo's details; got {detail.ToJsonString()}.");
      Require(detail["files"]!.AsArray().Single()!["path"]!.GetValue<string>() == "2024/07/b.jpg", "get_photo names the photo's file.");
      Require(content.Count == 2 && (content[1]!["type"]!.GetValue<string>() == "image" || content[1]!["text"]!.GetValue<string>().Contains("preview", StringComparison.Ordinal)), "get_photo adds the preview, or says why there is none.");

      var batch = await CallToolAsync(server, "photos_previews_get", new JsonObject { ["ids"] = new JsonArray(march.Id, july.Id, "minnex_item_00000000000000000000000000000000") }.ToJsonString());
      var batchContent = batch["result"]!["content"]!.AsArray();
      var listedPhotos = JsonNode.Parse(batchContent[0]!["text"]!.GetValue<string>())!["items"]!.AsArray();
      Require(listedPhotos.Select(entry => entry!["id"]!.GetValue<string>()).SequenceEqual(new[] { march.Id, july.Id, "minnex_item_00000000000000000000000000000000" }), $"get_photos lists the photos in the order asked; got {listedPhotos.ToJsonString()}.");
      Require(listedPhotos[2]!["problem"] is not null && listedPhotos[0]!["takenAt"]!.GetValue<string>().StartsWith("2024-03-02T09:00:00", StringComparison.Ordinal), "get_photos says which photo it could not read, and keeps the others.");
      Require(batchContent.Skip(1).All(block => block!["type"]!.GetValue<string>() == "image" && listedPhotos.Any(entry => entry!["id"]!.GetValue<string>() == block["title"]!.GetValue<string>())), "Each preview image is titled with its photo id.");
      var tooMany = await CallToolAsync(server, "photos_previews_get", new JsonObject { ["ids"] = new JsonArray(Enumerable.Range(0, 17).Select(i => (JsonNode)$"minnex_item_{i}").ToArray()) }.ToJsonString());
      Require(tooMany["result"]!["isError"]!.GetValue<bool>(), "More than 16 photos in one call is refused.");

      var missing = await CallAsync(server, """{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"photos_photos_get","arguments":{"id":"minnex_item_00000000000000000000000000000000"}}}""");
      Require(missing["result"]!["isError"]!.GetValue<bool>(), "An unknown photo is a tool error.");
      var nobody = await CallAsync(server, """{"jsonrpc":"2.0","id":11,"method":"tools/call","params":{"name":"photos_photos_search","arguments":{"people":["Nobody"]}}}""");
      Require(nobody["result"]!["isError"]!.GetValue<bool>() && Text(nobody).Contains("photos.people.find", StringComparison.Ordinal), "A name that is no one points to find_people.");

    }
    finally
    {
      await sidecar.StopAsync();
    }
  }

  private static async Task<JsonObject> WaitForAsync(McpServer server, string tool, string arguments, Func<JsonNode, bool> ready)
  {
    var deadline = Stopwatch.StartNew();
    while (true)
    {
      var answer = await CallToolAsync(server, tool, arguments);
      if (answer["result"]?["isError"] is null && JsonNode.Parse(Text(answer)) is JsonObject value && ready(value))
      {
        return value;
      }

      if (deadline.Elapsed > TimeSpan.FromSeconds(60))
      {
        throw new InvalidOperationException($"The engine did not answer {tool} as expected in time; last answer {answer.ToJsonString()}.");
      }

      await Task.Delay(250);
    }
  }

  private static async Task<JsonObject> ToolAsync(McpServer server, string tool, string arguments)
  {
    var answer = await CallToolAsync(server, tool, arguments);
    Require(answer["result"]?["isError"] is null, $"{tool} answers without an error; got {answer.ToJsonString()}.");
    return JsonNode.Parse(Text(answer))!.AsObject();
  }

  private static Task<JsonObject> CallToolAsync(McpServer server, string tool, string arguments) =>
      CallAsync(server, new JsonObject
      {
        ["jsonrpc"] = "2.0",
        ["id"] = 1,
        ["method"] = "tools/call",
        ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = JsonNode.Parse(arguments) },
      }.ToJsonString());

  private static async Task<JsonObject> CallAsync(McpServer server, string request) =>
      await server.HandleAsync(Parse(request), CancellationToken.None) ?? throw new InvalidOperationException("A request had no answer.");

  private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

  private static string Text(JsonObject answer) => answer["result"]!["content"]![0]!["text"]!.GetValue<string>();

  private static IEnumerable<JsonObject> Photos(JsonObject page) => page["items"]!.AsArray().Select(photo => photo!.AsObject());

  private static string[] Ids(JsonObject page) => Photos(page).Select(photo => photo["id"]!.GetValue<string>()).ToArray();

  private static Task<JsonNode?> NoEngine(PhotoCapability capability, JsonObject input, CancellationToken token) =>
      throw new CapabilityProblem("Minnex Photos is not running.", "unavailable");

  /// <summary>Calls the capability API of a test engine, as minnex-photos does.</summary>
  private static Func<PhotoCapability, JsonObject, CancellationToken, Task<JsonNode?>> AtEngine(HttpClient http) => async (capability, input, token) =>
  {
    using var response = await http.PostAsync($"/api/v1/{capability.Id}", new StringContent(input.ToJsonString(), System.Text.Encoding.UTF8, "application/json"), token);
    var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(token));
    return response.IsSuccessStatusCode ? body : throw CapabilityProblem.Of(body, $"The engine answered {response.StatusCode}.");
  };

  private static void RequireThrows<T>(Action action, string message)
      where T : Exception
  {
    try
    {
      action();
    }
    catch (T)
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
