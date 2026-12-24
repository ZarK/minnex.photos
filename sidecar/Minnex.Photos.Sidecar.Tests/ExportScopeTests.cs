using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>
/// The photos of an export, through its preview on the engine: a view and an album give what the gallery shows for
/// them, each photo once, and a selection the photos named. The preview checks the request as the start does and
/// writes nothing. The three options put hidden, blurred and sensitive photos in or out of a view and of albums.
/// </summary>
internal static class ExportScopeTests
{
  public static async Task RunAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var a = library.AddItem("a", "2024/a.jpg", "2024-04-01T12:00:00");
    var b = library.AddItem("b", "2024/b.jpg", "2024-04-02T12:00:00");
    var c = library.AddItem("c", "2023/c.jpg", "2023-08-08T08:00:00");
    var d = library.AddItem("d", "2023/d.jpg", "2023-08-09T08:00:00");
    library.MarkAllChecked();
    foreach (var (id, folder) in new[] { (a.Id, "2024"), (b.Id, "2024"), (c.Id, "2023"), (d.Id, "2023") })
    {
      library.Execute("UPDATE minnex_items SET file_name = display_name, folder = $folder WHERE id = $id;", ("$folder", folder), ("$id", id));
    }

    // Two people: photo a is in both, so a view grouped by person shows it twice.
    library.Execute("""
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES
            ('person_anna', 'Anna', 0, 'active', 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
            ('person_ola', 'Ola', 0, 'active', 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES
            ('minnex_item_a', 'person_anna', 1), ('minnex_item_a', 'person_ola', 1), ('minnex_item_b', 'person_anna', 1), ('minnex_item_c', 'person_ola', 1);
        """);
    var target = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-scope-tests", Guid.NewGuid().ToString("N"), "Export");
    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    var http = sidecar.Http;
    var named = new[] { a.Id, b.Id, c.Id, d.Id };

    // A view with a selection: the photos the gallery shows for it, in its order.
    var view = new JsonObject { ["selections"] = new JsonObject { ["date"] = new JsonObject { ["selected"] = new JsonArray("date:2024") } } };
    var shown = await MembersAsync(http, library, view);
    var viewRows = Visual(await PreviewAsync(http, new JsonObject { ["view"] = view.DeepClone(), ["folder"] = target, ["layout"] = "source_folders" }));
    Require(shown.Length == 2 && viewRows.SequenceEqual(shown), $"A view exports the photos the gallery shows for it, in its order: {string.Join(",", viewRows)} against {string.Join(",", shown)}.");

    // A view grouped by person shows photo a twice; the export holds it once.
    var grouped = new JsonObject { ["groupBy"] = "person", ["selections"] = new JsonObject { ["person"] = new JsonObject { ["selected"] = new JsonArray("person:person_anna", "person:person_ola") } } };
    var groupedMembers = await MembersAsync(http, library, grouped);
    var groupedRows = Visual(await PreviewAsync(http, new JsonObject { ["view"] = grouped, ["folder"] = target, ["layout"] = "source_folders" }));
    Require(groupedMembers.Count(id => id == a.Id) == 2, $"The grouped view shows photo a in two groups: {string.Join(",", groupedMembers)}.");
    Require(groupedRows.Count(id => id == a.Id) == 1 && groupedRows.SequenceEqual(groupedMembers.Distinct()), $"The export holds each photo of the grouped view once: {string.Join(",", groupedRows)}.");

    // A smart album and a fixed album that share a photo: each photo once, the first album's photos first.
    var smart = await IntentAsync(http, "albums.create", new { surface = "albums", payload = new { name = "2023", kind = "smart", selections = new { date = new { selected = new[] { new { id = "date:2023", label = "2023" } }, excluded = Array.Empty<object>() } } } });
    var smartId = smart["created"]!["albumId"]!.GetValue<string>();
    var fixedAlbum = await IntentAsync(http, "albums.create", new { surface = "albums", payload = new { name = "Picks", kind = "fixed" } });
    var fixedId = fixedAlbum["created"]!["albumId"]!.GetValue<string>();
    await IntentAsync(http, "albums.addItems", new { surface = "library_selection_bar", targets = new[] { fixedId }, payload = new { minnexItemIds = new[] { c.Id, a.Id } } });
    var smartMembers = await MembersAsync(http, library, new JsonObject { ["scope"] = new JsonObject { ["albumId"] = smartId } });
    var albumRows = Visual(await WaitForPreviewAsync(http, new JsonObject { ["albums"] = new JsonArray(smartId, fixedId), ["folder"] = target, ["layout"] = "source_folders" }, rows => rows.Length == 3));
    Require(albumRows.Length == 3 && albumRows.Count(id => id == c.Id) == 1, $"A photo in two albums is exported once: {string.Join(",", albumRows)}.");
    Require(albumRows.Take(2).SequenceEqual(smartMembers) && albumRows[2] == a.Id, $"The first album's photos come first, in its order: {string.Join(",", albumRows)} against {string.Join(",", smartMembers)}.");

    // A sensitive photo under Hide is out of the view, as in the gallery; a selection names it and holds it.
    foreach (var id in new[] { a.Id, b.Id, c.Id, d.Id })
    {
      library.Execute(
          """
          INSERT OR IGNORE INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, sensitive_scores, source_revision_id, stage_version, read_at)
          SELECT id, 'model', 'vocabulary', 'policy', 'photo', 0.9, 0.1, '{}', shown_revision_id, 1, '2026-01-01' FROM minnex_items WHERE id = $id;
          INSERT OR IGNORE INTO sensitivity_detector_readings (minnex_item_id, state, score, model_id, source_revision_id, source_tier, stage_version, read_at)
          SELECT id, 'read', 0.0, 'detector', shown_revision_id, 'medium', 1, '2026-01-01' FROM minnex_items WHERE id = $id;
          INSERT OR REPLACE INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, standard_state, standard_categories, standard_p, strict_state, strict_categories, strict_p, strictest_state, strictest_categories, strictest_p, override_state, state, out_of_sight, assessed_at)
          VALUES ($id, 1, NULL, 'policy', 'no_faces', 'read', 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, NULL, 'not_sensitive', 0, '2026-01-01');
          """,
          ("$id", id));
    }

    await IntentAsync(http, "settings.set", new { surface = "settings", payload = new { key = "sensitive.enabled", value = true } });
    await IntentAsync(http, "settings.set", new { surface = "settings", payload = new { key = "sensitive.flagged", value = "hide" } });
    await IntentAsync(http, "setSensitivity", new { surface = "photo_view", targets = new[] { d.Id }, payload = new { state = "sensitive" } });
    var everything = Visual(await WaitForPreviewAsync(http, new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders" }, rows => !rows.Contains(d.Id)));
    Require(!everything.Contains(d.Id), $"The view {{}} leaves the hidden photo out: {string.Join(",", everything)}.");
    var selection = Visual(await PreviewAsync(http, new JsonObject { ["photos"] = new JsonArray(d.Id, b.Id), ["folder"] = target, ["layout"] = "source_folders" }));
    Require(selection.SequenceEqual(new[] { d.Id, b.Id }), $"A selection exports the photos named, the hidden one too, in the order named: {string.Join(",", selection)}.");

    // Two photos with one file name in one folder: the preview gives both, the later one with a suffix, on every page.
    var names = new[] { a.Id, b.Id }.ToDictionary(id => id, id => (string)library.Scalar("SELECT file_name FROM minnex_items WHERE id = $id;", ("$id", id))!);
    library.Execute("UPDATE minnex_items SET file_name = 'same', folder = '2024' WHERE id IN ($a, $b);", ("$a", a.Id), ("$b", b.Id));
    var sameNames = await PreviewAsync(http, new JsonObject { ["photos"] = new JsonArray(a.Id, b.Id), ["folder"] = target, ["layout"] = "source_folders" });
    var sameRows = sameNames["rows"]!.AsArray();
    // Each file is followed by its sidecar, which has the name of its file with .xmp and its suffix.
    Require(sameRows.Count == 4 && sameRows.Count(row => row!["suffixed"]!.GetValue<bool>()) == 2
        && sameRows[0]!["name"]!.GetValue<string>() == "same.jpg" && !sameRows[0]!["suffixed"]!.GetValue<bool>()
        && sameRows[1]!["name"]!.GetValue<string>() == "same.jpg.xmp" && !sameRows[1]!["suffixed"]!.GetValue<bool>()
        && sameRows[2]!["name"]!.GetValue<string>() == "same (1).jpg" && sameRows[2]!["suffixed"]!.GetValue<bool>()
        && sameRows[3]!["name"]!.GetValue<string>() == "same (1).jpg.xmp" && sameRows[3]!["suffixed"]!.GetValue<bool>(),
        $"The preview holds both photos, the later with a suffix: {sameRows.ToJsonString()}.");
    var sameId = sameNames["previewId"]!.GetValue<string>();
    var secondPage = await GetJsonAsync(http, $"/api/app/exports/preview/{sameId}/files?offset=2&limit=2");
    Require(secondPage["rows"]!.AsArray() is [{ } secondRow, { } secondSidecar] && secondRow["name"]!.GetValue<string>() == "same (1).jpg" && secondRow["suffixed"]!.GetValue<bool>()
        && secondSidecar["name"]!.GetValue<string>() == "same (1).jpg.xmp" && secondSidecar["role"]!.GetValue<string>() == "sidecar" && secondSidecar["suffixed"]!.GetValue<bool>(),
        $"A later page of the preview gives the same names and the mark: {secondPage.ToJsonString()}.");
    var firstPage = await GetJsonAsync(http, $"/api/app/exports/preview/{sameId}/files?offset=0&limit=1");
    Require(firstPage["rows"]!.AsArray() is [{ } firstRow] && firstRow["name"]!.GetValue<string>() == "same.jpg" && !firstRow["suffixed"]!.GetValue<bool>(),
        $"The first page gives the name without a suffix: {firstPage.ToJsonString()}.");
    var details = await GetJsonAsync(http, $"/api/app/exports/preview/{sameId}/file?minnexItemId={b.Id}&seq=0");
    Require(details["name"]!.GetValue<string>() == "same (1).jpg" && details["exportPath"]!.GetValue<string>().EndsWith("same (1).jpg", StringComparison.Ordinal),
        $"The details of the file give the name with its suffix: {details.ToJsonString()}.");
    Require(sameNames["naming"]!["duplicateNames"]!.GetValue<int>() == 1
        && sameNames["naming"]!["fallbackNames"]!.GetValue<int>() == 0
        && sameNames["naming"]!["fallbackFolders"]!.GetValue<int>() == 0
        && sameNames["naming"]!["shortened"]!.GetValue<int>() == 0,
        $"Same-name preview reports naming.duplicateNames == 1: {sameNames["naming"]!.ToJsonString()}.");
    foreach (var (id, name) in names)
    {
      library.Execute("UPDATE minnex_items SET file_name = $name WHERE id = $id;", ("$name", name), ("$id", id));
    }

    // Template sanitization and fallbacks through HTTP preview: {camera_make}_{camera_model} with missing camera drops
    // to root instead of "_", {person} with missing person falls back to original file name, and duplicate {person}
    // names get automatic numbered suffixes with full naming counts and row flags.
    library.Execute("""
        UPDATE minnex_items SET camera_make = 'Fujifilm', camera_model = 'X-T5' WHERE id = 'minnex_item_a';
        UPDATE minnex_items SET camera_make = NULL, camera_model = NULL WHERE id IN ('minnex_item_b', 'minnex_item_c', 'minnex_item_d');
        DELETE FROM item_people WHERE minnex_item_id = 'minnex_item_c';
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('minnex_item_c', 'person_anna', 1);
        """);
    var tplPreview = await PreviewAsync(http, new JsonObject
    {
      ["photos"] = new JsonArray(a.Id, b.Id, c.Id, d.Id),
      ["folder"] = target,
      ["layout"] = "template",
      ["folderTemplate"] = "{camera_make}_{camera_model}",
      ["fileNameTemplate"] = "{person}",
    });
    var tplMedia = tplPreview["rows"]!.AsArray().Where(row => row!["role"]!.GetValue<string>() != "sidecar").ToArray();
    Require(tplPreview["naming"]!["duplicateNames"]!.GetValue<int>() == 1
        && tplPreview["naming"]!["fallbackNames"]!.GetValue<int>() == 1
        && tplPreview["naming"]!["fallbackFolders"]!.GetValue<int>() == 3
        && tplPreview["naming"]!["shortened"]!.GetValue<int>() == 0,
        $"Template preview naming counts match: {tplPreview["naming"]!.ToJsonString()}.");
    Require(tplMedia.All(row => row!["folder"]!.GetValue<string>() != "_" && row["name"]!.GetValue<string>().Length > 0),
        $"No '_' folder and no empty file name emitted: {tplPreview["rows"]!.ToJsonString()}.");
    Require(tplMedia[0]!["folder"]!.GetValue<string>() == "Fujifilm_X-T5" && tplMedia[0]!["name"]!.GetValue<string>() == "Anna, Ola.jpg"
        && tplMedia[1]!["folder"]!.GetValue<string>() == "" && tplMedia[1]!["name"]!.GetValue<string>() == "Anna.jpg" && !tplMedia[1]!["suffixed"]!.GetValue<bool>()
        && tplMedia[2]!["folder"]!.GetValue<string>() == "" && tplMedia[2]!["name"]!.GetValue<string>() == "Anna (1).jpg" && tplMedia[2]!["suffixed"]!.GetValue<bool>()
        && tplMedia[3]!["folder"]!.GetValue<string>() == "" && tplMedia[3]!["name"]!.GetValue<string>() == "d.jpg" && tplMedia[3]!["fallbackName"]!.GetValue<bool>(),
        $"Template preview resolves folders, duplicates, and fallback name accurately: {tplPreview["rows"]!.ToJsonString()}.");
    var fallbackFileDetail = await GetJsonAsync(http, $"/api/app/exports/preview/{tplPreview["previewId"]!.GetValue<string>()}/file?minnexItemId={d.Id}&seq=0");
    Require(fallbackFileDetail["fallbackName"]!.GetValue<bool>() && !fallbackFileDetail["suffixed"]!.GetValue<bool>(),
        $"Preview file details expose fallbackName flag: {fallbackFileDetail.ToJsonString()}.");

    // {person}_{counter} gives clean 001..004 sequence numbers with zero duplicates or fallbacks, and preserves the
    // photo's global counter when preview pages or file details re-plan a single photo.
    var counterPreview = await PreviewAsync(http, new JsonObject
    {
      ["photos"] = new JsonArray(a.Id, b.Id, c.Id, d.Id),
      ["folder"] = target,
      ["layout"] = "template",
      ["folderTemplate"] = "",
      ["fileNameTemplate"] = "{person}_{counter}",
    });
    var counterMedia = counterPreview["rows"]!.AsArray().Where(row => row!["role"]!.GetValue<string>() != "sidecar").ToArray();
    Require(counterPreview["naming"]!["duplicateNames"]!.GetValue<int>() == 0
        && counterPreview["naming"]!["fallbackNames"]!.GetValue<int>() == 0
        && counterMedia.Select(row => row!["name"]!.GetValue<string>()).SequenceEqual(new[] { "Anna, Ola_001.jpg", "Anna_002.jpg", "Anna_003.jpg", "004.jpg" }),
        $"Counter template names all 4 photos uniquely without duplicates or fallback: {counterPreview["rows"]!.ToJsonString()}.");
    var counterDetail = await GetJsonAsync(http, $"/api/app/exports/preview/{counterPreview["previewId"]!.GetValue<string>()}/file?minnexItemId={c.Id}&seq=0");
    Require(counterDetail["name"]!.GetValue<string>() == "Anna_003.jpg",
        $"Single-photo preview detail keeps global counter 003: {counterDetail.ToJsonString()}.");

    library.Execute("""
        DELETE FROM item_people WHERE minnex_item_id = 'minnex_item_c';
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('minnex_item_c', 'person_ola', 1);
        """);

    await TargetRoutesAndSettingsAsync(http, target);
    // A photo an import is still adding has no file name yet; a selection reads the library itself, so it is seen at once.
    var unnamed = library.AddItem("unnamed", "2022/e.jpg", "2022-01-01T08:00:00");
    await RefusalsAsync(http, target, a.Id, unnamed.Id);
    Require(!Directory.Exists(target), "A preview makes no folder.");
    Console.WriteLine($"  Export scope: a view gives its {shown.Length} photos, a grouped view each photo once, two albums {albumRows.Length} photos, a hidden photo only by selection.");
    await ExportsWhatTheExportFilterShowsAsync();
    await IncludeOptionsAsync();
  }

  /// <summary>
  /// Excluded photos: the default Library view omits them, the Excluded filter view exports them, and includeExcluded: true
  /// exports them alongside included items.
  /// </summary>
  private static async Task ExportsWhatTheExportFilterShowsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var a = library.AddItem("a", "2024/a.jpg", "2024-04-01T12:00:00");
    var b = library.AddItem("b", "2024/b.jpg", "2024-04-02T12:00:00");
    var c = library.AddItem("c", "2023/c.jpg", "2023-08-08T08:00:00");
    var d = library.AddItem("d", "2023/d.jpg", "2023-08-09T08:00:00");
    library.MarkAllChecked();
    foreach (var (id, folder) in new[] { (a.Id, "2024"), (b.Id, "2024"), (c.Id, "2023"), (d.Id, "2023") })
    {
      library.Execute("UPDATE minnex_items SET file_name = display_name, folder = $folder WHERE id = $id;", ("$folder", folder), ("$id", id));
    }

    var target = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-scope-tests", Guid.NewGuid().ToString("N"), "Export");
    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    var http = sidecar.Http;
    await IntentAsync(http, "leaveOut", new { surface = "library_selection_bar", targets = new[] { a.Id, b.Id }, payload = new { } });

    JsonObject View(params string[] selected) => selected.Length == 0
        ? new JsonObject()
        : new JsonObject { ["selections"] = new JsonObject { ["export"] = new JsonObject { ["selected"] = new JsonArray(selected.Select(id => (JsonNode?)id).ToArray()) } } };
    JsonObject ExportOf(JsonObject view, bool includeExcluded = false) => includeExcluded
        ? new() { ["view"] = view, ["folder"] = target, ["layout"] = "source_folders", ["includeExcluded"] = true }
        : new() { ["view"] = view, ["folder"] = target, ["layout"] = "source_folders" };

    // The library takes in the exclusion before the views are read.
    var outMembers = await WaitForMembersAsync(http, library, View("export:out"), members => members.Length == 2);
    var allOut = Visual(await PreviewAsync(http, ExportOf(View("export:out"))));
    Require(allOut.Order().SequenceEqual(new[] { a.Id, b.Id }.Order()) && allOut.SequenceEqual(outMembers),
        $"A view of Excluded exports a and b, the photos the gallery shows for it: {string.Join(",", allOut)} against {string.Join(",", outMembers)}.");
    var plain = Visual(await PreviewAsync(http, ExportOf(View())));
    Require(plain.Order().SequenceEqual(new[] { c.Id, d.Id }.Order()), $"The Library without an Excluded filter omits excluded photos: {string.Join(",", plain)}.");
    var withExcluded = Visual(await PreviewAsync(http, ExportOf(View(), includeExcluded: true)));
    Require(withExcluded.Order().SequenceEqual(new[] { a.Id, b.Id, c.Id, d.Id }.Order()), $"includeExcluded true exports both included and excluded photos: {string.Join(",", withExcluded)}.");
    var includedOnlyWithToggle = Visual(await PreviewAsync(http, ExportOf(View("export:in"), includeExcluded: true)));
    Require(includedOnlyWithToggle.Order().SequenceEqual(new[] { c.Id, d.Id }.Order()), $"An explicit Included filter is respected even when includeExcluded is true: {string.Join(",", includedOnlyWithToggle)}.");
    Require(!Directory.Exists(target), "A preview makes no folder.");
    Console.WriteLine("  Export of Excluded: Excluded filter exports excluded items, default omits them, includeExcluded true includes them.");
  }

  /// <summary>
  /// The options of an export of a view or an album: hidden photos out and blurred photos in by default, as the
  /// gallery shows them; each option puts its kind in or out under each setting of flagged photos. A left-out photo is
  /// never in, an unchecked photo goes as a flagged photo does, and a view or a smart album that chooses in Sensitive itself exports what
  /// it shows.
  /// </summary>
  private static async Task IncludeOptionsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var a = library.AddItem("a", "2024/a.jpg", "2024-04-01T12:00:00");
    var b = library.AddItem("b", "2024/b.jpg", "2024-04-02T12:00:00");
    var c = library.AddItem("c", "2023/c.jpg", "2023-08-08T08:00:00");
    var d = library.AddItem("d", "2023/d.jpg", "2023-08-09T08:00:00");
    var e = library.AddItem("e", "2023/e.jpg", "2023-08-10T08:00:00");
    var f = library.AddItem("f", "2022/f.jpg", "2022-05-05T08:00:00");
    var person = library.AddItem("person", "2019/person.jpg", "2019-01-01T08:00:00");
    var folderOut = library.AddItem("folder", "2019/folder.jpg", "2019-01-02T08:00:00");
    var apple = library.AddItem("apple", "2019/apple.jpg", "2019-01-03T08:00:00");
    library.MarkAllChecked();
    var g = library.AddItem("g", "2021/g.jpg", "2021-03-03T08:00:00");
    foreach (var (id, folder) in new[] { (a.Id, "2024"), (b.Id, "2024"), (c.Id, "2023"), (d.Id, "2023"), (e.Id, "2023"), (f.Id, "2022"), (g.Id, "2021"), (person.Id, "2019"), (folderOut.Id, "2019"), (apple.Id, "2019") })
    {
      library.Execute("UPDATE minnex_items SET file_name = display_name, folder = $folder WHERE id = $id;", ("$folder", folder), ("$id", id));
    }

    // What the gallery keeps out for other reasons: a photo of a hidden person, a photo left out through its folders and a
    // photo hidden in Apple Photos.
    library.Execute("""
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES ('person_hidden', 'Hidden', 1, 'active', 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($person, 'person_hidden', 1);
        INSERT INTO left_out_photos (minnex_item_id, reason, left_at) VALUES ($folder, 'photo', '2026-01-01T00:00:00.000Z');
        """, ("$person", person.Id), ("$folder", folderOut.Id));
    AppleHiddenTests.Hide(library, apple.Id);
    var keptOut = new[] { f.Id, person.Id, folderOut.Id, apple.Id };

    foreach (var id in new[] { a.Id, b.Id, c.Id, d.Id, e.Id, f.Id })
    {
      library.Execute(
          """
          INSERT OR IGNORE INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, sensitive_scores, source_revision_id, stage_version, read_at)
          SELECT id, 'model', 'vocabulary', 'policy', 'photo', 0.9, 0.1, '{}', shown_revision_id, 1, '2026-01-01' FROM minnex_items WHERE id = $id;
          INSERT OR IGNORE INTO sensitivity_detector_readings (minnex_item_id, state, score, model_id, source_revision_id, source_tier, stage_version, read_at)
          SELECT id, 'read', 0.0, 'detector', shown_revision_id, 'medium', 1, '2026-01-01' FROM minnex_items WHERE id = $id;
          INSERT OR REPLACE INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, standard_state, standard_categories, standard_p, strict_state, strict_categories, strict_p, strictest_state, strictest_categories, strictest_p, override_state, state, out_of_sight, assessed_at)
          VALUES ($id, 1, NULL, 'policy', 'no_faces', 'read', 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, NULL, 'not_sensitive', 0, '2026-01-01');
          """,
          ("$id", id));
    }

    var target = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-scope-tests", Guid.NewGuid().ToString("N"), "Export");
    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    var http = sidecar.Http;
    await IntentAsync(http, "setSensitivity", new { surface = "photo_view", targets = new[] { d.Id, e.Id }, payload = new { state = "sensitive" } });
    await IntentAsync(http, "leaveOut", new { surface = "library_selection_bar", targets = new[] { f.Id }, payload = new { } });
    JsonObject View(JsonObject view, params (string Name, bool Value)[] options)
    {
      var body = new JsonObject { ["view"] = view, ["folder"] = target, ["layout"] = "source_folders" };
      foreach (var (name, value) in options)
      {
        body[name] = value;
      }

      return body;
    }

    async Task<string[]> Rows(JsonObject body) => Visual(await PreviewAsync(http, body));

    // Default sensitivity detection is off: sensitive and unchecked items display and export normally.
    var shownDefault = Visual(await WaitForPreviewAsync(http, View(new JsonObject()), rows => rows.Contains(d.Id) && rows.Contains(e.Id) && rows.Contains(g.Id) && !rows.Contains(f.Id)));
    Require(shownDefault.Contains(d.Id) && shownDefault.Contains(e.Id) && shownDefault.Contains(g.Id) && !shownDefault.Contains(f.Id),
        $"Under default sensitivity-off, sensitive and unchecked photos export normally: {string.Join(",", shownDefault)}.");

    // Enable sensitivity detection (defaults to Blur): sensitive and unchecked photos stay in by default, out with includeBlurred false.
    await IntentAsync(http, "settings.set", new { surface = "settings", payload = new { key = "sensitive.enabled", value = true } });
    await IntentAsync(http, "settings.set", new { surface = "settings", payload = new { key = "sensitive.flagged", value = "blur" } });
    var defaults = Visual(await WaitForPreviewAsync(http, View(new JsonObject()), rows => rows.Contains(e.Id) && rows.Contains(d.Id) && !rows.Contains(f.Id)));
    var notBlurred = Visual(await WaitForPreviewAsync(http, View(new JsonObject(), ("includeBlurred", false)), rows => !rows.Contains(e.Id) && !rows.Contains(d.Id) && !rows.Contains(g.Id) && !rows.Contains(f.Id)));
    var gallery = await WaitForMembersAsync(http, library, new JsonObject(), members => members.Contains(e.Id) && members.Contains(d.Id) && !members.Contains(f.Id));
    Require(defaults.Contains(e.Id) && defaults.Contains(d.Id) && !defaults.Contains(f.Id) && defaults.Contains(g.Id) && defaults.SequenceEqual(gallery),
        $"With Blur defaults a view holds what the gallery shows, the blurred photos too: {string.Join(",", defaults)} against {string.Join(",", gallery)}.");
    Require(!notBlurred.Contains(e.Id) && !notBlurred.Contains(d.Id) && notBlurred.SequenceEqual(gallery.Where(id => id != d.Id && id != e.Id && id != g.Id)), $"includeBlurred false takes out sensitive and unchecked photos: {string.Join(",", notBlurred)}.");
    var askedLift = await MembersAsync(http, library, new JsonObject { ["liftedDefaults"] = new JsonArray("sensitive") });
    Require(askedLift.SequenceEqual(gallery), $"POST /api/app/query lifts no default for a body that names liftedDefaults: {string.Join(",", askedLift)}.");
    var everything = await MembersAsync(http, library, new JsonObject { ["includeOutOfSight"] = true });
    var allOptions = await Rows(View(new JsonObject(), ("includeHidden", true), ("includeBlurred", true), ("includeSensitive", true)));
    Require(!keptOut.Any(allOptions.Contains) && !gallery.Any(keptOut.Contains), $"Without includeExcluded, no sensitivity option brings back an excluded photo, a hidden person, a left-out folder, or an Apple-hidden photo: {string.Join(",", allOptions)}.");
    var withExcluded = await Rows(View(new JsonObject(), ("includeExcluded", true)));
    Require(withExcluded.Contains(f.Id) && !withExcluded.Contains(person.Id) && !withExcluded.Contains(folderOut.Id) && !withExcluded.Contains(apple.Id),
        $"includeExcluded true brings back the excluded photo while keeping hidden people, left-out folders, and Apple-hidden photos out: {string.Join(",", withExcluded)}.");
    Require(!(await Rows(View(new JsonObject(), ("includeBlurred", false)))).Contains(g.Id) && (await Rows(View(new JsonObject(), ("includeBlurred", true)))).Contains(g.Id), "The photo whose check has not run goes as a blurred photo does: out with includeBlurred false, in with it true.");

    // Flagged display hide: sensitive and unchecked photos are kept out unless includeSensitive is true.
    await IntentAsync(http, "settings.set", new { surface = "settings", payload = new { key = "sensitive.enabled", value = true } });
    await IntentAsync(http, "settings.set", new { surface = "settings", payload = new { key = "sensitive.flagged", value = "hide" } });
    var hidden = Visual(await WaitForPreviewAsync(http, View(new JsonObject()), rows => !rows.Contains(e.Id) && !rows.Contains(d.Id)));
    var hiddenGallery = await WaitForMembersAsync(http, library, new JsonObject(), members => !members.Contains(e.Id) && !members.Contains(d.Id));
    Require(!hidden.Contains(d.Id) && !hidden.Contains(e.Id) && !hidden.Contains(g.Id) && hidden.Contains(a.Id) && hidden.SequenceEqual(hiddenGallery), $"With Hide, defaults hold what the gallery shows, without sensitive or unchecked photos: {string.Join(",", hidden)} against {string.Join(",", hiddenGallery)}.");
    var withSensitive = await Rows(View(new JsonObject(), ("includeSensitive", true)));
    Require(withSensitive.Contains(d.Id) && withSensitive.Contains(e.Id) && withSensitive.Contains(g.Id), "includeSensitive true adds sensitive and unchecked photos.");
    Require((await Rows(View(new JsonObject(), ("includeBlurred", false)))).SequenceEqual(hidden), "includeBlurred false changes nothing while the setting hides flagged photos.");

    // A fixed album and a smart album: the options act on each under Hide.
    var smart = await IntentAsync(http, "albums.create", new { surface = "albums", payload = new { name = "2023", kind = "smart", selections = new { date = new { selected = new[] { new { id = "date:2023", label = "2023" } }, excluded = Array.Empty<object>() } } } });
    var smartId = smart["created"]!["albumId"]!.GetValue<string>();
    var fixedAlbum = await IntentAsync(http, "albums.create", new { surface = "albums", payload = new { name = "Picks", kind = "fixed" } });
    var fixedId = fixedAlbum["created"]!["albumId"]!.GetValue<string>();
    await IntentAsync(http, "albums.addItems", new { surface = "library_selection_bar", targets = new[] { fixedId }, payload = new { minnexItemIds = new[] { d.Id } } });
    JsonObject Albums(string albumId, params (string Name, bool Value)[] options)
    {
      var body = new JsonObject { ["albums"] = new JsonArray(albumId), ["folder"] = target, ["layout"] = "source_folders" };
      foreach (var (name, value) in options)
      {
        body[name] = value;
      }

      return body;
    }

    var smartDefaults = Visual(await WaitForPreviewAsync(http, Albums(smartId), rows => rows.Contains(c.Id) && !rows.Contains(d.Id)));
    var smartShown = await MembersAsync(http, library, new JsonObject { ["scope"] = new JsonObject { ["albumId"] = smartId } });
    Require(smartDefaults.SequenceEqual(smartShown) && !smartDefaults.Contains(d.Id) && !smartDefaults.Contains(e.Id), $"A smart album with defaults holds what it shows: {string.Join(",", smartDefaults)} against {string.Join(",", smartShown)}.");
    var smartSensitive = await Rows(Albums(smartId, ("includeSensitive", true)));
    Require(smartSensitive.Contains(d.Id) && smartSensitive.Contains(e.Id), $"includeSensitive true adds sensitive photos to a smart album: {string.Join(",", smartSensitive)}.");
    var fixedSensitive = await Rows(Albums(fixedId, ("includeSensitive", true)));
    Require(fixedSensitive.SequenceEqual(new[] { d.Id }), $"includeSensitive true adds the sensitive photo to a fixed album: {string.Join(",", fixedSensitive)}.");
    await RefusedAsync(http, Body(Albums(fixedId)), 400, "VALIDATION_ERROR", "albums", "The export holds no photos.");

    // A view or a smart album that chooses in Sensitive itself, and a view of everything out of sight, export what they show.
    var blurredState = new JsonObject { ["selections"] = new JsonObject { ["sensitive"] = new JsonObject { ["selected"] = new JsonArray("sensitive:state:blurred") } } };
    var blurredShown = await MembersAsync(http, library, blurredState);
    Require(blurredShown.Contains(d.Id) && blurredShown.Contains(e.Id), $"The gallery shows sensitive photos when Sensitive chooses Blurred: {string.Join(",", blurredShown)}.");
    Require((await Rows(View((JsonObject)blurredState.DeepClone()))).SequenceEqual(blurredShown), "A view that chooses Sensitive exports it with the defaults.");
    Require((await Rows(View((JsonObject)blurredState.DeepClone(), ("includeBlurred", false)))).SequenceEqual(blurredShown), "and with includeBlurred false.");
    var outOfSight = await Rows(View(new JsonObject { ["includeOutOfSight"] = true }));
    Require(outOfSight.SequenceEqual(everything) && new[] { a.Id, b.Id, c.Id, d.Id, e.Id, f.Id }.All(outOfSight.Contains), $"A view of everything out of sight exports what the query returns for it: {string.Join(",", outOfSight)} against {string.Join(",", everything)}.");
    var sensitiveAlbum = await IntentAsync(http, "albums.create", new { surface = "albums", payload = new { name = "Sensitive", kind = "smart", selections = new { sensitive = new { selected = new[] { new { id = "sensitive:state:blurred", label = "Blurred" } }, excluded = Array.Empty<object>() } } } });
    var sensitiveAlbumId = sensitiveAlbum["created"]!["albumId"]!.GetValue<string>();
    Require(Visual(await WaitForPreviewAsync(http, Albums(sensitiveAlbumId), rows => rows.Length > 0)).SequenceEqual(blurredShown), "A smart album that chooses Blurred exports sensitive photos with the defaults.");
    Require((await Rows(Albums(sensitiveAlbumId, ("includeBlurred", false)))).SequenceEqual(blurredShown), "and with includeBlurred false.");

    var excludedFixed = await IntentAsync(http, "albums.create", new { surface = "albums", payload = new { name = "WithExcluded", kind = "fixed" } });
    var excludedFixedId = excludedFixed["created"]!["albumId"]!.GetValue<string>();
    await IntentAsync(http, "albums.addItems", new { surface = "library_selection_bar", targets = new[] { excludedFixedId }, payload = new { minnexItemIds = new[] { a.Id, f.Id } } });
    Require((await Rows(Albums(excludedFixedId))).SequenceEqual(new[] { a.Id }), "A fixed album omits its excluded photo by default.");
    Require((await Rows(Albums(excludedFixedId, ("includeExcluded", true)))).Order().SequenceEqual(new[] { a.Id, f.Id }.Order()), "includeExcluded true includes the excluded photo in a fixed album.");

    var excludedSmart = await IntentAsync(http, "albums.create", new { surface = "albums", payload = new { name = "ExcludedOnly", kind = "smart", selections = new { export = new { selected = new[] { new { id = "export:out", label = "Excluded" } }, excluded = Array.Empty<object>() } } } });
    var excludedSmartId = excludedSmart["created"]!["albumId"]!.GetValue<string>();
    Require(Visual(await WaitForPreviewAsync(http, Albums(excludedSmartId), rows => rows.Length > 0)).SequenceEqual(new[] { f.Id }), "A smart album that chooses Excluded exports its excluded photo by default.");

    // The setting of flagged photos show: sensitive and unchecked photos are shown as they are, with every option.
    await IntentAsync(http, "settings.set", new { surface = "settings", payload = new { key = "sensitive.flagged", value = "show" } });
    await WaitForPreviewAsync(http, View(new JsonObject()), rows => rows.Contains(e.Id) && rows.Contains(d.Id));
    foreach (var options in new[] { Array.Empty<(string, bool)>(), new[] { ("includeBlurred", false) }, new[] { ("includeSensitive", false), ("includeBlurred", false) } })
    {
      var rows = await Rows(View(new JsonObject(), options));
      Require(rows.Contains(d.Id) && rows.Contains(e.Id) && rows.Contains(g.Id), $"With the setting show, sensitive and unchecked photos are in with {string.Join(",", options)}: {string.Join(",", rows)}.");
    }

    // The refusals name their field; a selection is exported as it is given.
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders", ["includeExcluded"] = "yes" }), 400, "VALIDATION_ERROR", "includeExcluded", "includeExcluded must be true or false.");
    await RefusedAsync(http, Body(new JsonObject { ["photos"] = new JsonArray(f.Id), ["folder"] = target, ["layout"] = "source_folders", ["includeExcluded"] = true }), 400, "VALIDATION_ERROR", "includeExcluded", "includeExcluded is for an export of albums or a view. A list of photos is exported as it is given.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders", ["includeHidden"] = "yes" }), 400, "VALIDATION_ERROR", "includeHidden", "includeHidden must be true or false.");
    await RefusedAsync(http, Body(new JsonObject { ["photos"] = new JsonArray(d.Id), ["folder"] = target, ["layout"] = "source_folders", ["includeHidden"] = true }), 400, "VALIDATION_ERROR", "includeHidden", "includeHidden is for an export of albums or a view. A list of photos is exported as it is given.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders", ["embedMetadataInFiles"] = "yes" }), 400, "VALIDATION_ERROR", "embedMetadataInFiles", "embedMetadataInFiles must be true or false.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders", ["includeCompanionRaw"] = 1 }), 400, "VALIDATION_ERROR", "includeCompanionRaw", "includeCompanionRaw must be true or false.");
    // Unlike include-filter options, embedMetadataInFiles and includeCompanionRaw apply to all three scopes including photos selection.
    Require((await Rows(new JsonObject { ["photos"] = new JsonArray(d.Id, f.Id), ["folder"] = target, ["layout"] = "source_folders", ["embedMetadataInFiles"] = true, ["includeCompanionRaw"] = true })).SequenceEqual(new[] { d.Id, f.Id }), "A selection accepts embedMetadataInFiles and includeCompanionRaw.");
    Require((await Rows(new JsonObject { ["photos"] = new JsonArray(d.Id, f.Id), ["folder"] = target, ["layout"] = "source_folders" })).SequenceEqual(new[] { d.Id, f.Id }), "A selection exports hidden and excluded photos as given.");
    await SourceFolderOverlapRefusedAsync(http, library.SourceRoot, d.Id);
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    var cancelledRequest = false;
    try
    {
      await http.PostAsync("/api/app/exports/preview", new StringContent(Body(View(new JsonObject(), ("includeExcluded", true))), Encoding.UTF8, "application/json"), cancelled.Token);
    }
    catch (OperationCanceledException)
    {
      cancelledRequest = true;
    }
    Require(cancelledRequest, "A cancelled export preview request terminates instead of returning partial results.");
    Require(!Directory.Exists(target), "A preview makes no folder.");
    Console.WriteLine($"  Export options: excluded, hidden, blurred, and sensitive toggles behave per scope and setting.");
  }

  /// <summary>
  /// Previewing or starting an export into a library source folder, a subfolder of one, a parent/ancestor containing one,
  /// a traversal resolving into one, or a junction/symlink pointing into one fails validation with field folder before
  /// creating any folder or file. A sibling folder that merely shares a name prefix is allowed.
  /// </summary>
  private static async Task SourceFolderOverlapRefusedAsync(HttpClient http, string sourceRoot, string photoId)
  {
    const string InsideMessage = "Export folder cannot be a library source folder or inside one. Choose a folder outside your library.";
    const string ParentMessage = "Export folder cannot contain a library source folder. Choose a folder outside your library.";
    var child = Path.Combine(sourceRoot, "nested", "exports");
    var parent = Path.GetDirectoryName(sourceRoot)!;
    var driveRoot = Path.GetPathRoot(sourceRoot)!;
    var traversal = Path.Combine(sourceRoot, "sub", "..", "nested");
    var siblingPrefix = sourceRoot + "Export";
    var linkRoot = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-source-link", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(linkRoot);
    var junctionToSource = Path.Combine(linkRoot, "linked-source");
    ExportStageTests.CreateJunction(junctionToSource, sourceRoot);
    var junctionChild = Path.Combine(junctionToSource, "child-export");
    try
    {
      var cases = new[]
      {
        (Folder: sourceRoot, Message: InsideMessage),
        (Folder: child, Message: InsideMessage),
        (Folder: traversal, Message: InsideMessage),
        (Folder: junctionToSource, Message: InsideMessage),
        (Folder: junctionChild, Message: InsideMessage),
        (Folder: parent, Message: ParentMessage),
        (Folder: driveRoot, Message: ParentMessage),
      };
      foreach (var (folder, expectedMessage) in cases)
      {
        var body = Body(new JsonObject { ["photos"] = new JsonArray(photoId), ["folder"] = folder, ["layout"] = "source_folders" });
        await RefusedAsync(http, body, 400, "VALIDATION_ERROR", "folder", expectedMessage);
        using var startResponse = await http.PostAsync("/api/app/exports", new StringContent(body, Encoding.UTF8, "application/json"));
        await RequireErrorAsync(startResponse, 400, "VALIDATION_ERROR", "folder", expectedMessage, body);
      }

      Require(!Directory.Exists(child), "A refused child folder inside a source folder is never created.");
      Require(!Directory.Exists(junctionChild), "A refused child folder through a junction into a source folder is never created.");

      // Positive control: a sibling folder whose name begins with the source folder's name is outside the source folder.
      var allowed = await PreviewAsync(http, new JsonObject { ["photos"] = new JsonArray(photoId), ["folder"] = siblingPrefix, ["layout"] = "source_folders" });
      Require(allowed["items"]!.GetValue<int>() == 1 && !Directory.Exists(siblingPrefix), "A sibling folder sharing a prefix with a source folder is allowed.");
    }
    finally
    {
      if (Directory.Exists(junctionToSource))
      {
        Directory.Delete(junctionToSource);
      }

      TestFileSystem.DeleteDirectoryWithRetry(linkRoot);
    }
  }

  private static async Task RefusalsAsync(HttpClient http, string target, string photo, string unnamed)
  {
    await RefusedAsync(http, "[]", 400, "VALIDATION_ERROR", "body", "The body must be JSON.");
    await RefusedAsync(http, "not json", 400, "VALIDATION_ERROR", "body", "The body must be JSON.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders", ["format"] = "jpeg" }), 400, "VALIDATION_ERROR", "format", "'format' is not a setting of an export.");
    await RefusedAsync(http, Body(new JsonObject { ["folder"] = target, ["layout"] = "source_folders" }), 400, "VALIDATION_ERROR", "scope", "Give one of albums, view and photos.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["photos"] = new JsonArray(photo), ["folder"] = target, ["layout"] = "source_folders" }), 400, "VALIDATION_ERROR", "scope", "Give one of albums, view and photos.");
    await RefusedAsync(http, Body(new JsonObject { ["albums"] = new JsonArray(), ["photos"] = new JsonArray(), ["folder"] = target, ["layout"] = "source_folders" }), 400, "VALIDATION_ERROR", "scope", "Give one of albums, view and photos.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["layout"] = "source_folders" }), 400, "VALIDATION_ERROR", "folder", "folder is required: the absolute path of the target folder.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = "Export", ["layout"] = "source_folders" }), 400, "VALIDATION_ERROR", "folder", "folder is required: the absolute path of the target folder.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["target"] = 3 }), 400, "VALIDATION_ERROR", "target", "target must be one of apple_photos, apple_photos_osxphotos, google_photos, lightroom, generic.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["target"] = "lightroom_classic" }), 400, "VALIDATION_ERROR", "target", "target must be one of apple_photos, apple_photos_osxphotos, google_photos, lightroom, generic.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "folders" }), 400, "VALIDATION_ERROR", "layout", "layout must be source_folders, albums or template.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = 123 }), 400, "VALIDATION_ERROR", "layout", "layout must be source_folders, albums or template.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["target"] = "generic", ["layout"] = "albums" }), 400, "VALIDATION_ERROR", "albumCopies", "albumCopies is required with the layout albums: each_album or once.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders", ["fileNameTemplate"] = "{file_name}" }), 400, "VALIDATION_ERROR", "fileNameTemplate", "'fileNameTemplate' is a setting of the layout template only.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["sidecar"] = "exiftool_json" }), 400, "VALIDATION_ERROR", "sidecar", "sidecar must be xmp.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["target"] = "apple_photos_osxphotos", ["sidecar"] = 42 }), 400, "VALIDATION_ERROR", "sidecar", "sidecar must be xmp.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders", ["editedVersions"] = "yes" }), 400, "VALIDATION_ERROR", "editedVersions", "editedVersions must be true or false.");
    await RefusedAsync(http, Body(new JsonObject { ["photos"] = new JsonArray(photo), ["folder"] = target, ["layout"] = "source_folders", ["editedVersions"] = 1 }), 400, "VALIDATION_ERROR", "editedVersions", "editedVersions must be true or false.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders", ["aiValues"] = "yes" }), 400, "VALIDATION_ERROR", "aiValues", "aiValues must be true or false.");
    await RefusedAsync(http, Body(new JsonObject { ["photos"] = new JsonArray(photo), ["folder"] = target, ["layout"] = "source_folders", ["aiValues"] = "yes" }), 400, "VALIDATION_ERROR", "aiValues", "aiValues must be true or false.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders", ["allRegions"] = 1 }), 400, "VALIDATION_ERROR", "allRegions", "allRegions must be true or false.");
    await RefusedAsync(http, Body(new JsonObject { ["photos"] = new JsonArray(photo), ["folder"] = target, ["layout"] = "source_folders", ["allRegions"] = 1 }), 400, "VALIDATION_ERROR", "allRegions", "allRegions must be true or false.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "template", ["folderTemplate"] = "{city}/", ["fileNameTemplate"] = "{file_name}" }), 400, "VALIDATION_ERROR", "folderTemplate", null);
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "template", ["folderTemplate"] = "../escape", ["fileNameTemplate"] = "{file_name}" }), 400, "VALIDATION_ERROR", "folderTemplate", "'..' is not a folder name.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject { ["groupBy"] = "weather" }, ["folder"] = target, ["layout"] = "source_folders" }), 400, "VALIDATION_ERROR", "view.groupBy", null);
    await RefusedAsync(http, Body(new JsonObject { ["albums"] = new JsonArray("album_unknown"), ["folder"] = target, ["layout"] = "source_folders" }), 400, "VALIDATION_ERROR", "albums", "Album 'album_unknown' was not found.");
    await RefusedAsync(http, Body(new JsonObject { ["photos"] = new JsonArray(photo, "minnex_item_unknown"), ["folder"] = target, ["layout"] = "source_folders" }), 400, "VALIDATION_ERROR", "photos", "Photo 'minnex_item_unknown' was not found.");
    await RefusedAsync(http, Body(new JsonObject { ["view"] = new JsonObject { ["selections"] = new JsonObject { ["date"] = new JsonObject { ["selected"] = new JsonArray("date:1999") } } }, ["folder"] = target, ["layout"] = "source_folders" }), 400, "VALIDATION_ERROR", "view", "The export holds no photos.");
    await RefusedAsync(http, Body(new JsonObject { ["photos"] = new JsonArray(photo, unnamed), ["folder"] = target, ["layout"] = "source_folders" }), 409, "export_not_ready", null, "1 photos are still being added. Start the export when they are done.");

    using (var unknown = await http.GetAsync("/api/app/exports/preview/preview_unknown/files"))
    {
      await RequireErrorAsync(unknown, 404, "NOT_FOUND", null, "That export preview is not known.");
    }

    var preview = await PreviewAsync(http, new JsonObject { ["photos"] = new JsonArray(photo), ["folder"] = target, ["layout"] = "source_folders" });
    var previewId = preview["previewId"]!.GetValue<string>();
    foreach (var (query, field, message) in new[] { ("offset=-1", "offset", "offset is 0 or more."), ("limit=0", "limit", "limit is 1 to 500."), ("limit=501", "limit", "limit is 1 to 500."), ("offset=x", "offset", "offset is 0 or more.") })
    {
      using var response = await http.GetAsync($"/api/app/exports/preview/{previewId}/files?{query}");
      await RequireErrorAsync(response, 400, "VALIDATION_ERROR", field, message);
    }

    using (var job = await http.GetAsync("/api/app/exports/job_unknown"))
    {
      await RequireErrorAsync(job, 404, "NOT_FOUND", null, "Export 'job_unknown' was not found.");
    }

    using (var badStart = await http.PostAsync("/api/app/exports", new StringContent(Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["target"] = "lightroom_classic" }), Encoding.UTF8, "application/json")))
    {
      await RequireErrorAsync(badStart, 400, "VALIDATION_ERROR", "target", "target must be one of apple_photos, apple_photos_osxphotos, google_photos, lightroom, generic.");
    }

    using (var badSidecarStart = await http.PostAsync("/api/app/exports", new StringContent(Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["sidecar"] = "exiftool_json" }), Encoding.UTF8, "application/json")))
    {
      await RequireErrorAsync(badSidecarStart, 400, "VALIDATION_ERROR", "sidecar", "sidecar must be xmp.");
    }
  }

  /// <summary>
  /// GET and HEAD /api/app/exports/targets list the five targets in order with their defaults, and preview returns the
  /// effective settings object (with target defaults applied and scope keys removed).
  /// </summary>
  private static async Task TargetRoutesAndSettingsAsync(HttpClient http, string target)
  {
    var listed = await GetJsonAsync(http, "/api/app/exports/targets");
    var targets = listed["targets"]!.AsArray();
    Require(targets.Select(entry => entry!["id"]!.GetValue<string>()).SequenceEqual(new[] { "apple_photos", "apple_photos_osxphotos", "google_photos", "lightroom", "generic" }),
        $"GET /api/app/exports/targets lists the five targets in order: {listed.ToJsonString()}.");
    var osxphotos = targets[1]!;
    Require(osxphotos["name"]!.GetValue<string>() == "Apple Photos through osxphotos import"
        && osxphotos["defaults"]!["layout"]?.GetValue<string>() == "albums"
        && osxphotos["defaults"]!["albumCopies"]?.GetValue<string>() == "each_album"
        && osxphotos["defaults"]!["sidecar"]?.GetValue<string>() == "xmp"
        && osxphotos["defaults"]!.AsObject().Count == 3,
        $"apple_photos_osxphotos lists layout albums, albumCopies each_album, and sidecar xmp: {osxphotos.ToJsonString()}.");
    foreach (var index in new[] { 0, 2, 3, 4 })
    {
      Require(targets[index]!["defaults"]!.AsObject().Count == 0, $"Target {targets[index]!["id"]} has empty defaults: {targets[index]!.ToJsonString()}.");
    }

    using (var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/api/app/exports/targets")))
    {
      Require(head.StatusCode == HttpStatusCode.OK, $"HEAD /api/app/exports/targets returns 200: {(int)head.StatusCode}.");
    }

    var openApiJson = await GetJsonAsync(http, "/api/app/openapi.json");
    Require(openApiJson["paths"]?["/exports/targets"]?["get"] is not null, "OpenAPI JSON includes GET /exports/targets.");
    var openApiYaml = await http.GetStringAsync("/api/app/openapi.yaml");
    Require(openApiYaml.Contains("  /exports/targets:", StringComparison.Ordinal), "OpenAPI YAML includes /exports/targets.");

    // Preview with apple_photos_osxphotos and omitted layout/albumCopies/sidecar returns filled defaults without scope keys.
    var osxPreview = await PreviewAsync(http, new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["target"] = "apple_photos_osxphotos" });
    var osxSettings = osxPreview["settings"]!.AsObject();
    Require(osxSettings["target"]?.GetValue<string>() == "apple_photos_osxphotos"
        && osxSettings["layout"]?.GetValue<string>() == "albums"
        && osxSettings["albumCopies"]?.GetValue<string>() == "each_album"
        && osxSettings["sidecar"]?.GetValue<string>() == "xmp"
        && !osxSettings.ContainsKey("view"),
        $"Preview settings hold osxphotos target and filled defaults without scope: {osxSettings.ToJsonString()}.");

    // Start and GET /api/app/exports/{jobId} for apple_photos_osxphotos carry settings.sidecar = xmp; generic omits sidecar.
    var startFolder = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-scope-tests", Guid.NewGuid().ToString("N"), "StartOsx");
    var genericStartFolder = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-scope-tests", Guid.NewGuid().ToString("N"), "StartGeneric");
    try
    {
      using var osxStartResponse = await http.PostAsync("/api/app/exports", new StringContent(Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = startFolder, ["target"] = "apple_photos_osxphotos" }), Encoding.UTF8, "application/json"));
      var osxStartText = await osxStartResponse.Content.ReadAsStringAsync();
      Require(osxStartResponse.StatusCode == HttpStatusCode.Created, $"Start export with apple_photos_osxphotos returns 201: {(int)osxStartResponse.StatusCode} {osxStartText}");
      var osxStartBody = JsonNode.Parse(osxStartText)!;
      Require(osxStartBody["settings"]?["sidecar"]?.GetValue<string>() == "xmp",
          $"Start settings hold sidecar xmp for apple_photos_osxphotos: {osxStartText}");
      var osxJobId = osxStartBody["jobId"]!.GetValue<string>();
      var osxReport = await GetJsonAsync(http, $"/api/app/exports/{osxJobId}");
      Require(osxReport["settings"]?["sidecar"]?.GetValue<string>() == "xmp",
          $"GET /api/app/exports/{{jobId}} holds sidecar xmp for apple_photos_osxphotos: {osxReport.ToJsonString()}.");
      await http.PatchAsync($"/api/app/jobs/{osxJobId}/cancel", null);

      using var genericStartResponse = await http.PostAsync("/api/app/exports", new StringContent(Body(new JsonObject { ["view"] = new JsonObject(), ["folder"] = genericStartFolder, ["target"] = "generic" }), Encoding.UTF8, "application/json"));
      var genericStartText = await genericStartResponse.Content.ReadAsStringAsync();
      Require(genericStartResponse.StatusCode == HttpStatusCode.Created, $"Start export with generic returns 201: {(int)genericStartResponse.StatusCode} {genericStartText}");
      var genericStartBody = JsonNode.Parse(genericStartText)!;
      Require(!genericStartBody["settings"]!.AsObject().ContainsKey("sidecar"),
          $"Start settings omit sidecar for generic: {genericStartText}");
      var genericJobId = genericStartBody["jobId"]!.GetValue<string>();
      var genericReport = await GetJsonAsync(http, $"/api/app/exports/{genericJobId}");
      Require(!genericReport["settings"]!.AsObject().ContainsKey("sidecar"),
          $"GET /api/app/exports/{{jobId}} omits sidecar for generic: {genericReport.ToJsonString()}.");
      await http.PatchAsync($"/api/app/jobs/{genericJobId}/cancel", null);
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(Path.GetDirectoryName(startFolder)!);
      TestFileSystem.DeleteDirectoryWithRetry(Path.GetDirectoryName(genericStartFolder)!);
    }

    // Preview with generic and omitted layout defaults to source_folders and omits albumCopies and sidecar.
    var genericPreview = await PreviewAsync(http, new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["target"] = "generic" });
    var genericSettings = genericPreview["settings"]!.AsObject();
    Require(genericSettings["target"]?.GetValue<string>() == "generic"
        && genericSettings["layout"]?.GetValue<string>() == "source_folders"
        && !genericSettings.ContainsKey("albumCopies")
        && !genericSettings.ContainsKey("sidecar"),
        $"Preview settings for generic default layout to source_folders without albumCopies or sidecar: {genericSettings.ToJsonString()}.");

    // Preview with omitted target and omitted layout succeeds with source_folders and no target or sidecar key.
    var barePreview = await PreviewAsync(http, new JsonObject { ["view"] = new JsonObject(), ["folder"] = target });
    var bareSettings = barePreview["settings"]!.AsObject();
    Require(!bareSettings.ContainsKey("target")
        && bareSettings["layout"]?.GetValue<string>() == "source_folders"
        && !bareSettings.ContainsKey("sidecar"),
        $"Preview with omitted target and layout defaults to source_folders without sidecar: {bareSettings.ToJsonString()}.");
  }

  internal static async Task RefusedAsync(HttpClient http, string body, int status, string code, string? field, string? message)
  {
    using var response = await http.PostAsync("/api/app/exports/preview", new StringContent(body, Encoding.UTF8, "application/json"));
    await RequireErrorAsync(response, status, code, field, message, body);
  }

  private static async Task RequireErrorAsync(HttpResponseMessage response, int status, string code, string? field, string? message, string? body = null)
  {
    var text = await response.Content.ReadAsStringAsync();
    var error = JsonNode.Parse(text)!["error"]!;
    Require((int)response.StatusCode == status && error["code"]!.GetValue<string>() == code
        && (field is null || error["details"]?["field"]?.GetValue<string>() == field)
        && (message is null || error["message"]!.GetValue<string>() == message),
        $"{body ?? response.RequestMessage?.RequestUri?.ToString()} is refused with {status} {code} {field} '{message}': {(int)response.StatusCode} {text}");
  }

  internal static string Body(JsonObject body) => body.ToJsonString();

  internal static async Task<JsonNode> PreviewAsync(HttpClient http, JsonObject body)
  {
    using var response = await http.PostAsync("/api/app/exports/preview", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
    var text = await response.Content.ReadAsStringAsync();
    Require(response.StatusCode == HttpStatusCode.OK, $"The preview of {body.ToJsonString()} answers: {(int)response.StatusCode} {text}");
    return JsonNode.Parse(text)!;
  }

  /// <summary>Asks for a preview every 200 ms for at most 20 s until its rows are as wanted, while the library takes in a change.</summary>
  private static async Task<JsonNode> WaitForPreviewAsync(HttpClient http, JsonObject body, Func<string[], bool> wanted)
  {
    var deadline = DateTime.UtcNow.AddSeconds(20);
    while (true)
    {
      var preview = await PreviewAsync(http, body);
      if (wanted(Visual(preview)) || DateTime.UtcNow > deadline)
      {
        return preview;
      }

      await Task.Delay(200);
    }
  }

  /// <summary>Asks for the members of a query every 200 ms for at most 20 s until they are as wanted.</summary>
  private static async Task<string[]> WaitForMembersAsync(HttpClient http, LibraryViewTestLibrary library, JsonObject body, Func<string[], bool> wanted)
  {
    var deadline = DateTime.UtcNow.AddSeconds(20);
    while (true)
    {
      var members = await MembersAsync(http, library, body);
      if (wanted(members) || DateTime.UtcNow > deadline)
      {
        return members;
      }

      await Task.Delay(200);
    }
  }

  internal static async Task<JsonNode> GetJsonAsync(HttpClient http, string path)
  {
    using var response = await http.GetAsync(path);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{path} answers: {(int)response.StatusCode} {text}");
    return JsonNode.Parse(text)!;
  }

  private static string[] Visual(JsonNode preview) => preview["rows"]!.AsArray()
      .Where(row => row!["role"]!.GetValue<string>() == "visual")
      .Select(row => row!["minnexItemId"]!.GetValue<string>())
      .ToArray();

  /// <summary>The minnex items of the members of <c>POST /api/app/query</c> for the body, in their order.</summary>
  private static async Task<string[]> MembersAsync(HttpClient http, LibraryViewTestLibrary library, JsonObject body)
  {
    using var response = await http.PostAsync("/api/app/query", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"The query {body.ToJsonString()} answers: {(int)response.StatusCode} {text}");
    return JsonNode.Parse(text)!["columns"]!["members"]!.AsArray()
        .Select(ordinal => (string)library.Scalar("SELECT id FROM minnex_items WHERE ordinal = $ordinal;", ("$ordinal", ordinal!.GetValue<int>()))!)
        .ToArray();
  }

  internal static async Task<JsonNode> IntentAsync(HttpClient http, string command, object body)
  {
    using var response = await http.PostAsJsonAsync($"/api/app/intent/{command}", body);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{command} answers: {(int)response.StatusCode} {text}");
    return JsonNode.Parse(text)!;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
