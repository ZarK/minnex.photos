using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// One workout per real session out of messy logs: copies of a session from several apps and services, their
/// vetoes, the anchor guard, each field from the source a rule chooses, permanent ids, a track file read once by
/// its content, archives of exports, and merges that touch only the days around what changed. Every file is
/// written for the test; a route's position at each moment is known, so copies of one session lie on each other.
/// </summary>
internal static class WorkoutMergeTests
{
  private static readonly DateTime Start = Utc(2024, 6, 1, 8);

  /// <summary>An hour at 11 m/s north, a point every 10 s with heart rate.</summary>
  private static readonly SyntheticRoute Route = new(Start, 59.9, 10.7, 361);

  public static void Run()
  {
    MergesCopiesOfOneSessionFromSeveralApps();
    TakesEachFieldFromTheSourceARuleChooses();
    MergesByOverlapWhatStartsMoreThanTwoMinutesApart();
    KeepsApartWhatTheVetoesSayAreTwoSessions();
    JoinsOnlyByMatchingTheAnchor();
    JoinsBySharedExternalIdsWhateverTheTimes();
    MergesSummaryRowsWithoutMovingTimes();
    ChoosesSportNameAndHeartRateByTheirRules();
    GivesIdsBackToTheSameSessionReadAnew();
    ReadsTheSameContentOnce();
    RemovesContentNoPathHolds();
    CountsTheSourcesOfAWorkoutThatLostOne();
    ReadsContentAgainForANewerReader();
    NamesEachSourceAndTheFieldItGaveInTheWorkoutDetail();
    MergesOnlyTheDaysAroundWhatChanged();
    KeepsTheIdOfAWorkoutOutsideTheDaysMerged();
  }

  private static int files;

  private static WorkoutSource Read(TrackFormat format, byte[] bytes, string name, int offset = 120) =>
      TrackFiles.For(format).Read(new MemoryStream(bytes), new TrackFileContext($"file-{Interlocked.Increment(ref files)}", name, (_, _) => offset)).Sources.Single();

  private static IReadOnlyList<WorkoutSource> ReadAll(TrackFormat format, byte[] bytes, string name, int offset = 120) =>
      TrackFiles.For(format).Read(new MemoryStream(bytes), new TrackFileContext($"file-{Interlocked.Increment(ref files)}", name, (_, _) => offset)).Sources;

  private static IReadOnlyList<Workout> Merge(params WorkoutSource[] sources)
  {
    var next = 0;
    return WorkoutSessions.Merge(sources, new Dictionary<string, string>(), () => $"w{++next}");
  }

  private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

  /// <summary>The same session one kilometre (or <paramref name="metres"/>) east: a different route at the same moments.</summary>
  private static SyntheticRoute East(SyntheticRoute route, double metres) =>
      route with { StartLongitude = route.StartLongitude + (metres / (111_320 * Math.Cos(route.StartLatitude * Math.PI / 180))) };

  private static void MergesCopiesOfOneSessionFromSeveralApps()
  {
    // Garmin Connect's GPX (a point every 10 s) and tapiriik's TCX of the same session a second later.
    var gpx = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(Route, name: "Kollen", creator: "Garmin Connect")), "activity_4242.gpx");
    var tcx = Read(TrackFormat.Tcx, Utf8(SyntheticWorkoutExports.Tcx(Route.From(1, 360))), "2024-06-01_08-00-01_Kollen_Running.tcx");
    var one = Merge(gpx, tcx);
    Check(one.Count == 1 && one[0].Sources.Count == 2, "A GPX and a TCX of one session a second apart are one workout.");
    Equal(one[0].Richest.SourceKey, gpx.SourceKey, "The source with the most positioned points gives the route.");

    // A FIT and a GPX of HealthFit with the same number of points: the device format wins the tie.
    var fit = Read(TrackFormat.Fit, SyntheticWorkoutExports.Fit(Route, new SyntheticFitOptions(Manufacturer: 255)), "2024-06-01-080000-Running-Watch.fit");
    var twin = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(Route, creator: "HealthFit")), "2024-06-01-080000-Running-Watch.gpx");
    var tie = Merge(twin, fit).Single();
    Equal(tie.Richest.SourceKey, fit.SourceKey, "On a tie of points FIT comes before GPX.");

    // Two tapiriik TCX files of one session through two services, typed running and elliptical.
    var viaOne = Read(TrackFormat.Tcx, Utf8(SyntheticWorkoutExports.Tcx(Route, sport: "Running")), "a.tcx");
    var viaTwo = Read(TrackFormat.Tcx, Utf8(SyntheticWorkoutExports.Tcx(Route, sport: "Other")), "2024-06-01_08-00-00_Gym_Elliptical.tcx");
    Check(viaOne.Numbers.Sport == "running" && viaTwo.Numbers.Sport == "elliptical", "The two services name the sport differently.");
    Equal(Merge(viaOne, viaTwo).Count, 1, "Sources with the same span are one recording whatever their sports say.");
  }

  private static void TakesEachFieldFromTheSourceARuleChooses()
  {
    // HealthFit's FIT: the watch's totals, heart rate at every point, the recorded offset; a point every 10 s.
    var fit = Read(TrackFormat.Fit, SyntheticWorkoutExports.Fit(Route, new SyntheticFitOptions(Manufacturer: 255, LocalOffsetMinutes: 120, TotalDistanceMetres: 39_500,
        TotalAscentMetres: 212, Calories: 777, AverageHeartRate: 138, MaximumHeartRate: 150)), "2024-06-01-080000-Running-Watch.fit", offset: 60);
    // HealthFit's GPX of the same session: a point every 5 s, no heart rate.
    var dense = new SyntheticRoute(Start, Route.StartLatitude, Route.StartLongitude, 721, StepSeconds: 5, DegreesPerStep: 0.0005, HeartRate: null);
    var gpx = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(dense, name: "Running", creator: "HealthFit")), "2024-06-01-080000-Running-Watch.gpx", offset: 60);
    var workout = Merge(gpx, fit).Single();
    var provenance = workout.Provenance;
    Check(workout.Richest.SourceKey == gpx.SourceKey && workout.Numbers.FullRoute.Count == 721, "The GPX, with more positioned points, gives the route and the times.");
    Check(workout.Numbers.DistanceMetres == 39_500 && provenance["distance"] == new FieldChoice(fit.SourceKey, "stated"), "The distance the recorder states wins over the route.");
    Check(workout.Numbers.AscentMetres == 212 && provenance["ascent"].Rule == "stated", "The ascent the recorder states (barometric) wins.");
    Check(workout.Numbers.HeartRateAverage == 138 && workout.Numbers.HeartRateMaximum == 150 && provenance["heartRate"] == new FieldChoice(fit.SourceKey, "stated_with_readings"), "The source whose readings cover the workout gives its stated heart rate.");
    Check(workout.EnergyKcal == 777 && provenance["energy"].SourceKey == fit.SourceKey, "The recorder's energy is the workout's.");
    Check(workout.OffsetMinutes == 120 && provenance["offset"] == new FieldChoice(fit.SourceKey, "recorded"), "The recorded offset wins over the import's estimate.");
    Check(workout.Numbers.FullRoute.All(point => point.HeartRate is not null) && provenance["routeHeartRate"].SourceKey == fit.SourceKey, "The route's points take the FIT's heart rate by time.");
    Check(workout.Numbers.FullRoute[1].HeartRate == workout.Numbers.FullRoute[0].HeartRate && workout.Numbers.FullRoute[2].HeartRate == 131, "Each route point takes the reading nearest to it in time.");
    Check(workout.Numbers.SimplifiedRoute.All(point => point.HeartRate is not null), "The simplified route carries the heart rate too.");
    Check(provenance["route"] == new FieldChoice(gpx.SourceKey, "most_points") && provenance["times"].Rule == "route", "The provenance names each field's source and rule.");

    // tapiriik's TCX of the same session, a point every 5 s with its laps' energy: it gives the route, but the
    // recorder's energy wins over it.
    var laps = Read(TrackFormat.Tcx, Utf8(SyntheticWorkoutExports.Tcx(dense)), "2024-06-01_08-00-00_Running.tcx", offset: 60);
    var withLaps = Merge(laps, fit).Single();
    Check(withLaps.Richest.SourceKey == laps.SourceKey && laps.EnergyKcal is > 0 && laps.EnergyKcal != 777, "The TCX, with more positioned points and its own energy, gives the route.");
    Check(withLaps.EnergyKcal == 777 && withLaps.Provenance["energy"] == new FieldChoice(fit.SourceKey, "stated"), "The recorder's energy wins over the energy of the route's source.");
  }

  private static void MergesByOverlapWhatStartsMoreThanTwoMinutesApart()
  {
    var first = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(Route)), "first.gpx");
    var later = Read(TrackFormat.Tcx, Utf8(SyntheticWorkoutExports.Tcx(Route.From(150, 346))), "later.tcx");
    Equal(WorkoutSessions.Rank(later, first), 2, "Starts 150 s apart overlapping by more than 60% match by overlap.");
    Equal(Merge(first, later).Count, 1, "The same route started more than two minutes later is one workout.");

    var short1 = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(Route with { Points = 31 })), "short.gpx");
    var short2 = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(Route.From(150, 31))), "short2.gpx");
    Check(WorkoutSessions.Rank(short2, short1) is null, "Five-minute sources 150 s apart overlap by less than 60%: no match.");
  }

  private static void KeepsApartWhatTheVetoesSayAreTwoSessions()
  {
    var run = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(Route)), "run.gpx");

    // Overlapping in time on a route a kilometre away.
    var away = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(East(Route, 1_000).From(150, 300))), "away.gpx");
    Check(WorkoutSessions.Rank(away, run) == 2 && WorkoutSessions.MedianRouteApartMetres(away, run) is > 900 and < 1_100, "It overlaps enough, a kilometre away.");
    Equal(Merge(run, away).Count, 2, "Routes more than 200 m apart are two sessions.");

    // 100 m apart: one session when it starts within 120 s, two when it matches only by overlap.
    var near = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(East(Route, 100).From(60, 300))), "near.gpx");
    Equal(Merge(run, near).Count, 1, "Routes 50 to 200 m apart are one session when they start within 120 s.");
    var nearLater = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(East(Route, 100).From(150, 300))), "near-later.gpx");
    Equal(Merge(run, nearLater).Count, 2, "Routes 50 to 200 m apart are two sessions when they start more than 120 s apart.");

    // One device's two recordings 90 s apart.
    var first = Read(TrackFormat.Fit, SyntheticWorkoutExports.Fit(Route with { Points = 10 }, new SyntheticFitOptions(Sport: 1, SubSport: 1, Serial: 77, TimeCreated: Start)), "one.fit");
    var second = Read(TrackFormat.Fit, SyntheticWorkoutExports.Fit(Route.From(90, 120), new SyntheticFitOptions(Sport: 1, SubSport: 1, Serial: 77, TimeCreated: Start.AddSeconds(90))), "two.fit");
    Equal(Merge(first, second).Count, 2, "The same device's two recordings are two sessions.");
    var other = Read(TrackFormat.Fit, SyntheticWorkoutExports.Fit(Route.From(90, 120), new SyntheticFitOptions(Sport: 1, SubSport: 1, Serial: 78, TimeCreated: Start.AddSeconds(90))), "three.fit");
    Equal(Merge(first, other).Count, 1, "Another device's recording of the time is the same session.");

    // Two services' TCX copies of one watch's recording, one writing the activity's id with milliseconds.
    var plain = SyntheticWorkoutExports.Tcx(Route, device: "Forerunner 935", unitId: "3912345678");
    var withMilliseconds = plain.Replace("<Id>2024-06-01T08:00:00Z</Id>", "<Id>2024-06-01T08:00:00.000Z</Id>", StringComparison.Ordinal);
    Check(withMilliseconds != plain, "The second copy writes its id with milliseconds.");
    var copyOne = Read(TrackFormat.Tcx, Utf8(plain), "copy-one.tcx");
    var copyTwo = Read(TrackFormat.Tcx, Utf8(withMilliseconds), "copy-two.tcx");
    Equal(Merge(copyOne, copyTwo).Count, 1, "Copies of one recording are one session however their files write its id.");

    // A walk the phone detected and an interval class that overlap by two thirds.
    var walk = ReadAll(TrackFormat.SummaryCsv, Utf8(SyntheticWorkoutExports.GyroscopeCsv("workouts", [new("w1", Start, Start.AddMinutes(30), "healthkit", Type: "Walking")])), "someone-workouts-export.csv").Single();
    var intervals = Read(TrackFormat.Fit, SyntheticWorkoutExports.Fit(new SyntheticRoute(Start.AddMinutes(10), 59.9, 10.7, 181), new SyntheticFitOptions(Sport: 62, Positions: false)), "hiit.fit");
    Check(WorkoutSessions.Rank(walk, intervals) == 2, "They would match by overlap.");
    Equal(Merge(walk, intervals).Count, 2, "Sports of different families are two sessions.");

    // Two workouts of one export by one recorder, and a copy of one of them by another app.
    WorkoutSource Record(string key, string app, DateTime start) =>
        new(key, TrackFormat.Health, "Running", app, WorkoutSummarizer.Summarize(new ParsedTrack(TrackFormat.Health, "Running", "Running", [], StatedStartUtc: start, StatedEndUtc: start.AddMinutes(40)), "export")!, 120)
        {
          Traits = new SourceTraits("export-file", SourceOrigin.Record),
        };
    var watch = Record("export-file#1", "Apple Watch", Start);
    var watchAgain = Record("export-file#2", "Apple Watch", Start.AddSeconds(30));
    var strava = Record("export-file#3", "Strava", Start.AddSeconds(20));
    Equal(Merge(watch, watchAgain).Count, 2, "One recorder's two workouts in one export are two sessions.");
    Equal(Merge(watch, strava).Count, 1, "Another app's copy of the session in the same export is the same session.");
  }

  private static void JoinsOnlyByMatchingTheAnchor()
  {
    // Five-minute recordings: B starts 100 s after A, C 100 s after B. C matches B, not A.
    var part = Route with { Points = 31 };
    var a = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(part)), "a.gpx");
    var b = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(Route.From(100, 31))), "b.gpx");
    var c = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(Route.From(200, 31))), "c.gpx");
    Check(WorkoutSessions.Rank(c, b) == 1 && WorkoutSessions.Rank(c, a) is null, "C matches B but not A.");
    var merged = Merge(a, b, c);
    Check(merged.Count == 2 && merged[0].Sources.Count == 2 && merged[1].Sources.Single().SourceKey == c.SourceKey, "A chain of near matches does not grow one session: C stands alone.");
  }

  private static void JoinsBySharedExternalIdsWhateverTheTimes()
  {
    // A workout of Minnex Health an hour off (a local time taken for UTC) and its recording share the id of the workout.
    var record = HealthWorkoutReader.Source(
        (JsonObject)JsonNode.Parse($$"""{"entityId":"99","sport":"running","name":"Up the hill","startUtc":"{{Start.AddHours(1):yyyy-MM-dd'T'HH:mm:ss'Z'}}","endUtc":"{{Start.AddHours(2):yyyy-MM-dd'T'HH:mm:ss'Z'}}","utcOffsetMin":120}""")!,
        null,
        "health-key")!;
    var recording = Read(TrackFormat.Fit, SyntheticWorkoutExports.Fit(Route), "99.fit");
    recording = recording with { Traits = recording.Traits with { ExternalIds = [HealthWorkoutReader.ExternalIdOf("99")] } };
    var merged = Merge(record, recording);
    Check(merged.Count == 1 && merged[0].Richest.SourceKey == recording.SourceKey, "A record and its recording are one workout, with the recording's times.");
    Equal(merged[0].StartUtc, Start, "The record never moves the recording's times.");
  }

  private static void MergesSummaryRowsWithoutMovingTimes()
  {
    var run = Read(TrackFormat.Fit, SyntheticWorkoutExports.Fit(Route, new SyntheticFitOptions(Manufacturer: 255)), "run.fit");
    var rows = ReadAll(TrackFormat.SummaryCsv, Utf8(SyntheticWorkoutExports.GyroscopeCsv("running",
    [
        new("r1", Start.AddSeconds(40), Start.AddMinutes(61), "healthkit", Metres: 30_000),
        new("r2", Utc(2024, 6, 5, 17), Utc(2024, 6, 5, 17, 40), "healthkit", Metres: 8_000),
        new("r3", Utc(2024, 6, 5, 17, 7), Utc(2024, 6, 5, 17, 47), "strava", Metres: 8_100),
        new("r4", Utc(2024, 6, 9, 6), Utc(2024, 6, 9, 6, 30), "healthkit", Metres: 5_000),
    ])), "someone-running-export.csv");
    var workouts = Merge([run, .. rows]);
    Equal(workouts.Count, 3, "The row within 120 s joins the recording; the HealthKit and Strava rows 7 minutes apart are one; the lone row stands alone.");
    var withRun = workouts.Single(workout => workout.Sources.Contains(run));
    Check(withRun.StartUtc == Start && withRun.Sources.Count == 2, "The row joins the recording and never moves its times.");
    Check(withRun.Numbers.DistanceMetres is > 39_000 and < 41_000 && withRun.Provenance["distance"].SourceKey == run.SourceKey, "The recording's distance wins over the row's rough metres.");
    var twins = workouts.Single(workout => workout.Sources.Count == 2 && !workout.Sources.Contains(run));
    Check(twins.Sources.All(source => source.IsSummary) && twins.StartUtc == Utc(2024, 6, 5, 17), "Two services' rows of one session are one workout with the first row's times.");
  }

  private static void ChoosesSportNameAndHeartRateByTheirRules()
  {
    var hike = Read(TrackFormat.Fit, SyntheticWorkoutExports.Fit(Route, new SyntheticFitOptions(Sport: 17)), "hike.fit");
    var walk = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(Route, name: "Walk in the woods", sport: "walking")), "walk.gpx");
    var sport = Merge(walk, hike).Single();
    Check(sport.Numbers.Sport == "hiking" && sport.Provenance["sport"] == new FieldChoice(hike.SourceKey, "structured"), "The most specific structured sport wins: hiking over walking.");
    var trail = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(Route, name: "Trail run", sport: "")), "trail.gpx");
    var running = Read(TrackFormat.Fit, SyntheticWorkoutExports.Fit(Route, new SyntheticFitOptions(Sport: 1)), "running.fit");
    Check(trail.Numbers.Sport == "trail running" && !trail.Traits.SportStructured, "Free text names trail running.");
    Equal(Merge(trail, running).Single().Numbers.Sport, "running", "A structured sport wins over one found in free text.");
    Equal(Merge(trail, running).Single().Name, "Trail run", "A name the app wrote wins over a file's name.");

    // A health store's workout states heart rate without readings; a GPX of the session has none.
    WorkoutSource Stated(int average, int maximum) =>
        new("hae", TrackFormat.Health, "Outdoor Run", "Apple Watch",
            WorkoutSummarizer.Summarize(new ParsedTrack(TrackFormat.Health, "Outdoor Run", "running", [], StatedStartUtc: Start, StatedEndUtc: Route.EndUtc,
                Session: new TrackSessionTotals(Start, AverageHeartRate: average, MaximumHeartRate: maximum)), "hae")!, 120)
        {
          Traits = new SourceTraits("hae", SourceOrigin.Record) { Stated = new StatedNumbers(HeartRateAverage: average, HeartRateMaximum: maximum) },
        };
    var plain = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(Route with { HeartRate = null })), "plain.gpx");
    var stated = Merge(plain, Stated(151, 179)).Single();
    Check(stated.Numbers.HeartRateAverage == 151 && stated.Numbers.HeartRateMaximum == 179 && stated.Provenance["heartRate"].Rule == "stated", "Without readings that cover the workout, any stated heart rate is used.");

    // Readings that cover a tenth of the workout: without a stated value they are used.
    var patchy = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(Route with { HeartRate = null }).Replace("</ele><time>2024-06-01T08:00:00Z", "</ele><extensions><hr>140</hr></extensions><time>2024-06-01T08:00:00Z", StringComparison.Ordinal)), "patchy.gpx");
    var readings = Merge(patchy).Single();
    Check(readings.Numbers.HeartRateAverage == 140 && readings.Provenance["heartRate"].Rule == "readings", "Readings that cover little still give the heart rate when nothing is stated.");
  }

  private static void GivesIdsBackToTheSameSessionReadAnew()
  {
    var gpx = Read(TrackFormat.Gpx, Utf8(SyntheticTracks.Gpx(Route)), "run.gpx");
    var hae = Read(TrackFormat.Fit, SyntheticWorkoutExports.Fit(Route.From(5, 300)), "copy.fit");
    var ids = new Queue<string>(["new-1", "new-2", "new-3"]);
    var first = WorkoutSessions.Merge([gpx, hae], new Dictionary<string, string> { [gpx.SourceKey] = "kept", [hae.SourceKey] = "other" }, ids.Dequeue);
    Equal(first.Single().Id, "kept", "Of two prior ids held by as many sources, the first in ordinal order is kept.");

    // A source whose external id names a workout takes that workout's id.
    var withId = gpx with { Traits = gpx.Traits with { ExternalIds = ["healthkit:abc"] } };
    var named = WorkoutSessions.Merge([withId], new Dictionary<string, string>(), ids.Dequeue, new Dictionary<string, string> { ["healthkit:abc"] = "from-external-id" });
    Equal(named.Single().Id, "from-external-id", "The external-id map gives the workout's id.");

    // A stored workout no source names any more gives its id to the same session read from a new file.
    var stored = new StoredWorkoutSpan("retired", Start.AddSeconds(3), Route.EndUtc, "running");
    var reread = WorkoutSessions.Merge([gpx], new Dictionary<string, string>(), ids.Dequeue, stored: [stored]);
    Equal(reread.Single().Id, "retired", "The same session read anew keeps the id.");
    var elsewhere = WorkoutSessions.Merge([gpx], new Dictionary<string, string>(), () => "fresh", stored: [new StoredWorkoutSpan("retired", Start.AddHours(3), Start.AddHours(4), "running")]);
    Equal(elsewhere.Single().Id, "fresh", "A stored workout of another time keeps its id to itself.");
  }

  private static void ReadsTheSameContentOnce()
  {
    using var library = new StoryTestLibrary();
    var bytes = Utf8(SyntheticTracks.Gpx(Route));
    var one = Path.Combine(library.TrackFolder, "phone", "run.gpx");
    var two = Path.Combine(library.TrackFolder, "backup", "copy of run.gpx");
    Directory.CreateDirectory(Path.GetDirectoryName(one)!);
    Directory.CreateDirectory(Path.GetDirectoryName(two)!);
    File.WriteAllBytes(one, bytes);
    File.WriteAllBytes(two, bytes);
    library.RunOnFiles(new ReadTracksStageExecutor(), [one], OsloJob());
    var readAt = library.Scalar<string>("SELECT read_at FROM track_files;");
    var second = library.RunOnFiles(new ReadTracksStageExecutor(() => DateTimeOffset.UtcNow.AddHours(1)), [two], OsloJob());
    Check(second.Single().Result.Success, "The copy's item succeeds.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_file_paths;"), 2L, "Both paths are recorded.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_files;"), 1L, "The same bytes are one track file.");
    Equal(library.Scalar<string>("SELECT read_at FROM track_files;"), readAt, "The copy is not read again.");
    Equal(library.ContentKeyOf(one), library.ContentKeyOf(two), "Both paths hold one content.");
    Check(library.ContentKeyOf(one)!.StartsWith("track_file_", StringComparison.Ordinal) && library.ContentKeyOf(one)!.Length == "track_file_".Length + 64, "The key is the SHA-256 of the bytes.");
    Equal(library.ContentKeyOf(one), "track_file_" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), "A file read alone is keyed by the SHA-256 of its bytes alone.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_sources;"), 1L, "One source.");
    library.RunOnFiles(new MergeWorkoutsStageExecutor(), [one, two]);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 1L, "One workout.");
  }

  private static void RemovesContentNoPathHolds()
  {
    using var library = new StoryTestLibrary();
    var path = Path.Combine(library.TrackFolder, "run.gpx");
    var copy = Path.Combine(library.TrackFolder, "old", "run.gpx");
    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
    File.WriteAllText(path, SyntheticTracks.Gpx(Route));
    File.WriteAllText(copy, SyntheticTracks.Gpx(Route));
    library.RunOnFiles(new ReadTracksStageExecutor(), [path, copy], OsloJob());
    library.RunOnFiles(new MergeWorkoutsStageExecutor(), [path, copy]);
    var id = library.Scalar<string>("SELECT id FROM activities;");
    var before = library.ContentKeyOf(path);

    // The file changes at one path: its old content stays, for the other path holds it too.
    File.WriteAllText(path, SyntheticTracks.Gpx(Route with { Points = 300 }));
    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
    library.RunOnFiles(new ReadTracksStageExecutor(), [path], OsloJob());
    Check(library.ContentKeyOf(path) != before && library.Scalar<long>("SELECT COUNT(*) FROM activity_sources WHERE file_key = $key;", ("$key", before)) == 1, "Content another path holds stays.");

    // The copy changes too: nothing holds the old content, which goes with its source.
    File.WriteAllText(copy, SyntheticTracks.Gpx(Route with { Points = 300 }));
    File.SetLastWriteTimeUtc(copy, DateTime.UtcNow.AddMinutes(1));
    library.RunOnFiles(new ReadTracksStageExecutor(), [copy], OsloJob());
    Check(library.Scalar<long>("SELECT COUNT(*) FROM track_files WHERE file_key = $key;", ("$key", before)) == 0 && library.Scalar<long>("SELECT COUNT(*) FROM activity_sources WHERE file_key = $key;", ("$key", before)) == 0, "Content no path holds goes, with its source.");
    library.RunOnFiles(new MergeWorkoutsStageExecutor(), [path, copy]);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 1L, "The session is one workout.");
    Equal(library.Scalar<string>("SELECT id FROM activities;"), id, "It keeps its id: the stored workout that lost its source is the same session.");
    Equal(library.Scalar<long>("SELECT point_count FROM activities;"), 300L, "It has the new content's numbers.");

    var broken = Path.Combine(library.TrackFolder, "broken.gpx");
    File.WriteAllText(broken, "<gpx><trk><trkseg><trkpt lat=\"60\"");
    library.RunOnFiles(new ReadTracksStageExecutor(), [broken], OsloJob());
    Equal(library.ReadStateOf(broken), "failed", "A file that cannot be read is recorded as failed.");
    var again = library.RunOnFiles(new ReadTracksStageExecutor(), [broken], OsloJob());
    Check(!again.Single().Result.Success, "A failed content is read again on the next import.");
  }

  private static void CountsTheSourcesOfAWorkoutThatLostOne()
  {
    using var library = new StoryTestLibrary();
    var one = Path.Combine(library.TrackFolder, "one.gpx");
    var two = Path.Combine(library.TrackFolder, "two.gpx");
    File.WriteAllText(one, SyntheticTracks.Gpx(Route, creator: "App One"));
    File.WriteAllText(two, SyntheticTracks.Gpx(Route, creator: "App Two"));
    library.RunOnFiles(new ReadTracksStageExecutor(), [one, two], OsloJob());
    library.RunOnFiles(new MergeWorkoutsStageExecutor(), [one, two]);
    Equal(library.Scalar<long>("SELECT source_count FROM activities;"), 2L, "Two copies of one session are one workout of two sources.");

    // The copy that gives the workout no field changes into another day's workout: the June workout keeps its
    // values but has one source less.
    var richest = library.Scalar<string>("SELECT richest_source_key FROM activities;");
    var other = library.ContentKeyOf(one) == richest ? two : one;
    File.WriteAllText(other, SyntheticTracks.Gpx(Route with { StartUtc = Utc(2024, 9, 1, 8) }, creator: "App Two"));
    File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddMinutes(1));
    library.RunOnFiles(new ReadTracksStageExecutor(), [other], OsloJob(), jobId: "job_changed");
    library.RunOnFiles(new MergeWorkoutsStageExecutor(), [other], jobId: "job_changed");
    Equal(library.Scalar<long>("SELECT source_count FROM activities WHERE local_date = '2024-06-01';"), 1L, "The workout that lost a source counts the sources it keeps.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities a WHERE a.source_count <> (SELECT COUNT(*) FROM activity_sources s WHERE s.activity_id = a.id);"), 0L, "No workout is left to merge again.");
  }

  private static void ReadsContentAgainForANewerReader()
  {
    using var library = new StoryTestLibrary();
    var path = Path.Combine(library.TrackFolder, "run.gpx");
    File.WriteAllText(path, SyntheticTracks.Gpx(Route));
    library.RunOnFiles(new ReadTracksStageExecutor(), [path], OsloJob());
    var readAt = library.Scalar<string>("SELECT read_at FROM track_files;");
    library.RunOnFiles(new ReadTracksStageExecutor(() => DateTimeOffset.UtcNow.AddHours(1)), [path], OsloJob());
    Equal(library.Scalar<string>("SELECT read_at FROM track_files;"), readAt, "An unchanged path is not read again.");
    library.Execute("UPDATE track_files SET reader_version = reader_version - 1;");
    library.RunOnFiles(new ReadTracksStageExecutor(() => DateTimeOffset.UtcNow.AddHours(2)), [path], OsloJob());
    Check(library.Scalar<string>("SELECT read_at FROM track_files;") != readAt && library.Scalar<long>("SELECT reader_version FROM track_files;") == ReadTracksStageExecutor.ReaderVersion, "Content an older reader read is read again.");
  }

  private static void NamesEachSourceAndTheFieldItGaveInTheWorkoutDetail()
  {
    using var library = new StoryTestLibrary();
    var fit = Path.Combine(library.TrackFolder, "run.fit");
    var gpx = Path.Combine(library.TrackFolder, "run.gpx");
    File.WriteAllBytes(fit, SyntheticWorkoutExports.Fit(Route));
    File.WriteAllText(gpx, SyntheticTracks.Gpx(Route.From(2, 359), name: "Kollen loop"));
    library.RunOnFiles(new ReadTracksStageExecutor(), [fit, gpx], OsloJob());
    library.RunOnFiles(new MergeWorkoutsStageExecutor(), [fit, gpx]);
    var detail = new StoryQueries(library.Path).Activity(library.Scalar<string>("SELECT id FROM activities;"))!;
    Check(detail["provenance"]!["name"] is not null && detail["provenance"]!["route"] is not null, "The workout says which source gave each field.");
    var sources = detail["sources"]!.AsArray();
    Check(sources.Count == 2 && sources.Any(source => source!["origin"]!.GetValue<string>() == "device"), "Each source says where it comes from.");
  }

  private static void MergesOnlyTheDaysAroundWhatChanged()
  {
    // The days merged again: a day on each side of each changed span, spans whose days meet joined.
    var windows = MergeWorkoutsStageExecutor.Windows(
    [
        (Utc(2024, 9, 1, 8), Utc(2024, 9, 1, 9)),
        (Start, Start.AddHours(1)),
        (Start.AddHours(30), Start.AddHours(31)),
    ]);
    Check(
        windows.SequenceEqual([(Start.AddDays(-1), Start.AddHours(31).AddDays(1)), (Utc(2024, 8, 31, 8), Utc(2024, 9, 2, 9))]),
        "Each changed span is merged again with a day on each side; spans a day or less apart share one window.");

    using var library = new StoryTestLibrary();
    var early = Path.Combine(library.TrackFolder, "early.gpx");
    var late = Path.Combine(library.TrackFolder, "late.gpx");
    File.WriteAllText(early, SyntheticTracks.Gpx(Route));
    File.WriteAllText(late, SyntheticTracks.Gpx(Route with { StartUtc = Utc(2024, 9, 1, 8) }));
    var merge = new MergeWorkoutsStageExecutor(utcNow: () => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    library.RunOnFiles(new ReadTracksStageExecutor(), [early, late], OsloJob());
    library.RunOnFiles(merge, [early, late]);
    var photo = library.AddItem("2024-09-01T10:30:00", camera: "Phone");
    library.RunOnItems(new LinkWorkoutsStageExecutor(utcNow: () => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)), [photo]);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_links;"), 1L, "The photo is linked to the September workout.");
    var junePhoto = library.AddItem("2024-06-01T10:15:00", camera: "Phone");

    // A copy of the June session arrives: only June is merged again.
    var copy = Path.Combine(library.TrackFolder, "copy.tcx");
    File.WriteAllText(copy, SyntheticWorkoutExports.Tcx(Route.From(2, 359)));
    library.RunOnFiles(new ReadTracksStageExecutor(), [copy], OsloJob());
    var later = new MergeWorkoutsStageExecutor(utcNow: () => new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
    library.RunOnFiles(later, [copy]);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 2L, "The copy joins the June workout.");
    Equal(library.Scalar<long>("SELECT source_count FROM activities WHERE local_date = '2024-06-01';"), 2L, "June's workout has both copies.");
    Check(library.Scalar<string>("SELECT updated_at FROM activities WHERE local_date = '2024-09-01';").StartsWith("2026-01-01", StringComparison.Ordinal), "September's workout is not written again.");
    Check(library.Scalar<string>("SELECT updated_at FROM activity_links WHERE minnex_item_id = $id;", ("$id", photo)).StartsWith("2026-01-01", StringComparison.Ordinal), "The September photo's link is not written again.");
    Equal(library.Scalar<string>("SELECT activity_id FROM activity_links WHERE minnex_item_id = $id;", ("$id", junePhoto)), library.Scalar<string>("SELECT id FROM activities WHERE local_date = '2024-06-01';"), "The merge links the photos around the workout it changed.");

    // Another import of the unchanged files reads nothing, and its merge looks at nothing it did not read.
    library.Execute("UPDATE activities SET name = 'tampered' WHERE local_date = '2024-09-01';");
    library.RunOnFiles(new ReadTracksStageExecutor(), [early, late, copy], OsloJob(), jobId: "job_again");
    library.RunOnFiles(later, [early, late, copy], jobId: "job_again");
    Equal(library.Scalar<string>("SELECT name FROM activities WHERE local_date = '2024-09-01';"), "tampered", "A merge in a job that read no file merges nothing again.");
    library.RunOnFiles(later, [late]);
    Check(library.Scalar<string>("SELECT name FROM activities WHERE local_date = '2024-09-01';") != "tampered", "The job that read the file merges its days again.");
  }

  private static void KeepsTheIdOfAWorkoutOutsideTheDaysMerged()
  {
    // Two recordings months apart whose files carry the same device and recording ids (a device whose clock was
    // reset): the later one, merged in its own days, never takes the id of the workout the earlier one holds.
    using var library = new StoryTestLibrary();
    var june = Path.Combine(library.TrackFolder, "june.fit");
    var september = Path.Combine(library.TrackFolder, "september.fit");
    var options = new SyntheticFitOptions(Serial: 4242, TimeCreated: Start);
    File.WriteAllBytes(june, SyntheticWorkoutExports.Fit(Route, options));
    library.RunOnFiles(new ReadTracksStageExecutor(), [june], OsloJob());
    library.RunOnFiles(new MergeWorkoutsStageExecutor(), [june]);
    var juneId = library.Scalar<string>("SELECT id FROM activities;");
    Equal(library.Scalar<string>("SELECT activity_id FROM activity_external_ids;"), juneId, "The recording's id names the June workout.");

    File.WriteAllBytes(september, SyntheticWorkoutExports.Fit(Route with { StartUtc = Utc(2024, 9, 1, 8) }, options));
    library.RunOnFiles(new ReadTracksStageExecutor(), [september], OsloJob(), jobId: "job_september");
    library.RunOnFiles(new MergeWorkoutsStageExecutor(), [september], jobId: "job_september");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 2L, "Each recording is a workout of its own.");
    Equal(library.Scalar<string>("SELECT id FROM activities WHERE local_date = '2024-06-01';"), juneId, "The June workout keeps its id.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_sources s JOIN activities a ON a.id = s.activity_id WHERE substr(s.start_utc, 1, 10) = substr(a.start_utc, 1, 10);"), 2L, "Each source is placed in the workout of its own day.");
  }

  private static JsonElement OsloJob() => JsonSerializer.SerializeToElement(new { timeZone = "Europe/Oslo" });
}
