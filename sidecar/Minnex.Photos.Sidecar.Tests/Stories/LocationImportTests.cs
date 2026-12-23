using Microsoft.Extensions.Logging.Abstractions;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// The location import on a real library: read_locations commits as it reads (so merge_timeline merges days and
/// photos are placed while a large file is still being read), a file read again replaces what it gave, a copy of
/// a file already read is kept as its duplicate, a newer Rond backup replaces an older one, merge_timeline makes
/// the days, stays and move links and asks for the photos around each changed day to be placed again, and
/// place_in_time places photos from the timeline and its stays. The jobs run through the engine too.
/// </summary>
internal static class LocationImportTests
{
  private static readonly DateOnly DayA = new(2024, 6, 3);
  private static readonly DateTime MidnightA = Utc(2024, 6, 3);
  private static readonly GeoPoint Start = new(59.91, 10.75);

  public static void Run()
  {
    ReadsFilesIntoSourcesChunksVisitsAndMoves();
    CommitsWhileItReadsSoDaysMergeBeforeTheEnd();
    MergesDaysAndAsksForTheirPhotosToBePlaced();
    LeavesADayChangedDuringAMergeDirty();
    PlacesPhotosFromTheTimelineAndItsStays();
    MergesTheVisitsAndRoutesOfATrackImport();
    SeesAVisitOfWeeksFromEachOfItsDays();
    RunsBothImportsThroughTheEngine();
    StartsTheWorkoutAndLocationJobsOfAPhotoImport();
    TwoFolderImportReadsTracksReportsThemMatchesPhotoAndUndoes();
    UndoingAnImportTakesOutItsWorkoutsAndLocationHistories();
    UndoingWorkoutsFindsTheTripsOfTheirDaysAgain();
  }

  /// <summary>
  /// A trip lists a workout of a photo import on one of its days, and no photo was taken during the workout. Undoing the
  /// import's workouts asks for a member of that trip too, so the trips pass over the photos it asks for finds the trip
  /// again without the workout, as a pass over the whole library finds it.
  /// </summary>
  private static void UndoingWorkoutsFindsTheTripsOfTheirDaysAgain()
  {
    using var library = new StoryTestLibrary();
    var mine = Path.Combine(library.TrackFolder, "mine");
    Directory.CreateDirectory(mine);
    File.WriteAllText(Path.Combine(mine, "evening.gpx"), SyntheticTracks.Gpx(new SyntheticRoute(MidnightA.AddHours(17), 60.4, 5.3, 181, HeartRate: null)));
    // Photos at home on eight days, and on a trip to the west coast from the day before the run to the day after it.
    for (var day = 0; day < 8; day++)
    {
      library.AddItem($"{StoryTimes.Day(DayA.AddDays(day - 20))}T12:00:00", lat: Start.Latitude, lon: Start.Longitude, zone: "+02:00");
    }

    var trip = new[] { DayA.AddDays(-1), DayA, DayA.AddDays(1) }
        .Select(day => library.AddItem($"{StoryTimes.Day(day)}T09:00:00", lat: 60.39, lon: 5.32, zone: "+02:00"))
        .ToArray();
    library.Execute("""
        INSERT INTO jobs (id, type, name, state, enabled_stages, resolved_dag, parallelism_config, created_at)
        VALUES ('job_photos', 'import', 'Photos', 'completed', '[]', '{}', '{}', '2020-01-01T00:00:00.000Z');
        """);
    new PipelineJobCreationService(library.Path, PipelineReferenceStages.CreateProductionRegistry())
        .Create(TrackImports.JobRequest([.. TrackImports.FindAll([mine]).Tracks], "Europe/Oslo", "Evening run", importJobId: "job_photos"));
    new PipelineSchedulerService(library.Path, new PipelineSchedulerOptions(2), executorRegistry: new StageExecutorRegistry(StoryStages.Executors(null, library.Weather))).Tick();
    var run = library.Scalar<string>("SELECT id FROM activities;");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_links;"), 0L, "No photo was taken during the run.");
    var everyTrip = JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = true, engine = true } });
    library.RunOnItems(new FindTripsStageExecutor(new LibraryStoryFacts()), trip.Take(1), everyTrip);
    Equal(library.Scalar<string>("SELECT workout_ids FROM trips;"), JsonSerializer.Serialize(new[] { run }), "The trip lists the run on one of its days.");

    var result = ImportUndo.Undo(library.Path, "job_photos", () => DateTimeOffset.Parse("2026-10-04T12:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), new EngineDerivationRequests(library.Path), new ImportUndoParts(Photos: false, Workouts: true, Locations: false))!.Value;
    Check(result.Relink.Count == 1 && trip.Contains(result.Relink[0]), $"One member of the trip is asked for with the photos linked again; asked for {result.Relink.Count}.");
    var finder = new FindTripsStageExecutor(new LibraryStoryFacts());
    library.RunOnItems(finder, result.Relink, JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = false } }));
    Check(!finder.LastPassReadTheWholeLibrary, "The pass reads only the days around the trip.");
    var found = library.Column("SELECT id || '|' || first_day || '|' || last_day || '|' || workout_ids || '|' || item_count FROM trips ORDER BY id;");
    Equal(library.Scalar<string>("SELECT workout_ids FROM trips;"), "[]", "The trip found again lists no workout.");
    library.RunOnItems(new FindTripsStageExecutor(new LibraryStoryFacts()), trip.Take(1), everyTrip);
    Check(library.Column("SELECT id || '|' || first_day || '|' || last_day || '|' || workout_ids || '|' || item_count FROM trips ORDER BY id;").SequenceEqual(found), "A pass over the whole library finds the same trip.");
  }

  /// <summary>
  /// Undoing the workouts and location histories of a photo import takes out every row their files gave, keeps those
  /// of another import, marks the days they touched so the timeline is merged again without them, and leaves the
  /// photos alone when only these parts are undone.
  /// </summary>
  private static void UndoingAnImportTakesOutItsWorkoutsAndLocationHistories()
  {
    using var library = new StoryTestLibrary();
    var mine = Path.Combine(library.TrackFolder, "mine");
    var run = Path.Combine(mine, "evening.gpx");
    Directory.CreateDirectory(mine);
    File.WriteAllText(run, SyntheticTracks.Gpx(new SyntheticRoute(MidnightA.AddHours(17), 60.1, 10.2, 181, HeartRate: null)));
    var records = Path.Combine(mine, "Records.json");
    File.WriteAllText(records, SyntheticLocationExports.Records(SyntheticLocationExports.Track(MidnightA.AddHours(16), 60.1, 10.2, 240, 30, 1)));
    var other = Path.Combine(library.TrackFolder, "other");
    Directory.CreateDirectory(other);
    File.WriteAllText(Path.Combine(other, "morning.gpx"), SyntheticTracks.Gpx(new SyntheticRoute(MidnightA.AddDays(5).AddHours(7), 59.9, 10.7, 121, HeartRate: null)));
    var photo = library.AddItem("2024-06-03T19:20:00", zone: "+02:00");
    library.Execute("""
        INSERT INTO jobs (id, type, name, state, enabled_stages, resolved_dag, parallelism_config, created_at)
        VALUES ('job_photos', 'import', 'Photos', 'completed', '[]', '{}', '{}', '2020-01-01T00:00:00.000Z');
        """);
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var creation = new PipelineJobCreationService(library.Path, registry);
    var (tracks, locations) = TrackImports.FindAll([mine]);
    // The workout job names its import in its parameters, whatever its name; the location job, made before jobs did,
    // is found by its name.
    creation.Create(TrackImports.JobRequest([.. TrackImports.FindAll([other]).Tracks], "Europe/Oslo", "Other: workouts"));
    creation.Create(TrackImports.JobRequest(tracks, "Europe/Oslo", "Evening runs", importJobId: "job_photos"));
    creation.Create(LocationImports.JobRequest(locations, "Europe/Oslo", "Photos: location histories"));
    var engine = new PipelineSchedulerService(library.Path, new PipelineSchedulerOptions(2), executorRegistry: new StageExecutorRegistry(StoryStages.Executors(null, library.Weather)));
    engine.Tick();
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 2L, "Both imports' workouts are read.");
    Check(library.Scalar<long>("SELECT COUNT(*) FROM location_chunks;") > 0 && library.Scalar<long>("SELECT COUNT(*) FROM timeline_days;") > 0, "The location history is read and merged.");
    var linked = library.Scalar<long>("SELECT COUNT(*) FROM activity_links WHERE minnex_item_id = $id;", ("$id", photo));

    var plan = ImportUndo.Plan(library.Path, "job_photos")!;
    Check(plan.Workouts is { Count: 1, Kept: 0, Undone: false } && plan.Locations is { Count: 1, Undone: false }, $"The plan counts the import's own workout and history; got {plan}.");
    var requests = new EngineDerivationRequests(library.Path);
    var result = ImportUndo.Undo(library.Path, "job_photos", () => DateTimeOffset.Parse("2026-10-01T12:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), requests, new ImportUndoParts(Photos: false, Workouts: true, Locations: true))!.Value;
    Check(result.Plan.Workouts is { Undone: true } && result.Plan.Locations is { Undone: true } && !result.Plan.Undone, "The workouts and the history are undone, the photos are not.");
    Equal(result.Relink.Count, (int)linked, "The photos linked to the workout that went are linked again.");
    Check(
        requests.AnyPending
          && library.Scalar<string>("SELECT derivation || ' ' || json_extract(reason, '$.kind') || ' ' || json_extract(reason, '$.refs.undoneImportJobId') FROM engine_requests WHERE job_id IS NULL;") == $"{EngineDerivationRequests.TracksUndone} change job_photos",
        "The days and trips that follow are asked for in the undo's own write, as the owner's undo of the import.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM minnex_items WHERE id = $id;", ("$id", photo)), 1L, "The photo stays.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 1L, "Only the other import's workout stays.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_links WHERE activity_id NOT IN (SELECT id FROM activities);"), 0L, "No link names a workout that went.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_file_paths WHERE path LIKE $mine;", ("$mine", mine + "%")), 0L, "The import's track files go.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_sources WHERE activity_id IS NULL OR activity_id NOT IN (SELECT id FROM activities);"), 0L, "No workout source is left without its workout.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM location_sources;") + library.Scalar<long>("SELECT COUNT(*) FROM location_chunks;"), 0L, "The location history goes.");
    Check(library.Scalar<long>("SELECT COUNT(*) FROM timeline_dirty_days;") > 0, "The days it touched are merged again.");
    MergeUntilClean(library);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM timeline_days WHERE day_utc = $day;", ("$day", StoryTimes.Day(DayA))), 0L, "The merged day holds nothing of what went.");

    Check(ImportUndo.Plan(library.Path, "job_photos") is { Workouts.Undone: true, Locations.Undone: true }, "The plan says the parts were undone.");
    Check(ImportUndo.Undo(library.Path, "job_photos", () => DateTimeOffset.Parse("2026-10-01T12:01:00.000Z", System.Globalization.CultureInfo.InvariantCulture), requests, new ImportUndoParts(false, true, true))!.Value.Relink.Count == 0, "Undoing them again takes out nothing.");
    Check(ImportTracks.Read(library.Path, "job_photos")!["workouts"]!["undone"] is not null, "Incoming says the workouts were undone.");

    var follow = creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Enrichment,
        "Bring up to date",
        [LocationStageContracts.MergeTimelineStageId, StoryStageContracts.LinkWorkoutsStageId, new StageId("place_in_time"), StoryStageContracts.FetchWeatherStageId, StoryStageContracts.SummarizeDaysStageId, StoryStageContracts.FindTripsStageId],
        SeedItems: [new PipelineSeedItem(MinnexItemId: photo)]));
    Check(library.Scalar<long>("SELECT COUNT(*) FROM job_subtasks WHERE job_id = $job;", ("$job", follow.JobId)) == 6, "The derivation that follows makes one job of its stages.");
  }

  private static JsonElement Job(IEnumerable<string> files) => JsonSerializer.SerializeToElement(new { files, timeZone = "Europe/Oslo" });

  /// <summary>A day of walking north, a fix every 30 seconds from 08:00 to 18:00 UTC, then the same the next day.</summary>
  private static IEnumerable<Fix> Walks() =>
      SyntheticLocationExports.Track(MidnightA.AddHours(8), Start.Latitude, Start.Longitude, 1_200, 30, 3)
          .Concat(SyntheticLocationExports.Track(MidnightA.AddDays(1).AddHours(8), Start.Latitude, Start.Longitude, 1_200, 30, 3));

  /// <summary>A folder with raw records, a Semantic month, a Rond backup and a GPSLogger log.</summary>
  private static (string Records, string Semantic, string Rond, string Logger) WriteHistory(StoryTestLibrary library)
  {
    var folder = library.TrackFolder;
    var records = Path.Combine(folder, "Takeout", "Location History", "Records.json");
    Directory.CreateDirectory(Path.GetDirectoryName(records)!);
    File.WriteAllText(records, SyntheticLocationExports.Records(Walks()));
    var semantic = Path.Combine(folder, "Takeout", "Location History", "Semantic Location History", "2024", "2024_JUNE.json");
    Directory.CreateDirectory(Path.GetDirectoryName(semantic)!);
    File.WriteAllText(semantic, SyntheticLocationExports.SemanticVisits([("Kafé", MidnightA.AddHours(12), MidnightA.AddHours(13), 59.92, 10.75, 30)]));
    var rond = Path.Combine(folder, "Life Easy", "Auto Backups", "20240604_101500.rondbackup");
    Directory.CreateDirectory(Path.GetDirectoryName(rond)!);
    var (visits, movements) = RondBackupTests.Store(MidnightA);
    SyntheticLocationExports.RondBackup(rond, RondBackupTests.StoreId, visits, movements);
    var logger = Path.Combine(folder, "GPSLogger", "20240605.csv");
    Directory.CreateDirectory(Path.GetDirectoryName(logger)!);
    File.WriteAllText(logger, SyntheticLocationExports.GpsLoggerCsv(SyntheticLocationExports.Track(MidnightA.AddDays(2).AddHours(7), 59.93, 10.76, 30, 60, 10)));
    File.WriteAllText(Path.Combine(folder, "Takeout", "Location History", "Settings.json"), "{\"deviceSettings\": []}");
    return (records, semantic, rond, logger);
  }

  private static PipelineEngineTestSupport.GeneratorRun Read(StoryTestLibrary library, IEnumerable<string> files, ReadLocationsStageExecutor? executor = null) =>
      PipelineEngineTestSupport.RunGenerator(executor ?? new ReadLocationsStageExecutor(readers: 2), library.Path, "job_locations", "subtask_read_locations", LocationStageContracts.ReadLocationsStageId, Job(files));

  private static IReadOnlyList<StageItemResult> Merge(StoryTestLibrary library, int items = 1, EngineDerivationRequests? derivations = null) =>
      PipelineEngineTestSupport.RunLaneBatch(
          new MergeTimelineStageExecutor(derivations: derivations),
          library.Path,
          "job_locations",
          "subtask_merge_timeline",
          LocationStageContracts.MergeTimelineStageId,
          Enumerable.Range(0, items).Select(index => new PipelineWorkItem($"work_merge_{index}", index, null, null, null)).ToArray(),
          Job([]));

  private static void MergeUntilClean(StoryTestLibrary library, EngineDerivationRequests? derivations = null)
  {
    for (var pass = 0; pass < 20 && library.Scalar<long>("SELECT COUNT(*) FROM timeline_dirty_days;") > 0; pass++)
    {
      Merge(library, derivations: derivations);
    }

    Equal(library.Scalar<long>("SELECT COUNT(*) FROM timeline_dirty_days;"), 0L, "Passes merge every dirty day.");
  }

  private static void ReadsFilesIntoSourcesChunksVisitsAndMoves()
  {
    using var library = new StoryTestLibrary();
    var (records, semantic, rond, logger) = WriteHistory(library);
    var files = LocationImports.Find([library.TrackFolder]);
    Check(files.Order(StringComparer.Ordinal).SequenceEqual(new[] { records, semantic, rond, logger }.Order(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase),
        "The location import finds the records, the month, the backup and the log by their content, and no other file.");
    var run = Read(library, files);
    Check(run.Items.Count >= 4 && run.Items.All(item => item.OutputFields!.ContainsKey(LocationStageContracts.TimelineInputField.Value)), "Each commit that changed days emits an item for merge_timeline.");
    Equal(library.Scalar<long>("SELECT COUNT(DISTINCT file_key) FROM location_sources WHERE state = 'read' AND content_hash IS NOT NULL;"), 4L, "Every file is read to its end, with the SHA-256 of its bytes.");
    Equal(library.Scalar<long>("SELECT point_count FROM location_sources WHERE format = 'google_records';"), 2_400L, "The records' source counts its positions.");
    Equal(library.Scalar<string>("SELECT device FROM location_sources WHERE format = 'google_records';"), "1234", "A records' source is one device of the file.");
    Equal(library.Scalar<long>("SELECT SUM(point_count) FROM location_chunks WHERE day_utc = '2024-06-03';"), 1_200L, "Positions are stored in chunks by UTC day.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM visits WHERE source_id IS NOT NULL;"), 4L, "The month's visit and the backup's three visible visits are stored.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM moves;"), 2L, "The backup's movements are stored as moves.");
    Equal(library.Scalar<string>("SELECT to_visit_id FROM moves WHERE id LIKE '%#move:1';"), library.Scalar<string>("SELECT id FROM visits WHERE id LIKE '%#visit:2';"), "A move names the visits it joins by their stored ids.");
    Check(library.Column("SELECT day_utc FROM timeline_dirty_days ORDER BY day_utc;").SequenceEqual(["2024-06-02", "2024-06-03", "2024-06-04", "2024-06-05"]), "The days the files touched are dirty.");

    var again = Read(library, files);
    Equal(again.Items.Count, 0, "Files that did not change are not read again.");

    // The records change on disk: read again, they replace what they gave before.
    File.WriteAllText(records, SyntheticLocationExports.Records(Walks().Take(600)));
    Read(library, [records]);
    Equal(library.Scalar<long>("SELECT point_count FROM location_sources WHERE format = 'google_records';"), 600L, "A changed file is read again.");
    Equal(library.Scalar<long>("SELECT COALESCE(SUM(point_count), 0) FROM location_chunks WHERE day_utc = '2024-06-04';"), 0L, "What the file no longer holds is removed.");

    // A copy of the backup in another folder is the same bytes: kept as the first file's duplicate.
    var copy = Path.Combine(library.TrackFolder, "copy", "20240604_101500.rondbackup");
    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
    File.Copy(rond, copy);
    Read(library, [copy]);
    Equal(library.Scalar<string>("SELECT state FROM location_sources WHERE path = $path;", ("$path", copy)), "duplicate", "A copy of a file already read is its duplicate.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM visits WHERE source_app = 'Rond';"), 3L, "A duplicate adds no visits.");

    // A newer backup of the same store (one more visit) replaces the older one.
    var newer = Path.Combine(library.TrackFolder, "Life Easy", "Auto Backups", "20240610_101500.rondbackup");
    var (visits, movements) = RondBackupTests.Store(MidnightA);
    SyntheticLocationExports.RondBackup(newer, RondBackupTests.StoreId, [.. visits, new SyntheticLocationExports.RondVisit(5, "Hytta", 60.1, 10.2, MidnightA.AddDays(6), MidnightA.AddDays(7), "Europe/Oslo")], movements);
    Read(library, [newer]);
    Equal(library.Scalar<string>("SELECT state FROM location_sources WHERE path = $path;", ("$path", rond)), "superseded", "The older backup gives way to the newer one of the same store.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM visits WHERE source_app = 'Rond';"), 4L, "Only the newer backup's visits remain.");
    Read(library, [rond]);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM visits WHERE source_app = 'Rond';"), 4L, "The older backup is not read again.");
  }

  private static void CommitsWhileItReadsSoDaysMergeBeforeTheEnd()
  {
    using var library = new StoryTestLibrary();
    var records = Path.Combine(library.TrackFolder, "Records.json");
    using (var stream = File.Create(records))
    {
      SyntheticLocationExports.Records(stream, SyntheticLocationExports.Track(MidnightA, Start.Latitude, Start.Longitude, 130_000, 2, 1));
    }

    var commits = 0;
    var mergedDaysSeenDuringReading = 0L;
    new ReadLocationsStageExecutor().ReadFile(library.Path, records, commit =>
    {
      using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
      using (var transaction = connection.BeginTransaction())
      using (var command = connection.CreateCommand())
      {
        command.Transaction = transaction;
        commit.Apply(command);
        transaction.Commit();
      }

      commits++;
      if (commits == 1)
      {
        // Merging runs on what the first commit gave while the file is still being read.
        Merge(library);
        mergedDaysSeenDuringReading = library.Scalar<long>("SELECT COUNT(*) FROM timeline_days;");
      }
    }, CancellationToken.None);
    Check(commits >= 3, $"130,000 positions are committed at most 50,000 at a time; {commits} commits.");
    Check(mergedDaysSeenDuringReading >= 1, "A day was merged before the file was read to its end.");
    Equal(library.Scalar<long>("SELECT SUM(point_count) FROM location_chunks;"), 130_000L, "Every position is stored once.");
    Check(library.Scalar<long>("SELECT MAX(seq) FROM location_chunks;") >= 1, "A day committed in pieces keeps each piece as its own chunk.");
  }

  private static void MergesDaysAndAsksForTheirPhotosToBePlaced()
  {
    using var library = new StoryTestLibrary();
    var withoutGps = library.AddItem("2024-06-03T12:30:03");
    var withGps = library.AddItem("2024-06-03T12:31:03", lat: 59.9, lon: 10.7);
    var otherYear = library.AddItem("2023-06-03T12:30:03");
    var setByHand = library.AddItem("2022-01-01T10:00:00");
    library.Execute("INSERT INTO item_capture_time_intent (minnex_item_id, kind, local_datetime, how, change_id) VALUES ($id, 'datetime', '2024-06-03T15:00:00', 'by_hand', 'change_1');", ("$id", setByHand));
    Read(library, LocationImports.Find([WriteHistoryFolder(library)]));
    var derivations = new EngineDerivationRequests();
    MergeUntilClean(library, derivations);
    Equal(library.Scalar<long>("SELECT point_count FROM timeline_days WHERE day_utc = '2024-06-03';"), 1_200L, "The day's timeline holds its positions.");
    var offsets = library.Scalar<string>("SELECT offsets FROM timeline_days WHERE day_utc = '2024-06-03';");
    Check(offsets.StartsWith("[[0,120]", StringComparison.Ordinal) && offsets.Contains(",60]", StringComparison.Ordinal),
        $"Oslo's offset (from the visits' zones and the job's zone) holds from the day's start, a London visit's while it lasts: {offsets}.");
    Check(library.Scalar<long>("SELECT travelled_m FROM timeline_days WHERE day_utc = '2024-06-03';") is > 3_000 and < 4_000, "Walking 3 m every 30 seconds for 10 hours is about 3.6 km.");
    var stays = library.Scalar<long>("SELECT COUNT(*) FROM stays WHERE found_from_positions = 0;");
    Equal(stays, 4L, "The month's visit and the backup's three visits make four stays.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM visits WHERE stay_id IS NULL;"), 0L, "Every visit has its stay.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM moves WHERE from_stay_id IS NOT NULL AND to_stay_id IS NOT NULL;"), 2L, "Every move joins its stays.");
    var requested = derivations.Take(_ => false).Single();
    Equal(requested.Derivation, EngineDerivationRequests.TimelinePlaces, "The photos around changed days are asked to be placed again.");
    Check(requested.MinnexItemIds.Contains(withoutGps) && !requested.MinnexItemIds.Contains(withGps) && !requested.MinnexItemIds.Contains(otherYear),
        "Only photos without GPS of their own, near the changed days, are asked for.");
    Check(requested.MinnexItemIds.Contains(setByHand), "A photo whose time the user set on a changed day is asked for too.");

    var version = library.Scalar<long>("SELECT version FROM timeline_days WHERE day_utc = '2024-06-03';");
    library.Execute("INSERT INTO timeline_dirty_days (day_utc, version) VALUES ('2024-06-03', 1);");
    Merge(library, derivations: derivations);
    Check(library.Scalar<long>("SELECT version FROM timeline_days WHERE day_utc = '2024-06-03';") == version + 1 && !derivations.AnyPending,
        "A day merged again without a change asks for no photo to be placed again.");
  }

  private static string WriteHistoryFolder(StoryTestLibrary library)
  {
    WriteHistory(library);
    return library.TrackFolder;
  }

  private static void LeavesADayChangedDuringAMergeDirty()
  {
    using var library = new StoryTestLibrary();
    Read(library, LocationImports.Find([WriteHistoryFolder(library)]));
    var executor = new MergeTimelineStageExecutor();
    var items = new[] { new PipelineWorkItem("work_merge", 0, null, null, null) };
    var pass = executor.Pass(library.Path, "job_locations", Job([]), items, CancellationToken.None);

    // A reading commits to the day after the pass read it.
    library.Execute("UPDATE timeline_dirty_days SET version = version + 1 WHERE day_utc = '2024-06-03';");
    Commit(library, pass);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM timeline_dirty_days WHERE day_utc = '2024-06-03';"), 1L, "A day that changed while it was merged stays dirty.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM timeline_dirty_days WHERE day_utc = '2024-06-04';"), 0L, "The others are clean.");

    // Two passes read the day; the one committing second does not write over the first.
    var first = new MergeTimelineStageExecutor(utcNow: () => new DateTimeOffset(2024, 7, 1, 10, 0, 0, TimeSpan.Zero)).Pass(library.Path, "job_locations", Job([]), items, CancellationToken.None);
    var second = new MergeTimelineStageExecutor(utcNow: () => new DateTimeOffset(2024, 7, 1, 11, 0, 0, TimeSpan.Zero)).Pass(library.Path, "job_locations", Job([]), items, CancellationToken.None);
    Commit(library, first);
    var version = library.Scalar<long>("SELECT version FROM timeline_days WHERE day_utc = '2024-06-03';");
    Commit(library, second);
    Equal(library.Scalar<long>("SELECT version FROM timeline_days WHERE day_utc = '2024-06-03';"), version, "A pass that another pass overtook leaves the day as that pass wrote it.");
    Equal(library.Scalar<string>("SELECT merged_at FROM timeline_days WHERE day_utc = '2024-06-03';"), "2024-07-01T10:00:00.0000000Z", "The overtaken pass writes nothing over the day.");
  }

  private static IReadOnlyList<StageItemResult> Commit(StoryTestLibrary library, StageBatchCommit commit)
  {
    using var connection = PipelineSqlite.OpenReadWrite(library.Path);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var results = commit(command);
    transaction.Commit();
    return results;
  }

  private static void PlacesPhotosFromTheTimelineAndItsStays()
  {
    using var library = new StoryTestLibrary();
    var walking = library.AddItem("2024-06-03T12:30:03");
    var atHome = library.AddItem("2024-06-03T08:00:03");
    var withZone = library.AddItem("2024-06-03T10:30:03Z");
    var night = library.AddItem("2024-06-03T02:00:03");
    Read(library, LocationImports.Find([WriteHistoryFolder(library)]));
    MergeUntilClean(library);

    // The subtask the pass counts its places on.
    library.Execute("""
        INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
        VALUES ('job_places', 'import', 'Places', 'running', '["place_in_time"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', '2026-01-01T00:00:00.000Z');
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_place_in_time', 'job_places', 'place_in_time', 'Place in Time', '2026-01-01T00:00:00.000Z');
        """);
    var infer = new PlaceInTimeStageExecutor(library.Path, () => new LibraryPlaceSources(), () => library.Changes);
    PipelineEngineTestSupport.RunLaneBatch(infer, library.Path, "job_places", "subtask_place_in_time", PipelineReferenceStages.PlaceInTimeStageId, PlacesTestLibrary.WorkItems([walking, atHome, withZone, night]), default);
    string How(string id) => library.Scalar<string>("SELECT how || '|' || COALESCE(error_m, -1) || '|' || COALESCE(utc_offset_minutes, -1) || '|' || COALESCE(stay_id, '-') FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", id)) ?? "none";
    var walk = How(walking).Split('|');
    Check(walk[0] == "timeline" && int.Parse(walk[1], CultureInfo.InvariantCulture) <= 250 && walk[2] == "120",
        $"A photo with a wall clock and no offset is read at the day's +02:00 and placed between the fixes around 10:30 UTC ({How(walking)}).");
    var expected = SyntheticLocationExports.Track(MidnightA.AddHours(8), Start.Latitude, Start.Longitude, 1_200, 30, 3).First(fix => fix.Utc == MidnightA.AddHours(10).AddMinutes(30));
    Near(library.Scalar<double>("SELECT latitude FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", walking)), expected.Latitude, 1e-5, "It sits where the walk was then.");
    Equal(library.Scalar<string>("SELECT place_source FROM item_places WHERE minnex_item_id = $id;", ("$id", walking)), "timeline", "Its place row says it came from the location history.");
    var home = How(atHome).Split('|');
    Check(home[0] == "visit" && home[3].StartsWith("stay_", StringComparison.Ordinal), $"Before the walk began, the stay at home places the photo ({How(atHome)}).");
    Check(How(withZone).Split('|') is ["timeline", _, "0", _], $"A capture time written with its offset (UTC here) is read at it ({How(withZone)}).");
    Equal(How(night).Split('|')[0], "visit", "At night the stay at home places it too.");
  }

  private static void MergesTheVisitsAndRoutesOfATrackImport()
  {
    using var library = new StoryTestLibrary();
    var visits = Path.Combine(library.TrackFolder, "Visit Records.csv");
    File.WriteAllText(visits, SyntheticRondExports.RondVisits([("Hytta", MidnightA.AddHours(6), MidnightA.AddHours(9), "Europe/Oslo", "60.10000", "10.20000")]));
    var run = Path.Combine(library.TrackFolder, "evening.gpx");
    File.WriteAllText(run, SyntheticTracks.Gpx(new SyntheticRoute(MidnightA.AddHours(17), 60.1, 10.2, 181, HeartRate: null)));
    var records = Path.Combine(library.TrackFolder, "Records.json");
    File.WriteAllText(records, SyntheticLocationExports.Records(SyntheticLocationExports.Track(MidnightA.AddHours(16), 60.1, 10.2, 240, 30, 1)));
    var (tracks, locations) = TrackImports.FindAll([library.TrackFolder]);
    Check(tracks.Count == 2 && locations.Single() == records, "The visit CSV and the run are track files; the records a location history.");
    Read(library, locations);
    MergeUntilClean(library);
    var trackItems = tracks.Select((path, index) => new PipelineWorkItem($"work_track_{index}", index, path, null, null)).ToArray();
    var oslo = JsonSerializer.SerializeToElement(new { timeZone = "Europe/Oslo" });
    PipelineEngineTestSupport.RunLaneBatch(new ReadTracksStageExecutor(), library.Path, "job_tracks", "subtask_read_tracks", StoryStageContracts.ReadTracksStageId, trackItems, oslo);
    PipelineEngineTestSupport.RunLaneBatch(new MergeWorkoutsStageExecutor(), library.Path, "job_tracks", "subtask_merge_workouts", StoryStageContracts.MergeWorkoutsStageId, trackItems, oslo);
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    PipelineDagEdge[] Edges(PipelineJobCreationRequest request) =>
        new PipelineDagResolver(registry).Resolve(new PipelineDagResolutionRequest(request.EnabledStageIds, request.EnabledGates)).Edges.Where(edge => edge.ToStageId == LocationStageContracts.MergeTimelineStageId).ToArray();
    Check(Edges(TrackImports.JobRequest(tracks, null, null)) is [{ FromStageId.Value: "merge_workouts", FieldName.Value: "activities", DependencyType: PipelineDagDependencyType.OptionalGate }],
        "In a track import merge_timeline takes its items after merge_workouts.");
    Check(Edges(LocationImports.JobRequest(locations, null, null)) is [{ FromStageId.Value: "read_locations", FieldName.Value: "timeline_input", DependencyType: PipelineDagDependencyType.OptionalGate }],
        "In a location import merge_timeline takes the reading's commits.");
    PipelineEngineTestSupport.RunLaneBatch(new MergeTimelineStageExecutor(), library.Path, "job_tracks", "subtask_merge_timeline", LocationStageContracts.MergeTimelineStageId, trackItems, oslo);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM stays WHERE visit_id LIKE 'track_file_%';"), 1L, "The CSV's visit becomes a stay.");
    var workout = library.Scalar<string>("SELECT id FROM activities;");
    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      Check(TimelineReads.Window(connection, [DayA]).Count > 0 && library.Scalar<string>("SELECT workouts FROM timeline_days WHERE day_utc = '2024-06-03';") is { Length: > 0 },
          "The day with the run was merged again with the workout's route.");
      var inputs = TimelineReads.DayInputs(connection, DayA);
      var mergedDay = TimelineMerge.Merge(inputs, (_, _) => 120);
      Check(mergedDay.Points.Count(point => point.Kind == LocationPointKind.Route) == 181, "Within the run's span its route is the timeline.");
    }

    var version = library.Scalar<long>("SELECT version FROM timeline_days WHERE day_utc = '2024-06-03';");
    library.Execute("UPDATE activities SET updated_at = '2030-01-01T00:00:00Z' WHERE id = $id;", ("$id", workout));
    Merge(library);
    Equal(library.Scalar<long>("SELECT version FROM timeline_days WHERE day_utc = '2024-06-03';"), version + 1, "A day whose workout changed is merged again, though nothing marked it dirty.");
  }

  private static void SeesAVisitOfWeeksFromEachOfItsDays()
  {
    using var library = new StoryTestLibrary();
    File.WriteAllText(Path.Combine(library.TrackFolder, "Visit Records.csv"), SyntheticRondExports.RondVisits(
        [("Hytta", MidnightA.AddHours(15), MidnightA.AddDays(20).AddHours(11), "Europe/Oslo", "60.10000", "10.20000"), ("Kafé", MidnightA.AddDays(25).AddHours(12), MidnightA.AddDays(25).AddHours(13), "Europe/Oslo", "59.92000", "10.75000")]));
    var tracks = TrackImports.Find([library.TrackFolder]);
    var items = tracks.Select((path, index) => new PipelineWorkItem($"work_track_{index}", index, path, null, null)).ToArray();
    PipelineEngineTestSupport.RunLaneBatch(new ReadTracksStageExecutor(), library.Path, "job_tracks", "subtask_read_tracks", StoryStageContracts.ReadTracksStageId, items, Job([]));
    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      var reach = TimelineReads.LongestVisitDays(connection);
      Equal(reach, 21, "The longest visit, 19 days and 20 hours, sets how far back a read of visits looks: 20 whole days and one more.");
      Check(TimelineReads.DayInputs(connection, DayA.AddDays(12), reach).Visits.Count == 1, "A day in the middle of a visit of weeks reads it.");
      Check(TimelineReads.DayInputs(connection, DayA.AddDays(25), reach).Visits.Count == 1, "A later day reads only its own visit.");
    }

    var atTheCabin = library.AddItem("2024-06-15T12:00:03");
    var derivations = new EngineDerivationRequests();
    MergeUntilClean(library, derivations);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM stays;"), 2L, "The visit of weeks is one stay, written by the day it began.");
    Check(derivations.Take(_ => false).Any(request => request.MinnexItemIds.Contains(atTheCabin)),
        "A photo in the middle of the visit of weeks is asked to be placed again, though only the day the stay began writes it.");
  }

  /// <summary>
  /// Importing a photo folder alongside a dedicated fitness folder containing .fit, .gpx, and .tcx tracks (and zero photos):
  /// excludes all three track formats from skippedFiles.kinds, reports them positively in skippedFiles.trackFiles,
  /// ingests all three formats into workouts and timeline days, matches GPS-less photos to workouts with inferred GPS
  /// (including .tcx parity), keeps original track files untouched, and cleanly removes everything on Undo.
  /// </summary>
  private static void TwoFolderImportReadsTracksReportsThemMatchesPhotoAndUndoes()
  {
    using var library = new StoryTestLibrary();
    var photoFolder = Path.Combine(library.Root, "photos");
    var fitnessFolder = Path.Combine(library.Root, "fitness");
    Directory.CreateDirectory(photoFolder);
    Directory.CreateDirectory(fitnessFolder);

    // One minimal valid photo in photoFolder and zero photos in fitnessFolder.
    File.WriteAllBytes(Path.Combine(photoFolder, "hike.jpg"), [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0xFF, 0xD9]);
    File.WriteAllText(Path.Combine(fitnessFolder, "notes.txt"), "training log");

    var gpxPath = Path.Combine(fitnessFolder, "morning.gpx");
    var tcxPath = Path.Combine(fitnessFolder, "afternoon.tcx");
    var fitPath = Path.Combine(fitnessFolder, "evening.fit");
    File.WriteAllText(gpxPath, SyntheticTracks.Gpx(new SyntheticRoute(MidnightA.AddHours(8), 59.91, 10.75, 181, HeartRate: 145), name: "Morning run"));
    File.WriteAllText(tcxPath, SyntheticTracks.Tcx(new SyntheticRoute(MidnightA.AddHours(12), 60.05, 10.80, 181, HeartRate: 150), sport: "Cycling"));
    File.WriteAllBytes(fitPath, SyntheticTracks.Fit(new SyntheticRoute(MidnightA.AddHours(16), 60.15, 10.90, 181, HeartRate: 155), sport: 1));
    var originalGpx = File.ReadAllText(gpxPath);
    var originalTcx = File.ReadAllText(tcxPath);
    var originalFit = File.ReadAllBytes(fitPath);

    // 1. Run Discovery over both folders and verify track classification & ImportDigest summary.
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var creation = new PipelineJobCreationService(library.Path, registry);
    var photoParams = JsonSerializer.SerializeToElement(new Dictionary<string, object>
    {
      [ImportStoryJobs.SourceFoldersParameter] = new[] { photoFolder, fitnessFolder },
      ["timeZone"] = "Europe/Oslo",
    });
    var photoRequest = new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Two-folder import",
        [PipelineReferenceStages.DiscoveryStageId, StoryStageContracts.LinkWorkoutsStageId, LocationStageContracts.MergeTimelineStageId],
        JobParams: photoParams);
    var createdPhotoJob = creation.Create(photoRequest with { EnabledStageIds = [PipelineReferenceStages.DiscoveryStageId] });
    var discoveryScheduler = new PipelineSchedulerService(
        library.Path,
        new PipelineSchedulerOptions(1),
        executorRegistry: new StageExecutorRegistry(
            StoryStages.Executors(null, library.Weather)
                .Append(new DiscoveryStageExecutor(library.Path))));
    discoveryScheduler.Tick();

    var digest = new ImportDigestService(library.Path).Tallies(createdPhotoJob.JobId)!;
    var skippedFiles = digest["skippedFiles"]!.AsObject();
    Equal(skippedFiles["trackFiles"]!.GetValue<long>(), 3L, "All 3 track files (.gpx, .tcx, .fit) are counted positively in skippedFiles.trackFiles.");
    Equal(digest["skipped"]!.GetValue<long>(), 1L, "Only notes.txt stays in the 'left alone' count.");
    var skippedKinds = skippedFiles["kinds"]!.AsArray().Select(node => node!["kind"]!.GetValue<string>()).ToArray();
    Check(skippedKinds.SequenceEqual(["txt"], StringComparer.Ordinal), $"skippedFiles.kinds must exclude .gpx, .tcx, .fit and contain only txt; got [{string.Join(", ", skippedKinds)}].");

    // 2. Start companion workout/location jobs for both selected folders and execute them.
    var storyScheduler = new PipelineSchedulerService(library.Path, new PipelineSchedulerOptions(2), executorRegistry: new StageExecutorRegistry(StoryStages.Executors(null, library.Weather)));
    ImportStoryJobs.Start(photoRequest, createdPhotoJob.JobId, creation, storyScheduler, NullLogger.Instance)!.Wait(TimeSpan.FromSeconds(30));

    var workoutJobId = library.Scalar<string>("SELECT id FROM jobs WHERE name = 'Two-folder import: workouts';");
    var queuedFiles = library.Column($"SELECT file_path FROM job_subtask_items WHERE job_id = '{workoutJobId}' ORDER BY file_path;");
    Equal(queuedFiles.Count, 3, $"All 3 track files from the dedicated fitness folder should be queued; got {queuedFiles.Count}.");
    Check(queuedFiles.Contains(gpxPath) && queuedFiles.Contains(tcxPath) && queuedFiles.Contains(fitPath),
        "Queued workout job must include .gpx, .tcx, and .fit files from fitnessFolder.");

    storyScheduler.Tick();
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 3L, "All 3 workout formats (.gpx, .tcx, .fit) are ingested into activities.");
    var ingestedFormats = library.Column("SELECT format FROM track_files WHERE read_state = 'read' ORDER BY format;");
    Check(ingestedFormats.SequenceEqual(["fit", "gpx", "tcx"], StringComparer.Ordinal),
        $"Expected fit, gpx, and tcx read into track_files; got [{string.Join(", ", ingestedFormats)}].");

    // 3. Match GPS-less photos captured during each workout (GPX, TCX, FIT).
    var gpxPhoto = library.AddItem("2024-06-03T10:15:00", zone: "+02:00");
    var tcxPhoto = library.AddItem("2024-06-03T14:15:00", zone: "+02:00");
    var fitPhoto = library.AddItem("2024-06-03T18:15:00", zone: "+02:00");
    library.RunOnItems(new LinkWorkoutsStageExecutor(), [gpxPhoto, tcxPhoto, fitPhoto]);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_links;"), 3L, "All 3 GPS-less photos match their respective GPX, TCX, and FIT workouts.");

    // Verify GPS inference via PlaceInTimeStageExecutor writes inferred coordinates for all 3 photos (including TCX).
    library.Execute("""
        INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
        VALUES ('job_places_two_folder', 'import', 'Places', 'running', '["place_in_time"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', '2026-01-01T00:00:00.000Z');
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_places_two_folder', 'job_places_two_folder', 'place_in_time', 'Place in Time', '2026-01-01T00:00:00.000Z');
        """);
    var infer = new PlaceInTimeStageExecutor(library.Path, () => new LibraryPlaceSources(), () => library.Changes);
    PipelineEngineTestSupport.RunLaneBatch(infer, library.Path, "job_places_two_folder", "subtask_places_two_folder", PipelineReferenceStages.PlaceInTimeStageId, PlacesTestLibrary.WorkItems([gpxPhoto, tcxPhoto, fitPhoto]), default);
    foreach (var (photoId, expectedLat, label) in new[]
    {
      (gpxPhoto, 59.91, "GPX"),
      (tcxPhoto, 60.05, "TCX"),
      (fitPhoto, 60.15, "FIT"),
    })
    {
      var inferredLat = library.Scalar<double?>("SELECT latitude FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", photoId));
      var how = library.Scalar<string>("SELECT how FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", photoId));
      Equal(how, "route", $"{label} photo should be placed from its matched workout route.");
      Check(inferredLat is { } lat && lat >= expectedLat && lat <= expectedLat + 0.15,
          $"Expected inferred GPS in [{expectedLat}, {expectedLat + 0.15}] for {label} photo; got {inferredLat?.ToString(CultureInfo.InvariantCulture) ?? "null"}.");
    }

    // 4. Verify original files are untouched (read-only contract).
    Equal(File.ReadAllText(gpxPath), originalGpx, "Original .gpx file must remain unchanged.");
    Equal(File.ReadAllText(tcxPath), originalTcx, "Original .tcx file must remain unchanged.");
    Check(File.ReadAllBytes(fitPath).SequenceEqual(originalFit), "Original .fit file must remain unchanged.");

    // 5. Verify clean Undo removes imported tracks, activities, and links.
    var undo = ImportUndo.Undo(
        library.Path,
        createdPhotoJob.JobId,
        () => DateTimeOffset.Parse("2026-12-19T12:00:00.000Z", CultureInfo.InvariantCulture),
        new EngineDerivationRequests(library.Path),
        new ImportUndoParts(Photos: false, Workouts: true, Locations: false))!.Value;
    Equal(undo.Plan.Workouts?.Count, 3, "Undo plan removes all 3 workouts.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 0L, "All activities removed after undo.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_files;"), 0L, "All track_files removed after undo.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_links;"), 0L, "All activity_links removed after undo.");
  }

  /// <summary>
  /// A photo import of a folder that also holds workouts and a location history starts the track import's two jobs
  /// for them; an import that runs no stage using them starts none.
  /// </summary>
  private static void StartsTheWorkoutAndLocationJobsOfAPhotoImport()
  {
    using var library = new StoryTestLibrary();
    var run = Path.Combine(library.TrackFolder, "Athletics", "evening.gpx");
    Directory.CreateDirectory(Path.GetDirectoryName(run)!);
    File.WriteAllText(run, SyntheticTracks.Gpx(new SyntheticRoute(MidnightA.AddHours(17), 60.1, 10.2, 181, HeartRate: null)));
    var records = Path.Combine(library.TrackFolder, "Records.json");
    File.WriteAllText(records, SyntheticLocationExports.Records(SyntheticLocationExports.Track(MidnightA.AddHours(16), 60.1, 10.2, 240, 30, 1)));
    File.WriteAllBytes(Path.Combine(library.TrackFolder, "photo.jpg"), [0xFF, 0xD8, 0xFF, 0xD9]);
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var creation = new PipelineJobCreationService(library.Path, registry);
    var scheduler = new PipelineSchedulerService(library.Path, new PipelineSchedulerOptions(1), executorRegistry: new StageExecutorRegistry(StoryStages.Executors(null, library.Weather)));
    var folders = JsonSerializer.SerializeToElement(new Dictionary<string, object> { [ImportStoryJobs.SourceFoldersParameter] = new[] { library.TrackFolder } });
    var photos = new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Photos",
        [PipelineReferenceStages.DiscoveryStageId, StoryStageContracts.LinkWorkoutsStageId, LocationStageContracts.MergeTimelineStageId],
        JobParams: folders);

    ImportStoryJobs.Start(photos, "job_photos", creation, scheduler, NullLogger.Instance)!.Wait(TimeSpan.FromSeconds(30));

    Equal(library.Scalar<long>("SELECT COUNT(*) FROM jobs;"), 2L, "The import starts one workout job and one location job.");
    var workoutJob = library.Scalar<string>("SELECT id FROM jobs WHERE name = 'Photos: workouts';");
    Equal(library.Scalar<string>("SELECT file_path FROM job_subtask_items WHERE job_id = $job;", ("$job", workoutJob)), run, "The workout job reads the GPX below the source folder.");
    Check(library.Scalar<string>("SELECT job_params FROM jobs WHERE name = 'Photos: location histories';").Contains("Records.json", StringComparison.Ordinal),
        "The location job reads the location history below the source folder.");
    Equal(
        library.Scalar<string>("SELECT group_concat(own, ';') FROM (SELECT json_extract(job_params, '$.importJobId') || '/' || json_extract(job_params, '$.importPart') AS own FROM jobs ORDER BY name);"),
        "job_photos/location histories;job_photos/workouts",
        "Both jobs name the import they belong to and what they read.");
    Check(ImportStoryJobs.Start(photos with { EnabledStageIds = [PipelineReferenceStages.DiscoveryStageId] }, "job_photos", creation, scheduler, NullLogger.Instance) is null,
        "An import that runs no stage using workouts or location histories starts no walk.");
  }

  private static void RunsBothImportsThroughTheEngine()
  {
    using var library = new StoryTestLibrary();
    var (records, semantic, rond, logger) = WriteHistory(library);
    File.WriteAllText(Path.Combine(library.TrackFolder, "Visit Records.csv"), SyntheticRondExports.RondVisits([("Hytta", MidnightA.AddDays(3).AddHours(6), MidnightA.AddDays(3).AddHours(9), "Europe/Oslo", "60.10000", "10.20000")]));
    var (tracks, locations) = TrackImports.FindAll([library.TrackFolder]);
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var creation = new PipelineJobCreationService(library.Path, registry);
    var locationJob = creation.Create(LocationImports.JobRequest(locations, "Europe/Oslo", null));
    var trackJob = creation.Create(TrackImports.JobRequest(tracks, "Europe/Oslo", null));
    var engine = new PipelineSchedulerService(library.Path, new PipelineSchedulerOptions(2), executorRegistry: new StageExecutorRegistry(StoryStages.Executors(null, library.Weather)));
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM job_subtask_items WHERE job_id = $job;", ("$job", locationJob.JobId)), 0L,
        "A location import starts without seed items: read_locations makes its items as it reads.");
    var seeded = LocationImports.JobRequest(locations, "Europe/Oslo", null) with { SeedItems = [new PipelineSeedItem(FilePath: records)] };
    try
    {
      creation.Create(seeded);
      throw new InvalidOperationException("A location import with seed items should be refused.");
    }
    catch (PipelineJobCreationException refused)
    {
      Equal(refused.Rule, "seed_items_with_generator", "A location import takes no seed items.");
    }
    engine.Tick();
    var states = new PipelineJobStateService(library.Path);
    Equal(states.GetJobState(locationJob.JobId).DerivedState, JobState.Completed, "The location import completes.");
    Equal(states.GetJobState(trackJob.JobId).DerivedState, JobState.Completed, "The track import completes, merge_timeline included.");
    var read = states.GetJobState(locationJob.JobId).Subtasks.Single(subtask => subtask.StageId == LocationStageContracts.ReadLocationsStageId);
    Check(read.Counts.CompletedItems >= 4, "read_locations emits an item per commit.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM timeline_dirty_days;"), 0L, "Every day the imports changed is merged.");
    Check(library.Scalar<long>("SELECT COUNT(*) FROM timeline_days;") >= 4 && library.Scalar<long>("SELECT COUNT(*) FROM stays WHERE visit_id LIKE 'track_file_%';") == 1,
        "The days of both imports are merged, the track import's visit included.");
  }
}
