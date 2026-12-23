/// <summary>Albums and album folders: smart and fixed albums, their items, order, moves and deletion.</summary>
internal static class IntentAlbumTests
{
  private static readonly object PersonSelection = new Dictionary<string, object>
  {
    ["person"] = new { selected = new[] { new { id = "person:person_1", label = "Anna" } }, excluded = Array.Empty<object>() },
  };

  public static void Run()
  {
    SmartAlbumsKeepSelectionsWithTheirLabels();
    FixedAlbumsKeepMinnexItemsOnce();
    AlbumsAreRenamedMovedAndOrdered();
    DeletingAnAlbumKeepsItsItems();
    FoldersNeverGoIntoThemselves();
    DeletingAFolderMovesWhatIsInsideUpOneLevel();
    FoldersNestOnlySoDeep();
    EveryAlbumChangeUndoes();
    AddingAndTakingOutPhotosCanBeRepeated();
    UndoNeverPutsAFolderWhereItCannotBe();
    AnAlbumInAFolderThatWasTakenBackIsAtTheTopLevel();
    AFolderInATreeThatIsTooDeepCanBeMovedOut();
    Console.WriteLine("Intent album tests passed.");
  }

  private static void SmartAlbumsKeepSelectionsWithTheirLabels()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    var created = library.Run("albums.create", new { name = "Anna", kind = "smart", selections = PersonSelection, groupBy = "date", layout = "days", sort = "new" }, surface: "albums");
    var albumId = created.Created["albumId"]!.GetValue<string>();
    Require(library.Scalar<string>("SELECT name || '|' || kind || '|' || position || '|' || group_by || '|' || layout || '|' || sort || '|' || state FROM albums;") == "Anna|smart|0|date|days|new|active", "A smart album keeps its name, kind, place, grouping, layout and sort.");
    Require(library.Scalar<string>("SELECT query FROM albums;") == "{\"person\":{\"selected\":[{\"id\":\"person:person_1\",\"label\":\"Anna\"}],\"excluded\":[]}}", "A smart album keeps each value's id with its label.");
    Require(created.Derivations.SequenceEqual(new[] { "album_aggregates" }), "An album change queues its aggregates.");
    library.Fails("albums.create", new { name = "x", kind = "smart", minnexItemIds = new[] { item } }, null, "payload.minnexItemIds", surface: "albums");
    library.Fails("albums.create", new { name = "x", kind = "smart", selections = "person" }, null, "payload.selections", surface: "albums");
    library.Fails("albums.create", new { name = "x", kind = "smart", selections = new Dictionary<string, object> { ["person"] = new { selected = new[] { "person_1" } } } }, null, "payload.selections.person.selected[0]", surface: "albums");
    library.Fails("albums.create", new { name = "x", kind = "smart", selections = new Dictionary<string, object> { ["person"] = new { chosen = Array.Empty<object>() } } }, null, "payload.selections.person.chosen", surface: "albums");
    library.Fails("albums.create", new { name = " ", kind = "smart" }, null, "payload.name", surface: "albums");
    library.Fails("albums.create", new { name = new string('a', 201), kind = "smart" }, null, "payload.name", surface: "albums");
    library.Fails("albums.create", new { name = "x", kind = "smart", groupBy = "colour" }, null, "payload.groupBy", surface: "albums");
    library.Fails("albums.create", new { name = "x", kind = "smart", folderId = "album_folder_unknown" }, null, "payload.folderId", surface: "albums");
    library.Fails("albums.update", new { selections = PersonSelection }, new[] { "album_unknown" }, "targets[0]", surface: "albums");
    library.Run("albums.update", new { selections = new Dictionary<string, object>() }, new[] { albumId }, surface: "albums");
    Require(library.Scalar<string>("SELECT query FROM albums;") == "{}", "Update album replaces the selections.");
  }

  private static void FixedAlbumsKeepMinnexItemsOnce()
  {
    using var library = new IntentTestLibrary();
    var (a, b, c) = (library.AddItem(), library.AddItem(), library.AddItem());
    library.Targets.Aliases["minnex_item_alias"] = b;
    var albumId = library.Run("albums.create", new { name = "Picks", kind = "fixed", minnexItemIds = new[] { a, b, a, "minnex_item_alias" } }, surface: "albums").Created["albumId"]!.GetValue<string>();
    Require(library.Rows("SELECT minnex_item_id || '|' || added_from FROM album_items ORDER BY minnex_item_id;").SequenceEqual(new[] { $"{a}|save_form", $"{b}|save_form" }), "A fixed album holds each minnex item once, aliases resolved.");
    library.Fails("albums.create", new { name = "x", kind = "fixed", selections = PersonSelection }, null, "payload.selections", surface: "albums");
    library.Fails("albums.addItems", new { minnexItemIds = new[] { "minnex_item_unknown" } }, new[] { albumId }, "payload.minnexItemIds[0]", surface: "library_selection_bar");

    var added = library.Run("albums.addItems", new { minnexItemIds = new[] { b, c } }, new[] { albumId }, surface: "library_selection_bar");
    Require(added.LogIds.Count == 1 && library.Scalar<string>("SELECT added_from FROM album_items WHERE minnex_item_id = $id;", ("$id", c)) == "selection_bar", "Adding keeps items already there and records where the new ones came from.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM intent_changes WHERE id = $id;", ("$id", added.LogIds[0])) == c, "Album membership shows in the minnex item's history.");
    library.Run("albums.removeItems", new { minnexItemIds = new[] { a } }, new[] { albumId }, surface: "library_selection_bar");
    Require(library.Rows("SELECT minnex_item_id FROM album_items ORDER BY minnex_item_id;").SequenceEqual(new[] { b, c }), "Take out of this album removes only those items.");

    var smart = library.Run("albums.create", new { name = "Smart", kind = "smart" }, surface: "albums").Created["albumId"]!.GetValue<string>();
    library.Fails("albums.addItems", new { minnexItemIds = new[] { a } }, new[] { smart }, "targets[0]", surface: "library_selection_bar");
    library.Fails("albums.update", new { selections = PersonSelection }, new[] { albumId }, "payload.selections", surface: "albums");
  }

  private static void AlbumsAreRenamedMovedAndOrdered()
  {
    using var library = new IntentTestLibrary();
    var first = Album(library, "First");
    var second = Album(library, "Second");
    var third = Album(library, "Third");
    var folder = library.Run("albumFolders.create", new { name = "Trips" }, surface: "albums").Created["folderId"]!.GetValue<string>();

    library.Run("albums.update", new { name = "The first" }, new[] { first }, surface: "albums");
    Require(library.Scalar<string>("SELECT name FROM albums WHERE id = $id;", ("$id", first)) == "The first", "An album is renamed.");
    library.Run("albums.update", new { order = 0 }, new[] { third }, surface: "albums");
    Require(Order(library, null).SequenceEqual(new[] { third, first, second }), "An album moved to the front: the others follow in order.");
    library.Run("albums.update", new { folderId = folder }, new[] { first }, surface: "albums");
    Require(Order(library, folder).SequenceEqual(new[] { first }) && Order(library, null).SequenceEqual(new[] { third, second }), "An album moved into a folder goes last there, and the level it left closes up.");
    Require(library.Rows("SELECT position FROM albums WHERE folder_id IS NULL ORDER BY position;").SequenceEqual(new[] { "0", "1" }), "Positions stay a sequence.");
  }

  private static void DeletingAnAlbumKeepsItsItems()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    var albumId = library.Run("albums.create", new { name = "Picks", kind = "fixed", minnexItemIds = new[] { item } }, surface: "albums").Created["albumId"]!.GetValue<string>();
    var deleted = library.Run("albums.delete", targets: new[] { albumId }, surface: "albums");
    Require(library.Scalar<string>("SELECT state FROM albums;") == "deleted" && library.Scalar<long>("SELECT COUNT(*) FROM album_items;") == 1, "Deleting an album keeps its record and membership.");
    library.Fails("albums.update", new { name = "x" }, new[] { albumId }, "targets[0]", surface: "albums");
    library.Run("undo", new { changeSetId = deleted.ChangeSetId }, surface: "albums");
    Require(library.Scalar<string>("SELECT state FROM albums;") == "active", "A deleted album is restored with its membership.");
  }

  private static void FoldersNeverGoIntoThemselves()
  {
    using var library = new IntentTestLibrary();
    var outer = Folder(library, "Outer", null);
    var inner = Folder(library, "Inner", outer);
    library.Fails("albumFolders.update", new { parentId = inner }, new[] { outer }, "payload.parentId", surface: "albums");
    library.Fails("albumFolders.update", new { parentId = outer }, new[] { outer }, "payload.parentId", surface: "albums");
    library.Run("albumFolders.update", new { name = "Renamed", parentId = (string?)null }, new[] { inner }, surface: "albums");
    Require(library.Scalar<string>("SELECT name || '|' || coalesce(parent_id, 'top') || '|' || position FROM album_folders WHERE id = $id;", ("$id", inner)) == "Renamed|top|1", "A folder moved to the top level goes last there.");
  }

  private static void DeletingAFolderMovesWhatIsInsideUpOneLevel()
  {
    using var library = new IntentTestLibrary();
    var top = Folder(library, "Top", null);
    var removed = Folder(library, "Removed", null);
    var child = Folder(library, "Child", removed);
    var topAlbum = Album(library, "At the top");
    var inside = Album(library, "Inside", removed);
    var delete = library.Run("albumFolders.delete", targets: new[] { removed }, surface: "albums");

    Require(library.Scalar<string>("SELECT state FROM album_folders WHERE id = $id;", ("$id", removed)) == "deleted", "The folder is removed.");
    Require(FolderOrder(library, null).SequenceEqual(new[] { top, child }), "Its folders move up one level, last there.");
    Require(Order(library, null).SequenceEqual(new[] { topAlbum, inside }), "Its albums move up one level, last there.");
    library.Run("undo", new { changeSetId = delete.ChangeSetId }, surface: "albums");
    Require(FolderOrder(library, removed).SequenceEqual(new[] { child }) && Order(library, removed).SequenceEqual(new[] { inside }) && FolderOrder(library, null).SequenceEqual(new[] { top, removed }), "Undo puts the folder and its content back.");
  }

  private static void FoldersNestOnlySoDeep()
  {
    using var library = new IntentTestLibrary();
    var chain = new List<string>();
    string? parent = null;
    for (var level = 1; level <= Minnex.Photos.Sidecar.IntentAlbumCommands.MaxFolderDepth; level++)
    {
      parent = Folder(library, $"Level {level}", parent);
      chain.Add(parent);
    }

    library.Fails("albumFolders.create", new { name = "Too deep", parentId = chain[^1] }, null, "payload.parentId", surface: "albums");
    // A folder with folders in it counts them: it goes only where all of its levels fit.
    var outer = Folder(library, "Outer", null);
    Folder(library, "Inner", outer);
    library.Fails("albumFolders.update", new { parentId = chain[^2] }, new[] { outer }, "payload.parentId", surface: "albums");
    library.Run("albumFolders.update", new { parentId = chain[^3] }, new[] { outer }, surface: "albums");
    Require(library.Scalar<string>("SELECT parent_id FROM album_folders WHERE id = $id;", ("$id", outer)) == chain[^3], "A folder with one folder in it fits where both levels do.");
    // An album goes into any folder, and a folder moved to the top level always fits.
    Album(library, "Deep", chain[^1]);
    library.Run("albumFolders.update", new { parentId = (string?)null }, new[] { chain[^1] }, surface: "albums");
  }

  private static void EveryAlbumChangeUndoes()
  {
    using var library = new IntentTestLibrary();
    var first = Album(library, "First");
    var second = Album(library, "Second");
    var folder = Folder(library, "Trips", null);
    var other = Folder(library, "Family", null);

    var moved = library.Run("albums.update", new { folderId = folder }, new[] { first }, surface: "albums");
    library.Run("undo", new { changeSetId = moved.ChangeSetId }, surface: "albums");
    Require(Order(library, null).SequenceEqual(new[] { first, second }) && Order(library, folder).Count == 0, "Undo takes an album out of the folder it was moved into.");

    var ordered = library.Run("albums.update", new { order = 0 }, new[] { second }, surface: "albums");
    Require(Order(library, null).SequenceEqual(new[] { second, first }), "An album put first is first.");
    library.Run("undo", new { changeSetId = ordered.ChangeSetId }, surface: "albums");
    Require(Order(library, null).SequenceEqual(new[] { first, second }), "Undo puts the albums back in their order.");

    var folderMoved = library.Run("albumFolders.update", new { parentId = other }, new[] { folder }, surface: "albums");
    Require(FolderOrder(library, other).SequenceEqual(new[] { folder }), "A folder goes into a folder.");
    library.Run("undo", new { changeSetId = folderMoved.ChangeSetId }, surface: "albums");
    Require(FolderOrder(library, null).SequenceEqual(new[] { folder, other }), "Undo takes a folder out of the folder it was moved into.");

    var renamed = library.Run("albumFolders.update", new { name = "Journeys" }, new[] { folder }, surface: "albums");
    library.Run("undo", new { changeSetId = renamed.ChangeSetId }, surface: "albums");
    Require(library.Scalar<string>("SELECT name FROM album_folders WHERE id = $id;", ("$id", folder)) == "Trips", "Undo gives a folder its name back.");

    var made = library.Run("albumFolders.create", new { name = "New" }, surface: "albums");
    library.Run("undo", new { changeSetId = made.ChangeSetId }, surface: "albums");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM album_folders WHERE name = 'New' AND state = 'active';") == 0, "Undo takes a new folder back.");

    // The order of the folders of one level stays a sequence after moves.
    var third = Folder(library, "Third", null);
    library.Run("albumFolders.update", new { order = 0 }, new[] { third }, surface: "albums");
    Require(FolderOrder(library, null).SequenceEqual(new[] { third, folder, other }) && library.Rows("SELECT position FROM album_folders WHERE state = 'active' AND parent_id IS NULL ORDER BY position;").SequenceEqual(new[] { "0", "1", "2" }), "A folder put first moves the others along without gaps.");
  }

  private static void AddingAndTakingOutPhotosCanBeRepeated()
  {
    using var library = new IntentTestLibrary();
    var (a, b) = (library.AddItem(), library.AddItem());
    var albumId = library.Run("albums.create", new { name = "Picks", kind = "fixed" }, surface: "albums").Created["albumId"]!.GetValue<string>();
    var added = library.Run("albums.addItems", new { minnexItemIds = new[] { a, b } }, new[] { albumId }, surface: "library_selection_bar");
    library.Run("albums.addItems", new { minnexItemIds = new[] { a, b } }, new[] { albumId }, surface: "albums");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM album_items;") == 2 && library.Rows("SELECT DISTINCT added_from FROM album_items;").SequenceEqual(new[] { "selection_bar" }), "Adding photos already there changes nothing, and keeps where they came from.");
    var removed = library.Run("albums.removeItems", new { minnexItemIds = new[] { a } }, new[] { albumId }, surface: "albums");
    library.Run("albums.removeItems", new { minnexItemIds = new[] { a } }, new[] { albumId }, surface: "albums");
    Require(library.Rows("SELECT minnex_item_id FROM album_items;").SequenceEqual(new[] { b }), "Taking out a photo that is not there changes nothing.");
    library.Run("undo", new { changeSetId = removed.ChangeSetId }, surface: "albums");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM album_items;") == 2, "Undo puts a taken-out photo back.");
    library.Run("undo", new { changeSetId = added.ChangeSetId }, surface: "albums");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM album_items;") == 0, "Undo takes the added photos out again.");
  }

  private static void UndoNeverPutsAFolderWhereItCannotBe()
  {
    using var library = new IntentTestLibrary();
    var a = Folder(library, "A", null);
    var b = Folder(library, "B", a);
    var first = library.Run("albumFolders.update", new { parentId = (string?)null }, new[] { b }, surface: "albums");
    library.Run("albumFolders.update", new { parentId = b }, new[] { a }, surface: "albums");
    // Putting B back into A would make each hold the other: the undo leaves B where it is.
    library.Run("undo", new { changeSetId = first.ChangeSetId }, surface: "albums");
    Require(library.Scalar<string>("SELECT coalesce(parent_id, 'top') FROM album_folders WHERE id = $id;", ("$id", b)) == "top", "Undo does not put a folder into a folder that is inside it now.");
    Require(library.Scalar<string>("SELECT parent_id FROM album_folders WHERE id = $id;", ("$id", a)) == b && library.Scalar<long>("SELECT COUNT(*) FROM album_folders WHERE state = 'active';") == 2, "Both folders are still there.");
  }

  private static void AnAlbumInAFolderThatWasTakenBackIsAtTheTopLevel()
  {
    using var library = new IntentTestLibrary();
    var made = library.Run("albumFolders.create", new { name = "New" }, surface: "albums");
    var folder = made.Created["folderId"]!.GetValue<string>();
    var album = Album(library, "Moved in");
    library.Run("albums.update", new { folderId = folder }, new[] { album }, surface: "albums");
    library.Run("undo", new { changeSetId = made.ChangeSetId }, surface: "albums");
    // The album list shows such an album at the top level (checked with the list itself in the library query tests).
    var other = Album(library, "Other");
    library.Run("albums.update", new { order = 0 }, new[] { album }, surface: "albums");
    Require(Order(library, null).SequenceEqual(new[] { album, other }) && library.Scalar<string>("SELECT coalesce(folder_id, 'top') FROM albums WHERE id = $id;", ("$id", album)) == "top", "An album whose folder was taken back moves from the top level.");
  }

  private static void AFolderInATreeThatIsTooDeepCanBeMovedOut()
  {
    using var library = new IntentTestLibrary();
    string? parent = null;
    var chain = new List<string>();
    for (var level = 1; level <= Minnex.Photos.Sidecar.IntentAlbumCommands.MaxFolderDepth; level++)
    {
      parent = Folder(library, $"Level {level}", parent);
      chain.Add(parent);
    }

    // A tree from before the limit: one more level than folders may have now.
    library.Scalar<string>("INSERT INTO album_folders (id, name, parent_id, position, state, created_at, updated_at) VALUES ('legacy', 'Legacy', $parent, 0, 'active', 'now', 'now');", ("$parent", chain[^1]));
    var other = Folder(library, "Other", null);
    library.Fails("albumFolders.update", new { parentId = other }, new[] { chain[0] }, "payload.parentId", surface: "albums");
    library.Run("albumFolders.update", new { parentId = (string?)null }, new[] { chain[2] }, surface: "albums");
    Require(library.Scalar<string>("SELECT coalesce(parent_id, 'top') FROM album_folders WHERE id = $id;", ("$id", chain[2])) == "top", "A folder with more levels than allowed can go to the top level.");
  }

  private static string Album(IntentTestLibrary library, string name, string? folderId = null) =>
      library.Run("albums.create", new { name, kind = "smart", folderId }, surface: "albums").Created["albumId"]!.GetValue<string>();

  private static string Folder(IntentTestLibrary library, string name, string? parentId) =>
      library.Run("albumFolders.create", new { name, parentId }, surface: "albums").Created["folderId"]!.GetValue<string>();

  private static IReadOnlyList<string> Order(IntentTestLibrary library, string? folderId) =>
      library.Rows("SELECT id FROM albums WHERE state = 'active' AND folder_id IS $folder ORDER BY position;", ("$folder", folderId));

  private static IReadOnlyList<string> FolderOrder(IntentTestLibrary library, string? parentId) =>
      library.Rows("SELECT id FROM album_folders WHERE state = 'active' AND parent_id IS $parent ORDER BY position;", ("$parent", parentId));

  private static void Require(bool condition, string message) => IntentTestSupport.Require(condition, message);
}
