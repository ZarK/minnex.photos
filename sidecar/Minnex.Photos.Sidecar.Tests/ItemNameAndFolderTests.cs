using System.Net.Http.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Each photo has one file name and one folder, chosen from all its files, on the engine with the installed tools and
/// no models, over photos of the Standard corpus: the name without a rename marker, the folder of the file found
/// first, neither changed by the file the photo shows, and both following a move and a parent folder that is added.
/// </summary>
internal static class ItemNameAndFolderTests
{
  private const string FirstPhoto = "standard/photos/coco_2017/val2017/000000540502.jpg";
  private const string SecondPhoto = "standard/photos/coco_2017/val2017/000000350148.jpg";
  private static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);

  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    await GoalFolder.UseAsync("names", root => ADuplicateSetGetsOneFileNameAndOneFolderAsync(repoRoot, root));
    await GoalFolder.UseAsync("sync-names-and-folders", root => NamesAndFoldersThatServicesAndToolsGaveComeLastAsync(repoRoot, root));
    await GoalFolder.UseAsync("folder-groups", root => GroupingByFolderShowsEachPhotoOnceAsync(repoRoot, root));
    await GoalFolder.UseAsync("moved", root => AMovedFileGivesThePhotoItsNewFolderAsync(repoRoot, root));
    await GoalFolder.UseAsync("absorbed", root => AnAbsorbedSourceFolderGivesThePhotoItsNewFolderAsync(repoRoot, root));
    Console.WriteLine("Photo file name and folder tests passed.");
  }

  /// <summary>
  /// Three files of the same bytes are one photo, named by the file without a rename marker, in the folder of the file
  /// found first; showing another of its files changes neither, nor any path.
  /// </summary>
  private static async Task<bool> ADuplicateSetGetsOneFileNameAndOneFolderAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Set"), repoRoot);
    var photo = folder.Photo("one", FirstPhoto, "b/IMG_1234.jpg");
    folder.Copy(photo, PlantedKind.SameBytes, "a/IMG_1234 (1).jpg");
    folder.Copy(photo, PlantedKind.SameBytes, "Copy of IMG_1234.JPG");

    await using var engine = await StartAsync(root);
    await ImportAsync(engine, folder.Path);

    Require(engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 1 && engine.Scalar("SELECT COUNT(*) FROM file_copies;") == 3, "The three files are one photo with three files.");
    var item = engine.Text("SELECT id FROM minnex_items WHERE state = 'active';")!;
    var unnamed = engine.Text("SELECT id FROM file_copies WHERE relative_path = 'b/IMG_1234.jpg';")!;
    var firstFound = engine.Text("SELECT id FROM file_copies WHERE minnex_item_id = $id ORDER BY first_seen_at, id LIMIT 1;", ("$id", item))!;
    var firstFolder = engine.Text("SELECT relative_path FROM file_copies WHERE id = $id;", ("$id", firstFound))!;
    firstFolder = firstFolder.Contains('/') ? firstFolder[..firstFolder.LastIndexOf('/')] : string.Empty;
    var paths = engine.Text("SELECT group_concat(id || ':' || relative_path, '|') FROM (SELECT * FROM file_copies ORDER BY id);");

    var plain = (await DetailAsync(engine, item, values: false))["values"]!;
    Require(plain["fileName"]?.GetValue<string>() == "IMG_1234" && plain["folder"]?.GetValue<string>() == firstFolder, $"The photo's values name it IMG_1234 in '{firstFolder}': {plain.ToJsonString()}.");
    var detail = await DetailAsync(engine, item, values: true);
    var values = detail["values"]!;
    Require(values["fileName"]?.GetValue<string>() == "IMG_1234" && values["folder"]?.GetValue<string>() == firstFolder, $"The merged values name it IMG_1234 in '{firstFolder}': {values.ToJsonString()}.");
    var name = values["sources"]!["fileName"]!;
    var place = values["sources"]!["folder"]!;
    Require(
        name["fileCopyId"]!.GetValue<string>() == unnamed && name["rule"]!.GetValue<string>() == "no_rename_marker" && name["revisionId"] is not null,
        $"The name comes from the file without a rename marker: {name.ToJsonString()}.");
    var expectedFolderRule = firstFolder.Length == 0 ? "root" : "own_name";
    Require(place["fileCopyId"]!.GetValue<string>() == firstFound && place["rule"]!.GetValue<string>() == expectedFolderRule, $"The folder comes from the file found first: {place.ToJsonString()}.");
    var recorded = $"{values["fileName"]}|{values["folder"]}|{name.ToJsonString()}|{place.ToJsonString()}";

    var shownBefore = detail["canonicalFileCopyId"]!.GetValue<string>();
    var other = engine.Text("SELECT id FROM file_copies WHERE minnex_item_id = $id AND id <> $shown ORDER BY id LIMIT 1;", ("$id", item), ("$shown", shownBefore))!;
    using (var response = await engine.Http.PostAsJsonAsync("/api/app/intent/showFileCopy", new { targets = new[] { item }, payload = new { fileCopyId = other }, surface = "compare_files" }))
    {
      var body = await response.Content.ReadAsStringAsync();
      Require(response.IsSuccessStatusCode, $"Show this one is taken: {(int)response.StatusCode} {body}");
      await ExactCopySplitTests.AwaitDerivedAsync(engine, new[] { JsonNode.Parse(body)!["changeSetId"]!.GetValue<string>() }, Limit);
    }

    var after = await DetailAsync(engine, item, values: true);
    var afterValues = after["values"]!;
    Require(after["canonicalFileCopyId"]!.GetValue<string>() == other, "The photo shows the file the user chose.");
    var again = $"{afterValues["fileName"]}|{afterValues["folder"]}|{afterValues["sources"]!["fileName"]!.ToJsonString()}|{afterValues["sources"]!["folder"]!.ToJsonString()}";
    Require(again == recorded, $"The file shown changes neither value nor its source; before {recorded}, after {again}.");
    Require(engine.Text("SELECT group_concat(id || ':' || relative_path, '|') FROM (SELECT * FROM file_copies ORDER BY id);") == paths, "No file's path changed.");
    return true;
  }

  /// <summary>
  /// Sync-service names, date-only folders, card folders, and sync-service root folders give way to the photo's own
  /// name and folder, and exporting with <c>source_folders</c> writes each file into the resolved folder under the
  /// resolved file name.
  /// </summary>
  private static async Task<bool> NamesAndFoldersThatServicesAndToolsGaveComeLastAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "SyncSet"), repoRoot);
    var first = folder.Photo("one", FirstPhoto, "2019-06-15/2019-06-15 14.32.10.jpg");
    folder.Copy(first, PlantedKind.SameBytes, "Rome trip/IMG_3001.jpg");
    var second = folder.Photo("two", SecondPhoto, "DCIM/100CANON/IMG_5001.JPG");
    folder.Copy(second, PlantedKind.SameBytes, "Dropbox/Camera Uploads/Oslo/IMG_5001.JPG");

    await using var engine = await StartAsync(root);
    await ImportAsync(engine, folder.Path);

    Require(
        engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 2
        && engine.Scalar("SELECT COUNT(*) FROM file_copies;") == 4,
        "The four files form two active photos with two copies each.");

    var firstItem = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = 'Rome trip/IMG_3001.jpg';")!;
    var secondItem = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = 'Dropbox/Camera Uploads/Oslo/IMG_5001.JPG';")!;
    Require(firstItem != secondItem, "The two distinct photos remain separate items.");

    var firstValues = (await DetailAsync(engine, firstItem, values: true))["values"]!;
    var firstNameSource = firstValues["sources"]!["fileName"]!;
    var firstFolderSource = firstValues["sources"]!["folder"]!;
    Require(
        firstValues["fileName"]?.GetValue<string>() == "IMG_3001"
        && firstValues["folder"]?.GetValue<string>() == "Rome trip"
        && firstNameSource["rule"]?.GetValue<string>() == "no_rename_marker"
        && firstFolderSource["rule"]?.GetValue<string>() == "own_name"
        && firstFolderSource["removedSyncRoot"] is null,
        $"First photo keeps IMG_3001 in Rome trip: {firstValues.ToJsonString()}.");

    var secondValues = (await DetailAsync(engine, secondItem, values: true))["values"]!;
    var secondFolderSource = secondValues["sources"]!["folder"]!;
    Require(
        secondValues["fileName"]?.GetValue<string>() == "IMG_5001"
        && secondValues["folder"]?.GetValue<string>() == "Oslo"
        && secondFolderSource["rule"]?.GetValue<string>() == "own_name"
        && secondFolderSource["removedSyncRoot"]?.GetValue<string>() == "Dropbox/Camera Uploads",
        $"Second photo keeps IMG_5001 in Oslo with removedSyncRoot: {secondValues.ToJsonString()}.");

    foreach (var (itemId, beforeJson) in new[]
    {
      (firstItem, $"{firstValues["fileName"]}|{firstValues["folder"]}|{firstNameSource.ToJsonString()}|{firstFolderSource.ToJsonString()}"),
      (secondItem, $"{secondValues["fileName"]}|{secondValues["folder"]}|{secondValues["sources"]!["fileName"]!.ToJsonString()}|{secondFolderSource.ToJsonString()}"),
    })
    {
      var shownBefore = (await DetailAsync(engine, itemId, values: false))["canonicalFileCopyId"]!.GetValue<string>();
      var other = engine.Text("SELECT id FROM file_copies WHERE minnex_item_id = $id AND id <> $shown ORDER BY id LIMIT 1;", ("$id", itemId), ("$shown", shownBefore))!;
      using var switchResponse = await engine.Http.PostAsJsonAsync("/api/app/intent/showFileCopy", new { targets = new[] { itemId }, payload = new { fileCopyId = other }, surface = "compare_files" });
      var switchBody = await switchResponse.Content.ReadAsStringAsync();
      Require(switchResponse.IsSuccessStatusCode, $"Show this one is taken: {(int)switchResponse.StatusCode} {switchBody}");
      await ExactCopySplitTests.AwaitDerivedAsync(engine, new[] { JsonNode.Parse(switchBody)!["changeSetId"]!.GetValue<string>() }, Limit);

      var after = await DetailAsync(engine, itemId, values: true);
      var afterValues = after["values"]!;
      var afterJson = $"{afterValues["fileName"]}|{afterValues["folder"]}|{afterValues["sources"]!["fileName"]!.ToJsonString()}|{afterValues["sources"]!["folder"]!.ToJsonString()}";
      Require(
          after["canonicalFileCopyId"]?.GetValue<string>() == other && afterJson == beforeJson,
          $"Showing the other file leaves resolved name, folder and provenance unchanged: before {beforeJson}, after {afterJson}.");
    }

    var exportTarget = Path.Combine(root, "exported");
    using (var response = await engine.Http.PostAsJsonAsync(
        "/api/app/exports",
        new
        {
          photos = new[] { firstItem, secondItem },
          folder = exportTarget,
          layout = "source_folders",
        }))
    {
      var body = await response.Content.ReadAsStringAsync();
      Require((int)response.StatusCode == 201, $"Export starts: {(int)response.StatusCode} {body}");
      var jobId = JsonNode.Parse(body)!["jobId"]!.GetValue<string>();
      var done = await ExportJobTests.WaitForEndAsync(engine, jobId);
      Require(done["state"]?.GetValue<string>() == "completed", $"Export completes cleanly: {done.ToJsonString()}.");
    }

    var exportedFiles = Directory.GetFiles(exportTarget, "*", SearchOption.AllDirectories)
        .Select(file => Path.GetRelativePath(exportTarget, file).Replace('\\', '/'))
        .OrderBy(path => path, StringComparer.Ordinal)
        .ToArray();
    var expectedMedia = new[] { "Oslo/IMG_5001.JPG", "Rome trip/IMG_3001.jpg" };
    var expected = expectedMedia
        .SelectMany(path => new[] { path, path + ".xmp" })
        .OrderBy(path => path, StringComparer.Ordinal)
        .ToArray();
    Require(
        exportedFiles.SequenceEqual(expected, StringComparer.Ordinal),
        $"Export writes exact resolved folders, file names and sidecars: expected [{string.Join(", ", expected)}], got [{string.Join(", ", exportedFiles)}].");
    return true;
  }

  /// <summary>
  /// Grouping the Library by Folder puts each photo in exactly one group named after its source folder and stored
  /// folder, keeps the Folders filter counting every copy's folder, and stays unchanged after "Show this one".
  /// </summary>
  private static async Task<bool> GroupingByFolderShowsEachPhotoOnceAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Trip"), repoRoot);
    var first = folder.Photo("one", FirstPhoto, "b/IMG_1234.jpg");
    folder.Copy(first, PlantedKind.SameBytes, "a/IMG_1234 (1).jpg");
    folder.Photo("two", SecondPhoto, "b/DSC_0042.jpg");

    await using var engine = await StartAsync(root);
    await ImportAsync(engine, folder.Path);

    Require(
        engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 2
        && engine.Scalar("SELECT COUNT(*) FROM file_copies;") == 3,
        "Three files import as two photos with three copies.");

    var firstItem = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = 'b/IMG_1234.jpg';")!;
    var secondItem = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = 'b/DSC_0042.jpg';")!;
    var firstOrdinal = (int)engine.Scalar("SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", firstItem));
    var secondOrdinal = (int)engine.Scalar("SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", secondItem));
    var firstValues = (await DetailAsync(engine, firstItem, values: true))["values"]!;
    var secondValues = (await DetailAsync(engine, secondItem, values: true))["values"]!;
    var firstFolder = firstValues["folder"]!.GetValue<string>();
    var secondFolder = secondValues["folder"]!.GetValue<string>();
    var sourceId = engine.Text("SELECT id FROM source_folders LIMIT 1;")!;
    var sourceName = engine.Text("SELECT name FROM source_folders LIMIT 1;")!;

    async Task<(Dictionary<string, int[]> Groups, int[] Members, JsonObject FolderCounts)> QueryFolderGroupsAsync()
    {
      using var response = await engine.Http.PostAsJsonAsync(
          "/api/app/query",
          new { groupBy = "folder", counts = new object[] { new { dimension = "folder", levels = new[] { $"folder:{sourceId}" } } } });
      var body = await response.Content.ReadAsStringAsync();
      Require(response.IsSuccessStatusCode, $"Query by folder succeeds: {(int)response.StatusCode} {body}");
      var json = JsonNode.Parse(body)!;
      var members = json["columns"]!["members"]!.AsArray().Select(node => node!.GetValue<int>()).ToArray();
      var groups = new Dictionary<string, int[]>(StringComparer.Ordinal);
      foreach (var group in json["sections"]!["groups"]!.AsArray())
      {
        var label = group!["label"]!.GetValue<string>();
        var start = group["firstTile"]!.GetValue<int>();
        var count = group["tileCount"]!.GetValue<int>();
        groups[label] = members.Skip(start).Take(count).ToArray();
      }

      return (groups, members, json["counts"]!["folder"]!["nodes"]!.AsObject());
    }

    var before = await QueryFolderGroupsAsync();
    Require(before.Members.Length == 2 && before.Members.Distinct().Count() == 2, $"Each photo appears in exactly one folder group: [{string.Join(", ", before.Members)}].");
    var expectedFirstLabel = $"{sourceName} · {firstFolder}";
    var expectedSecondLabel = $"{sourceName} · {secondFolder}";
    Require(before.Groups.ContainsKey(expectedFirstLabel) && before.Groups[expectedFirstLabel].Contains(firstOrdinal), $"First photo is in '{expectedFirstLabel}': [{string.Join(", ", before.Groups.Keys)}].");
    Require(before.Groups.ContainsKey(expectedSecondLabel) && before.Groups[expectedSecondLabel].Contains(secondOrdinal), $"Second photo is in '{expectedSecondLabel}': [{string.Join(", ", before.Groups.Keys)}].");

    // Folders filter counts the first photo in both a and b.
    var folderA = before.FolderCounts.Single(pair => pair.Key.EndsWith("/a", StringComparison.OrdinalIgnoreCase)).Value!.GetValue<int>();
    var folderB = before.FolderCounts.Single(pair => pair.Key.EndsWith("/b", StringComparison.OrdinalIgnoreCase)).Value!.GetValue<int>();
    Require(folderA == 1 && folderB == 2, $"Folders filter counts every file copy's folder (a=1, b=2); got a={folderA}, b={folderB}.");

    // "Show this one" on a/IMG_1234 (1).jpg leaves folder grouping and resolved ownName unchanged.
    var otherCopy = engine.Text("SELECT id FROM file_copies WHERE relative_path = 'a/IMG_1234 (1).jpg';")!;
    using (var switchResponse = await engine.Http.PostAsJsonAsync("/api/app/intent/showFileCopy", new { targets = new[] { firstItem }, payload = new { fileCopyId = otherCopy }, surface = "compare_files" }))
    {
      var body = await switchResponse.Content.ReadAsStringAsync();
      Require(switchResponse.IsSuccessStatusCode, $"Show this one is taken: {(int)switchResponse.StatusCode} {body}");
      await ExactCopySplitTests.AwaitDerivedAsync(engine, new[] { JsonNode.Parse(body)!["changeSetId"]!.GetValue<string>() }, Limit);
    }

    var after = await QueryFolderGroupsAsync();
    Require(
        after.Members.Length == 2
            && after.Groups.Keys.OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(before.Groups.Keys.OrderBy(k => k, StringComparer.Ordinal))
            && after.Groups.All(pair => pair.Value.OrderBy(o => o).SequenceEqual(before.Groups[pair.Key].OrderBy(o => o))),
        $"Show this one leaves folder groups unchanged: before [{string.Join(", ", before.Groups.Keys)}], after [{string.Join(", ", after.Groups.Keys)}].");

    using (var similarResponse = await engine.Http.GetAsync($"/api/app/minnex-items/{Uri.EscapeDataString(firstItem)}/similar"))
    {
      var body = await similarResponse.Content.ReadAsStringAsync();
      Require(similarResponse.IsSuccessStatusCode, $"Similar view reads: {(int)similarResponse.StatusCode} {body}");
      var ownName = JsonNode.Parse(body)!["ownName"]?.GetValue<string>();
      Require(ownName == "IMG_1234", $"Similar view ownName stays IMG_1234 after Show this one; got '{ownName}'.");
    }

    return true;
  }

  /// <summary>A photo whose file moved to another folder takes that folder once the folder is added again.</summary>
  private static async Task<bool> AMovedFileGivesThePhotoItsNewFolderAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Card"), repoRoot);
    var photo = folder.Photo("two", SecondPhoto, "Old/DSC_0042.jpg");

    await using var engine = await StartAsync(root);
    await ImportAsync(engine, folder.Path);
    Require(engine.Text("SELECT folder FROM minnex_items WHERE state = 'active';") == "Old", "The photo is in Old.");

    var moved = Path.Combine(folder.Path, "New place", "DSC_0042.jpg");
    Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
    File.Move(photo.Path, moved);
    await ImportAsync(engine, folder.Path);

    Require(
        engine.Text("SELECT folder || '|' || file_name FROM minnex_items WHERE state = 'active';") == "New place|DSC_0042",
        $"The photo is in New place, still named DSC_0042: {engine.Text("SELECT folder || '|' || file_name FROM minnex_items WHERE state = 'active';")}.");
    return true;
  }

  /// <summary>
  /// A photo of a folder added alone takes the subfolder once its parent is added: the parent takes over the folder's
  /// files, and a job reads the folders of their photos again.
  /// </summary>
  private static async Task<bool> AnAbsorbedSourceFolderGivesThePhotoItsNewFolderAsync(string repoRoot, string root)
  {
    var pictures = Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures");
    var folder = new PlantedFolder(Path.Combine(pictures, "2024"), repoRoot);
    folder.Photo("two", SecondPhoto, "DSC_0042.jpg");

    await using var engine = await StartAsync(root);
    await ImportAsync(engine, folder.Path);
    Require(engine.Text("SELECT folder FROM minnex_items WHERE state = 'active';") == string.Empty, "The photo is in the root of the folder added.");

    await ImportAsync(engine, pictures);

    Require(engine.Text("SELECT folder FROM minnex_items WHERE state = 'active';") == "2024", $"The photo is in 2024 of the parent: '{engine.Text("SELECT folder FROM minnex_items WHERE state = 'active';")}'.");
    using var response = await engine.Http.GetAsync("/api/app/jobs?limit=200");
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"The jobs are listed: {(int)response.StatusCode} {body}");
    var names = JsonNode.Parse(body)!["jobs"]!.AsArray().Select(job => job!["name"]?.GetValue<string>()).ToArray();
    Require(names.Contains("Updating folder metadata for 1 photo"), $"A job reads the folders of the photo again: {string.Join("; ", names)}.");
    return true;
  }

  /// <summary>The engine on a new library with an empty models folder: no step reads a picture with a model.</summary>
  private static Task<EngineImportLibrary> StartAsync(string root)
  {
    var models = Path.Combine(root, GoalFolder.Models);
    Directory.CreateDirectory(models);
    return EngineImportLibrary.StartAsync(root, new Dictionary<string, string> { [PackStoreRoot.EnvironmentName] = models });
  }

  /// <summary>Imports the folder and waits until no job and no request of the engine is left.</summary>
  private static async Task ImportAsync(EngineImportLibrary engine, string folder)
  {
    await engine.WatchAsync(await engine.ImportAsync(folder), Limit, TimeSpan.FromSeconds(1));
    await ExactCopySplitTests.AwaitDerivedAsync(engine, Array.Empty<string>(), Limit);
  }

  private static async Task<JsonNode> DetailAsync(EngineImportLibrary engine, string minnexItemId, bool values)
  {
    using var response = await engine.Http.GetAsync($"/api/app/minnex-items/{Uri.EscapeDataString(minnexItemId)}{(values ? "?include=values" : string.Empty)}");
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"The photo is read: {(int)response.StatusCode} {body}");
    return JsonNode.Parse(body)!["minnexItem"]!;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
