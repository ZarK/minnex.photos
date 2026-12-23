using System.Diagnostics;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// Runs the library-wide sweeps over 1,000,000 synthetic minnex items spread over 20 years and checks they finish in
/// seconds. The library: most items at home with GPS, a trip away every few weeks, date-only and rough-dated items,
/// workouts with routes, and a visit timeline.
/// </summary>
internal static class StoriesScaleTests
{
  private const int ItemCount = 1_000_000;
  private static readonly GeoPoint Home = new(59.91, 10.75);
  private static readonly DateTime First = new(2006, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);

  public static void Run()
  {
    var random = new Random(20260929);
    var watch = Stopwatch.StartNew();
    var library = Library(random);
    Console.WriteLine($"stories scale: built {ItemCount:N0} synthetic items in {watch.Elapsed.TotalSeconds:0.00} s");

    var workouts = Workouts(random, library);
    var linkItems = library.Select(item => new LinkItem(item.Id, item.Time, item.Gps, item.Camera)).ToArray();
    var link = Measure("link_workouts", () => WorkoutLinker.Link(linkItems, workouts), 10);
    Check(link.Links.Count > 10_000, "Many items are taken during workouts.");
    Console.WriteLine($"stories scale: {link.Links.Count:N0} links, {link.Links.Count(item => item.PlacesItem):N0} placing, {link.Corrections.Count:N0} clock corrections");

    var visits = Visits(random);
    var placeItems = library.Select(item => new PlaceInTimeItem(item.Id, item.Time, item.Gps, PlaceId: item.Gps is null ? null : item.PlaceId)).ToArray();
    var lookAlikes = new Dictionary<long, IReadOnlyList<LookAlike>>();
    for (var id = 0; id < ItemCount; id += 97)
    {
      lookAlikes[id] = [new LookAlike(id + 1, 0.96f), new LookAlike(id + 2, 0.9f)];
    }

    var inferred = Measure("place_in_time", () => PlaceInTime.Infer(placeItems, link.Links, id => lookAlikes.TryGetValue(id, out var list) ? list : [], visits), 10);
    Check(inferred.Count > 100_000, "Many items without GPS get an inferred place.");
    Console.WriteLine($"stories scale: {inferred.Count:N0} inferred places ({string.Join(", ", inferred.GroupBy(place => place.How).Select(group => $"{group.Key} {group.Count():N0}"))})");

    var positions = new Dictionary<long, GeoPoint>(inferred.Count);
    foreach (var place in inferred)
    {
      if (place.How == InferredPlaceSource.Route)
      {
        positions[place.ItemId] = place.Position;
      }
    }

    var tripItems = library.Select(item => new TripItem(item.Id, item.Time, item.Gps ?? (positions.TryGetValue(item.Id, out var route) ? route : null), item.Country, [item.PlaceId], item.People, item.Temperature)).ToArray();
    var context = new TripContext([new HomePeriod(Home)], "NO", "me", _ => new TripPlace("Somewhere, Norway", false), code => code);
    var ids = 0;
    var trips = Measure("find_trips", () => TripFinder.Find(tripItems, context, () => $"trip-{++ids}"), 10);
    Check(trips.Trips.Count > 100, "The synthetic trips are found.");
    Console.WriteLine($"stories scale: {trips.Trips.Count:N0} trips holding {trips.TripOfItem.Count:N0} items");

    // The shipped calendars: the pack's holidays, flag days and traditions, the computed religious days and the seasons,
    // and school holidays at home from the shipped school calendars, for the Norwegian default region (Oslo).
    var school = new SchoolHolidays(SchoolHolidayPack.Shipped, null, new HomeSchoolRegions(SchoolHolidayPack.Shipped, null, "NO", [new HomePeriod(Home)], null).At);
    var calendar = new SpecialDays(
        [CalendarPack.Shipped, ReligiousCalendar.Shared, new SeasonCalendar()],
        new CalendarSettings("NO", new HashSet<string> { "christian" }, true),
        [new CalendarPerson("anna", "Anna Berg", new DateOnly(2010, 5, 17))],
        [],
        code => code,
        new LibraryCalendarRegions(CalendarPack.Shipped, "NO", null, [new HomePeriod(Home)], null),
        school);
    var specials = Measure("special_days", () =>
    {
      var lists = new IReadOnlyList<SpecialDay>[library.Length];
      for (var index = 0; index < library.Length; index++)
      {
        lists[index] = library[index].Time.Day is { } day ? calendar.For(day, library[index].Country) : [];
      }

      return lists;
    }, 10);
    var schoolItems = specials.Count(list => list.Any(day => day.Group == SpecialDayGroup.School));
    Check(schoolItems > 0, "Items taken in Oslo's school holidays carry them.");
    Console.WriteLine($"stories scale: {schoolItems:N0} items fall in a school holiday");

    var storyTrips = trips.Trips.Select(trip => new StoryTrip(trip.Id, trip.Title, trip.FirstDay, trip.LastDay)).ToArray();
    var captionContext = new CaptionContext(storyTrips, new Dictionary<string, StoryEvent>(), new Dictionary<string, StoryWorkout>(), new Dictionary<string, StoryPerson> { ["anna"] = new("anna", "Anna Berg", new DateOnly(2010, 5, 17)) }, "me");
    var days = Measure("summarize_days", () =>
    {
      var byDay = new Dictionary<DateOnly, (List<CaptionItem> Items, int Rough)>();
      for (var index = 0; index < library.Length; index++)
      {
        var item = library[index];
        var date = item.Time.Day ?? (item.Time.IsRough ? DateOnly.FromDateTime(item.Time.Local!.Value) : (DateOnly?)null);
        if (date is not { } day)
        {
          continue;
        }

        if (!byDay.TryGetValue(day, out var entry))
        {
          entry = ([], 0);
        }

        if (item.Time.IsRough)
        {
          entry.Rough++;
        }
        else
        {
          entry.Items.Add(new CaptionItem(item.Id, day, specials[index], null, item.Whose, item.Whose == "At home", null, item.Gps is not null, item.PlaceId, item.PlaceName, Temperature: item.Temperature, Sky: "clear", PersonIds: item.People));
        }

        byDay[day] = entry;
      }

      return DaySummaries.Build(byDay.Select(entry => new DayItems(entry.Key, entry.Value.Items, entry.Value.Rough)).ToArray(), captionContext);
    }, 10);
    Check(days.Days.Count > 7_000 && days.Chapters.Count > 200, "Every day gets a summary and the days form chapters.");
    Console.WriteLine($"stories scale: {days.Days.Count:N0} day summaries in {days.Chapters.Count:N0} chapters");

    var weatherItems = library.Select(item => new WeatherItem(item.Id, item.Time, Gps: item.Gps, PlaceIds: [item.PlaceId])).ToArray();
    Measure("weather_needs", () =>
    {
      var locations = new WeatherLocations(weatherItems);
      var cellDays = new HashSet<(WeatherCell, DateOnly)>();
      foreach (var item in weatherItems)
      {
        var need = locations.Need(item);
        if (need.Location is { } location)
        {
          foreach (var day in need.Days)
          {
            cellDays.Add((location.Cell, day));
          }
        }
      }

      var plan = WeatherPlanner.Plan(cellDays, (_, _) => false, new DateOnly(2026, 9, 29));
      Console.WriteLine($"stories scale: {cellDays.Count:N0} cell days in {plan.Runs.Count:N0} runs");
      return plan;
    }, 15);
  }

  private static T Measure<T>(string sweep, Func<T> run, double limitSeconds)
  {
    var watch = Stopwatch.StartNew();
    var result = run();
    watch.Stop();
    Console.WriteLine($"stories scale: {sweep} over {ItemCount:N0} items in {watch.Elapsed.TotalSeconds:0.00} s");
    Check(watch.Elapsed.TotalSeconds < limitSeconds, $"{sweep} must finish in seconds at a million items; took {watch.Elapsed.TotalSeconds:0.0} s.");
    return result;
  }

  private sealed record Synthetic(long Id, StoryCaptureTime Time, GeoPoint? Gps, string Camera, string PlaceId, string PlaceName, string? Country, string[] People, double? Temperature, string? Whose);

  /// <summary>Items in time order over 20 years; every sixth week a trip of four days about 400 km away.</summary>
  private static Synthetic[] Library(Random random)
  {
    var items = new Synthetic[ItemCount];
    var span = TimeSpan.FromDays(20 * 365).Ticks;
    for (var index = 0; index < ItemCount; index++)
    {
      var local = First.AddTicks(span / ItemCount * index).AddSeconds(random.Next(0, 600));
      var week = (local - First).Days / 7;
      var away = week % 6 == 0 && local.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Thursday;
      var centre = away ? North(Home, 400_000 + ((week % 5) * 20_000)) : Home;
      var roll = random.NextDouble();
      StoryCaptureTime time = roll switch
      {
        < 0.05 => StoryCaptureTime.OnDate(DateOnly.FromDateTime(local)),
        < 0.07 => new StoryCaptureTime(new DateTime(local.Year, local.Month, 15, 12, 0, 0), CapturePrecision.Month, CaptureSource.Folder),
        < 0.08 => StoryCaptureTime.None,
        _ => StoryCaptureTime.At(local, CaptureSource.Camera),
      };
      var hasGps = random.NextDouble() < 0.6;
      var jitter = new GeoPoint(centre.Latitude + ((random.NextDouble() - 0.5) * 0.02), centre.Longitude + ((random.NextDouble() - 0.5) * 0.04));
      var place = away ? $"away-{week % 5}" : $"home-{random.Next(0, 8)}";
      items[index] = new Synthetic(
          index,
          time,
          hasGps ? jitter : null,
          random.Next(0, 3) switch { 0 => "Phone A", 1 => "Phone B", _ => "Camera C" },
          place,
          away ? "Røros, Trøndelag" : "Frogner, Oslo",
          away && week % 12 == 0 ? "SE" : "NO",
          random.NextDouble() < 0.3 ? ["anna"] : [],
          random.NextDouble() < 0.7 ? Math.Round((random.NextDouble() * 30) - 5, 1) : null,
          away ? null : random.NextDouble() < 0.5 ? "At home" : null);
    }

    return items;
  }

  /// <summary>5,000 workouts, a fifth of them with a route of 1,000 points.</summary>
  private static LinkWorkout[] Workouts(Random random, Synthetic[] library)
  {
    var workouts = new LinkWorkout[5_000];
    for (var index = 0; index < workouts.Length; index++)
    {
      var anchor = library[random.Next(0, library.Length)];
      var startUtc = DateTime.SpecifyKind((anchor.Time.Local ?? First.AddDays(index)).AddMinutes(-30 - 60), DateTimeKind.Utc);
      WorkoutRoute? route = null;
      if (index % 5 == 0)
      {
        var points = new RoutePoint[1_000];
        for (var point = 0; point < points.Length; point++)
        {
          var position = North(Home, point * 7.2);
          points[point] = new RoutePoint(position.Latitude, position.Longitude, (int)(point * 3.6), 100, null, (int)(point * 7.2));
        }

        route = new WorkoutRoute(points);
      }

      workouts[index] = new LinkWorkout($"w{index}", startUtc, startUtc.AddHours(1), 60, route);
    }

    return workouts;
  }

  /// <summary>50,000 stays of one to three hours, precise and rough.</summary>
  private static Stay[] Visits(Random random)
  {
    var visits = new Stay[50_000];
    for (var index = 0; index < visits.Length; index++)
    {
      var arrival = DateTime.SpecifyKind(First.AddMinutes(random.Next(0, 20 * 365 * 24 * 60)), DateTimeKind.Utc);
      visits[index] = new Stay($"stay{index}", $"v{index}", "Café", arrival, arrival.AddMinutes(random.Next(60, 180)), 60, North(Home, random.Next(0, 5_000)), random.Next(0, 3) == 0 ? 1_000 : 20);
    }

    return visits;
  }
}
