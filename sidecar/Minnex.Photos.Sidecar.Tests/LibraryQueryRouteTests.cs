using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The library query routes of a running sidecar: the view query in both encodings, dimensions,
/// tiles, suggestions, segments and searches, the minnex item detail with its includes, the event
/// stream after a user intent command, and the saved view that the next start opens.
/// </summary>
internal static class LibraryQueryRouteTests
{
  public static async Task RunAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var photo = library.AddItem("h1", "2024/a.jpg", "2024-04-01T12:00:00");
    var clip = library.AddItem("h2", "2024/b.mp4", "2024-04-02T12:00:00", mimeType: "video/mp4", durationSeconds: 3);
    library.AddItem("h3", "2023/c.jpg", "2023-08-08T08:00:00");
    library.MarkAllChecked();

    string firstLineage;
    using (var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot))
    {
      var http = sidecar.Http;
      var cursor = (await GetJson(http, "/api/app/events"))["cursor"]!.GetValue<long>();

      var query = await PostJson(http, "/api/app/query", """{"counts":["date"]}""");
      Require(query["itemCount"]!.GetValue<int>() == 3 && query["videoCount"]!.GetValue<int>() == 1, $"library.query answers over HTTP: {query.ToJsonString()[..Math.Min(300, query.ToJsonString().Length)]}.");
      var members = query["columns"]!["members"]!.AsArray().Select(value => value!.GetValue<int>()).ToArray();
      Require(members.SequenceEqual(new[] { clip.Ordinal, photo.Ordinal, library.OrdinalOf("minnex_item_h3") }), "The JSON encoding lists the members newest first.");
      Require(query["counts"]!["date"]!["nodes"]!["date:2024"]!.GetValue<int>() == 2, "Counts come back with the query.");

      using (var binaryRequest = new HttpRequestMessage(HttpMethod.Post, "/api/app/query") { Content = new StringContent("{}", Encoding.UTF8, "application/json") })
      {
        binaryRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(LibraryGridIndex.ContentType));
        using var response = await http.SendAsync(binaryRequest);
        Require(response.Content.Headers.ContentType?.MediaType == LibraryGridIndex.ContentType, "The grid encoding is sent when asked for.");
        var decoded = LibraryGridIndex.ReadBinary(await response.Content.ReadAsByteArrayAsync());
        Require(LibraryGridIndex.Values(decoded.Columns["members"]).Select(value => (int)value).SequenceEqual(members), "The binary encoding holds the same members.");
      }

      var invalid = await http.PostAsync("/api/app/query", new StringContent("""{"groupBy":"weather"}""", Encoding.UTF8, "application/json"));
      var error = JsonNode.Parse(await invalid.Content.ReadAsStringAsync())!["error"]!;
      Require(invalid.StatusCode == HttpStatusCode.BadRequest && error["code"]!.GetValue<string>() == "VALIDATION_ERROR" && error["details"]!["field"]!.GetValue<string>() == "groupBy", "An invalid query answers VALIDATION_ERROR with its field.");

      var dimensions = await GetJson(http, "/api/app/dimensions?keys=date");
      Require(dimensions["dimensions"]!.AsArray().Any(dimension => dimension!["key"]!.GetValue<string>() == "folder" && dimension["nodes"] is null), "library.dimensions lists the dimensions with values, trees only when asked.");
      var tiles = await PostJson(http, "/api/app/library/tiles", $$$"""{"ordinals":[{{{clip.Ordinal}}}]}""");
      Require(tiles["tiles"]![0]!["minnexItemId"]!.GetValue<string>() == clip.Id && tiles["tiles"]![0]!["thumbnailUrl"]!.GetValue<string>().StartsWith(http.BaseAddress!.ToString().TrimEnd('/'), StringComparison.Ordinal), "library.tiles names the minnex item and an absolute thumbnail URL.");
      var byId = await PostJson(http, "/api/app/library/tiles", $$$"""{"minnexItemIds":["{{{photo.Id}}}","minnex_item_unknown","{{{clip.Id}}}"]}""");
      Require(byId["tiles"]!.AsArray().Select(tile => tile!["minnexItemId"]!.GetValue<string>()).SequenceEqual(new[] { photo.Id, clip.Id }), "library.tiles finds tiles by minnex item id too, in the order asked.");
      var suggest = await PostJson(http, "/api/app/library/suggest", """{"text":"2024"}""");
      Require(suggest["rows"]![0]!["nodeId"]!.GetValue<string>() == "date:2024", "library.suggest finds values by their label.");
      var segments = await PostJson(http, "/api/app/timeline/segments", """{"grouping":"year"}""");
      Require(segments["segments"]!.AsArray().Count == 2, "timeline.segments cuts the result by year.");
      var counted = await PostJson(http, "/api/app/library/counts", """{"query":{},"counts":["date"]}""");
      Require(counted["counts"]!["date"]!["nodes"]!["date:2024"]!.GetValue<int>() == 2 && counted["itemCount"]!.GetValue<int>() == 3 && counted["columns"] is null, $"library.counts answers the counts without the grid index: {counted.ToJsonString()}.");
      var chapters = await PostJson(http, "/api/app/timeline/chapters", """{"open":[]}""");
      Require(chapters["chapters"] is JsonArray && chapters["itemCount"]!.GetValue<int>() == 3 && chapters["version"] is not null, $"timeline.chapters answers over the view: {chapters.ToJsonString()}.");
      // The captions of an open chapter are kept by a stamp of the calendar and the workouts, read on the real schema.
      using (var connection = PipelineSqlite.OpenRead(library.DatabasePath))
      {
        var stamp = Minnex.Photos.Sidecar.Stories.TimelineChapters.SharedStamp(connection);
        Require(stamp.Split('|').Length == 3, $"The captions' stamp reads the user's changes, the calendar and the workouts: {stamp}.");
      }
      var albumList = await GetJson(http, "/api/app/albums");
      Require(albumList["folders"] is JsonArray && albumList["albums"] is JsonArray, $"albums.list answers the folders and the albums: {albumList.ToJsonString()}.");
      var picture = await PostJson(http, "/api/app/search/photos", """{"text":"a red car"}""");
      if (TestResources.HasPacks(Minnex.Node.Runtime.ModelCatalog.SiglipBaseId))
      {
        Require(picture["search"]!["kind"]!.GetValue<string>() == "photos" && picture["search"]!["matches"]!.GetValue<int>() == 0 && picture["itemCount"]!.GetValue<int>() == 0, $"A picture search in a library without image embeddings finds nothing: {picture.ToJsonString()}.");
      }
      else
      {
        // Without the image model the search says it cannot run and the page stays as it is.
        Require(picture["search"]!["kind"]!.GetValue<string>() == "photos" && !picture["search"]!["available"]!.GetValue<bool>() && picture["search"]!["code"]!.GetValue<string>() == "search_not_available" && picture["itemCount"]!.GetValue<int>() == 0, $"A picture search without the image model says it is not available: {picture.ToJsonString()}.");
        TestGroups.Skip("LibraryQueryRouteTests (picture search over a library without embeddings)", $"the model pack {Minnex.Node.Runtime.ModelCatalog.SiglipBaseId}");
      }

      var representatives = await PostJson(http, "/api/app/library/representatives", """{"n":2}""");
      Require(representatives["count"]!.GetValue<int>() == 3 && representatives["representatives"]!.AsArray().Count == 2, $"library.representatives picks n of the result: {representatives.ToJsonString()} {byId.ToJsonString()}.");

      // One grid index names itself; asked again with that tag, the engine answers that it is the same.
      string gridTag;
      using (var tagged = new HttpRequestMessage(HttpMethod.Post, "/api/app/query") { Content = new StringContent("""{"counts":["date"]}""", Encoding.UTF8, "application/json") })
      {
        tagged.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(LibraryGridIndex.ContentType));
        using var response = await http.SendAsync(tagged);
        var decoded = LibraryGridIndex.ReadBinary(await response.Content.ReadAsByteArrayAsync());
        gridTag = decoded.Header["tag"]!.GetValue<string>();
        Require(!decoded.Columns.ContainsKey("time") && !decoded.Columns.ContainsKey("precision") && !decoded.Columns.ContainsKey("section"), "The default grid index leaves out the columns the app does not read.");
      }

      var same = await PostJson(http, "/api/app/query", $$$"""{"counts":["date"],"ifTag":"{{{gridTag}}}"}""");
      Require(same["same"]!.GetValue<bool>() && same["columns"] is null && same["counts"]!["date"]!["nodes"]!["date:2024"]!.GetValue<int>() == 2, $"The same grid is answered as the same, with its counts: {same.ToJsonString()}.");
      var other = await PostJson(http, "/api/app/query", """{"selections":{"date":{"selected":["date:2023"]}},"ifTag":"0000"}""");
      Require(other["same"] is null && other["itemCount"]!.GetValue<int>() == 1, "Another grid is answered whole.");
      var withDays = await PostJson(http, "/api/app/query", """{"columns":["daySections","time"]}""");
      Require(withDays["sections"]!["days"] is null && withDays["columns"]!["dayKey"]!.AsArray().Count == 3 && withDays["columns"]!["time"] is JsonArray, "Asked for, the day sections come as columns and the time column comes along.");

      // The list of dimensions alone, and an unchanged answer is not sent again.
      var listOnly = await GetJson(http, "/api/app/dimensions?keys=date&nodes=0");
      Require(listOnly["dimensions"]!.AsArray().All(dimension => dimension!["nodes"] is null) && listOnly["dimensions"]!.AsArray().Any(dimension => dimension!["key"]!.GetValue<string>() == "date"), "nodes=0 lists the dimensions without trees.");
      // Settings orders and hides every filter, also the ones without values in this library.
      var withValues = listOnly["dimensions"]!.AsArray().Select(dimension => dimension!["key"]!.GetValue<string>()).ToHashSet();
      var every = (await GetJson(http, "/api/app/dimensions?keys=date&nodes=0&empty=1"))["dimensions"]!.AsArray();
      var empty = every.Where(dimension => !dimension!["hasValues"]!.GetValue<bool>()).Select(dimension => dimension!["key"]!.GetValue<string>()).ToArray();
      Require(empty.Length > 0 && empty.All(key => !withValues.Contains(key)), $"empty=1 lists the dimensions without values too, marked so; got {string.Join(", ", empty)}.");
      Require(withValues.All(key => every.Any(dimension => dimension!["key"]!.GetValue<string>() == key && dimension["hasValues"]!.GetValue<bool>())), "empty=1 keeps every dimension with values.");
      Require(every.Select(dimension => dimension!["position"]!.GetValue<int>()).SequenceEqual(Enumerable.Range(0, every.Count)), "Every listed dimension has its place in the panel order.");
      using (var first = await http.GetAsync("/api/app/dimensions?keys=date"))
      {
        var etag = first.Headers.ETag;
        Require(etag is not null, "The dimensions answer carries a tag.");
        using var again = new HttpRequestMessage(HttpMethod.Get, "/api/app/dimensions?keys=date");
        again.Headers.IfNoneMatch.Add(etag!);
        using var unchanged = await http.SendAsync(again);
        Require(unchanged.StatusCode == HttpStatusCode.NotModified, $"An unchanged dimensions answer is not sent again: {(int)unchanged.StatusCode}.");
      }

      // Ids alone, in the order asked.
      var ids = await PostJson(http, "/api/app/library/tiles", $$$"""{"ordinals":[{{{photo.Ordinal}}},{{{clip.Ordinal}}},999999],"idsOnly":true}""");
      Require(ids["minnexItemIds"]!.AsArray().Select(id => id!.GetValue<string>()).SequenceEqual(new[] { photo.Id, clip.Id }) && ids["tiles"] is null, $"idsOnly gives the ids in the order asked: {ids.ToJsonString()}.");

      // The covers of many sets in one request.
      var picks = await PostJson(http, "/api/app/library/picks", $$$"""{"requests":[{"query":{},"n":2},{"ordinals":[{{{photo.Ordinal}}}],"n":1},{"query":{"scope":{"albumId":"album_none"}},"n":1}]}""");
      var answers = picks["answers"]!.AsArray();
      Require(answers.Count == 3 && answers[0]!["count"]!.GetValue<int>() == 3 && answers[1]!["count"]!.GetValue<int>() == 1, $"library.picks answers every set with its count: {picks.ToJsonString()}.");
      Require(answers.Take(2).SelectMany(answer => answer!["tiles"]!.AsArray()).All(tile => !tile!["blurred"]!.GetValue<bool>() && tile["assessed"] is null), "A cover is never sensitive or unchecked, and no tile says whether its check has run.");
      Require(answers[2]!["error"]!["code"]!.GetValue<string>() == "VALIDATION_ERROR", "A set that cannot be read answers its own error.");

      // The numbers beside the sections.
      var summary = await GetJson(http, "/api/app/library/summary");
      Require(summary["itemCount"]!.GetValue<int>() == 3 && summary["tripCount"]!.GetValue<int>() == 0 && summary["workoutCount"]!.GetValue<int>() == 0 && summary["eventCount"]!.GetValue<int>() == 0 && summary["version"] is not null,
          $"library.summary counts the library: {summary.ToJsonString()}.");
      Require((await GetJson(http, "/api/app/library/summary"))["version"]!.GetValue<long>() == summary["version"]!.GetValue<long>(), "An unchanged library keeps its summary version.");

      // Chapters asked for only by kind and without their days.
      var kinds = await PostJson(http, "/api/app/timeline/chapters", """{"open":[],"kinds":["trip"],"days":false}""");
      Require(kinds["chapters"]!.AsArray().All(chapter => chapter!["kind"]!.GetValue<string>() == "trip" && chapter["days"] is null), $"timeline.chapters keeps only the kinds asked for: {kinds.ToJsonString()}.");

      var detail = await GetJson(http, $"/api/app/minnex-items/{photo.Id}?include=values,fileCopies,provenance,history,intent");
      var item = detail["minnexItem"]!;
      Require(item["values"] is JsonObject && item["fileCopies"]!.AsArray().Count == 1 && item["history"] is JsonArray && item["intent"] is JsonObject, "minnexItems.get composes values, file copies, history and intent.");
      var story = await http.GetAsync($"/api/app/minnex-items/{photo.Id}?include=weather,activity,trip");
      Require(story.IsSuccessStatusCode, $"minnexItems.get composes the story parts: {await story.Content.ReadAsStringAsync()}.");
      var storyKeys = (await GetJson(http, "/api/app/dimensions"))["dimensions"]!.AsArray().Select(dimension => dimension!["key"]!.GetValue<string>()).ToHashSet();
      Require(storyKeys.Contains("sun"), $"The story dimensions are in the library index; got {string.Join(", ", storyKeys)}.");
      var unknown = await http.GetAsync($"/api/app/minnex-items/{photo.Id}?include=everything");
      Require(unknown.StatusCode == HttpStatusCode.BadRequest, "An unknown include is refused.");

      var rejectedReason = await http.PostAsync("/api/app/intent/leaveOut", new StringContent($$$"""{"targets":["{{{photo.Id}}}"],"payload":{"reason":"junk"},"surface":"library_selection_bar"}""", Encoding.UTF8, "application/json"));
      var rejectedText = await rejectedReason.Content.ReadAsStringAsync();
      var rejectedError = JsonNode.Parse(rejectedText)!["error"]!;
      Require(rejectedReason.StatusCode == HttpStatusCode.BadRequest && rejectedError["code"]!.GetValue<string>() == "VALIDATION_ERROR"
          && rejectedError["details"]?["field"]?.GetValue<string>() == "payload.reason",
          $"leaveOut refuses reason payloads over HTTP: {(int)rejectedReason.StatusCode} {rejectedText}.");

      var beforeCommand = cursor;
      var command = await http.PostAsync("/api/app/intent/leaveOut", new StringContent($$$"""{"targets":["{{{photo.Id}}}"],"payload":{},"surface":"library_selection_bar"}""", Encoding.UTF8, "application/json"));
      var commandText = await command.Content.ReadAsStringAsync();
      Require(command.IsSuccessStatusCode, $"The intent command runs: {commandText}.");
      var changeSetId = JsonNode.Parse(commandText)!["changeSetId"]!.GetValue<string>();
      var names = new HashSet<string>();
      var announcements = 0;
      bool IsAnnouncement(JsonNode entry) =>
          entry["event"]!.GetValue<string>() == LibraryEventNames.IntentApplied
          && entry["payload"]!["changeSetIds"]!.AsArray().Any(id => id!.GetValue<string>() == changeSetId);
      var deadline = DateTime.UtcNow.AddSeconds(20);
      while (DateTime.UtcNow < deadline && !(names.Contains(LibraryEventNames.IntentApplied) && names.Contains(LibraryEventNames.Changed)))
      {
        var page = await GetJson(http, $"/api/app/events?after={cursor}&waitMs=2000");
        cursor = page["cursor"]!.GetValue<long>();
        foreach (var entry in page["events"]!.AsArray())
        {
          names.Add(entry!["event"]!.GetValue<string>());
          announcements += IsAnnouncement(entry) ? 1 : 0;
        }
      }

      Require(names.Contains(LibraryEventNames.IntentApplied) && names.Contains(LibraryEventNames.Changed), $"A user intent command is announced as intent.applied and library.changed, got {string.Join(", ", names)}.");
      // Longer than the feed's poll and the dispatcher's pass, so a second announcement would be seen.
      var settle = DateTime.UtcNow.AddSeconds(1.5);
      while (DateTime.UtcNow < settle)
      {
        var page = await GetJson(http, $"/api/app/events?after={cursor}&waitMs=500");
        cursor = page["cursor"]!.GetValue<long>();
        announcements += page["events"]!.AsArray().Count(entry => IsAnnouncement(entry!));
      }

      Require(announcements == 1, $"A user intent command is announced once; got {announcements} intent.applied events for its change set.");
      var named = await GetJson(http, $"/api/app/events?after={beforeCommand}&names={LibraryEventNames.IntentApplied}");
      var namedEvents = named["events"]!.AsArray();
      Require(
          namedEvents.Count >= 1 && namedEvents.All(entry => entry!["event"]!.GetValue<string>() == LibraryEventNames.IntentApplied) && namedEvents.Count(entry => IsAnnouncement(entry!)) == 1,
          $"A reader of some event names gets only those over HTTP: {named.ToJsonString()}.");
      Require(named["cursor"]!.GetValue<long>() >= cursor, "The cursor of a reader of some names moves past the events of other names.");
      var leftOut = await PostJson(http, "/api/app/query", """{"selections":{"export":{"selected":["export:out"]}}}""");
      Require(leftOut["itemCount"]!.GetValue<int>() == 1, "The left-out minnex item is filtered by Export at once.");
      var shown = await PostJson(http, "/api/app/query", "{}");
      Require(shown["itemCount"]!.GetValue<int>() == 2, $"The library without an Export filter leaves the left-out minnex item out: {shown["itemCount"]}.");
      firstLineage = (string)ViewState(library.DatabasePath, "lineage")!;
      await sidecar.StopAsync();
    }

    Require(Convert.ToInt32(ViewState(library.DatabasePath, "clean")) == 1, "A sidecar that shuts down saves its view as complete.");
    using (var reopened = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot))
    {
      var query = await PostJson(reopened.Http, "/api/app/query", """{"selections":{"export":{"selected":["export:out"]}}}""");
      Require(query["itemCount"]!.GetValue<int>() == 1, "The next start answers from the saved view.");
      Require((string)ViewState(library.DatabasePath, "lineage")! == firstLineage && !reopened.Output.Contains("library.view.built", StringComparison.Ordinal), "The next start opens the saved view without a rebuild.");
      await reopened.StopAsync();
    }
  }

  private static object? ViewState(string databasePath, string column)
  {
    // The engine keeps its view in the library's part of the cache folder.
    var view = Path.Combine(IntentSidecarProcess.CacheFolderOf(databasePath), Path.GetFileName(LibraryFeed.ViewPathFor(databasePath)));
    using var connection = new SqliteConnection($"Data Source={view};Mode=ReadOnly;Pooling=False");
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT {column} FROM library_feed_state WHERE id = 1;";
    return command.ExecuteScalar();
  }

  private static async Task<JsonNode> GetJson(HttpClient http, string path)
  {
    using var response = await http.GetAsync(path);
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"GET {path} answered {(int)response.StatusCode}: {body}");
    return JsonNode.Parse(body)!;
  }

  private static async Task<JsonNode> PostJson(HttpClient http, string path, string json)
  {
    using var response = await http.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));
    var body = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"POST {path} answered {(int)response.StatusCode}: {body}");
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
