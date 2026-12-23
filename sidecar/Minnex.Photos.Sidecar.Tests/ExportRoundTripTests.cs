using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// Every value an export writes reads back: a library exports twenty-four photos with values of the files and of the
/// user, each file with its XMP sidecar beside it; a second library imports the exported files after the JPEG files
/// were stripped of every tag, and the merged metadata of each photo is the same in both, for every group of tags the
/// export writes. A photo written once for two albums is put in both, inside their album folders, by a third library
/// that imports that export, and the same folder imported again changes no album.
/// </summary>
internal static class ExportRoundTripTests
{
  /// <summary>One group of values the export writes, and how to read it from a record.</summary>
  private sealed record ExportedValue(string Group, Func<ExportItemMetadata, object?> Of, Func<object?, object?, bool> Same);

  private static readonly ExportedValue[] Values =
  [
    new("title", item => item.Title, Equal),
    new("description", item => item.Description, Equal),
    new("keywords", item => string.Join("|", item.Keywords.Concat(item.AiKeywords).Select(ImageReadingVocabularies.LabelKey).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)), Equal),
    new("date", item => $"{item.CapturedAtLocal}|{item.OffsetMinutes}|{item.Precision}|{item.Subsecond}", Equal),
    new("position", item => item.Position is { } position ? (position.Latitude, position.Longitude) : null,
        (a, b) => a is null && b is null || a is ValueTuple<double, double> x && b is ValueTuple<double, double> y && Math.Abs(x.Item1 - y.Item1) < 1e-7 && Math.Abs(x.Item2 - y.Item2) < 1e-7),
    new("altitude", item => item.Position?.Altitude, (a, b) => a is null && b is null || a is double x && b is double y && Math.Abs(x - y) < 0.01),
    new("place", item => item.Place, Equal),
    new("camera", item => $"{item.CameraMake}|{item.CameraModel}", Equal),
    new("lens", item => item.LensModel, Equal),
    new("aperture", item => item.Aperture, Relative),
    new("exposure_time", item => item.ExposureTime, Relative),
    new("iso", item => item.Iso, Equal),
    new("focal_length", item => item.FocalLength, Relative),
    new("flash", item => item.FlashFired, Equal),
    new("people", _ => PeopleGroup, Equal),
  ];

  /// <summary>The group of the sidecar that holds no value of a record: the albums, read back as albums.</summary>
  private const string AlbumsGroup = "albums";

  /// <summary>The group of face/pet regions and boxless person/pet names, verified separately per file and photo.</summary>
  private const string PeopleGroup = "people";

  public static async Task RunAsync(string repoRoot)
  {
    foreach (var corpus in new[] { "import-10k", "extended-formats", "video" })
    {
      TestResources.RequireCorpus(repoRoot, corpus);
    }

    Require(Values.Any(value => value.Group == PeopleGroup), "The comparison table must include a row for the people group.");
    var missing = ExportMetadataTags.TagGroups.Values.Distinct().Where(group => Values.All(value => value.Group != group)).ToArray();
    Require(missing.Length == 0, $"Every group of tags the export writes has a row of the round trip: {string.Join(",", missing)}.");
    var notInSidecar = ExportMetadataTags.TagGroups.Values.Distinct().Where(group => !ExportMetadataTags.SidecarTagGroups.Values.Contains(group)).ToArray();
    Require(notInSidecar.Length == 0, $"Every group of tags the export writes into a file is in its sidecar: {string.Join(",", notInSidecar)}.");
    var sidecarMissing = ExportMetadataTags.SidecarTagGroups.Values.Distinct().Where(group => group != AlbumsGroup && Values.All(value => value.Group != group)).ToArray();
    Require(sidecarMissing.Length == 0, $"Every group of the sidecar has a row of the round trip: {string.Join(",", sidecarMissing)}.");
    await GoalFolder.UseAsync("export-round-a", rootA =>
        GoalFolder.UseAsync("export-round-b", rootB =>
            GoalFolder.UseAsync("export-round-c", rootC =>
                GoalFolder.UseAsync("export-round-d", rootD =>
                    GoalFolder.UseAsync("export-round-albums", rootAlbums =>
                        RoundTripAsync(repoRoot, rootA, rootB, rootC, rootD, rootAlbums))))));
  }

  private static async Task<bool> RoundTripAsync(string repoRoot, string rootA, string rootB, string rootC, string rootD, string rootAlbums)
  {
    await using var source = await SourceLibrary.PlantAsync(repoRoot, rootA, extras: true, beforeImport: PlantPeopleMetadataBeforeImport);
    var exported = Path.Combine(EngineImportLibrary.PhotosOf(rootB), "Exported");
    var photos = source.All.ToArray();
    Require(photos.Length == 24, $"Library A holds the twenty-four photos: {photos.Length}.");
    var plantedSnapshot = PlantRoundTripPlaces(source);
    await PlantRoundTripPeopleAndAiAsync(source);
    await ExportAsync(source.Engine, new JsonObject { ["photos"] = new JsonArray(photos.Select(id => (JsonNode?)id).ToArray()), ["folder"] = exported, ["layout"] = "source_folders", ["aiValues"] = true, ["allRegions"] = true });
    Require(ReadPlantedPlacesSnapshot(source) == plantedSnapshot,
        $"Library A's planted place rows must not change during export: expected {plantedSnapshot}, got {ReadPlantedPlacesSnapshot(source)}.");

    var files = Directory.EnumerateFiles(exported, "*", SearchOption.AllDirectories).ToArray();
    var media = files.Where(file => !file.EndsWith(".xmp", StringComparison.Ordinal)).ToArray();
    Require(media.Length == 24 && files.Length == 48 && media.All(file => files.Contains(file + ".xmp")),
        $"Twenty-four files are exported, each with its <name>.xmp beside it: {string.Join(", ", files.Select(Path.GetFileName))}.");

    // Default export (embedMetadataInFiles false): every media file is byte-identical to its library source file,
    // and user edits live in the sidecars only (not embedded into the JPEG bytes).
    foreach (var id in photos)
    {
      var exportedFile = FileOf(source, media, id);
      var sourceRel = source.Engine.Text("SELECT c.relative_path FROM minnex_items AS m JOIN file_copies AS c ON c.id = m.canonical_file_copy_id WHERE m.id = $id;", ("$id", id))!;
      var sourceFile = Path.Combine(source.Folder, sourceRel.Replace('/', Path.DirectorySeparatorChar));
      Require(ExportTestSupport.Sha256(exportedFile) == ExportTestSupport.Sha256(sourceFile),
          $"By default (embedMetadataInFiles false), {Path.GetFileName(exportedFile)} is SHA-256 byte-identical to its library source.");
    }

    var launcher = new DefaultExternalProcessLauncher();
    using var reader = new ExiftoolStayOpenAdapter(launcher, new MetadataToolLocator(launcher), MetadataExtractionToolOptions.CreateDefault());
    SidecarsOfRawAndAviHoldTheUsersValues(source, reader, media);
    WriteSidecarMakesTheSidecarOfARawAndAnAvi(source, reader);
    Require(ExportMetadataTests.Same(ExportMetadataTests.Read(reader, FileOf(source, media, source.Photos[0]))["XMP-dc:Title"], "File title"),
        "By default, photo 1 keeps its original in-file title while its sidecar carries the user's title.");
    Require(ExportMetadataTests.Same(ExportMetadataTests.Read(reader, FileOf(source, media, source.Photos[0]) + ".xmp")["XMP-dc:Title"], "Owner title"),
        "By default, the sidecar of photo 1 holds the user's title.");
    foreach (var index in new[] { 8, 9 })
    {
      var exportedPhoto = FileOf(source, media, source.Photos[index]);
      var filePlaceKeys = ExportMetadataTests.Read(reader, exportedPhoto).Keys.Where(ExportMetadataTests.IsPlaceReadbackKey).ToArray();
      var sidecarPlaceKeys = ExportMetadataTests.Read(reader, exportedPhoto + ".xmp").Keys.Where(ExportMetadataTests.IsPlaceReadbackKey).ToArray();
      Require(filePlaceKeys.Length == 0 && sidecarPlaceKeys.Length == 0,
          $"Photo {index + 1} (unnamed area or rough place) must hold no place key in file or sidecar: file={string.Join(",", filePlaceKeys)} sidecar={string.Join(",", sidecarPlaceKeys)}.");
    }

    // Opt-in export (embedMetadataInFiles true): writable non-RAW files receive embedded tags and preserve timestamps,
    // while RAW and unwritable files stay byte-identical with sidecars.
    var embedded = Path.Combine(EngineImportLibrary.PhotosOf(rootB), "ExportedEmbedded");
    await ExportAsync(source.Engine, new JsonObject { ["photos"] = new JsonArray(photos.Select(id => (JsonNode?)id).ToArray()), ["folder"] = embedded, ["layout"] = "source_folders", ["embedMetadataInFiles"] = true, ["aiValues"] = true, ["allRegions"] = true });
    var embeddedMedia = ExportTestSupport.MediaFiles(embedded, "*", SearchOption.AllDirectories).ToArray();
    ExportedFilesHoldTheUsersValues(source, reader, embeddedMedia);
    var embeddedPhoto11 = ExportMetadataTests.Read(reader, FileOf(source, embeddedMedia, source.Photos[10]));
    Require(ExportMetadataTests.Same(embeddedPhoto11["XMP-mwg-rs:RegionName"], "Kari Nordmann"),
        "With embedMetadataInFiles true, photo 11 embeds Kari Nordmann's region inside the JPEG.");
    var embeddedPhoto15 = ExportMetadataTests.Read(reader, FileOf(source, embeddedMedia, source.Photos[14]));
    Require(embeddedPhoto15.TryGetValue("XMP-dc:Subject", out var embeddedSubject15) && embeddedSubject15.GetRawText().Contains("Beach", StringComparison.Ordinal),
        "With embedMetadataInFiles true and aiValues true, photo 15 embeds its AI keyword inside the JPEG.");
    foreach (var index in new[] { 8, 9 })
    {
      var embeddedPhoto = FileOf(source, embeddedMedia, source.Photos[index]);
      var filePlaceKeys = ExportMetadataTests.Read(reader, embeddedPhoto).Keys.Where(ExportMetadataTests.IsPlaceReadbackKey).ToArray();
      var sidecarPlaceKeys = ExportMetadataTests.Read(reader, embeddedPhoto + ".xmp").Keys.Where(ExportMetadataTests.IsPlaceReadbackKey).ToArray();
      Require(filePlaceKeys.Length == 0 && sidecarPlaceKeys.Length == 0,
          $"With embedMetadataInFiles true, photo {index + 1} must hold no place key in file or sidecar: file={string.Join(",", filePlaceKeys)} sidecar={string.Join(",", sidecarPlaceKeys)}.");
    }
    foreach (var id in new[] { source.Extras[2], source.Extras[3] })
    {
      var exportedFile = FileOf(source, embeddedMedia, id);
      var sourceRel = source.Engine.Text("SELECT c.relative_path FROM minnex_items AS m JOIN file_copies AS c ON c.id = m.canonical_file_copy_id WHERE m.id = $id;", ("$id", id))!;
      var sourceFile = Path.Combine(source.Folder, sourceRel.Replace('/', Path.DirectorySeparatorChar));
      Require(ExportTestSupport.Sha256(exportedFile) == ExportTestSupport.Sha256(sourceFile),
          $"With embedMetadataInFiles true, {Path.GetFileName(exportedFile)} remains byte-identical to source.");
    }

    var firstSourceRel = source.Engine.Text("SELECT c.relative_path FROM minnex_items AS m JOIN file_copies AS c ON c.id = m.canonical_file_copy_id WHERE m.id = $id;", ("$id", source.Photos[0]))!;
    Require(File.GetLastWriteTimeUtc(FileOf(source, embeddedMedia, source.Photos[0])) == File.GetLastWriteTimeUtc(Path.Combine(source.Folder, firstSourceRel.Replace('/', Path.DirectorySeparatorChar))),
        "With embedMetadataInFiles true, embedded JPEG preserves its source modification timestamp.");
    TestFileSystem.DeleteDirectoryWithRetry(embedded);

    // The JPEG files lose every tag: the values come back from their sidecars alone.
    var jpegs = media.Where(file => file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)).ToArray();
    Require(jpegs.Length == 20, $"The twenty photos are exported as JPEG files: {jpegs.Length}.");
    ExportTestSupport.Exiftool(new[] { "-all=", "-overwrite_original", "-q", "-q" }.Concat(jpegs).ToArray());
    var left = ExportMetadataTests.Read(reader, jpegs[0]).Keys.Where(key => key.StartsWith("XMP-", StringComparison.Ordinal) || key.StartsWith("EXIF:", StringComparison.Ordinal) || key.StartsWith("GPS:", StringComparison.Ordinal) || key.StartsWith("ExifIFD:", StringComparison.Ordinal)).ToArray();
    Require(left.Length == 0, $"A stripped JPEG holds no metadata: {string.Join(",", left)}.");

    await using var imported = await ImportWithoutModelsTests.StartWithoutModelsAsync(rootB);
    await imported.WatchAsync(await imported.ImportAsync(exported), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    await WaitForPeopleSettledAsync(imported, expectedPersons: ["Kari Nordmann", "Ola Nordmann"], expectedPets: ["Nora"], expectedPetPhotos: 2);
    var vocabularies = new ImageReadingVocabularies(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => null);
    var a = Records(source.Engine, vocabularies);
    var b = Records(imported, vocabularies);
    Require(a.Count == 24 && b.Count == 24 && a.Keys.Order(StringComparer.Ordinal).SequenceEqual(b.Keys.Order(StringComparer.Ordinal)),
        $"Both libraries hold the twenty-four photos under the same names: {string.Join(",", a.Keys)} against {string.Join(",", b.Keys)}.");

    var differences = new List<string>();
    foreach (var (name, before) in a)
    {
      var after = b[name];
      foreach (var value in Values)
      {
        if (!value.Same(value.Of(before), value.Of(after)))
        {
          differences.Add($"{name} {value.Group}: {value.Of(before)} became {value.Of(after)}");
        }
      }

      var outside = new[] { false, true }.SelectMany(video => ExportMetadataTags.ForFile(before, video).Set.Select(tag => tag.Key).Concat(ExportMetadataTags.ForFile(before, video).Remove))
          .Where(tag => !ExportMetadataTags.TagGroups.ContainsKey(tag)).Distinct().ToArray();
      Require(outside.Length == 0, $"The tags of {name} all have a group: {string.Join(",", outside)}.");
    }

    Require(differences.Count == 0, $"Every value reads back the same:\n{string.Join("\n", differences)}");
    var first = NameOf(source.Engine, source.Photos[0]);
    var firstInB = imported.Text("SELECT id FROM minnex_items WHERE file_name = $name AND state = 'active';", ("$name", first))!;
    foreach (var field in new[] { "title", "captured_at", "latitude" })
    {
      var category = imported.Text($"SELECT json_extract(p.doc, '$.fields.{field}.category') FROM minnex_items AS m JOIN file_copy_provenance AS p ON p.revision_id = m.shown_revision_id WHERE m.id = $id;", ("$id", firstInB));
      Require(category == "xmp_sidecar", $"Photo 1 of library B takes its {field} from its sidecar: {category}.");
    }

    var raw = b[NameOf(source.Engine, source.Extras[2])];
    var avi = b[NameOf(source.Engine, source.Extras[3])];
    Require(raw.Title == "RAW title" && avi.Title == "AVI title" && avi.Description == "AVI caption",
        $"The title on the RAW file and the title and caption on the AVI read back from their sidecars: {raw.Title}, {avi.Title}, {avi.Description}.");
    foreach (var index in new[] { 6, 7 })
    {
      var photoName = NameOf(source.Engine, source.Photos[index]);
      var idInB = imported.Text("SELECT id FROM minnex_items WHERE file_name = $name AND state = 'active';", ("$name", photoName))!;
      var rowInA = PlaceRowOf(source.Engine, source.Photos[index]);
      var rowInB = PlaceRowOf(imported, idInB);
      var sourcesInB = imported.Text("SELECT name_sources FROM item_places WHERE minnex_item_id = $id;", ("$id", idInB)) ?? string.Empty;
      Require(rowInB == rowInA && sourcesInB.Contains("\"file\"", StringComparison.Ordinal),
          $"Photo {index + 1} place columns in B must match A with name_sources holding 'file': A={rowInA} B={rowInB} sources={sourcesInB}.");
    }

    Console.WriteLine($"  Export round trip: 24 photos exported with 24 sidecars, the JPEG files stripped, and imported again; {Values.Length} groups of values the same in both libraries.");

    // Export library A with aiValues false and allRegions false -> library C.
    var exportedOff = Path.Combine(EngineImportLibrary.PhotosOf(rootC), "ExportedOff");
    await ExportAsync(source.Engine, new JsonObject { ["photos"] = new JsonArray(photos.Select(id => (JsonNode?)id).ToArray()), ["folder"] = exportedOff, ["layout"] = "source_folders", ["aiValues"] = false, ["allRegions"] = false });
    var jpegsOff = ExportTestSupport.MediaFiles(exportedOff, "*", SearchOption.AllDirectories).Where(file => file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)).ToArray();
    ExportTestSupport.Exiftool(new[] { "-all=", "-overwrite_original", "-q", "-q" }.Concat(jpegsOff).ToArray());
    await using var importedOff = await ImportWithoutModelsTests.StartWithoutModelsAsync(rootC);
    await importedOff.WatchAsync(await importedOff.ImportAsync(exportedOff), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    await WaitForPeopleSettledAsync(importedOff, expectedPersons: ["Kari Nordmann", "Ola Nordmann"], expectedPets: ["Nora"], expectedPetPhotos: 2);

    // Export library B with allRegions true -> library D (re-export keeps unnamed regions).
    var bAllIds = JsonNode.Parse(imported.Text("SELECT json_group_array(id) FROM minnex_items WHERE state = 'active';")!)!.AsArray();
    var exportedD = Path.Combine(EngineImportLibrary.PhotosOf(rootD), "ExportedFromB");
    await ExportAsync(imported, new JsonObject { ["photos"] = bAllIds, ["folder"] = exportedD, ["layout"] = "source_folders", ["aiValues"] = true, ["allRegions"] = true });
    var jpegsD = ExportTestSupport.MediaFiles(exportedD, "*", SearchOption.AllDirectories).Where(file => file.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)).ToArray();
    ExportTestSupport.Exiftool(new[] { "-all=", "-overwrite_original", "-q", "-q" }.Concat(jpegsD).ToArray());
    await using var importedD = await ImportWithoutModelsTests.StartWithoutModelsAsync(rootD);
    await importedD.WatchAsync(await importedD.ImportAsync(exportedD), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    await WaitForPeopleSettledAsync(importedD, expectedPersons: ["Kari Nordmann", "Ola Nordmann"], expectedPets: ["Nora"], expectedPetPhotos: 2);

    VerifyPeopleAndAiRoundTrip(source, imported, importedOff, importedD, b, Records(importedOff, vocabularies));

    await AlbumsReadBackFromTheSidecarsAsync(source, rootAlbums);
    return true;
  }

  /// <summary>
  /// Library A has the album folder Travel with the fixed album Rome (photos 1 and 2) and the fixed album Paris at the top
  /// level (photos 2 and 3). Exported once for both albums, library C that imports the folder has photo 2 in Rome inside
  /// Travel and in Paris, photo 1 in Rome and photo 3 in Paris; the folder imported again adds nothing and puts no photo
  /// back that the person took out.
  /// </summary>
  private static async Task AlbumsReadBackFromTheSidecarsAsync(SourceLibrary source, string rootC)
  {
    var engine = source.Engine;
    var travel = (await IntentAsync(engine, "albumFolders.create", [], new JsonObject { ["name"] = "Travel" }))["created"]!["folderId"]!.GetValue<string>();
    var rome = (await IntentAsync(engine, "albums.create", [], new JsonObject { ["name"] = "Rome", ["kind"] = "fixed", ["folderId"] = travel, ["minnexItemIds"] = new JsonArray(source.Photos[0], source.Photos[1]) }))["created"]!["albumId"]!.GetValue<string>();
    var paris = (await IntentAsync(engine, "albums.create", [], new JsonObject { ["name"] = "Paris", ["kind"] = "fixed", ["minnexItemIds"] = new JsonArray(source.Photos[1], source.Photos[2]) }))["created"]!["albumId"]!.GetValue<string>();

    var exported = Path.Combine(EngineImportLibrary.PhotosOf(rootC), "Albums");
    await ExportAsync(engine, new JsonObject { ["albums"] = new JsonArray(rome, paris), ["folder"] = exported, ["layout"] = "albums", ["albumCopies"] = "once" });
    var second = Path.Combine(exported, "Travel", "Rome", NameOf(engine, source.Photos[1]) + ".jpg");
    Require(File.Exists(second) && File.Exists(second + ".xmp") && !File.Exists(Path.Combine(exported, "Paris", Path.GetFileName(second))),
        $"Photo 2 is written once, in Rome, with its sidecar: {string.Join(", ", Directory.EnumerateFiles(exported, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(exported, file)))}.");

    await using var imported = await ImportWithoutModelsTests.StartWithoutModelsAsync(rootC);
    await imported.WatchAsync(await imported.ImportAsync(exported), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    Require(
        imported.Scalar("SELECT COUNT(*) FROM albums;") == 0
            && imported.Scalar("SELECT COUNT(*) FROM album_folders;") == 0
            && imported.Scalar("SELECT COUNT(*) FROM file_evidence WHERE json(doc) LIKE '%CollectionURI%';") >= 3,
        "Importing exported XMP sidecars with default albums.importFromSources = false persists file_evidence while creating zero automatic albums.");
    await IntentAsync(imported, "settings.set", [], new JsonObject { ["key"] = IntentSettings.ImportAlbums, ["value"] = true });
    string Membership() => imported.Text(
        """
        SELECT group_concat(entry, ';') FROM (
            SELECT a.name || '@' || COALESCE((SELECT f.name || '>' || COALESCE((SELECT p.name FROM album_folders AS p WHERE p.id = f.parent_id), '') FROM album_folders AS f WHERE f.id = a.folder_id), '')
                   || '=' || COALESCE((SELECT group_concat(name, ',') FROM (SELECT m.file_name AS name FROM album_items AS i JOIN minnex_items AS m ON m.id = i.minnex_item_id WHERE i.album_id = a.id ORDER BY m.file_name)), '') AS entry
            FROM albums AS a WHERE a.state = 'active' AND a.kind = 'fixed' ORDER BY a.name);
        """) ?? string.Empty;
    var names = source.Photos.Take(3).Select(id => NameOf(engine, id)).ToArray();
    var expected = $"Paris@={string.Join(',', new[] { names[1], names[2] }.Order(StringComparer.Ordinal))};Rome@Travel>={string.Join(',', new[] { names[0], names[1] }.Order(StringComparer.Ordinal))}";
    Require(Membership() == expected && imported.Scalar("SELECT COUNT(*) FROM album_folders WHERE state = 'active';") == 1,
        $"Library C has Rome inside Travel with photos 1 and 2, and Paris at the top level with photos 2 and 3: {Membership()} against {expected}.");

    var romeInC = imported.Text("SELECT id FROM albums WHERE name = 'Rome';")!;
    var firstInC = imported.Text("SELECT id FROM minnex_items WHERE file_name = $name AND state = 'active';", ("$name", names[0]))!;
    await IntentAsync(imported, "albums.removeItems", [romeInC], new JsonObject { ["minnexItemIds"] = new JsonArray(firstInC) });
    var before = (Membership(), imported.Scalar("SELECT COUNT(*) FROM albums;"), imported.Scalar("SELECT COUNT(*) FROM album_folders;"), imported.Scalar("SELECT COUNT(*) FROM album_items;"));
    await imported.WatchAsync(await imported.ImportAsync(exported), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var after = (Membership(), imported.Scalar("SELECT COUNT(*) FROM albums;"), imported.Scalar("SELECT COUNT(*) FROM album_folders;"), imported.Scalar("SELECT COUNT(*) FROM album_items;"));
    Require(after == before, $"The folder imported again adds no album, folder or member and puts photo 1 not back in Rome: {before} then {after}.");
    Console.WriteLine($"  Export albums round trip: {expected}; the folder imported again changes nothing.");
  }

  /// <summary>The sidecars the job wrote beside the RAW file and the AVI hold the title, keyword and caption the user wrote.</summary>
  private static void SidecarsOfRawAndAviHoldTheUsersValues(SourceLibrary source, ExiftoolStayOpenAdapter reader, IReadOnlyList<string> media)
  {
    var raw = ExportMetadataTests.Read(reader, FileOf(source, media, source.Extras[2]) + ".xmp");
    var avi = ExportMetadataTests.Read(reader, FileOf(source, media, source.Extras[3]) + ".xmp");
    Require(ExportMetadataTests.Same(raw["XMP-dc:Title"], "RAW title") && raw["XMP-dc:Subject"].GetRawText().Contains("Fjell", StringComparison.Ordinal) && raw.ContainsKey("XMP-tiff:Make"),
        $"The sidecar of the RAW file holds its title, its keyword and its camera: {string.Join(", ", raw.Where(entry => entry.Key.StartsWith("XMP-", StringComparison.Ordinal)).Select(entry => $"{entry.Key}={entry.Value.GetRawText()}"))}.");
    Require(ExportMetadataTests.Same(avi["XMP-dc:Title"], "AVI title") && ExportMetadataTests.Same(avi["XMP-dc:Description"], "AVI caption"),
        $"The sidecar of the AVI holds its title and caption: {avi["XMP-dc:Title"].GetRawText()}.");
  }

  /// <summary>
  /// The sidecar writer of the export makes the sidecar of the RAW file and of the AVI at a staged path, with the title of
  /// the record, and leaves nothing in the temporary folder.
  /// </summary>
  private static void WriteSidecarMakesTheSidecarOfARawAndAnAvi(SourceLibrary source, ExiftoolStayOpenAdapter reader)
  {
    var launcher = new DefaultExternalProcessLauncher();
    using var tool = new ExiftoolWriteAdapter(launcher, new MetadataToolLocator(launcher), MetadataExtractionToolOptions.CreateDefault());
    var writer = new ExportMetadataWriter(source.Engine.DatabasePath, tool, MediaFormatCatalog.CreateDefault(), () => new LibraryPlaceSources());
    var folder = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-sidecar-writer", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
      foreach (var (id, extension, title) in new[] { (source.Extras[2], ".ARW", "RAW title"), (source.Extras[3], ".avi", "AVI title") })
      {
        var name = NameOf(source.Engine, id) + extension;
        var staged = Path.Combine(folder, $"{name}.xmp.{Guid.NewGuid():N}.staged");
        var message = writer.WriteSidecar(staged, new ExportFileRow("export_test", 0, 0, id, ExportPlanner.VisualRole, "file_copy_test", string.Empty, name, 0), default, CancellationToken.None);
        Require(message is null && File.Exists(staged), $"The sidecar of {name} is made at its staged path: {message}.");
        var xmp = Path.Combine(folder, name + ".xmp");
        File.Move(staged, xmp);
        Require(ExportMetadataTests.Same(ExportMetadataTests.Read(reader, xmp)["XMP-dc:Title"], title), $"The sidecar of {name} holds the title of the record.");
      }

      var leftOver = Directory.EnumerateFiles(Path.GetTempPath(), "minnex-export-sidecar-*").ToArray();
      Require(leftOver.Length == 0, $"No file named minnex-export-sidecar-* stays in the temporary folder: {string.Join(", ", leftOver)}.");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(folder);
    }
  }

  /// <summary>The records of the active minnex items of a library, by the file name of the photo.</summary>
  private static Dictionary<string, ExportItemMetadata> Records(EngineImportLibrary engine, ImageReadingVocabularies? vocabularies = null)
  {
    var names = JsonNode.Parse(engine.Text("SELECT json_group_object(id, file_name) FROM minnex_items WHERE state = 'active';")!)!.AsObject();
    using var connection = PipelineSqlite.OpenRead(engine.DatabasePath);
    var records = ExportMetadataReader.Read(connection, names.Select(entry => entry.Key).ToArray(), new LibraryPlaceSources(), vocabularies);
    return records.ToDictionary(entry => names[entry.Key]!.GetValue<string>().Normalize(NormalizationForm.FormC), entry => entry.Value, StringComparer.Ordinal);
  }

  /// <summary>
  /// Plants XMP regions and boxless names on files 11, 12, 13, and 17 before library A imports them:
  /// 11 = Kari Nordmann (Face), 12 = Nora (Pet), 13 = Ola Nordmann (PersonInImage), 17 = unnamed Face + unnamed Pet.
  /// </summary>
  private static void PlantPeopleMetadataBeforeImport(string folder, string[] names)
  {
    ExportTestSupport.Exiftool(
        "-overwrite_original", "-q", "-q", "-struct",
        "-XMP-mwg-rs:RegionInfo={RegionList=[{Name=Kari Nordmann,Type=Face,Area={X=0.35,Y=0.40,W=0.16,H=0.22,Unit=normalized}}]}",
        Path.Combine(folder, names[10]));
    ExportTestSupport.Exiftool(
        "-overwrite_original", "-q", "-q", "-struct",
        "-XMP-mwg-rs:RegionInfo={RegionList=[{Name=Nora,Type=Pet,Area={X=0.55,Y=0.50,W=0.20,H=0.24,Unit=normalized}}]}",
        Path.Combine(folder, names[11]));
    ExportTestSupport.Exiftool(
        "-overwrite_original", "-q", "-q",
        "-XMP-iptcExt:PersonInImage=Ola Nordmann",
        Path.Combine(folder, names[12]));
    ExportTestSupport.Exiftool(
        "-overwrite_original", "-q", "-q", "-struct",
        "-XMP-mwg-rs:RegionInfo={RegionList=[{Type=Face,Area={X=0.25,Y=0.30,W=0.14,H=0.18,Unit=normalized}},{Type=Pet,Area={X=0.70,Y=0.65,W=0.18,H=0.20,Unit=normalized}}]}",
        Path.Combine(folder, names[16]));
  }

  private static async Task PlantRoundTripPeopleAndAiAsync(SourceLibrary source)
  {
    var engine = source.Engine;
    await WaitForPeopleSettledAsync(engine, expectedPersons: ["Kari Nordmann", "Ola Nordmann"], expectedPets: ["Nora"], expectedPetPhotos: 1);

    var noraId = engine.Text("SELECT id FROM persons WHERE name = 'Nora' AND kind = 'pet' AND state = 'active';")
        ?? throw new InvalidOperationException("Pet Nora was not created on import.");
    await IntentAsync(engine, "pets.addPhotos", [source.Photos[13]], new JsonObject { ["petId"] = noraId });

    var rexCreated = await IntentAsync(engine, "pets.create", [], new JsonObject { ["name"] = "Rex", ["species"] = "dog" });
    var rexId = rexCreated["created"]!["personId"]!.GetValue<string>();
    await IntentAsync(engine, "pets.addPhotos", [source.Photos[15]], new JsonObject { ["petId"] = rexId });
    await WaitForPeopleSettledAsync(engine, expectedPersons: ["Kari Nordmann", "Ola Nordmann"], expectedPets: ["Nora", "Rex"], expectedPetPhotos: 3);

    // Photo 15: curated AI keyword "beach". Photo 18: unowned current person face + unowned current animal face.
    var p15 = source.Photos[14];
    var p18 = source.Photos[17];
    var rev15 = engine.Text("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", p15))!;
    var rev18 = engine.Text("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", p18))!;
    var vocab = new ImageReadingVocabularies(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => null);
    var reading = new ImageReading(
        ModelCatalog.SiglipBaseId,
        vocab.Vocabulary.Id,
        vocab.Policy.Id,
        "stats_rt",
        null,
        [new KeywordReading("scenes", "beach", 0.9, 3.0)],
        new ContentTypeReading("photo", 0.95),
        [],
        0.5,
        200,
        null,
        new Dictionary<string, double>());

    using var connection = PipelineSqlite.OpenInteractiveWriter(engine.DatabasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    ImageReadingStore.UpsertReading(command, p15, rev15, reading, vocab, ReadImageStageExecutor.StageVersion, "2026-01-01T00:00:00Z");
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO faces (id, minnex_item_id, revision_id, detection_source, state, kind, species, box_x, box_y, box_w, box_h, px, score, detector_model, created_at, updated_at)
        VALUES ('face_rt_unowned_person', $p18, $rev18, 'auto', 'current', 'person', NULL, 0.30, 0.35, 0.12, 0.16, 120, 0.95, 'scrfd', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'),
               ('face_rt_unowned_animal', $p18, $rev18, 'auto', 'current', 'animal', 'dog', 0.68, 0.60, 0.22, 0.24, 140, 0.92, 'yolo', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        """;
    command.Parameters.AddWithValue("$p18", p18);
    command.Parameters.AddWithValue("$rev18", rev18);
    command.ExecuteNonQuery();
    transaction.Commit();
  }

  private static async Task WaitForPeopleSettledAsync(EngineImportLibrary engine, string[] expectedPersons, string[] expectedPets, int expectedPetPhotos)
  {
    var deadline = DateTime.UtcNow.AddSeconds(30);
    while (DateTime.UtcNow < deadline)
    {
      // Touching the faces endpoint wakes PeopleService if it has not finished its background sweep yet.
      using (var _ = await engine.Http.GetAsync("/api/app/people"))
      {
      }

      var personsOk = expectedPersons.All(name => engine.Scalar("SELECT COUNT(*) FROM persons WHERE name = $name AND kind IS NULL AND state = 'active';", ("$name", name)) == 1);
      var petsOk = expectedPets.All(name => engine.Scalar("SELECT COUNT(*) FROM persons WHERE name = $name AND kind = 'pet' AND state = 'active';", ("$name", name)) == 1);
      var memberCount = engine.Scalar("SELECT COUNT(*) FROM pet_photo_members;");
      var itemPeopleCount = engine.Scalar("SELECT COUNT(*) FROM item_people;");
      if (personsOk && petsOk && memberCount >= expectedPetPhotos && itemPeopleCount >= expectedPersons.Length)
      {
        return;
      }

      await Task.Delay(250);
    }

    var pers = engine.Text("SELECT COALESCE(group_concat(name || ':' || COALESCE(kind, 'person'), '|'), '') FROM persons WHERE state = 'active';");
    var ppm = engine.Scalar("SELECT COUNT(*) FROM pet_photo_members;");
    var ip = engine.Scalar("SELECT COUNT(*) FROM item_people;");
    throw new InvalidOperationException($"People learning did not settle within 30s: persons=[{pers}] pet_photo_members={ppm} item_people={ip}");
  }

  private static void VerifyPeopleAndAiRoundTrip(
      SourceLibrary source,
      EngineImportLibrary libraryB,
      EngineImportLibrary libraryC,
      EngineImportLibrary libraryD,
      Dictionary<string, ExportItemMetadata> recordsB,
      Dictionary<string, ExportItemMetadata> recordsC)
  {
    string PhotoName(int oneBased) => NameOf(source.Engine, source.Photos[oneBased - 1]);
    string ItemIn(EngineImportLibrary engine, int oneBased) =>
        engine.Text("SELECT id FROM minnex_items WHERE file_name = $name AND state = 'active';", ("$name", PhotoName(oneBased)))!;

    // Photos 11-14: persons and pets in B equal A (name, kind, faced).
    foreach (var number in new[] { 11, 12, 13, 14 })
    {
      var inA = PeoplePresenceOf(source.Engine, source.Photos[number - 1]);
      var inB = PeoplePresenceOf(libraryB, ItemIn(libraryB, number));
      Require(inB == inA && inA.Length > 0, $"Photo {number}: persons and pets of B equal A. A=[{inA}] B=[{inB}]");
    }

    // Boxes of files 11 and 12 in B's file_person_names equal A's within 1e-6.
    foreach (var number in new[] { 11, 12 })
    {
      var boxesA = StoredRegionsOf(source.Engine, source.Photos[number - 1], namedOnly: true);
      var boxesB = StoredRegionsOf(libraryB, ItemIn(libraryB, number), namedOnly: true);
      Require(SameRegions(boxesA, boxesB), $"Photo {number}: named boxes in B match A within 1e-6. A=[{DescribeRegions(boxesA)}] B=[{DescribeRegions(boxesB)}]");
    }

    // Photo 16: B has no person and no pet named Rex (Rex had no Pet region in the export).
    Require(libraryB.Scalar("SELECT COUNT(*) FROM persons WHERE lower(name) = 'rex' AND state = 'active';") == 0,
        "Library B has no person and no pet named Rex.");

    // Photo 15: B's keywords hold beach; C's do not.
    var name15 = PhotoName(15);
    Require(recordsB[name15].Keywords.Any(k => ImageReadingVocabularies.LabelKey(k) == "beach"),
        $"Photo 15 in B holds curated AI keyword beach: {string.Join(",", recordsB[name15].Keywords)}");
    Require(!recordsC[name15].Keywords.Any(k => ImageReadingVocabularies.LabelKey(k) == "beach"),
        $"Photo 15 in C (aiValues false) does not hold beach: {string.Join(",", recordsC[name15].Keywords)}");

    // Photos 17 and 18: unnamed regions in B match A within 1e-6 with no item_people row; C holds none; D matches B.
    var expected17 = StoredRegionsOf(source.Engine, source.Photos[16], namedOnly: false);
    var expected18 = new (string? Name, bool IsPet, FaceBox Box)[]
    {
      (null, false, new FaceBox(0.30, 0.35, 0.12, 0.16)),
      (null, true, new FaceBox(0.68, 0.60, 0.22, 0.24)),
    };
    foreach (var (number, expected) in new[] { (17, expected17), (18, expected18) })
    {
      var idB = ItemIn(libraryB, number);
      var idC = ItemIn(libraryC, number);
      var idD = ItemIn(libraryD, number);
      var unnamedB = StoredRegionsOf(libraryB, idB, namedOnly: false);
      var unnamedC = StoredRegionsOf(libraryC, idC, namedOnly: false);
      var unnamedD = StoredRegionsOf(libraryD, idD, namedOnly: false);
      Require(SameRegions(expected, unnamedB), $"Photo {number}: B holds unnamed regions matching A. Expected=[{DescribeRegions(expected)}] B=[{DescribeRegions(unnamedB)}]");
      Require(libraryB.Scalar("SELECT COUNT(*) FROM item_people WHERE minnex_item_id = $id;", ("$id", idB)) == 0,
          $"Photo {number}: B holds no item_people row for unnamed regions.");
      Require(unnamedC.Length == 0, $"Photo {number}: C (allRegions false) holds no unnamed regions: {DescribeRegions(unnamedC)}");
      Require(SameRegions(unnamedB, unnamedD), $"Photo {number}: D (re-exported from B with allRegions true) equals B. B=[{DescribeRegions(unnamedB)}] D=[{DescribeRegions(unnamedD)}]");
    }

    Console.WriteLine("  Export people/pets/AI round trip: persons, pets, boxes, unnamed regions (A->B->D, omitted in C), Rex omitted, and AI keywords (beach in B, absent in C) verified.");
  }

  private static string PeoplePresenceOf(EngineImportLibrary engine, string minnexItemId)
  {
    using var connection = PipelineSqlite.OpenRead(engine.DatabasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT p.name, COALESCE(p.kind, 'person'), MAX(COALESCE(ip.faced, 0))
        FROM (
          SELECT person_id, faced FROM item_people WHERE minnex_item_id = $id
          UNION ALL
          SELECT pet_id AS person_id, 0 AS faced FROM pet_photo_members WHERE minnex_item_id = $id
        ) AS m
        JOIN persons AS p ON p.id = m.person_id AND COALESCE(p.state, 'active') = 'active' AND p.merged_into_person_id IS NULL
        LEFT JOIN item_people AS ip ON ip.minnex_item_id = $id AND ip.person_id = p.id
        GROUP BY p.id, p.name, p.kind
        ORDER BY p.name, COALESCE(p.kind, 'person');
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    var rows = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add($"{reader.GetString(0)}|{reader.GetString(1)}|{reader.GetInt64(2)}");
    }

    return string.Join(";", rows);
  }

  private static (string? Name, bool IsPet, FaceBox Box)[] StoredRegionsOf(EngineImportLibrary engine, string minnexItemId, bool namedOnly)
  {
    using var connection = PipelineSqlite.OpenRead(engine.DatabasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT n.name, n.source, n.box_x, n.box_y, n.box_w, n.box_h
        FROM minnex_items AS m
        JOIN file_person_names AS n ON n.revision_id = m.shown_revision_id
        WHERE m.id = $id AND {(namedOnly ? "n.name IS NOT NULL" : "n.name IS NULL")} AND n.box_w IS NOT NULL AND n.box_h IS NOT NULL
        ORDER BY n.seq;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    var rows = new List<(string? Name, bool IsPet, FaceBox Box)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add((
          reader.IsDBNull(0) ? null : reader.GetString(0),
          EmbeddedPersonNames.IsPetSource(reader.GetString(1)),
          new FaceBox(reader.GetDouble(2), reader.GetDouble(3), reader.GetDouble(4), reader.GetDouble(5))));
    }

    return rows.ToArray();
  }

  private static bool SameRegions((string? Name, bool IsPet, FaceBox Box)[] a, (string? Name, bool IsPet, FaceBox Box)[] b) =>
      a.Length == b.Length && a.Zip(b).All(pair =>
          pair.First.Name == pair.Second.Name
          && pair.First.IsPet == pair.Second.IsPet
          && Math.Abs(pair.First.Box.CenterX - pair.Second.Box.CenterX) <= 1e-6
          && Math.Abs(pair.First.Box.CenterY - pair.Second.Box.CenterY) <= 1e-6
          && Math.Abs(pair.First.Box.Width - pair.Second.Box.Width) <= 1e-6
          && Math.Abs(pair.First.Box.Height - pair.Second.Box.Height) <= 1e-6);

  private static string DescribeRegions((string? Name, bool IsPet, FaceBox Box)[] regions) =>
      string.Join(";", regions.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.Name ?? "<null>"}|{(r.IsPet ? "Pet" : "Face")}|{r.Box.CenterX:0.000000},{r.Box.CenterY:0.000000},{r.Box.Width:0.000000},{r.Box.Height:0.000000}")));

  private static string NameOf(EngineImportLibrary engine, string minnexItemId) =>
      engine.Text("SELECT file_name FROM minnex_items WHERE id = $id;", ("$id", minnexItemId))!.Normalize(NormalizationForm.FormC);

  private static string FileOf(SourceLibrary source, IReadOnlyList<string> media, string minnexItemId)
  {
    var name = NameOf(source.Engine, minnexItemId);
    return media.Single(file => Path.GetFileNameWithoutExtension(file).Normalize(NormalizationForm.FormC) == name);
  }

  private static string PlantRoundTripPlaces(SourceLibrary source)
  {
    var p7 = source.Photos[6];
    var p8 = source.Photos[7];
    var p9 = source.Photos[8];
    var p10 = source.Photos[9];
    var (lat7, lon7) = source.PositionOf(7);
    var (lat8, lon8) = source.PositionOf(8);
    var (lat9, lon9) = source.PositionOf(9);

    using (var connection = PipelineSqlite.OpenInteractiveWriter(source.Engine.DatabasePath))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = """
          INSERT OR REPLACE INTO places (id, level, kind, label, name, parent_id, local, town, county, country, country_code, latitude, longitude, updated_at)
          VALUES ('rt:no:boverdalen', 'local', 'named', 'Bøverdalen', 'Bøverdalen, Lom', NULL, 'Bøverdalen', 'Lom', 'Innlandet', 'Norway', 'NO', $lat7, $lon7, '2026-01-01T00:00:00Z'),
                 ('rt:jp:shibuya', 'town', 'named', '渋谷区', '渋谷区, 東京都', NULL, NULL, '渋谷区', '東京都', 'Japan', 'JP', $lat8, $lon8, '2026-01-01T00:00:00Z'),
                 ('rt:unnamed:9', 'unnamed_area', 'unnamed_area', 'Photo area near 59.0, 5.7', 'Photo area near 59.0, 5.7', NULL, NULL, NULL, NULL, 'Unnamed areas', NULL, $lat9, $lon9, '2026-01-01T00:00:00Z');
          INSERT OR REPLACE INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, address, feature_name, feature_kind, feature_source_id, place_how, name_sources, inputs, data_version, stage_version, derived_by, derived_at)
          VALUES ($p7, $lat7, $lon7, 'gps', 1, 0, 'rt:no:boverdalen', NULL, 'Galdhøpiggen', 'peak', 'rt:galdhopiggen', 'register', NULL, 'rt:p7', NULL, 1, 'name_places', '2026-01-01T00:00:00Z'),
                 ($p8, $lat8, $lon8, 'gps', 1, 0, 'rt:jp:shibuya', NULL, NULL, NULL, NULL, NULL, NULL, 'rt:p8', NULL, 1, 'name_places', '2026-01-01T00:00:00Z'),
                 ($p9, $lat9, $lon9, 'gps', 1, 0, 'rt:unnamed:9', NULL, NULL, NULL, NULL, NULL, NULL, 'rt:p9', NULL, 1, 'name_places', '2026-01-01T00:00:00Z');
          UPDATE minnex_items SET latitude = NULL, longitude = NULL, altitude = NULL WHERE id = $p10;
          UPDATE effective_values SET has_gps = 0, location_source = NULL WHERE minnex_item_id = $p10;
          DELETE FROM item_places WHERE minnex_item_id = $p10;
          DELETE FROM item_inferred_places WHERE minnex_item_id = $p10;
          INSERT OR REPLACE INTO item_place_intent (minnex_item_id, latitude, longitude, place_id, user_place_id, address, how, evidence_minnex_item_ids, source_file_copy_id, radius_m, area_label, change_id)
          VALUES ($p10, 61.2, 7.1, NULL, NULL, NULL, 'rough_sort', NULL, NULL, 60000, 'Sogn', 'rt_change_p10');
          """;
      command.Parameters.AddWithValue("$p7", p7);
      command.Parameters.AddWithValue("$p8", p8);
      command.Parameters.AddWithValue("$p9", p9);
      command.Parameters.AddWithValue("$p10", p10);
      command.Parameters.AddWithValue("$lat7", lat7);
      command.Parameters.AddWithValue("$lon7", lon7);
      command.Parameters.AddWithValue("$lat8", lat8);
      command.Parameters.AddWithValue("$lon8", lon8);
      command.Parameters.AddWithValue("$lat9", lat9);
      command.Parameters.AddWithValue("$lon9", lon9);
      command.ExecuteNonQuery();
      transaction.Commit();
    }

    return ReadPlantedPlacesSnapshot(source);
  }

  private static string ReadPlantedPlacesSnapshot(SourceLibrary source) =>
      string.Join(";", new[] { 6, 7, 8 }.Select(index => PlaceRowOf(source.Engine, source.Photos[index])))
      + ";" + (source.Engine.Text("SELECT latitude || '|' || longitude || '|' || CAST(radius_m AS INTEGER) FROM item_place_intent WHERE minnex_item_id = $id;", ("$id", source.Photos[9])) ?? string.Empty);

  private static string PlaceRowOf(EngineImportLibrary engine, string minnexItemId) =>
      engine.Text(
          """
          SELECT coalesce(p.country,'') || '|' || coalesce(p.country_code,'') || '|' || coalesce(p.county,'')
                 || '|' || coalesce(p.town,'') || '|' || coalesce(p."local",'') || '|' || coalesce(ip.feature_name,'')
          FROM item_places AS ip
          LEFT JOIN places AS p ON p.id = ip.place_id
          WHERE ip.minnex_item_id = $id;
          """,
          ("$id", minnexItemId)) ?? string.Empty;

  private static void ExportedFilesHoldTheUsersValues(SourceLibrary source, ExiftoolStayOpenAdapter reader, IReadOnlyList<string> files)
  {
    string FileOfPhoto(int number) => FileOf(source, files, source.Photos[number - 1]);

    var first = ExportMetadataTests.Read(reader, FileOfPhoto(1));
    Require(ExportMetadataTests.Same(first["XMP-dc:Title"], "Owner title"), $"Photo 1 holds the user's title: {first["XMP-dc:Title"].GetRawText()}.");
    Require(!ExportMetadataTests.Read(reader, FileOfPhoto(2)).ContainsKey("XMP-dc:Description"), "Photo 2 holds no caption.");
    Require(!ExportMetadataTests.Read(reader, FileOfPhoto(2) + ".xmp").ContainsKey("XMP-dc:Description"), "The sidecar of photo 2 holds no caption.");
    var fourth = ExportMetadataTests.Read(reader, FileOfPhoto(4));
    Require(ExportMetadataTests.Same(fourth["Composite:GPSLatitude"], 59.9) && !fourth.ContainsKey("GPS:GPSAltitude"), $"Photo 4 holds the user's point and no altitude: {fourth["Composite:GPSLatitude"].GetRawText()}.");
    var gps = ExportMetadataTests.Read(reader, FileOfPhoto(5)).Keys.Where(key => key.Contains("GPS", StringComparison.Ordinal)).ToArray();
    Require(gps.Length == 0, $"Photo 5 holds no GPS key: {string.Join(",", gps)}.");
    var sidecarGps = ExportMetadataTests.Read(reader, FileOfPhoto(5) + ".xmp").Keys.Where(key => key.Contains("GPS", StringComparison.Ordinal)).ToArray();
    Require(sidecarGps.Length == 0, $"The sidecar of photo 5 holds no GPS key: {string.Join(",", sidecarGps)}.");
    var seventh = ExportMetadataTests.Read(reader, FileOfPhoto(7));
    Require(ExportMetadataTests.Same(seventh["XMP-photoshop:Country"], "Norway")
        && ExportMetadataTests.Same(seventh["IPTC:Sub-location"], "Bøverdalen")
        && ExportMetadataTests.Same(seventh["XMP-iptcExt:LocationCreatedLocationName"], "Galdhøpiggen"),
        $"With embedMetadataInFiles true, photo 7 holds its embedded place tags.");
    var eighth = ExportMetadataTests.Read(reader, FileOfPhoto(8));
    Require(ExportMetadataTests.Same(eighth["XMP-photoshop:State"], "東京都")
        && ExportMetadataTests.Same(eighth["IPTC:City"], "渋谷区"),
        $"With embedMetadataInFiles true, photo 8 holds its embedded Japanese place tags.");
  }

  private static async Task ExportAsync(EngineImportLibrary engine, JsonObject body)
  {
    using var response = await engine.Http.PostAsync("/api/app/exports", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
    var text = await response.Content.ReadAsStringAsync();
    Require(response.StatusCode == HttpStatusCode.Created, $"The export of {body.ToJsonString()} starts: {(int)response.StatusCode} {text}");
    var jobId = JsonNode.Parse(text)!["jobId"]!.GetValue<string>();
    await engine.WatchAsync(jobId, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(1));
    var export = await engine.Http.GetFromJsonAsync<JsonNode>($"/api/app/exports/{jobId}");
    Require(export!["state"]!.GetValue<string>() == "completed" && export["counts"]!["failed"]!.GetValue<int>() == 0, $"The export ends with no failed photo: {export.ToJsonString()}.");
  }

  private static async Task<JsonNode> IntentAsync(EngineImportLibrary engine, string command, string[] targets, JsonObject payload)
  {
    var body = new JsonObject { ["targets"] = new JsonArray(targets.Select(target => (JsonNode?)target).ToArray()), ["payload"] = payload, ["surface"] = "albums" };
    using var response = await engine.Http.PostAsync($"/api/app/intent/{command}", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{command} is done: {(int)response.StatusCode} {text}");
    return JsonNode.Parse(text)!;
  }

  private static bool Equal(object? a, object? b) => Equals(a, b);

  private static bool Relative(object? a, object? b) => a is null && b is null || a is double x && b is double y && Math.Abs(x - y) <= 1e-6 * Math.Max(Math.Abs(x), Math.Abs(y));

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
