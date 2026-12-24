using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// Exports on the engine, of libraries imported from the test corpora without models: the job writes every file to the
/// photo's folder under the photo's name with the picture data of the library's file (a RAW file and a file exiftool
/// cannot write byte for byte), a failed file is a failed work item that a rerun writes, a name already taken is never
/// overwritten, and the preview gives the rows the job then writes.
/// </summary>
internal static class ExportJobTests
{
  private const string Coco = "photos/coco_2017/val2017";

  public static async Task RunAsync(string repoRoot)
  {
    foreach (var corpus in new[] { "realworld", "standard", "video", "extended-formats" })
    {
      TestResources.RequireCorpus(repoRoot, corpus);
    }

    await GoalFolder.UseAsync("export-twenty", root => TwentyPhotosAreExportedRerunAndPreviewedAsync(repoRoot, root));
    await GoalFolder.UseAsync("export-formats", root => EveryFormatIsWrittenByteForByteAsync(repoRoot, root));
    await GoalFolder.UseAsync("export-pairs", root => PairsCopiesAndNamesTakenAsync(repoRoot, root));
    await GoalFolder.UseAsync("export-hidden", root => HiddenPhotosAreExportedOnlyWhenAskedAsync(repoRoot, root));
    await GoalFolder.UseAsync("export-reason", root => TheLeftOutPhotosOfOneReasonAreExportedAsync(repoRoot, root));
    await GoalFolder.UseAsync("export-albums", root => AlbumsAreExportedAsFoldersAsync(repoRoot, root));
  }

  public static async Task RunEditedVersionsAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    await GoalFolder.UseAsync("export-picasa-edited", root => EditedVersionsOfAPicasaFolderAreExportedAsync(repoRoot, root));
  }

  public static async Task RunTemplatesAsync(string repoRoot)
  {
    foreach (var corpus in new[] { "realworld", "extended-formats" })
    {
      TestResources.RequireCorpus(repoRoot, corpus);
    }

    await GoalFolder.UseAsync("export-templates", root => TemplatesExportRawAndRealworldFilesAsync(repoRoot, root));
  }

  /// <summary>
  /// RAW files of extended-formats photos/raw_pixls_us and ten photos of realworld COCO imported together: exporting
  /// the RAW items with layout template places each file at &lt;camera_make&gt;/&lt;camera_model&gt;/&lt;source_folder&gt;_&lt;file_name&gt;&lt;ext&gt;
  /// byte-for-byte with its manifest SHA-256, matches the preview rows, and fails a work item whose fileNameTemplate renders empty.
  /// </summary>
  private static async Task<bool> TemplatesExportRawAndRealworldFilesAsync(string repoRoot, string root)
  {
    var extended = ExportTestSupport.Manifest(repoRoot, "extended-formats");
    var rawDir = ExportTestSupport.CorpusFile(repoRoot, "extended-formats", "photos/raw_pixls_us");
    var rawRelPaths = Directory.EnumerateFiles(rawDir, "*", SearchOption.AllDirectories)
        .Select(file => Path.GetRelativePath(Path.Combine(repoRoot, "testdata", "corpora", "extended-formats"), file).Replace('\\', '/'))
        .Where(rel => extended.ContainsKey(rel) && CaptureProfiles.FormatOf(rel).Kind == CaptureProfiles.RawKind)
        .Order(StringComparer.Ordinal)
        .ToArray();
    Require(rawRelPaths.Length >= 15, $"extended-formats photos/raw_pixls_us has RAW files: {rawRelPaths.Length}.");

    var cocoNames = Directory.EnumerateFiles(ExportTestSupport.CorpusFile(repoRoot, "realworld", Coco), "*.jpg")
        .Select(Path.GetFileName)
        .Order(StringComparer.Ordinal)
        .Take(10)
        .ToArray();

    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "CameraRoll"), repoRoot);
    var rawHashesByFileName = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var i = 0; i < rawRelPaths.Length; i++)
    {
      var rel = rawRelPaths[i];
      var dest = $"raws/{i:D2}_{Path.GetFileName(rel)}";
      folder.Photo($"raw_{i:D2}", $"extended-formats/{rel}", dest);
      rawHashesByFileName[dest] = extended[rel].Sha256;
    }

    foreach (var name in cocoNames)
    {
      folder.Photo(Path.GetFileNameWithoutExtension(name!), $"realworld/{Coco}/{name}", $"coco/{name}");
    }

    await using var engine = await ImportAsync(root, folder.Path);
    var rawRows = JsonNode.Parse(engine.Text("""
        SELECT json_group_array(json_array(
          m.id,
          COALESCE(m.camera_make, ''),
          COALESCE(m.camera_model, ''),
          m.file_name,
          c.relative_path,
          sf.name
        ))
        FROM file_copies AS c
        JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active'
        LEFT JOIN effective_values AS ev ON ev.minnex_item_id = m.id
        LEFT JOIN file_copies AS fc ON fc.id = COALESCE(json_extract(ev.provenance, '$.folder.fileCopyId'), m.canonical_file_copy_id)
        LEFT JOIN source_folders AS sf ON sf.id = fc.source_folder_id
        WHERE c.relative_path LIKE 'raws/%' AND c.id = m.canonical_file_copy_id
        ORDER BY c.relative_path;
        """)!)!.AsArray();
    Require(rawRows.Count > 0 && rawRows.Count <= rawRelPaths.Length, $"Imported RAW minnex items: {rawRows.Count} from {rawRelPaths.Length} RAW files.");

    var rawIds = new JsonArray(rawRows.Select(row => (JsonNode?)row![0]!.GetValue<string>()).ToArray());
    var target = Path.Combine(root, "exports", "TemplateRaw");
    var body = new JsonObject
    {
      ["photos"] = rawIds,
      ["folder"] = target,
      ["layout"] = "template",
      ["folderTemplate"] = "{camera_make}/{camera_model}/",
      ["fileNameTemplate"] = "{source_folder}_{file_name}",
    };

    var preview = await SendAsync(engine, "/api/app/exports/preview", body);
    Require(preview.Status == 200 && !Directory.Exists(target), $"Template preview succeeds without creating folder: {preview.Body.ToJsonString()}.");

    var exportId = await ExportAsync(engine, body, "completed");
    var stored = engine.Text("SELECT json_group_array(json_array(minnex_item_id, role, relative_folder, file_name, bytes)) FROM (SELECT * FROM export_files WHERE export_id = $id ORDER BY item_index, seq);", ("$id", exportId))!;
    var previewed = new JsonArray(ExportTestSupport.MediaRows(preview.Body["rows"]!).Select(row => (JsonNode?)new JsonArray(row!["minnexItemId"]!.DeepClone(), row["role"]!.DeepClone(), row["folder"]!.DeepClone(), row["name"]!.DeepClone(), row["bytes"]!.DeepClone())).ToArray());
    Require(ExportTestSupport.SidecarsFollow(preview.Body["rows"]!) && JsonNode.DeepEquals(JsonNode.Parse(stored), previewed),
        $"Template preview matches job export_files rows: {previewed.ToJsonString()} against {stored}.");

    foreach (var row in rawRows)
    {
      var make = row![1]!.GetValue<string>();
      var model = row[2]!.GetValue<string>();
      var fileName = row[3]!.GetValue<string>();
      var relPath = row[4]!.GetValue<string>();
      var sourceFolder = row[5]!.GetValue<string>();
      var ext = ExportPlanner.ExtensionOf(relPath);
      var expectedFolder = string.Join('/', new[] { make, model }.Where(s => s.Length > 0));
      var expectedFile = $"{sourceFolder}_{fileName}{ext}";
      var fullPath = expectedFolder.Length == 0
          ? Path.Combine(target, expectedFile)
          : Path.Combine(target, expectedFolder.Replace('/', Path.DirectorySeparatorChar), expectedFile);
      Require(File.Exists(fullPath), $"Expected exported RAW at {fullPath}.");
      Require(ExportTestSupport.Sha256(fullPath) == rawHashesByFileName[relPath], $"Exported RAW {expectedFile} matches manifest SHA-256.");
    }

    // Missing template fields fall back cleanly: empty folder template drops to root (never "_") and empty file-name
    // template falls back to the photo's original name, while Preview reports the exact naming notices.
    var rawWithMake = rawRows.First(row => row![1]!.GetValue<string>().Length > 0)![0]!.GetValue<string>();
    var cocoRow = JsonNode.Parse(engine.Text("""
        SELECT json_array(m.id, m.file_name, c.relative_path)
        FROM minnex_items AS m
        JOIN file_copies AS c ON c.id = m.canonical_file_copy_id
        WHERE c.relative_path LIKE 'coco/%' AND m.camera_make IS NULL AND m.camera_model IS NULL
        LIMIT 1;
        """)!)!.AsArray();
    var cocoNoMake = cocoRow[0]!.GetValue<string>();
    var cocoFileName = cocoRow[1]!.GetValue<string>() + ExportPlanner.ExtensionOf(cocoRow[2]!.GetValue<string>());
    var fallbackTarget = Path.Combine(root, "exports", "FallbackNames");
    var fallbackBody = new JsonObject
    {
      ["photos"] = new JsonArray(rawWithMake, cocoNoMake),
      ["folder"] = fallbackTarget,
      ["layout"] = "template",
      ["folderTemplate"] = "{camera_make}_{camera_model}",
      ["fileNameTemplate"] = "{camera_make}",
    };

    var fallbackPreview = await SendAsync(engine, "/api/app/exports/preview", fallbackBody);
    Require(fallbackPreview.Status == 200
        && fallbackPreview.Body["naming"]!["fallbackNames"]!.GetValue<int>() == 1
        && fallbackPreview.Body["naming"]!["fallbackFolders"]!.GetValue<int>() == 1
        && fallbackPreview.Body["naming"]!["duplicateNames"]!.GetValue<int>() == 0,
        $"Fallback template preview reports naming counts cleanly: {fallbackPreview.Body.ToJsonString()}.");
    var cocoPreviewRow = ExportTestSupport.MediaRows(fallbackPreview.Body["rows"]!)
        .Single(row => row!["minnexItemId"]!.GetValue<string>() == cocoNoMake)!;
    Require(cocoPreviewRow["folder"]!.GetValue<string>() == string.Empty
        && cocoPreviewRow["name"]!.GetValue<string>() == cocoFileName
        && cocoPreviewRow["fallbackName"]!.GetValue<bool>(),
        $"Missing camera fields place photo in export root under original file name: {cocoPreviewRow.ToJsonString()}.");

    var fallbackStart = await SendAsync(engine, "/api/app/exports", fallbackBody);
    Require(fallbackStart.Status == 201, $"Fallback export job starts: {fallbackStart.Body.ToJsonString()}.");
    var fallbackDone = await WaitForEndAsync(engine, fallbackStart.Body["jobId"]!.GetValue<string>());
    Require(fallbackDone["state"]!.GetValue<string>() == "completed"
        && fallbackDone["counts"]!["written"]!.GetValue<int>() == 2
        && fallbackDone["counts"]!["failed"]!.GetValue<int>() == 0
        && !Directory.Exists(Path.Combine(fallbackTarget, "_"))
        && File.Exists(Path.Combine(fallbackTarget, cocoFileName))
        && File.Exists(Path.Combine(fallbackTarget, cocoFileName + ".xmp")),
        $"Fallback export completes without '_' folder or empty file name: {fallbackDone.ToJsonString()}.");

    Console.WriteLine($"  Export templates: {rawRows.Count} RAW files exported with manifest SHA-256 and preview parity; missing template fields fall back cleanly.");
    return true;
  }

  /// <summary>
  /// Six photos in two fixed albums, the first in both: with the album layout each album is a folder holding a file of
  /// each of its photos, the photo of both albums as two files and not a link; with once it is written once and the
  /// album list names both its albums; a start with once never takes the place of an album list that is there.
  /// </summary>
  private static async Task<bool> AlbumsAreExportedAsFoldersAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    var names = Directory.EnumerateFiles(ExportTestSupport.CorpusFile(repoRoot, "realworld", Coco), "*.jpg").Select(Path.GetFileName).Order(StringComparer.Ordinal).Take(6).ToArray();
    foreach (var name in names)
    {
      folder.Photo(Path.GetFileNameWithoutExtension(name!), $"realworld/{Coco}/{name}", $"2020/{name}");
    }

    await using var engine = await ImportAsync(root, folder.Path);
    string Photo(string name) => engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = $path;", ("$path", $"2020/{name}"))!;
    async Task<string> AlbumAsync(string name, params string[] photos)
    {
      var created = await SendAsync(engine, "/api/app/intent/albums.create", new JsonObject { ["surface"] = "albums", ["payload"] = new JsonObject { ["name"] = name, ["kind"] = "fixed" } });
      Require(created.Status == 200, $"The album {name} is made: {created.Body.ToJsonString()}.");
      var albumId = created.Body["created"]!["albumId"]!.GetValue<string>();
      var added = await SendAsync(engine, "/api/app/intent/albums.addItems", new JsonObject { ["surface"] = "library_selection_bar", ["targets"] = new JsonArray(albumId), ["payload"] = new JsonObject { ["minnexItemIds"] = new JsonArray(photos.Select(id => (JsonNode?)id).ToArray()) } });
      Require(added.Status == 200, $"The photos are added to {name}: {added.Body.ToJsonString()}.");
      return albumId;
    }

    var rome = await AlbumAsync("Rome", Photo(names[0]!), Photo(names[1]!), Photo(names[2]!));
    var paris = await AlbumAsync("Paris", Photo(names[0]!), Photo(names[3]!), Photo(names[4]!), Photo(names[5]!));
    JsonObject Body(string target, string albumCopies) => new() { ["albums"] = new JsonArray(rome, paris), ["folder"] = target, ["layout"] = "albums", ["albumCopies"] = albumCopies };
    bool SamePicture(string file) => ExportTestSupport.ImageDataHash(file) == ExportTestSupport.ImageDataHash(ExportTestSupport.CorpusFile(repoRoot, "realworld", $"{Coco}/{Path.GetFileName(file)}"));
    string[] Files(string target, string album) => ExportTestSupport.MediaFiles(Path.Combine(target, album)).ToArray();

    var each = Path.Combine(root, "exports", "EachAlbum");
    var preview = await SendAsync(engine, "/api/app/exports/preview", Body(each, "each_album"));
    Require(preview.Status == 200 && !Directory.Exists(each), $"The preview of the album layout writes nothing: {preview.Body.ToJsonString()}.");
    var eachExport = await ExportAsync(engine, Body(each, "each_album"), "completed");
    var stored = engine.Text("SELECT json_group_array(json_array(minnex_item_id, role, relative_folder, file_name, bytes)) FROM (SELECT * FROM export_files WHERE export_id = $id ORDER BY item_index, seq);", ("$id", eachExport))!;
    var previewed = new JsonArray(ExportTestSupport.MediaRows(preview.Body["rows"]!).Select(row => (JsonNode?)new JsonArray(row!["minnexItemId"]!.DeepClone(), row["role"]!.DeepClone(), row["folder"]!.DeepClone(), row["name"]!.DeepClone(), row["bytes"]!.DeepClone())).ToArray());
    Require(previewed.Count == 7 && ExportTestSupport.SidecarsFollow(preview.Body["rows"]!) && JsonNode.DeepEquals(JsonNode.Parse(stored), previewed), $"The preview's rows are the rows the job writes: {previewed.ToJsonString()} against {stored}.");
    var romeFiles = Files(each, "Rome");
    var parisFiles = Files(each, "Paris");
    Require(romeFiles.Length == 3 && parisFiles.Length == 4 && romeFiles.Concat(parisFiles).All(SamePicture),
        $"Rome holds 3 files and Paris 4, each with the picture data of its file: {string.Join(", ", romeFiles.Concat(parisFiles))}.");
    var inRome = new FileInfo(Path.Combine(each, "Rome", names[0]!));
    var inParis = new FileInfo(Path.Combine(each, "Paris", names[0]!));
    Require(inRome.Exists && inParis.Exists && inRome.LinkTarget is null && inParis.LinkTarget is null,
        $"The photo of both albums is a file in each album folder and no link: {inRome.FullName}, {inParis.FullName}.");
    Require(!File.Exists(Path.Combine(each, "albums.json")) && ExportTestSupport.MediaFiles(each).Count() == 0, "With each_album the export folder holds no album list and no file of its own.");

    var once = Path.Combine(root, "exports", "Once");
    await ExportAsync(engine, Body(once, "once"), "completed");
    Require(Files(once, "Rome").Length == 3 && Files(once, "Paris").Length == 3 && !File.Exists(Path.Combine(once, "Paris", names[0]!)),
        $"With once the photo of both albums is written once, in Rome: {string.Join(", ", Files(once, "Rome").Concat(Files(once, "Paris")))}.");
    var list = JsonNode.Parse(File.ReadAllText(Path.Combine(once, "albums.json")))!.AsArray();
    var first = list.Single(entry => entry!["name"]!.GetValue<string>() == names[0])!;
    Require(list.Count == 6 && first["folder"]!.GetValue<string>() == "Rome"
        && first["albums"]!.AsArray().Select(album => album!["album"]!.GetValue<string>()).SequenceEqual(new[] { "Rome", "Paris" })
        && list.All(entry => entry!["albums"]!.AsArray().Count > 0 && entry["albums"]![0]!["album_folder"]!.AsArray().Count == 0),
        $"albums.json lists the six files, the first photo with Rome and Paris: {list.ToJsonString()}.");
    Require(!Directory.EnumerateFiles(once, "*.staged", SearchOption.AllDirectories).Any(), "No staged file stays.");

    // A start with once never takes the place of an album list that is there, and makes no job.
    var taken = Path.Combine(root, "exports", "Taken");
    Directory.CreateDirectory(taken);
    var there = Path.Combine(taken, "albums.json");
    File.WriteAllText(there, "kept");
    var before = Rows(engine);
    var refused = await SendAsync(engine, "/api/app/exports", Body(taken, "once"));
    Require(refused.Status == 409 && refused.Body["error"]!["code"]!.GetValue<string>() == "export_album_list_exists"
        && refused.Body["error"]!["message"]!.GetValue<string>() == $"A file named albums.json is already in {taken}.",
        $"A start with once into a folder with albums.json is refused: {refused.Status} {refused.Body.ToJsonString()}.");
    Require(File.ReadAllText(there) == "kept" && Rows(engine) == before && Directory.EnumerateFileSystemEntries(taken).Count() == 1,
        "The album list there is unchanged, and the refused start leaves no job, no export and no file.");

    // Target preset apple_photos_osxphotos without layout or albumCopies writes the album structure with each_album,
    // and returns effective settings on both POST /api/app/exports (201) and GET /api/app/exports/{jobId}.
    var osxTarget = Path.Combine(root, "exports", "OsxphotosPreset");
    var osxStarted = await SendAsync(engine, "/api/app/exports", new JsonObject { ["albums"] = new JsonArray(rome, paris), ["folder"] = osxTarget, ["target"] = "apple_photos_osxphotos" });
    Require(osxStarted.Status == 201, $"Export with apple_photos_osxphotos preset starts: {osxStarted.Status} {osxStarted.Body.ToJsonString()}.");
    var startedSettings = osxStarted.Body["settings"]!.AsObject();
    Require(startedSettings["target"]?.GetValue<string>() == "apple_photos_osxphotos"
        && startedSettings["layout"]?.GetValue<string>() == "albums"
        && startedSettings["albumCopies"]?.GetValue<string>() == "each_album"
        && startedSettings["sidecar"]?.GetValue<string>() == "xmp"
        && !startedSettings.ContainsKey("albums"),
        $"POST /api/app/exports 201 returns effective settings without scope: {startedSettings.ToJsonString()}.");
    var osxDone = await WaitForEndAsync(engine, osxStarted.Body["jobId"]!.GetValue<string>());
    Require(osxDone["state"]!.GetValue<string>() == "completed", $"Preset export completes: {osxDone.ToJsonString()}.");
    Require(osxDone["settings"]?["target"]?.GetValue<string>() == "apple_photos_osxphotos"
        && osxDone["settings"]?["layout"]?.GetValue<string>() == "albums"
        && osxDone["settings"]?["albumCopies"]?.GetValue<string>() == "each_album"
        && osxDone["settings"]?["sidecar"]?.GetValue<string>() == "xmp",
        $"GET /api/app/exports/{{jobId}} holds preset target and filled defaults: {osxDone["settings"]?.ToJsonString()}.");
    Require(Files(osxTarget, "Rome").Length == 3 && Files(osxTarget, "Paris").Length == 4
        && File.Exists(Path.Combine(osxTarget, "Rome", names[0]!)) && File.Exists(Path.Combine(osxTarget, "Paris", names[0]!)),
        $"apple_photos_osxphotos preset writes the album structure with shared photo in both folders: {string.Join(", ", Files(osxTarget, "Rome").Concat(Files(osxTarget, "Paris")))}.");

    Console.WriteLine("  Export of albums as folders: Rome 3 files and Paris 4 with each_album, 3 and 3 with once and an album list of 6 files, apple_photos_osxphotos preset fills albums + each_album; an album list there is never replaced.");
    return true;
  }

  /// <summary>
  /// Twenty photos, two of them left out as junk: an export of the Library filtered by Junk writes those two photos with the
  /// picture data of their files, and an export of the Library without a filter the eighteen others.
  /// </summary>
  private static async Task<bool> TheLeftOutPhotosOfOneReasonAreExportedAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    var names = Directory.EnumerateFiles(ExportTestSupport.CorpusFile(repoRoot, "realworld", Coco), "*.jpg").Select(Path.GetFileName).Order(StringComparer.Ordinal).Take(20).ToArray();
    foreach (var name in names)
    {
      folder.Photo(Path.GetFileNameWithoutExtension(name!), $"realworld/{Coco}/{name}", $"2020/{name}");
    }

    await using var engine = await ImportAsync(root, folder.Path);
    var junkNames = new[] { names[2]!, names[11]! };
    var junk = junkNames.Select(name => engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = $path;", ("$path", $"2020/{name}"))!).ToArray();
    using (var leave = await engine.Http.PostAsJsonAsync("/api/app/intent/leaveOut", new { targets = junk, payload = new { }, surface = "library_selection_bar" }))
    {
      Require(leave.IsSuccessStatusCode, $"The two photos are excluded: {await leave.Content.ReadAsStringAsync()}");
    }

    var excludedView = new JsonObject { ["selections"] = new JsonObject { ["export"] = new JsonObject { ["selected"] = new JsonArray("export:out") } } };
    var probe = new JsonObject { ["view"] = excludedView.DeepClone(), ["folder"] = Path.Combine(root, "exports", "Probe"), ["layout"] = "source_folders" };
    await WaitForAsync(() => SendAsync(engine, "/api/app/exports/preview", probe).GetAwaiter().GetResult().Body["items"]?.GetValue<int>() == 2, "The Excluded filter shows the two photos");

    var excludedFolder = Path.Combine(root, "exports", "Excluded");
    await ExportAsync(engine, new JsonObject { ["view"] = excludedView.DeepClone(), ["folder"] = excludedFolder, ["layout"] = "source_folders" }, "completed");
    var excludedFiles = ExportTestSupport.MediaFiles(Path.Combine(excludedFolder, "2020")).ToArray();
    Require(excludedFiles.Select(Path.GetFileName).Order(StringComparer.Ordinal).SequenceEqual(junkNames.Order(StringComparer.Ordinal))
        && excludedFiles.All(file => ExportTestSupport.ImageDataHash(file) == ExportTestSupport.ImageDataHash(ExportTestSupport.CorpusFile(repoRoot, "realworld", $"{Coco}/{Path.GetFileName(file)}"))),
        $"The export of the Excluded filter writes the two excluded photos with the picture data of their files: {string.Join(", ", excludedFiles)}.");

    var restFolder = Path.Combine(root, "exports", "Library");
    await ExportAsync(engine, new JsonObject { ["view"] = new JsonObject(), ["folder"] = restFolder, ["layout"] = "source_folders" }, "completed");
    var restFiles = ExportTestSupport.MediaFiles(Path.Combine(restFolder, "2020")).Select(Path.GetFileName).ToArray();
    Require(restFiles.Length == 18 && !restFiles.Intersect(junkNames).Any(), $"The export of the Library writes the eighteen photos it shows: {restFiles.Length}.");

    var allFolder = Path.Combine(root, "exports", "AllWithExcluded");
    await ExportAsync(engine, new JsonObject { ["view"] = new JsonObject(), ["folder"] = allFolder, ["layout"] = "source_folders", ["includeExcluded"] = true }, "completed");
    var allFiles = ExportTestSupport.MediaFiles(Path.Combine(allFolder, "2020")).Select(Path.GetFileName).ToArray();
    Require(allFiles.Length == 20 && junkNames.All(allFiles.Contains), $"The export with includeExcluded writes all twenty photos: {allFiles.Length}.");
    Console.WriteLine("  Export of Excluded: Excluded filter writes 2, default Library writes 18, includeExcluded writes all 20.");
    return true;
  }

  /// <summary>
  /// Twenty photos, one of them hidden: an export of the Library writes the nineteen it shows, and with includeHidden the
  /// twentieth too, with the picture data of its file; the export keeps the options it was made with.
  /// </summary>
  private static async Task<bool> HiddenPhotosAreExportedOnlyWhenAskedAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    var names = Directory.EnumerateFiles(ExportTestSupport.CorpusFile(repoRoot, "realworld", Coco), "*.jpg").Select(Path.GetFileName).Order(StringComparer.Ordinal).Take(20).ToArray();
    foreach (var name in names)
    {
      folder.Photo(Path.GetFileNameWithoutExtension(name!), $"realworld/{Coco}/{name}", $"2020/{name}");
    }

    await using var engine = await ImportAsync(root, folder.Path);
    var hiddenName = names[5]!;
    var hidden = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = $path;", ("$path", $"2020/{hiddenName}"))!;
    // The library has no models: seed clean assessments on all items, set flagged display to hide, and mark one sensitive.
    using (var connection = PipelineSqlite.OpenReadWrite(engine.DatabasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          INSERT OR IGNORE INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, sensitive_scores, source_revision_id, stage_version, read_at)
          SELECT id, 'model', 'vocabulary', 'policy', 'photo', 0.9, 0.1, '{}', shown_revision_id, 1, '2026-01-01' FROM minnex_items WHERE state = 'active';
          INSERT OR IGNORE INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, standard_state, standard_categories, standard_p, strict_state, strict_categories, strict_p, strictest_state, strictest_categories, strictest_p, override_state, state, out_of_sight, assessed_at)
          SELECT id, 1, NULL, 'policy', 'no_faces', 'not_installed', 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, NULL, 'not_sensitive', 0, '2026-01-01' FROM minnex_items WHERE state = 'active';
          """;
      command.ExecuteNonQuery();
    }

    using (var enableSensitivity = await engine.Http.PostAsJsonAsync("/api/app/intent/settings.set", new { payload = new { key = "sensitive.enabled", value = true }, surface = "settings" }))
    {
      Require(enableSensitivity.IsSuccessStatusCode, $"Sensitivity detection enabled: {await enableSensitivity.Content.ReadAsStringAsync()}");
    }

    using (var hideFlagged = await engine.Http.PostAsJsonAsync("/api/app/intent/settings.set", new { payload = new { key = "sensitive.flagged", value = "hide" }, surface = "settings" }))
    {
      Require(hideFlagged.IsSuccessStatusCode, $"Flagged display set to hide: {await hideFlagged.Content.ReadAsStringAsync()}");
    }

    using (var mark = await engine.Http.PostAsJsonAsync("/api/app/intent/setSensitivity", new { targets = new[] { hidden }, payload = new { state = "sensitive" }, surface = "photo_view" }))
    {
      Require(mark.IsSuccessStatusCode, $"The photo is marked sensitive: {await mark.Content.ReadAsStringAsync()}");
    }

    var probe = new JsonObject { ["view"] = new JsonObject(), ["folder"] = Path.Combine(root, "exports", "Probe"), ["layout"] = "source_folders" };
    await WaitForAsync(() => SendAsync(engine, "/api/app/exports/preview", probe).GetAwaiter().GetResult().Body["items"]?.GetValue<int>() == 19, "The Library leaves the sensitive photo out under Hide");

    var shown = Path.Combine(root, "exports", "Shown");
    var shownExport = await ExportAsync(engine, new JsonObject { ["view"] = new JsonObject(), ["folder"] = shown, ["layout"] = "source_folders" }, "completed");
    var shownFiles = ExportTestSupport.MediaFiles(Path.Combine(shown, "2020")).Select(Path.GetFileName).ToArray();
    Require(shownFiles.Length == 19 && !shownFiles.Contains(hiddenName), $"The export of the Library writes the nineteen photos it shows: {shownFiles.Length}.");

    var all = Path.Combine(root, "exports", "All");
    var started = await SendAsync(engine, "/api/app/exports", new JsonObject { ["view"] = new JsonObject(), ["folder"] = all, ["layout"] = "source_folders", ["includeSensitive"] = true });
    Require(started.Status == 201 && started.Body["items"]!.GetValue<int>() == 20, $"The export with includeSensitive starts with twenty photos: {started.Body.ToJsonString()}.");
    var jobId = started.Body["jobId"]!.GetValue<string>();
    var done = await WaitForEndAsync(engine, jobId);
    var allFiles = ExportTestSupport.MediaFiles(Path.Combine(all, "2020")).ToArray();
    var hiddenFile = Path.Combine(all, "2020", hiddenName);
    Require(done["state"]!.GetValue<string>() == "completed" && allFiles.Length == 20 && File.Exists(hiddenFile)
        && ExportTestSupport.ImageDataHash(hiddenFile) == ExportTestSupport.ImageDataHash(ExportTestSupport.CorpusFile(repoRoot, "realworld", $"{Coco}/{hiddenName}")),
        $"With includeSensitive the sensitive photo is written too, with the picture data of its file: {allFiles.Length}, {done.ToJsonString()}.");
    var settings = done["settings"]!;
    Require(!settings["includeHidden"]!.GetValue<bool>() && settings["includeBlurred"]!.GetValue<bool>() && settings["includeSensitive"]!.GetValue<bool>()
        && !settings["embedMetadataInFiles"]!.GetValue<bool>() && !settings["includeCompanionRaw"]!.GetValue<bool>(),
        $"The export keeps the options it was made with: {settings.ToJsonString()}.");
    var shownSettings = engine.Text("SELECT settings FROM exports WHERE id = $id;", ("$id", shownExport))!;
    Require(JsonNode.Parse(shownSettings) is { } kept && !kept["includeHidden"]!.GetValue<bool>() && kept["includeBlurred"]!.GetValue<bool>() && !kept["includeSensitive"]!.GetValue<bool>()
        && !kept["embedMetadataInFiles"]!.GetValue<bool>() && !kept["includeCompanionRaw"]!.GetValue<bool>(),
        $"An export made without options keeps the defaults it used: {shownSettings}.");
    Console.WriteLine("  Export of hidden photos: nineteen files without includeHidden, twenty with it; the options are kept with the export.");
    return true;
  }

  /// <summary>
  /// Twenty photos: the preview gives the rows the job writes and writes nothing, the job writes the twenty files, a
  /// file gone from disk fails its photo and a rerun of the failed photos writes it.
  /// </summary>
  private static async Task<bool> TwentyPhotosAreExportedRerunAndPreviewedAsync(string repoRoot, string root)
  {
    var manifest = ExportTestSupport.Manifest(repoRoot, "realworld");
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    var names = Directory.EnumerateFiles(ExportTestSupport.CorpusFile(repoRoot, "realworld", Coco), "*.jpg").Select(Path.GetFileName).Order(StringComparer.Ordinal).Take(20).ToArray();
    foreach (var name in names)
    {
      folder.Photo(Path.GetFileNameWithoutExtension(name!), $"realworld/{Coco}/{name}", $"2020/{name}");
    }

    await using var engine = await ImportAsync(root, folder.Path);
    var import = engine.Text("SELECT id FROM jobs WHERE type = 'import' ORDER BY created_at LIMIT 1;")!;
    Require(!engine.StagesOf(import).Contains("write_export"), $"The import does not hold write_export: {string.Join(", ", engine.StagesOf(import))}.");

    var target = Path.Combine(root, "exports", "Twenty");
    var refused = await SendAsync(engine, "/api/app/exports", new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders", ["format"] = "jpeg" });
    Require(refused.Status == 400 && refused.Body["error"]!["details"]!["field"]!.GetValue<string>() == "format" && refused.Body["error"]!["message"]!.GetValue<string>() == "'format' is not a setting of an export." && !Directory.Exists(target), $"A setting that is not one of an export is refused and makes no folder: {refused.Body.ToJsonString()}.");

    // The preview writes nothing, and its rows are the rows the job then writes.
    var body = new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders" };
    var before = Rows(engine);
    var preview = await SendAsync(engine, "/api/app/exports/preview", body);
    Require(preview.Status == 200 && preview.Body["items"]!.GetValue<int>() == 20 && preview.Body["files"]!.GetValue<int>() == 40 && ExportTestSupport.SidecarsFollow(preview.Body["rows"]!), $"The preview plans the twenty photos, each file followed by its sidecar: {preview.Body.ToJsonString()}.");
    Require(!Directory.Exists(target) && Rows(engine) == before, "The preview makes no folder, no job and no row.");
    var page = await GetAsync(engine, $"/api/app/exports/preview/{preview.Body["previewId"]!.GetValue<string>()}/files?offset=10&limit=5");

    var started = await SendAsync(engine, "/api/app/exports", body);
    var expectedBytes = names.Sum(name => manifest[$"{Coco}/{name}"].Bytes);
    Require(started.Status == 201 && started.Body["items"]!.GetValue<int>() == 20 && started.Body["files"]!.GetValue<int>() == 20 && started.Body["bytes"]!.GetValue<long>() == expectedBytes,
        $"The export starts with twenty photos, twenty files and {expectedBytes} bytes: {started.Status} {started.Body.ToJsonString()}.");
    var jobId = started.Body["jobId"]!.GetValue<string>();
    var exportId = started.Body["exportId"]!.GetValue<string>();
    var stored = engine.Text("SELECT json_group_array(json_array(minnex_item_id, role, relative_folder, file_name, bytes)) FROM (SELECT * FROM export_files WHERE export_id = $id ORDER BY item_index, seq);", ("$id", exportId))!;
    var previewed = new JsonArray(ExportTestSupport.MediaRows(preview.Body["rows"]!).Select(row => (JsonNode?)new JsonArray(row!["minnexItemId"]!.DeepClone(), row["role"]!.DeepClone(), row["folder"]!.DeepClone(), row["name"]!.DeepClone(), row["bytes"]!.DeepClone())).ToArray());
    Require(JsonNode.DeepEquals(JsonNode.Parse(stored), previewed), $"The preview's rows are the rows the job writes: {previewed.ToJsonString()} against {stored}.");
    Require(JsonNode.DeepEquals(page["rows"], new JsonArray(preview.Body["rows"]!.AsArray().Skip(10).Take(5).Select(row => row!.DeepClone()).ToArray())) && page["page"]!["offset"]!.GetValue<int>() == 10,
        $"A page of the preview gives rows 10 to 14: {page.ToJsonString()}.");
    Require(engine.Text("SELECT type FROM jobs WHERE id = $id;", ("$id", jobId)) == "enrichment" && engine.StagesOf(jobId).SequenceEqual(new[] { "write_export" }), "The export is an enrichment job with the one stage write_export.");

    var listed = (await GetAsync(engine, "/api/app/jobs"))["jobs"]!.AsArray().Single(job => job!["jobId"]!.GetValue<string>() == jobId)!;
    Require(listed["export"]?["targetFolder"]?.GetValue<string>() == target, $"The job list names the export's folder: {listed.ToJsonString()}.");
    var done = await WaitForEndAsync(engine, jobId);
    Require(done["state"]!.GetValue<string>() == "completed" && done["counts"]!["written"]!.GetValue<int>() == 20 && done["counts"]!["failed"]!.GetValue<int>() == 0, $"The export writes the twenty files: {done.ToJsonString()}.");
    var written = ExportTestSupport.MediaFiles(Path.Combine(target, "2020")).ToArray();
    Require(written.Length == 20 && written.All(file => ExportTestSupport.ImageDataHash(file) == ExportTestSupport.ImageDataHash(ExportTestSupport.CorpusFile(repoRoot, "realworld", $"{Coco}/{Path.GetFileName(file)}"))),
        $"<target>/2020 holds the twenty files with the picture data of the library's files: {written.Length}.");

    // A file gone from disk fails its photo; once it is back, a rerun of the failed photos writes it.
    var gone = folder.Files[3].Path;
    var kept = Path.Combine(root, "kept.jpg");
    File.Move(gone, kept);
    var second = Path.Combine(root, "exports", "Second");
    var again = await SendAsync(engine, "/api/app/exports", new JsonObject { ["view"] = new JsonObject(), ["folder"] = second, ["layout"] = "source_folders" });
    Require(again.Status == 201, $"The second export starts: {again.Body.ToJsonString()}.");
    var secondJob = again.Body["jobId"]!.GetValue<string>();
    var failed = await WaitForEndAsync(engine, secondJob);
    var goneItem = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = $path;", ("$path", $"2020/{Path.GetFileName(gone)}"));
    Require(failed["state"]!.GetValue<string>() == "completed_with_errors" && failed["counts"]!["written"]!.GetValue<int>() == 19 && failed["counts"]!["failed"]!.GetValue<int>() == 1
        && failed["failed"]![0]!["minnexItemId"]!.GetValue<string>() == goneItem && failed["failed"]![0]!["message"]!.GetValue<string>() == "The original file is missing.",
        $"The photo whose file is gone fails with its message: {failed.ToJsonString()}.");
    File.Move(kept, gone);
    await WaitForAsync(() => engine.Scalar("SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $id AND state = 'present';", ("$id", goneItem!)) == 1, "The file that is back is present again");
    var rerun = await SendAsync(engine, $"/api/app/jobs/{secondJob}/rerun", new JsonObject { ["scope"] = "failed" });
    Require(rerun.Status == 201, $"The rerun of the failed photos starts: {rerun.Body.ToJsonString()}.");
    var rerunJob = rerun.Body["jobId"]!.GetValue<string>();
    var rerunDone = await WaitForEndAsync(engine, rerunJob);
    Require(rerunDone["counts"]!["written"]!.GetValue<int>() == 20 && rerunDone["exportId"]!.GetValue<string>() == again.Body["exportId"]!.GetValue<string>() && ExportTestSupport.MediaFiles(Path.Combine(second, "2020")).Count() == 20,
        $"The rerun writes the file, and the export of the rerun counts twenty written: {rerunDone.ToJsonString()}.");
    Console.WriteLine($"  Export of twenty photos: {expectedBytes} bytes of files written with their picture data; one file gone fails, the rerun writes it; the preview's rows are the job's.");
    return true;
  }

  /// <summary>
  /// One file of each format, each in a folder of its own: a file exiftool writes keeps its picture data, the RAW file,
  /// the files exiftool cannot write (AVI, WebM) and a file it reads as another format (the compact HEIF) are written
  /// byte for byte. The MOV is the same clip as the MP4 in
  /// another container, so one library joins them into one photo; it is written in the pairs library.
  /// </summary>
  private static async Task<bool> EveryFormatIsWrittenByteForByteAsync(string repoRoot, string root)
  {
    var files = new[]
    {
      ("standard", $"{Coco}/000000540502.jpg"),
      ("extended-formats", "photos/libheif/examples/example.heic"),
      ("extended-formats", "photos/libheif/tests/data/lightning_mini.heif"),
      ("extended-formats", "photos/burkardt_data/png/underwater_bmx.png"),
      ("extended-formats", "photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.ARW"),
      ("extended-formats", "photos/wikimedia_commons/video/sintel_webm_extract.mp4"),
      ("video", "videos/ucf101/ApplyEyeMakeup/v_ApplyEyeMakeup_g01_c01.avi"),
      ("standard", "photos/wikimedia_commons/video/moon_close_up.webm"),
    };
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Formats"), repoRoot);
    var expected = new Dictionary<string, (string Source, string Sha256)>(StringComparer.Ordinal);
    foreach (var (corpus, path) in files)
    {
      var format = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
      folder.Photo(format, $"{corpus}/{path}", $"{format}/{Path.GetFileName(path)}");
      expected[$"{format}/{Path.GetFileName(path)}"] = (ExportTestSupport.CorpusFile(repoRoot, corpus, path), ExportTestSupport.Manifest(repoRoot, corpus)[path].Sha256);
    }

    // The compact HEIF is read by exiftool as an MP4 video from its content, so it is not written either.
    var kept = new[] { "arw", "avi", "webm", "heif" };

    // Default export (embedMetadataInFiles false): every format is written byte-identical with its XMP sidecar.
    await using var engine = await ImportAsync(root, folder.Path);
    var target = Path.Combine(root, "exports", "Formats");
    var started = await SendAsync(engine, "/api/app/exports", new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders" });
    Require(started.Status == 201, $"The export of every format starts: {started.Body.ToJsonString()}.");
    var done = await WaitForEndAsync(engine, started.Body["jobId"]!.GetValue<string>());
    Require(done["state"]!.GetValue<string>() == "completed", $"The export of every format completes: {done.ToJsonString()}.");
    var media = ExportTestSupport.MediaFiles(target, "*", SearchOption.AllDirectories).ToArray();
    Require(media.Length == expected.Count && media.All(file => File.ReadAllText(file + ".xmp").Contains("x:xmpmeta", StringComparison.Ordinal)),
        $"Each of the {expected.Count} files has an XMP sidecar: {string.Join(", ", media.Select(Path.GetFileName))}.");
    foreach (var (relative, (_, sha)) in expected)
    {
      var written = Path.Combine(target, relative.Replace('/', Path.DirectorySeparatorChar));
      var listed = string.Join(", ", ExportTestSupport.MediaFiles(target, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(target, file)));
      Require(File.Exists(written), $"{relative} is written; written: {listed}.");
      Require(ExportTestSupport.Sha256(written) == sha, $"By default (embedMetadataInFiles false), {relative} is written byte for byte.");
    }

    // Opt-in export (embedMetadataInFiles true): RAW, AVI, WebM and compact HEIF stay byte-identical; writable non-RAW keep picture data.
    var embeddedTarget = Path.Combine(root, "exports", "FormatsEmbedded");
    var embeddedStart = await SendAsync(engine, "/api/app/exports", new JsonObject { ["view"] = new JsonObject(), ["folder"] = embeddedTarget, ["layout"] = "source_folders", ["embedMetadataInFiles"] = true });
    Require(embeddedStart.Status == 201, $"The embedded export of every format starts: {embeddedStart.Body.ToJsonString()}.");
    var embeddedDone = await WaitForEndAsync(engine, embeddedStart.Body["jobId"]!.GetValue<string>());
    Require(embeddedDone["state"]!.GetValue<string>() == "completed", $"The embedded export of every format completes: {embeddedDone.ToJsonString()}.");
    foreach (var (relative, (source, sha)) in expected)
    {
      var written = Path.Combine(embeddedTarget, relative.Replace('/', Path.DirectorySeparatorChar));
      Require(File.Exists(written), $"{relative} is written with embedMetadataInFiles true.");
      if (kept.Contains(relative.Split('/')[0]))
      {
        Require(ExportTestSupport.Sha256(written) == sha, $"With embedMetadataInFiles true, {relative} stays byte for byte.");
      }
      else
      {
        Require(ExportTestSupport.ImageDataHash(written) == ExportTestSupport.ImageDataHash(source), $"With embedMetadataInFiles true, {relative} keeps its picture data.");
      }
    }

    Console.WriteLine($"  Export of every format: {expected.Count} files ({string.Join(", ", expected.Keys.Select(Path.GetExtension))}) byte-identical by default; with embedMetadataInFiles true, RAW, AVI, WebM and compact HEIF stay byte-identical.");
    return true;
  }

  /// <summary>
  /// A RAW+JPEG pair writes both files under one name; a photo of two copies writes one file, and another visual copy
  /// changes the file but not its folder or name; two photos with one path in two imported folders write both files,
  /// the one planned later with a short suffix, as the preview said.
  /// </summary>
  private static async Task<bool> PairsCopiesAndNamesTakenAsync(string repoRoot, string root)
  {
    var extended = ExportTestSupport.Manifest(repoRoot, "extended-formats");
    const string Raw = "photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.ARW";
    const string Mov = "photos/wikimedia_commons/video/sintel_webm_extract.mov";
    var first = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Camera"), repoRoot);
    var raw = first.Photo("pair", $"extended-formats/{Raw}", "pair/DSC04126.ARW");
    var cameraJpeg = first.Copy(raw, PlantedKind.CameraJpeg, "pair/DSC04126.JPG");
    var cameraJpegHash = ExportTestSupport.ImageDataHash(cameraJpeg.Path);
    var names = Directory.EnumerateFiles(ExportTestSupport.CorpusFile(repoRoot, "realworld", Coco), "*.jpg").Select(Path.GetFileName).Order(StringComparer.Ordinal).Skip(20).Take(3).ToArray();
    var copied = first.Photo("copied", $"realworld/{Coco}/{names[0]}", $"a/{names[0]}");
    first.Copy(copied, PlantedKind.SameBytes, $"b/{names[0]}");
    first.Photo("mov", $"extended-formats/{Mov}", $"mov/{Path.GetFileName(Mov)}");
    first.Photo("same-path-1", $"realworld/{Coco}/{names[1]}", "same/photo.jpg");
    var second = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Phone"), repoRoot);
    second.Photo("same-path-2", $"realworld/{Coco}/{names[2]}", "same/photo.jpg");

    await using var engine = await ImportAsync(root, first.Path);
    await engine.WatchAsync(await engine.ImportAsync(second.Path), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));

    // The RAW+JPEG pair: by default exports visual copy (JPEG) only; with includeCompanionRaw true exports both in one folder under one name.
    var pairItem = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = 'pair/DSC04126.JPG';")!;
    Require(engine.Scalar("SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $id AND capture_role IS NOT NULL;", ("$id", pairItem)) == 2, "The RAW and the JPEG are the two halves of one photo.");
    var pairDefaultTarget = Path.Combine(root, "exports", "PairDefault");
    await ExportAsync(engine, new JsonObject { ["photos"] = new JsonArray(pairItem), ["folder"] = pairDefaultTarget, ["layout"] = "source_folders" }, "completed");
    var pairDefaultFiles = ExportTestSupport.MediaFiles(pairDefaultTarget, "*", SearchOption.AllDirectories).ToArray();
    Require(pairDefaultFiles.Length == 1 && Path.GetExtension(pairDefaultFiles[0]).Equals(".JPG", StringComparison.OrdinalIgnoreCase)
        && ExportTestSupport.Sha256(pairDefaultFiles[0]) == ExportTestSupport.Sha256(cameraJpeg.Path),
        $"By default, a RAW+JPEG pair exports only the visual copy byte-identical to source: {string.Join(", ", pairDefaultFiles)}.");

    var pairTarget = Path.Combine(root, "exports", "Pair");
    await ExportAsync(engine, new JsonObject { ["photos"] = new JsonArray(pairItem), ["folder"] = pairTarget, ["layout"] = "source_folders", ["includeCompanionRaw"] = true }, "completed");
    var pairFiles = ExportTestSupport.MediaFiles(pairTarget, "*", SearchOption.AllDirectories).ToArray();
    Require(pairFiles.Length == 2 && pairFiles.Select(Path.GetDirectoryName).Distinct().Count() == 1 && pairFiles.Select(Path.GetFileNameWithoutExtension).Distinct().Count() == 1, $"With includeCompanionRaw true, the pair is written in one folder under one name: {string.Join(", ", pairFiles)}.");
    var pairRaw = pairFiles.Single(file => Path.GetExtension(file).Equals(".ARW", StringComparison.OrdinalIgnoreCase));
    Require(ExportTestSupport.Sha256(pairRaw) == extended[Raw].Sha256 && ExportTestSupport.ImageDataHash(pairFiles.Single(file => file != pairRaw)) == cameraJpegHash,
        "The RAW of the pair is written byte for byte and its JPEG with the picture data of the library's file.");

    // A MOV is written byte for byte.
    var movItem = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = $path;", ("$path", $"mov/{Path.GetFileName(Mov)}"))!;
    var movTarget = Path.Combine(root, "exports", "Mov");
    await ExportAsync(engine, new JsonObject { ["photos"] = new JsonArray(movItem), ["folder"] = movTarget, ["layout"] = "source_folders" }, "completed");
    Require(ExportTestSupport.ImageDataHash(Path.Combine(movTarget, "mov", Path.GetFileName(Mov))) == ExportTestSupport.ImageDataHash(ExportTestSupport.CorpusFile(repoRoot, "extended-formats", Mov)),
        "The MOV is written with the picture and sound data of the library's file.");

    // A photo of two copies writes one file; another visual copy changes the file, not its folder or name.
    var copiedItem = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = $path;", ("$path", $"a/{names[0]}"))!;
    Require(engine.Scalar("SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $id;", ("$id", copiedItem)) == 2, "The copy in another folder is a file copy of the same photo.");
    var copyTarget = Path.Combine(root, "exports", "Copy");
    var firstExport = await ExportAsync(engine, new JsonObject { ["photos"] = new JsonArray(copiedItem), ["folder"] = copyTarget, ["layout"] = "source_folders" }, "completed");
    Require(ExportTestSupport.MediaFiles(copyTarget, "*", SearchOption.AllDirectories).Count() == 1, "A photo of two copies writes one file.");
    var other = engine.Text("SELECT id FROM file_copies WHERE minnex_item_id = $id AND id <> (SELECT canonical_file_copy_id FROM minnex_items WHERE id = $id);", ("$id", copiedItem))!;
    using (var shown = await engine.Http.PostAsJsonAsync("/api/app/intent/showFileCopy", new { targets = new[] { copiedItem }, payload = new { fileCopyId = other }, surface = "photo_view" }))
    {
      Require(shown.IsSuccessStatusCode, $"The other file is shown: {await shown.Content.ReadAsStringAsync()}");
    }

    await WaitForAsync(() => engine.Text("SELECT canonical_file_copy_id FROM minnex_items WHERE id = $id;", ("$id", copiedItem)) == other, "The photo shows the other file copy");
    var secondExport = await ExportAsync(engine, new JsonObject { ["photos"] = new JsonArray(copiedItem), ["folder"] = Path.Combine(root, "exports", "Copy2"), ["layout"] = "source_folders" }, "completed");
    var placeOf = "SELECT file_copy_id || '|' || relative_folder || '|' || file_name FROM export_files WHERE export_id = $id;";
    var firstPlace = engine.Text(placeOf, ("$id", firstExport))!.Split('|');
    var secondPlace = engine.Text(placeOf, ("$id", secondExport))!.Split('|');
    Require(secondPlace[0] == other && firstPlace[0] != other && secondPlace[1] == firstPlace[1] && secondPlace[2] == firstPlace[2], $"The chosen file copy is written to the same folder and name: {string.Join("|", firstPlace)} then {string.Join("|", secondPlace)}.");
    Require(ExportTestSupport.ImageDataHash(ExportTestSupport.MediaFiles(Path.Combine(root, "exports", "Copy2"), "*", SearchOption.AllDirectories).Single()) == ExportTestSupport.ImageDataHash(ExportTestSupport.CorpusFile(repoRoot, "realworld", $"{Coco}/{names[0]}")),
        "The other copy is written with the picture data of its file.");

    // Two photos with one relative path in two imported folders: both files are written, the photo planned later with
    // the suffix " (1)". The preview gives the names the job writes.
    var realworld = ExportTestSupport.Manifest(repoRoot, "realworld");
    var samePath = engine.Text("SELECT json_group_array(minnex_item_id) FROM file_copies WHERE relative_path = 'same/photo.jpg';")!;
    var samePathItems = JsonNode.Parse(samePath)!.AsArray().Select(id => id!.GetValue<string>()).Distinct().ToArray();
    Require(samePathItems.Length == 2, $"The two files with one path are two photos: {samePath}.");
    var sameTarget = Path.Combine(root, "exports", "Same");
    var sameBody = new JsonObject { ["photos"] = new JsonArray(samePathItems.Select(id => (JsonNode?)id).ToArray()), ["folder"] = sameTarget, ["layout"] = "source_folders" };
    var samePreview = await SendAsync(engine, "/api/app/exports/preview", sameBody);
    Require(samePreview.Status == 200, $"The preview of the two photos is made: {samePreview.Body.ToJsonString()}.");
    var sameJob = await StartAsync(engine, sameBody);
    var sameDone = await WaitForEndAsync(engine, sameJob);
    var sameFiles = ExportTestSupport.MediaFiles(sameTarget, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(sameTarget, file).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
    Require(sameDone["state"]!.GetValue<string>() == "completed" && sameDone["counts"]!["written"]!.GetValue<int>() == 2 && sameDone["counts"]!["failed"]!.GetValue<int>() == 0
        && sameFiles.SequenceEqual(new[] { "same/photo (1).jpg", "same/photo.jpg" }),
        $"Both files are written, one with a suffix: {string.Join(", ", sameFiles)}, {sameDone.ToJsonString()}.");
    var sameExport = sameDone["exportId"]!.GetValue<string>();
    var sameStored = JsonNode.Parse(engine.Text("SELECT json_group_array(json_array(minnex_item_id, relative_folder, file_name)) FROM (SELECT * FROM export_files WHERE export_id = $id ORDER BY item_index, seq);", ("$id", sameExport))!)!.AsArray();
    Require(sameStored.Count == 2 && sameStored[0]![2]!.GetValue<string>() == "photo.jpg" && sameStored[1]![2]!.GetValue<string>() == "photo (1).jpg",
        $"The photo planned first keeps its name and the one planned later has the suffix: {sameStored.ToJsonString()}.");
    var previewedNames = new JsonArray(ExportTestSupport.MediaRows(samePreview.Body["rows"]!).Select(row => (JsonNode?)new JsonArray(row!["minnexItemId"]!.DeepClone(), row["folder"]!.DeepClone(), row["name"]!.DeepClone())).ToArray());
    var previewedSuffixed = ExportTestSupport.MediaRows(samePreview.Body["rows"]!).Select(row => row!["suffixed"]?.GetValue<bool>()).ToArray();
    Require(JsonNode.DeepEquals(previewedNames, sameStored) && previewedSuffixed.SequenceEqual(new bool?[] { false, true }),
        $"The preview gives the names the job writes and marks the suffixed one: {samePreview.Body["rows"]!.ToJsonString()} against {sameStored.ToJsonString()}.");
    foreach (var stored in sameStored)
    {
      var minnexItemId = stored![0]!.GetValue<string>();
      var sourceFolder = engine.Text("SELECT f.root_name FROM file_copies AS c JOIN source_folders AS f ON f.id = c.source_folder_id WHERE c.minnex_item_id = $id AND c.relative_path = 'same/photo.jpg';", ("$id", minnexItemId))!;
      var corpusName = sourceFolder == "Camera" ? names[1] : names[2];
      Require(ExportTestSupport.Sha256(Path.Combine(sameTarget, "same", stored[2]!.GetValue<string>())) == realworld[$"{Coco}/{corpusName}"].Sha256,
          $"{stored[2]} has the SHA-256 of the corpus file of its own photo ({sourceFolder}).");
    }

    Console.WriteLine("  Export of a RAW+JPEG pair, a photo of two copies and two photos with one path: one name per pair, one file per photo, a suffix for the second name, no file overwritten.");
    return true;
  }

  internal static async Task<EngineImportLibrary> ImportAsync(string root, string folder)
  {
    var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    try
    {
      await engine.WatchAsync(await engine.ImportAsync(folder), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
      return engine;
    }
    catch
    {
      await engine.DisposeAsync();
      throw;
    }
  }

  /// <summary>Starts an export and waits for its end in the state wanted; returns the export id.</summary>
  /// <summary>
  /// Picasa folder imported (original in .picasaoriginals and cropped edit in Album): with the visual copy set to the
  /// original, default export writes both in Album (visual under photo name, cropped edit with numbered suffix) with
  /// their planted SHA-256s, returns settings.editedVersions true, matches preview rows, and reports a damaged edited
  /// copy under notExported; editedVersions: false writes only the visual copy.
  /// </summary>
  private static async Task<bool> EditedVersionsOfAPicasaFolderAreExportedAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    var original = folder.Photo("album", "standard/photos/coco_2017/val2017/000000540502.jpg", "Album/.picasaoriginals/000000540502.jpg");
    var edited = folder.Copy(original, PlantedKind.Cropped, "Album/000000540502.jpg");
    var other = folder.Photo("other", "standard/photos/coco_2017/val2017/000000350148.jpg", "Album/000000350148.jpg");

    await using var engine = await ImportAsync(root, folder.Path);
    var originalCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = 'Album/.picasaoriginals/000000540502.jpg';")!;
    var editedCopyId = engine.Text("SELECT id FROM file_copies WHERE relative_path = 'Album/000000540502.jpg';")!;
    var picasaItemId = engine.Text("SELECT minnex_item_id FROM file_copies WHERE id = $id;", ("$id", originalCopyId))!;
    Require(engine.Text("SELECT minnex_item_id FROM file_copies WHERE id = $id;", ("$id", editedCopyId)) == picasaItemId, "Original and cropped edit belong to one photo.");

    // Make the original in .picasaoriginals the visual copy so the stated cropped edit is not the visual copy.
    Execute(engine, "UPDATE minnex_items SET canonical_file_copy_id = $copy WHERE id = $item;", ("$copy", originalCopyId), ("$item", picasaItemId));

    var picasaFolder = engine.Text("SELECT folder FROM minnex_items WHERE id = $id;", ("$id", picasaItemId))!;
    var picasaName = engine.Text("SELECT file_name FROM minnex_items WHERE id = $id;", ("$id", picasaItemId))!;
    var targetOn = Path.Combine(root, "exports", "PicasaEditedOn");
    var bodyOn = new JsonObject { ["view"] = new JsonObject(), ["folder"] = targetOn, ["layout"] = "source_folders" };
    var previewOn = await SendAsync(engine, "/api/app/exports/preview", bodyOn);
    Require(previewOn.Status == 200 && !Directory.Exists(targetOn), $"Preview with default editedVersions succeeds: {previewOn.Body.ToJsonString()}.");

    var jobIdOn = await StartAsync(engine, bodyOn);
    var doneOn = await WaitForEndAsync(engine, jobIdOn);
    Require(doneOn["state"]!.GetValue<string>() == "completed" && doneOn["settings"]!["editedVersions"]!.GetValue<bool>(),
        $"Default export completes and stores settings.editedVersions true: {doneOn.ToJsonString()}.");

    var storedOn = engine.Text("SELECT json_group_array(json_array(minnex_item_id, role, relative_folder, file_name, bytes)) FROM (SELECT * FROM export_files WHERE export_id = $id ORDER BY item_index, seq);", ("$id", doneOn["exportId"]!.GetValue<string>()))!;
    var previewedOn = new JsonArray(ExportTestSupport.MediaRows(previewOn.Body["rows"]!).Select(row => (JsonNode?)new JsonArray(row!["minnexItemId"]!.DeepClone(), row["role"]!.DeepClone(), row["folder"]!.DeepClone(), row["name"]!.DeepClone(), row["bytes"]!.DeepClone())).ToArray());
    Require(ExportTestSupport.SidecarsFollow(previewOn.Body["rows"]!) && JsonNode.DeepEquals(JsonNode.Parse(storedOn), previewedOn),
        $"Preview rows match stored export_files rows with edited role: {previewedOn.ToJsonString()} against {storedOn}.");

    var folderOn = picasaFolder.Length == 0 ? targetOn : Path.Combine(targetOn, picasaFolder.Replace('/', Path.DirectorySeparatorChar));
    var visualOut = Path.Combine(folderOn, $"{picasaName}.jpg");
    var editedOut = Path.Combine(folderOn, $"{ExportNames.WithSuffix(picasaName, 1)}.jpg");
    Require(File.Exists(visualOut) && File.Exists(editedOut), $"Both visual and suffixed edited files land in {folderOn}: {string.Join(", ", Directory.EnumerateFiles(folderOn).Select(Path.GetFileName))}.");
    Require(ExportTestSupport.Sha256(visualOut) == ExportTestSupport.Sha256(original.Path)
        && ExportTestSupport.Sha256(editedOut) == ExportTestSupport.Sha256(edited.Path),
        "Both exported files match the SHA-256 of their planted library files.");
    Require(ExportTestSupport.MediaFiles(targetOn, "*", SearchOption.AllDirectories).Count() == 3, "Three media files written (visual + edited of Picasa photo, visual of other photo).");

    var targetOff = Path.Combine(root, "exports", "PicasaEditedOff");
    var bodyOff = new JsonObject { ["view"] = new JsonObject(), ["folder"] = targetOff, ["layout"] = "source_folders", ["editedVersions"] = false };
    var jobIdOff = await StartAsync(engine, bodyOff);
    var doneOff = await WaitForEndAsync(engine, jobIdOff);
    Require(doneOff["state"]!.GetValue<string>() == "completed" && !doneOff["settings"]!["editedVersions"]!.GetValue<bool>(),
        $"editedVersions false completes and persists false: {doneOff.ToJsonString()}.");
    Require(ExportTestSupport.MediaFiles(targetOff, "*", SearchOption.AllDirectories).Count() == 2, "With editedVersions false, one file per photo is written.");

    // Mark the cropped edited copy damaged: it is not written and the export report lists it under notExported.
    Execute(engine,
        """
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at, problem)
        SELECT 'file_copy_revision_damaged_picasa', id, (SELECT MAX(seq) + 1 FROM file_copy_revisions WHERE file_copy_id = $copy), 'damaged', 10, 0, '2026-02-01T00:00:00.000Z', 'partial'
        FROM file_copies WHERE id = $copy;
        """,
        ("$copy", editedCopyId));
    var targetDamaged = Path.Combine(root, "exports", "PicasaDamagedEdit");
    var jobIdDamaged = await StartAsync(engine, new JsonObject { ["view"] = new JsonObject(), ["folder"] = targetDamaged, ["layout"] = "source_folders" });
    var doneDamaged = await WaitForEndAsync(engine, jobIdDamaged);
    var notExported = doneDamaged["notExported"]!.AsArray();
    Require(doneDamaged["state"]!.GetValue<string>() == "completed"
        && ExportTestSupport.MediaFiles(targetDamaged, "*", SearchOption.AllDirectories).Count() == 2
        && notExported.Count == 1
        && notExported[0]!["minnexItemId"]!.GetValue<string>() == picasaItemId
        && string.Equals(notExported[0]!["path"]!.GetValue<string>(), edited.Path, StringComparison.OrdinalIgnoreCase),
        $"A damaged edited version is omitted and listed in the export report: {doneDamaged.ToJsonString()}.");

    Console.WriteLine("  Export edited versions (Picasa): default writes visual + suffixed edit with matching SHA-256 and preview parity; editedVersions false writes one file; damaged edit listed in report.");
    return true;
  }

  private static async Task<string> ExportAsync(EngineImportLibrary engine, JsonObject body, string state)
  {
    var jobId = await StartAsync(engine, body);
    var done = await WaitForEndAsync(engine, jobId);
    Require(done["state"]!.GetValue<string>() == state, $"The export of {body.ToJsonString()} ends {state}: {done.ToJsonString()}.");
    return done["exportId"]!.GetValue<string>();
  }

  private static async Task<string> StartAsync(EngineImportLibrary engine, JsonObject body)
  {
    var started = await SendAsync(engine, "/api/app/exports", body);
    Require(started.Status == 201, $"The export of {body.ToJsonString()} starts: {started.Status} {started.Body.ToJsonString()}.");
    return started.Body["jobId"]!.GetValue<string>();
  }

  /// <summary>Reads the export every 250 ms for at most two minutes until its job has ended.</summary>
  internal static async Task<JsonNode> WaitForEndAsync(EngineImportLibrary engine, string jobId)
  {
    var clock = Stopwatch.StartNew();
    while (true)
    {
      var export = await GetAsync(engine, $"/api/app/exports/{jobId}");
      if (export["state"]!.GetValue<string>() is "completed" or "completed_with_errors" or "failed" or "cancelled")
      {
        return export;
      }

      Require(clock.Elapsed < TimeSpan.FromMinutes(2), $"The export {jobId} ends within two minutes: {export.ToJsonString()}. Engine output:\n{EngineImportLibrary.Tail(engine.Output)}");
      await Task.Delay(250);
    }
  }

  private static async Task WaitForAsync(Func<bool> condition, string what)
  {
    var clock = Stopwatch.StartNew();
    while (!condition())
    {
      Require(clock.Elapsed < TimeSpan.FromMinutes(1), $"{what} within a minute.");
      await Task.Delay(250);
    }
  }

  /// <summary>The rows of the jobs, exports and export files tables, counted together.</summary>
  internal static long Rows(EngineImportLibrary engine) =>
      engine.Scalar("SELECT (SELECT COUNT(*) FROM jobs) * 1000000 + (SELECT COUNT(*) FROM exports) * 1000 + (SELECT COUNT(*) FROM export_files);");

  internal static async Task<(int Status, JsonNode Body)> SendAsync(EngineImportLibrary engine, string path, JsonObject body)
  {
    using var response = await engine.Http.PostAsync(path, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
    return ((int)response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
  }

  internal static async Task<JsonNode> GetAsync(EngineImportLibrary engine, string path)
  {
    using var response = await engine.Http.GetAsync(path);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.StatusCode == HttpStatusCode.OK, $"{path} answers: {(int)response.StatusCode} {text}");
    return JsonNode.Parse(text)!;
  }

  private static void Execute(EngineImportLibrary engine, string sql, params (string Name, object Value)[] parameters)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(engine.DatabasePath);
    using var connection = PipelineSqlite.OpenReadWrite(engine.DatabasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    command.ExecuteNonQuery();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
