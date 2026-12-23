using System.Text.Json;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The albums and album folders of Apple Photos, from the records of the real osxphotos libraries (Fixtures/osxphotos/real-*,
/// see NOTICE.md): they come in nested as the records name them, with the photos whose records name them and where
/// they came from; the same export again changes nothing, a newer one adds only what is new, what the person did in
/// the app is kept, and the copies of one photo are one member. The records are read the way import reads them.
/// </summary>
internal static class AppleAlbumTests
{
  private static readonly byte[] Jpeg = { 0xFF, 0xD8, 0xFF, 0xD9 };

  public static void Run(string repoRoot)
  {
    var fixtures = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "osxphotos");
    DefaultOffCreatesZeroAlbumsWhilePersistingAppleRecords(fixtures);
    AlbumsComeInNestedInTheirFoldersWithTheirPhotosAndWhereTheyCameFrom(fixtures);
    TheSameExportAgainChangesNothingAndANewerOneAddsOnlyWhatIsNew(fixtures);
    WhatThePersonDidInTheAppSurvivesAnotherImport(fixtures);
    AnImportThroughTheExtractionStageGivesTheAlbumsOfARealLibrary(fixtures);
    Console.WriteLine("Apple album tests passed.");
  }

  private static void DefaultOffCreatesZeroAlbumsWhilePersistingAppleRecords(string fixtures)
  {
    using var library = new CopyStageTestLibrary();
    var items = Import(library, fixtures, "real-26.1", AllOf261);
    library.Run(library.FuseStage(), items);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_apple_records;") == AllOf261.Length, "Apple Photos records stay stored in SQLite when album import is off.");
    Require(
        library.Scalar<long>("SELECT COUNT(*) FROM albums;") == 0
            && library.Scalar<long>("SELECT COUNT(*) FROM album_folders;") == 0
            && library.Scalar<long>("SELECT COUNT(*) FROM album_items;") == 0,
        "Default albums.importFromSources = false creates zero Apple Photos albums, folders, or memberships.");
  }

  private static void EnableImportedAlbums(CopyStageTestLibrary library) =>
      library.Command("settings.set", new { key = IntentSettings.ImportAlbums, value = true });

  private static readonly string[] AllOf261 =
  {
    "wedding.jpg", "Pumkins1.jpg", "Pumkins2.jpg", "DSC03584.dng", "IMG_1994.JPG", "IMG_1997.JPG", "IMG_4547.jpg",
  };

  private static void AlbumsComeInNestedInTheirFoldersWithTheirPhotosAndWhereTheyCameFrom(string fixtures)
  {
    using var library = new CopyStageTestLibrary();
    EnableImportedAlbums(library);
    var items = Import(library, fixtures, "real-26.1", AllOf261.Append("Pumpkins3.jpg").ToArray());
    // The wedding photo has a second file: the same Apple record, a second copy of the one photo.
    var second = library.AddFile("weddingcopy", "Edits/wedding.jpg", CopyStageTestLibrary.Capture(time: "2019-04-15T14:40:24"));
    Store(library, "weddingcopy", RecordOf(fixtures, "real-26.1", "wedding.jpg"));
    library.MinnexItems.Merge("minnex_item_wedding.jpg", "minnex_item_weddingcopy", "test");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_apple_records WHERE minnex_item_id = 'minnex_item_wedding.jpg';") == 2, "The photo has two files with a record each.");
    library.Run(library.FuseStage(), items.Append(second).ToArray());

    var placed = Rows(library, "SELECT name || '@' || COALESCE((SELECT f.name FROM album_folders AS f WHERE f.id = a.folder_id), '') FROM albums AS a WHERE state = 'active' ORDER BY name, apple_uuid;");
    Require(
        placed == "2018-10 - Sponsion, Museum, Frühstück, Römermuseum@;2019-10/11 Paris Clermont@;AlbumInFolder@SubFolder2;I have a deleted twin@;Pumpkin Farm@;Raw@Folder2;Test Album@;Test Album@",
        $"Each album of the records is an album, in its innermost folder; two albums of one title but two uuids are two albums: {placed}");
    Require(
        Rows(library, "SELECT f.name || '>' || COALESCE((SELECT p.name FROM album_folders AS p WHERE p.id = f.parent_id), '') FROM album_folders AS f WHERE state = 'active' ORDER BY f.name;") == "Folder1>;Folder2>;SubFolder2>Folder1",
        "The folders nest as the records list them, outermost first.");
    Require(
        Rows(library, "SELECT a.name || '=' || COUNT(i.minnex_item_id) FROM albums AS a LEFT JOIN album_items AS i ON i.album_id = a.id GROUP BY a.id ORDER BY a.name, a.apple_uuid;")
            == "2018-10 - Sponsion, Museum, Frühstück, Römermuseum=1;2019-10/11 Paris Clermont=1;AlbumInFolder=2;I have a deleted twin=1;Pumpkin Farm=3;Raw=3;Test Album=1;Test Album=1",
        "The members are the photos whose records name the album, and the two files of the wedding photo are one member of its two albums.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM album_items WHERE minnex_item_id = 'minnex_item_wedding.jpg';") == 2, "The merged photo is in its two albums once each.");

    Require(
        library.Scalar<long>("SELECT COUNT(*) FROM albums WHERE source = 'apple_photos' AND apple_uuid IS NOT NULL AND kind = 'fixed';") == 8
            && library.Scalar<long>("SELECT COUNT(*) FROM album_folders WHERE source = 'apple_photos' AND apple_uuid IS NOT NULL;") == 3
            && library.Scalar<long>("SELECT COUNT(*) FROM album_items WHERE added_from = 'apple_photos';") == 13,
        "Every album, folder and member says it comes from Apple Photos, and the albums carry Apple's uuid.");
    Require(library.Scalar<string>("SELECT apple_uuid FROM albums WHERE name = 'Raw';") == "68001ACE-DE4E-46B7-A3F8-3B2D03D39D59", "An album is known by the uuid of the record.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM intent_changes WHERE target_kind IN ('album', 'album_folder') AND actor <> 'engine';") == 0, "Apple's albums are changes of the engine, not of the person.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM minnex_items WHERE has_user_intent = 1;") == 0, "No photo counts as changed by the person for being put in an album.");
    Require(
        library.Scalar<string>("SELECT label FROM intent_change_sets WHERE command = $command ORDER BY created_at LIMIT 1;", ("$command", AppleAlbums.Command)) is { Length: > 0 } label && label.EndsWith("Apple Photos", StringComparison.Ordinal),
        "The history says where the albums came from.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM intent_changes WHERE target_kind = 'album' AND field = 'item' AND minnex_item_id IS NOT NULL;") == 13, "The history of each photo tells of its albums.");
  }

  private static void TheSameExportAgainChangesNothingAndANewerOneAddsOnlyWhatIsNew(string fixtures)
  {
    using var library = new CopyStageTestLibrary();
    EnableImportedAlbums(library);
    var items = Import(library, fixtures, "real-26.1", AllOf261);
    library.Run(library.FuseStage(), items);
    var first = Snapshot(library);
    Require(Rows(library, "SELECT name || '=' || (SELECT COUNT(*) FROM album_items WHERE album_id = a.id) FROM albums AS a WHERE name = 'Pumpkin Farm';") == "Pumpkin Farm=2", "Two of the three Pumpkin Farm photos are in.");

    // The same export imported again: the files are the same, their records too.
    foreach (var item in items)
    {
      Store(library, item.ItemId["item_".Length..], RecordOf(fixtures, "real-26.1", FixtureOf(item)));
    }

    library.Run(library.FuseStage(), items);
    library.Run(library.FuseStage(), items.Select(item => library.ItemFor(item.MinnexItemId!)).ToArray());
    Require(Snapshot(library) == first, "The same export again changes no album, folder, member or log entry.");

    // A newer export of the same albums has one more photo in Pumpkin Farm.
    var newer = Import(library, fixtures, "real-26.1", new[] { "Pumpkins3.jpg" });
    library.Run(library.FuseStage(), newer);
    Require(Rows(library, "SELECT name || '=' || (SELECT COUNT(*) FROM album_items WHERE album_id = a.id) FROM albums AS a WHERE name = 'Pumpkin Farm';") == "Pumpkin Farm=3", "The new photo joins the album it was in.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM albums;") == 8 && library.Scalar<long>("SELECT COUNT(*) FROM album_folders;") == 3, "The newer export makes no album or folder twice.");
  }

  private static void WhatThePersonDidInTheAppSurvivesAnotherImport(string fixtures)
  {
    using var library = new CopyStageTestLibrary();
    EnableImportedAlbums(library);
    var items = Import(library, fixtures, "real-26.1", AllOf261);
    library.Run(library.FuseStage(), items);

    var raw = AlbumId(library, "68001ACE-DE4E-46B7-A3F8-3B2D03D39D59");
    var pumpkins = AlbumId(library, "0C514A98-7B77-4E4F-801B-364B7B65EAFA");
    var testAlbum = AlbumId(library, "AA4145F5-098C-496E-9197-B7584958FF9B");
    var inFolder = AlbumId(library, "973ED0FD-5B5F-4CD7-A40F-4DDE73CE3FAB");
    var subFolder = library.Scalar<string>("SELECT id FROM album_folders WHERE apple_uuid = '29EF7A97-7E76-4D5F-A5E0-CC0A93E8524C';")!;
    library.Command("albums.update", new { name = "Raw files" }, raw);
    library.Command("albums.removeItems", new { minnexItemIds = new[] { "minnex_item_Pumkins1.jpg" } }, pumpkins);
    library.Command("albums.delete", new { }, testAlbum);
    library.Command("albumFolders.delete", new { }, subFolder);
    var others = new[] { raw, testAlbum };
    var before = AlbumRows(library, others);

    // Everything is read again, the albums of the records are the same, and a photo comes that is new to the albums.
    foreach (var item in items)
    {
      Store(library, item.ItemId["item_".Length..], RecordOf(fixtures, "real-26.1", FixtureOf(item)));
    }

    library.Run(library.FuseStage(), items);
    library.Run(library.FuseStage(), Import(library, fixtures, "real-26.1", new[] { "Pumpkins3.jpg" }));

    Require(library.Scalar<string>("SELECT name FROM albums WHERE id = $id;", ("$id", raw)) == "Raw files", "An album the person renamed keeps its name.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM album_items WHERE album_id = $id AND minnex_item_id = 'minnex_item_Pumkins1.jpg';", ("$id", pumpkins)) == 0, "A photo the person took out of an album is not put in again.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM album_items WHERE album_id = $id;", ("$id", pumpkins)) == 2, "The other photo stays, and the new one joins.");
    Require(library.Scalar<string>("SELECT state FROM albums WHERE id = $id;", ("$id", testAlbum)) == "deleted" && library.Scalar<long>("SELECT COUNT(*) FROM albums WHERE apple_uuid = 'AA4145F5-098C-496E-9197-B7584958FF9B';") == 1, "An album the person deleted is not made again.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM album_items WHERE album_id = $id;", ("$id", testAlbum)) == 1, "A deleted album gets no photos: it keeps the one it had when it was deleted.");
    Require(library.Scalar<string>("SELECT state FROM album_folders WHERE id = $id;", ("$id", subFolder)) == "deleted" && library.Scalar<long>("SELECT COUNT(*) FROM album_folders WHERE apple_uuid = '29EF7A97-7E76-4D5F-A5E0-CC0A93E8524C';") == 1, "A folder the person deleted is not made again.");
    Require(library.Scalar<string>("SELECT COALESCE(folder_id, 'top') FROM albums WHERE id = $id;", ("$id", inFolder)) is { } place && place != subFolder, "An album that lost its folder is not put back in it.");
    Require(AlbumRows(library, others) == before, "The renamed and the deleted album are as the person left them.");

    // What the person undoes is back, and a later import leaves it.
    var undone = library.Command("albums.addItems", new { minnexItemIds = new[] { "minnex_item_Pumkins1.jpg" } }, pumpkins);
    library.Run(library.FuseStage(), items);
    Require(library.Scalar<string>("SELECT added_from FROM album_items WHERE album_id = $id AND minnex_item_id = 'minnex_item_Pumkins1.jpg';", ("$id", pumpkins)) == "save_form" && undone.LogIds.Count == 1, "A photo the person put back in is theirs: it says it was put in by hand.");
  }

  private static void AnImportThroughTheExtractionStageGivesTheAlbumsOfARealLibrary(string fixtures)
  {
    using var root = MetadataEvidenceTestSupport.CreateEmptyRoot();
    var media = new List<string>();
    foreach (var record in Directory.EnumerateFiles(Path.Combine(fixtures, "real-27.0"), "*.osxphotos.json").Order(StringComparer.Ordinal))
    {
      var name = Path.GetFileName(record)[..^".osxphotos.json".Length];
      var path = Path.Combine(root.Path, name);
      File.WriteAllBytes(path, Jpeg);
      File.Copy(record, path + ".osxphotos.json");
      media.Add(path);
    }

    using var database = MetadataEvidenceTestSupport.CreateDatabase();
    var items = MetadataEvidenceTestSupport.SeedDiscoveredFiles(database.Path, root.Path, media);
    var executor = MetadataEvidenceTestSupport.CreateExecutor(database.Path, MetadataEvidenceTestSupport.FakeTools);
    var results = MetadataEvidenceTestSupport.RunBatch(executor, database.Path, items);
    Require(results.Count == media.Count && results.All(result => result.Result.Success), "The extraction stage reads every file.");
    Require(MetadataEvidenceTestSupport.Scalar<long>(database.Path, "SELECT COUNT(*) FROM apple_photos_records;") == media.Count, "Its commit keeps the Apple Photos record of each file.");

    var minnexItems = Column(database.Path, "SELECT DISTINCT minnex_item_id FROM file_copies;");
    var tidy = () =>
    {
      using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database.Path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
      connection.Open();
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      var added = AppleAlbums.Apply(command, minnexItems, DateTimeOffset.Parse("2026-11-02T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
      transaction.Commit();
      return added;
    };
    Require(tidy() == 13, "The 13 memberships of the 13 photos of the library are made.");
    Require(
        string.Join("|", Column(database.Path, "SELECT a.name || '=' || COUNT(i.minnex_item_id) || '@' || COALESCE((SELECT f.name FROM album_folders AS f WHERE f.id = a.folder_id), '') FROM albums AS a LEFT JOIN album_items AS i ON i.album_id = a.id GROUP BY a.id ORDER BY a.name;"))
            == "2018-10 - Sponsion, Museum, Frühstück, Römermuseum=1@|2019-10/11 Paris Clermont=1@|AlbumInFolder=2@SubFolder2|I have a deleted twin=1@|Pumpkin Farm=3@|Raw=3@Folder2|Test Album=2@",
        "The albums of the 27.0 library come in with their members and folders.");
    Require(tidy() == 0 && MetadataEvidenceTestSupport.Scalar<long>(database.Path, "SELECT COUNT(*) FROM albums;") == 7, "Again, nothing changes.");
  }

  /// <summary>Adds the files of fixture records to the library, each with its record stored as extraction stores it. Returns the work items.</summary>
  private static PipelineWorkItem[] Import(CopyStageTestLibrary library, string fixtures, string set, string[] files)
  {
    var items = new List<PipelineWorkItem>();
    foreach (var file in files)
    {
      var item = library.AddFile(file, $"Export/{file}", CopyStageTestLibrary.Capture(time: "2019-04-15T14:40:24"));
      Store(library, file, RecordOf(fixtures, set, file));
      items.Add(item);
    }

    return items.ToArray();
  }

  /// <summary>The fixture file a work item was made from: the key of its file.</summary>
  private static string FixtureOf(PipelineWorkItem item) => item.ItemId["item_".Length..];

  /// <summary>The record of a real osxphotos file as the extraction of a photo with that file beside it gives it.</summary>
  private static ApplePhotosRecords.Row RecordOf(string fixtures, string set, string file)
  {
    var folder = Path.Combine(Path.GetTempPath(), "osx-albums-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
      var path = Path.Combine(folder, "a.jpg");
      File.WriteAllBytes(path, Jpeg);
      File.Copy(Path.Combine(fixtures, set, file + ".osxphotos.json"), path + ".osxphotos.json");
      var capture = new MetadataSidecarExtractor().Capture(path, new NoExiftool(), CancellationToken.None);
      var payload = capture.Sidecars.Single(sidecar => sidecar.Candidate.SidecarType == OsxPhotosJson.SidecarType).Payload;
      return ApplePhotosRecords.Of(payload ?? throw new InvalidOperationException($"{file} was not read.")) ?? throw new InvalidOperationException($"{file} names no photo.");
    }
    finally
    {
      Directory.Delete(folder, recursive: true);
    }
  }

  private static void Store(CopyStageTestLibrary library, string key, ApplePhotosRecords.Row row)
  {
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    ApplePhotosRecords.Replace(command, library.Scalar<string>("SELECT active_revision_id FROM file_copies WHERE id = $id;", ("$id", $"file_copy_{key}"))!, row);
  }

  private static string AlbumId(CopyStageTestLibrary library, string appleUuid) =>
      library.Scalar<string>("SELECT id FROM albums WHERE apple_uuid = $uuid;", ("$uuid", appleUuid)) ?? throw new InvalidOperationException($"No album from {appleUuid}.");

  private static string Rows(CopyStageTestLibrary library, string sql) => string.Join(";", library.Rows(sql));

  private static List<string> Column(string databasePath, string sql)
  {
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var values = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      values.Add(reader.GetString(0));
    }

    return values;
  }

  /// <summary>Every album, folder and member and the size of the log, so two moments can be compared.</summary>
  private static string Snapshot(CopyStageTestLibrary library) => string.Join(
      ";",
      AlbumRows(library, null),
      Rows(library, "SELECT id || '|' || COALESCE(name, '') || '|' || COALESCE(parent_id, '') || '|' || COALESCE(position, '') || '|' || COALESCE(state, '') FROM album_folders ORDER BY id;"),
      Rows(library, "SELECT album_id || '|' || minnex_item_id || '|' || added_from FROM album_items ORDER BY album_id, minnex_item_id;"),
      library.Scalar<long>("SELECT COUNT(*) FROM intent_changes;") + "/" + library.Scalar<long>("SELECT COUNT(*) FROM intent_change_sets;"));

  /// <summary>The rows of the given albums, or of every album.</summary>
  private static string AlbumRows(CopyStageTestLibrary library, string[]? ids) =>
      Rows(library, $"SELECT id || '|' || COALESCE(name, '') || '|' || COALESCE(folder_id, '') || '|' || COALESCE(position, '') || '|' || COALESCE(state, '') || '|' || COALESCE(source, '') || '|' || COALESCE(apple_uuid, '') FROM albums{(ids is null ? string.Empty : $" WHERE id IN ({string.Join(",", ids.Select(id => $"'{id}'"))})")} ORDER BY id;");

  private sealed class NoExiftool : IImageMetadataToolAdapter
  {
    public string AdapterName => "none";

    public MetadataToolAvailability ProbeAvailability() => throw new InvalidOperationException("No tool is probed here.");

    public IReadOnlyList<MetadataToolInvocationResult> ExtractBatch(IReadOnlyList<string> filePaths, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("No XMP file is read here.");

    public void Dispose()
    {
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
