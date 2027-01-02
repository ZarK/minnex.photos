using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;
using Tjalve.Minnex.Storage.Surfaces;

/// <summary>
/// Contract, route-boundary, and end-to-end parity tests across all six capability permission groups
/// (<c>read</c>, <c>import</c>, <c>organize</c>, <c>people</c>, <c>export</c>, and <c>admin</c>) over
/// HTTP (<c>/api/v1/*</c>), CLI (<c>minnex-photos call</c>), and MCP (<c>minnex-photos mcp</c>).
/// </summary>
internal static class CapabilityParityTests
{
  private static readonly Regex StrictIdRegex = new("^photos\\.[a-z][a-z0-9]*\\.[a-z][a-z0-9]*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

  public static async Task RunAsync()
  {
    VerifyCapabilityContracts();
    VerifyOnlyGuiBridgesRemainOutsideRegistry();
    await VerifyEndToEndParityAcrossSurfacesAndGroupsAsync();
    Console.WriteLine("Capability parity tests passed.");
  }

  private static void VerifyCapabilityContracts()
  {
    var definitions = PhotoCapabilities.Definitions();
    var all = definitions.All;
    Require(all.Count >= 79, $"Expected at least 79 capabilities across all UI domains; got {all.Count}.");

    var seenIds = new HashSet<string>(StringComparer.Ordinal);
    var seenTools = new HashSet<string>(StringComparer.Ordinal);
    var groupsRepresented = new HashSet<string>(StringComparer.Ordinal);

    foreach (var capability in all)
    {
      Require(seenIds.Add(capability.Id), $"Duplicate capability ID '{capability.Id}'.");
      Require(seenTools.Add(capability.ToolName), $"Duplicate MCP tool name '{capability.ToolName}'.");
      Require(StrictIdRegex.IsMatch(capability.Id) && PhotoCapability.IsValidCapabilityId(capability.Id),
          $"Capability '{capability.Id}' must match ^photos.[a-z][a-z0-9]*.[a-z][a-z0-9]*$ with a plural noun segment.");
      Require(!string.IsNullOrWhiteSpace(capability.Title), $"Capability '{capability.Id}' must have a non-empty Title.");
      Require(!string.IsNullOrWhiteSpace(capability.Description) && capability.Description.Length <= PhotoCapability.MaxDescriptionLength,
          $"Capability '{capability.Id}' description length ({capability.Description.Length}) exceeds {PhotoCapability.MaxDescriptionLength}.");
      Require(PhotoPermissionGroup.IsValid(capability.PermissionGroup),
          $"Capability '{capability.Id}' has invalid permission group '{capability.PermissionGroup}'.");
      Require(!string.IsNullOrWhiteSpace(capability.Tag),
          $"Capability '{capability.Id}' must declare a domain Tag.");
      groupsRepresented.Add(capability.PermissionGroup);

      var inputSchema = capability.InputSchema();
      var props = inputSchema["properties"] as JsonObject;
      var required = inputSchema["required"] as JsonArray;
      Require(inputSchema["type"]?.GetValue<string>() == "object"
          && inputSchema["additionalProperties"]?.GetValue<bool>() == false
          && props is not null
          && required is not null,
          $"Capability '{capability.Id}' must produce a closed object InputSchema.");
      foreach (var req in required!)
      {
        var reqName = req!.GetValue<string>();
        Require(props!.ContainsKey(reqName), $"Capability '{capability.Id}' marks '{reqName}' required but omits it from properties.");
      }

      var outputSchema = capability.OutputSchema();
      Require(outputSchema["type"]?.GetValue<string>() == "object" && outputSchema["properties"] is JsonObject,
          $"Capability '{capability.Id}' must declare an object OutputSchema with properties.");

      var tool = capability.Tool();
      var annotations = tool["annotations"]!.AsObject();
      Require(annotations["openWorldHint"]!.GetValue<bool>() == false, $"Capability '{capability.Id}' must set openWorldHint false.");

      if (capability.Write)
      {
        Require(capability.PermissionGroup != PhotoPermissionGroup.Read,
            $"Write capability '{capability.Id}' cannot belong to the read permission group.");
        Require(props!["dryRun"]?["type"]?.GetValue<string>() == "boolean"
            && props["idempotencyKey"]?["type"]?.GetValue<string>() == "string",
            $"Write capability '{capability.Id}' must accept dryRun (boolean) and idempotencyKey (string).");
        Require(annotations["readOnlyHint"]!.GetValue<bool>() == false,
            $"Write capability '{capability.Id}' must set readOnlyHint false.");
      }
      else
      {
        // Only photos.exports.preview is a non-mutating operation gated under 'export' (because it inspects external export destinations).
        Require(capability.PermissionGroup == PhotoPermissionGroup.Read || capability.Id == "photos.exports.preview",
            $"Non-write capability '{capability.Id}' must belong to read (or be photos.exports.preview); got '{capability.PermissionGroup}'.");
        Require(annotations["readOnlyHint"]!.GetValue<bool>() && !annotations["destructiveHint"]!.GetValue<bool>(),
            $"Read capability '{capability.Id}' must set readOnlyHint true and destructiveHint false.");
      }
    }

    Require(groupsRepresented.SetEquals(PhotoPermissionGroup.All),
        $"Every canonical permission group must have registered capabilities; got {string.Join(", ", groupsRepresented)}.");

    var expectedByGroup = new (string Id, string Group, bool Write)[]
    {
      // Read capabilities added in #291
      ("photos.albums.list", PhotoPermissionGroup.Read, false),
      ("photos.albums.get", PhotoPermissionGroup.Read, false),
      ("photos.albumfolders.list", PhotoPermissionGroup.Read, false),
      ("photos.events.list", PhotoPermissionGroup.Read, false),
      ("photos.copies.list", PhotoPermissionGroup.Read, false),
      ("photos.histories.list", PhotoPermissionGroup.Read, false),
      ("photos.changes.list", PhotoPermissionGroup.Read, false),
      ("photos.facets.list", PhotoPermissionGroup.Read, false),
      ("photos.people.get", PhotoPermissionGroup.Read, false),
      ("photos.faces.list", PhotoPermissionGroup.Read, false),
      ("photos.pets.list", PhotoPermissionGroup.Read, false),
      ("photos.pets.get", PhotoPermissionGroup.Read, false),
      ("photos.folders.list", PhotoPermissionGroup.Read, false),
      ("photos.imports.problems", PhotoPermissionGroup.Read, false),
      ("photos.tidy.get", PhotoPermissionGroup.Read, false),
      ("photos.settings.get", PhotoPermissionGroup.Read, false),
      ("photos.stages.list", PhotoPermissionGroup.Read, false),
      ("photos.packs.list", PhotoPermissionGroup.Read, false),
      ("photos.networks.get", PhotoPermissionGroup.Read, false),
      ("photos.backends.list", PhotoPermissionGroup.Read, false),

      // Import write capabilities
      ("photos.folders.inspect", PhotoPermissionGroup.Import, true),
      ("photos.imports.start", PhotoPermissionGroup.Import, true),
      ("photos.imports.undo", PhotoPermissionGroup.Import, true),
      ("photos.imports.speed", PhotoPermissionGroup.Import, true),
      ("photos.folders.watch", PhotoPermissionGroup.Import, true),
      ("photos.tracks.import", PhotoPermissionGroup.Import, true),
      ("photos.jobs.pause", PhotoPermissionGroup.Import, true),
      ("photos.jobs.resume", PhotoPermissionGroup.Import, true),
      ("photos.jobs.cancel", PhotoPermissionGroup.Import, true),
      ("photos.jobs.rerun", PhotoPermissionGroup.Import, true),

      // Organize write capabilities
      ("photos.albums.create", PhotoPermissionGroup.Organize, true),
      ("photos.albums.update", PhotoPermissionGroup.Organize, true),
      ("photos.albums.delete", PhotoPermissionGroup.Organize, true),
      ("photos.albums.add", PhotoPermissionGroup.Organize, true),
      ("photos.albums.remove", PhotoPermissionGroup.Organize, true),
      ("photos.albumfolders.create", PhotoPermissionGroup.Organize, true),
      ("photos.albumfolders.update", PhotoPermissionGroup.Organize, true),
      ("photos.albumfolders.delete", PhotoPermissionGroup.Organize, true),
      ("photos.items.retime", PhotoPermissionGroup.Organize, true),
      ("photos.items.place", PhotoPermissionGroup.Organize, true),
      ("photos.items.describe", PhotoPermissionGroup.Organize, true),
      ("photos.items.turn", PhotoPermissionGroup.Organize, true),
      ("photos.items.sensitivity", PhotoPermissionGroup.Organize, true),
      ("photos.items.clutter", PhotoPermissionGroup.Organize, true),
      ("photos.copies.update", PhotoPermissionGroup.Organize, true),
      ("photos.places.save", PhotoPermissionGroup.Organize, true),
      ("photos.derivatives.manage", PhotoPermissionGroup.Organize, true),
      ("photos.changes.undo", PhotoPermissionGroup.Organize, true),
      ("photos.changes.redo", PhotoPermissionGroup.Organize, true),

      // People write capabilities
      ("photos.people.create", PhotoPermissionGroup.People, true),
      ("photos.people.update", PhotoPermissionGroup.People, true),
      ("photos.people.merge", PhotoPermissionGroup.People, true),
      ("photos.people.remove", PhotoPermissionGroup.People, true),
      ("photos.people.link", PhotoPermissionGroup.People, true),
      ("photos.people.unlink", PhotoPermissionGroup.People, true),
      ("photos.faces.assign", PhotoPermissionGroup.People, true),
      ("photos.pets.create", PhotoPermissionGroup.People, true),
      ("photos.pets.update", PhotoPermissionGroup.People, true),

      // Export capabilities
      ("photos.exports.preview", PhotoPermissionGroup.Export, false),
      ("photos.exports.start", PhotoPermissionGroup.Export, true),

      // Admin write capabilities
      ("photos.settings.set", PhotoPermissionGroup.Admin, true),
      ("photos.packs.install", PhotoPermissionGroup.Admin, true),
      ("photos.packs.cancel", PhotoPermissionGroup.Admin, true),
      ("photos.packs.remove", PhotoPermissionGroup.Admin, true),
      ("photos.networks.update", PhotoPermissionGroup.Admin, true),
      ("photos.backends.update", PhotoPermissionGroup.Admin, true),
      ("photos.storages.maintain", PhotoPermissionGroup.Admin, true),
    };

    foreach (var (id, group, write) in expectedByGroup)
    {
      var found = definitions.Find(id);
      Require(found is not null, $"Required capability '{id}' is missing from PhotoCapabilities.Definitions().");
      Require(found!.PermissionGroup == group && found.Write == write,
          $"Capability '{id}' expected group='{group}' write={write}; got group='{found.PermissionGroup}' write={found.Write}.");
    }

    // Negative contract cases: invalid IDs, overly long descriptions, invalid groups, and missing OutputSchema properties are rejected.
    foreach (var badId in new[] { "photos.album.list", "photos.Albums.list", "photos.albums.items.list", "contacts.people.list", "photos.albums.get_all" })
    {
      Require(!PhotoCapability.IsValidCapabilityId(badId), $"Invalid capability ID '{badId}' must fail IsValidCapabilityId.");
      ExpectThrows<ArgumentException>(() => new PhotoCapability(
          badId,
          "Bad",
          "Valid description.",
          new JsonObject(),
          Array.Empty<string>(),
          (_, _) => Task.FromResult(new JsonObject()),
          PhotoPermissionGroup.Read,
          "Tests",
          new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }),
          $"Constructor must reject bad ID '{badId}'.");
    }

    ExpectThrows<ArgumentException>(() => new PhotoCapability(
        "photos.tests.list",
        "Too long",
        new string('x', PhotoCapability.MaxDescriptionLength + 1),
        new JsonObject(),
        Array.Empty<string>(),
        (_, _) => Task.FromResult(new JsonObject()),
        PhotoPermissionGroup.Read,
        "Tests",
        new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() }),
        "Constructor must reject descriptions over 600 characters.");

    ExpectThrows<ArgumentException>(() => new PhotoCapability(
        "photos.tests.list",
        "Missing properties",
        "Valid description.",
        new JsonObject(),
        Array.Empty<string>(),
        (_, _) => Task.FromResult(new JsonObject()),
        PhotoPermissionGroup.Read,
        "Tests",
        new JsonObject { ["type"] = "object" }),
        "Constructor must reject OutputSchema without properties.");

    // NullableStringSchema and EnumSchema runtime input validation.
    var albumsUpdate = definitions.Find("photos.albums.update")!;
    albumsUpdate.Check(new JsonObject { ["album"] = "alb_1", ["folderId"] = null });
    ExpectCapabilityFieldProblem(() => albumsUpdate.Check(new JsonObject { ["album"] = "alb_1", ["folderId"] = 42 }), "folderId");
    var storagesMaintain = definitions.Find("photos.storages.maintain")!;
    ExpectCapabilityFieldProblem(() => storagesMaintain.Check(new JsonObject { ["action"] = "dropDatabase" }), "action");
  }

  private static void VerifyOnlyGuiBridgesRemainOutsideRegistry()
  {
    var definitions = PhotoCapabilities.Definitions();
    foreach (var guiId in new[]
    {
      "photos.hosts.pickfolder",
      "photos.folders.open",
      "photos.imports.showinfolder",
      "photos.auths.get",
    })
    {
      Require(definitions.Find(guiId) is null, $"Native GUI/browser bridge '{guiId}' must not be registered as a capability.");
    }

    var repoRoot = TryFindRepoRoot() ?? throw new InvalidOperationException("Could not locate repository root from AppContext.BaseDirectory.");

    var sidecarDir = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar");
    var capabilitySources = Directory.GetFiles(sidecarDir, "PhotoCapabilities*.cs")
        .Select(File.ReadAllText)
        .ToArray();
    var combinedSources = string.Join('\n', capabilitySources);

    // Every IntentCommandCatalog command must be wired in PhotoCapabilities*.cs.
    foreach (var commandName in IntentCommandCatalog.Names)
    {
      var wired = combinedSources.Contains($"\"{commandName}\"", StringComparison.Ordinal)
          || (commandName == ImportedAlbums.RemoveCommand && combinedSources.Contains("ImportedAlbums.RemoveCommand", StringComparison.Ordinal));
      Require(wired, $"Intent command '{commandName}' is missing from PhotoCapabilities*.cs.");
    }

    // Native OS / browser session bridges must never be called by PhotoCapabilities*.cs.
    foreach (var forbiddenRoute in new[]
    {
      "/api/app/host/pick-folder",
      "/api/app/library-folders/open",
      "/show-in-folder",
      "\"/auth\"",
    })
    {
      Require(!combinedSources.Contains(forbiddenRoute, StringComparison.Ordinal),
          $"Native GUI/browser bridge '{forbiddenRoute}' must remain outside PhotoCapabilities*.cs.");
    }
  }

  private static async Task VerifyEndToEndParityAcrossSurfacesAndGroupsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var first = library.AddItem("p1", "2024/05/first.jpg", "2024-05-10T12:00:00", latitude: 59.9139, longitude: 10.7522);
    var second = library.AddItem("p2", "2024/05/second.jpg", "2024-05-11T15:30:00");
    library.MarkAllChecked();
    using (var seedConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = library.DatabasePath, Pooling = false }.ToString()))
    {
      seedConn.Open();
      using var seedCmd = seedConn.CreateCommand();
      seedCmd.CommandText = """
          UPDATE minnex_items SET file_name = 'first.jpg', folder = '2024/05' WHERE id = $first;
          UPDATE minnex_items SET file_name = 'second.jpg', folder = '2024/05' WHERE id = $second;
          """;
      seedCmd.Parameters.AddWithValue("$first", first.Id);
      seedCmd.Parameters.AddWithValue("$second", second.Id);
      seedCmd.ExecuteNonQuery();
    }

    // Write minimal valid 1x1 JPEG files on disk so folder inspection, export preview, and derivative checks see real files.
    var minimalJpeg = Convert.FromBase64String("/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAP//////////////////////////////////////////////////////////////////////////////////////wgALCAABAAEBAREA/8QAFBABAAAAAAAAAAAAAAAAAAAAAP/aAAgBAQABPxA=");
    Directory.CreateDirectory(Path.Combine(library.SourceRoot, "2024", "05"));
    await File.WriteAllBytesAsync(Path.Combine(library.SourceRoot, "2024", "05", "first.jpg"), minimalJpeg);
    await File.WriteAllBytesAsync(Path.Combine(library.SourceRoot, "2024", "05", "second.jpg"), minimalJpeg);
    var inspectFolder = Path.Combine(Path.GetTempPath(), "minnex.photos", "parity-inspect", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(inspectFolder);
    await File.WriteAllBytesAsync(Path.Combine(inspectFolder, "sample.jpg"), minimalJpeg);
    var gpxPath = Path.Combine(inspectFolder, "walk.gpx");
    await File.WriteAllTextAsync(gpxPath, """
        <?xml version="1.0" encoding="UTF-8"?>
        <gpx version="1.1" creator="MinnexTest" xmlns="http://www.topografix.com/GPX/1/1">
          <trk><name>Morning Walk</name><trkseg>
            <trkpt lat="59.9139" lon="10.7522"><time>2024-05-10T11:55:00Z</time></trkpt>
            <trkpt lat="59.9149" lon="10.7532"><time>2024-05-10T12:05:00Z</time></trkpt>
          </trkseg></trk>
        </gpx>
        """);

    var apps = Directory.CreateTempSubdirectory("minnex-parity-apps-").FullName;
    var state = new Dictionary<string, string> { ["MINNEX_TEST_REQUEST_GUARD"] = "1", ["MINNEX_APPS_DIR"] = apps };
    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot, environment: state);
    var engine = sidecar.Http.BaseAddress!;
    var authority = engine.GetLeftPart(UriPartial.Authority);
    var record = await WaitForRecordAsync(apps);
    var token = (await File.ReadAllTextAsync(record.Running!.TokenFile!)).Trim();
    using var http = new HttpClient(new SocketsHttpHandler { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = engine };
    var cli = new CommandLine(state);

    try
    {
      // Wait for feed readiness via photos.summaries.get.
      for (var attempt = 0; attempt < 60; attempt++)
      {
        var sum = await ApiGetAsync(http, token, "photos.summaries.get");
        if (sum.Status == HttpStatusCode.OK && sum.Body?["photosAndVideos"]?.GetValue<int>() == 2)
        {
          break;
        }

        await Task.Delay(100);
      }

      // 1. READ domain coverage across /api/v1 GET, including event kinds, tidy rooms, and available pipeline stages.
      foreach (var (readId, query) in new[]
      {
        ("photos.facets.list", ""),
        ("photos.events.list", "?limit=10"),
        ("photos.events.list", "?kind=onThisDay&limit=5"),
        ("photos.events.list", "?kind=comingUp&limit=5"),
        ("photos.events.list", "?kind=yearAfterYear&limit=5"),
        ("photos.events.list", "?kind=schoolHolidays&limit=5"),
        ("photos.albums.list", ""),
        ("photos.albumfolders.list", ""),
        ("photos.copies.list", $"?id={Uri.EscapeDataString(first.Id)}"),
        ("photos.histories.list", $"?targetKind=item&targetId={Uri.EscapeDataString(first.Id)}"),
        ("photos.changes.list", "?limit=20"),
        ("photos.faces.list", "?mode=reviewBatch&limit=5"),
        ("photos.pets.list", "?limit=10"),
        ("photos.folders.list", "?limit=10"),
        ("photos.imports.problems", $"?jobId={Uri.EscapeDataString(LibraryViewTestLibrary.JobId)}"),
        ("photos.tidy.get", "?limit=5"),
        ("photos.tidy.get", "?room=scans&limit=5"),
        ("photos.tidy.get", "?room=place&limit=5"),
        ("photos.tidy.get", "?room=time&limit=5"),
        ("photos.tidy.get", "?room=out&limit=5"),
        ("photos.settings.get", ""),
        ("photos.stages.list", ""),
        ("photos.packs.list", ""),
        ("photos.networks.get", ""),
        ("photos.backends.list", ""),
      })
      {
        var resp = await ApiGetAsync(http, token, readId + query);
        Require(resp.Status == HttpStatusCode.OK && resp.Body is JsonObject,
            $"GET /api/v1/{readId}{query} failed: {resp.Status} {resp.Body?.ToJsonString()}.");
        if (readId == "photos.events.list")
        {
          foreach (var entry in resp.Body!["items"]!.AsArray().OfType<JsonObject>())
          {
            Require(!entry.ContainsKey("specialDays") && !entry.ContainsKey("breaks"),
                $"photos.events.list{query} must unwrap array entries rather than wrapping the root payload; got {resp.Body.ToJsonString()}.");
          }
        }
      }

      var availableStages = await ApiGetAsync(http, token, "photos.stages.list?availableOnly=true");
      Require(availableStages.Status == HttpStatusCode.OK && availableStages.Body!["total"]!.GetValue<int>() > 0,
          $"photos.stages.list?availableOnly=true must report available stages; got {availableStages.Body?.ToJsonString()}.");
      var validStageId = availableStages.Body!["items"]![0]!["id"]!.GetValue<string>();

      // 2. ORGANIZE domain: dryRun non-mutation, invalid-input 400, idempotencyKey, albums, item curation, places, derivatives, undo/redo.
      var changesBeforeOrganize = (await ApiGetAsync(http, token, "photos.changes.list?limit=50")).Body!["items"]!.AsArray().Count;

      var dryAlbum = await ApiPostAsync(http, token, "photos.albums.create", new JsonObject
      {
        ["name"] = "Dry Run Trip",
        ["kind"] = "fixed",
        ["dryRun"] = true,
      });
      Require(dryAlbum.Status == HttpStatusCode.OK
          && dryAlbum.Body!["dryRun"]?.GetValue<bool>() == true
          && dryAlbum.Body["changeId"] is null,
          $"photos.albums.create dryRun must succeed with null changeId; got {dryAlbum.Status} {dryAlbum.Body?.ToJsonString()}.");
      Require((await ApiGetAsync(http, token, "photos.albums.list")).Body!["items"]!.AsArray().Count == 0,
          "photos.albums.create dryRun must not create an album row.");
      Require((await ApiGetAsync(http, token, "photos.changes.list?limit=50")).Body!["items"]!.AsArray().Count == changesBeforeOrganize,
          "photos.albums.create dryRun must not append an intent_change_sets row.");

      // Negative invalid-field case on dryRun: blank album name returns 400 invalid_input naming 'name'.
      var badSmartAlbum = await ApiPostAsync(http, token, "photos.albums.create", new JsonObject
      {
        ["name"] = "   ",
        ["kind"] = "fixed",
        ["dryRun"] = true,
      });
      Require(badSmartAlbum.Status == HttpStatusCode.BadRequest
          && badSmartAlbum.Code == "invalid_input"
          && badSmartAlbum.Body!["error"]!["field"]?.GetValue<string>() == "name",
          $"Invalid blank album name dryRun must return 400 invalid_input naming 'name'; got {badSmartAlbum.Status} {badSmartAlbum.Body?.ToJsonString()}.");

      // Create album folder + idempotent album creation.
      var createdFolder = await ApiPostAsync(http, token, "photos.albumfolders.create", new JsonObject { ["name"] = "2024 Favorites" });
      Require(createdFolder.Status == HttpStatusCode.OK, $"photos.albumfolders.create failed: {createdFolder.Body?.ToJsonString()}.");
      var folderId = (createdFolder.Body!["folderId"] ?? createdFolder.Body["id"])!.GetValue<string>();

      var albumReq = new JsonObject
      {
        ["name"] = "Oslo Spring",
        ["kind"] = "fixed",
        ["folderId"] = folderId,
        ["minnexItemIds"] = new JsonArray(first.Id),
        ["idempotencyKey"] = "idem-oslo-spring",
      };
      var createdAlbum1 = await ApiPostAsync(http, token, "photos.albums.create", albumReq);
      var createdAlbum2 = await ApiPostAsync(http, token, "photos.albums.create", (JsonObject)albumReq.DeepClone());
      Require(createdAlbum1.Status == HttpStatusCode.OK && createdAlbum2.Status == HttpStatusCode.OK,
          $"Idempotent photos.albums.create failed: {createdAlbum1.Body?.ToJsonString()}.");
      var albumId = (createdAlbum1.Body!["albumId"] ?? createdAlbum1.Body["id"])!.GetValue<string>();
      Require((createdAlbum2.Body!["albumId"] ?? createdAlbum2.Body["id"])!.GetValue<string>() == albumId
          && (await ApiGetAsync(http, token, "photos.albums.list")).Body!["items"]!.AsArray().Count == 1,
          "Repeating photos.albums.create with the same idempotencyKey returns the same album without duplicating.");

      var addSecond = await ApiPostAsync(http, token, "photos.albums.add", new JsonObject
      {
        ["album"] = albumId,
        ["minnexItemIds"] = new JsonArray(second.Id),
      });
      Require(addSecond.Status == HttpStatusCode.OK, $"photos.albums.add failed: {addSecond.Body?.ToJsonString()}.");

      var albumDetail = await ApiGetAsync(http, token, $"photos.albums.get?album={Uri.EscapeDataString(albumId)}");
      Require(albumDetail.Status == HttpStatusCode.OK
          && albumDetail.Body!["count"]!.GetValue<int>() == 2
          && albumDetail.Body["photos"]!["items"]!.AsArray().Count == 2,
          $"photos.albums.get must report count 2 and return 2 photos; got {albumDetail.Body?.ToJsonString()}.");

      Require((await ApiPostAsync(http, token, "photos.albums.update", new JsonObject { ["album"] = albumId, ["name"] = "Oslo May" })).Status == HttpStatusCode.OK,
          "photos.albums.update succeeds.");
      Require((await ApiPostAsync(http, token, "photos.albums.remove", new JsonObject { ["album"] = albumId, ["minnexItemIds"] = new JsonArray(second.Id) })).Status == HttpStatusCode.OK,
          "photos.albums.remove succeeds.");

      // Item metadata & curation + undo/redo via CLI and MCP.
      var histBeforeDryDescribe = (await ApiGetAsync(http, token, $"photos.histories.list?targetKind=item&targetId={Uri.EscapeDataString(first.Id)}")).Body!["items"]!.AsArray().Count;
      var dryDescribe = await ApiPostAsync(http, token, "photos.items.describe", new JsonObject
      {
        ["action"] = "setTitle",
        ["minnexItemIds"] = new JsonArray(first.Id),
        ["text"] = "Should Not Persist",
        ["dryRun"] = true,
      });
      Require(dryDescribe.Status == HttpStatusCode.OK && dryDescribe.Body!["dryRun"]?.GetValue<bool>() == true,
          $"photos.items.describe dryRun failed: {dryDescribe.Body?.ToJsonString()}.");
      var histAfterDryDescribe = await ApiGetAsync(http, token, $"photos.histories.list?targetKind=item&targetId={Uri.EscapeDataString(first.Id)}");
      Require(histAfterDryDescribe.Body!["items"]!.AsArray().Count == histBeforeDryDescribe
          && histAfterDryDescribe.Body["intent"]?["values"]?["title"] is null,
          $"photos.items.describe dryRun must not persist item title or change history; got {histAfterDryDescribe.Body.ToJsonString()}.");

      var realDescribe = await ApiPostAsync(http, token, "photos.items.describe", new JsonObject
      {
        ["action"] = "setTitle",
        ["minnexItemIds"] = new JsonArray(first.Id),
        ["text"] = "Harbor Morning",
      });
      Require(realDescribe.Status == HttpStatusCode.OK && realDescribe.Body!["changeId"] is not null,
          $"photos.items.describe setTitle failed: {realDescribe.Body?.ToJsonString()}.");
      var describeChangeId = realDescribe.Body!["changeId"]!.GetValue<string>();

      var retimeRes = await ApiPostAsync(http, token, "photos.items.retime", new JsonObject { ["action"] = "setCaptureDate", ["minnexItemIds"] = new JsonArray(second.Id), ["date"] = "2024-05-12" });
      Require(retimeRes.Status == HttpStatusCode.OK, $"photos.items.retime failed: {retimeRes.Body?.ToJsonString()}.");
      var placeRes = await ApiPostAsync(http, token, "photos.items.place", new JsonObject { ["action"] = "setPlace", ["minnexItemIds"] = new JsonArray(second.Id), ["location"] = new JsonObject { ["lat"] = 60.3913, ["lon"] = 5.3221 }, ["name"] = "Bergen" });
      Require(placeRes.Status == HttpStatusCode.OK, $"photos.items.place failed: {placeRes.Body?.ToJsonString()}.");
      var turnRes = await ApiPostAsync(http, token, "photos.items.turn", new JsonObject { ["minnexItemIds"] = new JsonArray(second.Id), ["quarterTurns"] = 1, ["dryRun"] = true });
      Require(turnRes.Status == HttpStatusCode.OK, $"photos.items.turn dryRun failed: {turnRes.Body?.ToJsonString()}.");
      var sensRes = await ApiPostAsync(http, token, "photos.items.sensitivity", new JsonObject { ["action"] = "setSensitivity", ["minnexItemIds"] = new JsonArray(second.Id), ["state"] = "sensitive" });
      Require(sensRes.Status == HttpStatusCode.OK, $"photos.items.sensitivity failed: {sensRes.Body?.ToJsonString()}.");
      Require((await ApiPostAsync(http, token, "photos.items.clutter", new JsonObject { ["action"] = "leaveOut", ["minnexItemIds"] = new JsonArray(second.Id) })).Status == HttpStatusCode.OK,
          "photos.items.clutter leaveOut succeeds.");
      Require((await ApiPostAsync(http, token, "photos.items.clutter", new JsonObject { ["action"] = "keepIn", ["minnexItemIds"] = new JsonArray(second.Id) })).Status == HttpStatusCode.OK,
          "photos.items.clutter keepIn succeeds.");
      var venueRes = await ApiPostAsync(http, token, "photos.places.save", new JsonObject { ["action"] = "venues.add", ["kind"] = "cafe", ["name"] = "Fjord Pier", ["location"] = new JsonObject { ["lat"] = 59.91, ["lon"] = 10.75 }, ["radius"] = 120 });
      Require(venueRes.Status == HttpStatusCode.OK, $"photos.places.save venues.add failed: {venueRes.Body?.ToJsonString()}.");
      var badDerivDry = await ApiPostAsync(http, token, "photos.derivatives.manage", new JsonObject { ["action"] = "create", ["minnexItemId"] = first.Id, ["recipe"] = new JsonObject { ["quarterTurns"] = 1 }, ["dryRun"] = true });
      Require(badDerivDry.Status == HttpStatusCode.BadRequest && badDerivDry.Code == "invalid_input",
          $"Invalid derivative recipe dryRun must return 400 invalid_input; got {badDerivDry.Status} {badDerivDry.Body?.ToJsonString()}.");
      var derivDry = await ApiPostAsync(http, token, "photos.derivatives.manage", new JsonObject
      {
        ["action"] = "create",
        ["minnexItemId"] = first.Id,
        ["recipe"] = new JsonObject { ["ops"] = new JsonArray(new JsonObject { ["op"] = "exposure", ["ev"] = 0.5 }) },
        ["dryRun"] = true,
      });
      Require(derivDry.Status == HttpStatusCode.OK
          && derivDry.Body!["dryRun"]?.GetValue<bool>() == true
          && !derivDry.Body.AsObject().ContainsKey("derivativeId")
          && (derivDry.Body["created"] as JsonObject)?.Count == 0,
          $"photos.derivatives.manage create dryRun must succeed without fabricating created derivativeId; got {derivDry.Body?.ToJsonString()}.");

      var badStudioToolDry = await ApiPostAsync(http, token, "photos.derivatives.manage", new JsonObject
      {
        ["action"] = "studioStart",
        ["minnexItemId"] = first.Id,
        ["tool"] = "bogus_tool",
        ["dryRun"] = true,
      });
      Require(badStudioToolDry.Status == HttpStatusCode.BadRequest
          && badStudioToolDry.Code == "invalid_input"
          && badStudioToolDry.Body!["error"]!["field"]?.GetValue<string>() == "tool",
          $"Invalid Studio tool on dryRun must return 400 invalid_input naming 'tool'; got {badStudioToolDry.Status} {badStudioToolDry.Body?.ToJsonString()}.");

      var badKeepStudioDry = await ApiPostAsync(http, token, "photos.derivatives.manage", new JsonObject
      {
        ["action"] = "keepStudio",
        ["minnexItemId"] = first.Id,
        ["jobId"] = "job_missing_studio",
        ["dryRun"] = true,
      });
      Require(badKeepStudioDry.Status == HttpStatusCode.BadRequest
          && badKeepStudioDry.Code == "invalid_input"
          && badKeepStudioDry.Body!["error"]!["field"]?.GetValue<string>() == "jobId",
          $"keepStudio with unknown Studio job on dryRun must return 400 invalid_input naming 'jobId'; got {badKeepStudioDry.Status} {badKeepStudioDry.Body?.ToJsonString()}.");

      // Undo and redo over CLI (`minnex-photos call --allow organize`) and MCP (`minnex-photos mcp --allow organize`).
      var cliUndo = await cli.RunAsync(new[] { "call", "photos.changes.undo", new JsonObject { ["changeSetId"] = describeChangeId }.ToJsonString(), "--allow", "organize" }, null);
      Require(cliUndo.Code == 0, $"CLI photos.changes.undo failed: {cliUndo.Code} {cliUndo.Output} {cliUndo.Error}.");
      var undoChangeId = JsonNode.Parse(cliUndo.Output)!["changeId"]!.GetValue<string>();

      var mcpRedo = await cli.RunAsync(new[] { "mcp", "--allow", "organize" }, new JsonObject
      {
        ["jsonrpc"] = "2.0",
        ["id"] = 1,
        ["method"] = "tools/call",
        ["params"] = new JsonObject
        {
          ["name"] = "photos_changes_redo",
          ["arguments"] = new JsonObject { ["changeSetId"] = undoChangeId },
        },
      }.ToJsonString());
      var mcpRedoJson = JsonNode.Parse(mcpRedo.Output.Trim())!;
      Require(mcpRedo.Code == 0 && mcpRedoJson["result"]?["isError"] is null,
          $"MCP photos_changes_redo failed: {mcpRedo.Output} {mcpRedo.Error}.");

      Require((await ApiPostAsync(http, token, "photos.albums.delete", new JsonObject { ["album"] = albumId })).Status == HttpStatusCode.OK,
          "photos.albums.delete succeeds.");
      Require((await ApiPostAsync(http, token, "photos.albumfolders.delete", new JsonObject { ["folderId"] = folderId })).Status == HttpStatusCode.OK,
          "photos.albumfolders.delete succeeds.");

      // 3. PEOPLE domain: dryRun non-mutation, create/get/update/link/unlink/merge/remove, faces.assign dryRun + validation, pets.create/get/update.
      var dryPerson = await ApiPostAsync(http, token, "photos.people.create", new JsonObject { ["name"] = "Ghost Person", ["dryRun"] = true });
      Require(dryPerson.Status == HttpStatusCode.OK && (await ApiGetAsync(http, token, "photos.people.find")).Body!["items"]!.AsArray().Count == 0,
          $"photos.people.create dryRun must leave people list empty; got {dryPerson.Body?.ToJsonString()}.");

      var p1 = await ApiPostAsync(http, token, "photos.people.create", new JsonObject { ["name"] = "Clara Example" });
      var p2 = await ApiPostAsync(http, token, "photos.people.create", new JsonObject { ["name"] = "Clara Duplicate" });
      Require(p1.Status == HttpStatusCode.OK && p2.Status == HttpStatusCode.OK, $"photos.people.create failed: {p1.Body?.ToJsonString()}.");
      var person1Id = (p1.Body!["personId"] ?? p1.Body["id"])!.GetValue<string>();
      var person2Id = (p2.Body!["personId"] ?? p2.Body["id"])!.GetValue<string>();

      var personDetail = await ApiGetAsync(http, token, $"photos.people.get?person={Uri.EscapeDataString(person1Id)}");
      Require(personDetail.Status == HttpStatusCode.OK && personDetail.Body!["name"]!.GetValue<string>() == "Clara Example",
          $"photos.people.get failed: {personDetail.Body?.ToJsonString()}.");

      var personUpd = await ApiPostAsync(http, token, "photos.people.update", new JsonObject { ["person"] = person1Id, ["action"] = "update", ["name"] = "Clara Schumann" });
      Require(personUpd.Status == HttpStatusCode.OK, $"photos.people.update failed: {personUpd.Body?.ToJsonString()}.");

      var contactRef = new JsonObject { ["app"] = "contacts", ["kind"] = "person", ["id"] = "ct_clara" };
      Require((await ApiPostAsync(http, token, "photos.people.link", new JsonObject { ["person"] = person1Id, ["contact"] = contactRef.DeepClone() })).Status == HttpStatusCode.OK,
          "photos.people.link succeeds.");
      Require((await ApiPostAsync(http, token, "photos.people.unlink", new JsonObject { ["person"] = person1Id, ["contact"] = contactRef.DeepClone() })).Status == HttpStatusCode.OK,
          "photos.people.unlink succeeds.");
      var merged = await ApiPostAsync(http, token, "photos.people.merge", new JsonObject { ["person"] = person2Id, ["intoPerson"] = person1Id });
      Require(merged.Status == HttpStatusCode.OK, $"photos.people.merge failed: {merged.Body?.ToJsonString()}.");

      var badFaceBox = await ApiPostAsync(http, token, "photos.faces.assign", new JsonObject
      {
        ["action"] = "draw",
        ["minnexItemId"] = first.Id,
        ["person"] = person1Id,
        ["box"] = new JsonArray(0.5, 0.5, 2.5, 0.3),
        ["dryRun"] = true,
      });
      Require(badFaceBox.Status == HttpStatusCode.BadRequest && badFaceBox.Code == "invalid_input",
          $"Out-of-bounds manual face box must fail with 400 invalid_input; got {badFaceBox.Status} {badFaceBox.Body?.ToJsonString()}.");

      var dryFaceBox = await ApiPostAsync(http, token, "photos.faces.assign", new JsonObject
      {
        ["action"] = "draw",
        ["minnexItemId"] = first.Id,
        ["box"] = new JsonArray(0.5, 0.5, 0.3, 0.3),
        ["person"] = person1Id,
        ["dryRun"] = true,
      });
      Require(dryFaceBox.Status == HttpStatusCode.OK && dryFaceBox.Body!["dryRun"]?.GetValue<bool>() == true,
          $"photos.faces.assign draw dryRun failed: {dryFaceBox.Body?.ToJsonString()}.");

      var createdPet = await ApiPostAsync(http, token, "photos.pets.create", new JsonObject { ["name"] = "Fido", ["species"] = "dog" });
      Require(createdPet.Status == HttpStatusCode.OK, $"photos.pets.create failed: {createdPet.Body?.ToJsonString()}.");
      var petId = (createdPet.Body!["petId"] ?? createdPet.Body["personId"] ?? createdPet.Body["id"])!.GetValue<string>();
      var petDetail = await ApiGetAsync(http, token, $"photos.pets.get?pet={Uri.EscapeDataString(petId)}");
      Require(petDetail.Status == HttpStatusCode.OK, $"photos.pets.get failed: {petDetail.Body?.ToJsonString()}.");
      var petAddPhoto = await ApiPostAsync(http, token, "photos.pets.update", new JsonObject { ["pet"] = petId, ["action"] = "addPhotos", ["minnexItemIds"] = new JsonArray(first.Id), ["dryRun"] = true });
      Require(petAddPhoto.Status == HttpStatusCode.OK, $"photos.pets.update addPhotos dryRun failed: {petAddPhoto.Body?.ToJsonString()}.");
      Require((await ApiPostAsync(http, token, "photos.people.remove", new JsonObject { ["person"] = person1Id })).Status == HttpStatusCode.OK,
          "photos.people.remove succeeds.");

      // 4. IMPORT domain: folders.inspect, imports.speed, folders.watch, imports.undo (dryRun), tracks.import, jobs.rerun (dryRun).
      var dryInspect = await ApiPostAsync(http, token, "photos.folders.inspect", new JsonObject { ["folder"] = inspectFolder, ["dryRun"] = true });
      var realInspect = await ApiPostAsync(http, token, "photos.folders.inspect", new JsonObject { ["folder"] = inspectFolder });
      Require(dryInspect.Status == HttpStatusCode.OK && realInspect.Status == HttpStatusCode.OK,
          $"photos.folders.inspect failed: {dryInspect.Body?.ToJsonString()} / {realInspect.Body?.ToJsonString()}.");

      var drySpeed = await ApiPostAsync(http, token, "photos.imports.speed", new JsonObject { ["jobId"] = LibraryViewTestLibrary.JobId, ["speed"] = "fast", ["dryRun"] = true });
      Require(drySpeed.Status == HttpStatusCode.OK && drySpeed.Body!["dryRun"]?.GetValue<bool>() == true,
          $"photos.imports.speed dryRun failed: {drySpeed.Body?.ToJsonString()}.");
      var missingJobSpeedDry = await ApiPostAsync(http, token, "photos.imports.speed", new JsonObject { ["jobId"] = "job_missing", ["speed"] = "fast", ["dryRun"] = true });
      Require(missingJobSpeedDry.Status == HttpStatusCode.NotFound && missingJobSpeedDry.Body!["error"]!["field"]?.GetValue<string>() == "jobId",
          $"Missing jobId on photos.imports.speed dryRun must return 404 naming 'jobId'; got {missingJobSpeedDry.Status} {missingJobSpeedDry.Body?.ToJsonString()}.");

      var dryWatch = await ApiPostAsync(http, token, "photos.folders.watch", new JsonObject { ["action"] = "keepPhotos", ["minnexItemIds"] = new JsonArray(first.Id), ["dryRun"] = true });
      Require(dryWatch.Status == HttpStatusCode.OK, $"photos.folders.watch dryRun failed: {dryWatch.Body?.ToJsonString()}.");
      var badWatchDry = await ApiPostAsync(http, token, "photos.folders.watch", new JsonObject { ["action"] = "keepPhotos", ["minnexItemIds"] = new JsonArray("minnex_item_missing"), ["dryRun"] = true });
      Require(badWatchDry.Status == HttpStatusCode.NotFound && badWatchDry.Body!["error"]!["field"]?.GetValue<string>() == "minnexItemIds",
          $"Missing minnexItemIds on photos.folders.watch keepPhotos dryRun must return 404 naming 'minnexItemIds'; got {badWatchDry.Status} {badWatchDry.Body?.ToJsonString()}.");

      var dryUndo = await ApiPostAsync(http, token, "photos.imports.undo", new JsonObject { ["jobId"] = LibraryViewTestLibrary.JobId, ["dryRun"] = true });
      Require(dryUndo.Status == HttpStatusCode.OK, $"photos.imports.undo dryRun failed: {dryUndo.Body?.ToJsonString()}.");

      var badTrack = await ApiPostAsync(http, token, "photos.tracks.import", new JsonObject { ["paths"] = new JsonArray(Path.Combine(inspectFolder, "missing.gpx")), ["dryRun"] = true });
      Require(badTrack.Status == HttpStatusCode.BadRequest && badTrack.Code == "invalid_input" && badTrack.Body!["error"]!["field"]?.GetValue<string>() == "paths",
          $"Missing track path must fail with 400 invalid_input on 'paths'; got {badTrack.Status} {badTrack.Body?.ToJsonString()}.");
      Require((await ApiPostAsync(http, token, "photos.tracks.import", new JsonObject { ["paths"] = new JsonArray(gpxPath), ["dryRun"] = true })).Status == HttpStatusCode.OK,
          "photos.tracks.import dryRun succeeds on existing GPX file.");
      var importedTrack = await ApiPostAsync(http, token, "photos.tracks.import", new JsonObject { ["paths"] = new JsonArray(gpxPath) });
      Require(importedTrack.Status == HttpStatusCode.OK, $"photos.tracks.import failed: {importedTrack.Body?.ToJsonString()}.");

      var dryRerun = await ApiPostAsync(http, token, "photos.jobs.rerun", new JsonObject { ["jobId"] = LibraryViewTestLibrary.JobId, ["stage"] = validStageId, ["dryRun"] = true });
      Require(dryRerun.Status == HttpStatusCode.OK, $"photos.jobs.rerun dryRun with valid stage '{validStageId}' failed: {dryRerun.Body?.ToJsonString()}.");
      var badStageRerun = await ApiPostAsync(http, token, "photos.jobs.rerun", new JsonObject { ["jobId"] = LibraryViewTestLibrary.JobId, ["stage"] = "bogus_stage", ["dryRun"] = true });
      Require(badStageRerun.Status == HttpStatusCode.BadRequest && badStageRerun.Code == "invalid_input" && badStageRerun.Body!["error"]!["field"]?.GetValue<string>() == "stage",
          $"photos.jobs.rerun dryRun with bogus stage must return 400 invalid_input naming 'stage'; got {badStageRerun.Status} {badStageRerun.Body?.ToJsonString()}.");

      // 5. EXPORT domain via MCP `--allow export`.
      var exportFolder = Path.Combine(inspectFolder, "ExportOut");
      var mcpExport = await cli.RunAsync(new[] { "mcp", "--allow", "export" }, string.Join('\n',
          new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
              ["name"] = "photos_exports_preview",
              ["arguments"] = new JsonObject { ["folder"] = exportFolder, ["view"] = new JsonObject() },
            },
          }.ToJsonString(),
          new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
              ["name"] = "photos_exports_start",
              ["arguments"] = new JsonObject { ["folder"] = exportFolder, ["view"] = new JsonObject(), ["dryRun"] = true },
            },
          }.ToJsonString()));
      var mcpExportLines = mcpExport.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(l => JsonNode.Parse(l)!).ToArray();
      Require(mcpExport.Code == 0 && mcpExportLines.Length == 2 && mcpExportLines.All(l => l["result"]?["isError"] is null),
          $"MCP export preview/start dryRun failed: {mcpExport.Output} {mcpExport.Error}.");

      // 6. ADMIN domain: settings.set (dryRun non-mutation, invalid key 400, real update), packs (dryRun), networks.update, and storages.maintain confirm guard.
      var changesBeforeAdmin = (await ApiGetAsync(http, token, "photos.changes.list?limit=50")).Body!["items"]!.AsArray().Count;
      var beforeWeather = (await ApiGetAsync(http, token, "photos.settings.get")).Body!["library"]!["weather.enabled"]!["value"]!.GetValue<bool>();
      var toggledWeather = !beforeWeather;

      var drySetting = await ApiPostAsync(http, token, "photos.settings.set", new JsonObject
      {
        ["key"] = "weather.enabled",
        ["value"] = toggledWeather,
        ["dryRun"] = true,
      });
      Require(drySetting.Status == HttpStatusCode.OK && drySetting.Body!["dryRun"]?.GetValue<bool>() == true,
          $"photos.settings.set dryRun failed: {drySetting.Body?.ToJsonString()}.");
      var afterDryWeather = (await ApiGetAsync(http, token, "photos.settings.get")).Body!["library"]!["weather.enabled"]!["value"]!.GetValue<bool>();
      Require(afterDryWeather == beforeWeather, $"photos.settings.set dryRun must not mutate weather.enabled.");
      Require((await ApiGetAsync(http, token, "photos.changes.list?limit=50")).Body!["items"]!.AsArray().Count == changesBeforeAdmin,
          "photos.settings.set dryRun must not append a change set.");

      var badSetting = await ApiPostAsync(http, token, "photos.settings.set", new JsonObject
      {
        ["key"] = "nonexistent.settingKey",
        ["value"] = 1,
        ["dryRun"] = true,
      });
      Require(badSetting.Status == HttpStatusCode.BadRequest
          && badSetting.Code == "invalid_input"
          && badSetting.Body!["error"]!["field"]?.GetValue<string>() == "key",
          $"Unknown setting key must return 400 invalid_input naming 'key'; got {badSetting.Status} {badSetting.Body?.ToJsonString()}.");

      var realSetting = await ApiPostAsync(http, token, "photos.settings.set", new JsonObject
      {
        ["key"] = "weather.enabled",
        ["value"] = toggledWeather,
      });
      Require(realSetting.Status == HttpStatusCode.OK
          && (await ApiGetAsync(http, token, "photos.settings.get")).Body!["library"]!["weather.enabled"]!["value"]!.GetValue<bool>() == toggledWeather,
          "photos.settings.set persists validated library setting.");

      var dryPack = await ApiPostAsync(http, token, "photos.packs.install", new JsonObject { ["action"] = "checkNode", ["dryRun"] = true });
      Require(dryPack.Status == HttpStatusCode.OK, $"photos.packs.install dryRun failed: {dryPack.Body?.ToJsonString()}.");
      var dryNet = await ApiPostAsync(http, token, "photos.networks.update", new JsonObject { ["action"] = "access", ["enabled"] = true, ["dryRun"] = true });
      Require(dryNet.Status == HttpStatusCode.OK, $"photos.networks.update access dryRun failed: {dryNet.Body?.ToJsonString()}.");
      Require((await ApiGetAsync(http, token, "photos.networks.get")).Body!["allowNetworkAccess"]!.GetValue<bool>() == false,
          "photos.networks.update access dryRun must leave allowNetworkAccess false.");

      // Negative non-intent dryRun checks across settings.set and networks.update.
      var badUpdatesDry = await ApiPostAsync(http, token, "photos.settings.set", new JsonObject
      {
        ["updates"] = new JsonObject { ["channel"] = "nightly" },
        ["dryRun"] = true,
      });
      Require(badUpdatesDry.Status == HttpStatusCode.BadRequest
          && badUpdatesDry.Code == "invalid_input"
          && badUpdatesDry.Body!["error"]!["field"]?.GetValue<string>() == "updates",
          $"Invalid updates channel on dryRun must return 400 invalid_input naming 'updates'; got {badUpdatesDry.Status} {badUpdatesDry.Body?.ToJsonString()}.");

      var conflictingSettingsDry = await ApiPostAsync(http, token, "photos.settings.set", new JsonObject
      {
        ["key"] = "weather.enabled",
        ["value"] = false,
        ["detailedMapsAutomatic"] = true,
        ["dryRun"] = true,
      });
      Require(conflictingSettingsDry.Status == HttpStatusCode.BadRequest
          && conflictingSettingsDry.Code == "invalid_input"
          && conflictingSettingsDry.Body!["error"]!["field"]?.GetValue<string>() == "key",
          $"Conflicting modes on photos.settings.set must return 400 invalid_input naming 'key'; got {conflictingSettingsDry.Status} {conflictingSettingsDry.Body?.ToJsonString()}.");

      var badPauseModeDry = await ApiPostAsync(http, token, "photos.networks.update", new JsonObject { ["action"] = "computePause", ["mode"] = "30m", ["dryRun"] = true });
      Require(badPauseModeDry.Status == HttpStatusCode.BadRequest
          && badPauseModeDry.Code == "invalid_input"
          && badPauseModeDry.Body!["error"]!["field"]?.GetValue<string>() == "mode",
          $"Unsupported computePause mode on dryRun must return 400 invalid_input naming 'mode'; got {badPauseModeDry.Status} {badPauseModeDry.Body?.ToJsonString()}.");
      var validPauseModeDry = await ApiPostAsync(http, token, "photos.networks.update", new JsonObject { ["action"] = "computePause", ["mode"] = "1h", ["dryRun"] = true });
      Require(validPauseModeDry.Status == HttpStatusCode.OK,
          $"Valid computePause mode 1h on dryRun must succeed; got {validPauseModeDry.Status} {validPauseModeDry.Body?.ToJsonString()}.");

      var badRedeemCodeDry = await ApiPostAsync(http, token, "photos.networks.update", new JsonObject { ["action"] = "redeemPairing", ["code"] = "123", ["dryRun"] = true });
      Require(badRedeemCodeDry.Status == HttpStatusCode.BadRequest
          && badRedeemCodeDry.Code == "invalid_input"
          && badRedeemCodeDry.Body!["error"]!["field"]?.GetValue<string>() == "code",
          $"Short pairing code on redeemPairing dryRun must return 400 invalid_input naming 'code'; got {badRedeemCodeDry.Status} {badRedeemCodeDry.Body?.ToJsonString()}.");

      var validNodeDry = await ApiPostAsync(http, token, "photos.networks.update", new JsonObject { ["action"] = "toggleNode", ["nodeId"] = NetworkDevicesService.ThisComputerNodeId, ["enabled"] = true, ["dryRun"] = true });
      Require(validNodeDry.Status == HttpStatusCode.OK,
          $"Existing compute node on toggleNode dryRun must succeed; got {validNodeDry.Status} {validNodeDry.Body?.ToJsonString()}.");
      var missingNodeDry = await ApiPostAsync(http, token, "photos.networks.update", new JsonObject { ["action"] = "toggleNode", ["nodeId"] = "node_missing", ["enabled"] = true, ["dryRun"] = true });
      Require(missingNodeDry.Status == HttpStatusCode.NotFound
          && missingNodeDry.Body!["error"]!["field"]?.GetValue<string>() == "nodeId",
          $"Unknown compute node on toggleNode dryRun must return 404 naming 'nodeId'; got {missingNodeDry.Status} {missingNodeDry.Body?.ToJsonString()}.");

      var selfSyncPacksDry = await ApiPostAsync(http, token, "photos.networks.update", new JsonObject { ["action"] = "syncNodePacks", ["nodeId"] = NetworkDevicesService.ThisComputerNodeId, ["dryRun"] = true });
      Require(selfSyncPacksDry.Status == HttpStatusCode.BadRequest
          && selfSyncPacksDry.Body!["error"]!["field"]?.GetValue<string>() == "nodeId",
          $"syncNodePacks on this-computer must return 400 naming 'nodeId'; got {selfSyncPacksDry.Status} {selfSyncPacksDry.Body?.ToJsonString()}.");
      var missingSyncPacksDry = await ApiPostAsync(http, token, "photos.networks.update", new JsonObject { ["action"] = "syncNodePacks", ["nodeId"] = "node_missing", ["dryRun"] = true });
      Require(missingSyncPacksDry.Status == HttpStatusCode.NotFound
          && missingSyncPacksDry.Body!["error"]!["field"]?.GetValue<string>() == "nodeId",
          $"syncNodePacks on unknown node must return 404 naming 'nodeId'; got {missingSyncPacksDry.Status} {missingSyncPacksDry.Body?.ToJsonString()}.");
      var trayDry = await ApiPostAsync(http, token, "photos.networks.update", new JsonObject { ["action"] = "tray", ["enabled"] = true, ["dryRun"] = true });
      Require(trayDry.Status == HttpStatusCode.OK && trayDry.Body!["dryRun"]?.GetValue<bool>() == true,
          $"photos.networks.update tray dryRun must succeed; got {trayDry.Status} {trayDry.Body?.ToJsonString()}.");
      var dashDry = await ApiPostAsync(http, token, "photos.networks.update", new JsonObject { ["action"] = "openDashboard", ["dryRun"] = true });
      Require(dashDry.Status == HttpStatusCode.OK && dashDry.Body!["dryRun"]?.GetValue<bool>() == true,
          $"photos.networks.update openDashboard dryRun must succeed; got {dashDry.Status} {dashDry.Body?.ToJsonString()}.");

      var validBackendAddDry = await ApiPostAsync(http, token, "photos.backends.update", new JsonObject
      {
        ["action"] = "add",
        ["url"] = "http://127.0.0.1:11434/v1",
        ["label"] = "Local Ollama",
        ["concurrency"] = 2,
        ["dryRun"] = true,
      });
      Require(validBackendAddDry.Status == HttpStatusCode.OK && validBackendAddDry.Body!["dryRun"]?.GetValue<bool>() == true,
          $"photos.backends.update add dryRun must succeed; got {validBackendAddDry.Status} {validBackendAddDry.Body?.ToJsonString()}.");
      var badBackendUrlDry = await ApiPostAsync(http, token, "photos.backends.update", new JsonObject
      {
        ["action"] = "add",
        ["url"] = "ftp://127.0.0.1:11434",
        ["dryRun"] = true,
      });
      Require(badBackendUrlDry.Status == HttpStatusCode.BadRequest
          && badBackendUrlDry.Code == "invalid_input"
          && badBackendUrlDry.Body!["error"]!["field"]?.GetValue<string>() == "url",
          $"Invalid backend URL on photos.backends.update add dryRun must return 400 naming 'url'; got {badBackendUrlDry.Status} {badBackendUrlDry.Body?.ToJsonString()}.");
      var routeAutoDry = await ApiPostAsync(http, token, "photos.backends.update", new JsonObject
      {
        ["action"] = "route",
        ["routeKind"] = "auto",
        ["dryRun"] = true,
      });
      Require(routeAutoDry.Status == HttpStatusCode.OK && routeAutoDry.Body!["dryRun"]?.GetValue<bool>() == true,
          $"photos.backends.update route auto dryRun must succeed; got {routeAutoDry.Status} {routeAutoDry.Body?.ToJsonString()}.");

      // Single Node invite authority: when Minnex Node is offline, createPairing fails closed (503 unavailable)
      // instead of minting an unreachable local QR code, and POST /api/app/network/pair/redeem requires host auth (401)
      // and returns 410 Gone when authenticated.
      var createdPair = await ApiPostAsync(http, token, "photos.networks.update", new JsonObject { ["action"] = "createPairing" });
      Require(createdPair.Status == HttpStatusCode.ServiceUnavailable,
          $"photos.networks.update createPairing must return 503 when Minnex Node is offline; got {createdPair.Status} {createdPair.Body?.ToJsonString()}.");
      using (var unauthRedeemReq = new HttpRequestMessage(HttpMethod.Post, "/api/app/network/pair/redeem")
      {
        Content = new StringContent(new JsonObject { ["code"] = "ABCD-EFGH", ["deviceName"] = "Remote Tablet", ["deviceKind"] = "tablet-browser" }.ToJsonString(), Encoding.UTF8, "application/json"),
      })
      {
        unauthRedeemReq.Headers.Add("Origin", authority);
        using var unauthRedeemResp = await http.SendAsync(unauthRedeemReq);
        Require(unauthRedeemResp.StatusCode == HttpStatusCode.Unauthorized,
            $"Unauthenticated POST /api/app/network/pair/redeem must return 401; got {unauthRedeemResp.StatusCode}.");
      }

      using (var redeemReq = new HttpRequestMessage(HttpMethod.Post, "/api/app/network/pair/redeem")
      {
        Content = new StringContent(new JsonObject { ["code"] = "ABCD-EFGH", ["deviceName"] = "Remote Tablet", ["deviceKind"] = "tablet-browser" }.ToJsonString(), Encoding.UTF8, "application/json"),
      })
      {
        redeemReq.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");
        redeemReq.Headers.Add("Origin", authority);
        using var redeemResp = await http.SendAsync(redeemReq);
        Require(redeemResp.StatusCode == HttpStatusCode.Gone,
            $"Retired POST /api/app/network/pair/redeem must return 410 Gone; got {redeemResp.StatusCode}.");
      }

      // Gateway remote viewer is blocked with 403 library_sharing_disabled while sharing is off.
      using (var offReq = new HttpRequestMessage(HttpMethod.Get, "/photos/api/v1/photos.networks.get"))
      {
        offReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        offReq.Headers.Add("X-Forwarded-Prefix", "/photos");
        offReq.Headers.Add("X-Forwarded-Proto", "https");
        offReq.Headers.Add("X-Forwarded-Host", new Uri(authority).Authority);
        offReq.Headers.Add("X-Minnex-Gateway-Device", "dev_0000000000000001");
        offReq.Headers.Add("X-Minnex-Gateway-Grant-Mode", "edit");
        using var offResp = await http.SendAsync(offReq);
        var offBody = JsonNode.Parse(await offResp.Content.ReadAsStringAsync());
        Require(offResp.StatusCode == HttpStatusCode.Forbidden
            && offBody?["error"]?["code"]?.GetValue<string>() == "library_sharing_disabled",
            $"Gateway remote viewer must receive 403 library_sharing_disabled while sharing is off; got {offResp.StatusCode} {offBody?.ToJsonString()}.");
      }

      // Enable library sharing + edits in live state, then verify gateway remote viewer is still refused on all /api/v1/* capabilities (403 device_scope_forbidden) even with edit grant.
      var parityNetworkStateDir = IntentSidecarProcess.StateFolderOf(library.DatabasePath);
      Directory.CreateDirectory(parityNetworkStateDir);
      var parityNetworkStateFile = Path.Combine(parityNetworkStateDir, "network-devices.json");
      await File.WriteAllTextAsync(parityNetworkStateFile, """{"allowNetworkAccess":true,"allowEdits":true,"requireHttps":true}""");
      File.SetLastWriteTimeUtc(parityNetworkStateFile, DateTime.UtcNow.AddSeconds(5));

      foreach (var (adminCap, adminPayload) in new (string, JsonObject?)[]
      {
        ("photos.storages.maintain", new JsonObject { ["action"] = "resetLibrary", ["confirm"] = true }),
        ("photos.networks.update", new JsonObject { ["action"] = "createPairing" }),
        ("photos.settings.set", new JsonObject { ["key"] = "surfaces.mcpPermissions", ["value"] = new JsonArray("read", "admin") }),
        ("photos.networks.get", null),
        ("photos.backends.list", null),
        ("photos.backends.update", new JsonObject { ["action"] = "discover" }),
      })
      {
        using var gwReq = new HttpRequestMessage(
            adminPayload is null ? HttpMethod.Get : HttpMethod.Post,
            $"/photos/api/v1/{adminCap}");
        gwReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        gwReq.Headers.Add("X-Forwarded-Prefix", "/photos");
        gwReq.Headers.Add("X-Forwarded-Proto", "https");
        gwReq.Headers.Add("X-Forwarded-Host", new Uri(authority).Authority);
        gwReq.Headers.Add("X-Minnex-Gateway-Device", "dev_0000000000000001");
        gwReq.Headers.Add("X-Minnex-Gateway-Grant-Mode", "edit");
        if (adminPayload is not null)
        {
          gwReq.Headers.Add("Origin", $"https://{new Uri(authority).Authority}");
          gwReq.Content = new StringContent(adminPayload.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var gwResp = await http.SendAsync(gwReq);
        var gwBody = JsonNode.Parse(await gwResp.Content.ReadAsStringAsync());
        Require(gwResp.StatusCode == HttpStatusCode.Forbidden
            && gwBody?["error"]?["code"]?.GetValue<string>() == "device_scope_forbidden",
            $"Gateway remote viewer must receive 403 device_scope_forbidden on '{adminCap}'; got {gwResp.StatusCode} {gwBody?.ToJsonString()}.");
      }

      Require((await ApiGetAsync(http, token, "photos.summaries.get")).Body!["photosAndVideos"]!.GetValue<int>() == 2,
          "Gateway remote viewer resetLibrary attempt must leave host library intact.");

      // Criterion 4: Destructive photos.storages.maintain operations reject non-dry-run calls unless confirm: true.
      var missingConfirmThumb = await ApiPostAsync(http, token, "photos.storages.maintain", new JsonObject
      {
        ["action"] = "deleteThumbnails",
      });
      Require(missingConfirmThumb.Status == HttpStatusCode.BadRequest
          && missingConfirmThumb.Code == "invalid_input"
          && missingConfirmThumb.Body!["error"]!["field"]?.GetValue<string>() == "confirm",
          $"deleteThumbnails without confirm must return 400 invalid_input on 'confirm'; got {missingConfirmThumb.Status} {missingConfirmThumb.Body?.ToJsonString()}.");

      var falseConfirmReset = await ApiPostAsync(http, token, "photos.storages.maintain", new JsonObject
      {
        ["action"] = "resetLibrary",
        ["confirm"] = false,
      });
      Require(falseConfirmReset.Status == HttpStatusCode.BadRequest
          && falseConfirmReset.Code == "invalid_input"
          && falseConfirmReset.Body!["error"]!["field"]?.GetValue<string>() == "confirm",
          $"resetLibrary with confirm:false must return 400 invalid_input on 'confirm'; got {falseConfirmReset.Status} {falseConfirmReset.Body?.ToJsonString()}.");

      var cliUnconfirmedReset = await cli.RunAsync(new[] { "call", "photos.storages.maintain", """{"action":"resetLibrary"}""", "--json" }, null);
      Require(cliUnconfirmedReset.Code == 1
          && JsonNode.Parse(cliUnconfirmedReset.Output)!["error"]!["field"]?.GetValue<string>() == "confirm",
          $"CLI resetLibrary without confirm must exit 1 naming field 'confirm'; got {cliUnconfirmedReset.Code} {cliUnconfirmedReset.Output}.");

      var dryMaintain = await ApiPostAsync(http, token, "photos.storages.maintain", new JsonObject
      {
        ["action"] = "deleteThumbnails",
        ["dryRun"] = true,
      });
      Require(dryMaintain.Status == HttpStatusCode.OK && dryMaintain.Body!["dryRun"]?.GetValue<bool>() == true,
          $"photos.storages.maintain dryRun without confirm must succeed; got {dryMaintain.Status} {dryMaintain.Body?.ToJsonString()}.");

      var confirmedDeleteThumbs = await ApiPostAsync(http, token, "photos.storages.maintain", new JsonObject
      {
        ["action"] = "deleteThumbnails",
        ["confirm"] = true,
      });
      Require(confirmedDeleteThumbs.Status == HttpStatusCode.OK,
          $"photos.storages.maintain deleteThumbnails with confirm:true failed: {confirmedDeleteThumbs.Status} {confirmedDeleteThumbs.Body?.ToJsonString()}.");

      // Disabled permission groups return 403 forbidden across all five non-read groups when surfaces.apiPermissions is ["read"].
      var lockToRead = await ApiPostAsync(http, token, "photos.settings.set", new JsonObject
      {
        ["key"] = "surfaces.apiPermissions",
        ["value"] = new JsonArray("read"),
      });
      Require(lockToRead.Status == HttpStatusCode.OK, $"Locking surfaces.apiPermissions to read failed: {lockToRead.Body?.ToJsonString()}.");

      foreach (var (blockedId, payload) in new (string, JsonObject)[]
      {
        ("photos.folders.inspect", new JsonObject { ["folder"] = inspectFolder, ["dryRun"] = true }),
        ("photos.albums.create", new JsonObject { ["name"] = "Blocked", ["kind"] = "fixed", ["dryRun"] = true }),
        ("photos.people.create", new JsonObject { ["name"] = "Blocked", ["dryRun"] = true }),
        ("photos.exports.preview", new JsonObject { ["folder"] = exportFolder, ["view"] = new JsonObject() }),
        ("photos.settings.set", new JsonObject { ["key"] = "weather.enabled", ["value"] = true, ["dryRun"] = true }),
      })
      {
        var blocked = await ApiPostAsync(http, token, blockedId, payload);
        Require(blocked.Status == HttpStatusCode.Forbidden
            && blocked.Code == "forbidden"
            && blocked.Body!["error"]!["field"]?.GetValue<string>() == "permission",
            $"Disabled group capability '{blockedId}' must return 403 forbidden; got {blocked.Status} {blocked.Body?.ToJsonString()}.");
      }
    }
    finally
    {
      try
      {
        using var quit = new HttpRequestMessage(HttpMethod.Post, "/api/app/runtime/shutdown")
        {
          Content = new StringContent("""{"reason":"capability-parity-tests"}""", Encoding.UTF8, "application/json"),
        };
        quit.Headers.Add("Cookie", $"{EngineLaunch.TokenCookie}={token}");
        quit.Headers.Add("Origin", authority);
        using var _ = await http.SendAsync(quit);
      }
      catch
      {
        // Best-effort shutdown before StopAsync.
      }

      await sidecar.StopAsync();
      TestFileSystem.DeleteDirectoryWithRetry(inspectFolder);
      TestFileSystem.DeleteDirectoryWithRetry(apps);
    }
  }

  private static Task<(HttpStatusCode Status, string? Code, JsonNode? Body)> ApiGetAsync(HttpClient client, string token, string capabilityAndQuery) =>
      SendJsonAsync(client, HttpMethod.Get, $"/api/v1/{capabilityAndQuery}", token, null);

  private static Task<(HttpStatusCode Status, string? Code, JsonNode? Body)> ApiPostAsync(HttpClient client, string token, string capabilityId, JsonObject payload) =>
      SendJsonAsync(client, HttpMethod.Post, $"/api/v1/{capabilityId}", token, payload.ToJsonString());

  private static async Task<(HttpStatusCode Status, string? Code, JsonNode? Body)> SendJsonAsync(HttpClient client, HttpMethod method, string path, string token, string? jsonBody)
  {
    using var request = new HttpRequestMessage(method, path);
    request.Headers.Authorization = new("Bearer", token);
    if (jsonBody is not null)
    {
      request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
    }

    using var response = await client.SendAsync(request);
    var text = await response.Content.ReadAsStringAsync();
    var json = text.StartsWith('{') ? JsonNode.Parse(text) : null;
    return (response.StatusCode, json?["error"]?["code"]?.GetValue<string>(), json);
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

  private static string? TryFindRepoRoot()
  {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
      if (File.Exists(Path.Combine(dir.FullName, "package.json"))
          && Directory.Exists(Path.Combine(dir.FullName, "sidecar", "Minnex.Photos.Sidecar")))
      {
        return dir.FullName;
      }

      dir = dir.Parent;
    }

    return null;
  }

  private static void ExpectThrows<TException>(Action action, string message)
      where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException)
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  private static void ExpectCapabilityFieldProblem(Action action, string expectedField)
  {
    try
    {
      action();
    }
    catch (CapabilityProblem problem) when (problem.Field == expectedField)
    {
      return;
    }

    throw new InvalidOperationException($"Expected CapabilityProblem on field '{expectedField}'.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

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
}
