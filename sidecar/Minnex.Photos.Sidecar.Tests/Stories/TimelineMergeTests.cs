using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>The merge of a UTC day of the location history, rule by rule, on constructed positions, visits and workouts.</summary>
internal static class TimelineMergeTests
{
  private static readonly DateOnly Day = new(2024, 6, 3);
  private static readonly DateTime Midnight = Utc(2024, 6, 3);
  private static readonly GeoPoint Home = new(59.91, 10.75);

  public static void Run()
  {
    CleansEachSource();
    KeepsTheBestSourcePerSlice();
    LetsWorkoutRoutesLeadWithinTheirSpan();
    MakesStaysOfVisitsFromEverySource();
    ClipsAStayWhereARouteLeaves();
    FindsStaysFromPositionsOutsideVisits();
    LinksMovesToStaysAndWorkouts();
    TellsTheOffsetsOfTheDay();
    CountsTravelledDistanceWithoutJitter();
  }

  private static int? Oslo(GeoPoint position, long utc) => 120;

  private static LocationPoint At(DateTime utc, GeoPoint position, int accuracy = 10, LocationPointKind kind = LocationPointKind.Gps) =>
      LocationPoint.From(LocationFiles.UnixSeconds(utc), position.Latitude, position.Longitude, accuracy, null, kind)!.Value;

  private static TimelineDayInputs Inputs(
      IEnumerable<SourcePoints>? sources = null,
      IEnumerable<TimelineVisit>? visits = null,
      IEnumerable<TimelineWorkout>? workouts = null,
      IEnumerable<TimelineMove>? moves = null) =>
      new(Day, sources?.ToArray() ?? [], visits?.ToArray() ?? [], workouts?.ToArray() ?? [], moves?.ToArray() ?? []);

  private static TimelineVisit Visit(string id, DateTime arrival, DateTime departure, GeoPoint position, int? accuracy = 20, string? source = "location_source_a", string? name = null, bool confirmed = false, int? offset = 120) =>
      new(id, source, name, null, arrival, departure, offset, offset is null ? null : "Europe/Oslo", position, accuracy, null, null, null, confirmed, source is null ? "Rond" : "Google Maps Timeline");

  private static void CleansEachSource()
  {
    var start = Midnight.AddHours(10);
    LocationPoint[] points =
    [
        At(start, Home),
        At(start.AddSeconds(10), new GeoPoint(0, 0)),
        At(start.AddSeconds(20), North(Home, 20), accuracy: 2_500),
        At(start.AddSeconds(30), North(Home, 30)),
        At(start.AddSeconds(30), North(Home, 31), accuracy: 5),
        At(start.AddSeconds(40), North(Home, 40_000)),
        At(start.AddSeconds(50), North(Home, 50)),
    ];
    var clean = TimelineMerge.Clean(points);
    Check(clean.Count == 3, $"(0, 0), a fix rougher than 2 km, the less precise of two in one second and a spike 40 km away and back are dropped; {clean.Count} kept.");
    Equal(clean[1].AccuracyMetres, 5, "Of two fixes in one second the more precise stays.");
  }

  private static void KeepsTheBestSourcePerSlice()
  {
    var start = Midnight.AddHours(10);
    var logger = new SourcePoints("logger", "owntracks", [At(start.AddMinutes(1), Home), At(start.AddMinutes(2), Home)], []);
    var google = new SourcePoints("google", "google_records",
    [
        At(start.AddMinutes(1).AddSeconds(30), North(Home, 50)),
        At(start.AddMinutes(6), North(Home, 60)),
        At(start.AddMinutes(7), North(Home, 70), kind: LocationPointKind.Wifi),
        At(start.AddMinutes(11), North(Home, 80), accuracy: 400),
    ], []);
    var path = new SourcePoints("semantic", "google_semantic", [At(start.AddMinutes(12), North(Home, 90), kind: LocationPointKind.Path), At(start.AddMinutes(17), North(Home, 100), kind: LocationPointKind.Path)], []);
    var day = TimelineMerge.Merge(Inputs([logger, google, path]), Oslo);
    Check(day.Points.Select(point => LocationFiles.FromUnixSeconds(point.Utc)).SequenceEqual([start.AddMinutes(1), start.AddMinutes(2), start.AddMinutes(6), start.AddMinutes(11), start.AddMinutes(17)]),
        "Per 5-minute slice the logger wins over the phone's GPS, GPS over Wi-Fi, a rough fix over an app's path point; a path point fills a slice nobody else has.");
    Check(day.SourcePoints["logger"] == 2 && day.SourcePoints["google"] == 2 && day.SourcePoints["semantic"] == 1, "The day counts the positions kept per source.");
  }

  private static void LetsWorkoutRoutesLeadWithinTheirSpan()
  {
    var start = Midnight.AddHours(17);
    var route = Enumerable.Range(0, 30).Where(index => index is < 10 or > 13).Select(index => At(start.AddSeconds(index * 30), North(Home, index * 100), kind: LocationPointKind.Route)).ToArray();
    var workout = new TimelineWorkout("activity_run", start, start.AddMinutes(15), "2024-06-03T20:00:00Z", route);
    var phone = new SourcePoints("google", "google_records",
    [
        At(start.AddMinutes(-10), Home),
        At(start.AddMinutes(2), North(Home, 5_000)),
        At(start.AddMinutes(5).AddSeconds(30), North(Home, 1_100)),
        At(start.AddMinutes(30), North(Home, 3_000)),
    ], []);
    var day = TimelineMerge.Merge(Inputs([phone], workouts: [workout]), Oslo);
    var times = day.Points.Select(point => (int)(LocationFiles.FromUnixSeconds(point.Utc) - start).TotalSeconds).ToArray();
    Check(times.Contains(-600) && times.Contains(1_800), "Positions outside the workout's span stay.");
    Check(day.Points.Where(point => (int)(LocationFiles.FromUnixSeconds(point.Utc) - start).TotalSeconds == 120).All(point => point.Kind == LocationPointKind.Route),
        "Within the span the route replaces the phone's fix.");
    Check(times.Contains(330), "A route gap of more than 2 minutes is filled by the phone.");
    Equal(day.Points.Count(point => point.Kind == LocationPointKind.Route), route.Length, "Every route point joins the timeline.");
    Check(day.WorkoutSignature.Length > 0 && day.WorkoutSignature == TimelineMerge.WorkoutSignature([workout], LocationFiles.StartOf(Day), LocationFiles.StartOf(Day) + 86_400),
        "The day remembers which workouts it was merged with.");
  }

  private static void MakesStaysOfVisitsFromEverySource()
  {
    var arrival = Midnight.AddHours(9);
    TimelineVisit[] visits =
    [
        // The same café from the Rond CSV (a track file), the Rond backup and Google, minutes apart.
        Visit("track_file_x#12", arrival.AddMinutes(2), arrival.AddHours(2), new GeoPoint(59.92, 10.75), accuracy: 1, source: null, name: "Kafé"),
        Visit("rond#visit:7", arrival.AddMinutes(2), arrival.AddHours(2), new GeoPoint(59.92, 10.75), accuracy: 1, name: "Kafé", confirmed: true),
        Visit("google#e3", arrival, arrival.AddHours(1).AddMinutes(50), North(new GeoPoint(59.92, 10.75), 60), accuracy: 40, name: "Kafé Test"),

        // A shop inside the café's span: all of the shorter visit overlaps, so it is part of the stay.
        Visit("google#e4", arrival.AddMinutes(30), arrival.AddMinutes(40), North(new GeoPoint(59.92, 10.75), 30), accuracy: 30, name: "Bakeri"),

        // A visit too far away to be the same stay, and one that arrives the next day.
        Visit("google#e5", arrival.AddMinutes(5), arrival.AddHours(2), North(new GeoPoint(59.92, 10.75), 900), accuracy: 30),
        Visit("google#e6", Midnight.AddDays(1).AddHours(1), Midnight.AddDays(1).AddHours(2), Home),
    ];
    var day = TimelineMerge.Merge(Inputs(visits: visits), Oslo);
    Equal(day.Stays.Count, 2, "The three sources of the café and the shop inside it make one stay; the far visit makes its own; the next day's visit is that day's to write.");
    var cafe = day.Stays.Single(stay => stay.VisitId == "rond#visit:7");
    Check(cafe.Position == new GeoPoint(59.92, 10.75) && cafe.ArrivalUtc == arrival.AddMinutes(2) && cafe.Sources.Count == 4,
        "The most precise visit gives the stay's position and times, and the backup comes before the CSV it repeats.");
    Check(cafe is { Name: "Kafé", NameSource: "user", OwnerDay: var owner } && owner == Day, "A name the user gave comes first.");
    Check(day.VisitStays["track_file_x#12"] == cafe.Id && day.VisitStays["google#e3"] == cafe.Id, "Each visit of a stay the day writes gets its stay.");
    Check(!day.VisitStays.ContainsKey("google#e6"), "A visit whose stay another day writes is left to that day.");

    var dayBefore = TimelineMerge.Merge(Inputs(visits: visits) with { Day = Day.AddDays(-1) }, Oslo);
    Check(dayBefore.Stays.Count == 0, "The day before writes none of these stays.");
    var nextDay = TimelineMerge.Merge(Inputs(visits: visits) with { Day = Day.AddDays(1) }, Oslo);
    Check(nextDay.Stays.Single().VisitId == "google#e6" && TimelineMerge.Merge(Inputs(visits: visits), Oslo).Stays.Select(stay => stay.Id).SequenceEqual(day.Stays.Select(stay => stay.Id)),
        "Merged again, a day makes the same stays with the same ids.");

    // A chain: each visit matches the one before, but the third does not match the first: two stays.
    TimelineVisit[] chain =
    [
        Visit("a", arrival, arrival.AddHours(1), Home),
        Visit("b", arrival.AddMinutes(20), arrival.AddMinutes(80), Home),
        Visit("c", arrival.AddMinutes(50), arrival.AddMinutes(110), Home),
    ];
    Equal(TimelineMerge.Merge(Inputs(visits: chain), Oslo).Stays.Count, 2, "A visit joins a stay only when it matches the stay's first visit.");

    TimelineVisit[] unstated =
    [
        Visit("google#e1", arrival, arrival.AddHours(1), Home, accuracy: null),
        Visit("rond#visit:9", arrival.AddMinutes(1), arrival.AddHours(1), North(Home, 40), accuracy: 40),
    ];
    Equal(TimelineMerge.Merge(Inputs(visits: unstated), Oslo).Stays.Single().VisitId, "rond#visit:9", "A visit that states no accuracy gives way to one that does.");
  }

  private static void ClipsAStayWhereARouteLeaves()
  {
    var arrival = Midnight.AddHours(8);
    var start = Midnight.AddHours(12);
    var run = new TimelineWorkout("activity_run", start, start.AddMinutes(40), "2024-06-03T20:00:00Z",
        Enumerable.Range(0, 40).Select(index => At(start.AddMinutes(index), North(Home, index * 150), kind: LocationPointKind.Route)).ToArray());
    var day = TimelineMerge.Merge(Inputs(visits: [Visit("rond#visit:1", arrival, start.AddMinutes(2), Home, accuracy: 10)], workouts: [run]), Oslo);
    Equal(day.Stays.Single().DepartureUtc, start.AddMinutes(1), "The app noticed the departure late; the run shows when the person left.");
  }

  private static void FindsStaysFromPositionsOutsideVisits()
  {
    var positions = new List<LocationPoint>();

    // Evening: 20 minutes still at a friend's, then walking away; a visit covers the morning's stop.
    var friend = new GeoPoint(59.95, 10.8);
    for (var minute = 0; minute <= 20; minute += 2)
    {
      positions.Add(At(Midnight.AddHours(19).AddMinutes(minute), North(friend, minute % 3 * 10), accuracy: 12));
    }

    for (var minute = 22; minute <= 40; minute += 2)
    {
      positions.Add(At(Midnight.AddHours(19).AddMinutes(minute), North(friend, (minute - 20) * 80)));
    }

    // A stop of three minutes is too short to be a stay.
    for (var minute = 0; minute <= 3; minute++)
    {
      positions.Add(At(Midnight.AddHours(21).AddMinutes(minute), North(friend, 5_000)));
    }

    // Late night: still from 23:30 into the next day, cut at midnight.
    for (var minute = 0; minute <= 120; minute += 10)
    {
      positions.Add(At(Midnight.AddHours(23).AddMinutes(30 + minute), Home));
    }

    // A morning stop that a visit already covers.
    for (var minute = 0; minute <= 30; minute += 5)
    {
      positions.Add(At(Midnight.AddHours(9).AddMinutes(minute), North(Home, 2_000)));
    }

    var logger = new SourcePoints("logger", "owntracks", positions, []);
    var day = TimelineMerge.Merge(Inputs([logger], visits: [Visit("v", Midnight.AddHours(9), Midnight.AddHours(9).AddMinutes(30), North(Home, 2_000))]), Oslo);
    var found = day.Stays.Where(stay => stay.FoundFromPositions).OrderBy(stay => stay.ArrivalUtc).ToArray();
    Equal(found.Length, 2, "Twenty minutes within 100 m and the late night are stays; the covered morning, the walk and a stop of three minutes are not.");
    Check(found[0].ArrivalUtc == Midnight.AddHours(19) && found[0].DepartureUtc == Midnight.AddHours(19).AddMinutes(20) && GeoMath.Metres(found[0].Position, friend) < 15,
        "A stay found from positions spans them at their mean position.");
    Check(found[0].AccuracyMetres >= 12 && found[0].OffsetMinutes == 120 && found[0].Sources.SequenceEqual(["logger"]), "It is as precise as its positions and knows its offset and source.");
    Equal(found[1].DepartureUtc, Midnight.AddDays(1), "A stay into the next day is cut at midnight.");
  }

  private static void LinksMovesToStaysAndWorkouts()
  {
    var morning = Visit("rond#visit:1", Midnight.AddHours(6), Midnight.AddHours(8), Home);
    var work = Visit("rond#visit:2", Midnight.AddHours(8).AddMinutes(40), Midnight.AddHours(16), North(Home, 5_000));
    var gym = Visit("google#e9", Midnight.AddHours(17).AddMinutes(5), Midnight.AddHours(18), North(Home, 9_000));
    var ride = new TimelineWorkout("activity_ride", Midnight.AddHours(8).AddMinutes(5), Midnight.AddHours(8).AddMinutes(38), "2024-06-03T20:00:00Z", []);
    TimelineMove[] moves =
    [
        new("rond#move:1", Midnight.AddHours(8), Midnight.AddHours(8).AddMinutes(40), "rond#visit:1", "rond#visit:2", null, null),
        new("google#e8", Midnight.AddHours(16).AddMinutes(10), Midnight.AddHours(17), null, null, North(Home, 5_000), North(Home, 9_000)),
        new("google#e10", Midnight.AddDays(1).AddHours(1), Midnight.AddDays(1).AddHours(2), null, null, null, null),
    ];
    var day = TimelineMerge.Merge(Inputs(visits: [morning, work, gym], workouts: [ride], moves: moves), Oslo);
    var stayOf = day.VisitStays;
    Equal(day.Moves.Count, 2, "Only the moves starting on the day are linked by it.");
    var commute = day.Moves.Single(move => move.MoveId == "rond#move:1");
    Check(commute.FromStayId == stayOf["rond#visit:1"] && commute.ToStayId == stayOf["rond#visit:2"] && commute.ActivityId == "activity_ride",
        "A move naming its visits joins their stays; a workout covering half of it or more is linked.");
    var evening = day.Moves.Single(move => move.MoveId == "google#e8");
    Check(evening.FromStayId == stayOf["rond#visit:2"] && evening.ToStayId == stayOf["google#e9"] && evening.ActivityId is null,
        "A move without visits joins the stays that end and start near its times and ends.");
  }

  private static void TellsTheOffsetsOfTheDay()
  {
    var stated = new SourcePoints("phone", "google_android_timeline",
        [At(Midnight.AddHours(6), Home, kind: LocationPointKind.Path), At(Midnight.AddHours(14), North(Home, 100), kind: LocationPointKind.Path)],
        [new UtcOffsetChange(LocationFiles.UnixSeconds(Midnight.AddHours(5)), 120), new UtcOffsetChange(LocationFiles.UnixSeconds(Midnight.AddHours(12)), 60)]);
    var unstated = new SourcePoints("logger", "gpslogger_csv", [At(Midnight.AddHours(20), North(Home, 200))], []);
    var asked = new List<long>();
    var day = TimelineMerge.Merge(Inputs([stated, unstated]), (_, utc) =>
    {
      asked.Add(utc);
      return 330;
    });
    var dayStart = LocationFiles.StartOf(Day);
    Check(day.Offsets.SequenceEqual([new UtcOffsetChange(dayStart, 120), new UtcOffsetChange(LocationFiles.UnixSeconds(Midnight.AddHours(14)), 60), new UtcOffsetChange(LocationFiles.UnixSeconds(Midnight.AddHours(20)), 330)]),
        "A source's stated offset comes first; where none is stated the zone at the position is asked; the first offset covers the day from its start.");
    Check(asked.SequenceEqual([LocationFiles.UnixSeconds(Midnight.AddHours(20))]), "The zone is asked only where no source states the offset.");
    var visitsOnly = TimelineMerge.Merge(Inputs(visits: [Visit("v", Midnight.AddHours(3), Midnight.AddHours(4), Home, offset: 60)]), Oslo);
    Check(visitsOnly.Offsets.SequenceEqual([new UtcOffsetChange(dayStart, 60)]), "A day without positions takes its visits' offsets.");
  }

  private static void CountsTravelledDistanceWithoutJitter()
  {
    var positions = new List<LocationPoint>();
    var random = new Random(5);
    for (var index = 0; index < 600; index++)
    {
      positions.Add(At(Midnight.AddHours(8).AddSeconds(index * 5), North(Home, random.Next(-8, 9)), accuracy: 10));
    }

    for (var index = 1; index <= 100; index++)
    {
      positions.Add(At(Midnight.AddHours(9).AddSeconds(index * 10), North(Home, index * 50)));
    }

    Near(TimelineMerge.Travelled(positions), 5_000, 60, "Standing still adds nothing; five kilometres walked count as five.");
  }
}
