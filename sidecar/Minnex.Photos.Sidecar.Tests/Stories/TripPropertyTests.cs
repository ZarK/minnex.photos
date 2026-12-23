using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// Random sequences of the owner's changes on a test library, each followed by the pass the engine runs for it: the
/// photos it seeds, or, for a change of homes, none. Photos also leave the library, as an undone import or copies
/// merged into one take them out. After every change the trips, their members and what the trips were found with are
/// exactly those a pass over the whole library finds from the same library: no row differs.
/// </summary>
internal static class TripPropertyTests
{
  private static readonly GeoPoint Home = new(59.915, 10.755);

  /// <summary>Towns photos are taken in: at home (Oslo, and Drammen within 50 km), and away, near and far.</summary>
  private static readonly (string Id, string Town, string Country, string Code, GeoPoint At)[] Towns =
  {
    ("place:oslo", "Oslo", "Norway", "NO", Home),
    ("place:drammen", "Drammen", "Norway", "NO", new(59.744, 10.204)),
    ("place:bergen", "Bergen", "Norway", "NO", new(60.392, 5.322)),
    ("place:trondheim", "Trondheim", "Norway", "NO", new(63.430, 10.395)),
    ("place:goteborg", "Göteborg", "Sweden", "SE", new(57.708, 11.974)),
    ("place:rome", "Rome", "Italy", "IT", new(41.902, 12.496)),
    ("place:paris", "Paris", "France", "FR", new(48.857, 2.352)),
  };

  private static readonly DateOnly First = new(2023, 1, 1);
  private const int Days = 540;

  private enum Homes
  {
    /// <summary>One home record of the user's own, open on both sides.</summary>
    Always,

    /// <summary>Home records with months between them that none covers: the home found from the photos stands in.</summary>
    WithGaps,

    /// <summary>No user and no home record: the home is found from the photos.</summary>
    None,
  }

  public static void Run()
  {
    foreach (var (seed, homes) in new[] { (11, Homes.Always), (12, Homes.WithGaps), (13, Homes.None), (14, Homes.WithGaps), (15, Homes.Always), (16, Homes.None) })
    {
      IncrementalTripsAreThoseOfAWholePass(seed, homes, steps: 40);
    }
  }

  private static void IncrementalTripsAreThoseOfAWholePass(int seed, Homes homes, int steps)
  {
    var random = new Random(seed);
    using var library = new StoryTestLibrary();
    using var whole = new StoryTestLibrary();
    var facts = new LibraryStoryFacts();
    Build(library, random, homes);
    var everyTrip = JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = true, engine = true } });
    var forLibrary = JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = true, changeSetIds = new[] { "change_homes" } }, work = new { workId = "work_homes", wholeLibrary = true, marker = true } });
    var forItems = JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = false } });
    library.RunOnItems(new FindTripsStageExecutor(facts, newId: Ids("start")), library.AllItems().Take(1), everyTrip);
    Check(library.Scalar<long>("SELECT COUNT(*) FROM trips;") >= 8, $"The library has trips to change (seed {seed}).");

    var windowed = 0;
    var passes = 0;
    var done = new List<string>();
    for (var step = 0; step < steps; step++)
    {
      var change = Change(library, random, step);
      done.Add(change.Name);
      library.CopyTo(whole);

      // The incremental passes, as the jobs of the change run them: its photos, then, for a change of homes, the library.
      if (change.Seeds.Count > 0)
      {
        var finder = new FindTripsStageExecutor(facts, newId: Ids($"s{step}"));
        library.RunOnItems(finder, change.Seeds.Take(FindTripsStageExecutor.ItemsPerPass), forItems);
        windowed += finder.LastPassReadTheWholeLibrary ? 0 : 1;
        passes++;
      }

      if (change.Library)
      {
        var finder = new FindTripsStageExecutor(facts, newId: Ids($"s{step}"));
        library.RunOnItems(finder, library.AllItems().Take(1), forLibrary);
        windowed += finder.LastPassReadTheWholeLibrary ? 0 : 1;
        passes++;
      }

      if (change.EveryTrip)
      {
        library.RunOnItems(new FindTripsStageExecutor(facts, newId: Ids($"s{step}")), library.AllItems().Take(1), everyTrip);
      }

      whole.RunOnItems(new FindTripsStageExecutor(facts, newId: Ids($"s{step}")), whole.AllItems().Take(1), everyTrip);
      var incremental = Snapshot(library);
      var expected = Snapshot(whole);
      var differ = incremental.Except(expected).Select(line => "incremental " + line).Concat(expected.Except(incremental).Select(line => "whole " + line)).Take(8).ToArray();
      Check(differ.Length == 0, $"Seed {seed}, {homes}, step {step} ({string.Join(", ", done)}): the trips found where the change reaches are those of a pass over the whole library; differs: {string.Join(" / ", differ)}");

      // A pass over the whole library finds the trips it found: every trip keeps its id and its items.
      whole.RunOnItems(new FindTripsStageExecutor(facts, newId: Ids($"again{step}")), whole.AllItems().Take(1), everyTrip);
      var again = Snapshot(whole);
      Check(again.SequenceEqual(expected), $"Seed {seed}, {homes}, step {step}: a second pass over the whole library changes nothing; differs: {string.Join(" / ", again.Except(expected).Take(4))}");
    }

    Check(windowed * 2 >= passes, $"Seed {seed}: most passes read only windows of days ({windowed} of {passes}).");
  }

  private static Func<string> Ids(string prefix)
  {
    var next = 0;
    return () => string.Create(CultureInfo.InvariantCulture, $"trip_{prefix}_{++next:D3}");
  }

  /// <summary>Every row of the trips, their members, the points they were found from and what they were found with, but the time each was written.</summary>
  private static string[] Snapshot(StoryTestLibrary library) => library.Column("""
      SELECT 'trip ' || id || '|' || title || '|' || first_day || '|' || last_day || '|' || days || '|' || photo_days || '|' || home_latitude || '|' || home_longitude
             || '|' || home_from_record || '|' || hex(path) || '|' || path_m || '|' || farthest_m || '|' || farthest_latitude || '|' || farthest_longitude
             || '|' || countries || '|' || places || '|' || people || '|' || COALESCE(temperature_min, '-') || '|' || COALESCE(temperature_max, '-')
             || '|' || workout_ids || '|' || COALESCE(event_id, '-') || '|' || item_count
      FROM trips
      UNION ALL SELECT 'member ' || minnex_item_id || '>' || trip_id FROM trip_items
      UNION ALL SELECT 'point ' || minnex_item_id || '|' || cell_latitude || '|' || cell_longitude || '|' || day || '|' || latitude || '|' || longitude || '|' || COALESCE(ticks, '-') FROM trip_points
      UNION ALL SELECT 'state ' || COALESCE(me_person_id, '-') || '|' || COALESCE(home_country, '-') || '|' || homes || '|' || COALESCE(fallback_latitude, '-') || '|' || COALESCE(fallback_longitude, '-') FROM trip_sweep_state
      UNION ALL SELECT 'gone ' || minnex_item_id || '|' || COALESCE(trip_id, '-') FROM trip_gone_items
      ORDER BY 1;
      """).ToArray();

  /// <summary>
  /// A change and the passes the engine runs for it: over its photos, over the library for a change of homes, and every
  /// trip again for an undone import that left no photo on the days of those it took out.
  /// </summary>
  private sealed record Applied(string Name, IReadOnlyList<string> Seeds, bool Library, bool EveryTrip = false);

  /// <summary>
  /// Photos at home most days, trips of one to six days to towns near and far, some back to back; photos with a date
  /// only, with a stand-in time, without a place or without a time; photos placed by a workout's route; people in
  /// photos; temperatures; and the homes of the variant. Most photos of a month came in one import, the others in
  /// imports spread over the whole time.
  /// </summary>
  private static void Build(StoryTestLibrary library, Random random, Homes homes)
  {
    library.SetSetting(IntentSettings.HomeCountry, "NO");
    foreach (var place in Towns)
    {
      library.Execute(
          "INSERT INTO places (id, level, kind, label, name, town, country, country_code, latitude, longitude, updated_at) VALUES ($id, 'town', 'named', $town, $town, $town, $country, $code, $lat, $lon, '2026-01-01');",
          ("$id", place.Id), ("$town", place.Town), ("$country", place.Country), ("$code", place.Code), ("$lat", place.At.Latitude), ("$lon", place.At.Longitude));
    }

    library.AddPerson("person_me", "Me");
    for (var person = 1; person <= 6; person++)
    {
      library.AddPerson($"person_{person}", $"Person {person}");
    }

    switch (homes)
    {
      case Homes.Always:
        library.SetMe("person_me");
        library.AddHome("person_me", Home.Latitude, Home.Longitude);
        break;
      case Homes.WithGaps:
        library.SetMe("person_me");
        library.AddHome("person_me", Home.Latitude, Home.Longitude, "2023-03", "2023-10");
        library.AddHome("person_me", Home.Latitude + 0.01, Home.Longitude, "2024-01");
        break;
      case Homes.None:
        break;
    }

    var awayUntil = -1;
    var town = Towns[2];
    for (var day = 0; day < Days; day++)
    {
      var date = First.AddDays(day);
      if (day > awayUntil && random.NextDouble() < 0.05)
      {
        awayUntil = day + random.Next(0, 6);
        town = Towns[random.Next(2, Towns.Length)];
      }

      var away = day <= awayUntil;
      var count = away ? random.Next(2, 6) : random.Next(0, 3);
      for (var photo = 0; photo < count; photo++)
      {
        var at = away ? town.At : random.NextDouble() < 0.1 ? Towns[1].At : Home;
        var import = random.NextDouble() < 0.7 ? $"job_import_month_{day / 30:D2}" : $"job_import_spread_{random.Next(4)}";
        AddPhoto(library, random, date, at, import);
      }

      if (random.NextDouble() < 0.08)
      {
        // A date only, a stand-in time, no place, or no time at all.
        var kind = random.Next(4);
        var position = random.NextDouble() < 0.5 ? (away ? town.At : Home) : (GeoPoint?)null;
        var id = kind switch
        {
          0 => library.AddItem(StoryTimes.Day(date), precision: "date", lat: position?.Latitude, lon: position?.Longitude),
          1 => library.AddItem($"{StoryTimes.Day(date)}T16:00:00", lat: position?.Latitude, lon: position?.Longitude),
          2 => library.AddItem($"{StoryTimes.Day(date)}T{random.Next(8, 22):00}:{random.Next(60):00}:00"),
          _ => library.AddItem(null, lat: position?.Latitude, lon: position?.Longitude),
        };
        if (position is { } placed)
        {
          NamePlace(library, id, placed);
        }
      }
    }

    // Workouts on a few trip days: their routes place the photos taken during them that have no GPS.
    var tripDays = library.Column("SELECT DISTINCT substr(captured_at, 1, 10) FROM minnex_items WHERE latitude < 59 OR latitude > 60.2 OR longitude < 9 ORDER BY 1;");
    foreach (var day in tripDays.Where((_, index) => index % 9 == 4))
    {
      AddWorkout(library, random, DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    var located = library.Column("SELECT id FROM minnex_items WHERE latitude IS NOT NULL ORDER BY ordinal;");
    foreach (var id in located.Where(_ => random.NextDouble() < 0.25))
    {
      library.Execute("INSERT OR IGNORE INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, $person, 1);", ("$id", id), ("$person", $"person_{random.Next(1, 7)}"));
      if (random.NextDouble() < 0.2)
      {
        library.Execute("INSERT OR IGNORE INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, 'person_me', 1);", ("$id", id));
      }
    }

    foreach (var id in located.Where(_ => random.NextDouble() < 0.4))
    {
      library.Execute(
          "INSERT INTO item_weather (minnex_item_id, state, temperature, sky, stage_version, updated_at) VALUES ($id, 'hour', $temperature, 'clear', 1, '2026-01-01');",
          ("$id", id), ("$temperature", Math.Round((random.NextDouble() * 30) - 5, 1)));
    }
  }

  private static string AddPhoto(StoryTestLibrary library, Random random, DateOnly date, GeoPoint near, string importJobId)
  {
    var at = new GeoPoint(near.Latitude + ((random.NextDouble() - 0.5) / 50), near.Longitude + ((random.NextDouble() - 0.5) / 50));
    var id = library.AddItem($"{StoryTimes.Day(date)}T{random.Next(7, 23):00}:{random.Next(60):00}:{random.Next(1, 60):00}", lat: at.Latitude, lon: at.Longitude, importJobId: importJobId);
    NamePlace(library, id, at);
    return id;
  }

  /// <summary>The place of a photo as naming places leaves it: the town it was taken in.</summary>
  private static void NamePlace(StoryTestLibrary library, string minnexItemId, GeoPoint at)
  {
    var nearest = Towns.OrderBy(candidate => Minnex.Photos.Sidecar.Stories.GeoMath.Metres(candidate.At, at)).First();
    library.Execute(
        """
        INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, inputs, stage_version, derived_by, derived_at)
        VALUES ($id, $lat, $lon, 'gps', 1, 0, $place, 'test', 1, 'name_places', '2026-01-01')
        ON CONFLICT (minnex_item_id) DO UPDATE SET latitude = excluded.latitude, longitude = excluded.longitude, place_id = excluded.place_id;
        """,
        ("$id", minnexItemId), ("$lat", at.Latitude), ("$lon", at.Longitude), ("$place", nearest.Id));
  }

  /// <summary>A workout from 10:00 to 13:00 on a day, linked to the photos of those hours; it places those without GPS on its route. Returns the photos it links.</summary>
  private static IReadOnlyList<string> AddWorkout(StoryTestLibrary library, Random random, DateOnly day)
  {
    var id = $"activity_{StoryTimes.Day(day)}_{random.Next(1000):D3}";
    library.Execute(
        """
        INSERT OR IGNORE INTO activities (id, sport, name, app_label, start_utc, end_utc, utc_offset_minutes, local_date, duration_s, point_count, has_route, source_count, richest_source_key, updated_at)
        VALUES ($id, 'hiking', 'Hike', 'app', $start, $end, 0, $day, 10800, 0, 1, 1, $id, '2026-01-01');
        """,
        ("$id", id), ("$start", $"{StoryTimes.Day(day)}T10:00:00Z"), ("$end", $"{StoryTimes.Day(day)}T13:00:00Z"), ("$day", StoryTimes.Day(day)));
    var photos = library.Column(
        "SELECT id FROM minnex_items WHERE captured_at >= $from AND captured_at < $to AND state = 'active' ORDER BY ordinal;",
        ("$from", $"{StoryTimes.Day(day)}T10:00:00"), ("$to", $"{StoryTimes.Day(day)}T13:00:00"));
    var route = library.Column("SELECT latitude || ' ' || longitude FROM minnex_items WHERE id IN (SELECT value FROM json_each($ids)) AND latitude IS NOT NULL LIMIT 1;", ("$ids", JsonSerializer.Serialize(photos)))
        .Select(text => text.Split(' ')).Select(parts => new GeoPoint(double.Parse(parts[0], CultureInfo.InvariantCulture), double.Parse(parts[1], CultureInfo.InvariantCulture)))
        .FirstOrDefault(Towns[random.Next(2, Towns.Length)].At);
    foreach (var photo in photos)
    {
      library.Execute(
          """
          INSERT INTO activity_links (minnex_item_id, activity_id, seconds_from_start, route_latitude, route_longitude, edge, clock_shift_minutes, left_out, places_item, updated_at)
          VALUES ($id, $activity, 60, $lat, $lon, 0, 0, 0, CASE WHEN (SELECT latitude FROM minnex_items WHERE id = $id) IS NULL THEN 1 ELSE 0 END, '2026-01-01')
          ON CONFLICT (minnex_item_id) DO UPDATE SET activity_id = excluded.activity_id, route_latitude = excluded.route_latitude, route_longitude = excluded.route_longitude, places_item = excluded.places_item;
          """,
          ("$id", photo), ("$activity", id), ("$lat", route.Latitude + ((random.NextDouble() - 0.5) / 100)), ("$lon", route.Longitude + ((random.NextDouble() - 0.5) / 100)));
    }

    return photos;
  }

  /// <summary>One random change of the owner's, made as its command and the stages before the trips leave the library.</summary>
  private static Applied Change(StoryTestLibrary library, Random random, int step)
  {
    var photos = library.Column("SELECT id FROM minnex_items WHERE state = 'active' ORDER BY ordinal;");

    // Half the photos changed are taken around a trip, where a change can grow, split, join or end it.
    var nearTrips = library.Column("""
        SELECT m.id FROM minnex_items AS m JOIN trips AS t
          ON substr(m.captured_at, 1, 10) >= date(t.first_day, '-8 days') AND substr(m.captured_at, 1, 10) <= date(t.last_day, '+8 days')
        WHERE m.state = 'active' ORDER BY m.ordinal;
        """);
    string Photo() => nearTrips.Count > 0 && random.NextDouble() < 0.5 ? nearTrips[random.Next(nearTrips.Count)] : photos[random.Next(photos.Count)];
    DateOnly Day() => First.AddDays(random.Next(Days));
    switch (random.Next(14))
    {
      case 0:
      case 1:
      {
        // Faces named: the photos' people.
        var named = Enumerable.Range(0, random.Next(1, 7)).Select(_ => Photo()).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var id in named)
        {
          library.Execute("DELETE FROM item_people WHERE minnex_item_id = $id;", ("$id", id));
          library.Execute("INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, $person, 1);", ("$id", id), ("$person", $"person_{random.Next(1, 7)}"));
        }

        return new Applied("faces named", named, false);
      }

      case 2:
      {
        // Two people merged: the photos of both, and the members of the trips that list them.
        var people = library.Column("SELECT id FROM persons WHERE id <> 'person_me' AND merged_into_person_id IS NULL ORDER BY id;");
        if (people.Count < 2)
        {
          return new Applied("nothing", [], false);
        }

        var kept = people[random.Next(people.Count)];
        var gone = people.Where(person => person != kept).ElementAt(random.Next(people.Count - 1));
        library.Execute("UPDATE persons SET merged_into_person_id = $kept WHERE id = $gone;", ("$kept", kept), ("$gone", gone));
        library.Execute("INSERT OR IGNORE INTO item_people (minnex_item_id, person_id, faced) SELECT minnex_item_id, $kept, faced FROM item_people WHERE person_id = $gone;", ("$kept", kept), ("$gone", gone));
        library.Execute("DELETE FROM item_people WHERE person_id = $gone;", ("$gone", gone));
        return new Applied("people merged", PeoplePhotos(library, kept, gone), false);
      }

      case 3:
      {
        // A person hidden or shown again.
        var person = $"person_{random.Next(1, 7)}";
        library.Execute("UPDATE persons SET hidden = CASE WHEN COALESCE(hidden, 0) = 1 THEN 0 ELSE 1 END WHERE id = $id;", ("$id", person));
        return new Applied("person hidden", PeoplePhotos(library, person), false);
      }

      case 4:
      {
        // A home of the user's own added, moved or taken out; the first makes the user known.
        var homes = library.Column("SELECT DISTINCT home_id FROM home_stays WHERE person_id = 'person_me' AND state = 'active' ORDER BY home_id;");
        var at = random.Next(3) switch
        {
          0 => Home,
          1 => new GeoPoint(Home.Latitude + 0.3, Home.Longitude),
          _ => new GeoPoint(Home.Latitude + 1.2, Home.Longitude),
        };
        var start = First.AddMonths(random.Next(-2, 20));
        var from = random.NextDouble() < 0.3 ? null : start.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var to = random.NextDouble() < 0.4 ? null : start.AddMonths(random.Next(1, 9)).ToString("yyyy-MM", CultureInfo.InvariantCulture);
        if (library.Scalar<string?>("SELECT value FROM library_settings WHERE key = $key;", ("$key", IntentSettings.Me)) is null)
        {
          library.SetMe("person_me");
        }

        if (homes.Count == 0 || random.NextDouble() < 0.4)
        {
          library.AddHome("person_me", at.Latitude, at.Longitude, from, to);
        }
        else if (random.NextDouble() < 0.7)
        {
          var chosen = homes[random.Next(homes.Count)];
          library.Execute("UPDATE homes SET latitude = $lat, longitude = $lon WHERE id = $id; UPDATE home_stays SET from_month = $from, to_month = $to WHERE home_id = $id AND person_id = 'person_me';", ("$id", chosen), ("$lat", at.Latitude), ("$lon", at.Longitude), ("$from", from), ("$to", to));
        }
        else
        {
          var chosen = homes[random.Next(homes.Count)];
          library.Execute("UPDATE homes SET state = 'removed' WHERE id = $id; UPDATE home_stays SET state = 'removed' WHERE home_id = $id;", ("$id", chosen));
        }

        return new Applied("home changed", [], true);
      }

      case 5:
      {
        // A photo dated by hand, to a moment or to a day.
        var id = Photo();
        var day = Day();
        if (random.NextDouble() < 0.7)
        {
          library.Execute(
              "INSERT INTO item_capture_time_intent (minnex_item_id, kind, local_datetime, how, change_id) VALUES ($id, 'datetime', $at, 'by_hand', 'change_test') ON CONFLICT (minnex_item_id) DO UPDATE SET kind = excluded.kind, local_datetime = excluded.local_datetime, date = NULL;",
              ("$id", id), ("$at", $"{StoryTimes.Day(day)}T{random.Next(24):00}:{random.Next(60):00}:{random.Next(1, 60):00}"));
        }
        else
        {
          library.Execute(
              "INSERT INTO item_capture_time_intent (minnex_item_id, kind, date, how, change_id) VALUES ($id, 'date', $day, 'by_hand', 'change_test') ON CONFLICT (minnex_item_id) DO UPDATE SET kind = excluded.kind, date = excluded.date, local_datetime = NULL;",
              ("$id", id), ("$day", StoryTimes.Day(day)));
        }

        return new Applied("photo dated", [id], false);
      }

      case 6:
      {
        // A photo placed by hand, and named where it was placed.
        var id = Photo();
        var town = Towns[random.Next(Towns.Length)];
        var at = new GeoPoint(town.At.Latitude + ((random.NextDouble() - 0.5) / 50), town.At.Longitude + ((random.NextDouble() - 0.5) / 50));
        library.Execute(
            "INSERT INTO item_place_intent (minnex_item_id, latitude, longitude, how, change_id) VALUES ($id, $lat, $lon, 'by_hand', 'change_test') ON CONFLICT (minnex_item_id) DO UPDATE SET latitude = excluded.latitude, longitude = excluded.longitude;",
            ("$id", id), ("$lat", at.Latitude), ("$lon", at.Longitude));
        NamePlace(library, id, at);
        return new Applied("photo placed", [id], false);
      }

      case 7:
      {
        // A workout imported: the photos it links, and the members of the trips on its days.
        var day = Day();
        var linked = AddWorkout(library, random, day);
        var members = library.Column(
            "SELECT i.minnex_item_id FROM trips AS t JOIN trip_items AS i ON i.trip_id = t.id WHERE t.first_day <= $to AND t.last_day >= $from;",
            ("$from", StoryTimes.Day(day.AddDays(-1))), ("$to", StoryTimes.Day(day.AddDays(1))));
        return new Applied("workout added", linked.Concat(members).Distinct(StringComparer.Ordinal).ToArray(), false);
      }

      case 8:
      {
        // A photo taken out of the library.
        var id = Photo();
        library.Execute("UPDATE minnex_items SET state = 'deleted' WHERE id = $id;", ("$id", id));
        return new Applied("photo taken out", [id], false);
      }

      case 9:
      {
        // Photos imported on a day, at home or away.
        var day = Day();
        var town = Towns[random.Next(Towns.Length)];
        var added = Enumerable.Range(0, random.Next(1, 5)).Select(_ => AddPhoto(library, random, day, town.At, $"job_import_step_{step:D2}")).ToArray();
        return new Applied("photos imported", added, false);
      }

      case 10:
      {
        // An import undone: its photos leave the library, and what follows runs over the photos left on their days, or
        // makes every trip again when none is left there. The days are those the day summaries count the photos on.
        var imports = library.Column("""
            SELECT DISTINCT d.job_id FROM discovered_files AS d JOIN file_copies AS c ON c.id = d.file_copy_id
            JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active' WHERE d.outcome = 'new' ORDER BY 1;
            """);
        if (imports.Count == 0)
        {
          return new Applied("nothing", [], false);
        }

        library.Execute("""
            DELETE FROM item_days;
            INSERT INTO item_days (minnex_item_id, date, rough, located, video)
            SELECT id, substr(captured_at, 1, 10), 0, latitude IS NOT NULL, 0 FROM minnex_items WHERE state = 'active' AND captured_at IS NOT NULL;
            """);
        var undone = ImportUndo.Undo(library.Path, imports[random.Next(imports.Count)], () => DateTimeOffset.Parse("2026-10-04T12:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), new EngineDerivationRequests(library.Path))!.Value;
        return undone.RemainingNeighbours.Count > 0
            ? new Applied($"import undone ({undone.Removed.Count} photos)", undone.RemainingNeighbours, false)
            : new Applied($"import undone ({undone.Removed.Count} photos, none left on their days)", [], false, EveryTrip: true);
      }

      case 11:
      {
        // Two photos found to be copies of one, mostly of the same day: one is merged into the other, which runs again.
        var id = Photo();
        var sameDay = library.Column(
            "SELECT id FROM minnex_items WHERE state = 'active' AND id <> $id AND substr(captured_at, 1, 10) = (SELECT substr(captured_at, 1, 10) FROM minnex_items WHERE id = $id) ORDER BY ordinal;",
            ("$id", id));
        var other = sameDay.Count > 0 && random.NextDouble() < 0.8 ? sameDay[random.Next(sameDay.Count)] : photos.Where(photo => photo != id).ElementAt(random.Next(photos.Count - 1));
        var survivor = new MinnexItemService(library.Path).Merge(id, other, "copy_detection");
        return survivor is null ? new Applied("nothing", [], false) : new Applied("copies merged", [survivor], false);
      }

      case 12:
      {
        // Weather turned on or off, or looked up again: the temperatures of photos change, and the weather stages ask
        // for the days and trips of the photos whose temperature they changed.
        var told = Enumerable.Range(0, random.Next(1, 9)).Select(_ => Photo()).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var id in told)
        {
          library.Execute(
              """
              INSERT INTO item_weather (minnex_item_id, state, temperature, sky, stage_version, updated_at) VALUES ($id, $state, $temperature, 'clear', 1, '2026-01-01')
              ON CONFLICT (minnex_item_id) DO UPDATE SET state = excluded.state, temperature = excluded.temperature;
              """,
              ("$id", id),
              ("$state", random.NextDouble() < 0.2 ? "off" : "hour"),
              ("$temperature", random.NextDouble() < 0.2 ? null : Math.Round((random.NextDouble() * 40) - 10, 1)));
        }

        return new Applied("weather told", told, false);
      }

      default:
      {
        // A photo's own position read again from its files.
        var id = Photo();
        var town = Towns[random.Next(Towns.Length)];
        var at = new GeoPoint(town.At.Latitude + ((random.NextDouble() - 0.5) / 50), town.At.Longitude + ((random.NextDouble() - 0.5) / 50));
        library.Execute("UPDATE minnex_items SET latitude = $lat, longitude = $lon WHERE id = $id;", ("$id", id), ("$lat", at.Latitude), ("$lon", at.Longitude));
        NamePlace(library, id, at);
        return new Applied("position read again", [id], false);
      }
    }
  }

  /// <summary>What follows a change about people: the photos they are in and the members of the trips that list them.</summary>
  private static IReadOnlyList<string> PeoplePhotos(StoryTestLibrary library, params string[] personIds) => library.Column(
      """
      SELECT minnex_item_id FROM item_people WHERE person_id IN (SELECT value FROM json_each($people))
      UNION
      SELECT t.minnex_item_id FROM trips AS trip JOIN trip_items AS t ON t.trip_id = trip.id
      WHERE EXISTS (SELECT 1 FROM json_each(trip.people) AS p WHERE p.value IN (SELECT value FROM json_each($people)));
      """,
      ("$people", JsonSerializer.Serialize(personIds)));
}
