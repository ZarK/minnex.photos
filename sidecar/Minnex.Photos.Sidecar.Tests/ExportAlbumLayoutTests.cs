using System.Text.Json.Nodes;
using static ExportScopeTests;

/// <summary>
/// The album layout of an export, through its preview on the engine: each album is a folder inside the folders of its
/// album folders, a photo goes into the folder of every album that holds it, whatever the scope, and a photo in no album
/// into the export folder itself. With albumCopies once a photo is written once, in the folder of its first album, and
/// the album list names its albums. Names that cannot be folder names are made folder names, and siblings with one
/// folder name each keep their own folder.
/// </summary>
internal static class ExportAlbumLayoutTests
{
  private const string Rome = "Travel/2019/Rome";

  public static async Task RunAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    // The gallery shows the newest first: a, b, c, d.
    var a = library.AddItem("a", "2024/a.jpg", "2024-04-04T12:00:00").Id;
    var b = library.AddItem("b", "2024/b.jpg", "2024-04-03T12:00:00").Id;
    var c = library.AddItem("c", "2023/c.jpg", "2023-08-02T08:00:00").Id;
    var d = library.AddItem("d", "2023/d.jpg", "2023-08-01T08:00:00").Id;
    library.MarkAllChecked();
    foreach (var (id, folder) in new[] { (a, "2024"), (b, "2024"), (c, "2023"), (d, "2023") })
    {
      library.Execute("UPDATE minnex_items SET file_name = display_name, folder = $folder WHERE id = $id;", ("$folder", folder), ("$id", id));
    }

    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-album-layout-tests", Guid.NewGuid().ToString("N"));
    var target = Path.Combine(root, "Export");
    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    var http = sidecar.Http;
    var travel = await FolderAsync(http, "Travel", null);
    var year = await FolderAsync(http, "2019", travel);
    var rome = await AlbumAsync(http, "Rome", year, a, b);
    var paris = await AlbumAsync(http, "Paris", null, b, c);

    JsonObject Export(JsonObject scope, string? albumCopies = "each_album", string layout = "albums", string? folder = null)
    {
      var body = (JsonObject)scope.DeepClone();
      body["folder"] = folder ?? target;
      body["layout"] = layout;
      if (albumCopies is not null)
      {
        body["albumCopies"] = albumCopies;
      }

      return body;
    }

    JsonObject Albums(params string[] ids) => new() { ["albums"] = new JsonArray(ids.Select(id => (JsonNode?)id).ToArray()) };
    JsonObject Photos(params string[] ids) => new() { ["photos"] = new JsonArray(ids.Select(id => (JsonNode?)id).ToArray()) };

    // album_paths_nest: each album a folder inside the folders of its album folders; b in both.
    var nest = await PreviewAsync(http, Export(Albums(rome, paris)));
    Require(Places(nest).SequenceEqual(new[] { (a, Rome), (b, Rome), (b, "Paris"), (c, "Paris") }) && Count(nest, "items") == 3 && Count(nest, "files") == 8 && ExportTestSupport.SidecarsFollow(nest["rows"]!),
        $"Two albums write a and b in {Rome} and b and c in Paris: {nest.ToJsonString()}.");
    Require(nest["albumList"] is null, "With each_album the preview names no album list.");

    // A later page plans the same folders (the engine keeps the last two previews): the files of b in Paris, after its file in Rome.
    var pageId = nest["previewId"]!.GetValue<string>();
    var page = await ExportScopeTests.GetJsonAsync(http, $"/api/app/exports/preview/{pageId}/files?offset=4&limit=4");
    Require(page["rows"]!.AsArray().Select(row => (row!["minnexItemId"]!.GetValue<string>(), row["folder"]!.GetValue<string>(), row["seq"]!.GetValue<int>(), row["role"]!.GetValue<string>())).SequenceEqual(new[] { (b, "Paris", 2, "visual"), (b, "Paris", 2, "sidecar"), (c, "Paris", 0, "visual"), (c, "Paris", 0, "sidecar") }),
        $"A later page of the preview gives the same folders: {page.ToJsonString()}.");
    var top = await ExportScopeTests.GetJsonAsync(http, $"/api/app/exports/preview/{pageId}/folder?path=");
    Require(top["photos"]!.GetValue<int>() == 3 && top["files"]!.GetValue<int>() == 8,
        $"The export folder counts b once with everything below it: {top.ToJsonString()}.");

    // other_albums_of_a_photo: the scope chooses the photos, every album that holds one gives it a folder.
    var other = await PreviewAsync(http, Export(Albums(rome)));
    Require(Places(other).SequenceEqual(new[] { (a, Rome), (b, Rome), (b, "Paris") }) && Count(other, "items") == 2 && Count(other, "files") == 6,
        $"An export of Rome writes b in Paris too: {other.ToJsonString()}.");

    // album_order_is_album_list_order: the folders of a photo follow the album list, not the scope.
    var reversed = Places(await PreviewAsync(http, Export(Albums(paris, rome))));
    Require(reversed.Where(place => place.Id == b).Select(place => place.Folder).SequenceEqual(new[] { Rome, "Paris" }),
        $"The folders of b are in the order of the album list: {string.Join(", ", reversed)}.");

    // view_scope and selection_scope: a photo in no album goes into the export folder itself.
    var view = Places(await PreviewAsync(http, Export(new JsonObject { ["view"] = new JsonObject() })));
    Require(view.Length == 5 && view.ToHashSet().SetEquals(new[] { (a, Rome), (b, Rome), (b, "Paris"), (c, "Paris"), (d, "") }),
        $"A view writes a, b and c in their album folders and d at the root: {string.Join(", ", view)}.");
    var selection = Places(await PreviewAsync(http, Export(Photos(b, d))));
    Require(selection.SequenceEqual(new[] { (b, Rome), (b, "Paris"), (d, "") }), $"A selection writes b in both album folders and d at the root: {string.Join(", ", selection)}.");

    // same_name_in_album_gets_suffix: two photos of one name in one album folder are both written.
    library.Execute("UPDATE minnex_items SET file_name = 'same' WHERE id IN ($a, $b);", ("$a", a), ("$b", b));
    var same = (await PreviewAsync(http, Export(Albums(rome))))["rows"]!.AsArray().Where(row => row!["role"]!.GetValue<string>() == "visual").Select(row => (Folder: row!["folder"]!.GetValue<string>(), Name: row["name"]!.GetValue<string>(), Suffixed: row["suffixed"]!.GetValue<bool>())).ToArray();
    Require(same.SequenceEqual(new[] { (Rome, "same.jpg", false), (Rome, "same (1).jpg", true), ("Paris", "same.jpg", false) }),
        $"The later photo of one name in Rome takes the suffix, and keeps its name in Paris: {string.Join(", ", same)}.");
    library.Execute("UPDATE minnex_items SET file_name = display_name WHERE id IN ($a, $b);", ("$a", a), ("$b", b));

    // once: b is written once, in the folder of its first album; the preview names the album list and writes nothing.
    var once = await PreviewAsync(http, Export(Albums(rome, paris), "once"));
    Require(Places(once).SequenceEqual(new[] { (a, Rome), (b, Rome), (c, "Paris") }) && Count(once, "items") == 3 && Count(once, "files") == 6 && ExportTestSupport.SidecarsFollow(once["rows"]!),
        $"With once b is written once, in {Rome}: {once.ToJsonString()}.");
    Require(once["albumList"]?["folder"]?.GetValue<string>() == target && once["albumList"]?["name"]?.GetValue<string>() == "albums.json",
        $"The preview names the album list: {once["albumList"]?.ToJsonString()}.");
    Require(!Directory.Exists(target), "The preview writes nothing in the target folder.");

    // refusals: albumCopies goes with the layout albums, and only with it.
    await RefusedAsync(http, Body(Export(Albums(rome), null)), 400, "VALIDATION_ERROR", "albumCopies", "albumCopies is required with the layout albums: each_album or once.");
    await RefusedAsync(http, Body(Export(Albums(rome), "copy")), 400, "VALIDATION_ERROR", "albumCopies", "albumCopies is required with the layout albums: each_album or once.");
    await RefusedAsync(http, Body(Export(Albums(rome), "each_album", "source_folders")), 400, "VALIDATION_ERROR", "albumCopies", "albumCopies is a setting of the layout albums only.");

    // source_layout_unchanged: each photo in its own folder under its own name, one file each.
    var source = (await PreviewAsync(http, Export(Albums(rome, paris), null, "source_folders")))["rows"]!.AsArray()
        .Where(row => row!["role"]!.GetValue<string>() == "visual").Select(row => (row!["minnexItemId"]!.GetValue<string>(), row["folder"]!.GetValue<string>(), row["name"]!.GetValue<string>(), row["seq"]!.GetValue<int>())).ToArray();
    Require(source.SequenceEqual(new[] { (a, "2024", "a.jpg", 0), (b, "2024", "b.jpg", 0), (c, "2023", "c.jpg", 0) }), $"The layout source_folders writes each photo in its own folder: {string.Join(", ", source)}.");

    // template_albums_order: with albums scope the first album given wins; with photos scope the first album in album-list order wins.
    var templateByScope = Places(await PreviewAsync(http, new JsonObject
    {
      ["albums"] = new JsonArray(paris, rome),
      ["folder"] = target,
      ["layout"] = "template",
      ["folderTemplate"] = "{album_folder}/{album}/",
      ["fileNameTemplate"] = "{file_name}",
    }));
    Require(templateByScope.Single(place => place.Id == b).Folder == "Paris",
        $"With albums scope [Paris, Rome], template album fields pick Paris first: {string.Join(", ", templateByScope)}.");
    var templateByList = Places(await PreviewAsync(http, new JsonObject
    {
      ["photos"] = new JsonArray(b, d),
      ["folder"] = target,
      ["layout"] = "template",
      ["folderTemplate"] = "{album_folder}/{album}/",
      ["fileNameTemplate"] = "{file_name}",
    }));
    Require(templateByList.SequenceEqual(new[] { (b, Rome), (d, "") }),
        $"With photos scope, template album fields pick Rome (first in album list) and root for d: {string.Join(", ", templateByList)}.");

    // eight_folders_deep: an album in the deepest of eight folders has nine names in its path.
    string? parent = null;
    var levels = new List<string>();
    for (var level = 1; level <= Minnex.Photos.Sidecar.IntentAlbumCommands.MaxFolderDepth; level++)
    {
      parent = await FolderAsync(http, $"Level {level}", parent);
      levels.Add($"Level {level}");
    }

    var deep = await AlbumAsync(http, "Deep", parent, d);
    var deepPath = string.Join('/', levels.Append("Deep"));
    var deepRows = Places(await PreviewAsync(http, Export(Albums(deep))));
    Require(deepRows.SequenceEqual(new[] { (d, deepPath) }) && deepPath.Split('/').Length == 9, $"The album eight folders deep is written in {deepPath}: {string.Join(", ", deepRows)}.");

    await FolderNamesAsync(http, root, c, Export);
    await SmartAlbumAsync(http, library, travel, a, b, Export, Albums);
    await SiblingNamesAsync(http, year, rome, paris, b, Export, Albums);
    Console.WriteLine("  Export album layout: albums nest in their album folders, a photo in each album that holds it or once, photos in no album at the root, names made folder names.");
  }

  /// <summary>
  /// folder_names: album and album folder names that are no folder names are made folder names; the album list keeps
  /// the stored names.
  /// </summary>
  private static async Task FolderNamesAsync(HttpClient http, string root, string photo, Func<JsonObject, string?, string, string?, JsonObject> export)
  {
    var names = await FolderAsync(http, "Names", null);
    var odd = new List<string>();
    foreach (var name in new[] { "a/b", "..", "x:y?", "CON", "Rome. " })
    {
      odd.Add(await AlbumAsync(http, name, names, photo));
    }

    var dot = await FolderAsync(http, ".", null);
    odd.Add(await AlbumAsync(http, "Inside", dot, photo));
    var scope = new JsonObject { ["albums"] = new JsonArray(odd.Select(id => (JsonNode?)id).ToArray()) };
    var folders = Places(await PreviewAsync(http, export(scope, "each_album", "albums", null))).Where(place => place.Id == photo).Select(place => place.Folder).ToArray();
    var wanted = new[] { "Names/a_b", "Names/_", "Names/x_y_", "Names/_CON", "Names/Rome", "_/Inside" };
    Require(wanted.All(folders.Contains), $"The names are made folder names: {string.Join(", ", folders)}.");

    // The album list of a start with once holds the stored names.
    var listed = Path.Combine(root, "Names");
    var started = await PostAsync(http, "/api/app/exports", export(scope, "once", "albums", listed));
    Require(started.Status == 201, $"The export with once starts: {started.Body.ToJsonString()}.");
    var list = JsonNode.Parse(File.ReadAllText(Path.Combine(listed, "albums.json")))!.AsArray();
    var entry = list.Single(file => file!["name"]!.GetValue<string>() == "c.jpg")!;
    var albums = entry["albums"]!.AsArray().Select(album => (album!["album"]!.GetValue<string>(), string.Join("|", album["album_folder"]!.AsArray().Select(name => name!.GetValue<string>())))).ToArray();
    // The album command keeps a name without its spaces at the end: "Rome. " is stored as "Rome.".
    foreach (var stored in new[] { ("a/b", "Names"), ("..", "Names"), ("x:y?", "Names"), ("CON", "Names"), ("Rome.", "Names"), ("Inside", ".") })
    {
      Require(albums.Contains(stored), $"The album list names {stored} as stored: {entry.ToJsonString()}.");
    }

    Require(!Directory.EnumerateFiles(listed, "*.staged").Any(), "No staged album list stays.");
  }

  /// <summary>smart_album_members: a smart album's members are what it finds now, in the folders of its album folders.</summary>
  private static async Task SmartAlbumAsync(HttpClient http, LibraryViewTestLibrary library, string travel, string a, string b, Func<JsonObject, string?, string, string?, JsonObject> export, Func<string[], JsonObject> albums)
  {
    var created = await IntentAsync(http, "albums.create", new { surface = "albums", payload = new { name = "All", kind = "smart", folderId = travel, selections = new { } } });
    var all = created["created"]!["albumId"]!.GetValue<string>();
    var everyPhoto = (long)library.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';")!;
    var rows = Places(await PreviewAsync(http, export(albums(new[] { all }), "each_album", "albums", null)));
    Require(rows.Count(place => place.Folder == "Travel/All") == everyPhoto, $"The smart album All writes every photo of the library in Travel/All: {string.Join(", ", rows)}.");
    Require(rows.Contains((a, Rome)) && rows.Contains((b, Rome)), $"a and b are also in {Rome}: {string.Join(", ", rows)}.");
  }

  /// <summary>
  /// sibling_names: two albums whose names differ in letter case, and an album folder beside an album of the same name,
  /// each keep their own folder; the later sibling, folders first, takes the short suffix.
  /// </summary>
  private static async Task SiblingNamesAsync(HttpClient http, string year, string rome, string paris, string b, Func<JsonObject, string?, string, string?, JsonObject> export, Func<string[], JsonObject> albums)
  {
    var lower = await AlbumAsync(http, "rome", year, b);
    await FolderAsync(http, "Paris", null);
    var rows = Places(await PreviewAsync(http, export(albums(new[] { rome, lower, paris }), "each_album", "albums", null))).Where(place => place.Id == b).Select(place => place.Folder).ToArray();
    Require(rows.Distinct().Count() == rows.Length && new[] { Rome, "Travel/2019/rome (1)", "Paris (1)" }.All(rows.Contains) && !rows.Contains("Paris"),
        $"Siblings of one folder name each keep a folder, the later with a suffix: {string.Join(", ", rows)}.");
  }

  private static async Task<string> FolderAsync(HttpClient http, string name, string? parentId) =>
      (await IntentAsync(http, "albumFolders.create", new { surface = "albums", payload = new { name, parentId } }))["created"]!["folderId"]!.GetValue<string>();

  private static async Task<string> AlbumAsync(HttpClient http, string name, string? folderId, params string[] photos)
  {
    var created = await IntentAsync(http, "albums.create", new { surface = "albums", payload = new { name, kind = "fixed", folderId } });
    var albumId = created["created"]!["albumId"]!.GetValue<string>();
    await IntentAsync(http, "albums.addItems", new { surface = "library_selection_bar", targets = new[] { albumId }, payload = new { minnexItemIds = photos } });
    return albumId;
  }

  /// <summary>The photo and folder of each file of the visual copy in the first page of a preview, in export order.</summary>
  private static (string Id, string Folder)[] Places(JsonNode preview) => preview["rows"]!.AsArray()
      .Where(row => row!["role"]!.GetValue<string>() == "visual")
      .Select(row => (row!["minnexItemId"]!.GetValue<string>(), row["folder"]!.GetValue<string>()))
      .ToArray();

  private static int Count(JsonNode preview, string field) => preview[field]!.GetValue<int>();


  private static async Task<(int Status, JsonNode Body)> PostAsync(HttpClient http, string path, JsonObject body)
  {
    using var response = await http.PostAsync(path, new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
    return ((int)response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
