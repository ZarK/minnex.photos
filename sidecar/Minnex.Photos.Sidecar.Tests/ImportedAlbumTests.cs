using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// Verifies <c>albums.importFromSources</c> (off by default), <see cref="GoogleTakeoutAlbums"/>,
/// <see cref="ImportedAlbums"/> retroactive SQLite materialization without re-reading source files,
/// <c>albums.removeImported</c> preservation of photos, user-created albums, and user-edited imported albums,
/// undo/reactivation semantics, and strict bounds/encoding/cancellation validation on Takeout <c>metadata.json</c>.
/// </summary>
internal static class ImportedAlbumTests
{
  private const string CorpusJpegA = "standard/photos/coco_2017/val2017/000000540502.jpg";
  private const string CorpusJpegB = "standard/photos/coco_2017/val2017/000000350148.jpg";
  private const string CorpusJpegC = "extended-formats/photos/burkardt_data/jpg/underwater_bmx.jpg";
  private const string CorpusJpegD = "extended-formats/photos/twelvemonkeys/imageio/imageio-jpeg/src/test/resources/jpeg/exif-rgb-thumbnail-sony-d700.jpg";
  private const string CorpusJpegE = "extended-formats/photos/twelvemonkeys/imageio/imageio-jpeg/src/test/resources/jpeg/gray-sample.jpg";

  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    TestResources.RequireCorpus(repoRoot, "extended-formats");

    TakeoutPathResolutionCoversAllImportDepthsAndExclusions();
    TakeoutMetadataParserValidatesEncodingShapeBoundsAndCancellation();
    LegacyAlbumTablesMigrateSourcesAndPreserveRows();
    await GoalFolder.UseAsync("imported-albums-lifecycle", root => DefaultOffRetroactiveMaterializeAndUndoableCleanupAsync(repoRoot, root));
    await GoalFolder.UseAsync("imported-albums-preimport-toggle", root => PreImportToggleOnAddPhotosCreatesAlbumsDuringImportAsync(repoRoot, root));
    Console.WriteLine("Imported album tests passed.");
  }

  private static void TakeoutPathResolutionCoversAllImportDepthsAndExclusions()
  {
    // 1. Imported above Takeout root
    var way1 = GoogleTakeoutAlbums.Locate(
        Array.Empty<string>(),
        "Exports",
        "Takeout/Google Photos/Summer Trip/IMG_001.jpg",
        null,
        "sf_1",
        ignoresCase: true);
    Require(way1 is { FolderName: "Summer Trip", RelativeFolder: "Takeout/Google Photos/Summer Trip" }, "Locates Takeout album under Exports/Takeout/Google Photos.");

    // 2. Imported at Takeout root
    var way2 = GoogleTakeoutAlbums.Locate(
        new[] { "Exports" },
        "Takeout",
        "Google Photos/Summer Trip/IMG_001.jpg",
        null,
        "sf_2",
        ignoresCase: true);
    Require(way2 is { FolderName: "Summer Trip", RelativeFolder: "Google Photos/Summer Trip" }, "Locates Takeout album under Takeout/Google Photos.");

    // 3. Imported at Google Photos root
    var way3 = GoogleTakeoutAlbums.Locate(
        new[] { "Takeout", "Exports" },
        "Google Photos",
        "Summer Trip/IMG_001.jpg",
        null,
        "sf_3",
        ignoresCase: true);
    Require(way3 is { FolderName: "Summer Trip", RelativeFolder: "Summer Trip" }, "Locates Takeout album when source folder root is Google Photos.");

    // 4. Imported directly at the album folder inside Google Photos (parent_folder_names nearest-first)
    var way4 = GoogleTakeoutAlbums.Locate(
        new[] { "Google Photos", "Takeout" },
        "Summer Trip",
        "IMG_001.jpg",
        "/tmp/export/Google Photos/Summer Trip",
        "sf_4",
        ignoresCase: true);
    Require(way4 is { FolderName: "Summer Trip", RelativeFolder: "", MetadataPath: not null }, "Locates Takeout album when source folder root is the album folder under Google Photos.");

    // 4b. Imported inside a nested subfolder below Google Photos/<album>: locates album folder name without reading metadata.json above sourceFolderRoot
    var wayAboveRoot = GoogleTakeoutAlbums.Locate(
        new[] { "Summer Trip", "Google Photos", "Takeout" },
        "Day 1",
        "IMG_001.jpg",
        "/tmp/export/Google Photos/Summer Trip/Day 1",
        "sf_4b",
        ignoresCase: true);
    Require(
        wayAboveRoot is { FolderName: "Summer Trip", MetadataPath: null },
        "When Google Photos/<album> is above the selected source folder root, MetadataPath is null so no file outside the selected folder is read.");

    // 5. Negative exclusions: automatic chronological folders, system folders, direct root file, and non-Takeout folders
    foreach (var excluded in new[]
    {
      "Google Photos/Photos from 2019/IMG_1.jpg",
      "Google Photos/photos from 1998/IMG_1.jpg",
      "Google Photos/Trash/IMG_1.jpg",
      "Google Photos/Bin/IMG_1.jpg",
      "Google Photos/Archive/IMG_1.jpg",
      "Google Photos/Untitled/IMG_1.jpg",
      "Google Photos/Failed Videos/VID_1.mp4",
      "Google Photos/Locked Folder/IMG_1.jpg",
      "Google Photos/.picasaoriginals/IMG_1.jpg",
      "Google Photos/IMG_0412.jpg",
      "Regular Folder/Summer Trip/IMG_1.jpg",
    })
    {
      Require(
          GoogleTakeoutAlbums.Locate(Array.Empty<string>(), "Takeout", excluded, null, "sf_neg", ignoresCase: true) is null,
          $"Expected Takeout locator to exclude '{excluded}'.");
    }

    Require(!GoogleTakeoutAlbums.IsFallbackAlbumFolderName("2019"), "Bare 4-digit year folder is excluded as fallback album name.");
    Require(!GoogleTakeoutAlbums.IsFallbackAlbumFolderName("2019-06-15"), "Bare ISO date folder is excluded as fallback album name.");
    Require(GoogleTakeoutAlbums.IsFallbackAlbumFolderName("2019-06 Rome Trip"), "Descriptive dated folder name is kept as fallback album name.");
  }

  private static void TakeoutMetadataParserValidatesEncodingShapeBoundsAndCancellation()
  {
    var tempDir = Path.Combine(Path.GetTempPath(), "minnex.photos", "takeout-meta-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDir);
    try
    {
      // Missing file -> Absent
      var missing = GoogleTakeoutAlbums.ReadMetadataFile(Path.Combine(tempDir, "missing.json"), CancellationToken.None);
      Require(missing.State == TakeoutMetadataState.Absent, "Missing metadata.json yields Absent.");

      // Valid UTF-8 with emoji, accents, and directional isolates
      var validPath = Path.Combine(tempDir, "valid.json");
      File.WriteAllText(validPath, """{"title":"  Frühstück in Rømø ☀️ 東京  ","description":"","access":"protected"}""", Encoding.UTF8);
      var valid = GoogleTakeoutAlbums.ReadMetadataFile(validPath, CancellationToken.None);
      Require(valid is { State: TakeoutMetadataState.Valid, Title: "Frühstück in Rømø ☀️ 東京" }, $"Expected UTF-8 title preserved; got {valid.Title}.");

      // Grapheme- and surrogate-pair-safe shortening at MaxNameLength boundary (astral emoji + variation selector straddling index 199..200)
      foreach (var cluster in new[] { "🌅", "☀️" })
      {
        var boundaryTitle = new string('a', IntentAlbumCommands.MaxNameLength - 1) + cluster + "extra";
        var boundaryPath = Path.Combine(tempDir, "boundary.json");
        File.WriteAllText(boundaryPath, JsonSerializer.Serialize(new { title = boundaryTitle }), Encoding.UTF8);
        var shortened = GoogleTakeoutAlbums.ReadMetadataFile(boundaryPath, CancellationToken.None);
        Require(
            shortened.State == TakeoutMetadataState.Valid
                && shortened.Title is { Length: IntentAlbumCommands.MaxNameLength - 1 }
                && !char.IsSurrogate(shortened.Title[^1]),
            $"Shortening at MaxNameLength never splits grapheme or UTF-16 surrogate pair '{cluster}'.");
      }

      // Malformed JSON -> Malformed (never coerced to empty title or Absent)
      var malformedPath = Path.Combine(tempDir, "malformed.json");
      File.WriteAllText(malformedPath, "{not-valid-json");
      Require(GoogleTakeoutAlbums.ReadMetadataFile(malformedPath, CancellationToken.None).State == TakeoutMetadataState.Malformed, "Malformed JSON fails with Malformed.");

      // Invalid UTF-8 bytes -> Malformed
      var badUtf8Path = Path.Combine(tempDir, "bad-utf8.json");
      File.WriteAllBytes(badUtf8Path, new byte[] { 0x7B, 0x22, 0x74, 0x22, 0x3A, 0xFF, 0xFE, 0x7D });
      Require(GoogleTakeoutAlbums.ReadMetadataFile(badUtf8Path, CancellationToken.None).State == TakeoutMetadataState.Malformed, "Invalid UTF-8 fails with Malformed.");

      // Invalid shapes: array, empty title, whitespace title, numeric title, per-photo Takeout JSON
      foreach (var (name, payload) in new[]
      {
        ("array.json", "[\"not-an-object\"]"),
        ("missing-title.json", """{"description":"no title"}"""),
        ("empty-title.json", """{"title":"   "}"""),
        ("numeric-title.json", """{"title":42}"""),
        ("per-photo.json", """{"title":"IMG_0001.jpg","photoTakenTime":{"timestamp":"1560609120"}}"""),
      })
      {
        var shapePath = Path.Combine(tempDir, name);
        File.WriteAllText(shapePath, payload, Encoding.UTF8);
        var outcome = GoogleTakeoutAlbums.ReadMetadataFile(shapePath, CancellationToken.None);
        Require(outcome.State == TakeoutMetadataState.InvalidShape && outcome.Title is null, $"Invalid shape '{name}' must not manufacture a title; got {outcome.State}.");
      }

      // Byte budget exhausted -> Oversized (never truncated!)
      var oversizedPath = Path.Combine(tempDir, "oversized.json");
      File.WriteAllText(oversizedPath, "{\"title\":\"" + new string('x', 512) + "\"}", Encoding.UTF8);
      var oversized = GoogleTakeoutAlbums.ReadMetadataFile(oversizedPath, CancellationToken.None, maxBytes: 128);
      Require(oversized.State == TakeoutMetadataState.Oversized && oversized.Title is null, "Exceeding maxBytes fails with Oversized rather than truncating.");

      // Cancellation propagated -> throws OperationCanceledException
      using var cancelled = new CancellationTokenSource();
      cancelled.Cancel();
      var threwCancel = false;
      try
      {
        GoogleTakeoutAlbums.ReadMetadataFile(validPath, cancelled.Token);
      }
      catch (OperationCanceledException)
      {
        threwCancel = true;
      }

      Require(threwCancel, "Cancelled token terminates ReadMetadataFile with OperationCanceledException.");
    }
    finally
    {
      Directory.Delete(tempDir, recursive: true);
    }
  }

  private static void LegacyAlbumTablesMigrateSourcesAndPreserveRows()
  {
    using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        CREATE TABLE album_folders (
            id TEXT PRIMARY KEY,
            name TEXT,
            parent_id TEXT,
            position INTEGER,
            state TEXT CHECK (state IS NULL OR state IN ('active', 'deleted')),
            source TEXT CHECK (source IS NULL OR source IN ('apple_photos')),
            apple_uuid TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        CREATE UNIQUE INDEX idx_album_folders_apple_uuid ON album_folders(apple_uuid) WHERE apple_uuid IS NOT NULL;
        CREATE TABLE albums (
            id TEXT PRIMARY KEY,
            name TEXT,
            folder_id TEXT,
            position INTEGER,
            kind TEXT CHECK (kind IS NULL OR kind IN ('smart', 'fixed')),
            query TEXT CHECK (query IS NULL OR json_valid(query)),
            group_by TEXT,
            layout TEXT,
            sort TEXT,
            state TEXT CHECK (state IS NULL OR state IN ('active', 'deleted')),
            source TEXT CHECK (source IS NULL OR source IN ('apple_photos')),
            apple_uuid TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        CREATE UNIQUE INDEX idx_albums_apple_uuid ON albums(apple_uuid) WHERE apple_uuid IS NOT NULL;
        CREATE TABLE album_items (
            album_id TEXT NOT NULL,
            minnex_item_id TEXT NOT NULL,
            added_at TEXT NOT NULL,
            added_from TEXT NOT NULL CHECK (added_from IN ('save_form', 'selection_bar', 'apple_photos', 'sidecar')),
            change_id TEXT NOT NULL,
            PRIMARY KEY (album_id, minnex_item_id)
        ) WITHOUT ROWID;
        INSERT INTO album_folders (id, name, state, source, apple_uuid, created_at, updated_at)
        VALUES ('folder_1', 'Trips', 'active', 'apple_photos', 'uuid-folder-1', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO albums (id, name, folder_id, kind, state, source, apple_uuid, created_at, updated_at)
        VALUES ('album_1', 'Holiday', 'folder_1', 'fixed', 'active', 'apple_photos', 'uuid-album-1', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO album_items (album_id, minnex_item_id, added_at, added_from, change_id)
        VALUES ('album_1', 'item_1', '2026-01-01T00:00:00Z', 'apple_photos', 'chg_1');
        """;
    command.ExecuteNonQuery();

    LibrarySchema.Apply(command);

    command.CommandText = "SELECT COUNT(*) FROM album_folders WHERE id = 'folder_1' AND apple_uuid = 'uuid-folder-1';";
    Require(Convert.ToInt64(command.ExecuteScalar()) == 1, "Legacy album_folders row survived source migration.");
    command.CommandText = "SELECT COUNT(*) FROM albums WHERE id = 'album_1' AND apple_uuid = 'uuid-album-1';";
    Require(Convert.ToInt64(command.ExecuteScalar()) == 1, "Legacy albums row survived source migration.");
    command.CommandText = "SELECT COUNT(*) FROM album_items WHERE album_id = 'album_1' AND minnex_item_id = 'item_1';";
    Require(Convert.ToInt64(command.ExecuteScalar()) == 1, "Legacy album_items WITHOUT ROWID membership survived source migration.");
    command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name IN ('idx_albums_apple_uuid', 'idx_album_folders_apple_uuid', 'idx_album_items_item');";
    Require(Convert.ToInt64(command.ExecuteScalar()) == 3, "Album indexes are preserved after AddImportedAlbumSources.");

    command.CommandText = """
        INSERT INTO album_folders (id, name, state, source, created_at, updated_at)
        VALUES ('folder_sidecar', 'Travel', 'active', 'sidecar', '2026-01-02T00:00:00Z', '2026-01-02T00:00:00Z');
        INSERT INTO albums (id, name, kind, state, source, created_at, updated_at)
        VALUES ('album_takeout', 'Summer', 'fixed', 'active', 'google_takeout', '2026-01-02T00:00:00Z', '2026-01-02T00:00:00Z');
        INSERT INTO album_items (album_id, minnex_item_id, added_at, added_from, change_id)
        VALUES ('album_takeout', 'item_2', '2026-01-02T00:00:00Z', 'google_takeout', 'chg_2');
        """;
    command.ExecuteNonQuery();
  }

  private static async Task<bool> DefaultOffRetroactiveMaterializeAndUndoableCleanupAsync(string repoRoot, string root)
  {
    var photosRoot = EngineImportLibrary.PhotosOf(root);
    StageAllThreeSources(repoRoot, photosRoot);

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);

    // 1. Default setting is false.
    var settingsBefore = await GetJsonAsync(engine, "/api/app/settings");
    Require(
        settingsBefore["library"]![IntentSettings.ImportAlbums]!["value"]!.GetValue<bool>() == false
            && settingsBefore["library"]![IntentSettings.ImportAlbums]!["isDefault"]!.GetValue<bool>(),
        "albums.importFromSources defaults to false.");

    // 2. Import with setting off: zero albums created, while all underlying SQLite metadata is persisted.
    var job = await engine.ImportAsync(photosRoot);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));

    var totalPhotos = engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';");
    Require(totalPhotos == 9, $"Expected 9 distinct imported photos across 10 staged files (1 Takeout duplicate pair); got {totalPhotos}.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM albums;") == 0
            && engine.Scalar("SELECT COUNT(*) FROM album_folders;") == 0
            && engine.Scalar("SELECT COUNT(*) FROM album_items;") == 0,
        "Importing with albums.importFromSources = false creates zero albums, folders, or memberships.");
    Require(engine.Scalar("SELECT COUNT(*) FROM item_apple_records;") == 1, "Apple Photos osxphotos record is persisted in SQLite while album import is off.");
    Require(engine.Scalar("SELECT COUNT(*) FROM takeout_album_folders WHERE status = 'valid' AND title = 'Summer in Italy ☀️';") == 1, "Valid Takeout album metadata.json is persisted in SQLite while album import is off.");
    Require(engine.Scalar("SELECT COUNT(*) FROM takeout_album_folders WHERE status = 'invalid';") == 1, "Malformed Takeout album metadata.json is recorded with invalid status.");
    var storedTakeoutError = engine.Text("SELECT error FROM takeout_album_folders WHERE status = 'invalid';") ?? string.Empty;
    Require(
        storedTakeoutError.Contains("Google Photos/Corrupt Album/metadata.json", StringComparison.Ordinal)
            && !storedTakeoutError.Contains(photosRoot, StringComparison.OrdinalIgnoreCase),
        $"takeout_album_folders.error omits absolute local filesystem paths: {storedTakeoutError}");
    var corruptWarningDoc = engine.Text("SELECT json(doc) FROM file_evidence WHERE json(doc) LIKE '%takeout_album_metadata_invalid%';") ?? string.Empty;
    Require(
        corruptWarningDoc.Length > 0 && !corruptWarningDoc.Contains(photosRoot, StringComparison.OrdinalIgnoreCase),
        "Extraction persists takeout_album_metadata_invalid warning in file_evidence without absolute host paths.");
    Require(engine.Scalar("SELECT COUNT(*) FROM file_evidence WHERE json(doc) LIKE '%CollectionURI%';") == 1, "XMP CollectionURI evidence is persisted in SQLite while album import is off.");

    // 3. Delete source media folder from disk before turning the setting on to prove zero source-file re-reads!
    Directory.Delete(photosRoot, recursive: true);
    Require(!Directory.Exists(photosRoot), "Source folder removed before retroactive materialization.");

    // Create a user-created album before enabling imported albums.
    var onePhotoId = engine.Text("SELECT id FROM minnex_items WHERE state = 'active' ORDER BY ordinal LIMIT 1;")!;
    var userAlbumResp = await PostIntentAsync(engine, "albums.create", Array.Empty<string>(), new
    {
      name = "My Favorites",
      kind = "fixed",
      minnexItemIds = new[] { onePhotoId },
    });
    var userAlbumId = userAlbumResp["created"]!["albumId"]!.GetValue<string>();

    // 4. Turn albums.importFromSources ON retroactively in Settings: materializes Apple, Takeout, and XMP albums from SQLite!
    await PostIntentAsync(engine, "settings.set", Array.Empty<string>(), new
    {
      key = IntentSettings.ImportAlbums,
      value = true,
    }, surface: "settings");

    // Expected active albums:
    // - User: "My Favorites" (source = null)
    // - Apple Photos (wedding.jpg.osxphotos.json): "2018-10 - Sponsion, Museum, Frühstück, Römermuseum" & "I have a deleted twin" (source = apple_photos)
    // - Google Takeout: "Summer in Italy ☀️" (from metadata.json) & "Family Favorites" (from folder name) (source = google_takeout)
    //   Excluded: Photos from 2019, Trash, Bin, Archive, 2019, and Corrupt Album (malformed metadata.json)
    // - XMP Sidecar: "Rome" inside folder "Travel" (source = sidecar)
    var activeBySource = engine.Text(
        "SELECT group_concat(name || ':' || COALESCE(source, 'user'), '|') FROM (SELECT name, source FROM albums WHERE state = 'active' ORDER BY COALESCE(source, 'user'), name);") ?? string.Empty;
    Require(
        activeBySource == "AlbumInFolder:apple_photos|I have a deleted twin:apple_photos|Family Favorites:google_takeout|Summer in Italy ☀️:google_takeout|Rome:sidecar|My Favorites:user",
        $"Retroactive materialization created exact expected albums from SQLite without reading disk: {activeBySource}");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM album_folders WHERE state = 'active' AND name = 'Travel' AND source = 'sidecar';") == 1,
        "XMP sidecar folder Travel was materialized with source = 'sidecar'.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE has_user_intent = 1;") == 1,
        "Only the photo manually added to the user-created album has has_user_intent = 1; engine-materialized memberships do not mark user intent.");

    // Idempotency: enabling again creates zero duplicates or extra change sets.
    var changeSetsBeforeRepeat = engine.Scalar("SELECT COUNT(*) FROM intent_change_sets;");
    await PostIntentAsync(engine, "settings.set", Array.Empty<string>(), new
    {
      key = IntentSettings.ImportAlbums,
      value = true,
    }, surface: "settings");
    Require(engine.Scalar("SELECT COUNT(*) FROM intent_change_sets;") == changeSetsBeforeRepeat, "Re-setting albums.importFromSources = true is a no-op.");

    // 5. Modify one imported album ("Family Favorites" -> "Edited Family Favorites") so it counts as user-modified.
    var familyAlbumId = engine.Text("SELECT id FROM albums WHERE name = 'Family Favorites' AND state = 'active';")!;
    await PostIntentAsync(engine, "albums.update", new[] { familyAlbumId }, new { name = "Edited Family Favorites" });

    var albumsJson = await GetJsonAsync(engine, "/api/app/albums");
    Require(
        albumsJson["importedRemovableCount"]!.GetValue<int>() == 4
            && albumsJson["importedModifiedCount"]!.GetValue<int>() == 1,
        $"GET /api/app/albums reports 4 removable and 1 user-modified imported album: {albumsJson.ToJsonString()}");

    // 6. Remove unmodified imported albums: preserves photos, user-created "My Favorites", and user-modified "Edited Family Favorites".
    var removeResp = await PostIntentAsync(engine, "albums.removeImported", Array.Empty<string>(), new { }, surface: "settings");
    var removeChangeSetId = removeResp["changeSetId"]!.GetValue<string>();
    Require(removeResp["created"]!["removedAlbums"]!.GetValue<int>() == 4, "Removed the 4 unmodified auto-imported albums.");
    Require(removeResp["created"]!["removedFolders"]!.GetValue<int>() == 3, "Removed the now-empty Apple folder hierarchy (Folder1 > SubFolder2) and sidecar folder Travel.");
    Require(removeResp["created"]!["keptModifiedAlbums"]!.GetValue<int>() == 1, "Preserved the 1 user-modified imported album.");

    var remainingAlbums = engine.Text(
        "SELECT group_concat(name || ':' || COALESCE(source, 'user'), '|') FROM (SELECT name, source FROM albums WHERE state = 'active' ORDER BY name);") ?? string.Empty;
    Require(
        remainingAlbums == "Edited Family Favorites:google_takeout|My Favorites:user",
        $"Only user-created and user-modified albums remain active after removeImported: {remainingAlbums}");
    Require(engine.Scalar("SELECT COUNT(*) FROM album_folders WHERE state = 'active';") == 0, "Empty auto-imported folders were cleaned up.");
    Require(engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == totalPhotos, "Zero photos were removed from the library.");
    Require(engine.Scalar("SELECT COUNT(*) FROM album_items WHERE album_id = $id;", ("$id", userAlbumId)) == 1, "User-created album memberships remain intact.");

    // 7. Undo restores all 4 removed imported albums and the Travel folder!
    await PostIntentAsync(engine, "undo", Array.Empty<string>(), new { changeSetId = removeChangeSetId }, surface: "settings");
    Require(engine.Scalar("SELECT COUNT(*) FROM albums WHERE state = 'active';") == 6, "Undoing albums.removeImported restores all removed imported albums.");
    Require(engine.Scalar("SELECT COUNT(*) FROM album_folders WHERE state = 'active' AND name = 'Travel';") == 1, "Undoing albums.removeImported restores the Travel folder.");

    // 8. Remove again, turn setting off, then turn setting back on: bulk-removed albums reactivate cleanly without duplicate rows!
    await PostIntentAsync(engine, "albums.removeImported", Array.Empty<string>(), new { }, surface: "settings");
    await PostIntentAsync(engine, "settings.set", Array.Empty<string>(), new { key = IntentSettings.ImportAlbums, value = false }, surface: "settings");
    var totalAlbumRowsBeforeReactivate = engine.Scalar("SELECT COUNT(*) FROM albums;");
    await PostIntentAsync(engine, "settings.set", Array.Empty<string>(), new { key = IntentSettings.ImportAlbums, value = true }, surface: "settings");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM albums WHERE state = 'active';") == 6
            && engine.Scalar("SELECT COUNT(*) FROM albums;") == totalAlbumRowsBeforeReactivate,
        "Re-enabling albums.importFromSources reactivates bulk-removed albums in place without creating duplicate rows.");

    return true;
  }

  private static async Task<bool> PreImportToggleOnAddPhotosCreatesAlbumsDuringImportAsync(string repoRoot, string root)
  {
    var photosRoot = EngineImportLibrary.PhotosOf(root);
    StageAllThreeSources(repoRoot, photosRoot);

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    using var startResp = await engine.Http.PostAsJsonAsync("/api/app/imports", new
    {
      folders = new[] { photosRoot },
      online = false,
      importAlbums = true,
      speed = "normal",
    });
    Require(startResp.IsSuccessStatusCode, $"POST /api/app/imports with importAlbums=true should succeed; got {(int)startResp.StatusCode}.");
    var started = JsonNode.Parse(await startResp.Content.ReadAsStringAsync())!;
    var jobId = started["jobId"]!.GetValue<string>();
    await engine.WatchAsync(jobId, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));

    var settingsAfter = await GetJsonAsync(engine, "/api/app/settings");
    Require(settingsAfter["library"]![IntentSettings.ImportAlbums]!["value"]!.GetValue<bool>(), "importAlbums=true updates albums.importFromSources to true.");
    Require(engine.Text("SELECT surface FROM intent_change_sets WHERE command = 'settings.set' LIMIT 1;") == "import", "Setting change is recorded on the import surface.");

    var activeBySource = engine.Text(
        "SELECT group_concat(name || ':' || source, '|') FROM (SELECT name, source FROM albums WHERE state = 'active' ORDER BY source, name);") ?? string.Empty;
    Require(
        activeBySource == "AlbumInFolder:apple_photos|I have a deleted twin:apple_photos|Family Favorites:google_takeout|Summer in Italy ☀️:google_takeout|Rome:sidecar",
        $"Import with importAlbums=true materialized Apple, Takeout, and XMP albums during FuseMetadata: {activeBySource}");
    return true;
  }

  private static void StageAllThreeSources(string repoRoot, string photosRoot)
  {
    // 1. Apple Photos osxphotos export
    var appleDir = Path.Combine(photosRoot, "AppleExport");
    Directory.CreateDirectory(appleDir);
    var applePhoto = Path.Combine(appleDir, "wedding.jpg");
    CopyCorpus(repoRoot, CorpusJpegA, applePhoto);
    File.Copy(
        Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "osxphotos", "real-26.1", "wedding.jpg.osxphotos.json"),
        applePhoto + ".osxphotos.json",
        overwrite: true);

    // 2. Google Takeout export:
    //    - Valid metadata.json album ("Summer in Italy ☀️")
    //    - Folder-name album without metadata.json ("Family Favorites")
    //    - Automatic/system folders ("Photos from 2019", "Trash", "Bin", "Archive", "2019") -> must create 0 albums
    //    - Malformed metadata.json album ("Corrupt Album") -> must warn and create 0 albums
    var googlePhotosDir = Path.Combine(photosRoot, "Takeout", "Google Photos");
    var summerDir = Path.Combine(googlePhotosDir, "Summer Trip");
    Directory.CreateDirectory(summerDir);
    CopyCorpus(repoRoot, CorpusJpegB, Path.Combine(summerDir, "IMG_1001.jpg"));
    File.WriteAllText(
        Path.Combine(summerDir, "metadata.json"),
        """{"title":"Summer in Italy ☀️","description":"Trip album","access":"protected"}""",
        Encoding.UTF8);

    var familyDir = Path.Combine(googlePhotosDir, "Family Favorites");
    Directory.CreateDirectory(familyDir);
    CopyCorpus(repoRoot, CorpusJpegC, Path.Combine(familyDir, "IMG_1002.jpg"));

    // Duplicate of IMG_1001.jpg in "Photos from 2019" plus distinct photos in system/year folders
    var yearBucketDir = Path.Combine(googlePhotosDir, "Photos from 2019");
    Directory.CreateDirectory(yearBucketDir);
    CopyCorpus(repoRoot, CorpusJpegB, Path.Combine(yearBucketDir, "IMG_1001.jpg"));
    CopyCorpus(repoRoot, CorpusJpegD, Path.Combine(yearBucketDir, "IMG_1003.jpg"));

    foreach (var (folder, corpus, fileName) in new[]
    {
      ("Trash", CorpusJpegE, "trashed.jpg"),
      ("Bin", "extended-formats/photos/wikimedia_commons/webp/barrier_guard_railing.webp", "binned.webp"),
      ("Archive", "extended-formats/photos/wikimedia_commons/webp/salemilese.webp", "archived.webp"),
      ("2020", CorpusJpegB, "year_only.jpg"),
      ("Untitled", CorpusJpegB, "untitled_folder.jpg"),
    })
    {
      var dir = Path.Combine(googlePhotosDir, folder);
      Directory.CreateDirectory(dir);
      CopyCorpus(repoRoot, corpus, Path.Combine(dir, fileName));
    }

    var corruptDir = Path.Combine(googlePhotosDir, "Corrupt Album");
    Directory.CreateDirectory(corruptDir);
    CopyCorpus(repoRoot, "extended-formats/photos/twelvemonkeys/imageio/imageio-jpeg/src/test/resources/jpeg/cmyk-sample.jpg", Path.Combine(corruptDir, "corrupt.jpg"));
    File.WriteAllText(Path.Combine(corruptDir, "metadata.json"), "{broken-json", Encoding.UTF8);

    // 3. Minnex XMP sidecar export
    var xmpDir = Path.Combine(photosRoot, "XmpExport");
    Directory.CreateDirectory(xmpDir);
    var xmpPhoto = Path.Combine(xmpDir, "rome.jpg");
    CopyCorpus(repoRoot, "extended-formats/photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.JPG", xmpPhoto);
    File.WriteAllText(
        xmpPhoto + ".xmp",
        """
        <?xpacket begin="﻿" id="W5M0MpCehiHzreSzNTczkc9d"?>
        <x:xmpmeta xmlns:x="adobe:ns:meta/">
         <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
          <rdf:Description rdf:about=""
            xmlns:mwg-coll="http://www.metadataworkinggroup.com/schemas/collections/">
           <mwg-coll:Collections>
            <rdf:Bag>
             <rdf:li rdf:parseType="Resource">
              <mwg-coll:CollectionName>Travel / Rome</mwg-coll:CollectionName>
              <mwg-coll:CollectionURI>minnex-photos:album/Travel/Rome</mwg-coll:CollectionURI>
             </rdf:li>
            </rdf:Bag>
           </mwg-coll:Collections>
          </rdf:Description>
         </rdf:RDF>
        </x:xmpmeta>
        <?xpacket end="w"?>
        """,
        Encoding.UTF8);
  }

  private static void CopyCorpus(string repoRoot, string corpusRelativePath, string destinationPath)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
    var sourcePath = Path.Combine(repoRoot, "testdata", "corpora", corpusRelativePath.Replace('/', Path.DirectorySeparatorChar));
    File.Copy(sourcePath, destinationPath, overwrite: true);
  }

  private static async Task<JsonNode> GetJsonAsync(EngineImportLibrary engine, string path)
  {
    using var response = await engine.Http.GetAsync(path);
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"GET {path} failed with {(int)response.StatusCode}: {body}");
    return JsonNode.Parse(body)!;
  }

  private static async Task<JsonNode> PostIntentAsync(
      EngineImportLibrary engine,
      string command,
      IReadOnlyList<string> targets,
      object payload,
      string surface = "albums")
  {
    using var response = await engine.Http.PostAsJsonAsync($"/api/app/intent/{command}", new
    {
      targets,
      payload,
      surface,
    });
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"POST /api/app/intent/{command} failed with {(int)response.StatusCode}: {body}");
    return JsonNode.Parse(body)!;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
