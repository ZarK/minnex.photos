using Minnex.Photos.Sidecar;

/// <summary>
/// The plan of an export: each photo writes the file of its visual copy, and the other half of its Live Photo or
/// RAW+JPEG pair, to the photo's folder under the photo's file name with each file's own extension.
/// </summary>
internal static class ExportPlannerTests
{
  public static void Run()
  {
    TheFolderAndNameAreThePhotosWithTheFilesOwnExtension();
    BothHalvesOfAPairGoToOneFolderUnderOneName();
    ThePairIsAPresentPartnerNotSetAsideAndSeenFirst();
    APhotoWithoutANameIsNotReadyAndAGonePhotoTakesNoNumber();
    AFileCopyTheImportCouldNotReadIsNotWritten();
    APairInTwoAlbumFoldersIsWrittenInEach();
    TemplateLayoutFieldsAndEdgeCases();
    EditedVersionsGoToThePhotosFolderAfterItsFiles();
    AnEditedVersionThatIsTheVisualCopyIsWrittenOnce();
    AStudioVersionIsNotAnEditedVersion();
    MissingAndSetAsideEditedVersionsArePlanned();
    EditedVersionsInMultipleAlbumFoldersKeepUniqueSeqs();
  }

  private static void TemplateLayoutFieldsAndEdgeCases()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("p1", "Trips/2019/IMG_1.JPG");
    library.AddFile("p2", "Trips/2019/IMG_2.JPG");
    library.AddFile("p3", "IMG_3.JPG");
    library.AddFile("raw", "raws/DSC0001.ARW");
    library.AddFile("vid", "clips/CLIP_1.MOV");
    library.AddFile("live", "phone/IMG_0008.HEIC");
    library.AddFile("clip", "phone/IMG_0008.MOV");
    Pair(library, "live", ("clip", "motion_clip"));
    library.Execute("UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_live';");

    Name(library, "p1", "IMG_1", "Trips/2019");
    Name(library, "p2", "IMG_2", "Trips/2019");
    Name(library, "p3", "IMG_3", "");
    Name(library, "raw", "DSC0001", "raws");
    Name(library, "vid", "CLIP_1", "clips");
    Name(library, "live", "IMG_0008", "phone");

    // Seed stored metadata, places (including inferred and unnamed area), persons, pets, keywords, and source folder provenance.
    library.Execute("""
        UPDATE source_folders SET name = 'CameraCard' WHERE id = (SELECT source_folder_id FROM file_copies WHERE id = 'file_copy_p1');
        INSERT INTO source_folders (id, name, root_name, ignores_case, parent_folder_names, created_at)
        VALUES ('source_folder_other', 'ArchiveDrive', 'ArchiveDrive', 1, '[]', '2026-01-01T00:00:00.000Z');
        INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, first_seen_at, state_changed_at)
        VALUES ('file_copy_p2_alt', 'source_folder_other', 'Trips/2019/IMG_2.JPG', 'trips/2019', 'img_2.jpg', 'jpg', 'minnex_item_p2', 'present', 42000, 0, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        INSERT INTO effective_values (minnex_item_id, captured_at_precision, captured_at_source, canonical_chosen_by, shown_file_count, provenance, signature, fused_at)
        VALUES ('minnex_item_p2', 'unknown', 'none', 'score', 1, jsonb('{"folder":{"fileCopyId":"file_copy_p2_alt"}}'), 'sig_p2', '2026-01-01T00:00:00.000Z');

        UPDATE minnex_items SET
          captured_at = '2019-07-04T10:11:12+02:00', captured_at_precision = 'datetime',
          camera_make = 'Sony', camera_model = 'ILCE-7S', lens_model = 'FE 35mm',
          title = 'Evening View', keywords = '["b","a"]', width = 4240, height = 2832
        WHERE id = 'minnex_item_p1';

        UPDATE minnex_items SET captured_at = '2019-07', captured_at_precision = 'month', camera_make = NULL, camera_model = NULL WHERE id = 'minnex_item_p2';
        UPDATE minnex_items SET captured_at = '2019-07-04', captured_at_precision = 'about', camera_make = NULL, camera_model = NULL WHERE id = 'minnex_item_p3';
        UPDATE minnex_items SET captured_at = '2019-07-04', captured_at_precision = 'date' WHERE id = 'minnex_item_raw';
        UPDATE minnex_items SET captured_at = '2019', captured_at_precision = 'year', duration_seconds = 12.6, width = 1920, height = 1080 WHERE id = 'minnex_item_vid';
        UPDATE minnex_items SET captured_at = '2021', captured_at_precision = 'season' WHERE id = 'minnex_item_live';

        INSERT INTO places (id, level, kind, label, name, local, town, county, country, country_code, updated_at) VALUES
          ('place_bergen', 'local', 'named', 'Bryggen', 'Bryggen, Bergen', 'Bryggen', 'Bergen', 'Vestland', 'Norway', 'NO', '2026-01-01T00:00:00.000Z'),
          ('place_unnamed', 'unnamed_area', 'unnamed_area', 'Area', 'Photo area near 60.0, 5.0', NULL, NULL, NULL, 'Unnamed areas', NULL, '2026-01-01T00:00:00.000Z');

        INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, feature_name, feature_kind, inputs, stage_version, derived_by, derived_at) VALUES
          ('minnex_item_p1', 60.39, 5.32, 'gps', 1, 0, 'place_bergen', 'Fløyen', 'peak', '{}', 1, 'name_places', '2026-01-01T00:00:00.000Z'),
          ('minnex_item_p2', 60.00, 5.00, 'nearby', 0, 1, 'place_unnamed', NULL, NULL, '{}', 1, 'name_places', '2026-01-01T00:00:00.000Z');

        INSERT INTO persons (id, name, hidden, state, merged_into_person_id, kind, created_by, created_at, updated_at) VALUES
          ('person_right', 'Zoe', 0, 'active', NULL, NULL, 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
          ('person_left', 'Ada', 0, 'active', NULL, NULL, 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
          ('person_hidden', 'Hidden', 1, 'active', NULL, NULL, 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
          ('person_unnamed', NULL, 0, 'active', NULL, NULL, 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
          ('person_merged', 'Old', 0, 'active', 'person_left', NULL, 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
          ('pet_dog', 'Buster', 0, 'active', NULL, 'pet', 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');

        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES
          ('minnex_item_p1', 'person_right', 1),
          ('minnex_item_p1', 'person_left', 1),
          ('minnex_item_p1', 'person_hidden', 1),
          ('minnex_item_p1', 'person_unnamed', 1),
          ('minnex_item_p1', 'person_merged', 1);

        INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, created_at, updated_at) VALUES
          ('face_r', 'minnex_item_p1', 'file_copy_p1', 'file_copy_revision_p1', 'manual', 'current', 0.6, 0.2, 0.2, 0.2, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
          ('face_l', 'minnex_item_p1', 'file_copy_p1', 'file_copy_revision_p1', 'manual', 'current', 0.2, 0.2, 0.2, 0.2, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');

        INSERT INTO face_people (face_id, owner_person_id, owner_by, updated_at) VALUES
          ('face_r', 'person_right', 'user', '2026-01-01T00:00:00.000Z'),
          ('face_l', 'person_left', 'user', '2026-01-01T00:00:00.000Z');

        INSERT INTO pet_photos (pet_id, minnex_item_id, added_at, change_id) VALUES
          ('pet_dog', 'minnex_item_p1', '2026-01-01T00:00:00.000Z', 'change_1');
        """);

    ExportTemplateFolders Make(string folder, string file, ExportTemplateAlbums? albums = null) =>
        new(ExportTemplate.Parse(folder, "folderTemplate", false), ExportTemplate.Parse(file, "fileNameTemplate", true), albums);

    // Places + features + unnamed area inferred place.
    var placed = Plan(library, Make("{place_country}/{place_town}/", "{place_feature}_{file_name}"), "p1").Single();
    Require(placed.Files is [{ RelativeFolder: "Norway/Bergen", FileName: "Fløyen_IMG_1.JPG" }], $"Place template: {Describe(placed.Files)}.");

    var allPlaceFields = Plan(library, Make("{place_country_code}/{place_county}/{place_local}/", "{place}_{place_feature_kind}"), "p1").Single();
    Require(allPlaceFields.Files is [{ RelativeFolder: "NO/Vestland/Bryggen", FileName: "Bryggen, Bergen_peak.JPG" }], $"All place fields: {Describe(allPlaceFields.Files)}.");

    var unnamedPlace = Plan(library, Make("{place_country}/", "{file_name}"), "p2").Single();
    Require(unnamedPlace.Files is [{ RelativeFolder: "Unnamed areas", FileName: "IMG_2.JPG" }], $"Inferred unnamed area uses stored country: {Describe(unnamedPlace.Files)}.");

    // Camera, lens, title, dimensions, duration.
    var camera = Plan(library, Make("{camera_make}/{camera_model}", "{lens}_{title}_{width}x{height}"), "p1").Single();
    Require(camera.Files is [{ RelativeFolder: "Sony/ILCE-7S", FileName: "FE 35mm_Evening View_4240x2832.JPG" }], $"Camera/other fields: {Describe(camera.Files)}.");

    var vid = Plan(library, Make("{kind}/{format}/", "{file_name}_{duration}s"), "vid").Single();
    Require(vid.Files is [{ RelativeFolder: "video/mov", FileName: "CLIP_1_13s.MOV" }], $"Video fields and rounded duration: {Describe(vid.Files)}.");

    // {source_folder}/{folder} including effective_values provenance override.
    var sourceFolders = Plan(library, Make("{source_folder}/{folder}", "{file_name}"), "p1", "p2");
    Require(sourceFolders[0].Files is [{ RelativeFolder: "CameraCard/Trips/2019" }]
        && sourceFolders[1].Files is [{ RelativeFolder: "ArchiveDrive/Trips/2019" }],
        $"source_folder reads provenance fileCopyId with fallback to canonical copy: {Describe(sourceFolders)}.");

    // Dates across all precisions.
    var dateTime = Plan(library, Make("{year}/{month}/{day}", "{date}_{time}"), "p1").Single();
    Require(dateTime.Files is [{ RelativeFolder: "2019/07/04", FileName: "2019-07-04_101112.JPG" }], $"Datetime precision: {Describe(dateTime.Files)}.");

    var monthOnly = Plan(library, Make("{year}/{month}/{day}/", "{file_name}"), "p2").Single();
    Require(monthOnly.Files is [{ RelativeFolder: "2019/07", FileName: "IMG_2.JPG" }], $"Month precision drops empty day segment: {Describe(monthOnly.Files)}.");

    var aboutDate = Plan(library, Make("{year}/{month}/{day}/", "{file_name}"), "p3").Single();
    Require(aboutDate.Files is [{ RelativeFolder: "", FileName: "IMG_3.JPG" }], $"About precision yields empty folder (root): {Describe(aboutDate.Files)}.");

    var dateOnly = Plan(library, Make("{year}/{month}/{day}/", "{date}_{time}"), "raw").Single();
    Require(dateOnly.Files is [{ RelativeFolder: "2019/07/04", FileName: "2019-07-04.ARW" }], $"Date precision omits time without trailing separator: {Describe(dateOnly.Files)}.");

    var yearAndSeason = Plan(library, Make("{year}/{month}/", "{file_name}"), "vid", "live");
    Require(yearAndSeason[0].Files is [{ RelativeFolder: "2019" }] && yearAndSeason[1].Files.All(f => f.RelativeFolder == "2021"),
        $"Year and season precisions populate only year: {Describe(yearAndSeason)}.");

    // Missing values: empty folder -> root (with FallbackFolder flag, never "_"), empty rendered base name -> fallback to original file name.
    var missingFolder = Plan(library, Make("{camera_make}_{camera_model}/", "{file_name}"), "p2").Single();
    Require(missingFolder.FallbackFolder && missingFolder.Files is [{ RelativeFolder: "", FileName: "IMG_2.JPG" }],
        $"Null camera fields go to root instead of '_': {Describe(missingFolder.Files)}.");

    var rootFolder = Plan(library, Make("{folder}/", "{file_name}"), "p3").Single();
    Require(rootFolder.FallbackFolder && rootFolder.Files is [{ RelativeFolder: "", FileName: "IMG_3.JPG" }],
        $"Root photo with {{folder}}/ goes to root: {Describe(rootFolder.Files)}.");

    var emptyBase = Plan(library, Make("", "{camera_make}"), "p2").Single();
    Require(emptyBase.FallbackName && emptyBase.BaseName == "IMG_2" && emptyBase.Files is [{ FileName: "IMG_2.JPG" }],
        $"Empty rendered base name falls back to original file name: {Describe(emptyBase.Files)}.");

    // Traversal and slash values in template fields are sanitized safely, while PlaceOf still defends the write boundary directly.
    var exportRoot = Path.Combine(Path.GetTempPath(), "minnex-export-template-place-check");
    library.Execute("UPDATE minnex_items SET title = '../escape' WHERE id = 'minnex_item_p3';");
    var escapeFolder = Plan(library, Make("{title}/", "{file_name}"), "p3").Single();
    Require(escapeFolder.Files is [{ RelativeFolder: "escape", FileName: "IMG_3.JPG" }],
        $"Rendered parent traversal in template is sanitized safely: {Describe(escapeFolder.Files)}.");
    Require(WriteExportStageExecutor.PlaceOf(exportRoot, escapeFolder.Files[0].RelativeFolder, escapeFolder.Files[0].FileName, out _, out _) is null,
        "Sanitized folder passes PlaceOf.");
    var slashName = Plan(library, Make("", "{folder}"), "p1").Single();
    Require(slashName.Files is [{ RelativeFolder: "", FileName: "Trips-2019.JPG" }],
        $"Rendered slash in file-name template is sanitized safely: {Describe(slashName.Files)}.");
    Require(WriteExportStageExecutor.PlaceOf(exportRoot, slashName.Files[0].RelativeFolder, slashName.Files[0].FileName, out _, out _) is null,
        "Sanitized file name passes PlaceOf.");

    // Direct write-boundary PlaceOf checks remain active defense-in-depth.
    Require(WriteExportStageExecutor.PlaceOf(exportRoot, "", "", out _, out _) == "The name '' is not a file name.",
        "PlaceOf still refuses empty file names directly.");
    Require(WriteExportStageExecutor.PlaceOf(exportRoot, "../escape", "IMG_3.JPG", out _, out _) == "The folder '../escape' is not inside the export folder.",
        "PlaceOf still refuses parent traversal directly.");
    Require(WriteExportStageExecutor.PlaceOf(exportRoot, "", "Trips/2019.JPG", out _, out _) == "The name 'Trips/2019.JPG' is not a file name.",
        "PlaceOf still refuses slashes in file names directly.");

    // Multi-value {person} (with pet_photos, hidden/unnamed/merged filtered, leftmost x then name) and {keyword}.
    var multi = Plan(library, Make("", "{person} - {keyword}"), "p1").Single();
    Require(multi.Files is [{ FileName: "Ada, Zoe, Buster - b, a.JPG" }], $"Person and keyword ordering: {Describe(multi.Files)}.");

    // Albums template fields.
    var p1Ordinal = (int)library.OrdinalOf("minnex_item_p1");
    var albums = new ExportTemplateAlbums(new Dictionary<int, ExportTemplateAlbum> { [p1Ordinal] = new("Rome", "Travel/2019") });
    var albumPath = Plan(library, Make("{album_folder}/{album}/", "{file_name}", albums), "p1", "p2");
    Require(albumPath[0].Files is [{ RelativeFolder: "Travel/2019/Rome", FileName: "IMG_1.JPG" }]
        && albumPath[1].Files is [{ RelativeFolder: "", FileName: "IMG_2.JPG" }],
        $"Album template fields expand folder chain and leave non-member at root: {Describe(albumPath)}.");

    // File fields: Live Photo pair keeps one base name and one folder; RAW alone has kind=raw and format=arw.
    var pairAndRaw = Plan(library, Make("{kind}/{format}/", "{file_name}_{kind}_{file_ext}"), "live", "raw");
    Require(pairAndRaw[0].Files is [{ RelativeFolder: "photo/heic", FileName: "IMG_0008_photo_HEIC.HEIC" }, { RelativeFolder: "photo/heic", FileName: "IMG_0008_photo_HEIC.MOV" }]
        && pairAndRaw[1].Files is [{ RelativeFolder: "raw/arw", FileName: "DSC0001_raw_ARW.ARW" }],
        $"Pair keeps one base name from visual copy and RAW reports raw/arw: {Describe(pairAndRaw)}.");

    // Two photos whose templates render one name in one folder: second gets Suffixed and DuplicateName true.
    var collision = Plan(library, Make("Same/", "{year}"), "p1", "p2");
    var names = new ExportNames(ignoresCase: true);
    var first = names.Apply(collision[0]);
    var second = names.Apply(collision[1]);
    Require(!first.DuplicateName && first.Files is [{ RelativeFolder: "Same", FileName: "2019.JPG", Suffixed: false }]
        && second.DuplicateName && second.Files is [{ RelativeFolder: "Same", FileName: "2019 (1).JPG", Suffixed: true }],
        $"Colliding template names are both written with suffix on second: {Describe(first.Files)}; {Describe(second.Files)}.");

    // {counter} produces zero-padded 1-based sequence numbers (at least 3 digits, widening at 1,000+), stays stable
    // across single-ordinal re-plans (preview pagination & details), and gives both halves of a Live Photo pair one number.
    var counted = Plan(library, Make("", "{person}_{counter}"), "p1", "p2", "live");
    Require(counted[0].Files is [{ FileName: "Ada, Zoe, Buster_001.JPG" }]
        && !counted[0].FallbackName
        && counted[1].Files is [{ FileName: "002.JPG" }]
        && !counted[1].FallbackName
        && counted[2].Files is [{ FileName: "003.HEIC" }, { FileName: "003.MOV" }],
        $"Counter pads to 3 digits, trims missing person prefix cleanly, and shares number across pair: {Describe(counted)}.");

    var wideCounters = new ExportTemplateCounters(Enumerable.Range(1, 1_005).ToArray());
    Require(wideCounters.Width == 4 && wideCounters.TryGet(42, out var at42) && at42 == 42,
        $"Counter widens automatically to 4 digits for 1,000+ photos: width={wideCounters.Width}.");

    var previewIndex = new ExportPreviewIndex();
    previewIndex.Add(first);
    previewIndex.Add(second);
    previewIndex.Add(emptyBase);
    previewIndex.Add(missingFolder);
    previewIndex.Finish();
    Require(previewIndex.Naming == (1, 1, 1, 0),
        $"Preview index reports naming counts (duplicates=1, fallbackNames=1, fallbackFolders=1, shortened=0): {previewIndex.Naming}.");

    // Concurrency safety: shared ExportTemplateFolders instance planned concurrently on disjoint ordinals never races.
    var shared = Make("{file_name}/", "{file_name}");
    var ord1 = (int)library.OrdinalOf("minnex_item_p1");
    var ord2 = (int)library.OrdinalOf("minnex_item_p2");
    var t1 = Task.Run(() =>
    {
      for (var i = 0; i < 20; i++)
      {
        using var conn = PipelineSqlite.OpenRead(library.DatabasePath);
        var item = ExportPlanner.Plan(conn, new[] { ord1 }, 0, shared, CancellationToken.None).Single();
        Require(item.Files is [{ RelativeFolder: "IMG_1", FileName: "IMG_1.JPG" }], $"Concurrent batch 1 mismatch: {Describe(item.Files)}.");
      }
    });
    var t2 = Task.Run(() =>
    {
      for (var i = 0; i < 20; i++)
      {
        using var conn = PipelineSqlite.OpenRead(library.DatabasePath);
        var item = ExportPlanner.Plan(conn, new[] { ord2 }, 0, shared, CancellationToken.None).Single();
        Require(item.Files is [{ RelativeFolder: "IMG_2", FileName: "IMG_2.JPG" }], $"Concurrent batch 2 mismatch: {Describe(item.Files)}.");
      }
    });
    Task.WaitAll(t1, t2);
    Console.WriteLine("  Export template planner: all 30 fields, precisions, missing values, pairs, collisions, traversal refusals, and concurrency verified.");
  }

  private static void APairInTwoAlbumFoldersIsWrittenInEach()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("live", "phone/IMG_0008.HEIC");
    library.AddFile("clip", "phone/IMG_0008.MOV");
    Pair(library, "live", ("clip", "motion_clip"));
    library.Execute("UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_live';");
    Name(library, "live", "IMG_0008", "phone");
    var ordinal = (int)library.OrdinalOf("minnex_item_live");
    var albums = new ExportAlbums(
        new[] { new ExportAlbum("album_rome", "Rome", new[] { "Travel" }, "Travel/Rome"), new ExportAlbum("album_paris", "Paris", Array.Empty<string>(), "Paris") },
        new Dictionary<int, int[]> { [ordinal] = new[] { 0, 1 } });

    var each = Plan(library, new ExportAlbumFolders(albums, ExportSettings.EachAlbum), "live").Single();
    Require(each.Files.Select(file => (file.Seq, file.Role, file.RelativeFolder, file.FileName)).SequenceEqual(new[]
        {
          (0, ExportPlanner.VisualRole, "Travel/Rome", "IMG_0008.HEIC"),
          (1, ExportPlanner.PairRole, "Travel/Rome", "IMG_0008.MOV"),
          (2, ExportPlanner.VisualRole, "Paris", "IMG_0008.HEIC"),
          (3, ExportPlanner.PairRole, "Paris", "IMG_0008.MOV"),
        }) && each.Pair == ExportPlanner.LivePair && each.AlbumPositions.SequenceEqual(new[] { 0, 1 }),
        $"A Live Photo in two album folders writes its still and its clip in each, under one name: {Describe(each.Files)}.");

    var once = Plan(library, new ExportAlbumFolders(albums, ExportSettings.Once), "live").Single();
    Require(once.Files.Select(file => (file.Seq, file.RelativeFolder)).SequenceEqual(new[] { (0, "Travel/Rome"), (1, "Travel/Rome") }) && once.AlbumPositions.SequenceEqual(new[] { 0, 1 }),
        $"With once it writes the pair once, in the folder of its first album, and keeps both albums: {Describe(once.Files)}.");

    var none = Plan(library, new ExportAlbumFolders(new ExportAlbums(albums.Albums, new Dictionary<int, int[]>()), ExportSettings.EachAlbum), "live").Single();
    Require(none.Files.All(file => file.RelativeFolder.Length == 0) && none.Files.Count == 2 && none.AlbumPositions.Count == 0,
        $"A photo that no album holds is written to the root: {Describe(none.Files)}.");
  }

  private static void TheFolderAndNameAreThePhotosWithTheFilesOwnExtension()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("jpg", "2019/IMG_1.JPG");
    library.AddFile("readme", "2019/README");
    library.AddFile("hidden", "2019/.hidden");
    Name(library, "jpg", "IMG_1", "");
    Name(library, "readme", "README", "Trips/2019 Rome");
    Name(library, "hidden", "secret", "Trips/2019 Rome");

    var items = Plan(library, "jpg", "readme", "hidden");
    Require(items.Count == 3 && items.All(item => item.Ready && item.Files.Count == 1), $"Each photo writes one file: {Describe(items)}.");
    Require(items[0].Files[0] is { RelativeFolder: "", FileName: "IMG_1.JPG", Role: ExportPlanner.VisualRole, Seq: 0, FileCopyId: "file_copy_jpg", Bytes: 42_000 },
        $"A photo at the root goes to the root, with the extension of its file in its own letter case: {Describe(items)}.");
    Require(items[1].Files[0] is { RelativeFolder: "Trips/2019 Rome", FileName: "README" }, $"A file without an extension gives the photo's name alone: {Describe(items)}.");
    Require(items[2].Files[0] is { FileName: "secret" }, $"A name that starts with its only dot has no extension: {Describe(items)}.");
    Require(items.Select(item => item.ItemIndex).SequenceEqual(new[] { 0, 1, 2 }), "The photos are numbered in the order given.");
  }

  private static void BothHalvesOfAPairGoToOneFolderUnderOneName()
  {
    foreach (var (visualRole, partnerRole, visualName, partnerName, isRawPair) in new[]
    {
      ("still", "motion_clip", "IMG_0003.HEIC", "IMG_0003.MOV", false),
      ("motion_clip", "still", "IMG_0003.MOV", "IMG_0003.HEIC", false),
      ("processed_still", "raw_source", "DSC04126.JPG", "DSC04126.ARW", true),
      ("raw_source", "processed_still", "DSC04126.ARW", "DSC04126.JPG", true),
    })
    {
      using var library = new CopyStageTestLibrary();
      library.AddFile("visual", $"phone/{visualName}");
      library.AddFile("partner", $"phone/{partnerName}");
      Pair(library, "visual", ("partner", partnerRole));
      library.Execute("UPDATE file_copies SET capture_role = $role WHERE id = 'file_copy_visual';", ("$role", visualRole));
      Name(library, "visual", "Holiday", "2020/Summer");

      var defaultItem = Plan(library, "visual").Single();
      if (isRawPair)
      {
        Require(defaultItem.Files.Count == 1
            && defaultItem.Pair is null
            && defaultItem.Files[0] is { Seq: 0, Role: ExportPlanner.VisualRole, FileCopyId: "file_copy_visual", RelativeFolder: "2020/Summer" }
            && defaultItem.Files[0].FileName == "Holiday" + Path.GetExtension(visualName),
            $"By default, a {visualRole} RAW+JPEG pair exports only its visual copy: {Describe(defaultItem.Files)}.");
      }
      else
      {
        Require(defaultItem.Files.Count == 2
            && defaultItem.Pair == ExportPlanner.LivePair
            && defaultItem.Files[0] is { Seq: 0, Role: ExportPlanner.VisualRole, FileCopyId: "file_copy_visual", RelativeFolder: "2020/Summer" }
            && defaultItem.Files[1] is { Seq: 1, Role: ExportPlanner.PairRole, FileCopyId: "file_copy_partner", RelativeFolder: "2020/Summer" }
            && defaultItem.Files[0].FileName == "Holiday" + Path.GetExtension(visualName)
            && defaultItem.Files[1].FileName == "Holiday" + Path.GetExtension(partnerName),
            $"A Live Photo {visualRole} always writes its {partnerRole} beside it under the same name: {Describe(defaultItem.Files)}.");
      }

      var withRaw = Plan(library, ExportSourceFolders.Instance, new ExportPlanOptions(IncludeCompanionRaw: true), "visual").Single();
      Require(withRaw.Files.Count == 2
          && withRaw.Pair == (isRawPair ? ExportPlanner.RawJpegPair : ExportPlanner.LivePair)
          && withRaw.Files[0] is { Seq: 0, Role: ExportPlanner.VisualRole, FileCopyId: "file_copy_visual", RelativeFolder: "2020/Summer" }
          && withRaw.Files[1] is { Seq: 1, Role: ExportPlanner.PairRole, FileCopyId: "file_copy_partner", RelativeFolder: "2020/Summer" }
          && withRaw.Files[0].FileName == "Holiday" + Path.GetExtension(visualName)
          && withRaw.Files[1].FileName == "Holiday" + Path.GetExtension(partnerName),
          $"With IncludeCompanionRaw enabled, a {visualRole} writes its {partnerRole} beside it under the same name: {Describe(withRaw.Files)}.");
    }
  }

  private static void ThePairIsAPresentPartnerNotSetAsideAndSeenFirst()
  {
    using (var library = new CopyStageTestLibrary())
    {
      library.AddFile("live", "IMG_0003.HEIC");
      library.AddFile("gone", "IMG_0003.MOV");
      Pair(library, "live", ("gone", "motion_clip"));
      library.Execute("UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_live'; UPDATE file_copies SET state = 'missing' WHERE id = 'file_copy_gone';");
      Name(library, "live", "IMG_0003", "");
      Require(Plan(library, "live").Single().Files.Count == 1, "A partner that is not present writes no pair file.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      library.AddFile("live", "IMG_0003.HEIC");
      library.AddFile("a_aside", "a/IMG_0003.MOV");
      library.AddFile("b_kept", "b/IMG_0003.MOV");
      Pair(library, "live", ("a_aside", "motion_clip"), ("b_kept", "motion_clip"));
      library.Execute("""
          UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_live';
          INSERT INTO file_copy_intent (file_copy_id, set_aside) VALUES ('file_copy_a_aside', 1);
          """);
      Name(library, "live", "IMG_0003", "");
      Require(Plan(library, "live").Single().Files[1].FileCopyId == "file_copy_b_kept", "Of two present partners, the one not set aside is written.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      library.AddFile("live", "IMG_0003.HEIC");
      library.AddFile("later", "a/IMG_0003.MOV");
      library.AddFile("first", "b/IMG_0003.MOV");
      Pair(library, "live", ("later", "motion_clip"), ("first", "motion_clip"));
      library.Execute("""
          UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_live';
          UPDATE file_copies SET first_seen_at = '2026-01-02T00:00:00.000Z' WHERE id = 'file_copy_later';
          UPDATE file_copies SET first_seen_at = '2026-01-01T00:00:00.000Z' WHERE id = 'file_copy_first';
          """);
      Name(library, "live", "IMG_0003", "");
      Require(Plan(library, "live").Single().Files[1].FileCopyId == "file_copy_first", "Of two partners not set aside, the one seen first is written.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      library.AddFile("plain", "IMG_0004.JPG");
      library.AddFile("other", "IMG_0004.MOV");
      Pair(library, "plain", ("other", "motion_clip"));
      Name(library, "plain", "IMG_0004", "");
      Require(Plan(library, "plain").Single().Files.Count == 1, "A visual copy without a capture role writes no pair file.");
    }
  }

  private static void APhotoWithoutANameIsNotReadyAndAGonePhotoTakesNoNumber()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("named", "a.jpg");
    library.AddFile("unnamed", "b.jpg");
    library.AddFile("deleted", "c.jpg");
    library.AddFile("last", "d.jpg");
    Name(library, "named", "a", "");
    Name(library, "deleted", "c", "");
    Name(library, "last", "d", "");
    library.Execute("UPDATE minnex_items SET state = 'deleted' WHERE id = 'minnex_item_deleted';");

    var items = Plan(library, "named", "unnamed", "deleted", "last");
    Require(items.Select(item => item.MinnexItemId).SequenceEqual(new[] { "minnex_item_named", "minnex_item_unnamed", "minnex_item_last" }), $"A deleted photo gives no item: {Describe(items)}.");
    Require(items.Select(item => item.ItemIndex).SequenceEqual(new[] { 0, 1, 2 }), $"The numbers have no gap: {Describe(items)}.");
    Require(!items[1].Ready && items[1].Files.Count == 0, "A photo whose file name is not resolved yet is not ready and has no files.");
    Require(items[0].Ready && items[2].Ready, "The named photos are ready.");
  }

  private static void AFileCopyTheImportCouldNotReadIsNotWritten()
  {
    using (var library = new CopyStageTestLibrary())
    {
      library.AddFile("live", "IMG_0005.HEIC");
      library.AddFile("broken", "a/IMG_0005.MOV");
      library.AddFile("whole", "b/IMG_0005.MOV");
      Pair(library, "live", ("broken", "motion_clip"), ("whole", "motion_clip"));
      library.Execute("""
          UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_live';
          UPDATE file_copies SET first_seen_at = '2026-01-01T00:00:00.000Z' WHERE id = 'file_copy_broken';
          UPDATE file_copies SET first_seen_at = '2026-01-02T00:00:00.000Z' WHERE id = 'file_copy_whole';
          """);
      Damage(library, "broken");
      Name(library, "live", "IMG_0005", "");
      var files = Plan(library, "live").Single().Files;
      Require(files.Count == 2 && files[1].FileCopyId == "file_copy_whole", $"A partner the import could not read is passed over for one it could: {Describe(files)}.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      library.AddFile("live", "IMG_0006.HEIC");
      library.AddFile("clip", "IMG_0006.MOV");
      library.AddFile("plain", "IMG_0007.JPG");
      Pair(library, "live", ("clip", "motion_clip"));
      library.Execute("UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_live';");
      Damage(library, "live");
      Damage(library, "plain");
      Name(library, "live", "IMG_0006", "");
      Name(library, "plain", "IMG_0007", "");
      var items = Plan(library, "live", "plain");
      Require(items[0].Ready && items[0].Files.Count == 1 && items[0].Files[0] is { Seq: 1, Role: ExportPlanner.PairRole, FileCopyId: "file_copy_clip", FileName: "IMG_0006.MOV" },
          $"A visual copy the import could not read is not written; the other half of its pair is: {Describe(items)}.");
      Require(items[1].Ready && items[1].Files.Count == 0, $"A photo whose only file the import could not read is ready and writes no file: {Describe(items)}.");
    }
  }

  private static void EditedVersionsGoToThePhotosFolderAfterItsFiles()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("visual", "2019/IMG_1.JPG");
    library.AddFile("a_marked", "2019/IMG_1_edit.png");
    library.AddFile("b_stated", "2019/IMG_1_stated.JPG");
    library.AddFile("c_damaged", "2019/IMG_1_broken.JPG");
    AttachCopy(library, "visual", "a_marked");
    AttachCopy(library, "visual", "b_stated");
    AttachCopy(library, "visual", "c_damaged");
    var derivativeId = $"derivative_{new string('1', 32)}";
    library.Execute(
        """
        INSERT INTO file_copy_intent (file_copy_id, marked_edit) VALUES
          ('file_copy_a_marked', 1),
          ('file_copy_c_damaged', 1);
        INSERT INTO file_copy_version_statements (file_copy_id, source, revision_id, statement, original_file_copy_id, recorded_at)
        VALUES ('file_copy_b_stated', 'picasa_originals', 'file_copy_revision_b_stated', 'edited_version', 'file_copy_visual', '2026-01-01T00:00:00.000Z');
        INSERT INTO photo_derivatives (id, minnex_item_id, kind, recipe, generated, file_path, width, height, format, bytes, sha256, state, created_at, updated_at)
        VALUES ($derivative, 'minnex_item_visual', 'edit', '{"ops":[]}', 0, $file, 100, 100, 'png', 5120, $sha, 'active', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        """,
        ("$derivative", derivativeId),
        ("$file", $"minnex_item_visual/{derivativeId}.png"),
        ("$sha", new string('a', 64)));
    Damage(library, "c_damaged");
    Name(library, "visual", "IMG_1", "Trips");

    var enabled = Plan(library, ExportSourceFolders.Instance, new ExportPlanOptions(EditedVersions: true), "visual").Single();
    Require(enabled.Files.Count == 4
        && enabled.Files[0] is { Seq: 0, Role: ExportPlanner.VisualRole, FileCopyId: "file_copy_visual", DerivativeId: null, RelativeFolder: "Trips", FileName: "IMG_1.JPG" }
        && enabled.Files[1] is { Seq: 2, Role: ExportPlanner.EditedRole, FileCopyId: "file_copy_a_marked", DerivativeId: null, RelativeFolder: "Trips", FileName: "IMG_1.png" }
        && enabled.Files[2] is { Seq: 3, Role: ExportPlanner.EditedRole, FileCopyId: "file_copy_b_stated", DerivativeId: null, RelativeFolder: "Trips", FileName: "IMG_1.JPG" }
        && enabled.Files[3] is { Seq: 4, Role: ExportPlanner.EditedRole, FileCopyId: null, RelativeFolder: "Trips", FileName: "IMG_1.png", Bytes: 5120 }
        && enabled.Files[3].DerivativeId == derivativeId,
        $"With editedVersions true, visual then edited versions in order (excluding damaged copy): {Describe(enabled.Files)}.");

    var disabled = Plan(library, ExportSourceFolders.Instance, new ExportPlanOptions(EditedVersions: false), "visual").Single();
    Require(disabled.Files.Count == 1 && disabled.Files[0] is { Seq: 0, Role: ExportPlanner.VisualRole, FileCopyId: "file_copy_visual" },
        $"With editedVersions false, only the visual row is planned: {Describe(disabled.Files)}.");
  }

  private static void AnEditedVersionThatIsTheVisualCopyIsWrittenOnce()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("live", "2020/IMG_2.HEIC");
    library.AddFile("clip", "2020/IMG_2.MOV");
    Pair(library, "live", ("clip", "motion_clip"));
    library.Execute("""
        UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_live';
        INSERT INTO file_copy_intent (file_copy_id, marked_edit) VALUES
          ('file_copy_live', 1),
          ('file_copy_clip', 1);
        """);
    Name(library, "live", "IMG_2", "2020");

    var item = Plan(library, ExportSourceFolders.Instance, new ExportPlanOptions(EditedVersions: true), "live").Single();
    Require(item.Files.Count == 2
        && item.Files[0] is { Seq: 0, Role: ExportPlanner.VisualRole, FileCopyId: "file_copy_live" }
        && item.Files[1] is { Seq: 1, Role: ExportPlanner.PairRole, FileCopyId: "file_copy_clip" },
        $"Neither a visual copy nor a planned pair partner marked as edit emits a duplicate edited row: {Describe(item.Files)}.");
  }

  private static void AStudioVersionIsNotAnEditedVersion()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("photo", "2021/IMG_3.JPG");
    var studioId = $"derivative_{new string('2', 32)}";
    var deletedId = $"derivative_{new string('3', 32)}";
    library.Execute(
        """
        INSERT INTO photo_derivatives (id, minnex_item_id, kind, recipe, generated, file_path, width, height, format, bytes, sha256, state, created_at, updated_at) VALUES
          ($studio, 'minnex_item_photo', 'studio', '{}', 1, $studioFile, 100, 100, 'png', 2048, $sha, 'active', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
          ($deleted, 'minnex_item_photo', 'edit', '{"ops":[]}', 0, $deletedFile, 100, 100, 'png', 2048, $sha, 'deleted', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        """,
        ("$studio", studioId),
        ("$studioFile", $"minnex_item_photo/{studioId}.png"),
        ("$deleted", deletedId),
        ("$deletedFile", $"minnex_item_photo/{deletedId}.png"),
        ("$sha", new string('b', 64)));
    Name(library, "photo", "IMG_3", "2021");

    var item = Plan(library, ExportSourceFolders.Instance, new ExportPlanOptions(EditedVersions: true), "photo").Single();
    Require(item.Files.Count == 1 && item.Files[0].Role == ExportPlanner.VisualRole,
        $"Studio derivatives and deleted edit derivatives produce no edited row: {Describe(item.Files)}.");
  }

  private static void MissingAndSetAsideEditedVersionsArePlanned()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("visual", "2022/IMG_4.JPG");
    library.AddFile("a_missing", "2022/IMG_4_missing.JPG");
    library.AddFile("b_aside", "2022/IMG_4_aside.png");
    library.AddFile("c_still", "2022/IMG_4_still.HEIC");
    library.AddFile("d_clip", "2022/IMG_4_still.MOV");
    AttachCopy(library, "visual", "a_missing");
    AttachCopy(library, "visual", "b_aside");
    AttachCopy(library, "visual", "c_still");
    AttachCopy(library, "visual", "d_clip");
    library.Execute("""
        UPDATE file_copies SET state = 'missing' WHERE id = 'file_copy_a_missing';
        UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_c_still';
        UPDATE file_copies SET capture_role = 'motion_clip' WHERE id = 'file_copy_d_clip';
        INSERT INTO file_copy_intent (file_copy_id, set_aside, marked_edit) VALUES
          ('file_copy_a_missing', 0, 1),
          ('file_copy_b_aside', 1, 1),
          ('file_copy_c_still', 0, 1);
        """);
    Name(library, "visual", "IMG_4", "2022");

    var item = Plan(library, ExportSourceFolders.Instance, new ExportPlanOptions(EditedVersions: true), "visual").Single();
    Require(item.Files.Count == 4
        && item.Files[0] is { Seq: 0, Role: ExportPlanner.VisualRole, FileCopyId: "file_copy_visual" }
        && item.Files[1] is { Seq: 2, Role: ExportPlanner.EditedRole, FileCopyId: "file_copy_a_missing", FileName: "IMG_4.JPG" }
        && item.Files[2] is { Seq: 3, Role: ExportPlanner.EditedRole, FileCopyId: "file_copy_b_aside", FileName: "IMG_4.png" }
        && item.Files[3] is { Seq: 4, Role: ExportPlanner.EditedRole, FileCopyId: "file_copy_c_still", FileName: "IMG_4.HEIC" }
        && item.Pair is null,
        $"Missing and set-aside edited versions are planned, and an edited copy never expands a motion_clip pair: {Describe(item.Files)}.");
  }

  private static void EditedVersionsInMultipleAlbumFoldersKeepUniqueSeqs()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("live", "phone/IMG_8.HEIC");
    library.AddFile("clip", "phone/IMG_8.MOV");
    library.AddFile("edit", "phone/IMG_8_edit.JPG");
    Pair(library, "live", ("clip", "motion_clip"));
    AttachCopy(library, "live", "edit");
    library.Execute("""
        UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_live';
        INSERT INTO file_copy_intent (file_copy_id, marked_edit) VALUES ('file_copy_edit', 1);
        """);
    Name(library, "live", "IMG_8", "phone");

    var ordinal = (int)library.OrdinalOf("minnex_item_live");
    var albums = new ExportAlbums(
        new[]
        {
          new ExportAlbum("album_a", "Rome", new[] { "Travel" }, "Travel/Rome"),
          new ExportAlbum("album_b", "Paris", Array.Empty<string>(), "Paris"),
        },
        new Dictionary<int, int[]> { [ordinal] = new[] { 0, 1 } });
    var each = Plan(library, new ExportAlbumFolders(albums, ExportSettings.EachAlbum), new ExportPlanOptions(EditedVersions: true), "live").Single();
    Require(each.Files.Select(f => f.Seq).Distinct().Count() == 6
        && each.Files.Select(f => (f.Seq, f.Role, f.RelativeFolder, f.FileName)).SequenceEqual(new[]
        {
          (0, ExportPlanner.VisualRole, "Travel/Rome", "IMG_8.HEIC"),
          (1, ExportPlanner.PairRole, "Travel/Rome", "IMG_8.MOV"),
          (2, ExportPlanner.EditedRole, "Travel/Rome", "IMG_8.JPG"),
          (3, ExportPlanner.VisualRole, "Paris", "IMG_8.HEIC"),
          (4, ExportPlanner.PairRole, "Paris", "IMG_8.MOV"),
          (5, ExportPlanner.EditedRole, "Paris", "IMG_8.JPG"),
        }),
        $"Each album folder gets visual, pair, and edited rows with unique seq values: {Describe(each.Files)}.");

    var index = new ExportPreviewIndex();
    index.Add(each);
    index.Finish();
    // Media entries are at even indices (0, 2, 4, 6, 8, 10); sidecars at odd indices.
    var romeVisual = index.File(0);
    var romePair = index.File(2);
    var romeEdited = index.File(4);
    var parisEdited = index.File(10);
    Require(romeVisual is { Role: ExportPlanner.VisualRole, PairKind: ExportPlanner.LivePair, PartnerName: "IMG_8.MOV" }
        && romePair is { Role: ExportPlanner.PairRole, PairKind: ExportPlanner.LivePair, PartnerName: "IMG_8.HEIC" }
        && romeEdited is { Role: ExportPlanner.EditedRole, PairKind: null, PartnerName: null }
        && parisEdited is { Role: ExportPlanner.EditedRole, PairKind: null, PartnerName: null },
        $"Preview index tracks edited role explicitly and never pairs edited versions: {romeVisual}, {romePair}, {romeEdited}, {parisEdited}.");
  }

  private static void AttachCopy(CopyStageTestLibrary library, string targetKey, string copyKey) => library.Execute(
      """
      UPDATE file_copies SET minnex_item_id = $item WHERE id = $copy;
      DELETE FROM minnex_items WHERE id = $gone;
      UPDATE minnex_items SET file_copy_count = file_copy_count + 1 WHERE id = $item;
      """,
      ("$item", $"minnex_item_{targetKey}"),
      ("$copy", $"file_copy_{copyKey}"),
      ("$gone", $"minnex_item_{copyKey}"));

  /// <summary>Gives a file copy a newest revision the byte checks found damaged, as a changed file that came in cut short.</summary>
  private static void Damage(CopyStageTestLibrary library, string key) => library.Execute(
      """
      INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at, problem)
      SELECT 'file_copy_revision_damaged_' || $key, id, (SELECT MAX(seq) + 1 FROM file_copy_revisions WHERE file_copy_id = $copy), 'damaged', 10, 0, '2026-02-01T00:00:00.000Z', 'partial'
      FROM file_copies WHERE id = $copy;
      """,
      ("$key", key),
      ("$copy", $"file_copy_{key}"));

  private static List<ExportPlannedItem> Plan(CopyStageTestLibrary library, params string[] keys) => Plan(library, ExportSourceFolders.Instance, default, keys);

  private static List<ExportPlannedItem> Plan(CopyStageTestLibrary library, IExportFolders folders, params string[] keys) => Plan(library, folders, default, keys);

  private static List<ExportPlannedItem> Plan(CopyStageTestLibrary library, IExportFolders folders, ExportPlanOptions options, params string[] keys)
  {
    var ordinals = keys.Select(key => (int)library.OrdinalOf($"minnex_item_{key}")).ToArray();
    using var connection = PipelineSqlite.OpenRead(library.DatabasePath);
    return ExportPlanner.Plan(connection, ordinals, 0, folders, CancellationToken.None, options).ToList();
  }

  private static void Name(CopyStageTestLibrary library, string key, string fileName, string folder) => library.Execute(
      "UPDATE minnex_items SET file_name = $name, folder = $folder WHERE id = $id;",
      ("$name", fileName),
      ("$folder", folder),
      ("$id", $"minnex_item_{key}"));

  /// <summary>Makes the files of other photos files of one photo, as fusion joins the halves of a pair, with their roles.</summary>
  internal static void Pair(CopyStageTestLibrary library, string key, params (string Key, string Role)[] partners)
  {
    foreach (var (partner, role) in partners)
    {
      library.Execute(
          """
          UPDATE file_copies SET minnex_item_id = $item, capture_role = $role WHERE id = $copy;
          DELETE FROM minnex_items WHERE id = $gone;
          UPDATE minnex_items SET file_copy_count = file_copy_count + 1 WHERE id = $item;
          """,
          ("$item", $"minnex_item_{key}"),
          ("$role", role),
          ("$copy", $"file_copy_{partner}"),
          ("$gone", $"minnex_item_{partner}"));
    }
  }

  private static string Describe(IEnumerable<ExportPlannedItem> items) =>
      string.Join("; ", items.Select(item => $"{item.ItemIndex}:{item.MinnexItemId}:{item.Ready}:[{Describe(item.Files)}]"));

  private static string Describe(IEnumerable<ExportFileRow> files) =>
      string.Join(", ", files.Select(file => $"{file.Seq}/{file.Role}/{file.FileCopyId}/{file.RelativeFolder}/{file.FileName}/{file.Bytes}"));

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
