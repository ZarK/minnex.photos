using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// Sidecar setting and naming for the Apple Photos through osxphotos import target preset: target defaults, validation,
/// extension-preserving sidecar names for single files, Live Photo pairs, and RAW+JPEG pairs, collision refusal without
/// overwriting or leaving staged files, favourite independence from rating, and sidecar round-trip import.
/// </summary>
internal static class ExportTargetSidecarTests
{
  private const string StandardJpeg = "photos/coco_2017/val2017/000000540502.jpg";
  private const string PairJpeg = "photos/coco_2017/val2017/000000350148.jpg";
  private const string LiveHeic = "photos/libheif/examples/example.heic";
  private const string LiveMov = "photos/wikimedia_commons/video/sintel_webm_extract.mov";
  private const string RawArw = "photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.ARW";
  private static readonly string TempFolder = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-target-sidecar-tests");

  public static async Task RunAsync(string repoRoot)
  {
    osxphotos_sets_the_sidecar();
    TestResources.RequireCorpus(repoRoot, "standard");
    TestResources.RequireCorpus(repoRoot, "extended-formats");
    // Ensure exiftool is available before launching engine libraries.
    ExportTestSupport.Exiftool("-ver");

    await GoalFolder.UseAsync("export-target-sidecar-src", srcRoot =>
        GoalFolder.UseAsync("export-target-sidecar-reimport", reimportRoot =>
            RunWithEngineAsync(repoRoot, srcRoot, reimportRoot)));
  }

  /// <summary>
  /// apple_photos_osxphotos defaults sidecar to xmp, generic omits sidecar, explicit xmp is preserved, other values
  /// are refused with field sidecar after layout validation, and no other target defines a sidecar default.
  /// </summary>
  private static void osxphotos_sets_the_sidecar()
  {
    var osx = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["target"] = "apple_photos_osxphotos" });
    var osxStored = JsonNode.Parse(osx.Stored)!.AsObject();
    var osxPublic = osx.PublicSettings();
    Require(osx.Sidecar == ExportSettings.XmpSidecar
        && osxStored["sidecar"]?.GetValue<string>() == ExportSettings.XmpSidecar
        && osxPublic["sidecar"]?.GetValue<string>() == ExportSettings.XmpSidecar,
        $"apple_photos_osxphotos sets sidecar xmp in settings: {osx.Stored}.");

    // Overriding layout keeps the target's sidecar default while omitting albumCopies.
    var osxOverrideLayout = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["target"] = "apple_photos_osxphotos", ["layout"] = ExportSettings.SourceFoldersLayout });
    Require(osxOverrideLayout.Sidecar == ExportSettings.XmpSidecar
        && osxOverrideLayout.PublicSettings()["sidecar"]?.GetValue<string>() == ExportSettings.XmpSidecar
        && !osxOverrideLayout.PublicSettings().ContainsKey("albumCopies"),
        $"apple_photos_osxphotos keeps sidecar default when layout is overridden: {osxOverrideLayout.Stored}.");

    // Explicit null sidecar on osxphotos takes target default; on generic or omitted target it leaves sidecar absent.
    var osxNullSidecar = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["target"] = "apple_photos_osxphotos", ["sidecar"] = null });
    Require(osxNullSidecar.Sidecar == ExportSettings.XmpSidecar && osxNullSidecar.PublicSettings()["sidecar"]?.GetValue<string>() == ExportSettings.XmpSidecar,
        $"Null sidecar on apple_photos_osxphotos takes target default: {osxNullSidecar.Stored}.");

    var generic = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["target"] = "generic" });
    var genericStored = JsonNode.Parse(generic.Stored)!.AsObject();
    Require(generic.Sidecar is null && !genericStored.ContainsKey("sidecar") && !generic.PublicSettings().ContainsKey("sidecar"),
        $"generic without sidecar omits sidecar from Stored and PublicSettings: {generic.Stored}.");

    var genericNull = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["target"] = "generic", ["sidecar"] = null });
    Require(genericNull.Sidecar is null && !JsonNode.Parse(genericNull.Stored)!.AsObject().ContainsKey("sidecar"),
        $"generic with null sidecar omits sidecar from Stored: {genericNull.Stored}.");

    var omittedTarget = Parse(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder });
    Require(omittedTarget.Sidecar is null && !omittedTarget.PublicSettings().ContainsKey("sidecar"),
        $"Omitted target without sidecar omits sidecar from PublicSettings: {omittedTarget.Stored}.");

    // No target other than apple_photos_osxphotos defines a sidecar default.
    foreach (var target in ExportTargets.All)
    {
      var hasSidecarDefault = target.Defaults.Any(entry => string.Equals(entry.Key, "sidecar", StringComparison.Ordinal));
      Require(hasSidecarDefault == (target.Id == "apple_photos_osxphotos"),
          $"Target {target.Id} sidecar default expectation failed: {string.Join(", ", target.Defaults.Select(entry => $"{entry.Key}={entry.Value}"))}.");
    }

    // Explicit sidecar: "xmp" is preserved with any target or without a target.
    foreach (var body in new[]
    {
      new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["sidecar"] = "xmp" },
      new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["target"] = "generic", ["sidecar"] = "xmp" },
      new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["target"] = "apple_photos_osxphotos", ["sidecar"] = "xmp" },
    })
    {
      var explicitXmp = Parse(body);
      Require(explicitXmp.Sidecar == ExportSettings.XmpSidecar
          && explicitXmp.PublicSettings()["sidecar"]?.GetValue<string>() == ExportSettings.XmpSidecar,
          $"Explicit sidecar xmp is kept: {explicitXmp.Stored}.");
    }

    // Invalid sidecar values (unknown string, case variant, empty string, non-string, and invalid override on osxphotos) are refused.
    const string ExpectedMessage = "sidecar must be xmp.";
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["sidecar"] = "exiftool_json" }, "sidecar", ExpectedMessage);
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["target"] = "apple_photos_osxphotos", ["sidecar"] = "exiftool_json" }, "sidecar", ExpectedMessage);
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["sidecar"] = "XMP" }, "sidecar", ExpectedMessage);
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["sidecar"] = "" }, "sidecar", ExpectedMessage);
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["sidecar"] = 123 }, "sidecar", ExpectedMessage);
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["sidecar"] = true }, "sidecar", ExpectedMessage);
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["sidecar"] = new JsonArray("xmp") }, "sidecar", ExpectedMessage);

    // Sidecar is checked after layout fields and before boolean options.
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["layout"] = "bad_layout", ["sidecar"] = "exiftool_json" }, "layout", "layout must be source_folders, albums or template.");
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["layout"] = "albums", ["sidecar"] = "exiftool_json" }, "albumCopies", "albumCopies is required with the layout albums: each_album or once.");
    Refused(new JsonObject { ["view"] = new JsonObject(), ["folder"] = TempFolder, ["sidecar"] = "exiftool_json", ["includeHidden"] = "yes" }, "sidecar", ExpectedMessage);

    Console.WriteLine("  Export target sidecar settings: osxphotos sets sidecar xmp, generic omits it, explicit xmp kept, invalid values refused after layout fields.");
  }

  private static async Task<bool> RunWithEngineAsync(string repoRoot, string srcRoot, string reimportRoot)
  {
    var planted = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(srcRoot), "Library"), repoRoot);
    planted.Photo("single", $"standard/{StandardJpeg}", "single/000000540502.jpg");
    planted.Photo("live_still", $"extended-formats/{LiveHeic}", "live/IMG_0003.HEIC");
    planted.Photo("live_clip", $"extended-formats/{LiveMov}", "live/IMG_0003.MOV");
    planted.Photo("raw_source", $"extended-formats/{RawArw}", "rawpair/DSC04126.ARW");
    planted.Photo("raw_jpeg", $"standard/{PairJpeg}", "rawpair/DSC04126.JPG");

    await using var engine = await ExportJobTests.ImportAsync(srcRoot, planted.Path);
    var singleItem = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = 'single/000000540502.jpg';")!;
    var liveItem = PairInEngine(engine, "live/IMG_0003.HEIC", "still", "live/IMG_0003.MOV", "motion_clip", "IMG_0003");
    var rawPairItem = PairInEngine(engine, "rawpair/DSC04126.JPG", "processed_still", "rawpair/DSC04126.ARW", "raw_source", "DSC04126");
    Require(singleItem != liveItem && singleItem != rawPairItem && liveItem != rawPairItem,
        $"Test items are distinct: single={singleItem}, live={liveItem}, rawPair={rawPairItem}.");

    var launcher = new DefaultExternalProcessLauncher();
    using var reader = new ExiftoolStayOpenAdapter(launcher, new MetadataToolLocator(launcher), MetadataExtractionToolOptions.CreateDefault());

    await the_sidecar_carries_the_extension(engine, singleItem, repoRoot, srcRoot);
    await a_live_photo_pair_has_two_sidecars(engine, liveItem, reader, srcRoot);
    await a_raw_jpeg_pair_has_two_sidecars(engine, rawPairItem, repoRoot, srcRoot);
    await a_sidecar_name_that_is_taken_fails_the_item(engine, singleItem, srcRoot);
    await a_favourite_is_not_a_rating(engine, singleItem, reader, srcRoot);
    await photos_reads_the_sidecar_back(engine, singleItem, reader, srcRoot, reimportRoot);

    Console.WriteLine("  Export target sidecar integration: extension-preserving sidecars for single JPEG, Live Photo pair, RAW+JPEG pair, collision refusal, favourite independence, and stripped round-trip verified.");
    return true;
  }

  /// <summary>Exporting 000000540502.jpg for apple_photos_osxphotos writes 000000540502.jpg and 000000540502.jpg.xmp only.</summary>
  private static async Task the_sidecar_carries_the_extension(EngineImportLibrary engine, string singleItem, string repoRoot, string root)
  {
    var target = Path.Combine(root, "exports", "Single");
    var done = await RunExportAsync(engine, new JsonObject
    {
      ["photos"] = new JsonArray(singleItem),
      ["folder"] = target,
      ["target"] = "apple_photos_osxphotos",
    }, "completed");
    Require(done["settings"]?["sidecar"]?.GetValue<string>() == ExportSettings.XmpSidecar,
        $"Export report records sidecar xmp for apple_photos_osxphotos: {done["settings"]?.ToJsonString()}.");

    var files = Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories)
        .Select(file => Path.GetRelativePath(target, file).Replace('\\', '/'))
        .Order(StringComparer.Ordinal)
        .ToArray();
    Require(files.SequenceEqual(new[] { "000000540502.jpg", "000000540502.jpg.xmp" }),
        $"Export writes only 000000540502.jpg and 000000540502.jpg.xmp: {string.Join(", ", files)}.");
    var expectedHash = ExportTestSupport.Manifest(repoRoot, "standard")[StandardJpeg].Sha256;
    Require(ExportTestSupport.Sha256(Path.Combine(target, "000000540502.jpg")) == expectedHash,
        "Exported JPEG keeps original bytes.");
  }

  /// <summary>Live Photo pair writes IMG_0003.HEIC, IMG_0003.MOV, IMG_0003.HEIC.xmp, and IMG_0003.MOV.xmp with matching values.</summary>
  private static async Task a_live_photo_pair_has_two_sidecars(EngineImportLibrary engine, string liveItem, ExiftoolStayOpenAdapter reader, string root)
  {
    await IntentAsync(engine, "setTitle", liveItem, new { text = "Live Harbour" });
    await IntentAsync(engine, "setCaption", liveItem, new { text = "Waves along the pier" });
    await IntentAsync(engine, "addKeyword", liveItem, new { word = "coast" });

    var target = Path.Combine(root, "exports", "LivePair");
    await RunExportAsync(engine, new JsonObject
    {
      ["photos"] = new JsonArray(liveItem),
      ["folder"] = target,
      ["target"] = "apple_photos_osxphotos",
    }, "completed");

    var files = Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories)
        .Select(file => Path.GetRelativePath(target, file).Replace('\\', '/'))
        .Order(StringComparer.Ordinal)
        .ToArray();
    Require(files.SequenceEqual(new[] { "IMG_0003.HEIC", "IMG_0003.HEIC.xmp", "IMG_0003.MOV", "IMG_0003.MOV.xmp" }),
        $"Live Photo pair writes both media files and both sidecars: {string.Join(", ", files)}.");

    var heicXmp = ExportMetadataTests.Read(reader, Path.Combine(target, "IMG_0003.HEIC.xmp"));
    var movXmp = ExportMetadataTests.Read(reader, Path.Combine(target, "IMG_0003.MOV.xmp"));
    foreach (var tag in new[] { "XMP-dc:Title", "XMP-dc:Description", "XMP-dc:Subject" })
    {
      Require(heicXmp.TryGetValue(tag, out var a) && movXmp.TryGetValue(tag, out var b) && a.GetRawText() == b.GetRawText(),
          $"Both Live Photo sidecars hold the same {tag}: HEIC={(heicXmp.TryGetValue(tag, out var h) ? h.GetRawText() : "absent")} MOV={(movXmp.TryGetValue(tag, out var m) ? m.GetRawText() : "absent")}.");
    }

    Require(File.ReadAllBytes(Path.Combine(target, "IMG_0003.HEIC.xmp")).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(target, "IMG_0003.MOV.xmp"))),
        "Both Live Photo sidecars are byte-identical.");
  }

  /// <summary>RAW+JPEG pair exported with includeCompanionRaw true writes both files and both sidecars.</summary>
  private static async Task a_raw_jpeg_pair_has_two_sidecars(EngineImportLibrary engine, string rawPairItem, string repoRoot, string root)
  {
    var target = Path.Combine(root, "exports", "RawPair");
    await RunExportAsync(engine, new JsonObject
    {
      ["photos"] = new JsonArray(rawPairItem),
      ["folder"] = target,
      ["target"] = "apple_photos_osxphotos",
      ["includeCompanionRaw"] = true,
    }, "completed");

    var files = Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories)
        .Select(file => Path.GetRelativePath(target, file).Replace('\\', '/'))
        .Order(StringComparer.Ordinal)
        .ToArray();
    Require(files.SequenceEqual(new[] { "DSC04126.ARW", "DSC04126.ARW.xmp", "DSC04126.JPG", "DSC04126.JPG.xmp" }),
        $"RAW+JPEG pair with includeCompanionRaw writes both media files and both sidecars: {string.Join(", ", files)}.");

    var expectedRawHash = ExportTestSupport.Manifest(repoRoot, "extended-formats")[RawArw].Sha256;
    Require(ExportTestSupport.Sha256(Path.Combine(target, "DSC04126.ARW")) == expectedRawHash,
        "Exported companion RAW keeps original bytes.");
  }

  /// <summary>Pre-existing sidecar file with different bytes fails the item with "already in", stays untouched, and leaves no .staged file.</summary>
  private static async Task a_sidecar_name_that_is_taken_fails_the_item(EngineImportLibrary engine, string singleItem, string root)
  {
    var target = Path.Combine(root, "exports", "TakenSidecar");
    Directory.CreateDirectory(target);
    var existingSidecar = Path.Combine(target, "000000540502.jpg.xmp");
    const string Sentinel = "pre-existing sidecar bytes that must stay untouched";
    await File.WriteAllTextAsync(existingSidecar, Sentinel, Encoding.UTF8);

    var done = await RunExportAsync(engine, new JsonObject
    {
      ["photos"] = new JsonArray(singleItem),
      ["folder"] = target,
      ["target"] = "apple_photos_osxphotos",
    }, "failed");

    var failed = done["failed"]!.AsArray();
    Require(failed.Count == 1 && failed[0]!["minnexItemId"]!.GetValue<string>() == singleItem,
        $"Expected one failed item for taken sidecar: {done.ToJsonString()}.");
    var message = failed[0]!["message"]!.GetValue<string>();
    Require(message.Contains("already in", StringComparison.Ordinal) && message.Contains("000000540502.jpg.xmp", StringComparison.Ordinal),
        $"Failure message names the sidecar and 'already in': {message}.");
    Require(await File.ReadAllTextAsync(existingSidecar, Encoding.UTF8) == Sentinel,
        "Pre-existing sidecar file was not modified.");
    var entries = Directory.EnumerateFileSystemEntries(target, "*", SearchOption.AllDirectories)
        .Select(entry => Path.GetRelativePath(target, entry))
        .ToArray();
    Require(entries.SequenceEqual(new[] { "000000540502.jpg.xmp" }),
        $"No media file or .staged file remains after collision failure: {string.Join(", ", entries)}.");
  }

  /// <summary>A favourite minnex item without a rating writes no XMP-xmp:Rating tag into its sidecar.</summary>
  private static async Task a_favourite_is_not_a_rating(EngineImportLibrary engine, string singleItem, ExiftoolStayOpenAdapter reader, string root)
  {
    using (var turn = PipelineSqlite.TakeWriteTurn(engine.DatabasePath))
    using (var connection = PipelineSqlite.OpenReadWrite(engine.DatabasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          INSERT OR REPLACE INTO apple_photos_records (revision_id, apple_uuid, original_filename, hidden, burst_picked, burst_default_pick, favorite, record)
          VALUES ((SELECT shown_revision_id FROM minnex_items WHERE id = $id), 'apple-uuid-fav-133', '000000540502.jpg', 0, 0, 0, 1, '{"uuid":"apple-uuid-fav-133","favorite":true}');
          """;
      command.Parameters.AddWithValue("$id", singleItem);
      command.ExecuteNonQuery();
    }

    Require(engine.Scalar("SELECT favorite FROM item_apple_records WHERE minnex_item_id = $id;", ("$id", singleItem)) == 1,
        "Item is marked favourite in item_apple_records.");

    var target = Path.Combine(root, "exports", "Favourite");
    await RunExportAsync(engine, new JsonObject
    {
      ["photos"] = new JsonArray(singleItem),
      ["folder"] = target,
      ["target"] = "apple_photos_osxphotos",
    }, "completed");

    var sidecarPath = Path.Combine(target, "000000540502.jpg.xmp");
    var tags = ExportMetadataTests.Read(reader, sidecarPath);
    var ratingKeys = tags.Keys.Where(key => key.Contains("Rating", StringComparison.OrdinalIgnoreCase)).ToArray();
    Require(ratingKeys.Length == 0, $"Favourite item writes no rating tag: {string.Join(", ", ratingKeys)}.");
    var rawXmp = await File.ReadAllTextAsync(sidecarPath, Encoding.UTF8);
    Require(!rawXmp.Contains("Rating", StringComparison.OrdinalIgnoreCase), $"Raw XMP sidecar contains no Rating tag:\n{rawXmp}");
  }

  /// <summary>
  /// Export for apple_photos_osxphotos writes the XMP tags read by osxphotos import --sidecar; after stripping all
  /// in-file metadata with exiftool -all= -overwrite_original, importing into a fresh library reads back title,
  /// caption, keywords, capture time, and position with the same meaning.
  /// </summary>
  private static async Task photos_reads_the_sidecar_back(EngineImportLibrary engine, string singleItem, ExiftoolStayOpenAdapter reader, string srcRoot, string reimportRoot)
  {
    const string ExpectedTitle = "Harbour at dusk";
    const string ExpectedCaption = "Boats moored by the pier";
    const string ExpectedTime = "2024-06-15T18:30:00";
    const double ExpectedLat = 58.9739755;
    const double ExpectedLon = 5.7423565;

    await IntentAsync(engine, "setTitle", singleItem, new { text = ExpectedTitle });
    await IntentAsync(engine, "setCaption", singleItem, new { text = ExpectedCaption });
    await IntentAsync(engine, "addKeyword", singleItem, new { word = "harbour" });
    await IntentAsync(engine, "addKeyword", singleItem, new { word = "boats" });
    await IntentAsync(engine, "setCaptureTime", singleItem, new { at = ExpectedTime });
    await IntentAsync(engine, "setPlace", singleItem, new { location = new { lat = ExpectedLat, lon = ExpectedLon } });
    var settledDeadline = DateTime.UtcNow.AddSeconds(30);
    while (engine.Text("SELECT captured_at_local FROM effective_values WHERE minnex_item_id = $id;", ("$id", singleItem)) != ExpectedTime)
    {
      Require(DateTime.UtcNow < settledDeadline, "setCaptureTime derivation updates effective_values.captured_at_local within 30s.");
      await Task.Delay(100);
    }

    var exported = Path.Combine(EngineImportLibrary.PhotosOf(reimportRoot), "OsxphotosExport");
    await RunExportAsync(engine, new JsonObject
    {
      ["photos"] = new JsonArray(singleItem),
      ["folder"] = exported,
      ["target"] = "apple_photos_osxphotos",
    }, "completed");

    var exportedPhoto = Path.Combine(exported, "000000540502.jpg");
    var exportedSidecar = Path.Combine(exported, "000000540502.jpg.xmp");
    Require(File.Exists(exportedPhoto) && File.Exists(exportedSidecar), "Exported photo and sidecar exist.");

    // Verify exact XMP tags read by osxphotos import --sidecar (title, description, keywords, location, date).
    var sidecarTags = ExportMetadataTests.Read(reader, exportedSidecar);
    Require(sidecarTags.TryGetValue("XMP-dc:Title", out var titleTag) && ExportMetadataTests.Same(titleTag, ExpectedTitle),
        $"Sidecar carries XMP-dc:Title: {sidecarTags.GetValueOrDefault("XMP-dc:Title")}.");
    Require(sidecarTags.TryGetValue("XMP-dc:Description", out var descTag) && ExportMetadataTests.Same(descTag, ExpectedCaption),
        $"Sidecar carries XMP-dc:Description: {sidecarTags.GetValueOrDefault("XMP-dc:Description")}.");
    Require(sidecarTags.TryGetValue("XMP-dc:Subject", out var subjectTag) && ExportMetadataTests.Same(subjectTag, new[] { "boats", "harbour" }),
        $"Sidecar carries XMP-dc:Subject: {sidecarTags.GetValueOrDefault("XMP-dc:Subject")}.");
    Require(sidecarTags.TryGetValue("XMP-exif:GPSLatitude", out var latTag) && Math.Abs(latTag.GetDouble() - ExpectedLat) < 1e-6
        && sidecarTags.TryGetValue("XMP-exif:GPSLongitude", out var lonTag) && Math.Abs(lonTag.GetDouble() - ExpectedLon) < 1e-6,
        $"Sidecar carries XMP-exif:GPSLatitude/GPSLongitude: {sidecarTags.GetValueOrDefault("XMP-exif:GPSLatitude")}, {sidecarTags.GetValueOrDefault("XMP-exif:GPSLongitude")}.");
    Require(sidecarTags.TryGetValue("XMP-photoshop:DateCreated", out var dateTag) && dateTag.GetString() == "2024:06:15 18:30:00",
        $"Sidecar carries XMP-photoshop:DateCreated: {sidecarTags.GetValueOrDefault("XMP-photoshop:DateCreated")}.");

    // Strip all metadata inside the exported media file so values can only come from the sidecar.
    ExportTestSupport.Exiftool("-all=", "-overwrite_original", "-q", "-q", exportedPhoto);
    var strippedLeft = ExportMetadataTests.Read(reader, exportedPhoto).Keys
        .Where(key => key.StartsWith("XMP-", StringComparison.Ordinal) || key.StartsWith("EXIF:", StringComparison.Ordinal) || key.StartsWith("GPS:", StringComparison.Ordinal) || key.StartsWith("ExifIFD:", StringComparison.Ordinal))
        .ToArray();
    Require(strippedLeft.Length == 0, $"Stripped exported photo retains no metadata: {string.Join(", ", strippedLeft)}.");

    // Re-import the exported folder into a fresh library and compare merged values.
    await using var reimported = await ExportJobTests.ImportAsync(reimportRoot, exported);
    var importedItem = reimported.Text("SELECT id FROM minnex_items WHERE file_name = '000000540502' AND state = 'active';")!;

    ExportItemMetadata before;
    using (var connection = PipelineSqlite.OpenRead(engine.DatabasePath))
    {
      before = ExportMetadataReader.Read(connection, [singleItem], new LibraryPlaceSources())[singleItem];
    }

    ExportItemMetadata after;
    using (var connection = PipelineSqlite.OpenRead(reimported.DatabasePath))
    {
      after = ExportMetadataReader.Read(connection, [importedItem], new LibraryPlaceSources())[importedItem];
    }

    Require(after.Title == before.Title && after.Title == ExpectedTitle, $"Title round-trips: {after.Title} vs {before.Title}.");
    Require(after.Description == before.Description && after.Description == ExpectedCaption, $"Description round-trips: {after.Description} vs {before.Description}.");
    Require(after.Keywords.Order(StringComparer.Ordinal).SequenceEqual(before.Keywords.Order(StringComparer.Ordinal))
        && after.Keywords.Contains("harbour", StringComparer.Ordinal) && after.Keywords.Contains("boats", StringComparer.Ordinal),
        $"Keywords round-trip: {string.Join(", ", after.Keywords)} vs {string.Join(", ", before.Keywords)}.");
    Require(after.CapturedAtLocal == before.CapturedAtLocal && after.Precision == before.Precision && after.CapturedAtLocal == ExpectedTime,
        $"Capture time round-trips: {after.CapturedAtLocal} ({after.Precision}) vs {before.CapturedAtLocal} ({before.Precision}).");
    Require(after.Position is { } posAfter && before.Position is { } posBefore
        && Math.Abs(posAfter.Latitude - posBefore.Latitude) < 1e-6
        && Math.Abs(posAfter.Longitude - posBefore.Longitude) < 1e-6,
        $"Position round-trips: {after.Position} vs {before.Position}.");

    foreach (var field in new[] { "title", "captured_at", "latitude" })
    {
      var category = reimported.Text($"SELECT json_extract(p.doc, '$.fields.{field}.category') FROM minnex_items AS m JOIN file_copy_provenance AS p ON p.revision_id = m.shown_revision_id WHERE m.id = $id;", ("$id", importedItem));
      Require(category == "xmp_sidecar", $"Re-imported {field} came from xmp_sidecar: {category}.");
    }
  }

  /// <summary>Joins two imported file copies into one minnex item with explicit capture roles and shared file name.</summary>
  private static string PairInEngine(EngineImportLibrary engine, string primaryPath, string primaryRole, string partnerPath, string partnerRole, string sharedFileName)
  {
    var primaryItem = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = $path;", ("$path", primaryPath))!;
    var primaryCopy = engine.Text("SELECT id FROM file_copies WHERE relative_path = $path;", ("$path", primaryPath))!;
    var partnerItem = engine.Text("SELECT minnex_item_id FROM file_copies WHERE relative_path = $path;", ("$path", partnerPath))!;
    var partnerCopy = engine.Text("SELECT id FROM file_copies WHERE relative_path = $path;", ("$path", partnerPath))!;
    using var turn = PipelineSqlite.TakeWriteTurn(engine.DatabasePath);
    using var connection = PipelineSqlite.OpenReadWrite(engine.DatabasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        UPDATE file_copies SET capture_role = $primaryRole WHERE id = $primaryCopy;
        UPDATE file_copies SET minnex_item_id = $primaryItem, capture_role = $partnerRole WHERE id = $partnerCopy;
        UPDATE minnex_items SET state = 'deleted' WHERE id = $partnerItem AND id <> $primaryItem;
        UPDATE minnex_items SET file_name = $name, canonical_file_copy_id = $primaryCopy, file_copy_count = 2 WHERE id = $primaryItem;
        """;
    command.Parameters.AddWithValue("$primaryRole", primaryRole);
    command.Parameters.AddWithValue("$primaryCopy", primaryCopy);
    command.Parameters.AddWithValue("$primaryItem", primaryItem);
    command.Parameters.AddWithValue("$partnerRole", partnerRole);
    command.Parameters.AddWithValue("$partnerCopy", partnerCopy);
    command.Parameters.AddWithValue("$partnerItem", partnerItem);
    command.Parameters.AddWithValue("$name", sharedFileName);
    command.ExecuteNonQuery();
    transaction.Commit();
    return primaryItem;
  }

  private static async Task<JsonNode> RunExportAsync(EngineImportLibrary engine, JsonObject body, string expectedState)
  {
    using var startResponse = await engine.Http.PostAsync("/api/app/exports", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
    var startText = await startResponse.Content.ReadAsStringAsync();
    Require(startResponse.StatusCode == HttpStatusCode.Created, $"POST /api/app/exports returned {(int)startResponse.StatusCode}: {startText}");
    var jobId = JsonNode.Parse(startText)!["jobId"]!.GetValue<string>();
    var deadline = DateTime.UtcNow.AddMinutes(2);
    while (true)
    {
      using var statusResponse = await engine.Http.GetAsync($"/api/app/exports/{jobId}");
      var statusText = await statusResponse.Content.ReadAsStringAsync();
      Require(statusResponse.IsSuccessStatusCode, $"GET /api/app/exports/{jobId} returned {(int)statusResponse.StatusCode}: {statusText}");
      var report = JsonNode.Parse(statusText)!;
      var state = report["state"]!.GetValue<string>();
      if (state is "completed" or "completed_with_errors" or "failed" or "cancelled")
      {
        Require(state == expectedState, $"Export {jobId} ended in {state}, expected {expectedState}: {statusText}");
        return report;
      }

      Require(DateTime.UtcNow < deadline, $"Export {jobId} timed out in state {state}: {statusText}");
      await Task.Delay(150);
    }
  }

  private static async Task IntentAsync(EngineImportLibrary engine, string command, string target, object payload)
  {
    using var response = await engine.Http.PostAsJsonAsync($"/api/app/intent/{command}", new { targets = new[] { target }, payload, surface = "photo_view" });
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"Intent {command} failed: {(int)response.StatusCode} {text}");
  }

  private static ExportSettings Parse(JsonObject body)
  {
    using var doc = JsonDocument.Parse(body.ToJsonString());
    return ExportSettings.Parse(doc.RootElement);
  }

  private static void Refused(JsonObject body, string field, string message)
  {
    try
    {
      Parse(body);
      throw new InvalidOperationException($"Expected refusal on {field} for {body.ToJsonString()}.");
    }
    catch (ExportRefusedException ex)
    {
      Require(ex.Status == 400 && ex.Code == "VALIDATION_ERROR" && ex.Field == field && ex.Message == message,
          $"Expected 400 VALIDATION_ERROR {field} '{message}' for {body.ToJsonString()}; got {ex.Status} {ex.Code} {ex.Field} '{ex.Message}'.");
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
