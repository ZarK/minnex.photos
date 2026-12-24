using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The filters count, suggest and narrow to what the Library shows under the user's settings. Three photos with one value of
/// every dimension each (a clear one, a blurred one, one whose check has not run), a fourth that is left out and a fifth the
/// settings keep out after its check are asked through the library queries: every count, value suggestion and narrowed grid
/// holds the three the Library shows and neither photo kept out, and the Library draws the photo whose check has not run
/// as a blurred photo. A check that runs later and whose result the settings keep out takes the photo out of the counts through
/// the normal change path. While the library hides flagged photos, the photo whose check has not run is out with them.
/// </summary>
internal static class FiltersFollowTheLibraryTests
{
  private static readonly string[] ValueDimensions = { "date", "folder", "import", "export", "color", "place", "person", "tag", "camera" };

  public static async Task RunAsync()
  {
    await FiltersCountWhatTheLibraryShowsAsync();
    await ACheckThatPutsAPhotoOutOfSightTakesItOutOfTheCountsAsync();
    await SettingsThatShowFlaggedPhotosDrawItAsItIsAsync();
    await SettingsThatBlurFlaggedPhotosBlurItAsync();
    await SettingsThatHideFlaggedPhotosLeaveItOutAsync();
    await OnlyTheSettingsAndWhatTheUserHidKeepAPhotoOutAsync();
  }

  /// <summary>
  /// The one rule every surface that reads the library itself applies (<see cref="ShownItems"/>), on photos whose check has
  /// not run and one the settings keep out after its check: the photo of a person the user hid and the one hidden in Apple
  /// Photos stay out while the user keeps them out, and come back when the user shows them.
  /// </summary>
  private static async Task OnlyTheSettingsAndWhatTheUserHidKeepAPhotoOutAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var plain = library.AddItem("plain", "Photos/plain.jpg", "2024-07-01T10:00:00");
    var ofHidden = library.AddItem("of-hidden", "Photos/of-hidden.jpg", "2024-07-02T10:00:00");
    var appleHidden = library.AddItem("apple-hidden", "Photos/apple-hidden.jpg", "2024-07-03T10:00:00");
    var byCheck = library.AddItem("by-check", "Photos/by-check.jpg", "2024-07-04T10:00:00");
    library.Execute("""
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES ('person_hidden', 'Hidden', 1, 'active', 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, 'person_hidden', 1);
        """, ("$id", ofHidden.Id));
    AppleHiddenTests.Hide(library, appleHidden.Id);
    library.Execute(InsertSensitivity("blurred", 1), ("$id", byCheck.Id));
    var all = new[] { plain.Id, ofHidden.Id, appleHidden.Id, byCheck.Id };
    HashSet<string> Shown()
    {
      using var connection = library.Open();
      return ShownItems.Of(connection, all);
    }

    Require(library.Scalar("SELECT COUNT(*) FROM item_sensitivity WHERE minnex_item_id <> $id;", ("$id", byCheck.Id)) is 0L, "Only the photo its check put out of sight is checked.");
    Require(Shown().SetEquals(new[] { plain.Id, byCheck.Id }), $"With sensitivity off by default, hidden person and Apple-hidden stay out while sensitivity out_of_sight is ignored; got {string.Join(",", Shown())}.");
    library.Execute("INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c', '2026-01-01T00:00:00.000Z');");
    Require(Shown().SetEquals(new[] { plain.Id }), $"With sensitivity enabled, only the plain one shows; got {string.Join(",", Shown())}.");
    library.Execute("INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('apple.hidden', '\"show\"', 'c', '2026-01-01T00:00:00.000Z');");
    Require(Shown().SetEquals(new[] { plain.Id, appleHidden.Id }), "With Apple-hidden photos shown, the Apple-hidden photo not checked yet shows too.");
    library.Execute("UPDATE persons SET hidden = 0 WHERE id = 'person_hidden';");
    Require(Shown().SetEquals(new[] { plain.Id, appleHidden.Id, ofHidden.Id }), "A person shown again brings their photo not checked yet back; the photo its check put out of sight stays out.");
  }

  private static async Task FiltersCountWhatTheLibraryShowsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var rows = Seed(library);
    var feed = await StartAsync(library);
    var queries = new LibraryQueries(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null));

    var counts = await CountsOfEveryDimensionAsync(queries, LibraryQueryRequest.Library);
    foreach (var dimension in ValueDimensions)
    {
      Require(Total(counts, dimension) == 3, $"{dimension}: the total counts the clear, the blurred and the photo not checked yet, got {Total(counts, dimension)}.");
    }

    foreach (var (dimension, node) in new[] { ("color", "color:crimson"), ("place", "place:lagos"), ("person", "person:zed"), ("tag", "tag:secret"), ("camera", "camera:z"), ("date", "date:2022") })
    {
      Require(Count(counts, dimension, node) == 1, $"{dimension}: a value only the photo not checked yet holds is counted ({node}), got {Count(counts, dimension, node)}.");
    }

    foreach (var (dimension, node) in new[] { ("color", "color:pink"), ("place", "place:hiddenville"), ("color", "color:black"), ("place", "place:keptville") })
    {
      Require(Count(counts, dimension, node) == 0, $"{dimension}: a value only a photo kept out of sight holds is counted 0 ({node}), got {Count(counts, dimension, node)}.");
    }

    foreach (var text in new[] { "lagos", "crimson", "secret", "zed", "bergen", "oslo" })
    {
      Require(await SuggestsValueAsync(queries, text), $"A value of a photo that may show is suggested, checked or not ({text}).");
    }

    foreach (var text in new[] { "hiddenville", "pink", "keptville", "black" })
    {
      Require(!await SuggestsValueAsync(queries, text), $"A value only a photo kept out of sight holds is not suggested ({text}).");
    }

    // The grid draws the photo not checked yet with the others, and not the photos kept out of sight.
    var whole = await TilesAsync(queries, LibraryQueryRequest.Library);
    Require(whole.SequenceEqual(new[] { rows.Waiting.Ordinal, rows.Blurred.Ordinal, rows.Clear.Ordinal }), $"The Library draws the photo not checked yet with the clear and the blurred photo, newest first, got {string.Join(",", whole)}.");

    // Every narrowed result holds it as it holds a checked photo: a chosen value, a value left out, a grouping and a scope.
    foreach (var (dimension, node) in new[] { ("color", "color:crimson"), ("place", "place:lagos"), ("person", "person:zed"), ("tag", "tag:secret"), ("camera", "camera:z"), ("date", "date:2022") })
    {
      var chosen = await TilesAsync(queries, Parse("{\"selections\":{\"" + dimension + "\":{\"selected\":[\"" + node + "\"]}}}"));
      Require(chosen.SequenceEqual(new[] { rows.Waiting.Ordinal }), $"{dimension}: choosing a value only the photo not checked yet holds draws that photo, got {string.Join(",", chosen)}.");
    }

    var leftOut = await TilesAsync(queries, Parse("""{"selections":{"place":{"excluded":["place:oslo"]}}}"""));
    Require(leftOut.SequenceEqual(new[] { rows.Waiting.Ordinal, rows.Blurred.Ordinal }), "Leaving a value out keeps the photo not checked yet.");
    var grouped = await TilesAsync(queries, Parse("""{"groupBy":"folder"}"""));
    Require(grouped.Contains(rows.Waiting.Ordinal) && !grouped.Contains(rows.Hidden.Ordinal) && !grouped.Contains(rows.Kept.Ordinal), "A grid grouped by a dimension draws the photo not checked yet, and no photo kept out of sight.");
    var inScope = await TilesAsync(queries, Parse("{\"scope\":{\"ordinals\":[" + rows.Waiting.Ordinal + "," + rows.Clear.Ordinal + "," + rows.Kept.Ordinal + "]}}"));
    Require(inScope.SequenceEqual(new[] { rows.Waiting.Ordinal, rows.Clear.Ordinal }), "A scope of chosen photos draws the photo not checked yet, not the one its check put out of sight.");

    // Under default sensitivity-off, both the photo not checked yet and the flagged photo draw as they are, and the Sensitive dimension is omitted.
    var dimsOff = JsonNode.Parse(queries.Dimensions(null, withEmpty: true).Json)!["dimensions"]!.AsArray().Select(d => d!["key"]!.GetValue<string>()).ToArray();
    Require(!dimsOff.Contains("sensitive", StringComparer.Ordinal), "With sensitivity off by default, the Sensitive filter dimension is omitted.");
    var tiles = (JsonArray)queries.Tiles(new[] { rows.Waiting.Ordinal, rows.Blurred.Ordinal }, "http://127.0.0.1:1", CancellationToken.None)["tiles"]!;
    Require(tiles.All(tile => !tile!["blurred"]!.GetValue<bool>() && !tile["veiled"]!.GetValue<bool>() && tile["assessed"] is null), "Under default sensitivity-off, neither the photo not checked yet nor the flagged photo is blurred.");
    Require(tiles[0]!.AsObject().Select(property => property.Key).SequenceEqual(tiles[1]!.AsObject().Select(property => property.Key)), "The two tiles hold the same fields: nothing tells them apart.");
    Require((await CountsAsync(queries, LibraryQueryRequest.Library))["itemCount"]!.GetValue<int>() == 3, "The count of the Library holds the photo not checked yet.");
    var index = await queries.QueryAsync(LibraryQueryRequest.Library, CancellationToken.None, columns: new HashSet<string>());
    Require(index.Header["waitingCount"] is null && index.Header["itemCount"]!.GetValue<int>() == 3, "The Library tells no photos that wait apart: they are in its count.");
  }

  private static async Task ACheckThatPutsAPhotoOutOfSightTakesItOutOfTheCountsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var rows = Seed(library);
    library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c', '2026-01-01T00:00:00.000Z'), ('sensitive.flagged', '\"hide\"', 'c', '2026-01-01T00:00:00.000Z');");
    library.Execute(InsertSensitivity("not_sensitive", 0), ("$id", rows.Waiting.Id));
    var feed = await StartAsync(library);
    var queries = new LibraryQueries(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null));
    var versionBefore = feed.View.Index.Version;

    // The check runs for this photo only and puts it out of sight; the change names the item and the sensitive dimension, as the stage does.
    library.Execute(InsertSensitivity("blurred", 1), ("$id", rows.Waiting.Id));
    feed.Publish(new LibraryChange(new[] { rows.Waiting.Id }, LibraryChangeCause.Sweep, new[] { AiDimensions.Sensitive }));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(feed.View.Index.Version > versionBefore, "The check moved the index.");
    var counts = await CountsOfEveryDimensionAsync(queries, LibraryQueryRequest.Library);
    Require(Count(counts, "place", "place:lagos") == 0 && Total(counts, "place") == 1, "A photo its check put out of sight leaves the counts at once, without a restart.");
    Require(!await SuggestsValueAsync(queries, "lagos"), "A photo its check put out of sight is not suggested.");

    // A check that finds nothing brings it back, now drawn as it is.
    library.Execute(InsertSensitivity("not_sensitive", 0), ("$id", rows.Waiting.Id));
    feed.Publish(new LibraryChange(new[] { rows.Waiting.Id }, LibraryChangeCause.Sweep, new[] { AiDimensions.Sensitive }));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    counts = await CountsOfEveryDimensionAsync(queries, LibraryQueryRequest.Library);
    Require(Count(counts, "place", "place:lagos") == 1 && Total(counts, "place") == 2, "A photo its check let show is counted again.");
    var tile = (JsonArray)queries.Tiles(new[] { rows.Waiting.Ordinal }, "http://127.0.0.1:1", CancellationToken.None)["tiles"]!;
    Require(!tile.Single()!["blurred"]!.GetValue<bool>(), "The tile of a photo checked later and found clear is drawn as it is.");
  }

  private static async Task SettingsThatShowFlaggedPhotosDrawItAsItIsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var rows = Seed(library);
    library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c', '2026-01-01T00:00:00.000Z'), ('sensitive.flagged', '\"show\"', 'c', '2026-01-01T00:00:00.000Z');");
    var feed = await StartAsync(library);
    var queries = new LibraryQueries(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null));
    var counts = await CountsOfEveryDimensionAsync(queries, LibraryQueryRequest.Library);
    Require(Count(counts, "place", "place:lagos") == 1, "While the library shows flagged photos the photo not checked yet is counted.");
    var tile = (JsonArray)queries.Tiles(new[] { rows.Waiting.Ordinal }, "http://127.0.0.1:1", CancellationToken.None)["tiles"]!;
    Require(!tile.Single()!["blurred"]!.GetValue<bool>(), "While the library shows flagged photos, the photo not checked yet is drawn as it is, as a flagged photo is.");
  }

  private static async Task SettingsThatBlurFlaggedPhotosBlurItAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var rows = Seed(library);
    library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c', '2026-01-01T00:00:00.000Z'), ('sensitive.flagged', '\"blur\"', 'c', '2026-01-01T00:00:00.000Z');");
    var feed = await StartAsync(library);
    var queries = new LibraryQueries(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null));
    var tiles = (JsonArray)queries.Tiles(new[] { rows.Waiting.Ordinal, rows.Blurred.Ordinal }, "http://127.0.0.1:1", CancellationToken.None)["tiles"]!;
    Require(tiles.All(tile => tile!["blurred"]!.GetValue<bool>() && !tile["veiled"]!.GetValue<bool>() && tile["assessed"] is null), "While the library blurs flagged photos, the photo not checked yet is blurred just like the flagged photo.");
  }

  private static async Task SettingsThatHideFlaggedPhotosLeaveItOutAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var rows = Seed(library);
    library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c', '2026-01-01T00:00:00.000Z'), ('sensitive.flagged', '\"hide\"', 'c', '2026-01-01T00:00:00.000Z');");
    var feed = await StartAsync(library);
    var queries = new LibraryQueries(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null));
    var whole = await TilesAsync(queries, LibraryQueryRequest.Library);
    Require(whole.SequenceEqual(new[] { rows.Clear.Ordinal }), $"While the library hides flagged photos it draws neither the flagged photo nor the one not checked yet, got {string.Join(",", whole)}.");
    var counts = await CountsOfEveryDimensionAsync(queries, LibraryQueryRequest.Library);
    Require(Count(counts, "place", "place:lagos") == 0 && Total(counts, "place") == 1, "And no count holds the photo not checked yet.");
    Require(!await SuggestsValueAsync(queries, "lagos"), "A value only the photo not checked yet holds is not suggested.");
    var found = await TilesAsync(queries, Parse("""{"selections":{"sensitive":{"selected":["sensitive:state:blurred"]}}}"""));
    Require(found.SequenceEqual(new[] { rows.Waiting.Ordinal, rows.Blurred.Ordinal }), $"The Sensitive filter brings it back with the flagged photo, got {string.Join(",", found)}.");
  }

  private sealed record Rows((string Id, int Ordinal) Clear, (string Id, int Ordinal) Blurred, (string Id, int Ordinal) Waiting, (string Id, int Ordinal) Hidden, (string Id, int Ordinal) Kept);

  /// <summary>
  /// A clear, a blurred and an unchecked photo, a left-out one and one its check put out of sight, each with its own value in
  /// every dimension.
  /// </summary>
  private static Rows Seed(LibraryViewTestLibrary library)
  {
    var clear = library.AddItem("clear", "Clear/a.jpg", "2020-01-01T10:00:00");
    var blurred = library.AddItem("blurred", "Blurred/b.jpg", "2021-02-02T10:00:00");
    var waiting = library.AddItem("waiting", "Waiting/c.jpg", "2022-03-03T10:00:00");
    var hidden = library.AddItem("hidden", "Hidden/d.jpg", "2019-04-04T10:00:00");
    var kept = library.AddItem("kept", "Kept/e.jpg", "2023-05-05T10:00:00");
    library.Execute(InsertSensitivity("not_sensitive", 0), ("$id", clear.Id));
    library.Execute(InsertSensitivity("blurred", 0), ("$id", blurred.Id));
    library.Execute(InsertSensitivity("not_sensitive", 0), ("$id", hidden.Id));
    library.Execute(InsertSensitivity("not_sensitive", 0), ("$id", kept.Id));
    AppleHiddenTests.Hide(library, kept.Id);
    library.Execute("INSERT INTO left_out_photos (minnex_item_id, reason, left_at) VALUES ($id, 'photo', '2026-01-01T00:00:00.000Z');", ("$id", hidden.Id));
    Values.Clear();
    Values[clear.Id] = new("color:blue", "Blue", "place:oslo", "Oslo", "person:ann", "Ann", "tag:cat", "Cat", "camera:x", "X");
    Values[blurred.Id] = new("color:green", "Green", "place:bergen", "Bergen", "person:bo", "Bo", "tag:dog", "Dog", "camera:y", "Y");
    Values[waiting.Id] = new("color:crimson", "Crimson", "place:lagos", "Lagos", "person:zed", "Zed", "tag:secret", "Secret", "camera:z", "Z");
    Values[hidden.Id] = new("color:pink", "Pink", "place:hiddenville", "Hiddenville", "person:hal", "Hal", "tag:hid", "Hid", "camera:h", "H");
    Values[kept.Id] = new("color:black", "Black", "place:keptville", "Keptville", "person:kim", "Kim", "tag:kept", "Kept", "camera:k", "K");
    return new Rows(clear, blurred, waiting, hidden, kept);
  }

  /// <summary>The fast path's reading of a photo, which its check reads first.</summary>
  private const string InsertReading = """
      INSERT OR IGNORE INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, sensitive_scores, source_revision_id, stage_version, read_at)
      VALUES ($id, 'model', 'vocabulary', 'policy', 'photo', 0.9, 0.1, '{}', 'revision', 1, '2026-01-01T00:00:00.000Z');
      """;

  private static string InsertSensitivity(string state, int outOfSight) => InsertReading + $"""
      INSERT OR REPLACE INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector,
          standard_state, standard_categories, standard_p, strict_state, strict_categories, strict_p, strictest_state, strictest_categories, strictest_p,
          state, out_of_sight, assessed_at)
      VALUES ($id, 1, NULL, 'p', 'no_faces', 'not_installed', '{state}', '[]', 0, '{state}', '[]', 0, '{state}', '[]', 0, '{state}', {outOfSight}, '2026-01-01T00:00:00.000Z');
      """;

  private static async Task<LibraryFeed> StartAsync(LibraryViewTestLibrary library) =>
      await library.StartFeedAsync(
          new IFacetSource[] { new ValuesFacetSource(), new LeftOutFacetSource(), new AppleHiddenFacetSource(), new AiFacetSource(Vocabularies(), new ReferenceStatisticsStore(), AiItemSignals.None, _ => null) },
          new ILibraryRowSource[] { new SensitivityRowSource() });

  private static ImageReadingVocabularies Vocabularies() =>
      new(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => TagVocabulary.FromLabels(Array.Empty<string>()));

  private static async Task<JsonObject> CountsOfEveryDimensionAsync(LibraryQueries queries, LibraryQueryRequest request)
  {
    var counted = await CountsAsync(queries, request with { Counts = ValueDimensions.Select(dimension => new FacetCountRequest(dimension, null, null)).ToArray() });
    return (JsonObject)counted["counts"]!;
  }

  private static Task<JsonObject> CountsAsync(LibraryQueries queries, LibraryQueryRequest request) =>
      queries.CountsAsync(request, CancellationToken.None);

  private static int Total(JsonObject counts, string dimension) => counts[dimension]!["total"]!.GetValue<int>();

  private static int Count(JsonObject counts, string dimension, string node) =>
      counts[dimension]!["nodes"]!.AsObject().TryGetPropertyValue(node, out var found) && found is not null ? found.GetValue<int>() : 0;

  private static async Task<bool> SuggestsValueAsync(LibraryQueries queries, string text)
  {
    var rows = (await queries.SuggestAsync(text, LibraryQueryRequest.Library, CancellationToken.None))["rows"]!.AsArray();
    if (rows.Any(row => row!["kind"]!.GetValue<string>() == "value"))
    {
      Console.WriteLine($"suggested for {text}: {rows.ToJsonString()}");
      return true;
    }

    return false;
  }

  private static async Task<int[]> TilesAsync(LibraryQueries queries, LibraryQueryRequest request)
  {
    var index = await queries.QueryAsync(request, CancellationToken.None, columns: new HashSet<string>());
    return LibraryGridIndex.Values(index.Columns.Single(column => column.Name == "members")).Select(value => (int)value).ToArray();
  }

  private static LibraryQueryRequest Parse(string json)
  {
    using var document = JsonDocument.Parse(json);
    return LibraryQueryRequest.Parse(document.RootElement);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed record PhotoValues(string Color, string ColorLabel, string Place, string PlaceLabel, string Person, string PersonLabel, string Tag, string TagLabel, string Camera, string CameraLabel);

  private static readonly Dictionary<string, PhotoValues> Values = new(StringComparer.Ordinal);

  /// <summary>One value of the colour, place, person, tag and camera dimensions per photo, as their sources give them.</summary>
  private sealed class ValuesFacetSource : IFacetSource
  {
    private static readonly string[] Keys = { "color", "place", "person", "tag", "camera" };

    public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = Keys
        .Select(key => new FacetDimensionDefinition(key, key, key, FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued))
        .ToArray();

    public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
    {
      foreach (var item in items)
      {
        var values = Values.GetValueOrDefault(item.MinnexItemId);
        foreach (var (key, id, label) in values is null
            ? Keys.Select(key => (key, string.Empty, string.Empty))
            : new[] { ("color", values.Color, values.ColorLabel), ("place", values.Place, values.PlaceLabel), ("person", values.Person, values.PersonLabel), ("tag", values.Tag, values.TagLabel), ("camera", values.Camera, values.CameraLabel) })
        {
          if (id.Length > 0)
          {
            batch.UpsertNode(key, new FacetNodeSpec(id, label));
          }

          batch.SetLeaves(item.Ordinal, key, id.Length > 0 ? new[] { id } : Array.Empty<string>());
        }
      }
    }
  }
}
