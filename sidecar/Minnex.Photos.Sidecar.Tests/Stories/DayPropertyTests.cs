using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// Random sequences of the owner's changes on a test library, each followed by the passes the engine runs for it: the
/// trips and days of the photos it seeds; for a change about the library the trips where the homes changed and the days
/// whose captions read it (<see cref="SummarizeDaysStageExecutor.PhotosOfChangedDays"/>), in a job of several passes of
/// which only the first makes days; and for a change about people the trips and days of the photos they are in and of
/// the days of their dates. After every change every day's counts, caption, chapter and trip, every photo's day and what
/// each day's caption read are exactly those a pass over the whole library makes from nothing, and the trips are those a
/// pass over the whole library finds; every photo whose special days are others now was announced. A change committed
/// while another job's pass reads the library is found after that pass, and made as a pass over the whole library makes
/// it.
/// </summary>
internal static class DayPropertyTests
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
  private const int Days = 450;
  private const int People = 6;

  private static readonly JsonElement EveryDay = JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = true, engine = true } });
  private static readonly JsonElement ForLibrary = JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = true, changeSetIds = new[] { "change_library" } }, work = new { workId = "work_library", wholeLibrary = true, marker = true } });
  private static readonly JsonElement ForItems = JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = false } });
  private static readonly JsonElement ForChangedDays = JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = true, changeSetIds = new[] { "change_library" } }, work = new { workId = "work_library", wholeLibrary = false, marker = false, changedDays = true } });

  public static void Run()
  {
    foreach (var seed in new[] { 31, 32, 33, 34 })
    {
      IncrementalDaysAreThoseOfAWholePass(seed, steps: 45);
    }

    AChangeCommittedDuringAPassIsFoundAfterIt();
  }

  private static void IncrementalDaysAreThoseOfAWholePass(int seed, int steps)
  {
    var random = new Random(seed);
    using var library = new StoryTestLibrary();
    using var whole = new StoryTestLibrary();
    var facts = new LibraryStoryFacts();
    var regions = CalendarRegions.FromLookup(new Regions());
    Build(library, random, withGaps: seed % 2 == 0);
    library.RunOnItems(new FindTripsStageExecutor(facts, newId: Ids("start")), library.AllItems().Take(1), EveryDay);
    library.RunOnItems(new SummarizeDaysStageExecutor(facts, regions: regions), library.AllItems().Take(1), EveryDay);
    var dayCount = library.Scalar<long>("SELECT COUNT(*) FROM day_summaries;");
    Check(library.Scalar<long>("SELECT COUNT(*) FROM trips;") >= 5 && dayCount > 200, $"The library has trips and days to change (seed {seed}).");

    var libraryChanges = 0;
    var fewDays = 0;
    var done = new List<string>();
    for (var step = 0; step < steps; step++)
    {
      var specialBefore = SpecialDaysOfItems(library, facts, regions);
      library.Changes.Clear();
      var change = Change(library, random, step);
      done.Add(change.Name);
      library.CopyTo(whole);

      // The passes of the change's jobs: its photos; the trips where the homes changed and the days whose captions read
      // the change; then what follows a change about people for the photos they are in.
      void Seeded(IReadOnlyList<string> photos)
      {
        if (photos.Count == 0)
        {
          return;
        }

        foreach (var chunk in photos.Chunk(FindTripsStageExecutor.ItemsPerPass))
        {
          library.RunOnItems(new FindTripsStageExecutor(facts, library.Changes, newId: Ids($"s{step}")), chunk, ForItems);
        }

        foreach (var chunk in photos.Chunk(SummarizeDaysStageExecutor.ItemsPerPass))
        {
          library.RunOnItems(new SummarizeDaysStageExecutor(facts, library.Changes, regions: regions), chunk, ForItems);
        }
      }

      Seeded(change.Seeds);
      if (change.Trips)
      {
        library.RunOnItems(new FindTripsStageExecutor(facts, library.Changes, newId: Ids($"s{step}")), library.AllItems().Take(1), ForLibrary);
      }

      if (change.Days)
      {
        libraryChanges++;
        var days = new SummarizeDaysStageExecutor(facts, library.Changes, regions: regions);
        var photos = days.PhotosOfChangedDays(library.Path);
        if (photos is null)
        {
          library.RunOnItems(days, library.AllItems().Take(1), ForLibrary);
        }
        else
        {
          // A job of several passes, as one of more photos than a pass takes runs: the first pass makes every day the
          // change reaches, the others none again.
          fewDays++;
          var passes = 0;
          foreach (var chunk in photos.Chunk(Math.Max(1, (photos.Count + 2) / 3)))
          {
            var pass = new SummarizeDaysStageExecutor(facts, library.Changes, regions: regions);
            library.RunOnItems(pass, chunk, ForChangedDays);
            Check(passes++ == 0 || pass.LastPass.Days == 0, $"Seed {seed}, step {step} ({change.Name}): a later pass of the days' job makes no day again; it made {pass.LastPass.Days}.");
          }
        }

        Check(change.Name != "family link" || photos is { Count: 0 }, $"Seed {seed}, step {step}: a family link makes no day again; got {photos?.Count.ToString(CultureInfo.InvariantCulture) ?? "the whole library"}.");
      }

      Seeded(change.FollowUps);
      if (change.EveryDay)
      {
        library.RunOnItems(new FindTripsStageExecutor(facts, library.Changes, newId: Ids($"s{step}")), library.AllItems().Take(1), EveryDay);
        library.RunOnItems(new SummarizeDaysStageExecutor(facts, library.Changes, regions: regions), library.AllItems().Take(1), EveryDay);
      }

      // The trips a pass over the whole library finds, and the days a pass over the whole library makes from nothing.
      whole.RunOnItems(new FindTripsStageExecutor(facts, newId: Ids($"s{step}")), whole.AllItems().Take(1), EveryDay);
      var trips = Trips(library);
      var expectedTrips = Trips(whole);
      Check(trips.SequenceEqual(expectedTrips), $"Seed {seed}, step {step} ({string.Join(", ", done.TakeLast(6))}): the trips are those of a pass over the whole library; differs: {string.Join(" / ", Differ(trips, expectedTrips))}");
      library.CopyTo(whole);
      whole.Execute("DELETE FROM day_summaries; DELETE FROM item_days; DELETE FROM day_caption_inputs; DELETE FROM day_sweep_state;");
      whole.RunOnItems(new SummarizeDaysStageExecutor(facts, regions: regions), whole.AllItems().Take(1), EveryDay);
      var incremental = Snapshot(library);
      var expected = Snapshot(whole);
      Check(incremental.SequenceEqual(expected), $"Seed {seed}, step {step} ({string.Join(", ", done.TakeLast(6))}): every day is as a pass over the whole library makes it; differs: {string.Join(" / ", Differ(incremental, expected))}");

      // The library's hash is what the last pass made the days with: a change no pass ran for leaves an older one, and the
      // next pass, whatever it is given, makes no day again for it.
      var check = new SummarizeDaysStageExecutor(facts, regions: regions);
      library.RunOnItems(check, library.AllItems().Take(1), ForLibrary);
      Check(check.LastPass.Days == 0, $"Seed {seed}, step {step} ({change.Name}): a pass after the change's passes makes no day again; it made {check.LastPass.Days}.");
      Check(
          library.Scalar<string>("SELECT library_hash FROM day_sweep_state;") == whole.Scalar<string>("SELECT library_hash FROM day_sweep_state;"),
          $"Seed {seed}, step {step}: the library's hash is the one a pass over the whole library keeps.");

      // The photos whose special days are others now were announced with their day dimension, but after a change of the
      // calendar settings, whose special days the setting itself refreshes.
      if (!change.Name.StartsWith("calendar", StringComparison.Ordinal))
      {
        var specialAfter = SpecialDaysOfItems(library, facts, regions);
        var announced = library.Changes.ItemsOf(StoryFacets.DayDimension);
        var missed = specialAfter.Where(entry => specialBefore.GetValueOrDefault(entry.Key) != entry.Value && !announced.Contains(entry.Key)).Select(entry => entry.Key).Take(4).ToArray();
        Check(missed.Length == 0, $"Seed {seed}, step {step} ({change.Name}): the photos whose special days changed are announced; missed {string.Join(", ", missed)}.");
      }
    }

    Check(fewDays * 4 >= libraryChanges * 3, $"Seed {seed}: most changes about the library make only the days whose captions read them ({fewDays} of {libraryChanges}).");
  }

  private static IEnumerable<string> Differ(IReadOnlyList<string> incremental, IReadOnlyList<string> expected) =>
      incremental.Except(expected).Select(line => "incremental " + line).Concat(expected.Except(incremental).Select(line => "whole " + line)).Take(6);

  private static Func<string> Ids(string prefix)
  {
    var next = 0;
    return () => string.Create(CultureInfo.InvariantCulture, $"trip_{prefix}_{++next:D3}");
  }

  /// <summary>Every row of the days, of the days the photos count on, and of what each day's caption read, but the time each was written.</summary>
  private static string[] Snapshot(StoryTestLibrary library) => library.Column("""
      SELECT 'day ' || date || '|' || chapter_kind || '|' || chapter_key || '|' || chapter_id || '|' || COALESCE(trip_id, '-') || '|' || COALESCE(trip_day, '-')
             || '|' || exact_count || '|' || rough_count || '|' || caption || '|' || day_key || '|' || COALESCE(day_title, '-')
      FROM day_summaries
      UNION ALL SELECT 'item ' || minnex_item_id || '|' || date || '|' || rough || '|' || located || '|' || video FROM item_days
      UNION ALL SELECT 'inputs ' || date || '|' || places || '|' || people || '|' || workouts || '|' || COALESCE(trip_title, '-') || '|' || library_hash FROM day_caption_inputs
      ORDER BY 1;
      """).ToArray();

  /// <summary>The trips and their members.</summary>
  private static string[] Trips(StoryTestLibrary library) => library.Column("""
      SELECT 'trip ' || id || '|' || title || '|' || first_day || '|' || last_day || '|' || people || '|' || places || '|' || workout_ids || '|' || item_count FROM trips
      UNION ALL SELECT 'member ' || minnex_item_id || '>' || trip_id FROM trip_items
      ORDER BY 1;
      """).ToArray();

  /// <summary>The special days of every dated photo, as the special day filter reads them.</summary>
  private static Dictionary<string, string> SpecialDaysOfItems(StoryTestLibrary library, IStoryItemFacts facts, CalendarRegions regions)
  {
    using var connection = PipelineSqlite.OpenRead(library.Path);
    var specialDays = StoryLibraryContext.Load(connection, regions).SpecialDays();
    var items = StoryItems.LoadAll(connection);
    var known = new StoryItemFacts?[items.Count];
    facts.Load(connection, items, known, CancellationToken.None);
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var index = 0; index < items.Count; index++)
    {
      if (items[index].Time.Day is { } day)
      {
        result[items[index].Id] = string.Join(',', specialDays.For(day, known[index]).Select(special => special.Id + ":" + special.Label));
      }
    }

    return result;
  }

  /// <summary>
  /// A change and the passes the engine runs for it: over its photos; the trips where the homes changed; the days whose
  /// captions read a change about the library; the photos a change about people follows up; and every trip and day again
  /// after an undone import that left no photo on the days of those it took out.
  /// </summary>
  private sealed record Applied(string Name, IReadOnlyList<string> Seeds, bool Trips = false, bool Days = false, IReadOnlyList<string>? FollowUpPhotos = null, bool EveryDay = false)
  {
    public IReadOnlyList<string> FollowUps => FollowUpPhotos ?? [];
  }

  /// <summary>
  /// Photos at home most days and on trips near and far; photos with a date only, a stand-in time, no place or no time;
  /// photos placed by a workout's route; people in photos, some with birthdays, a death date and dates of their own;
  /// temperatures; school holidays at home; and the user's homes, with months between them that none covers or not.
  /// </summary>
  private static void Build(StoryTestLibrary library, Random random, bool withGaps)
  {
    library.SetSetting(IntentSettings.HomeCountry, "NO");
    library.SetSetting(IntentSettings.SchoolHolidays, true);
    foreach (var place in Towns)
    {
      library.Execute(
          "INSERT INTO places (id, level, kind, label, name, town, country, country_code, latitude, longitude, updated_at) VALUES ($id, 'town', 'named', $town, $town, $town, $country, $code, $lat, $lon, '2026-01-01');",
          ("$id", place.Id), ("$town", place.Town), ("$country", place.Country), ("$code", place.Code), ("$lat", place.At.Latitude), ("$lon", place.At.Longitude));
    }

    library.AddPerson("person_me", "Me Myself");
    for (var person = 1; person <= People; person++)
    {
      library.AddPerson($"person_{person}", $"Person{person} Family");
    }

    library.Execute("UPDATE persons SET born = '1980-03-14' WHERE id = 'person_1';");
    library.Execute("UPDATE persons SET born = '2022-11-02' WHERE id = 'person_2';");
    library.Execute("UPDATE persons SET born = '1950-07-21', died = '2020-01-09' WHERE id = 'person_3';");
    library.Execute("INSERT INTO person_dates (id, person_id, kind, date, label, with_person_id, change_id) VALUES ('person_date_1', 'person_1', 'anniversary', '2010-06-12', NULL, 'person_me', 'change_test');");
    library.SetMe("person_me");
    if (withGaps)
    {
      library.AddHome("person_me", Home.Latitude, Home.Longitude, "2023-03", "2023-10");
      library.AddHome("person_me", Home.Latitude + 0.01, Home.Longitude, "2024-01");
    }
    else
    {
      library.AddHome("person_me", Home.Latitude, Home.Longitude);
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
        // A date only, a stand-in time, no place, no time at all, or only its month.
        var kind = random.Next(5);
        var position = random.NextDouble() < 0.5 ? (away ? town.At : Home) : (GeoPoint?)null;
        var id = kind switch
        {
          0 => library.AddItem(StoryTimes.Day(date), precision: "date", lat: position?.Latitude, lon: position?.Longitude),
          1 => library.AddItem($"{StoryTimes.Day(date)}T16:00:00", lat: position?.Latitude, lon: position?.Longitude),
          2 => library.AddItem($"{StoryTimes.Day(date)}T{random.Next(8, 22):00}:{random.Next(60):00}:00"),
          3 => library.AddItem($"{StoryTimes.Day(date)[..7]}-01T00:00:00", precision: "month"),
          _ => library.AddItem(null, lat: position?.Latitude, lon: position?.Longitude),
        };
        if (position is { } placed)
        {
          NamePlace(library, id, placed);
        }
      }
    }

    var tripDays = library.Column("SELECT DISTINCT substr(captured_at, 1, 10) FROM minnex_items WHERE latitude < 59 OR latitude > 60.2 OR longitude < 9 ORDER BY 1;");
    foreach (var day in tripDays.Where((_, index) => index % 9 == 4))
    {
      AddWorkout(library, random, DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    var located = library.Column("SELECT id FROM minnex_items WHERE latitude IS NOT NULL ORDER BY ordinal;");
    foreach (var id in located.Where(_ => random.NextDouble() < 0.3))
    {
      library.Execute("INSERT OR IGNORE INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, $person, 1);", ("$id", id), ("$person", $"person_{random.Next(1, People + 1)}"));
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
        INSERT OR IGNORE INTO activities (id, sport, name, app_label, start_utc, end_utc, utc_offset_minutes, local_date, duration_s, distance_m, point_count, has_route, source_count, richest_source_key, updated_at)
        VALUES ($id, $sport, 'Hike', 'app', $start, $end, 0, $day, 10800, $distance, 0, 1, 1, $id, '2026-01-01');
        """,
        ("$id", id), ("$sport", random.NextDouble() < 0.5 ? "hiking" : "running"), ("$start", $"{StoryTimes.Day(day)}T10:00:00Z"), ("$end", $"{StoryTimes.Day(day)}T13:00:00Z"),
        ("$day", StoryTimes.Day(day)), ("$distance", random.Next(1_000, 20_000)));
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

  /// <summary>One random change of the owner's, made as its command and the stages before the days and trips leave the library.</summary>
  private static Applied Change(StoryTestLibrary library, Random random, int step)
  {
    var photos = library.Column("SELECT id FROM minnex_items WHERE state = 'active' ORDER BY ordinal;");
    var nearTrips = library.Column("""
        SELECT m.id FROM minnex_items AS m JOIN trips AS t
          ON substr(m.captured_at, 1, 10) >= date(t.first_day, '-8 days') AND substr(m.captured_at, 1, 10) <= date(t.last_day, '+8 days')
        WHERE m.state = 'active' ORDER BY m.ordinal;
        """);
    string Photo() => nearTrips.Count > 0 && random.NextDouble() < 0.5 ? nearTrips[random.Next(nearTrips.Count)] : photos[random.Next(photos.Count)];
    DateOnly Day() => First.AddDays(random.Next(Days));
    string Person() => $"person_{random.Next(1, People + 1)}";
    switch (random.Next(19))
    {
      case 0:
      {
        // Faces named: the photos' people, in a job over those photos.
        var named = Enumerable.Range(0, random.Next(1, 7)).Select(_ => Photo()).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var id in named)
        {
          library.Execute("DELETE FROM item_people WHERE minnex_item_id = $id;", ("$id", id));
          library.Execute("INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, $person, 1);", ("$id", id), ("$person", random.NextDouble() < 0.15 ? "person_me" : Person()));
        }

        return new Applied("faces named", named);
      }

      case 1:
      {
        // Two people merged: what follows runs for the photos of both, the members of their trips and the days of their dates.
        var people = library.Column("SELECT id FROM persons WHERE id <> 'person_me' AND merged_into_person_id IS NULL ORDER BY id;");
        if (people.Count < 3)
        {
          return new Applied("nothing", []);
        }

        var kept = people[random.Next(people.Count)];
        var gone = people.Where(person => person != kept).ElementAt(random.Next(people.Count - 1));
        library.Execute("UPDATE persons SET merged_into_person_id = $kept WHERE id = $gone;", ("$kept", kept), ("$gone", gone));
        library.Execute("INSERT OR IGNORE INTO item_people (minnex_item_id, person_id, faced) SELECT minnex_item_id, $kept, faced FROM item_people WHERE person_id = $gone;", ("$kept", kept), ("$gone", gone));
        library.Execute("DELETE FROM item_people WHERE person_id = $gone;", ("$gone", gone));
        library.Execute("UPDATE person_dates SET person_id = $kept WHERE person_id = $gone;", ("$kept", kept), ("$gone", gone));
        return new Applied("people merged", [], FollowUpPhotos: PeoplePhotos(library, kept, gone));
      }

      case 2:
      {
        // A person hidden or shown again: the photos they are in follow.
        var person = Person();
        library.Execute("UPDATE persons SET hidden = CASE WHEN COALESCE(hidden, 0) = 1 THEN 0 ELSE 1 END WHERE id = $id;", ("$id", person));
        return new Applied("person hidden", [], FollowUpPhotos: PeoplePhotos(library, person));
      }

      case 3:
      {
        // A home of the user's own added, moved or taken out.
        var homes = library.Column("SELECT DISTINCT home_id FROM home_stays WHERE person_id = 'person_me' AND state = 'active' ORDER BY home_id;");
        var at = random.Next(3) switch
        {
          0 => Home,
          1 => new GeoPoint(Home.Latitude + 0.3, Home.Longitude),
          _ => new GeoPoint(Home.Latitude + 1.2, Home.Longitude),
        };
        var start = First.AddMonths(random.Next(-2, 18));
        var from = random.NextDouble() < 0.3 ? null : start.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var to = random.NextDouble() < 0.4 ? null : start.AddMonths(random.Next(1, 9)).ToString("yyyy-MM", CultureInfo.InvariantCulture);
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

        return new Applied("home changed", [], Trips: true, Days: true);
      }

      case 4:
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

        return new Applied("photo dated", [id]);
      }

      case 5:
      {
        // A photo placed by hand, and named where it was placed.
        var id = Photo();
        var town = Towns[random.Next(Towns.Length)];
        var at = new GeoPoint(town.At.Latitude + ((random.NextDouble() - 0.5) / 50), town.At.Longitude + ((random.NextDouble() - 0.5) / 50));
        library.Execute(
            "INSERT INTO item_place_intent (minnex_item_id, latitude, longitude, how, change_id) VALUES ($id, $lat, $lon, 'by_hand', 'change_test') ON CONFLICT (minnex_item_id) DO UPDATE SET latitude = excluded.latitude, longitude = excluded.longitude;",
            ("$id", id), ("$lat", at.Latitude), ("$lon", at.Longitude));
        NamePlace(library, id, at);
        return new Applied("photo placed", [id]);
      }

      case 6:
      {
        // A workout imported: the photos it links, and the members of the trips on its days.
        var day = Day();
        var linked = AddWorkout(library, random, day);
        var members = library.Column(
            "SELECT i.minnex_item_id FROM trips AS t JOIN trip_items AS i ON i.trip_id = t.id WHERE t.first_day <= $to AND t.last_day >= $from;",
            ("$from", StoryTimes.Day(day.AddDays(-1))), ("$to", StoryTimes.Day(day.AddDays(1))));
        return new Applied("workout added", linked.Concat(members).Distinct(StringComparer.Ordinal).ToArray());
      }

      case 7:
      {
        // A photo taken out of the library.
        var id = Photo();
        library.Execute("UPDATE minnex_items SET state = 'deleted' WHERE id = $id;", ("$id", id));
        return new Applied("photo taken out", [id]);
      }

      case 8:
      {
        // Photos imported on a day, at home or away.
        var day = Day();
        var town = Towns[random.Next(Towns.Length)];
        var added = Enumerable.Range(0, random.Next(1, 5)).Select(_ => AddPhoto(library, random, day, town.At, $"job_import_step_{step:D2}")).ToArray();
        return new Applied("photos imported", added);
      }

      case 9:
      {
        // A family link added or taken out: the special days read none.
        var a = Person();
        var b = Person();
        if (a == b)
        {
          return new Applied("nothing", []);
        }

        var (low, high) = string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
        if (library.Scalar<long>("SELECT COUNT(*) FROM person_links WHERE person_low_id = $low AND person_high_id = $high;", ("$low", low), ("$high", high)) > 0)
        {
          library.Execute("DELETE FROM person_links WHERE person_low_id = $low AND person_high_id = $high;", ("$low", low), ("$high", high));
        }
        else
        {
          library.Execute(
              "INSERT INTO person_links (person_low_id, person_high_id, person_a_id, person_b_id, kind, how, change_id) VALUES ($low, $high, $low, $high, 'sibling', 'typed', 'change_test');",
              ("$low", low), ("$high", high));
        }

        return new Applied("family link", [], Days: true);
      }

      case 10:
      {
        // A date of a person's added or taken out.
        var dates = library.Column("SELECT id FROM person_dates ORDER BY id;");
        if (dates.Count > 0 && random.NextDouble() < 0.4)
        {
          library.Execute("DELETE FROM person_dates WHERE id = $id;", ("$id", dates[random.Next(dates.Count)]));
        }
        else
        {
          var day = Day();
          library.Execute(
              "INSERT INTO person_dates (id, person_id, kind, date, label, with_person_id, change_id) VALUES ($id, $person, $kind, $date, $label, $with, 'change_test');",
              ("$id", $"person_date_s{step}"), ("$person", Person()), ("$kind", random.NextDouble() < 0.5 ? "anniversary" : "met"),
              ("$date", StoryTimes.Day(new DateOnly(random.Next(1990, 2024), day.Month, day.Day))), ("$label", random.NextDouble() < 0.5 ? null : "Our day"),
              ("$with", random.NextDouble() < 0.5 ? null : Person()));
        }

        return new Applied("person date", [], Days: true);
      }

      case 11:
      {
        // A birth date set, moved or cleared: the special days follow, and the photos of the person and of their days.
        var person = Person();
        var day = Day();
        var born = random.NextDouble() < 0.2 ? null : StoryTimes.Day(new DateOnly(random.Next(1940, 2023), day.Month, day.Day));
        library.Execute("UPDATE persons SET born = $born WHERE id = $id;", ("$id", person), ("$born", born));
        return new Applied("birth date", [], Days: true, FollowUpPhotos: PeoplePhotos(library, person));
      }

      case 12:
      {
        // A person renamed: the photos they are in and the days of their dates follow.
        var person = Person();
        library.Execute("UPDATE persons SET name = $name WHERE id = $id;", ("$id", person), ("$name", $"Renamed{step} Person"));
        return new Applied("person renamed", [], FollowUpPhotos: PeoplePhotos(library, person));
      }

      case 13:
      {
        // A calendar setting turned on or off.
        var key = new[] { IntentSettings.Seasons, IntentSettings.SchoolHolidays, IntentSettings.National, IntentSettings.Family }[random.Next(4)];
        var on = library.Scalar<string?>("SELECT value FROM library_settings WHERE key = $key;", ("$key", key)) is not "false";
        library.SetSetting(key, !on);
        return new Applied("calendar setting", [], Days: true);
      }

      case 14:
      {
        // Another person is the user: the trips and the days read who the user is and the user's homes.
        var me = random.NextDouble() < 0.6 ? "person_me" : Person();
        library.SetMe(me);
        return new Applied("me changed", [], Trips: true, Days: true);
      }

      case 15:
      {
        // Weather looked up again: the weather stages ask for the days and trips of the photos whose temperature changed.
        var told = Enumerable.Range(0, random.Next(1, 9)).Select(_ => Photo()).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var id in told)
        {
          library.Execute(
              """
              INSERT INTO item_weather (minnex_item_id, state, temperature, sky, stage_version, updated_at) VALUES ($id, $state, $temperature, $sky, 1, '2026-01-01')
              ON CONFLICT (minnex_item_id) DO UPDATE SET state = excluded.state, temperature = excluded.temperature, sky = excluded.sky;
              """,
              ("$id", id),
              ("$state", random.NextDouble() < 0.2 ? "off" : "hour"),
              ("$temperature", random.NextDouble() < 0.2 ? null : Math.Round((random.NextDouble() * 40) - 10, 1)),
              ("$sky", random.NextDouble() < 0.5 ? "rain" : "clear"));
        }

        return new Applied("weather told", told);
      }

      case 16:
      {
        // Two photos found to be copies of one, mostly of the same day: one is merged into the other, which runs again.
        var id = Photo();
        var sameDay = library.Column(
            "SELECT id FROM minnex_items WHERE state = 'active' AND id <> $id AND substr(captured_at, 1, 10) = (SELECT substr(captured_at, 1, 10) FROM minnex_items WHERE id = $id) ORDER BY ordinal;",
            ("$id", id));
        var other = sameDay.Count > 0 && random.NextDouble() < 0.8 ? sameDay[random.Next(sameDay.Count)] : photos.Where(photo => photo != id).ElementAt(random.Next(photos.Count - 1));
        var survivor = new MinnexItemService(library.Path).Merge(id, other, "copy_detection");
        return survivor is null ? new Applied("nothing", []) : new Applied("copies merged", [survivor]);
      }

      case 17:
      {
        // An import undone: what follows runs over the photos left on their days, or makes every trip and day again
        // when none is left there.
        var imports = library.Column("""
            SELECT DISTINCT d.job_id FROM discovered_files AS d JOIN file_copies AS c ON c.id = d.file_copy_id
            JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active' WHERE d.outcome = 'new' AND d.job_id LIKE 'job_import_step_%' ORDER BY 1;
            """);
        if (imports.Count == 0)
        {
          return new Applied("nothing", []);
        }

        var undone = ImportUndo.Undo(library.Path, imports[random.Next(imports.Count)], () => DateTimeOffset.Parse("2026-10-04T12:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), new EngineDerivationRequests(library.Path))!.Value;
        return undone.RemainingNeighbours.Count > 0
            ? new Applied($"import undone ({undone.Removed.Count} photos)", undone.RemainingNeighbours)
            : new Applied($"import undone ({undone.Removed.Count} photos, none left on their days)", [], EveryDay: true);
      }

      default:
      {
        // A photo's own position read again from its files.
        var id = Photo();
        var town = Towns[random.Next(Towns.Length)];
        var at = new GeoPoint(town.At.Latitude + ((random.NextDouble() - 0.5) / 50), town.At.Longitude + ((random.NextDouble() - 0.5) / 50));
        library.Execute("UPDATE minnex_items SET latitude = $lat, longitude = $lon WHERE id = $id;", ("$id", id), ("$lat", at.Latitude), ("$lon", at.Longitude));
        NamePlace(library, id, at);
        return new Applied("position read again", [id]);
      }
    }
  }

  /// <summary>
  /// What follows a change about people: the photos they are in, the members of the trips that list them, and the photos
  /// of the days of their dates in every year.
  /// </summary>
  private static IReadOnlyList<string> PeoplePhotos(StoryTestLibrary library, params string[] personIds)
  {
    var people = JsonSerializer.Serialize(personIds);
    var monthDays = library.Column(
        """
        SELECT substr(born, 5) FROM persons WHERE id IN (SELECT value FROM json_each($people)) AND length(born) = 10
        UNION SELECT substr(died, 5) FROM persons WHERE id IN (SELECT value FROM json_each($people)) AND length(died) = 10
        UNION SELECT substr(date, 5) FROM person_dates WHERE person_id IN (SELECT value FROM json_each($people)) OR with_person_id IN (SELECT value FROM json_each($people));
        """,
        ("$people", people));
    var days = Enumerable.Range(First.Year - 1, 4).SelectMany(year => monthDays.Select(monthDay => year.ToString("D4", CultureInfo.InvariantCulture) + monthDay)).ToArray();
    return library.Column(
        """
        SELECT minnex_item_id FROM item_people WHERE person_id IN (SELECT value FROM json_each($people))
        UNION
        SELECT t.minnex_item_id FROM trips AS trip JOIN trip_items AS t ON t.trip_id = trip.id
        WHERE EXISTS (SELECT 1 FROM json_each(trip.people) AS p WHERE p.value IN (SELECT value FROM json_each($people)))
        UNION
        SELECT minnex_item_id FROM item_days WHERE date IN (SELECT value FROM json_each($days));
        """,
        ("$people", people),
        ("$days", JsonSerializer.Serialize(days)));
  }

  /// <summary>
  /// A change committed while another job's pass over a few photos reads the library: the pass loads what the library
  /// gives the captions while the change commits (through the region lookup it reads the user's homes with). The pass
  /// keeps the hash of the library it read, so the days whose captions read the change are found after it, and once
  /// made they are those of a pass over the whole library.
  /// </summary>
  private static void AChangeCommittedDuringAPassIsFoundAfterIt()
  {
    var facts = new LibraryStoryFacts();
    var regions = CalendarRegions.FromLookup(new Regions());
    var changes = new (string Name, Action<StoryTestLibrary> Make)[]
    {
      ("a calendar setting", library => library.SetSetting(IntentSettings.National, false)),
      ("a birth date", library => library.Execute("UPDATE persons SET born = (SELECT '1984' || substr(date, 5) FROM item_days ORDER BY date LIMIT 1 OFFSET 60) WHERE id = 'person_4';")),
    };
    foreach (var (name, make) in changes)
    {
      using var library = new StoryTestLibrary();
      using var whole = new StoryTestLibrary();
      Build(library, new Random(35), withGaps: false);
      library.RunOnItems(new FindTripsStageExecutor(facts, newId: Ids("start")), library.AllItems().Take(1), EveryDay);
      library.RunOnItems(new SummarizeDaysStageExecutor(facts, regions: regions), library.AllItems().Take(1), EveryDay);

      var committing = CalendarRegions.FromLookup(new Regions(() => make(library)));
      library.RunOnItems(new SummarizeDaysStageExecutor(facts, library.Changes, regions: committing), library.AllItems().Skip(40).Take(3), ForItems);
      var photos = new SummarizeDaysStageExecutor(facts, regions: regions).PhotosOfChangedDays(library.Path);
      Check(photos is { Count: > 0 }, $"After {name} committed during another job's pass, the days whose captions read it are still to be made; got {photos?.Count.ToString(CultureInfo.InvariantCulture) ?? "the whole library"} photos.");
      var days = new SummarizeDaysStageExecutor(facts, library.Changes, regions: regions);
      library.RunOnItems(days, photos!, ForChangedDays);
      Check(days.LastPass.Retold > 0, $"The days of {name} are made for it; made {days.LastPass.Retold}.");

      library.CopyTo(whole);
      whole.Execute("DELETE FROM day_summaries; DELETE FROM item_days; DELETE FROM day_caption_inputs; DELETE FROM day_sweep_state;");
      whole.RunOnItems(new SummarizeDaysStageExecutor(facts, regions: regions), whole.AllItems().Take(1), EveryDay);
      var incremental = Snapshot(library);
      var expected = Snapshot(whole);
      Check(incremental.SequenceEqual(expected), $"After {name} committed during another job's pass, every day is as a pass over the whole library makes it; differs: {string.Join(" / ", Differ(incremental, expected))}");
    }
  }

  /// <summary>
  /// The regions of positions in Norway: Bergen's municipality from 60° north, Oslo's south of it; none elsewhere. A
  /// lookup given an action runs it at its first question, once.
  /// </summary>
  private sealed class Regions(Action? first = null) : IRegionLookup
  {
    private Action? first = first;

    public PlaceRegion? RegionOf(double latitude, double longitude)
    {
      Interlocked.Exchange(ref first, null)?.Invoke();
      return latitude is < 57.9 or > 71.5 || longitude is < 4.5 or > 31.5 ? null
          : latitude >= 60.0 ? new PlaceRegion("NO", "NO-46", "NO-4601")
          : new PlaceRegion("NO", "NO-03", "NO-0301");
    }
  }
}
