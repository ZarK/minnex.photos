using System.Globalization;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>
/// The albums an XMP sidecar of an export of Minnex Photos records, read the way import reads them from the evidence of a
/// photo's files: fixed albums of those names inside album folders of those names, with the photos whose sidecars name
/// them; the same sidecars again change nothing, an album that is there is used, other collections make nothing, and
/// album folders nest no deeper than the library allows.
/// </summary>
internal static class SidecarAlbumTests
{
  private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-11-24T10:00:00Z", CultureInfo.InvariantCulture);

  private static readonly string[] RomeAndSlash = ["minnex-photos:album/Travel/2019/Rome", "minnex-photos:album/a%2Fb"];

  public static void Run()
  {
    AlbumsComeInInsideTheirFoldersWithTheirPhotos();
    TheSameSidecarsAgainChangeNothingAndAPhotoTakenOutStaysOut();
    AnAlbumThatIsThereIsUsed();
    OtherCollectionsMakeNothing();
    ADeepChainGoesInTheDeepestFolderAllowed();
    APercentSignThatEscapesNothingIsKept();
    Console.WriteLine("Sidecar album tests passed.");
  }

  private static void AlbumsComeInInsideTheirFoldersWithTheirPhotos()
  {
    using var library = new CopyStageTestLibrary();
    var photos = new[] { Photo(library, "one", RomeAndSlash), Photo(library, "two", RomeAndSlash) };

    Require(Apply(library, photos) == 4, "Both photos are put in both albums: four memberships.");
    Require(Rows(library, "SELECT f.name || '>' || COALESCE((SELECT p.name FROM album_folders AS p WHERE p.id = f.parent_id), '') FROM album_folders AS f WHERE state = 'active' ORDER BY f.name;") == "2019>Travel;Travel>",
        "The folder 2019 is made inside the folder Travel.");
    Require(Rows(library, "SELECT a.name || '@' || COALESCE((SELECT f.name FROM album_folders AS f WHERE f.id = a.folder_id), '') || '=' || (SELECT COUNT(*) FROM album_items AS i WHERE i.album_id = a.id) || ':' || a.kind FROM albums AS a WHERE state = 'active' ORDER BY a.name;")
        == "Rome@2019=2:fixed;a/b@=2:fixed",
        "The fixed album Rome is in 2019 and the fixed album a/b at the top level, each with both photos.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM albums WHERE source = 'sidecar' AND apple_uuid IS NULL;") == 2
        && library.Scalar<long>("SELECT COUNT(*) FROM album_folders WHERE source = 'sidecar' AND apple_uuid IS NULL;") == 2,
        "Albums and folders created from a sidecar carry source 'sidecar' and no Apple Photos uuid.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM album_items WHERE added_from = 'sidecar';") == 4, "Each member says it came from its sidecar.");
    Require(library.Scalar<string>("SELECT label FROM intent_change_sets WHERE command = $command;", ("$command", SidecarAlbums.Command)) is { } label && label == "4 photos put in their albums from their sidecars",
        "The history says the photos were put in their albums from their sidecars.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM intent_changes WHERE target_kind IN ('album', 'album_folder') AND actor <> 'engine';") == 0, "The albums are changes of the engine, not of the person.");
  }

  private static void TheSameSidecarsAgainChangeNothingAndAPhotoTakenOutStaysOut()
  {
    using var library = new CopyStageTestLibrary();
    var photos = new[] { Photo(library, "one", RomeAndSlash), Photo(library, "two", RomeAndSlash) };
    Apply(library, photos);
    var sets = library.Scalar<long>("SELECT COUNT(*) FROM intent_change_sets;");

    Require(Apply(library, photos) == 0 && library.Scalar<long>("SELECT COUNT(*) FROM intent_change_sets;") == sets
        && library.Scalar<long>("SELECT COUNT(*) FROM albums;") == 2 && library.Scalar<long>("SELECT COUNT(*) FROM album_folders;") == 2,
        "The same sidecars again add no album, no folder, no member and no change set.");

    var rome = library.Scalar<string>("SELECT id FROM albums WHERE name = 'Rome';")!;
    library.Command("albums.removeItems", new { minnexItemIds = new[] { photos[0] } }, rome);
    Require(Apply(library, photos) == 0 && library.Scalar<long>("SELECT COUNT(*) FROM album_items WHERE album_id = $id AND minnex_item_id = $item;", ("$id", rome), ("$item", photos[0])) == 0,
        "A photo the person took out of an album is not put back.");
  }

  private static void AnAlbumThatIsThereIsUsed()
  {
    using var library = new CopyStageTestLibrary();
    var travel = library.Command("albumFolders.create", new { name = "Travel" }).Created["folderId"]!.GetValue<string>();
    var year = library.Command("albumFolders.create", new { name = "2019", parentId = travel }).Created["folderId"]!.GetValue<string>();
    var rome = library.Command("albums.create", new { name = "Rome", kind = "fixed", folderId = year }).Created["albumId"]!.GetValue<string>();
    var photo = Photo(library, "one", ["minnex-photos:album/Travel/2019/Rome"]);

    Require(Apply(library, [photo]) == 1, "The photo is put in its album.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM albums;") == 1 && library.Scalar<long>("SELECT COUNT(*) FROM album_folders;") == 2
        && library.Scalar<long>("SELECT COUNT(*) FROM albums WHERE source IS NOT NULL;") == 0
        && library.Scalar<long>("SELECT COUNT(*) FROM album_folders WHERE source IS NOT NULL;") == 0
        && library.Scalar<string>("SELECT album_id FROM album_items WHERE minnex_item_id = $item;", ("$item", photo)) == rome,
        "The active fixed album Rome in Travel / 2019 that is there is used with its user ownership kept; no second album or folder is made.");
    Require(library.Scalar<string>("SELECT label FROM intent_change_sets WHERE command = $command;", ("$command", SidecarAlbums.Command)) == "A photo put in its album from its sidecar", "One photo has the label of one.");
  }

  private static void OtherCollectionsMakeNothing()
  {
    using var library = new CopyStageTestLibrary();
    var photo = Photo(library, "one", ["minnex-photos:album/Travel//Rome", "minnex-photos:album/", "other:album/Rome", "https://example.com/Rome"]);
    var named = Photo(library, "two", null, new JsonObject { ["XMP-mwg-coll:CollectionName"] = "Rome" });

    Require(Apply(library, [photo, named]) == 0, "No photo is put in an album.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM albums;") == 0 && library.Scalar<long>("SELECT COUNT(*) FROM album_folders;") == 0
        && library.Scalar<long>("SELECT COUNT(*) FROM intent_change_sets WHERE command = $command;", ("$command", SidecarAlbums.Command)) == 0,
        "A URI with an empty part, another URI and a collection name alone make no album, no folder and no change set.");
  }

  private static void ADeepChainGoesInTheDeepestFolderAllowed()
  {
    using var library = new CopyStageTestLibrary();
    var chain = Enumerable.Range(1, 10).Select(n => $"F{n}").ToArray();
    var photo = Photo(library, "one", [$"minnex-photos:album/{string.Join('/', chain)}/Deep"]);

    Require(Apply(library, [photo]) == 1, "The photo is put in its album.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM album_folders;") == IntentAlbumCommands.MaxFolderDepth
        && library.Scalar<string>("SELECT f.name FROM albums AS a JOIN album_folders AS f ON f.id = a.folder_id WHERE a.name = 'Deep';") == chain[IntentAlbumCommands.MaxFolderDepth - 1],
        $"Folders nest {IntentAlbumCommands.MaxFolderDepth} deep and the album goes in the deepest of them.");
  }

  private static void APercentSignThatEscapesNothingIsKept()
  {
    using var library = new CopyStageTestLibrary();
    var photo = Photo(library, "one", ["minnex-photos:album/%/100%25 %ZZ"]);

    Require(Apply(library, [photo]) == 1, "The photo is put in its album.");
    Require(Rows(library, "SELECT a.name || '@' || f.name FROM albums AS a JOIN album_folders AS f ON f.id = a.folder_id;") == "100% %ZZ@%",
        "A % that starts no escape is kept as it is written, in the folder and in the album name.");
  }

  /// <summary>
  /// A photo whose file has an XMP sidecar beside it whose exiftool output holds these collection URIs (a text for one, a
  /// list for more), stored as the evidence of its file; returns its minnex item id.
  /// </summary>
  private static string Photo(CopyStageTestLibrary library, string key, string[]? uris, JsonObject? output = null)
  {
    var item = library.AddFile(key, $"Export/{key}.jpg");
    output ??= new JsonObject();
    if (uris is not null)
    {
      output["XMP-mwg-coll:CollectionURI"] = uris.Length == 1 ? uris[0] : new JsonArray(uris.Select(uri => (JsonNode?)uri).ToArray());
    }

    var document = new JsonObject
    {
      ["sidecars"] = new JsonArray(
          new JsonObject { ["type"] = "json", ["output"] = new JsonObject { ["XMP-mwg-coll:CollectionURI"] = "minnex-photos:album/NotXmp" } },
          new JsonObject { ["type"] = "xmp", ["output"] = new JsonArray(output) }),
    };
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    var revision = library.Scalar<string>("SELECT active_revision_id FROM file_copies WHERE id = $id;", ("$id", $"file_copy_{key}"))!;
    MetadataEvidenceStore.Upsert(command, revision, CopyStageTestLibrary.JobId, "2026-11-24T10:00:00.000Z", document.ToJsonString());
    return item.MinnexItemId!;
  }

  private static int Apply(CopyStageTestLibrary library, IReadOnlyCollection<string> minnexItemIds)
  {
    using var connection = library.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var added = SidecarAlbums.Apply(command, minnexItemIds, At);
    transaction.Commit();
    return added;
  }

  private static string Rows(CopyStageTestLibrary library, string sql) => string.Join(";", library.Rows(sql));

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
