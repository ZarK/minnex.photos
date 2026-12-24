using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The library queries over a real library view: the view query's parsing, scopes and grouping, the
/// grid index in both encodings, the tile window, the dimensions, suggestions, representatives,
/// timeline segments, the four searches, and the cancellation of superseded requests.
/// </summary>
internal static class LibraryQueryServiceTests
{
  public static async Task RunAsync()
  {
    RejectsInvalidQueriesWithTheField();
    await AnswersTheViewQueryAsAGridIndexAsync();
    await HidesLeftOutMinnexItemsUntilAFilterShowsThemAsync();
    await ExcludedDimensionListsIncludedAndExcludedOnlyAsync();
    await LiftsOneDefaultExclusionAsync();
    await NarrowsByScopesAsync();
    await TheScopeOfNameRegionsWithoutAFaceListsThesePhotosAsync();
    await ReadsTheTileWindowAsync();
    await ListsDimensionsWithValuesAsync();
    await SuggestsValuesPicturesAndWrittenWordsAsync();
    await PicksRepresentativesAsync();
    await PicksALeftOutPhotoOnlyWhenItIsChosenAsync();
    await PicksCoversOfManySetsInOneReadAsync();
    await KeepsMapResultsWhileTheViewIsTheSameAsync();
    await CutsTimelineSegmentsAsync();
    await SearchesPicturesByWordsAndLooksAsync();
    await SearchesTextAndColoursAsync();
    await CancelsSupersededRequestsAsync();
    await KeepsTheSummaryCurrentWithTheTimelineAsync();
    await SummaryReturnsCachedJsonImmediatelyWhileBackgroundRefreshRunsAsync();
    await AnswersFromTheFirstPartOfABuildAndWhileRowsChangeAsync();
  }

  private static void RejectsInvalidQueriesWithTheField()
  {
    void Rejects(string json, string field)
    {
      using var document = JsonDocument.Parse(json);
      try
      {
        LibraryQueryRequest.Parse(document.RootElement);
      }
      catch (LibraryQueryValidationException ex)
      {
        Require(ex.Field == field, $"'{json}' should name field '{field}', named '{ex.Field}'.");
        return;
      }

      throw new InvalidOperationException($"'{json}' should be rejected.");
    }

    Rejects("""{"selections":{"place":{"selected":"x"}}}""", "selections.place.selected");
    Rejects("""{"selections":{"place":{"selected":[""]}}}""", "selections.place.selected[0]");
    Rejects("""{"groupBy":"weather"}""", "groupBy");
    Rejects("""{"sort":"random"}""", "sort");
    Rejects("""{"scope":{"ordinals":[1,-2]}}""", "scope.ordinals[1]");
    Rejects("""{"scope":{"nameRegionsWithoutFace":"yes"}}""", "scope.nameRegionsWithoutFace");
    Rejects("""{"search":{"kind":"photos"}}""", "search.value");
    Rejects("""{"search":{"kind":"magic","value":"x"}}""", "search.kind");
    Rejects("""{"colorMatch":{"lab":[120,0,0]}}""", "colorMatch");
    Rejects("""{"stacks":"yes"}""", "stacks");
    Rejects("""{"counts":[{"levels":["x"]}]}""", "counts[0].dimension");

    using var saved = JsonDocument.Parse("""{"selections":{"person":{"selected":[{"id":"person:1","label":"Anna"}],"excluded":["person:2"]}},"search":{"kind":"color","value":{"lab":[50,10,-5]}},"groupBy":"match"}""");
    var parsed = LibraryQueryRequest.Parse(saved.RootElement);
    Require(parsed.Selections["person"].Selected.Single() == "person:1" && parsed.Selections["person"].Excluded.Single() == "person:2", "Saved selections of { id, label } and live ids both read.");
    Require(parsed.Search is null && parsed.ColorMatch?.Lab == (50, 10, -5), "A colour search is a colour match, which is a scope.");
    Require(parsed.GroupBy == "date", "Match grouping without a ranking search groups by date.");
  }

  private static async Task AnswersTheViewQueryAsAGridIndexAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var a = library.AddItem("q1", "2024/a.jpg", "2024-07-14T10:30:05", aspectRatio: 0.75);
    var b = library.AddItem("q2", "2024/b.jpg", "2024-07-14T00:00:00", "date");
    var c = library.AddItem("q3", "2023/c.jpg", "2023-05-01T00:00:00", "year");
    var d = library.AddItem("q4", "misc/d.jpg", capturedAt: null);
    var v = library.AddItem("q5", "2024/v.mov", "2024-06-01T08:00:00", mimeType: "video/quicktime", durationSeconds: 4);
    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);

    var index = await queries.QueryAsync(Parse("""{"counts":["date","export"]}"""), CancellationToken.None, columns: new HashSet<string> { "time", "precision", "section" });
    var header = index.Header;
    Require(header["itemCount"]!.GetValue<int>() == 5 && header["tileCount"]!.GetValue<int>() == 5, "The index counts every minnex item and tile.");
    Require(header["photoCount"]!.GetValue<int>() == 4 && header["videoCount"]!.GetValue<int>() == 1, "Photos and videos are counted apart.");
    Require(header["firstDate"]!.GetValue<string>() == "2023-07-01" && header["lastDate"]!.GetValue<string>() == "2024-07-14", "The dated span runs from the earliest placed date to the latest.");
    var columns = index.Columns.ToDictionary(column => column.Name);
    var members = LibraryGridIndex.Values(columns["members"]).Select(value => (int)value).ToArray();
    Require(members.SequenceEqual(new[] { b.Ordinal, a.Ordinal, v.Ordinal, c.Ordinal, d.Ordinal }), $"Members come newest first, got {string.Join(",", members)}.");
    var days = LibraryGridIndex.Values(columns["date"]);
    var times = LibraryGridIndex.Values(columns["time"]);
    Require((int)days[1] == new DateOnly(2024, 7, 14).DayNumber - LibraryGridIndex.DayZero.DayNumber && (int)times[1] == 10 * 3600 + 30 * 60 + 5, "A timed member carries its local day and second of the day.");
    Require((int)times[0] == -1 && (int)days[0] == (int)days[1], "A date-only member has its day and no time.");
    Require((int)times[3] == -1 && (int)days[3] == new DateOnly(2023, 7, 1).DayNumber - LibraryGridIndex.DayZero.DayNumber, "A year-precision member sits on its representative day, without a time.");
    Require((int)days[4] == -1 && (int)times[4] == -1, "An undated member has no day.");
    Require(LibraryGridIndex.Values(columns["precision"]).Select(value => (byte)value).SequenceEqual(new byte[] { CapturePrecisionCodes.Date, CapturePrecisionCodes.Datetime, CapturePrecisionCodes.Datetime, CapturePrecisionCodes.Year, CapturePrecisionCodes.Unknown }), "Each member carries its precision.");
    Require(LibraryGridIndex.Values(columns["aspect"])[1] == 750 && LibraryGridIndex.Values(columns["aspect"])[0] == 1500, "Tiles carry the cover's aspect ratio × 1,000.");
    Require(((TileFlags)(uint)LibraryGridIndex.Values(columns["flags"])[2] & TileFlags.Video) != 0, "A video tile is flagged.");
    var labels = header["roughLabels"]!.AsArray();
    Require(labels.Count == 1 && labels[0]!["short"]!.GetValue<string>() == "2023" && labels[0]!["long"]!.GetValue<string>() == "Sometime in 2023", "The label table carries each rough date's short and long label.");
    Require(LibraryGridIndex.Values(columns["roughLabel"])[3] == 1 && LibraryGridIndex.Values(columns["roughLabel"])[0] == 0, "A rough member names its label; others none.");
    var months = header["sections"]!["months"]!.AsArray();
    Require(months.Select(month => month!["key"]!.GetValue<string>()).SequenceEqual(new[] { "2024-07", "2024-06", "2023-07", "none" }), "Month sections follow the order.");
    Require(months[2]!["kind"]!.GetValue<string>() == "roughMonth" && months[3]!["kind"]!.GetValue<string>() == "noDate" && months[0]!["kind"]!.GetValue<string>() == "month", "A month of only rough dates is a month not known; undated is No date.");
    Require(LibraryGridIndex.Values(columns["section"]).Select(value => (int)value).SequenceEqual(new[] { 0, 0, 1, 2, 3 }), "Each tile names its month section.");
    Require(header["counts"]!["export"]!["nodes"]![ExportFacetSource.InId]!.GetValue<int>() == 5, "Counts come with the index when asked for.");

    // Both encodings carry the same header and columns.
    var binary = LibraryGridIndex.ReadBinary(index.ToBinary());
    Require(binary.Header["itemCount"]!.GetValue<int>() == 5 && binary.Header["columns"]!.AsArray().Count == index.Columns.Count, "The binary header matches.");
    foreach (var column in index.Columns)
    {
      Require(binary.Columns[column.Name].Bytes.SequenceEqual(column.Bytes) && binary.Columns[column.Name].Type == column.Type, $"Binary column {column.Name} reads back byte for byte.");
    }

    using var json = new MemoryStream();
    using (var writer = new Utf8JsonWriter(json))
    {
      index.WriteJson(writer);
    }

    var parsed = JsonNode.Parse(json.ToArray())!;
    Require(parsed["columns"]!["members"]!.AsArray().Select(node => node!.GetValue<int>()).SequenceEqual(members), "The JSON encoding carries the same members.");

    // Counts alone, without ordering the result, agree with the grid index's.
    foreach (var body in new[] { """{"counts":["date","export"]}""", """{"selections":{"date":{"selected":["date:2024"]}},"counts":["date"]}""", """{"groupBy":"folder","counts":["export"]}""" })
    {
      var counted = await queries.CountsAsync(Parse(body), CancellationToken.None);
      var gridded = (await queries.QueryAsync(Parse(body), CancellationToken.None)).Header;
      Require(counted["itemCount"]!.GetValue<int>() == gridded["itemCount"]!.GetValue<int>() && JsonNode.DeepEquals(counted["counts"], gridded["counts"]), $"library.counts gives the grid's item count and counts for {body}.");
    }

    // Grouping by a dimension: one group per value, named; left-out values narrow.
    var byExport = await queries.QueryAsync(Parse("""{"groupBy":"folder","selections":{"export":{"excluded":["export:out"]}}}"""), CancellationToken.None);
    Require(byExport.Header["grouping"]!.GetValue<string>() == "folder" && byExport.Header["sectionLevel"]!.GetValue<string>() == "groups", "Grouping by folder gives group sections.");
    Require(byExport.Header["sections"]!["groups"]!.AsArray().All(group => group!["label"] is not null), "Every group section has a label.");
    var oldest = await queries.QueryAsync(Parse("""{"sort":"old"}"""), CancellationToken.None);
    Require(LibraryGridIndex.Values(oldest.Columns.First(column => column.Name == "members")).Select(value => (int)value).SequenceEqual(new[] { c.Ordinal, v.Ordinal, a.Ordinal, b.Ordinal, d.Ordinal }), "Oldest first keeps undated items last.");
  }

  /// <summary>
  /// A left-out minnex item is in no result while nothing in Export is chosen; choosing Left out, both Export values or
  /// everything out of sight shows it, the Export counts stay, and keeping it in brings it back.
  /// </summary>
  private static async Task HidesLeftOutMinnexItemsUntilAFilterShowsThemAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var items = Enumerable.Range(1, 5).Select(day => library.AddItem($"o{day}", $"o/{day}.jpg", $"2022-01-0{day}T10:00:00")).ToArray();
    var leftOut = items[2];
    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);

    async Task<(int Count, int[] Members, JsonNode Header)> Ask(string body)
    {
      var index = await queries.QueryAsync(Parse(body), CancellationToken.None);
      var members = LibraryGridIndex.Values(index.Columns.First(column => column.Name == "members")).Select(value => (int)value).ToArray();
      return (index.Header["itemCount"]!.GetValue<int>(), members, index.Header);
    }

    async Task Publish()
    {
      feed.Publish(new LibraryChange(new[] { leftOut.Id }, LibraryChangeCause.Write));
      await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    }

    library.Execute("INSERT INTO item_export_intent (minnex_item_id, change_id) VALUES ($id, 'c');", ("$id", leftOut.Id));
    await Publish();

    var shown = await Ask("""{"counts":["export"]}""");
    var export = shown.Header["counts"]!["export"]!["nodes"]!;
    Require(shown.Count == 4 && !shown.Members.Contains(leftOut.Ordinal), $"The library without an Export filter leaves the left-out minnex item out: {shown.Count}, {string.Join(",", shown.Members)}.");
    Require(export[ExportFacetSource.LeftOutId]!.GetValue<int>() == 1 && export[ExportFacetSource.InId]!.GetValue<int>() == 4, $"The Export counts stay as they are: {export.ToJsonString()}.");
    var onlyOut = await Ask("""{"selections":{"export":{"selected":["export:out"]}}}""");
    Require(onlyOut.Members.SequenceEqual(new[] { leftOut.Ordinal }), $"Left out shows exactly the left-out minnex item: {string.Join(",", onlyOut.Members)}.");
    Require((await Ask("""{"selections":{"export":{"selected":["export:in","export:out"]}}}""")).Count == 5, "Both Export values show every minnex item.");
    Require((await Ask("""{"includeOutOfSight":true}""")).Count == 5, "Everything out of sight shows the left-out minnex item.");
    var dimension = JsonNode.Parse(queries.Dimensions(new[] { "export" }).Json)!["dimensions"]!.AsArray().Single(entry => entry!["key"]!.GetValue<string>() == "export")!;
    Require(dimension["defaultExclusions"]!.AsArray().Select(id => id!.GetValue<string>()).SequenceEqual(new[] { ExportFacetSource.LeftOutId }), $"Export lists Left out as kept out by default: {dimension.ToJsonString()}.");

    library.Execute("DELETE FROM item_export_intent WHERE minnex_item_id = $id;", ("$id", leftOut.Id));
    await Publish();
    var keptIn = await Ask("{}");
    Require(keptIn.Count == 5 && keptIn.Members.Contains(leftOut.Ordinal), $"A minnex item kept in is in the library again: {keptIn.Count}.");
  }

  /// <summary>
  /// The Excluded dimension is flat with Included and Excluded only (zero child reason nodes); choosing Excluded shows
  /// excluded items, Included shows the rest, default view omits Excluded, and removed reason ids match nothing.
  /// </summary>
  private static async Task ExcludedDimensionListsIncludedAndExcludedOnlyAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var items = Enumerable.Range(1, 4).Select(day => library.AddItem($"r{day}", $"r/{day}.jpg", $"2022-03-0{day}T10:00:00")).ToArray();
    var (first, second) = (items[0], items[1]);
    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);

    async Task<(int[] Members, JsonNode Header)> Ask(string body)
    {
      var index = await queries.QueryAsync(Parse(body), CancellationToken.None);
      return (LibraryGridIndex.Values(index.Columns.First(column => column.Name == "members")).Select(value => (int)value).Order().ToArray(), index.Header);
    }

    library.Execute("""
        INSERT INTO item_export_intent (minnex_item_id, change_id) VALUES ($first, 'c'), ($second, 'c');
        """, ("$first", first.Id), ("$second", second.Id));
    feed.Publish(new LibraryChange(new[] { first.Id, second.Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));

    var staleReason = await Ask("""{"selections":{"export":{"selected":["export:out:junk"]}}}""");
    Require(staleReason.Members.Length == 0, $"Removed reason node id matches nothing: {string.Join(",", staleReason.Members)}.");
    var allOut = await Ask("""{"selections":{"export":{"selected":["export:out"]}}}""");
    Require(allOut.Members.SequenceEqual(new[] { first.Ordinal, second.Ordinal }.Order()), $"Excluded shows every excluded minnex item: {string.Join(",", allOut.Members)}.");
    var inside = await Ask("""{"selections":{"export":{"selected":["export:in"]}}}""");
    Require(inside.Members.SequenceEqual(new[] { items[2].Ordinal, items[3].Ordinal }.Order()), $"Included shows the other two: {string.Join(",", inside.Members)}.");
    var plain = await Ask("{}");
    Require(plain.Members.SequenceEqual(inside.Members), $"With nothing chosen in Excluded no excluded minnex item is shown: {string.Join(",", plain.Members)}.");

    var counted = (await Ask("""{"counts":[{"dimension":"export","nodes":["export:in","export:out"]}]}""")).Header["counts"]!["export"]!["nodes"]!;
    Require(counted["export:out"]?.GetValue<int>() == 2 && counted["export:in"]?.GetValue<int>() == 2,
        $"The counts give Excluded 2 and Included 2: {counted.ToJsonString()}.");

    var dimension = JsonNode.Parse(queries.Dimensions(new[] { "export" }).Json)!["dimensions"]!.AsArray().Single(entry => entry!["key"]!.GetValue<string>() == "export")!;
    Require(dimension["label"]!.GetValue<string>() == "Excluded" && dimension["chipTag"]!.GetValue<string>() == "Excluded"
        && dimension["kind"]!.GetValue<string>() == "flat",
        $"Excluded dimension has flat kind and Excluded label/chipTag: {dimension.ToJsonString()}.");
    var nodes = dimension["nodes"]!.AsArray()
        .Select(node => (node!["id"]!.GetValue<string>(), node["label"]!.GetValue<string>(), node["parentId"]?.GetValue<string>())).ToArray();
    Require(nodes.SequenceEqual(new[]
    {
      ("export:in", "Included", (string?)null),
      ("export:out", "Excluded", (string?)null),
    }), $"Excluded dimension lists Included and Excluded only with zero child reasons: {dimension["nodes"]!.ToJsonString()}.");
  }

  /// <summary>
  /// A query that lifts the Sensitive default holds the photo the user hid and still leaves the left-out photo out; no
  /// body of a route lifts a default, and the kept results of a query and of its lifted form are kept apart.
  /// </summary>
  private static async Task LiftsOneDefaultExclusionAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var items = Enumerable.Range(1, 3).Select(day => library.AddItem($"l{day}", $"l/{day}.jpg", $"2022-02-0{day}T10:00:00")).ToArray();
    var (shown, hidden, leftOut) = (items[0], items[1], items[2]);
    library.Execute("""
        INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'seed', 'now'), ('sensitive.flagged', '"hide"', 'seed', 'now');
        INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector,
            standard_state, standard_categories, standard_p, strict_state, strict_categories, strict_p, strictest_state, strictest_categories, strictest_p,
            override_state, state, out_of_sight, assessed_at)
        VALUES
            ($shown, 1, NULL, 'p', 'no_faces', 'not_installed', 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, NULL, 'not_sensitive', 0, 'now'),
            ($id, 1, NULL, 'p', 'no_faces', 'not_installed', 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, 'sensitive', 'blurred', 1, 'now');
        INSERT INTO sensitive_content_overrides (minnex_item_id, override_state, created_at, updated_at) VALUES ($id, 'sensitive', 'now', 'now');
        INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, sensitive_scores, source_revision_id, stage_version, read_at)
        VALUES ($id, 'model', 'vocabulary', 'policy', 'photo', 0.9, 0.1, '{}', 'revision', 1, 'now');
        INSERT INTO item_export_intent (minnex_item_id, change_id) VALUES ($out, 'c');
        """, ("$shown", shown.Id), ("$id", hidden.Id), ("$out", leftOut.Id));
    var vocabularies = new ImageReadingVocabularies(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => TagVocabulary.FromLabels(Array.Empty<string>()));
    var feed = await library.StartFeedAsync(new IFacetSource[] { new AiFacetSource(vocabularies, new ReferenceStatisticsStore(), AiItemSignals.None, _ => null) });
    var queries = Queries(library, feed);
    var lifted = new HashSet<string>(StringComparer.Ordinal) { AiDimensions.Sensitive };

    async Task<int[]> Members(LibraryQueryRequest request) =>
        LibraryGridIndex.Values((await queries.QueryAsync(request, CancellationToken.None)).Columns.First(column => column.Name == "members")).Select(value => (int)value).ToArray();

    var plain = await Members(Parse("{}"));
    Require(plain.SequenceEqual(new[] { shown.Ordinal }), $"The library leaves out the hidden and the left-out photo: {string.Join(",", plain)}.");
    var withHidden = await Members(Parse("{}") with { LiftedDefaults = lifted });
    Require(withHidden.Order().SequenceEqual(new[] { shown.Ordinal, hidden.Ordinal }.Order()), $"Lifting the Sensitive default brings back the hidden photo only: {string.Join(",", withHidden)}.");
    var asked = Parse("""{"liftedDefaults":["sensitive"]}""");
    Require(asked.LiftedDefaults.Count == 0 && (await Members(asked)).SequenceEqual(plain), "A body that names liftedDefaults lifts nothing.");

    using var empty = JsonDocument.Parse("{}");
    var kept = await queries.ResultOrdinalsAsync(empty.RootElement, CancellationToken.None);
    var keptLifted = await queries.ResultOrdinalsAsync(empty.RootElement, lifted, CancellationToken.None);
    Require(kept.SequenceEqual(plain) && keptLifted.Order().SequenceEqual(withHidden.Order()) && (await queries.ResultOrdinalsAsync(empty.RootElement, CancellationToken.None)).SequenceEqual(plain),
        $"The kept results of a query and of its lifted form are their own: {string.Join(",", kept)} and {string.Join(",", keptLifted)}.");
  }

  private static async Task NarrowsByScopesAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var items = Enumerable.Range(0, 6).Select(position => library.AddItem($"s{position}", $"f/{position}.jpg", $"2022-01-0{position + 1}T10:00:00")).ToArray();
    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);
    async Task<int[]> Members(string json) => LibraryGridIndex.Values((await queries.QueryAsync(Parse(json), CancellationToken.None)).Columns[0]).Select(value => (int)value).Order().ToArray();

    Require((await Members($$$"""{"scope":{"ordinals":[{{{items[1].Ordinal}}},{{{items[2].Ordinal}}}]}}""")).SequenceEqual(new[] { items[1].Ordinal, items[2].Ordinal }), "Chosen ordinals narrow the scope.");
    library.Execute("INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at) VALUES ('minnex_item_gone', $id, '2026-01-01T00:00:00Z');", ("$id", items[3].Id));
    Require((await Members($$$"""{"scope":{"minnexItemIds":["{{{items[0].Id}}}","minnex_item_gone","minnex_item_unknown"]}}""")).SequenceEqual(new[] { items[0].Ordinal, items[3].Ordinal }), "Chosen minnex items resolve aliases; unknown ids name nothing.");

    library.Execute("INSERT INTO albums (id, name, kind, state, created_at, updated_at) VALUES ('album_fixed', 'Fixed', 'fixed', 'active', 'now', 'now');");
    library.Execute("INSERT INTO album_items (album_id, minnex_item_id, added_at, added_from, change_id) VALUES ('album_fixed', $a, 'now', 'selection_bar', 'c'), ('album_fixed', 'minnex_item_gone', 'now', 'selection_bar', 'c');", ("$a", items[4].Id));
    Require((await Members("""{"scope":{"albumId":"album_fixed"}}""")).SequenceEqual(new[] { items[3].Ordinal, items[4].Ordinal }.Order()), "A fixed album holds its minnex items, aliases resolved.");
    var folderOf = feed.View.Index.LeavesOf(items[5].Ordinal, "folder").Single();
    library.Execute($$$"""INSERT INTO albums (id, name, kind, query, state, created_at, updated_at) VALUES ('album_smart', 'Smart', 'smart', '{"date":{"selected":[{"id":"date:2022-01-06","label":"Thu 6"}],"excluded":[]}}', 'active', 'now', 'now');""");
    Require((await Members("""{"scope":{"albumId":"album_smart"}}""")).SequenceEqual(new[] { items[5].Ordinal }), $"A smart album is its own selections ({folderOf}).");
    try
    {
      await Members("""{"scope":{"albumId":"album_missing"}}""");
      throw new InvalidOperationException("An unknown album should be rejected.");
    }
    catch (LibraryQueryValidationException ex)
    {
      Require(ex.Field == "scope.albumId", "An unknown album names its field.");
    }

    library.Execute("INSERT INTO album_folders (id, name, position, state, created_at, updated_at) VALUES ('album_folder_a', 'Trips', 0, 'active', 'now', 'now'), ('album_folder_b', 'Gone', 1, 'deleted', 'now', 'now');");
    library.Execute("UPDATE albums SET folder_id = 'album_folder_a', position = 1 WHERE id = 'album_fixed';");
    library.Execute("INSERT INTO albums (id, name, kind, state, created_at, updated_at) VALUES ('album_deleted', 'Old', 'fixed', 'deleted', 'now', 'now');");
    library.Execute("INSERT INTO albums (id, name, kind, folder_id, position, state, created_at, updated_at) VALUES ('album_stranded', 'Stranded', 'fixed', 'album_folder_b', 9, 'active', 'now', 'now');");
    var listed = JsonNode.Parse(await queries.AlbumsAsync(CancellationToken.None))!;
    Require(listed["folders"]!.AsArray().Select(folder => folder!["id"]!.GetValue<string>()).SequenceEqual(new[] { "album_folder_a" }), "The album list holds the folders that are not deleted.");
    Require(listed["maxFolderDepth"]!.GetValue<int>() == Minnex.Photos.Sidecar.IntentAlbumCommands.MaxFolderDepth, "The album list says how deep folders may nest.");
    Require(listed["albums"]!.AsArray().Single(album => album!["id"]!.GetValue<string>() == "album_stranded")!["folderId"] is null, "An album whose folder is gone is listed at the top level.");
    var albums = listed["albums"]!.AsArray();
    Require(albums.Select(album => album!["id"]!.GetValue<string>()).SequenceEqual(new[] { "album_smart", "album_fixed", "album_stranded" }), "The album list holds the albums that are not deleted, in their order.");
    Require(
        albums[0]!["kind"]!.GetValue<string>() == "smart" && albums[0]!["itemCount"]!.GetValue<int>() == 1 && albums[0]!["selections"]!["date"]!["selected"]![0]!["id"]!.GetValue<string>() == "date:2022-01-06",
        "A smart album is listed with its selections and the count they find now.");
    Require(
        albums[1]!["kind"]!.GetValue<string>() == "fixed" && albums[1]!["itemCount"]!.GetValue<int>() == 2 && albums[1]!["folderId"]!.GetValue<string>() == "album_folder_a" && albums[1]!["selections"] is null,
        "A fixed album is listed with its folder and the count of its minnex items.");

    Require((await Members("""{"scope":{"personId":"nobody"}}""")).Length == 0, "A person's page of a person the library does not have shows nothing.");

    // scope.placeId matches the place itself and all descendants with context_only = 0 (excluding context-only rows).
    library.Execute("""
        INSERT INTO places (id, level, kind, label, name, parent_id, country, country_code, updated_at) VALUES
          ('place_norway', 'country', 'named', 'Norway', 'Norway', NULL, 'Norway', 'NO', 'now'),
          ('place_oslo', 'town', 'named', 'Oslo', 'Oslo', 'place_norway', 'Norway', 'NO', 'now'),
          ('place_frogner', 'local', 'named', 'Frogner', 'Frogner, Oslo', 'place_oslo', 'Norway', 'NO', 'now'),
          ('place_bergen', 'town', 'named', 'Bergen', 'Bergen', 'place_norway', 'Norway', 'NO', 'now');
        INSERT INTO item_places (minnex_item_id, latitude, longitude, place_id, place_source, own_position, context_only, inputs, stage_version, derived_by, derived_at) VALUES
          ($a, 59.91, 10.75, 'place_oslo', 'gps', 1, 0, 'x', 1, 'name_places', 'now'),
          ($b, 59.92, 10.70, 'place_frogner', 'nearby', 0, 0, 'x', 1, 'place_in_time', 'now'),
          ($c, 59.91, 10.75, 'place_oslo', 'coarse_timeline', 0, 1, 'x', 1, 'place_in_time', 'now'),
          ($d, 60.39, 5.32, 'place_bergen', 'gps', 1, 0, 'x', 1, 'name_places', 'now');
        """, ("$a", items[0].Id), ("$b", items[1].Id), ("$c", items[2].Id), ("$d", items[3].Id));
    Require((await Members("""{"scope":{"placeId":"place_oslo"}}""")).SequenceEqual(new[] { items[0].Ordinal, items[1].Ordinal }.Order()),
        "scope.placeId matches direct and descendant places with context_only = 0 and excludes context-only or other towns.");
    Require((await Members("""{"scope":{"placeId":"place_bergen"}}""")).SequenceEqual(new[] { items[3].Ordinal }),
        "scope.placeId matches a single-leaf town directly.");
  }

  private static async Task TheScopeOfNameRegionsWithoutAFaceListsThesePhotosAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var a = library.AddItem("nr_a", "nr/a.jpg", "2022-03-01T10:00:00");
    var b = library.AddItem("nr_b", "nr/b.jpg", "2022-03-02T10:00:00");
    var c = library.AddItem("nr_c", "nr/c.jpg", "2022-03-03T10:00:00");
    var d = library.AddItem("nr_d", "nr/d.jpg", "2022-03-04T10:00:00");
    library.Execute("""
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at)
        VALUES ('person_anna', 'Anna', 0, 'active', 'user', 'now', 'now'),
               ('person_carl', 'Carl', 0, 'active', 'embedded_name', 'now', 'now'),
               ('person_bea', 'Bea', 0, 'active', 'user', 'now', 'now');
        INSERT INTO persons (id, name, kind, hidden, state, created_by, created_at, updated_at)
        VALUES ('person_rex', 'Rex', 'pet', 0, 'active', 'embedded_name', 'now', 'now');
        INSERT INTO item_people (minnex_item_id, person_id, faced, unmatched_region)
        VALUES ($a, 'person_anna', 1, 0),
               ($b, 'person_carl', 1, 1),
               ($c, 'person_bea', 0, 0),
               ($d, 'person_rex', 0, 1);
        """, ("$a", a.Id), ("$b", b.Id), ("$c", c.Id), ("$d", d.Id));

    var feed = await library.StartFeedAsync(new IFacetSource[] { new PersonFacetSource(), new PetFacetSource(), new DetailsFacetSource() });
    var queries = Queries(library, feed);
    async Task<int[]> Members(string json) => LibraryGridIndex.Values((await queries.QueryAsync(Parse(json), CancellationToken.None)).Columns[0]).Select(value => (int)value).Order().ToArray();

    var expected = new[] { b.Ordinal, d.Ordinal }.Order().ToArray();
    Require((await Members("""{"scope":{"nameRegionsWithoutFace":true}}""")).SequenceEqual(expected),
        "scope.nameRegionsWithoutFace returns items with an unmatched person or pet region and no other items.");
    var counted = await queries.CountsAsync(Parse("""{"scope":{"nameRegionsWithoutFace":true}}"""), CancellationToken.None);
    Require(counted["itemCount"]!.GetValue<int>() == 2, $"Counts for scope.nameRegionsWithoutFace match the query: {counted.ToJsonString()}");

    // Library Details filter exposes the same unmatched-name-region items directly in the Library.
    Require((await Members("""{"selections":{"detail":{"selected":["detail:name_region_without_face"]}}}""")).SequenceEqual(expected),
        "The Details filter row detail:name_region_without_face selects the same photos.");

    // Combining scope with a date filter excludes d and returns b only.
    Require((await Members("""{"scope":{"nameRegionsWithoutFace":true},"selections":{"date":{"selected":["date:2022-03-02"]}}}""")).SequenceEqual(new[] { b.Ordinal }),
        "A filter narrows scope.nameRegionsWithoutFace as with any scope.");

    // A veiled item is omitted without includeOutOfSight and included with it.
    library.Execute("UPDATE persons SET hidden = 1 WHERE id = 'person_carl';");
    feed.Publish(new LibraryChange(new[] { b.Id }, LibraryChangeCause.Write, new[] { PersonFacetSource.DimensionKey }));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(10));
    Require((await Members("""{"scope":{"nameRegionsWithoutFace":true}}""")).SequenceEqual(new[] { d.Ordinal }),
        "A veiled item is left out of scope.nameRegionsWithoutFace by default.");
    Require((await Members("""{"scope":{"nameRegionsWithoutFace":true},"includeOutOfSight":true}""")).SequenceEqual(expected),
        "includeOutOfSight brings the veiled item back into scope.nameRegionsWithoutFace.");

    // Unveil Carl, check ResultOrdinalsAsync caching is bypassed when unmatched_region flips to 0.
    library.Execute("UPDATE persons SET hidden = 0 WHERE id = 'person_carl';");
    feed.Publish(new LibraryChange(new[] { b.Id }, LibraryChangeCause.Write, new[] { PersonFacetSource.DimensionKey }));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(10));
    using var scopeDoc = JsonDocument.Parse("""{"scope":{"nameRegionsWithoutFace":true}}""");
    var beforeOrdinals = await queries.ResultOrdinalsAsync(scopeDoc.RootElement, CancellationToken.None);
    Require(beforeOrdinals.Order().SequenceEqual(expected), "ResultOrdinalsAsync returns both unmatched items before update.");

    library.Execute("UPDATE item_people SET unmatched_region = 0 WHERE minnex_item_id = $b;", ("$b", b.Id));
    Require((await Members("""{"scope":{"nameRegionsWithoutFace":true}}""")).SequenceEqual(new[] { d.Ordinal }),
        "Clearing unmatched_region immediately removes the item from scope.nameRegionsWithoutFace.");
    var afterOrdinals = await queries.ResultOrdinalsAsync(scopeDoc.RootElement, CancellationToken.None);
    Require(afterOrdinals.SequenceEqual(new[] { d.Ordinal }), "ResultOrdinalsAsync does not return a stale cached result for scope.nameRegionsWithoutFace.");
  }

  private static async Task ReadsTheTileWindowAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var photo = library.AddItem("w1", "a.jpg", "2021-01-01T10:00:00", aspectRatio: 1.25);
    var clip = library.AddItem("w2", "b.mp4", "2021-01-02T10:00:00", mimeType: "video/mp4", durationSeconds: 7.5);
    library.Execute("INSERT INTO item_export_intent (minnex_item_id, change_id) VALUES ($id, 'c');", ("$id", photo.Id));
    library.Execute("INSERT INTO file_copy_intent (file_copy_id, quarter_turns) SELECT canonical_file_copy_id, 1 FROM minnex_items WHERE id = $id;", ("$id", photo.Id));
    library.Execute("""
        INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector,
                                      standard_state, standard_categories, standard_p, strict_state, strict_categories, strict_p, strictest_state, strictest_categories, strictest_p,
                                      state, out_of_sight, assessed_at)
        VALUES ($id, 1, NULL, 'p', 'no_faces', 'not_installed', 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, 'not_sensitive', '[]', 0, 'not_sensitive', 0, 'now');
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES ('person_hidden', 'Hidden', 1, 'active', 'user', 'now', 'now');
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($clip, 'person_hidden', 1);
        """, ("$id", photo.Id), ("$clip", clip.Id));
    var feed = await library.StartFeedAsync(new IFacetSource[] { new PersonFacetSource() }, new ILibraryRowSource[] { new TileColorRows(photo.Ordinal, 0x336699), new SensitivityRowSource() });
    var queries = new LibraryQueries(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null), tileParts: new[] { new NamePart() });
    var window = queries.Tiles(new[] { clip.Ordinal, photo.Ordinal, 999 }, "http://127.0.0.1:1", CancellationToken.None);
    var tiles = window["tiles"]!.AsArray();
    Require(tiles.Count == 2 && tiles[0]!["ordinal"]!.GetValue<int>() == clip.Ordinal, "Tiles come in the order asked for; unknown ordinals are left out.");
    var first = tiles[1]!;
    Require(first["minnexItemId"]!.GetValue<string>() == photo.Id && first["thumbnailUrl"]!.GetValue<string>().Contains("size=medium&v=", StringComparison.Ordinal), "A tile names its minnex item and a versioned thumbnail.");
    Require(first["tileColor"]!.GetValue<string>() == "#336699", "A row source's tile colour reaches the tile.");
    Require(first["quarterTurns"]!.GetValue<int>() == 1 && Math.Abs(first["aspect"]!.GetValue<double>() - 0.8) < 1e-9, "A turned tile has the turned aspect ratio.");
    Require(first["excluded"]!.GetValue<bool>() && !tiles[0]!["excluded"]!.GetValue<bool>() && first["leftOut"] is null && first["fileState"]!.GetValue<string>() == ShownStates.Present, "A tile carries its boolean excluded state and file state.");
    Require(first["part"]!.GetValue<string>() == "part of " + photo.Id, "A registered tile part writes its value.");
    Require(tiles[0]!["video"]!.GetValue<bool>() && tiles[0]!["durationSeconds"]!.GetValue<double>() == 7.5, "A video tile has its duration.");
    Require(tiles[0]!["veiled"]!.GetValue<bool>(), "A tile of a photo that shows a hidden person is veiled.");
    Require(!first["veiled"]!.GetValue<bool>() && !first["blurred"]!.GetValue<bool>(), "A checked photo of nobody hidden is not veiled, and is drawn as it is.");
    Require(!tiles[0]!["blurred"]!.GetValue<bool>() && tiles.All(tile => tile!["assessed"] is null), "Under the default Show setting, a photo without an assessment displays immediately without blur, and no tile says whether its check has run.");
    library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'seed_blur', '2026-01-01T00:00:00.000Z'), ('sensitive.flagged', '\"blur\"', 'seed_blur', '2026-01-01T00:00:00.000Z');");
    var blurTiles = queries.Tiles(new[] { clip.Ordinal, photo.Ordinal }, "http://127.0.0.1:1", CancellationToken.None)["tiles"]!.AsArray();
    Require(blurTiles[0]!["blurred"]!.GetValue<bool>() && !blurTiles[1]!["blurred"]!.GetValue<bool>(), "Under Blur, an unassessed photo is blurred while a checked clean photo stays clear.");
    try
    {
      queries.Tiles(Enumerable.Range(0, 501).ToArray(), "http://127.0.0.1:1", CancellationToken.None);
      throw new InvalidOperationException("A window of more than 500 tiles should be rejected.");
    }
    catch (LibraryQueryValidationException)
    {
    }
  }

  private static async Task ListsDimensionsWithValuesAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.AddItem("x1", "2024/a.jpg", "2024-03-03T10:00:00");
    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);
    var all = JsonNode.Parse(queries.Dimensions(null).Json)!;
    var dimensions = all["dimensions"]!.AsArray();
    Require(dimensions.Select(dimension => dimension!["key"]!.GetValue<string>()).SequenceEqual(new[] { "date", "folder", "import", "export" }), "Every dimension with values is listed in registration order.");
    var date = dimensions[0]!;
    Require(date["label"]!.GetValue<string>() == "Dates" && date["chipTag"]!.GetValue<string>() == "Date" && date["naturalOrder"]!.GetValue<bool>() && date["presentation"]!.GetValue<string>() == "calendar", "The registry carries the dimension's presentation.");
    var nodes = date["nodes"]!.AsArray();
    Require(nodes.Select(node => node!["id"]!.GetValue<string>()).SequenceEqual(new[] { "date:2024", "date:2024-03", "date:2024-03-03" }), "A tree lists its nodes depth first.");
    Require(nodes[1]!["parentId"]!.GetValue<string>() == "date:2024" && nodes[0]!["hasChildren"]!.GetValue<bool>(), "Nodes carry their parent and whether they have children.");
    var export = dimensions[3]!;
    Require(export["label"]!.GetValue<string>() == "Excluded" && export["nodes"]!.AsArray().Count == 2 && !export["hasMissingValue"]!.GetValue<bool>(), "Excluded lists Included and Excluded only.");
    var written = queries.DimensionTreesWritten;
    var some = JsonNode.Parse(queries.Dimensions(new[] { "export" }).Json)!["dimensions"]!.AsArray();
    Require(some.Count == 4 && some[0]!["nodes"] is null && some[3]!["nodes"] is not null, "Trees come only for the keys asked for.");
    Require(queries.DimensionTreesWritten == written, "Another set of keys reuses the trees already written.");
    Require(ReferenceEquals(queries.Dimensions(new[] { "export" }).Json, queries.Dimensions(new[] { "export" }).Json), "An unchanged view answers from the cache.");
    var listOnly = JsonNode.Parse(queries.Dimensions(null, withNodes: false).Json)!["dimensions"]!.AsArray();
    Require(listOnly.Count == dimensions.Count && listOnly.All(dimension => dimension!["nodes"] is null)
        && listOnly.Select(dimension => dimension!["hasMissingValue"]!.GetValue<bool>()).SequenceEqual(dimensions.Select(dimension => dimension!["hasMissingValue"]!.GetValue<bool>())),
        "The list alone has every dimension with its flags and no tree.");
    Require(queries.Dimensions(null).Tag != queries.Dimensions(null, withNodes: false).Tag, "An answer with trees has another tag than the list alone.");

    // A new value in one dimension writes that tree again and keeps the others.
    var before = queries.Dimensions(null).Tag;
    var added = library.AddItem("x2", "2025/b.jpg", "2025-05-05T10:00:00");
    feed.Publish(new LibraryChange(new[] { added.Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    written = queries.DimensionTreesWritten;
    var after = JsonNode.Parse(queries.Dimensions(null).Json)!["dimensions"]!.AsArray();
    Require(after[0]!["nodes"]!.AsArray().Any(node => node!["id"]!.GetValue<string>() == "date:2025"), "The new value is in its tree.");
    Require(queries.DimensionTreesWritten - written < after.Count, $"Only the trees that changed are written again ({queries.DimensionTreesWritten - written} of {after.Count}).");
    Require(queries.Dimensions(null).Tag != before, "A changed tree changes the tag.");
  }

  private static async Task SuggestsValuesPicturesAndWrittenWordsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var bakery = library.AddItem("g1", "Bakeri/a.jpg", "2020-01-01T10:00:00");
    var other = library.AddItem("g2", "Other/b.jpg", "2020-01-02T10:00:00");
    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      TextInPhotoStore.Upsert(command, new TextInPhotoReading(other.Id, "Bakeriet i byen", 0, null, "test", "1", "en-US", 1, library.RevisionOf(other.Id), "large", new string('0', 64), "2026-01-01T00:00:00Z"));
      transaction.Commit();
    }

    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);
    var rows = (await queries.SuggestAsync("bake", LibraryQueryRequest.Library, CancellationToken.None))["rows"]!.AsArray();
    Require(rows[0]!["kind"]!.GetValue<string>() == "value" && rows[0]!["label"]!.GetValue<string>() == "Bakeri" && rows[0]!["prefix"]!.GetValue<bool>(), $"A value whose label starts with the text comes first: {rows.ToJsonString()}.");
    Require(rows[1]!["kind"]!.GetValue<string>() == "text" && rows[1]!["count"]!.GetValue<int>() == 1, "The written-in-the-photo row is second, with its count.");
    Require(rows[^1]!["kind"]!.GetValue<string>() == "photos" && !rows[^1]!["available"]!.GetValue<bool>(), "The photos row is last after a prefix match, and says when picture search cannot run.");
    var inside = (await queries.SuggestAsync("keri", LibraryQueryRequest.Library, CancellationToken.None))["rows"]!.AsArray();
    Require(inside[0]!["kind"]!.GetValue<string>() == "photos" && inside[1]!["kind"]!.GetValue<string>() == "text", "Without a prefix match the photos row comes first, the text row second.");
    var narrowed = (await queries.SuggestAsync("bake", Parse($$$"""{"scope":{"ordinals":[{{{bakery.Ordinal}}}]}}"""), CancellationToken.None))["rows"]!.AsArray();
    Require(narrowed.All(row => row!["kind"]!.GetValue<string>() != "text"), "The written-in-the-photo count leaves out what the query does not show.");
    Require((await queries.SuggestAsync("b", LibraryQueryRequest.Library, CancellationToken.None))["rows"]!.AsArray().Count == 0, "One character suggests nothing.");
  }

  private static async Task PicksRepresentativesAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var items = Enumerable.Range(0, 8).Select(position => library.AddItem($"r{position}", $"r/{position}.jpg", $"2019-02-{position + 10}T10:00:00")).ToArray();
    var feed = await library.StartFeedAsync();
    var scores = items.Select((item, position) => (item.Ordinal, Score: position == 5 ? 90.0 : position == 2 ? 80.0 : 10.0)).ToDictionary(entry => entry.Ordinal, entry => entry.Score);
    var queries = new LibraryQueries(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null), new[] { new ScoreSource(scores) });
    var picked = (await queries.RepresentativesAsync(LibraryQueryRequest.Library, null, 2, CancellationToken.None))["representatives"]!.AsArray();
    // Newest first: positions 7..0; the two stretches are 7,6,5,4 and 3,2,1,0.
    Require(picked.Select(pick => pick!["ordinal"]!.GetValue<int>()).SequenceEqual(new[] { items[5].Ordinal, items[2].Ordinal }), $"The best of each stretch in list order is picked: {picked.ToJsonString()}.");
    var chosen = (await queries.RepresentativesAsync(null, new[] { items[0].Ordinal, items[1].Ordinal }, 4, CancellationToken.None))["representatives"]!.AsArray();
    Require(chosen.Count == 2, "Chosen ordinals of fewer than n are all taken.");
  }

  /// <summary>
  /// A left-out photo stands for chosen ordinals and for a view that shows it, never for the library; a left-out
  /// photo that is veiled stands for nothing.
  /// </summary>
  private static async Task PicksALeftOutPhotoOnlyWhenItIsChosenAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var items = Enumerable.Range(0, 4).Select(position => library.AddItem($"l{position}", $"l/{position}.jpg", $"2019-04-{position + 10}T10:00:00")).ToArray();
    var leftOut = items[1];
    var veiled = library.AddItem("l-veiled", "l/veiled.jpg", "2019-04-20T10:00:00");
    foreach (var item in new[] { leftOut, veiled })
    {
      library.Execute("INSERT INTO item_export_intent (minnex_item_id, change_id) VALUES ($id, 'c');", ("$id", item.Id));
    }

    library.Execute("""
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES ('person_hidden', 'Hidden', 1, 'active', 'user', 'now', 'now');
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, 'person_hidden', 1);
        """, ("$id", veiled.Id));
    var feed = await library.StartFeedAsync(new IFacetSource[] { new PersonFacetSource() });
    var scores = items.Append(veiled).ToDictionary(item => item.Ordinal, _ => 10.0);
    var queries = new LibraryQueries(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null), new[] { new ScoreSource(scores) });

    var ofLibrary = await queries.RepresentativesAsync(LibraryQueryRequest.Library, null, 4, CancellationToken.None);
    Require(ofLibrary["count"]!.GetValue<int>() == 3 && ofLibrary["representatives"]!.AsArray().All(pick => pick!["ordinal"]!.GetValue<int>() != leftOut.Ordinal),
        $"The library's representatives hold no left-out photo: {ofLibrary.ToJsonString()}.");
    var ofChosen = await queries.RepresentativesAsync(null, new[] { leftOut.Ordinal }, 1, CancellationToken.None);
    Require(ofChosen["count"]!.GetValue<int>() == 1 && ofChosen["representatives"]!.AsArray().Single()!["ordinal"]!.GetValue<int>() == leftOut.Ordinal,
        $"A chosen left-out photo stands for itself: {ofChosen.ToJsonString()}.");
    var ofVeiled = await queries.RepresentativesAsync(null, new[] { veiled.Ordinal }, 1, CancellationToken.None);
    Require(ofVeiled["count"]!.GetValue<int>() == 0 && ofVeiled["representatives"]!.AsArray().Count == 0,
        $"A chosen left-out photo that shows a hidden person stands for nothing: {ofVeiled.ToJsonString()}.");
    var ofFilter = await queries.RepresentativesAsync(Parse("""{"selections":{"export":{"selected":["export:out"]}}}"""), null, 4, CancellationToken.None);
    Require(ofFilter["count"]!.GetValue<int>() == 1, $"A view of the left-out photos picks from them: {ofFilter.ToJsonString()}.");
  }

  private static async Task PicksCoversOfManySetsInOneReadAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var items = Enumerable.Range(0, 6).Select(position => library.AddItem($"c{position}", $"c/{position}.jpg", $"2019-03-{position + 10}T10:00:00")).ToArray();
    // Every photo is checked; c1 is sensitive (blurred) and c2 not checked yet.
    foreach (var item in items.Where((_, position) => position != 2))
    {
      var state = item == items[1] ? "blurred" : "not_sensitive";
      library.Execute($"""
          INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector,
                                        standard_state, standard_categories, standard_p, strict_state, strict_categories, strict_p, strictest_state, strictest_categories, strictest_p,
                                        state, out_of_sight, assessed_at)
          VALUES ($id, 1, NULL, 'p', 'no_faces', 'not_installed', '{state}', '[]', 0, '{state}', '[]', 0, '{state}', '[]', 0, '{state}', 0, 'now');
          """, ("$id", item.Id));
    }

    // Under the default Show setting, an unassessed item is eligible for picks immediately without waiting for analysis.
    var showFeed = await library.StartFeedAsync(Array.Empty<IFacetSource>(), new ILibraryRowSource[] { new SensitivityRowSource() });
    var scores = items.Select((item, position) => (item.Ordinal, Score: position is 1 or 2 ? 99.0 : 10.0 + position)).ToDictionary(entry => entry.Ordinal, entry => entry.Score);
    var showQueries = new LibraryQueries(library.DatabasePath, showFeed, new LibrarySearches(library.DatabasePath, showFeed, null, null, null), new[] { new ScoreSource(scores) });
    var ordinals = items.Select(item => item.Ordinal).ToArray();
    var showPick = (await showQueries.PicksAsync(new[] { new LibraryPickRequest(null, new[] { ordinals[2] }, 1) }, "http://127.0.0.1:1", CancellationToken.None))["answers"]![0]!["tiles"]!.AsArray();
    Require(showPick.Count == 1 && showPick[0]!["ordinal"]!.GetValue<int>() == ordinals[2] && !showPick[0]!["blurred"]!.GetValue<bool>(), "Under Show default, an unassessed item is eligible for picks immediately.");
    await showFeed.DisposeAsync();

    library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'seed', '2026-01-01T00:00:00.000Z'), ('sensitive.flagged', '\"blur\"', 'seed', '2026-01-01T00:00:00.000Z');");
    var feed = await library.StartFeedAsync(Array.Empty<IFacetSource>(), new ILibraryRowSource[] { new SensitivityRowSource() });
    // Under Blur, the sensitive and the unchecked photo score best, so a cover has to pass them over.
    var queries = new LibraryQueries(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null), new[] { new ScoreSource(scores) });
    var answers = (await queries.PicksAsync(
        new[]
        {
          new LibraryPickRequest(LibraryQueryRequest.Library, null, 2),
          new LibraryPickRequest(null, ordinals[..3], 1),
          new LibraryPickRequest(LibraryQueryRequest.Library with { Scope = LibraryScopeRequest.Library with { AlbumId = "album_none" } }, null, 1),
          new LibraryPickRequest(null, ordinals, 6),
        },
        "http://127.0.0.1:1",
        CancellationToken.None))["answers"]!.AsArray();
    Require(answers.Count == 4, "Every set is answered, in order.");
    var shown = answers.Where((_, position) => position != 2).SelectMany(answer => answer!["tiles"]!.AsArray()).ToArray();
    Require(shown.All(tile => !tile!["blurred"]!.GetValue<bool>() && tile["thumbnailUrl"] is not null), "A cover is never sensitive, unchecked or without a thumbnail.");
    Require(shown.All(tile => tile!["ordinal"]!.GetValue<int>() != ordinals[1] && tile["ordinal"]!.GetValue<int>() != ordinals[2]), "The sensitive and the unchecked photo are passed over.");
    var whole = await queries.RepresentativesAsync(LibraryQueryRequest.Library, null, 5, CancellationToken.None);
    var chosen = await queries.RepresentativesAsync(null, ordinals[..3], 1, CancellationToken.None);
    Require(answers[0]!["count"]!.GetValue<int>() == whole["count"]!.GetValue<int>() && answers[0]!["tiles"]!.AsArray().Count == 2, $"A view's set gives n covers and its count: {answers[0]!.ToJsonString()}.");
    Require(answers[1]!["count"]!.GetValue<int>() == chosen["count"]!.GetValue<int>() && answers[1]!["tiles"]!.AsArray().Single()!["ordinal"]!.GetValue<int>() == ordinals[0], "Chosen ordinals give their best photo that may show.");
    Require(answers[2]!["error"]!["code"]!.GetValue<string>() == "VALIDATION_ERROR" && answers[2]!["tiles"]!.AsArray().Count == 0, "A set that cannot be read answers its own error; the others still answer.");
    Require(answers[3]!["tiles"]!.AsArray().Count == 4, "At most the photos that may show are given.");

    // The same picks as a representatives read followed by the tiles.
    var single = whole["representatives"]!.AsArray().Select(pick => pick!["ordinal"]!.GetValue<int>()).ToArray();
    var expected = single.Where(ordinal => ordinal != ordinals[1] && ordinal != ordinals[2]).Take(2).ToArray();
    Require(answers[0]!["tiles"]!.AsArray().Select(tile => tile!["ordinal"]!.GetValue<int>()).SequenceEqual(expected), "A batched set picks what a single read picks.");
  }

  private static async Task KeepsMapResultsWhileTheViewIsTheSameAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.AddItem("m1", "m/a.jpg", "2020-05-01T10:00:00");
    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);
    using var view = JsonDocument.Parse("""{"selections":{"date":{"selected":["date:2020"]}}}""");
    var first = await queries.ResultOrdinalsAsync(view.RootElement, CancellationToken.None);
    Require(ReferenceEquals(first, await queries.ResultOrdinalsAsync(view.RootElement, CancellationToken.None)), "The same view at the same library version is answered from the kept result.");
    var added = library.AddItem("m2", "m/b.jpg", "2020-05-02T10:00:00");
    feed.Publish(new LibraryChange(new[] { added.Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var after = await queries.ResultOrdinalsAsync(view.RootElement, CancellationToken.None);
    Require(!ReferenceEquals(first, after) && after.Count == 2, "A changed library reads the view again.");
  }

  private static async Task CutsTimelineSegmentsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.AddItem("t1", "a.jpg", "2020-01-05T10:00:00");
    library.AddItem("t2", "b.jpg", "2020-03-05T10:00:00");
    library.AddItem("t3", "c.jpg", "2021-03-05T10:00:00");
    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);
    var years = (await queries.SegmentsAsync(LibraryQueryRequest.Library, "year", CancellationToken.None))["segments"]!.AsArray();
    Require(years.Select(year => year!["key"]!.GetValue<string>()).SequenceEqual(new[] { "2021", "2020" }) && years[1]!["itemCount"]!.GetValue<int>() == 2, "Year segments count their minnex items.");
    var months = (await queries.SegmentsAsync(LibraryQueryRequest.Library, "current", CancellationToken.None))["segments"]!.AsArray();
    Require(months.Count == 3 && months[2]!["firstTile"]!.GetValue<int>() == 2, "The query's own grouping gives month segments with their tile ranges.");
  }

  private static async Task SearchesPicturesByWordsAndLooksAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var items = Enumerable.Range(0, 5).Select(position => library.AddItem($"e{position}", $"e/{position}.jpg", $"2018-01-0{position + 1}T10:00:00")).ToArray();
    var feed = await library.StartFeedAsync();
    var dimension = 64;
    var red = Unit(dimension, (0, 1f));
    var blue = Unit(dimension, (1, 1f));
    var embeddings = new EmbeddingSource(new Dictionary<int, sbyte[]>
    {
      [items[0].Ordinal] = EmbeddingVectors.Quantize(Unit(dimension, (0, 1f))),
      [items[1].Ordinal] = EmbeddingVectors.Quantize(Unit(dimension, (0, 0.2f), (1, 0.98f))),
      [items[2].Ordinal] = EmbeddingVectors.Quantize(Unit(dimension, (0, 0.14f), (1, 0.99f))),
      [items[3].Ordinal] = EmbeddingVectors.Quantize(Unit(dimension, (2, 1f))),
    });
    var encoder = new WordEncoder(new Dictionary<string, float[]> { ["red"] = red, ["blue"] = blue });
    var searches = new LibrarySearches(library.DatabasePath, feed, encoder, embeddings, null);
    var queries = new LibraryQueries(library.DatabasePath, feed, searches);

    var found = await searches.PhotosAsync("red", CancellationToken.None);
    var expected = embeddings.Vectors
        .Select(pair => (Ordinal: pair.Key, P: 1 / (1 + Math.Exp(-(encoder.LogitScale * ReferenceCosine(pair.Value, red) + encoder.LogitBias)))))
        .Where(entry => entry.P >= LibrarySearches.PictureMatchFloor)
        .OrderBy(entry => entry.Ordinal)
        .ToArray();
    var actual = found.Ordinals.Zip(found.Scores).OrderBy(entry => entry.First).ToArray();
    Require(actual.Length == expected.Length && actual.Zip(expected).All(pair => pair.First.First == pair.Second.Ordinal && Math.Abs(pair.First.Second - pair.Second.P) < 1e-5), $"Picture search keeps the items with p of at least 0.005, scored like the reference: {string.Join(",", actual)} vs {string.Join(",", expected)}.");
    Require(found.Ordinals.Contains(items[0].Ordinal) && found.Ordinals.Contains(items[1].Ordinal) && !found.Ordinals.Contains(items[3].Ordinal), "A matching picture is found; an unrelated one is not.");

    var ranked = await queries.QueryAsync(Parse("""{"search":{"kind":"photos","value":"red"}}"""), CancellationToken.None);
    Require(ranked.Header["grouping"]!.GetValue<string>() == "match" && ranked.Header["search"]!["matches"]!.GetValue<int>() == found.Ordinals.Length, "A search query groups by match.");
    Require(LibraryGridIndex.Values(ranked.Columns.First(column => column.Name == "members"))[0] == items[0].Ordinal, "The best match leads.");
    var tiers = ranked.Header["sections"]!["tiers"]!.AsArray();
    Require(tiers[0]!["key"]!.GetValue<string>() == "best" && tiers[0]!["label"]!.GetValue<string>() == "Best matches", "Matches fall into named tiers.");

    var like = await searches.LikeAsync(items[1].Id, CancellationToken.None);
    Require(like.Ordinals[0] == items[1].Ordinal, "Looks-like puts the photo itself first.");
    var cosine = ReferenceInt8Cosine(embeddings.Vectors[items[1].Ordinal], embeddings.Vectors[items[2].Ordinal]);
    Require(like.Ordinals.Contains(items[2].Ordinal) && Math.Abs(like.Scores[Array.IndexOf(like.Ordinals, items[2].Ordinal)] - cosine) < 1e-5, "A look-alike scores its exact cosine.");
    Require(!like.Ordinals.Contains(items[3].Ordinal), "An unrelated photo does not look like it.");
    var noEmbedding = await searches.LikeAsync(items[4].Id, CancellationToken.None);
    Require(!noEmbedding.Available, "A photo without an embedding cannot start a looks-like search.");

    // A change that leaves the embeddings as they were keeps the picture search; a changed embedding does not.
    var kept = await searches.PhotosAsync("red", CancellationToken.None);
    feed.Publish(new LibraryChange(new[] { items[0].Id, items[1].Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(ReferenceEquals(await searches.PhotosAsync("red", CancellationToken.None), kept), "A change of other values keeps the picture search.");
    embeddings.Vectors[items[3].Ordinal] = EmbeddingVectors.Quantize(Unit(dimension, (0, 1f)));
    feed.Publish(new LibraryChange(new[] { items[3].Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var again = await searches.PhotosAsync("red", CancellationToken.None);
    Require(!ReferenceEquals(again, kept) && again.Ordinals.Contains(items[3].Ordinal), "A changed embedding is searched again.");

    var withoutModel = new LibrarySearches(library.DatabasePath, feed, null, embeddings, null);
    Require(!(await withoutModel.PhotosAsync("red", CancellationToken.None)).Available, "Without the text model picture search is not available.");
    try
    {
      await new LibraryQueries(library.DatabasePath, feed, withoutModel).QueryAsync(Parse("""{"search":{"kind":"photos","value":"red"}}"""), CancellationToken.None);
      throw new InvalidOperationException("A search that cannot run should say so.");
    }
    catch (LibraryQueryUnavailableException ex)
    {
      Require(ex.Code == "search_not_available", "An unavailable search answers search_not_available.");
    }

    // Where ONNX Runtime does not load (a Mac with an Intel processor), the text model is never
    // asked for: picture search reports why it cannot run, and warming it up does nothing.
    var noModels = Path.Combine(Path.GetTempPath(), $"minnex-no-runtime-{Guid.NewGuid():N}");
    const string NoRuntime = "Local models cannot run on this platform (osx-x64): ONNX Runtime did not load.";
    using (var runtime = new ModelRuntime(new ModelRuntimeOptions(noModels, "cpu", ModelCatalog.DefaultImageModelId, TimeSpan.FromSeconds(30), 0), library: () => new ModelRuntimeLibraryStatus(false, Array.Empty<string>(), NoRuntime)))
    {
      var withoutRuntime = new LibrarySearches(library.DatabasePath, feed, new SiglipSearchTextEncoder(runtime), embeddings, null);
      await withoutRuntime.WarmUpAsync(CancellationToken.None);
      var unavailable = await withoutRuntime.PhotosAsync("red", CancellationToken.None);
      Require(!unavailable.Available && withoutRuntime.PictureSearchUnavailable!.Contains(NoRuntime, StringComparison.Ordinal), $"Without a model runtime picture search says why; got {withoutRuntime.PictureSearchUnavailable}.");
      Require(runtime.UnavailableReason == NoRuntime && runtime.Status().Lanes.All(lane => lane.CompletedRuns == 0 && lane.LoadedSessions.Count == 0), "Nothing runs on a runtime that cannot run models.");
    }

    // The feed keeps the embeddings current as it refreshes items.
    embeddings.Vectors[items[4].Ordinal] = EmbeddingVectors.Quantize(Unit(dimension, (0, 1f)));
    feed.Publish(new LibraryChange(new[] { items[4].Id }, LibraryChangeCause.Import));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require((await searches.PhotosAsync("red", CancellationToken.None)).Ordinals.Contains(items[4].Ordinal), "A new embedding is searched once its item was refreshed.");
  }

  private static async Task SearchesTextAndColoursAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var menu = library.AddItem("o1", "a.jpg", "2017-01-01T10:00:00");
    var sign = library.AddItem("o2", "b.jpg", "2017-01-02T10:00:00");
    var plain = library.AddItem("o3", "c.jpg", "2017-01-03T10:00:00");
    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      TextInPhotoStore.Upsert(command, new TextInPhotoReading(menu.Id, "Kaffe og kake", 0, null, "test", "1", "en-US", 1, library.RevisionOf(menu.Id), "large", new string('0', 64), "2026-01-01T00:00:00Z"));
      TextInPhotoStore.Upsert(command, new TextInPhotoReading(sign.Id, "Kakebutikk", 0, null, "test", "1", "en-US", 1, library.RevisionOf(sign.Id), "large", new string('0', 64), "2026-01-01T00:00:00Z"));
      transaction.Commit();
    }

    var feed = await library.StartFeedAsync();
    var colors = new ColorMatcher(new[] { new ColorMatch(plain.Ordinal, 4.5f) });
    var searches = new LibrarySearches(library.DatabasePath, feed, null, null, colors);
    var queries = new LibraryQueries(library.DatabasePath, feed, searches);
    var text = searches.TextInPhotos("kake", CancellationToken.None);
    Require(text.Ordinals.SequenceEqual(new[] { menu.Ordinal, sign.Ordinal }) && text.Scores.SequenceEqual(new[] { 1f, 0.6f }), "A whole-word match scores 1 and leads; a match inside a word scores 0.6.");
    using (var connection = library.Open())
    {
      var span = TextInPhotoSearch.RowIdSpan(connection)!.Value;
      var firstRow = TextInPhotoSearch.SearchOrdinals(connection, "kake", span.First, span.First);
      var otherRows = TextInPhotoSearch.SearchOrdinals(connection, "kake", span.First + 1, span.Last);
      Require(firstRow.SequenceEqual(new[] { (menu.Ordinal, 1.0) }) && otherRows.SequenceEqual(new[] { (sign.Ordinal, 0.6) }), "A row id range finds the matches of its own rows only.");
    }

    var ranked = await queries.QueryAsync(Parse("""{"search":{"kind":"textInPhotos","value":"kake"}}"""), CancellationToken.None);
    Require(ranked.Header["sections"]!["tiers"]!.AsArray().Select(tier => tier!["key"]!.GetValue<string>()).SequenceEqual(new[] { "best", "good" }), "Text matches fall into Best and Good.");
    var matched = await queries.QueryAsync(Parse("""{"colorMatch":{"lab":[50,20,-10]},"search":{"kind":"textInPhotos","value":"kake"}}"""), CancellationToken.None);
    Require(matched.Header["itemCount"]!.GetValue<int>() == 0, "A colour match and a search both narrow the scope.");
    var colored = await queries.QueryAsync(Parse("""{"colorMatch":{"lab":[50,20,-10]}}"""), CancellationToken.None);
    Require(LibraryGridIndex.Values(colored.Columns[0]).Single() == plain.Ordinal && colors.Asked == (50, 20, -10), "A colour match asks the matcher and scopes to its matches.");
    try
    {
      await Queries(library, feed).QueryAsync(Parse("""{"colorMatch":{"lab":[50,20,-10]}}"""), CancellationToken.None);
      throw new InvalidOperationException("A colour match without a matcher should say so.");
    }
    catch (LibraryQueryUnavailableException ex)
    {
      Require(ex.Code == "color_match_not_available", "A colour match without colour analysis is not available.");
    }
  }

  private static async Task CancelsSupersededRequestsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.AddItem("c1", "a.jpg", "2016-01-01T10:00:00");
    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);
    using var first = queries.Begin("library.query", "grid", CancellationToken.None);
    using var other = queries.Begin("library.query", "panel", CancellationToken.None);
    using var second = queries.Begin("library.query", "grid", CancellationToken.None);
    Require(first.Token.IsCancellationRequested, "A newer request of the same surface cancels the older one.");
    Require(!other.Token.IsCancellationRequested && !second.Token.IsCancellationRequested, "Other surfaces and the newest request run on.");
    try
    {
      await queries.QueryAsync(LibraryQueryRequest.Library, first.Token);
      throw new InvalidOperationException("A cancelled query should stop.");
    }
    catch (OperationCanceledException)
    {
    }
  }

  private static async Task KeepsTheSummaryCurrentWithTheTimelineAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var may = library.AddItem("s1", "2024/a.jpg", "2024-05-01T10:00:00");
    var june = library.AddItem("s2", "2024/b.jpg", "2024-06-01T10:00:00");
    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);
    library.Execute(
        """
        INSERT INTO item_days (minnex_item_id, date, rough, located, video) VALUES ($may, '2024-05-01', 0, 0, 0), ($june, '2024-06-01', 0, 0, 0);
        INSERT INTO day_summaries (date, chapter_kind, chapter_key, chapter_id, exact_count, rough_count, caption, day_key, day_title, updated_at) VALUES
          ('2024-05-01', 'event', 'event:party', 'event:party/2024-05-01', 1, 0, '[]', 'event:party', 'The party', 'now'),
          ('2024-06-01', 'everyday', 'month:2024-06', 'month:2024-06/2024-06-01', 1, 0, '[]', 'month:2024-06', NULL, 'now');
        INSERT INTO story_sweep_versions (stage_id, version) VALUES ('summarize_days', 1);
        """,
        ("$may", may.Id),
        ("$june", june.Id));
    var facts = new HeldTimelineFacts();
    var told = 0;
    var chapters = new Minnex.Photos.Sidecar.Stories.TimelineChapters(library.DatabasePath, facts)
    {
      ReloadPause = TimeSpan.Zero,
      ReloadWait = TimeSpan.FromMilliseconds(20),
      Reloaded = () => Interlocked.Increment(ref told),
    };
    var summaries = new LibrarySummaries(library.DatabasePath, queries, chapters);
    // The first index is in before the summary is asked for: a summary asked for while it is read counts no events yet.
    chapters.Current(CancellationToken.None);
    var first = JsonNode.Parse(await summaries.GetAsync(CancellationToken.None))!;
    Require(first["itemCount"]!.GetValue<int>() == 2 && first["eventCount"]!.GetValue<int>() == 1, $"The summary counts the library and its titled events: {first.ToJsonString()}.");
    var counted = summaries.Counts;
    Require(await summaries.GetAsync(CancellationToken.None) == first.ToJsonString() && summaries.Counts == counted, "An unchanged library is not counted again.");

    // June becomes an event while the new timeline index is held up: the summary answers from the last
    // index, and once the new one is in, a read with no further write counts it.
    var toldBefore = Volatile.Read(ref told);
    facts.Hold();
    library.Execute("""
        UPDATE day_summaries SET chapter_kind = 'event', chapter_key = 'event:june', chapter_id = 'event:june/2024-06-01', day_title = 'June' WHERE date = '2024-06-01';
        UPDATE story_sweep_versions SET version = 2 WHERE stage_id = 'summarize_days';
        """);
    var during = JsonNode.Parse(await summaries.GetAsync(CancellationToken.None))!;
    Require(during["eventCount"]!.GetValue<int>() == 1, $"While the new index is read the summary counts the last one: {during.ToJsonString()}.");
    Require(Volatile.Read(ref told) == toldBefore, "Nothing is told before the new index is in.");
    facts.Release();
    // The new index is told just after its read ends.
    for (var waited = 0; Volatile.Read(ref told) == toldBefore && waited < 500; waited++)
    {
      await Task.Delay(10);
    }

    while (chapters.Loading is { } loading)
    {
      await loading;
    }

    Require(Volatile.Read(ref told) == toldBefore + 1, "A newer index after an older answer is told once.");
    var after = JsonNode.Parse(await summaries.GetAsync(CancellationToken.None))!;
    Require(after["eventCount"]!.GetValue<int>() == 2 && after["version"]!.GetValue<long>() > first["version"]!.GetValue<long>(), $"The summary counts the new index without another write: {after.ToJsonString()}.");

    // Named active non-hidden people (excluding pets, hidden, merged, removed, and unnamed) and active albums are counted and bump version.
    Require(after["peopleCount"]!.GetValue<int>() == 0 && after["albumCount"]!.GetValue<int>() == 0, $"Empty people and albums start at 0: {after.ToJsonString()}.");
    library.Execute("""
        INSERT INTO persons (id, name, state, merged_into_person_id, hidden, kind, created_by, created_at, updated_at)
        VALUES
          ('p_active', 'Anna Berg', 'active', NULL, 0, NULL, 'user', '2026-09-29T10:00:00Z', '2026-09-29T10:00:00Z'),
          ('p_hidden', 'Hidden One', 'active', NULL, 1, NULL, 'user', '2026-09-29T10:00:00Z', '2026-09-29T10:00:00Z'),
          ('p_merged', 'Merged One', 'active', 'p_active', 0, NULL, 'user', '2026-09-29T10:00:00Z', '2026-09-29T10:00:00Z'),
          ('p_removed', 'Removed One', 'removed', NULL, 0, NULL, 'user', '2026-09-29T10:00:00Z', '2026-09-29T10:00:00Z'),
          ('p_pet', 'Mimi', 'active', NULL, 0, 'pet', 'user', '2026-09-29T10:00:00Z', '2026-09-29T10:00:00Z'),
          ('p_blank', '   ', 'active', NULL, 0, NULL, 'user', '2026-09-29T10:00:00Z', '2026-09-29T10:00:00Z');
        INSERT INTO albums (id, name, kind, state, created_at, updated_at)
        VALUES
          ('alb_1', 'Summer', 'fixed', 'active', '2026-09-29T10:00:00Z', '2026-09-29T10:00:00Z'),
          ('alb_2', 'Old', 'fixed', 'deleted', '2026-09-29T10:00:00Z', '2026-09-29T10:00:00Z');
        """);
    var withPeopleAndAlbums = JsonNode.Parse(await summaries.GetAsync(CancellationToken.None))!;
    Require(withPeopleAndAlbums["peopleCount"]!.GetValue<int>() == 1
        && withPeopleAndAlbums["albumCount"]!.GetValue<int>() == 1
        && withPeopleAndAlbums["version"]!.GetValue<long>() > after["version"]!.GetValue<long>(),
        $"Summary counts only active named non-hidden non-merged people and active albums, bumping version: {withPeopleAndAlbums.ToJsonString()}.");
  }

  /// <summary>
  /// Once warm, LibrarySummaries answers immediately from its cached snapshot while a slow background refresh runs
  /// off the request thread, then serves the updated counts once the background refresh completes.
  /// </summary>
  private static async Task SummaryReturnsCachedJsonImmediatelyWhileBackgroundRefreshRunsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.AddItem("a", "2024/a.jpg", "2024-06-01T10:00:00");
    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);
    var chapters = new Minnex.Photos.Sidecar.Stories.TimelineChapters(library.DatabasePath, new HeldTimelineFacts())
    {
      ReloadPause = TimeSpan.Zero,
      ReloadWait = TimeSpan.FromMilliseconds(20),
    };
    chapters.Current(CancellationToken.None);

    using var refreshEntered = new ManualResetEventSlim(false);
    using var allowRefresh = new ManualResetEventSlim(true);
    var summaries = new LibrarySummaries(library.DatabasePath, queries, chapters)
    {
      WarmWaitBudget = TimeSpan.FromMilliseconds(20),
      OnBackgroundRefreshStart = () =>
      {
        refreshEntered.Set();
        allowRefresh.Wait(TimeSpan.FromSeconds(5));
      },
    };

    var initial = JsonNode.Parse(await summaries.GetAsync(CancellationToken.None))!;
    Require(initial["albumCount"]!.GetValue<int>() == 0, $"Initial album count is 0: {initial.ToJsonString()}.");

    // Insert a new album while blocking the background refresh so we can prove GetAsync never stalls.
    library.Execute("""
        INSERT INTO albums (id, name, kind, state, created_at, updated_at)
        VALUES ('alb_swr', 'Stale While Revalidate', 'fixed', 'active', '2026-09-29T10:00:00Z', '2026-09-29T10:00:00Z');
        """);
    refreshEntered.Reset();
    allowRefresh.Reset();

    var sw = System.Diagnostics.Stopwatch.StartNew();
    var stale = JsonNode.Parse(await summaries.GetAsync(CancellationToken.None))!;
    sw.Stop();
    Require(sw.Elapsed < TimeSpan.FromMilliseconds(250), $"Warm summary returned cached JSON without blocking (took {sw.ElapsedMilliseconds} ms).");
    Require(stale["albumCount"]!.GetValue<int>() == 0, "Returns previous cached albumCount while refresh is blocked.");
    Require(refreshEntered.Wait(TimeSpan.FromSeconds(2)), "Background refresh started asynchronously.");

    // A second concurrent call while the background refresh is still running returns in < 10 ms immediately.
    var sw2 = System.Diagnostics.Stopwatch.StartNew();
    var immediate = await summaries.GetAsync(CancellationToken.None);
    sw2.Stop();
    Require(sw2.Elapsed < TimeSpan.FromMilliseconds(50), $"Concurrent summary call while refresh is in-flight returned immediately (took {sw2.ElapsedMilliseconds} ms).");
    Require(immediate == stale.ToJsonString(), "Concurrent summary call returns cached JSON.");

    // Release background refresh and wait for it to finish; next call sees updated albumCount == 1.
    allowRefresh.Set();
    if (summaries.Refreshing is { } inFlight)
    {
      await inFlight;
    }

    var refreshed = JsonNode.Parse(await summaries.GetAsync(CancellationToken.None))!;
    Require(refreshed["albumCount"]!.GetValue<int>() == 1, $"Updated summary reflects new album once refresh finishes: {refreshed.ToJsonString()}.");
  }

  /// <summary>The longest the Library's summary and first tiles may take while the view is built or rows change.</summary>
  private static readonly TimeSpan LibraryAnswerBound = TimeSpan.FromSeconds(1);

  /// <summary>
  /// A library with no saved view: the view is built while one facet source holds every part after the first, as a
  /// large library does for minutes. The summary and the first tiles answer within the bound from the first part,
  /// also while changes for every photo arrive; each later part is told as a library change; and once the view is
  /// built, a job that changes the places of every photo again and again does not keep them from answering.
  /// </summary>
  private static async Task AnswersFromTheFirstPartOfABuildAndWhileRowsChangeAsync()
  {
    using var held = new HoldingFacetSource(firstHeldOrdinal: 4);
    await using var library = new LibraryViewTestLibrary();
    try
    {
      var items = Enumerable.Range(0, 40).Select(number => library.AddItem($"g{number}", $"2024/g{number}.jpg", $"2024-03-{1 + (number % 28):00}T10:00:00")).ToArray();
      var ids = items.Select(item => item.Id).ToArray();
      var everyOrdinal = items.Select(item => item.Ordinal).ToArray();
      var firstPart = everyOrdinal.Where(ordinal => ordinal < 4).ToArray();
      Require(firstPart.Length is > 0 and < 40, "The first part of the build holds some of the photos, not all.");
      var cursor = library.Events.Cursor;
      var feed = library.StartFeed(new IFacetSource[] { held }, options: LibraryViewTestLibrary.FastOptions with { BuildChunk = 1000, FirstBuildChunk = 4 });
      var queries = Queries(library, feed);
      var chapters = new Minnex.Photos.Sidecar.Stories.TimelineChapters(library.DatabasePath, new HeldTimelineFacts()) { ReloadPause = TimeSpan.Zero, ReloadWait = TimeSpan.FromMilliseconds(20) };
      var summaries = new LibrarySummaries(library.DatabasePath, queries, chapters);

      async Task<(int Items, int Tiles, TimeSpan Took)> AnswerAsync(IReadOnlyList<int> ordinals)
      {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await feed.Ready.WaitAsync(limit.Token);
        var summary = JsonNode.Parse(await summaries.GetAsync(limit.Token))!;
        var tiles = queries.Tiles(ordinals, "http://engine", limit.Token)["tiles"]!.AsArray().Count;
        return (summary["itemCount"]!.GetValue<int>(), tiles, clock.Elapsed);
      }

      (int Items, int Tiles, TimeSpan Took) first;
      try
      {
        first = await AnswerAsync(firstPart);
      }
      catch (OperationCanceledException)
      {
        throw new InvalidOperationException("The Library did not answer while the view was built: the summary and the first tiles waited for the whole build.");
      }

      Require(first.Took < LibraryAnswerBound, $"The summary and the first tiles answer within {LibraryAnswerBound.TotalSeconds:0} s while the view is built; they took {first.Took.TotalMilliseconds:0} ms.");
      Require(first.Items == firstPart.Length && first.Tiles == firstPart.Length, $"The first answer holds the photos of the first part of the build: {first.Items} counted, {first.Tiles} tiles, {firstPart.Length} built.");
      await held.WaitUntilHoldingAsync(TimeSpan.FromSeconds(5));
      Require(held.Holding, "The rest of the build is still held while the Library answers.");

      // Changes for every photo arrive while the build is held: the Library answers from what it has.
      library.Execute("UPDATE minnex_items SET latitude = 59.9, longitude = 10.7;");
      feed.Publish(new LibraryChange(ids, LibraryChangeCause.Sweep, new[] { "date" }));
      var during = await AnswerAsync(firstPart);
      Require(during.Took < LibraryAnswerBound && during.Tiles == firstPart.Length, $"With changes for every photo waiting, the summary and the first tiles answer within the bound; they took {during.Took.TotalMilliseconds:0} ms.");

      held.Release();
      await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
      var built = await AnswerAsync(everyOrdinal);
      Require(built.Items == 40 && built.Tiles == 40, $"Once the build ended the Library holds every photo: {built.Items} counted, {built.Tiles} tiles.");
      var told = library.Events.Read(cursor, 1000).Events.Where(entry => entry.Name == LibraryEventNames.Changed && entry.Payload["scope"]!.GetValue<string>() == "library").ToArray();
      Require(told.Length > 0, "A part of the build that lands after the first is told as a change of the library.");

      // A job that changes the place of every photo, again and again: every answer stays within the bound.
      using var stop = new CancellationTokenSource();
      var job = Task.Run(async () =>
      {
        for (var round = 0; !stop.IsCancellationRequested; round++)
        {
          library.Execute("UPDATE minnex_items SET latitude = $latitude;", ("$latitude", 59.0 + ((round % 50) / 100.0)));
          feed.Publish(new LibraryChange(ids, LibraryChangeCause.Sweep));
          await Task.Delay(2);
        }
      });
      var slowest = TimeSpan.Zero;
      for (var read = 0; read < 25; read++)
      {
        var answer = await AnswerAsync(everyOrdinal);
        Require(answer.Items == 40 && answer.Tiles == 40, $"While rows change the Library still holds every photo: {answer.Items} counted, {answer.Tiles} tiles.");
        slowest = answer.Took > slowest ? answer.Took : slowest;
        await Task.Delay(10);
      }

      stop.Cancel();
      await job;
      Require(slowest < LibraryAnswerBound, $"While a job changes the place of every photo, the summary and the tiles answer within the bound; the slowest took {slowest.TotalMilliseconds:0} ms.");
    }
    finally
    {
      held.Release();
    }
  }

  /// <summary>A facet source that holds every fill that names a photo from an ordinal on, until released: a build whose later parts take long.</summary>
  private sealed class HoldingFacetSource : IFacetSource, IDisposable
  {
    private readonly ManualResetEventSlim open = new(initialState: false);
    private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly int firstHeldOrdinal;
    private volatile bool holding;

    public HoldingFacetSource(int firstHeldOrdinal)
    {
      this.firstHeldOrdinal = firstHeldOrdinal;
    }

    public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = Array.Empty<FacetDimensionDefinition>();

    public bool Holding => holding;

    public Task WaitUntilHoldingAsync(TimeSpan timeout) => entered.Task.WaitAsync(timeout);

    public void Release() => open.Set();

    public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
    {
      if (items.Any(item => item.Ordinal >= firstHeldOrdinal) && !open.IsSet)
      {
        holding = true;
        entered.TrySetResult();
        open.Wait(TimeSpan.FromSeconds(60), cancellationToken);
        holding = false;
      }
    }

    public void Dispose() => open.Dispose();
  }

  /// <summary>Story facts whose loading can be held up, to see what is answered while a timeline index is read.</summary>
  private sealed class HeldTimelineFacts : Minnex.Photos.Sidecar.Stories.IStoryItemFacts
  {
    private readonly ManualResetEventSlim open = new(initialState: true);

    public void Hold() => open.Reset();

    public void Release() => open.Set();

    public void Load(SqliteConnection connection, IReadOnlyList<Minnex.Photos.Sidecar.Stories.StoryItem> items, Minnex.Photos.Sidecar.Stories.StoryItemFacts?[] facts, CancellationToken cancellationToken) =>
        open.Wait(TimeSpan.FromSeconds(30), cancellationToken);

    public Minnex.Photos.Sidecar.Stories.TripPlace? Place(SqliteConnection connection, string placeId) => null;
  }

  private static LibraryQueries Queries(LibraryViewTestLibrary library, LibraryFeed feed) =>
      new(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null));

  private static LibraryQueryRequest Parse(string json)
  {
    using var document = JsonDocument.Parse(json);
    return LibraryQueryRequest.Parse(document.RootElement);
  }

  private static float[] Unit(int dimension, params (int Index, float Value)[] values)
  {
    var vector = new float[dimension];
    foreach (var (index, value) in values)
    {
      vector[index] = value;
    }

    EmbeddingVectors.Normalize(vector);
    return vector;
  }

  /// <summary>The cosine of a stored int8 embedding with a unit query: its dot product over 127.</summary>
  private static double ReferenceCosine(sbyte[] stored, float[] query)
  {
    double sum = 0;
    for (var index = 0; index < stored.Length; index++)
    {
      sum += stored[index] * (double)query[index];
    }

    return sum / 127;
  }

  private static double ReferenceInt8Cosine(sbyte[] left, sbyte[] right)
  {
    double dot = 0, a = 0, b = 0;
    for (var index = 0; index < left.Length; index++)
    {
      dot += left[index] * right[index];
      a += left[index] * left[index];
      b += right[index] * right[index];
    }

    return dot / Math.Sqrt(a * b);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class TileColorRows : ILibraryRowSource
  {
    private readonly int ordinal;
    private readonly int rgb;

    public TileColorRows(int ordinal, int rgb)
    {
      this.ordinal = ordinal;
      this.rgb = rgb;
    }

    public void Fill(LibraryRowBatch rows, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
    {
      foreach (var item in items)
      {
        rows.SetTileColor(item.Ordinal, item.Ordinal == ordinal ? rgb : null);
      }
    }
  }

  private sealed class NamePart : ILibraryTilePart
  {
    public string Name => "part";

    public IReadOnlyList<JsonNode?> Read(SqliteConnection connection, IReadOnlyList<string> minnexItemIds, CancellationToken cancellationToken) =>
        minnexItemIds.Select(id => (JsonNode?)JsonValue.Create("part of " + id)).ToArray();
  }

  private sealed class ScoreSource : IRepresentativeSource
  {
    private readonly IReadOnlyDictionary<int, double> scores;

    public ScoreSource(IReadOnlyDictionary<int, double> scores) => this.scores = scores;

    public void Fill(SqliteConnection connection, IReadOnlyList<FacetItem> items, Span<RepresentativeInput> inputs, CancellationToken cancellationToken)
    {
      for (var position = 0; position < items.Count; position++)
      {
        inputs[position].PickScore = scores[items[position].Ordinal];
        inputs[position].Assessed = true;
      }
    }
  }

  private sealed class EmbeddingSource : IImageEmbeddingSource
  {
    public EmbeddingSource(Dictionary<int, sbyte[]> vectors) => Vectors = vectors;

    public Dictionary<int, sbyte[]> Vectors { get; }

    public void Read(SqliteConnection connection, string modelId, IReadOnlyList<FacetItem>? items, Action<int, ReadOnlySpan<sbyte>> sink, CancellationToken cancellationToken)
    {
      foreach (var (ordinal, vector) in Vectors)
      {
        if (items is null || items.Any(item => item.Ordinal == ordinal))
        {
          sink(ordinal, vector);
        }
      }
    }
  }

  private sealed class WordEncoder : ISearchTextEncoder
  {
    private readonly IReadOnlyDictionary<string, float[]> words;

    public WordEncoder(IReadOnlyDictionary<string, float[]> words) => this.words = words;

    public string ModelId => "test-model";

    public double LogitScale => 112.669;

    public double LogitBias => -16.772;

    public Task<float[]> EmbedQueryAsync(string query, CancellationToken cancellationToken) =>
        Task.FromResult(words.TryGetValue(query, out var vector) ? vector : new float[words.First().Value.Length]);
  }

  private sealed class ColorMatcher : IColorMatcher
  {
    private readonly IReadOnlyList<ColorMatch> matches;

    public ColorMatcher(IReadOnlyList<ColorMatch> matches) => this.matches = matches;

    public (double, double, double)? Asked { get; private set; }

    public IReadOnlyList<ColorMatch> Match(SqliteConnection connection, double lightness, double a, double b, CancellationToken cancellationToken)
    {
      Asked = (lightness, a, b);
      return matches;
    }
  }
}
