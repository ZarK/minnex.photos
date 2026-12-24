using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// What shows is decided by the user's settings, applied to the check's result, and by what the user hid, and every surface
/// shows what the Library shows. For every sensitivity level, every choice for flagged photos and both Apple-hidden choices, a
/// library of checked photos (clear, flagged at some levels, hidden by the user), photos whose check has not run, Apple-hidden
/// photos, photos of a hidden person and left-out photos is read through the Library, its counts and a chosen filter value,
/// a sort that holds every photo (and what sending them to a sort keeps), and a trip that holds every photo: each shows
/// exactly the photos the Library shows, which are the ones the settings and the user's choices let show. A photo whose
/// check has not run is treated as a flagged photo in all of it: its tile flags, the counts, the filter rows and the
/// Sensitive filter do not tell it from one.
/// </summary>
internal static class SettingsDecideWhatShowsTests
{
  private static readonly string[] Levels = { "standard", "strict", "strictest" };
  private static readonly string[] FlaggedChoices = { "hide", "blur", "show" };
  private static readonly string[] AppleChoices = { "hide", "show" };

  public static async Task RunAsync()
  {
    await WhenSensitivityIsOffOnlyUserHidingAppliesAsync();
    var checkedCombinations = 0;
    foreach (var level in Levels)
    {
      foreach (var flagged in FlaggedChoices)
      {
        foreach (var apple in AppleChoices)
        {
          await EverySurfaceShowsWhatTheLibraryShowsAsync(level, flagged, apple);
          checkedCombinations++;
        }
      }
    }

    Console.WriteLine($"Settings decide what shows: Sort, filters, counts and trips show what the Library shows in all {checkedCombinations} combinations of level, flagged photos and Apple-hidden photos (plus sensitivity-off default).");
  }

  private static async Task WhenSensitivityIsOffOnlyUserHidingAppliesAsync()
  {
    foreach (var apple in AppleChoices)
    {
      await using var library = new LibraryViewTestLibrary();
      var ids = new Dictionary<string, (string Id, int Ordinal)>(StringComparer.Ordinal);
      var day = 1;
      foreach (var photo in Photos)
      {
        ids[photo.Key] = library.AddItem(photo.Key, $"Photos/{photo.Key}.jpg", $"2024-07-{day++:D2}T10:00:00");
      }

      Seed(library, ids);
      library.Execute("INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ($key, $value, 'c', '2026-01-01T00:00:00.000Z');",
          ("$key", IntentSettings.AppleHidden), ("$value", JsonSerializer.Serialize(apple)));
      ApplySettings(library);

      var expected = Photos.Where(photo => !KeptOutByTheUser(photo, apple)).Select(photo => ids[photo.Key].Id).Order(StringComparer.Ordinal).ToArray();
      var feed = await library.StartFeedAsync(
          new IFacetSource[] { new AiFacetSource(Vocabularies(), new ReferenceStatisticsStore(), AiItemSignals.None, _ => null), new PersonFacetSource(), new LeftOutFacetSource(), new AppleHiddenFacetSource() },
          new ILibraryRowSource[] { new SensitivityRowSource() });
      var queries = new LibraryQueries(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null));
      var ordinals = ids.Values.ToDictionary(item => item.Ordinal, item => item.Id);

      var grid = (await MembersAsync(queries, LibraryQueryRequest.Library)).Select(ordinal => ordinals[ordinal]).Order(StringComparer.Ordinal).ToArray();
      Require(grid.SequenceEqual(expected), $"sensitivity off, Apple-hidden {apple}: only user hiding (hidden person, left-out folder, Apple-hidden) keeps photos out.");

      var gridTiles = queries.Tiles(ids.Values.Where(item => grid.Contains(item.Id)).Select(item => item.Ordinal).ToArray(), "http://localhost", CancellationToken.None)["tiles"]!.AsArray();
      Require(gridTiles.All(tile => !tile!["blurred"]!.GetValue<bool>() && !tile["veiled"]!.GetValue<bool>()),
          $"sensitivity off, Apple-hidden {apple}: no tile is blurred or veiled by sensitivity.");

      var dimensions = JsonNode.Parse(queries.Dimensions(null, withEmpty: true).Json)!["dimensions"]!.AsArray().Select(d => d!["key"]!.GetValue<string>()).ToArray();
      Require(!dimensions.Contains("sensitive", StringComparer.Ordinal),
          $"sensitivity off, Apple-hidden {apple}: Dimensions(withEmpty: true) omits the sensitive dimension.");

      using (var connection = library.Open())
      {
        var shown = ShownItems.Of(connection, ids.Values.Select(item => item.Id).ToArray()).Order(StringComparer.Ordinal).ToArray();
        Require(shown.SequenceEqual(expected), $"sensitivity off, Apple-hidden {apple}: ShownItems matches the Library.");
      }
    }
  }

  /// <summary>One photo of the library: how its check reads at each level (none: the check has not run) and what the user did with it.</summary>
  private sealed record Photo(string Key, string? Standard, string? Strict, string? Strictest, string? Override = null, bool Waiting = false, bool AppleHidden = false, bool HiddenPerson = false, bool LeftOut = false);

  private static readonly Photo[] Photos =
  {
    new("clear", "not_sensitive", "not_sensitive", "not_sensitive"),
    new("flagged-from-strict", "not_sensitive", "blurred", "blurred"),
    new("review-at-strictest", "not_sensitive", "not_sensitive", "needs_review"),
    new("flagged-always", "blurred", "blurred", "blurred"),
    new("sensitive-by-user", "not_sensitive", "not_sensitive", "not_sensitive", Override: "sensitive"),
    new("cleared-by-user", "blurred", "blurred", "blurred", Override: "not_sensitive"),
    new("no-check", null, null, null),
    new("check-waiting", null, null, null, Waiting: true),
    new("no-check-cleared-by-user", null, null, null, Override: "not_sensitive"),
    new("check-waiting-sensitive", null, null, null, Override: "sensitive", Waiting: true),
    new("apple-hidden", "not_sensitive", "not_sensitive", "not_sensitive", AppleHidden: true),
    new("apple-hidden-no-check", null, null, null, AppleHidden: true),
    new("hidden-person", "not_sensitive", "not_sensitive", "not_sensitive", HiddenPerson: true),
    new("hidden-person-no-check", null, null, null, HiddenPerson: true),
    new("left-out", "not_sensitive", "not_sensitive", "not_sensitive", LeftOut: true),
    new("left-out-no-check", null, null, null, LeftOut: true),
  };

  /// <summary>
  /// What the settings and the user's choices let show, worked out here on its own: the user's own hiding (a hidden person, a
  /// left-out folder, a photo the user hid) always keeps a photo out, the Apple-hidden choice keeps Apple-hidden photos out, and
  /// a flagged state at the level keeps a photo out only while flagged photos are hidden. A photo whose check has not run
  /// has the state of a flagged photo, unless the user chose one for it.
  /// </summary>
  private static bool LetShow(Photo photo, string level, string flagged, string apple) =>
      !KeptOutByTheUser(photo, apple) && !(flagged == "hide" && StateOf(photo, level) is "blurred" or "needs_review");

  /// <summary>The user's own hiding, and the Apple-hidden choice: what keeps a photo out whatever its check says.</summary>
  private static bool KeptOutByTheUser(Photo photo, string apple) =>
      photo.HiddenPerson || photo.LeftOut || (photo.AppleHidden && apple == "hide");

  /// <summary>The state of a photo at a level: the user's choice, else the check's, else a flagged photo's.</summary>
  private static string StateOf(Photo photo, string level) => photo.Override switch
  {
    "sensitive" => "blurred",
    { } chosen => chosen,
    _ => level switch { "standard" => photo.Standard, "strict" => photo.Strict, _ => photo.Strictest } ?? "blurred",
  };

  private static async Task EverySurfaceShowsWhatTheLibraryShowsAsync(string level, string flagged, string apple)
  {
    var combination = $"level {level}, flagged photos {flagged}, Apple-hidden photos {apple}";
    await using var library = new LibraryViewTestLibrary();
    var ids = new Dictionary<string, (string Id, int Ordinal)>(StringComparer.Ordinal);
    var day = 1;
    foreach (var photo in Photos)
    {
      ids[photo.Key] = library.AddItem(photo.Key, $"Photos/{photo.Key}.jpg", $"2024-07-{day++:D2}T10:00:00");
    }

    Seed(library, ids);
    WriteSettings(library, level, flagged, apple);
    ApplySettings(library);
    var expected = Photos.Where(photo => LetShow(photo, level, flagged, apple)).Select(photo => ids[photo.Key].Id).Order(StringComparer.Ordinal).ToArray();
    var all = ids.Values.Select(item => item.Id).ToArray();
    var keyOf = ids.ToDictionary(pair => pair.Value.Id, pair => pair.Key, StringComparer.Ordinal);
    string Named(IEnumerable<string> shown) => string.Join(", ", shown.Select(id => keyOf.GetValueOrDefault(id, id)).Order(StringComparer.Ordinal));

    var feed = await library.StartFeedAsync(
        new IFacetSource[] { new AiFacetSource(Vocabularies(), new ReferenceStatisticsStore(), AiItemSignals.None, _ => null), new PersonFacetSource(), new LeftOutFacetSource(), new AppleHiddenFacetSource() },
        new ILibraryRowSource[] { new SensitivityRowSource() });
    var queries = new LibraryQueries(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null));
    var ordinals = ids.Values.ToDictionary(item => item.Ordinal, item => item.Id);

    // The Library.
    var grid = (await MembersAsync(queries, LibraryQueryRequest.Library)).Select(ordinal => ordinals[ordinal]).Order(StringComparer.Ordinal).ToArray();
    Require(grid.SequenceEqual(expected), $"{combination}: the Library shows what the settings and the user's choices let show. Expected {Named(expected)}; the Library shows {Named(grid)}.");

    // Its counts and a chosen filter value.
    var counted = await queries.CountsAsync(LibraryQueryRequest.Library with { Counts = new[] { new FacetCountRequest("date", null, null) } }, CancellationToken.None);
    Require(counted["itemCount"]!.GetValue<int>() == grid.Length, $"{combination}: the Library's count is {counted["itemCount"]}, it shows {grid.Length}.");
    Require(counted["counts"]!["date"]!["total"]!.GetValue<int>() == grid.Length, $"{combination}: the Date filter counts {counted["counts"]!["date"]!["total"]}, the Library shows {grid.Length}.");
    var chosen = (await MembersAsync(queries, Parse("""{"selections":{"date":{"selected":["date:2024"]}}}"""))).Select(ordinal => ordinals[ordinal]).Order(StringComparer.Ordinal).ToArray();
    Require(chosen.SequenceEqual(grid), $"{combination}: choosing 2024 in the filters shows {Named(chosen)}; the Library shows {Named(grid)}.");
    var index = await queries.QueryAsync(LibraryQueryRequest.Library, CancellationToken.None, columns: new HashSet<string>());
    Require(index.Header["itemCount"]!.GetValue<int>() == grid.Length && index.Header["waitingCount"] is null, $"{combination}: the Library's header counts what it shows and tells nothing apart: {index.Header["itemCount"]}, waiting {index.Header["waitingCount"]}.");

    // The tiles: blurred as the setting says for a flagged photo, a photo without a check among them, and nothing tells the two apart.
    var byId = Photos.ToDictionary(photo => ids[photo.Key].Id, StringComparer.Ordinal);
    var gridTiles = queries.Tiles(ids.Values.Where(item => grid.Contains(item.Id)).Select(item => item.Ordinal).ToArray(), "http://localhost", CancellationToken.None)["tiles"]!.AsArray();
    Require(gridTiles.Count == grid.Length, $"{combination}: every photo the Library shows has a tile.");
    foreach (var tile in gridTiles)
    {
      var photo = byId[tile!["minnexItemId"]!.GetValue<string>()];
      var blurred = flagged != "show" && StateOf(photo, level) is "blurred" or "needs_review";
      Require(tile["blurred"]!.GetValue<bool>() == blurred && tile["veiled"]!.GetValue<bool>() == false, $"{combination}: the tile of {photo.Key} is {(blurred ? "blurred" : "drawn as it is")}.");
      Require(tile["assessed"] is null && tile.AsObject().All(property => !property.Key.Contains("ssess", StringComparison.Ordinal)), $"{combination}: the tile of {photo.Key} does not say whether its check has run.");
      Require((tile["flags"]!.GetValue<uint>() & (1u << 8)) == 0 && ((tile["flags"]!.GetValue<uint>() & (uint)TileFlags.Blurred) != 0) == blurred, $"{combination}: the flags of {photo.Key} hold the blurred flag of a flagged photo and no other.");
    }

    var flagColumn = LibraryGridIndex.Values((await queries.QueryAsync(LibraryQueryRequest.Library, CancellationToken.None, columns: new HashSet<string> { "members", "flags" })).Columns.Single(column => column.Name == "flags"));
    Require(flagColumn.All(flags => ((uint)flags & (1u << 8)) == 0), $"{combination}: the grid's flags hold no flag for a photo whose check has not run.");
    Require(flagColumn.Count(flags => ((TileFlags)(uint)flags & TileFlags.Blurred) != 0) == gridTiles.Count(tile => tile!["blurred"]!.GetValue<bool>()), $"{combination}: the grid's flags blur the photos the tiles blur.");

    // The Sensitive filter finds the photos without a check with the blurred ones, at every setting, and counts them so.
    var blurredState = Photos.Where(photo => !KeptOutByTheUser(photo, apple) && StateOf(photo, level) == "blurred").Select(photo => ids[photo.Key].Id).Order(StringComparer.Ordinal).ToArray();
    var found = (await MembersAsync(queries, Parse("""{"selections":{"sensitive":{"selected":["sensitive:state:blurred"]}}}"""))).Select(ordinal => ordinals[ordinal]).Order(StringComparer.Ordinal).ToArray();
    Require(found.SequenceEqual(blurredState), $"{combination}: the Sensitive filter's Blurred row finds {Named(found)}; the blurred photos and those without a check are {Named(blurredState)}.");
    var foundTiles = queries.Tiles(ids.Values.Where(item => found.Contains(item.Id)).Select(item => item.Ordinal).ToArray(), "http://localhost", CancellationToken.None)["tiles"]!.AsArray();
    Require(foundTiles.All(tile => tile!["blurred"]!.GetValue<bool>() == (flagged != "show")), $"{combination}: the photos the Blurred row finds are blurred unless flagged photos show.");
    var stateCounts = (await queries.CountsAsync(LibraryQueryRequest.Library with { Counts = new[] { new FacetCountRequest("sensitive", new[] { "sensitive:state" }, null) } }, CancellationToken.None))["counts"]!["sensitive"]!.ToJsonString();
    // The Sensitive filter counts its own rows as it finds them: the row is how flagged photos are brought back.
    Require(CountOf(stateCounts, "sensitive:state:blurred") == blurredState.Length, $"{combination}: the Blurred row counts {CountOf(stateCounts, "sensitive:state:blurred")}; it finds {blurredState.Length} photos, those without a check among them. {stateCounts}");
    Require(!stateCounts.Contains("check", StringComparison.OrdinalIgnoreCase) && !stateCounts.Contains("assess", StringComparison.OrdinalIgnoreCase), $"{combination}: no filter row is for photos whose check has not run. {stateCounts}");

    // ShownItems agrees with what the Library shows.
    using (var connection = library.Open())
    {
      var sent = ShownItems.Of(connection, all).Order(StringComparer.Ordinal).ToArray();
      Require(sent.SequenceEqual(grid), $"{combination}: ShownItems returns {Named(sent)}; the Library shows {Named(grid)}.");
    }

    // A trip that holds every photo.
    library.Execute("""
        INSERT INTO item_days (minnex_item_id, date, rough, located, video) SELECT value, '2024-07-01', 0, 1, 0 FROM json_each($ids);
        INSERT INTO trip_items (minnex_item_id, trip_id) SELECT value, 'trip_all' FROM json_each($ids);
        INSERT INTO trips (id, title, first_day, last_day, days, photo_days, home_latitude, home_longitude, home_from_record, path, path_m, farthest_m,
                           farthest_latitude, farthest_longitude, countries, places, people, temperature_min, temperature_max, workout_ids, event_id, item_count, updated_at)
        VALUES ('trip_all', 'Trip', '2024-07-01', '2024-07-14', 14, 1, 59.9, 10.7, 1, x'', 0, 0, 41.9, 12.5, '[]', '[]', '[]', NULL, NULL, '[]', NULL, $count, '2026-01-01');
        """, ("$ids", JsonSerializer.Serialize(all)), ("$count", all.Length));
    var trip = new Minnex.Photos.Sidecar.Stories.StoryQueries(library.DatabasePath).Trip("trip_all", includeItems: true);
    Require(trip is not null, $"{combination}: the trip shows.");
    var onTrip = trip!["minnexItemIds"]!.AsArray().Select(id => id!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
    Require(trip["itemCount"]!.GetValue<int>() == grid.Length && onTrip.SequenceEqual(grid), $"{combination}: the trip counts {trip["itemCount"]} and holds {Named(onTrip)}; the Library shows {Named(grid)}.");
  }

  /// <summary>The checks as the assessment writes them, the user's overrides, and what the user hid.</summary>
  private static void Seed(LibraryViewTestLibrary library, IReadOnlyDictionary<string, (string Id, int Ordinal)> ids)
  {
    library.Execute("INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES ('person_hidden', 'Hidden', 1, 'active', 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');");
    foreach (var photo in Photos)
    {
      var id = ids[photo.Key].Id;
      if (photo.Standard is not null)
      {
        library.Execute("""
            INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector,
                standard_state, standard_categories, standard_p, strict_state, strict_categories, strict_p, strictest_state, strictest_categories, strictest_p,
                override_state, state, out_of_sight, assessed_at)
            VALUES ($id, 1, NULL, 'p', 'no_faces', 'not_installed', $standard, '[]', 0, $strict, '[]', 0, $strictest, '[]', 0, $override, $standard, 0, '2026-01-01T00:00:00.000Z');
            """, ("$id", id), ("$standard", photo.Standard), ("$strict", photo.Strict), ("$strictest", photo.Strictest), ("$override", photo.Override));
      }
      if (photo.Override is not null)
      {
        // The user's own choice for the photo, stored as user intent, which the check's row copies.
        library.Execute("INSERT INTO sensitive_content_overrides (minnex_item_id, override_state, created_at, updated_at) VALUES ($id, $override, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');", ("$id", id), ("$override", photo.Override));
      }

      if (photo.Standard is not null || photo.Waiting)
      {
        // The fast path's reading, which a check reads first and which a photo waiting for the detector already has.
        library.Execute("""
            INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, sensitive_scores, source_revision_id, stage_version, read_at)
            VALUES ($id, 'model', 'vocabulary', 'policy', 'photo', 0.9, 0.1, '{}', 'revision', 1, '2026-01-01T00:00:00.000Z');
            """, ("$id", id));
      }

      if (photo.Waiting)
      {
        library.Execute("""
            INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, out_of_sight, assessed_at)
            VALUES ($id, 0, 'waiting_for_detector', 'p', 'no_faces', 'pending', 0, '2026-01-01T00:00:00.000Z');
            """, ("$id", id));
      }

      if (photo.AppleHidden)
      {
        AppleHiddenTests.Hide(library, id);
      }

      if (photo.HiddenPerson)
      {
        library.Execute("INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, 'person_hidden', 1);", ("$id", id));
      }

      if (photo.LeftOut)
      {
        library.Execute("INSERT INTO left_out_photos (minnex_item_id, reason, left_at) VALUES ($id, 'photo', '2026-01-01T00:00:00.000Z');", ("$id", id));
      }
    }
  }

  private static void WriteSettings(LibraryViewTestLibrary library, string level, string flagged, string apple)
  {
    library.Execute("INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ($key, 'true', 'c', '2026-01-01T00:00:00.000Z');", ("$key", IntentSettings.SensitiveEnabled));
    foreach (var (key, value) in new[] { (IntentSettings.SensitiveLevel, level), (IntentSettings.SensitiveFlagged, flagged), (IntentSettings.AppleHidden, apple) })
    {
      library.Execute("INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ($key, $value, 'c', '2026-01-01T00:00:00.000Z');", ("$key", key), ("$value", JsonSerializer.Serialize(value)));
    }
  }

  /// <summary>Brings every state and veil to the settings, as a change of the settings does.</summary>
  private static void ApplySettings(LibraryViewTestLibrary library)
  {
    var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    var derivation = new SensitivityDerivation(Vocabularies(), () => false, AiItemSignals.None, new PickScoreDerivation(new ReferenceStatisticsStore(), AiItemSignals.None, () => now), () => now);
    using var connection = library.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    derivation.ApplySettings(command);
    transaction.Commit();
  }

  private static ImageReadingVocabularies Vocabularies() =>
      new(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => TagVocabulary.FromLabels(Array.Empty<string>()));

  private static async Task<int[]> MembersAsync(LibraryQueries queries, LibraryQueryRequest request)
  {
    var index = await queries.QueryAsync(request, CancellationToken.None, columns: new HashSet<string>());
    return LibraryGridIndex.Values(index.Columns.Single(column => column.Name == "members")).Select(value => (int)value).ToArray();
  }

  /// <summary>The count of a filter row in a counts answer, 0 when the row is not listed.</summary>
  private static int CountOf(string counts, string nodeId)
  {
    using var document = JsonDocument.Parse(counts);
    return document.RootElement.GetProperty("nodes").TryGetProperty(nodeId, out var count) ? count.GetInt32() : 0;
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
}
