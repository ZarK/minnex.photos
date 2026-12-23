using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// Workouts from Minnex Health, against a Health that is a local server answering the capabilities Photos asks for:
/// a workout and its route become one workout source, a workout that did not change is not read again, a workout Health
/// no longer has goes with its sources, Health that does not run loses nothing, a Health workout and a recording of the
/// same session are one workout, and the workouts come in as small jobs, page by page.
/// </summary>
internal static class HealthWorkoutTests
{
  private static readonly DateTime Start = Utc(2024, 6, 1, 8);

  /// <summary>An hour at 11 m/s north, a point every 10 s with heart rate.</summary>
  private static readonly SyntheticRoute Route = new(Start, 59.9, 10.7, 361);

  public static async Task RunAsync()
  {
    MapsAWorkoutAndItsRouteToASource();
    await ReadsAWorkoutOnceUntilItChangesAsync();
    await RemovesAWorkoutHealthNoLongerHasAsync();
    await KeepsWhatWasReadWhileHealthDoesNotRunAsync();
    await MakesOneWorkoutOfHealthAndARecordingAsync();
    await BringsTheWorkoutsInAsSmallJobsAsync();
    await BacksOffFromWorkoutsThatKeepFailingAsync();
    await RemovesNothingOnAListingThatCannotBeTrustedAsync();
    await EstimatesTheOffsetOfAWorkoutThatRecordsNoneAsync();
    OpensALibraryOfRetiredFormatsAndMergesCleanly();
  }

  private static void MapsAWorkoutAndItsRouteToASource()
  {
    var source = HealthWorkoutReader.Source(FakeHealth.Workout("w1", Route), FakeHealth.RouteOf(Route), "track_file_x")!;
    Equal(source.Format, TrackFormat.Health, "The source is a Health workout.");
    Equal(source.OffsetMinutes, 120, "The offset is the one Health records for the workout.");
    Equal(source.Traits.OffsetSource, OffsetSource.Recorded, "It counts as recorded.");
    Equal(source.Traits.Origin, SourceOrigin.Record, "A workout of Health is a record with the device's own numbers.");
    Equal(source.Numbers.Sport, "running", "The sport is Health's sport through the sport mapping.");
    Equal(source.EnergyKcal, 512, "The energy is the active energy.");
    Equal(source.Numbers.StartUtc, Start, "The span is the workout's own.");
    Equal(source.Numbers.EndUtc, Start.AddHours(1), "It ends when the workout ends.");
    Equal(source.Traits.Stated.DistanceMetres, 40_000, "The distance Health states is kept as stated.");
    Equal(source.Traits.Stated.HeartRateAverage, 145, "So is the heart rate.");
    Equal(source.Numbers.FullRoute.Count, 361, "Every point of the route is kept.");
    Check(source.Traits.ExternalIds.SequenceEqual(["health:w1"]), "Health's id of the workout is an id other exports of the session can carry.");
    Equal(source.AppLabel, "Apple Watch", "The recorder is the app or device Health names.");

    // A value that was not recorded stays empty in the route.
    var bare = FakeHealth.RouteOf(Route, elevation: false, heartRate: false);
    var points = HealthWorkoutReader.Source(FakeHealth.Workout("w1", Route), bare, "track_file_y")!.Numbers.FullRoute;
    Check(points.All(point => point.Elevation is null && point.HeartRate is null), "A missing height and heart rate stay null.");
    Check(points[1].MetresAlong is >= 110 and <= 112, "The distance along the route is worked out from its positions.");

    var without = FakeHealth.Workout("w2", Route);
    without["hasRoute"] = false;
    var noRoute = HealthWorkoutReader.Source(without, null, "track_file_z")!;
    Check(!noRoute.Numbers.HasRoute && noRoute.Numbers.StartUtc == Start, "A workout without a route still has its span.");
    Check(HealthWorkoutReader.Source(new JsonObject { ["entityId"] = "w3" }, null, "track_file_w") is null, "A workout without a start and end gives no source.");
  }

  private static async Task ReadsAWorkoutOnceUntilItChangesAsync()
  {
    using var library = new StoryTestLibrary();
    await using var health = new FakeHealth(library.Root);
    health.Workouts.Add(FakeHealth.Workout("w1", Route));
    health.Routes["w1"] = FakeHealth.RouteOf(Route);
    using var link = new HealthLink(health.Apps);
    var reader = new ReadTracksStageExecutor(health: link);
    var path = HealthWorkoutRef.PathOf("w1");

    var first = library.RunOnFiles(reader, [path], OsloJob());
    Check(first.Single().Result.Success, "The workout is read.");
    Equal(library.ReadStateOf(path), "read", "It is recorded as read.");
    Equal(library.Scalar<string>("SELECT format FROM track_files;"), "health", "Its format is Health.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_sources;"), 1L, "It gives one source.");
    Equal(library.Scalar<long>("SELECT utc_offset_minutes FROM activity_sources;"), 120L, "The source has Health's offset.");
    Equal(health.Asked("routes.get"), 1, "The route was asked for once.");
    var readAt = library.Scalar<string>("SELECT read_at FROM track_files;");

    library.RunOnFiles(new ReadTracksStageExecutor(() => DateTimeOffset.UtcNow.AddHours(1), health: link), [path], OsloJob());
    Equal(health.Asked("routes.get"), 1, "A workout that did not change does not ask for its route again.");
    Equal(library.Scalar<string>("SELECT read_at FROM track_files;"), readAt, "It is not read again.");

    // The part of a workout that changes by itself is no change.
    health.Workouts[0]["awayKm"] = 12.5;
    library.RunOnFiles(reader, [path], OsloJob());
    Equal(health.Asked("routes.get"), 1, "How far from home the workout was is not part of what was read.");

    var before = library.ContentKeyOf(path);
    health.Workouts[0]["name"] = "Kollen";
    library.RunOnFiles(new ReadTracksStageExecutor(() => DateTimeOffset.UtcNow.AddHours(2), health: link), [path], OsloJob());
    Check(library.ContentKeyOf(path) != before, "A workout that changed is another content.");
    Equal(health.Asked("routes.get"), 2, "Its route is asked for again.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_files;"), 1L, "The old content is gone.");
    Equal(library.Scalar<string>("SELECT name FROM activity_sources;"), "Kollen", "The source has the new name.");
  }

  private static async Task RemovesAWorkoutHealthNoLongerHasAsync()
  {
    using var library = new StoryTestLibrary();
    await using var health = new FakeHealth(library.Root);
    health.Workouts.Add(FakeHealth.Workout("w1", Route));
    health.Routes["w1"] = FakeHealth.RouteOf(Route);
    using var link = new HealthLink(health.Apps);
    var path = HealthWorkoutRef.PathOf("w1");
    library.RunOnFiles(new ReadTracksStageExecutor(health: link), [path], OsloJob());
    library.RunOnFiles(new MergeWorkoutsStageExecutor(), [path]);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 1L, "The workout is merged.");

    health.Workouts.Clear();
    var gone = library.RunOnFiles(new ReadTracksStageExecutor(health: link), [path], OsloJob());
    Check(gone.Single().Result.Success, "A workout Health no longer has is no failure.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_file_paths;"), 0L, "Its path goes.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_files;"), 0L, "Its content goes.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_sources;"), 0L, "Its source goes.");
    library.RunOnFiles(new MergeWorkoutsStageExecutor(), [path]);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 0L, "A workout that lost its only source goes too.");
  }

  private static async Task KeepsWhatWasReadWhileHealthDoesNotRunAsync()
  {
    using var library = new StoryTestLibrary();
    var health = new FakeHealth(library.Root);
    health.Workouts.Add(FakeHealth.Workout("w1", Route));
    health.Routes["w1"] = FakeHealth.RouteOf(Route);
    using var link = new HealthLink(health.Apps);
    var path = HealthWorkoutRef.PathOf("w1");
    library.RunOnFiles(new ReadTracksStageExecutor(health: link), [path], OsloJob());

    await health.DisposeAsync();
    var stopped = library.RunOnFiles(new ReadTracksStageExecutor(health: link), [path], OsloJob()).Single();
    Check(!stopped.Result.Success && stopped.Result.BlockedReason is { } reason && reason.StartsWith("Minnex Health does not", StringComparison.Ordinal) && reason.Split("Minnex Health").Length == 2, $"Health that stopped is a reason said once, not a removal: {stopped.Result.BlockedReason}.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_sources;"), 1L, "What was read stays.");

    using var absent = new HealthLink(Path.Combine(library.Root, "no-apps"));
    var missing = library.RunOnFiles(new ReadTracksStageExecutor(health: absent), [path], OsloJob()).Single();
    Check(!missing.Result.Success && missing.Result.BlockedReason!.Contains("not installed", StringComparison.Ordinal), $"Health that is not installed says so: {missing.Result.BlockedReason}.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_file_paths;"), 1L, "Nothing is lost.");

    absent.Dispose();
    Throws<HealthAbsentException>(() => absent.Call(api => api.ProfileAsync(default), default), "A link that is disposed refuses to call Health.");

    var none = library.RunOnFiles(new ReadTracksStageExecutor(), [path], OsloJob()).Single();
    Check(!none.Result.Success && none.Result.BlockedReason is not null, "An engine without Health says so.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_sources;"), 1L, "And loses nothing.");
  }

  private static async Task MakesOneWorkoutOfHealthAndARecordingAsync()
  {
    using var library = new StoryTestLibrary();
    await using var health = new FakeHealth(library.Root);
    health.Workouts.Add(FakeHealth.Workout("w1", Route));
    health.Routes["w1"] = FakeHealth.RouteOf(Route);
    using var link = new HealthLink(health.Apps);
    var gpx = Path.Combine(library.TrackFolder, "run.gpx");
    File.WriteAllText(gpx, SyntheticTracks.Gpx(Route.From(3, 358), creator: "Test Watch"));
    var path = HealthWorkoutRef.PathOf("w1");

    library.RunOnFiles(new ReadTracksStageExecutor(health: link), [gpx, path], OsloJob());
    library.RunOnFiles(new MergeWorkoutsStageExecutor(), [gpx, path]);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_sources;"), 2L, "There are two sources.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 1L, "A Health workout and a recording of the same session are one workout.");
    Equal(library.Scalar<long>("SELECT source_count FROM activities;"), 2L, "It holds both.");
    Equal(library.Scalar<string>("SELECT richest_source_key FROM activities;"), library.Scalar<string>("SELECT source_key FROM activity_sources WHERE format = 'health';"), "Health's route has the more points.");
  }

  private static async Task BringsTheWorkoutsInAsSmallJobsAsync()
  {
    using var library = new StoryTestLibrary();
    await using var health = new FakeHealth(library.Root);
    for (var day = 1; day <= 5; day++)
    {
      var route = Route with { StartUtc = Start.AddDays(day) };
      health.Workouts.Add(FakeHealth.Workout($"w{day}", route));
      health.Routes[$"w{day}"] = FakeHealth.RouteOf(route);
    }

    using var link = new HealthLink(health.Apps);
    var creation = new PipelineJobCreationService(library.Path, PipelineReferenceStages.CreateProductionRegistry());
    var engine = new PipelineSchedulerService(library.Path, new PipelineSchedulerOptions(1), executorRegistry: new StageExecutorRegistry(StoryStages.Executors(null, library.Weather, health: link)));
    await using var imports = new HealthWorkoutImports(library.Path, link, creation, engine, pageSize: 2, workoutsPerJob: 3);

    Equal(await imports.RunOnceAsync(default), 3, "A job takes up to the most workouts it may.");
    Equal(health.Asked("workouts.list"), 3, "Five workouts are listed in three pages of two.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE name = $name;", ("$name", HealthWorkoutImports.JobName)), 1L, "One job is made.");
    Equal(await imports.RunOnceAsync(default), 0, "While it has not run, no other starts.");
    engine.Tick();
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_file_paths;"), 3L, "The job reads its workouts.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 3L, "And merges them.");

    Equal(await imports.RunOnceAsync(default), 2, "The next round takes the rest, and not the three already read.");
    Equal(health.Asked("workouts.list"), 3, "The rest of the queue is taken without listing Health again.");
    engine.Tick();
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 5L, "All five are workouts.");

    var asked = health.Asked("workouts.list");
    Equal(await imports.RunOnceAsync(default), 0, "Nothing is left to read.");
    Equal(await imports.RunOnceAsync(default), 0, "And Health, asked again, says its workouts are the same.");
    Equal(health.Asked("workouts.list"), asked + 3, "Only the first of the two rounds listed them, to see that nothing was left.");

    // Two workouts added, one changed in place and one gone.
    foreach (var day in new[] { 9, 10 })
    {
      var added = Route with { StartUtc = Start.AddDays(day) };
      health.Workouts.Add(FakeHealth.Workout($"w{day}", added));
      health.Routes[$"w{day}"] = FakeHealth.RouteOf(added);
    }

    health.Workouts.RemoveAll(workout => (string?)workout["entityId"] == "w1");
    health.Workouts.Single(workout => (string?)workout["entityId"] == "w2")["name"] = "Renamed";
    Equal(await imports.RunOnceAsync(default), 3, "The changed and the new workouts are read first, up to the most a job takes.");
    engine.Tick();
    Equal(await imports.RunOnceAsync(default), 1, "The workout that is gone is the last item.");
    engine.Tick();
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_file_paths;"), 6L, "One went, two came.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 6L, "The workouts follow.");
    Equal(library.Scalar<string>("SELECT name FROM activity_sources WHERE start_utc = $start;", ("$start", StoryTimes.Utc(Start.AddDays(2)))), "Renamed", "The changed workout has its new name.");

    // Health stops: the round says why, and the library stays as it is.
    await health.DisposeAsync();
    Equal(await imports.RunOnceAsync(default), 0, "Health that does not run queues nothing.");
    Check(imports.Reason is { } reason && reason.StartsWith("Minnex Health does not", StringComparison.Ordinal), $"It keeps the reason: {imports.Reason}.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 6L, "The workouts stay.");
  }

  private static async Task BacksOffFromWorkoutsThatKeepFailingAsync()
  {
    using var library = new StoryTestLibrary();
    await using var health = new FakeHealth(library.Root);
    for (var day = 1; day <= 5; day++)
    {
      var route = Route with { StartUtc = Start.AddDays(day) };
      health.Workouts.Add(FakeHealth.Workout($"w{day}", route));
      health.Routes[$"w{day}"] = FakeHealth.RouteOf(route);
    }

    health.Failing.UnionWith(["w1", "w2"]);
    using var link = new HealthLink(health.Apps);
    var creation = new PipelineJobCreationService(library.Path, PipelineReferenceStages.CreateProductionRegistry());
    var engine = new PipelineSchedulerService(library.Path, new PipelineSchedulerOptions(1), executorRegistry: new StageExecutorRegistry(StoryStages.Executors(null, library.Weather, health: link)));
    var clock = Start;
    await using var imports = new HealthWorkoutImports(library.Path, link, creation, engine, pageSize: 2, workoutsPerJob: 2, utcNow: () => clock);
    long Jobs() => library.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE name = $name;", ("$name", HealthWorkoutImports.JobName));

    Equal(await imports.RunOnceAsync(default), 2, "The first job takes two workouts, and they are the two that fail.");
    engine.Tick();
    Equal(await imports.RunOnceAsync(default), 2, "The workouts after them are not held back.");
    engine.Tick();
    Equal(await imports.RunOnceAsync(default), 1, "The last one follows.");
    engine.Tick();
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 3L, "The three that can be read are workouts.");
    Equal(await imports.RunOnceAsync(default), 0, "The two that failed are not queued again at once.");
    Equal(Jobs(), 3L, "No job was made for them.");
    Equal(library.Scalar<long>("SELECT attempts FROM health_workout_attempts WHERE path = 'health:w1';"), 1L, "A failure is counted.");

    clock += TimeSpan.FromMinutes(61);
    Equal(await imports.RunOnceAsync(default), 2, "After an hour they are tried again.");
    engine.Tick();
    Equal(library.Scalar<long>("SELECT attempts FROM health_workout_attempts WHERE path = 'health:w1';"), 2L, "The second failure is counted.");
    Check(string.CompareOrdinal(library.Scalar<string>("SELECT retry_at FROM health_workout_attempts WHERE path = 'health:w1';"), StoryTimes.Utc((clock + TimeSpan.FromMinutes(119)))) > 0, "The wait has doubled.");
    Equal(await imports.RunOnceAsync(default), 0, "They wait again.");
    clock += TimeSpan.FromMinutes(61);
    Equal(await imports.RunOnceAsync(default), 0, "An hour later they still wait: the wait is two hours.");
    Equal(Jobs(), 4L, "No other job was made.");

    health.Failing.Clear();
    clock += TimeSpan.FromHours(2);
    Equal(await imports.RunOnceAsync(default), 2, "When their time has come and Health gives them, they are read.");
    engine.Tick();
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 5L, "All five are workouts.");
    await imports.RunOnceAsync(default);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM health_workout_attempts;"), 0L, "What was read is no failure any more.");
    Equal(HealthWorkoutImports.Backoff(1), TimeSpan.FromHours(1), "The wait starts at an hour.");
    Equal(HealthWorkoutImports.Backoff(20), TimeSpan.FromHours(24), "And ends at a day.");
  }

  private static async Task RemovesNothingOnAListingThatCannotBeTrustedAsync()
  {
    using var library = new StoryTestLibrary();
    await using var health = new FakeHealth(library.Root);
    for (var day = 1; day <= 4; day++)
    {
      var route = Route with { StartUtc = Start.AddDays(day) };
      health.Workouts.Add(FakeHealth.Workout($"w{day}", route));
      health.Routes[$"w{day}"] = FakeHealth.RouteOf(route);
    }

    using var link = new HealthLink(health.Apps);
    var creation = new PipelineJobCreationService(library.Path, PipelineReferenceStages.CreateProductionRegistry());
    var engine = new PipelineSchedulerService(library.Path, new PipelineSchedulerOptions(1), executorRegistry: new StageExecutorRegistry(StoryStages.Executors(null, library.Weather, health: link)));
    await using var imports = new HealthWorkoutImports(library.Path, link, creation, engine, pageSize: 2);
    Equal(await imports.RunOnceAsync(default), 4, "Four workouts are read.");
    engine.Tick();

    // A listing whose total is not the workouts it gave is not used.
    var added = Route with { StartUtc = Start.AddDays(9) };
    health.Workouts.Add(FakeHealth.Workout("w9", added));
    health.Routes["w9"] = FakeHealth.RouteOf(added);
    health.TotalOverride = 10;
    Equal(await imports.RunOnceAsync(default), 0, "A short listing queues nothing.");
    health.TotalOverride = null;
    Equal(await imports.RunOnceAsync(default), 1, "The right listing queues the new workout.");
    engine.Tick();

    // An empty listing removes nothing until a second one agrees.
    health.Workouts.Clear();
    Equal(await imports.RunOnceAsync(default), 0, "An empty listing of a library that holds workouts removes none.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_file_paths;"), 5L, "They stay.");
    Equal(await imports.RunOnceAsync(default), 5, "The next listing, empty again, removes them.");
    engine.Tick();
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 0L, "The workouts go with their sources.");

    // More than half of the workouts gone is held in the same way, and a listing that disagrees clears the doubt.
    foreach (var day in new[] { 1, 2, 3, 4 })
    {
      var route = Route with { StartUtc = Start.AddDays(day) };
      health.Workouts.Add(FakeHealth.Workout($"w{day}", route));
      health.Routes[$"w{day}"] = FakeHealth.RouteOf(route);
    }

    Equal(await imports.RunOnceAsync(default), 4, "Health has its workouts again.");
    engine.Tick();
    health.Workouts.RemoveAll(workout => (string?)workout["entityId"] != "w4");
    Equal(await imports.RunOnceAsync(default), 0, "Three of four gone is held.");
    foreach (var day in new[] { 1, 2, 3 })
    {
      health.Workouts.Add(FakeHealth.Workout($"w{day}", Route with { StartUtc = Start.AddDays(day) }));
    }

    Equal(await imports.RunOnceAsync(default), 0, "A listing that has them again removes nothing.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_file_paths;"), 4L, "All four stay.");
  }

  private static async Task EstimatesTheOffsetOfAWorkoutThatRecordsNoneAsync()
  {
    using var library = new StoryTestLibrary();
    await using var health = new FakeHealth(library.Root);
    var workout = FakeHealth.Workout("w1", Route);
    workout.Remove("utcOffsetMin");
    health.Workouts.Add(workout);
    health.Routes["w1"] = FakeHealth.RouteOf(Route);
    using var link = new HealthLink(health.Apps);
    library.RunOnFiles(new ReadTracksStageExecutor(health: link), [HealthWorkoutRef.PathOf("w1")], OsloJob());
    Equal(library.Scalar<long>("SELECT utc_offset_minutes FROM activity_sources;"), 120L, "Without a recorded offset the import's zone gives Oslo's June offset, not 0.");
    Equal(library.Scalar<string>("SELECT offset_source FROM activity_sources;"), "estimated", "It is an estimate.");
  }

  /// <summary>A library read before the file importers went holds their track files, sources and visits: opening removes them.</summary>
  private static void OpensALibraryOfRetiredFormatsAndMergesCleanly()
  {
    using var library = new StoryTestLibrary();
    var retired = Path.Combine(library.TrackFolder, "retired.gpx");
    var visits = Path.Combine(library.TrackFolder, "Visit Records.csv");
    var kept = Path.Combine(library.TrackFolder, "kept.gpx");
    File.WriteAllText(retired, SyntheticTracks.Gpx(Route));
    File.WriteAllText(kept, SyntheticTracks.Gpx(Route with { StartUtc = Start.AddDays(40) }));
    File.WriteAllText(visits, SyntheticRondExports.RondVisits([("Hytta", Start.AddHours(6), Start.AddHours(9), "Europe/Oslo", "60.10000", "10.20000")]));
    library.RunOnFiles(new ReadTracksStageExecutor(), [retired, kept, visits], OsloJob());
    library.RunOnFiles(new MergeWorkoutsStageExecutor(), [retired, kept]);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 2L, "Two workouts.");

    // The way an old library holds them: stored under the names of the importers that are gone.
    library.Execute("UPDATE track_files SET format = 'hae' WHERE file_key IN ($a, $b);", ("$a", library.ContentKeyOf(retired)), ("$b", library.ContentKeyOf(visits)));
    library.Execute("UPDATE activity_sources SET format = 'strava_activities' WHERE file_key = $a;", ("$a", library.ContentKeyOf(retired)));
    library.Execute("DELETE FROM timeline_dirty_days;");
    Throws<ArgumentOutOfRangeException>(() =>
    {
      using var connection = PipelineSqlite.OpenRead(library.Path);
      WorkoutSourceRows.LoadAll(connection, default);
    }, "The sources of a retired format cannot be read.");

    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    using (var command = connection.CreateCommand())
    {
      LibrarySchema.Apply(command);
      LibrarySchema.Apply(command);
    }

    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_files;"), 1L, "Only the track file of a format that stays is left.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_file_paths;"), 1L, "Their paths go.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_sources;"), 1L, "Their sources go.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM visits;"), 0L, "Their visits go.");
    Check(library.Scalar<long>("SELECT COUNT(*) FROM timeline_dirty_days;") > 0, "The days of their visits are marked for merge_timeline.");
    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      Equal(WorkoutSourceRows.LoadAll(connection, default).Count, 1, "The sources that stay can be read.");
    }

    library.RunOnFiles(new MergeWorkoutsStageExecutor(), [kept], jobId: "job_after");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 1L, "The workout that lost its only source goes at the next merge.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities WHERE start_utc LIKE '2024-07%';"), 1L, "The other workout stays.");
  }

  private static JsonElement OsloJob() => JsonSerializer.SerializeToElement(new { timeZone = "Europe/Oslo" });

  /// <summary>
  /// Minnex Health as a local server: its app record in an apps folder, and the capabilities Photos asks for, answered
  /// from the workouts and routes in memory the way Health answers them, with camel-case names, paging by
  /// <c>next</c> and a 404 for a workout it does not have.
  /// </summary>
  private sealed class FakeHealth : IAsyncDisposable
  {
    private const string Token = "token-of-the-fake-health";

    private readonly HttpListener listener = new();
    private readonly Task serving;
    private readonly Dictionary<string, int> asked = new(StringComparer.Ordinal);

    public FakeHealth(string root)
    {
      Apps = Path.Combine(root, "apps");
      Directory.CreateDirectory(Apps);
      var port = Port();
      listener.Prefixes.Add($"http://127.0.0.1:{port}/");
      listener.Start();
      var tokenFile = Path.Combine(Apps, "health.token");
      File.WriteAllText(tokenFile, Token);
      File.WriteAllText(Path.Combine(Apps, "health.json"), new JsonObject
      {
        ["format"] = "minnex.app/1",
        ["app"] = "health",
        ["name"] = "Minnex Health",
        ["kind"] = "app",
        ["version"] = "0.1.0",
        ["executable"] = "minnex-health",
        ["running"] = new JsonObject
        {
          ["pid"] = Environment.ProcessId,
          ["startedAt"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
          ["url"] = $"http://127.0.0.1:{port}",
          ["tokenFile"] = tokenFile,
        },
      }.ToJsonString());
      serving = Task.Run(ServeAsync);
    }

    public string Apps { get; }

    public List<JsonObject> Workouts { get; } = [];

    public Dictionary<string, JsonArray> Routes { get; } = [];

    /// <summary>Workouts whose reading Health refuses.</summary>
    public HashSet<string> Failing { get; } = [];

    /// <summary>A total the listing states in place of the number of workouts.</summary>
    public int? TotalOverride { get; set; }

    /// <summary>How many times a capability (<c>workouts.list</c>) was asked for.</summary>
    public int Asked(string capability)
    {
      lock (asked)
      {
        return asked.GetValueOrDefault(capability);
      }
    }

    public async ValueTask DisposeAsync()
    {
      if (listener.IsListening)
      {
        listener.Stop();
        listener.Close();
      }

      await serving.ConfigureAwait(false);
    }

    /// <summary>A workout of Health: the row of <c>health.workouts.get</c> for a route.</summary>
    public static JsonObject Workout(string id, SyntheticRoute route) => Parsed(new JsonObject
    {
      ["entityId"] = id,
      ["localDate"] = route.StartUtc.AddHours(2).ToString("yyyy-MM-dd"),
      ["sport"] = "running",
      ["name"] = "Outdoor run",
      ["startUtc"] = route.StartUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
      ["endUtc"] = route.EndUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
      ["utcOffsetMin"] = 120,
      ["durationSeconds"] = (int)(route.EndUtc - route.StartUtc).TotalSeconds,
      ["distanceM"] = 40_000,
      ["activeEnergyKcal"] = 512,
      ["meanHeartRateBpm"] = 145,
      ["maxHeartRateBpm"] = 171,
      ["ascentM"] = 300,
      ["indoor"] = false,
      ["sourceApps"] = new JsonArray("Apple Watch"),
      ["hasRoute"] = true,
    });

    /// <summary>What Photos receives is read from text, as the answer of Health is.</summary>
    private static JsonObject Parsed(JsonObject built) => (JsonObject)JsonNode.Parse(built.ToJsonString())!;

    /// <summary>The points of <c>health.routes.get</c> for a route: seconds from the start, null for what was not recorded.</summary>
    public static JsonArray RouteOf(SyntheticRoute route, bool elevation = true, bool heartRate = true)
    {
      var points = new JsonArray();
      var index = 0;
      foreach (var (_, latitude, longitude, height, beats) in route.Samples())
      {
        points.Add(new JsonObject
        {
          ["latitude"] = latitude,
          ["longitude"] = longitude,
          ["seconds"] = index * route.StepSeconds,
          ["elevation"] = elevation ? (int)height : null,
          ["heartRate"] = heartRate ? beats : null,
          ["metresAlong"] = index * 111,
        });
        index++;
      }

      return (JsonArray)JsonNode.Parse(points.ToJsonString())!;
    }

    private static int Port()
    {
      var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
      probe.Start();
      var port = ((IPEndPoint)probe.LocalEndpoint).Port;
      probe.Stop();
      return port;
    }

    private async Task ServeAsync()
    {
      while (listener.IsListening)
      {
        HttpListenerContext context;
        try
        {
          context = await listener.GetContextAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
        {
          return;
        }

        try
        {
          Answer(context);
        }
        finally
        {
          context.Response.Close();
        }
      }
    }

    private void Answer(HttpListenerContext context)
    {
      var path = context.Request.Url!.AbsolutePath;
      if (path == "/health")
      {
        Write(context, 200, new JsonObject { ["status"] = "ok", ["app"] = "health", ["version"] = "0.1.0" });
        return;
      }

      if (context.Request.Headers["Authorization"] != $"Bearer {Token}")
      {
        Write(context, 401, Error("unauthorized", "No token."));
        return;
      }

      var capability = path["/api/v1/health.".Length..];
      lock (asked)
      {
        asked[capability] = asked.GetValueOrDefault(capability) + 1;
      }

      using var body = new StreamReader(context.Request.InputStream, Encoding.UTF8);
      var input = JsonNode.Parse(body.ReadToEnd()) as JsonObject ?? new JsonObject();
      var id = (string?)input["workoutId"];
      switch (capability)
      {
        case "profiles.get":
          Write(context, 200, new JsonObject
          {
            ["datasetId"] = "dataset-1",
            ["from"] = "2024-06-01",
            ["to"] = "2024-06-30",
            ["counts"] = new JsonObject { ["workouts"] = Workouts.Count, ["workoutRecords"] = Routes.Where(route => Workouts.Any(workout => (string?)workout["entityId"] == route.Key)).Sum(route => route.Value.Count) },
          });
          break;
        case "workouts.list":
          var offset = input["cursor"] is JsonNode cursor ? int.Parse((string)cursor!) : 0;
          var limit = (int?)input["limit"] ?? 50;
          var page = Workouts.Skip(offset).Take(limit).Select(workout => (JsonNode)workout.DeepClone()).ToArray();
          Write(context, 200, new JsonObject
          {
            ["items"] = new JsonArray(page),
            ["next"] = offset + page.Length < Workouts.Count ? (offset + page.Length).ToString() : null,
            ["total"] = TotalOverride ?? Workouts.Count,
          });
          break;
        case "workouts.get" when id is not null && Failing.Contains(id):
          Write(context, 400, Error("invalid_input", "Health cannot give this workout."));
          break;
        case "workouts.get" when Workouts.Find(workout => (string?)workout["entityId"] == id) is { } found:
          Write(context, 200, new JsonObject { ["workout"] = found.DeepClone(), ["laps"] = new JsonArray(), ["units"] = new JsonObject() });
          break;
        case "routes.get" when Workouts.Any(workout => (string?)workout["entityId"] == id):
          var points = Routes.GetValueOrDefault(id!) ?? [];
          Write(context, 200, new JsonObject { ["workoutId"] = id, ["totalPoints"] = points.Count, ["points"] = points.DeepClone() });
          break;
        case "workouts.get" or "routes.get":
          Write(context, 404, Error("not_found", $"There is no workout {id}."));
          break;
        default:
          Write(context, 404, Error("unknown_capability", capability));
          break;
      }
    }

    private static JsonObject Error(string code, string message) => new() { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private static void Write(HttpListenerContext context, int status, JsonObject answer)
    {
      var bytes = Encoding.UTF8.GetBytes(answer.ToJsonString());
      context.Response.StatusCode = status;
      context.Response.ContentType = "application/json";
      context.Response.OutputStream.Write(bytes);
    }
  }
}
