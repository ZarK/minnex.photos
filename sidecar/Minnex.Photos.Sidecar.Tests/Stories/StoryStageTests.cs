using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// The time and place stories as stages and queries on a real library database: track import and
/// workouts, links and clock corrections, route intent, trips, day summaries and chapters, weather,
/// the facet sources, the detail parts and the calendar queries.
/// </summary>
internal static class StoryStageTests
{
  /// <summary>A northbound route of one hour from 08:00 UTC (10:00 in Oslo), one point every 10 s, 0.001° a step.</summary>
  private static readonly SyntheticRoute MorningRun = new(Utc(2024, 6, 1, 8), 60.0, 10.0, 361);

  public static async Task RunAsync()
  {
    TrackImportReadsFilesAndKeepsOneWorkoutPerSession();
    TrackImportRunsThroughTheEngine();
    LinksPhotosToWorkoutsAndCorrectsCameraClocks();
    RouteIntentPlacesLeavesOutAndBringsBack();
    KeepsPhotosWhereTheRoutePutsThem();
    FindsTripsWithStableIds();
    SummarizesDaysIncrementallyAndPlansChapters();
    ChaptersAnswerFromTheLastIndexWhileANewOneIsRead();
    await WeatherLooksUpOnlyWhenTurnedOnAsync();
    TurningWeatherOnAsksForTheDaysAndTripsOfThePhotosItTold();
    FacetSourcesGiveStableLeaves();
    DetailPartsAndQueriesAnswer();
    WorkoutPagesGoOnWhereTheLastEnded();
    TripsAreToldByThePhotosTheLibraryShows();
    PhotosAnImportHasNotFusedMakeNoTripAndNoDay();
    OnThisDayFindsEachEarlierYearByItsDate();
    ComingUpAndYearAfterYearListEveryDay();
    await SpecialDaysFollowTheChecksForSensitiveContentAsync();
    FindsTripsAroundTheChangedDaysAsAWholePassWould();
    TripsJoinWhenAPhotoThatKeptThemApartGoes();
    AHomeOfTheUsersOwnFindsTheTripsOfItsMonthsAgain();
    PassesOfTwoJobsTakeTurns();
    APhotoMergedAwayWhileATripsPassReadsItIsFoundAgainAround();
    TripPropertyTests.Run();
    DayPropertyTests.Run();
  }

  private static JsonElement OsloJob() => JsonSerializer.SerializeToElement(new { timeZone = "Europe/Oslo" });

  /// <summary>Writes the morning run as GPX and as a shorter TCX of the same session, a FIT ride the next day and a visit timeline.</summary>
  private static string[] WriteTracks(StoryTestLibrary library)
  {
    var folder = library.TrackFolder;
    var gpx = Path.Combine(folder, "morning.gpx");
    File.WriteAllText(gpx, SyntheticTracks.Gpx(MorningRun));
    var tcx = Path.Combine(folder, "watch.tcx");
    File.WriteAllText(tcx, SyntheticTracks.Tcx(MorningRun.From(30, 100) with { HeartRate = null }));
    var fit = Path.Combine(folder, "ride.fit");
    File.WriteAllBytes(fit, SyntheticTracks.Fit(new SyntheticRoute(Utc(2024, 6, 2, 9), 59.9, 10.7, 181), sport: 2));
    var visits = Path.Combine(folder, "timeline.csv");
    File.WriteAllText(visits, SyntheticTracks.VisitsCsv(new[]
    {
      ("Café", Utc(2024, 6, 1, 11), Utc(2024, 6, 1, 12), 60.36123, 10.00012),
      ("Beach", Utc(2024, 6, 2, 13), Utc(2024, 6, 2, 16), 59.91234, 10.75678),
    }));
    File.WriteAllText(Path.Combine(folder, "notes.txt"), "not a track");
    return new[] { gpx, tcx, fit, visits };
  }

  private static void TrackImportReadsFilesAndKeepsOneWorkoutPerSession()
  {
    using var library = new StoryTestLibrary();
    var files = WriteTracks(library);
    Check(TrackImports.Find(new[] { library.TrackFolder }).SequenceEqual(files.Order(StringComparer.OrdinalIgnoreCase)), "A folder gives its GPX, TCX, FIT and track CSV files, and no other file.");

    var read = library.RunOnFiles(new ReadTracksStageExecutor(), files, OsloJob());
    Check(read.All(result => result.Result.Success), $"Every track file is read: {string.Join("; ", read.Select(result => result.Result.ErrorMessage))}");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM track_files WHERE read_state = 'read';"), 4L, "Each file is recorded as read.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_sources;"), 3L, "The GPX, TCX and FIT files each give a workout source.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM visits;"), 2L, "The timeline gives its visits.");
    Equal(library.Scalar<long>("SELECT utc_offset_minutes FROM activity_sources WHERE format = 'gpx';"), 120L, "The offset comes from the time-zone database: Oslo is UTC+2 in June.");
    var gpxKey = library.ContentKeyOf(files[0])!;
    Equal(library.Scalar<long>("SELECT point_count FROM activity_sources WHERE source_key = $key;", ("$key", gpxKey)), 361L, "The GPX source keeps all its points.");

    var readAt = library.Scalar<string>("SELECT read_at FROM track_files WHERE file_key = $key;", ("$key", gpxKey));
    library.RunOnFiles(new ReadTracksStageExecutor(() => DateTimeOffset.UtcNow.AddHours(1)), new[] { files[0] }, OsloJob());
    Equal(library.Scalar<string>("SELECT read_at FROM track_files WHERE file_key = $key;", ("$key", gpxKey)), readAt, "A file with the same size and time is not read again.");

    var merge = new MergeWorkoutsStageExecutor(library.Changes);
    library.RunOnFiles(merge, files);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 2L, "The GPX and TCX of one session are one workout; the ride is another.");
    var run = library.Scalar<string>("SELECT id FROM activities WHERE local_date = '2024-06-01';");
    Equal(library.Scalar<long>("SELECT source_count FROM activities WHERE id = $id;", ("$id", run)), 2L, "The session's workout has both sources.");
    Equal(library.Scalar<string>("SELECT richest_source_key FROM activities WHERE id = $id;", ("$id", run)), gpxKey, "The source with more route points gives the numbers.");
    Check(library.Scalar<long>("SELECT distance_m FROM activities WHERE id = $id;", ("$id", run)) is > 39_000 and < 41_000, "The distance is summed from the route: 360 steps of 0.001° is about 40 km.");
    Equal(library.Scalar<string>("SELECT sport FROM activities WHERE local_date = '2024-06-02';"), "cycling", "The FIT session's sport is read.");
    Check(library.Scalar<byte[]>("SELECT route_simplified FROM activities WHERE id = $id;", ("$id", run)) is { Length: > 5 }, "The simplified route is stored as a BLOB.");

    library.RunOnFiles(merge, files);
    Equal(library.Scalar<string>("SELECT id FROM activities WHERE local_date = '2024-06-01';"), run, "A second pass keeps the workout's id.");

    // The TCX changes on disk: read again, the session keeps its workout id.
    File.WriteAllText(files[1], SyntheticTracks.Tcx(MorningRun.From(40, 90) with { HeartRate = null }));
    library.RunOnFiles(new ReadTracksStageExecutor(), new[] { files[1] }, OsloJob());
    library.RunOnFiles(merge, files);
    Equal(library.Scalar<string>("SELECT id FROM activities WHERE local_date = '2024-06-01';"), run, "A re-read source keeps its workout.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 2L, "Re-reading a file makes no new workout.");

    var broken = Path.Combine(library.TrackFolder, "broken.gpx");
    File.WriteAllText(broken, "<gpx><trk><trkseg><trkpt lat=\"60\"");
    var failed = library.RunOnFiles(new ReadTracksStageExecutor(), new[] { broken }, OsloJob());
    Check(!failed[0].Result.Success && library.ReadStateOf(broken) == "failed", "A file that cannot be read fails its item and is recorded as failed.");
  }

  private static void TrackImportRunsThroughTheEngine()
  {
    using var library = new StoryTestLibrary();
    var files = WriteTracks(library);
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var created = new PipelineJobCreationService(library.Path, registry).Create(TrackImports.JobRequest(files, "Europe/Oslo", null));
    var engine = new PipelineSchedulerService(
        library.Path,
        new PipelineSchedulerOptions(1),
        executorRegistry: new StageExecutorRegistry(StoryStages.Executors(null, library.Weather)));
    engine.Tick();
    var state = new PipelineJobStateService(library.Path).GetJobState(created.JobId);
    Equal(state.DerivedState, JobState.Completed, "The track import job completes.");
    var read = state.Subtasks.Single(subtask => subtask.StageId == StoryStageContracts.ReadTracksStageId);
    Equal(read.Counts.CompletedItems, 4, "Every track file is an item of read_tracks.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activities;"), 2L, "merge_workouts runs after the files are read.");
  }

  /// <summary>
  /// A camera whose clock runs 30 minutes ahead: three photos with GPS lie 30 minutes of route away
  /// from where their clock puts them, so the photo without GPS is placed at its corrected time.
  /// </summary>
  private static void LinksPhotosToWorkoutsAndCorrectsCameraClocks()
  {
    using var library = new StoryTestLibrary();
    ImportMorningRun(library);
    var run = library.Scalar<string>("SELECT id FROM activities;");
    var gps = new List<string>();
    foreach (var minutes in new[] { 5, 10, 20 })
    {
      var (lat, lon) = MorningRun.At(minutes * 60);
      gps.Add(library.AddItem(Local(minutes + 30), lat: lat, lon: lon, camera: "Cam"));
    }

    var placed = library.AddItem(Local(45), camera: "Cam");
    var ownOffset = library.AddItem(Local(50), camera: "Phone", zone: "+02:00");
    var later = library.AddItem("2024-06-01T13:00:00", camera: "Cam");
    var dateOnly = library.AddItem("2024-06-01", precision: "date", camera: "Cam");

    library.RunOnItems(new LinkWorkoutsStageExecutor(library.Changes), library.AllItems());
    Equal(library.Scalar<long>("SELECT shift_minutes FROM clock_corrections WHERE activity_id = $id AND camera_model = 'Cam';", ("$id", run)), -30L, "The camera's GPS items prove a clock 30 minutes ahead.");
    Equal(library.Scalar<long>("SELECT clock_shift_minutes FROM activity_links WHERE minnex_item_id = $id;", ("$id", placed)), -30L, "The photo without GPS takes the correction.");
    Equal(library.Scalar<long>("SELECT places_item FROM activity_links WHERE minnex_item_id = $id;", ("$id", placed)), 1L, "Its route position places it.");
    Near(library.Scalar<double>("SELECT route_latitude FROM activity_links WHERE minnex_item_id = $id;", ("$id", placed)), MorningRun.At(15 * 60).Latitude, 1e-5, "It sits where the route was at its corrected time.");
    Near(library.Scalar<double>("SELECT seconds_from_start FROM activity_links WHERE minnex_item_id = $id;", ("$id", ownOffset)), 50 * 60, 0.5, "A photo with its own offset is linked at its UTC time.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_links WHERE minnex_item_id IN ($a, $b);", ("$a", later), ("$b", dateOnly)), 0L, "A photo hours later and a date-only photo are not linked.");
    Check(library.Changes.ItemsOf(StoryFacets.WorkoutDimension).SetEquals(gps.Append(placed).Append(ownOffset)), "The linked items are published with the Workouts dimension.");

    // A pass over one item links it with the neighbours that share its workout, and writes nothing new.
    library.Changes.Clear();
    library.RunOnItems(new LinkWorkoutsStageExecutor(library.Changes), new[] { placed });
    Equal(library.Scalar<long>("SELECT clock_shift_minutes FROM activity_links WHERE minnex_item_id = $id;", ("$id", placed)), -30L, "The correction holds when only one item of the workout is in the pass.");
    Equal(library.Changes.All.Count, 0, "Nothing changed, so nothing is published.");

    // The item's time moves out of the workout: its link goes.
    library.Execute("UPDATE minnex_items SET captured_at = '2024-06-01T18:00:00' WHERE id = $id;", ("$id", placed));
    library.RunOnItems(new LinkWorkoutsStageExecutor(library.Changes), new[] { placed });
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM activity_links WHERE minnex_item_id = $id;", ("$id", placed)), 0L, "An item moved out of the workout loses its link.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM clock_corrections;"), 0L, "Without a photo to place, the camera correction goes too.");
  }

  /// <summary>Local wall-clock time in Oslo, minutes after 10:00 on the morning of the run.</summary>
  private static string Local(int minutesAfterTen) => new DateTime(2024, 6, 1, 10, 0, 0).AddMinutes(minutesAfterTen).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

  private static void ImportMorningRun(StoryTestLibrary library)
  {
    var gpx = Path.Combine(library.TrackFolder, "morning.gpx");
    File.WriteAllText(gpx, SyntheticTracks.Gpx(MorningRun));
    library.RunOnFiles(new ReadTracksStageExecutor(), new[] { gpx }, OsloJob());
    library.RunOnFiles(new MergeWorkoutsStageExecutor(), new[] { gpx });
  }

  private static void RouteIntentPlacesLeavesOutAndBringsBack()
  {
    using var library = new StoryTestLibrary();
    ImportMorningRun(library);
    var run = library.Scalar<string>("SELECT id FROM activities;");
    var photo = library.AddItem(Local(15), camera: "Cam");
    var other = library.AddItem(Local(25), camera: "Cam");
    var elsewhere = library.AddItem("2024-06-01T18:00:00", camera: "Cam");
    library.RunOnItems(new LinkWorkoutsStageExecutor(), library.AllItems());
    var (intent, _) = LibraryIdentityIntent.Create(library.Path, "host_test");
    IntentCommandResult Run(string command, object? payload, params string[] targets) => RunOnWorkoutPage(intent, command, payload, targets);
    string Fails(string command, object? payload, params string[] targets) => FailsOnWorkoutPage(intent, command, payload, targets);

    Equal(Fails("setRoutePosition", new { activityId = run, routeSeconds = 600 }, elsewhere), "payload.activityId", "A photo not linked to the workout cannot be moved along it.");
    Equal(Fails("setRoutePosition", new { activityId = run, routeSeconds = 7_200 }, photo), "payload.routeSeconds", "A time outside the recording is refused.");
    Equal(Fails("setRoutePosition", new { activityId = run }, photo), "payload.routeSeconds", "The route time is required.");

    var placedResult = Run("setRoutePosition", new { activityId = run, routeSeconds = 1_200, km = 99 }, photo);
    Check(placedResult.Derivations.Contains("workout_link") && placedResult.Derivations.Contains("weather"), "A move along the route queues the workout link and the place derivations.");
    Near(library.Scalar<double>("SELECT latitude FROM item_route_intent WHERE minnex_item_id = $id AND kind = 'placed';", ("$id", photo)), MorningRun.At(1_200).Latitude, 1e-5, "The position comes from the route at the chosen time, not from the payload.");
    Near(library.Scalar<double>("SELECT clock_shift_minutes FROM item_route_intent WHERE minnex_item_id = $id;", ("$id", photo)), 5, 0.05, "The shift from its linked time is recorded.");
    Equal(library.Scalar<long>("SELECT has_user_intent FROM minnex_items WHERE id = $id;", ("$id", photo)), 1L, "The item has user intent.");
    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      var loaded = StoryItems.Load(connection, new[] { photo }).Single();
      Near(loaded.HandPlacement!.Position.Latitude, MorningRun.At(1_200).Latitude, 1e-5, "The stories read the hand placement as the item's own position.");
      Check(loaded.HasPlacementOfItsOwn, "A hand placement is a placement of its own.");
    }

    Run("leaveOutOfActivity", new { activityId = run }, other);
    library.RunOnItems(new LinkWorkoutsStageExecutor(), new[] { other });
    Equal(library.Scalar<long>("SELECT left_out FROM activity_links WHERE minnex_item_id = $id;", ("$id", other)), 1L, "A photo left out stays linked but marked left out.");
    Equal(library.Scalar<long>("SELECT places_item FROM activity_links WHERE minnex_item_id = $id;", ("$id", other)), 0L, "Its route position no longer places it.");

    Run("restoreActivityItems", null, run);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_route_intent WHERE kind = 'excluded';"), 0L, "Bring back removes every exclusion of the workout.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_route_intent WHERE kind = 'placed';"), 1L, "Bring back keeps the hand placements.");
    Equal(Fails("restoreActivityItems", null, "activity_missing"), "targets[0]", "Bring back needs a workout that exists.");

    var history = intent.MinnexItemHistory(other, 0, 10);
    Check(
        history.Entries.Select(entry => entry.Text).SequenceEqual(new[] { "Brought back to the workout", "Not from this workout" }),
        $"Leaving out and bringing back are history lines, newest first: {string.Join(" / ", history.Entries.Select(entry => entry.Text))}");
    Equal(intent.MinnexItemHistory(photo, 0, 10).Entries.Single().Text, "Moved along the workout route", "A move along the route is a history line.");
    var undo = Run("undo", new { changeSetId = placedResult.ChangeSetId });
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_route_intent WHERE kind = 'placed';"), 0L, "Undo puts the automatic place back.");
    Check(undo.ChangeSetId is not null, "The undo is a change set of its own.");
  }

  /// <summary>
  /// A camera whose clock runs 30 minutes ahead, with three photos without GPS that the route places at their
  /// corrected times. Keeping one where the route puts it makes that spot the user's own: it no longer follows the
  /// camera's correction, and Put back gives it to the route again.
  /// </summary>
  private static void KeepsPhotosWhereTheRoutePutsThem()
  {
    using var library = new StoryTestLibrary();
    ImportMorningRun(library);
    var run = library.Scalar<string>("SELECT id FROM activities;");
    var gps = new List<string>();
    foreach (var minutes in new[] { 5, 10, 20 })
    {
      var (lat, lon) = MorningRun.At(minutes * 60);
      gps.Add(library.AddItem(Local(minutes + 30), lat: lat, lon: lon, camera: "Cam"));
    }

    // At 15, 20 and 25 minutes into the run once the camera's clock is corrected.
    var kept = library.AddItem(Local(45), camera: "Cam");
    var second = library.AddItem(Local(50), camera: "Cam");
    var third = library.AddItem(Local(55), camera: "Cam");
    var leftOut = library.AddItem(Local(30), camera: "Phone");
    var edge = library.AddItem(Local(65), camera: "Phone");
    var elsewhere = library.AddItem("2024-06-01T18:00:00", camera: "Cam");
    void Link() => library.RunOnItems(new LinkWorkoutsStageExecutor(), library.AllItems());
    Link();
    library.ShowAll();
    var queries = new StoryQueries(library.Path);
    var (intent, _) = LibraryIdentityIntent.Create(library.Path, "host_test");
    IntentCommandResult Run(string command, object? payload, params string[] targets) => RunOnWorkoutPage(intent, command, payload, targets);
    string Fails(string command, object? payload, params string[] targets) => FailsOnWorkoutPage(intent, command, payload, targets);
    JsonNode? SpotOf(string id) => queries.Activity(run)!["items"]!.AsArray().Single(item => item!["minnexItemId"]!.GetValue<string>() == id)!["spot"];
    string KindOf(string id) => SpotOf(id)?["kind"]?.GetValue<string>() ?? "none";
    long Placed() => library.Scalar<long>("SELECT COUNT(*) FROM item_route_intent WHERE kind = 'placed';");
    long PlacedByTheCorrection() => library.Scalar<long>("SELECT placed_items FROM clock_corrections WHERE activity_id = $id AND camera_model = 'Cam';", ("$id", run));
    string LabelOf(string? changeSetId) => library.Scalar<string>("SELECT label FROM intent_change_sets WHERE id = $id;", ("$id", changeSetId));
    Equal(KindOf(kept), "route", "A photo without GPS sits where the route puts it.");
    Equal(KindOf(edge), "none", "A photo taken after the recording has no spot.");
    Equal(PlacedByTheCorrection(), 3L, "The camera's correction places its three photos without GPS.");

    Run("leaveOutOfActivity", new { activityId = run }, leftOut);
    Equal(Fails("keepRoutePosition", new { activityId = run }, elsewhere), "targets[0]", "A photo not linked to the workout is refused.");
    Equal(Fails("keepRoutePosition", new { activityId = "activity_missing" }, kept), "targets[0]", "So is a workout the photo is not linked to.");
    Equal(Fails("keepRoutePosition", new { activityId = run }, leftOut), "targets[0]", "A photo left out of the workout is refused, before the links are made again.");
    Equal(Fails("keepRoutePosition", new { activityId = run }, gps[0]), "targets[0]", "A photo with GPS of its own is not placed by the route.");
    Equal(Fails("keepRoutePosition", new { activityId = run }, kept, edge), "targets[1]", "A photo taken outside the route's recording is refused, and the whole command with it.");
    Equal(Fails("keepRoutePosition", new { activityId = run, routeSeconds = 600 }, kept), "payload.routeSeconds", "The route time is the link's, never one the client sends.");
    Equal(Fails("keepRoutePosition", new { }, kept), "payload.activityId", "The workout is required.");
    Equal(Placed(), 0L, "A refused command writes nothing.");

    // One photo.
    var one = Run("keepRoutePosition", new { activityId = run }, kept);
    Check(one.Derivations.Contains("workout_link") && one.Derivations.Contains("weather"), "Keeping a photo queues the workout link and the place derivations, as a move does.");
    Equal(LabelOf(one.ChangeSetId), "1 photo kept where the route puts it", "The change set has a label of its own.");
    Near(library.Scalar<double>("SELECT route_seconds FROM item_route_intent WHERE minnex_item_id = $id AND kind = 'placed';", ("$id", kept)), 15 * 60, 0.05, "It keeps the route time of its link, with the camera's correction.");
    Near(library.Scalar<double>("SELECT latitude FROM item_route_intent WHERE minnex_item_id = $id AND kind = 'placed';", ("$id", kept)), MorningRun.At(15 * 60).Latitude, 1e-5, "It keeps the position the route gives it there.");
    Equal(library.Scalar<double>("SELECT clock_shift_minutes FROM item_route_intent WHERE minnex_item_id = $id;", ("$id", kept)), 0.0, "No shift from its link is recorded.");
    Equal(KindOf(kept), "hand", "The workout shows it as placed by the user.");
    Equal(intent.MinnexItemHistory(kept, 0, 10).Entries.Single().Text, "Kept where the workout route puts it", "Its history says it was kept, not moved.");
    Equal(Fails("keepRoutePosition", new { activityId = run }, kept), "targets[0]", "A photo the user placed is not kept again.");

    Link();
    Equal(PlacedByTheCorrection(), 2L, "The camera's correction no longer places the kept photo.");
    Equal(library.Scalar<long>("SELECT clock_shift_minutes FROM activity_links WHERE minnex_item_id = $id;", ("$id", kept)), 0L, "Its link goes back to the camera's own clock.");
    Near(SpotOf(kept)!["lat"]!.GetValue<double>(), MorningRun.At(15 * 60).Latitude, 1e-5, "It stays where it was kept.");

    var undone = Run("undo", new { changeSetId = one.ChangeSetId });
    Check(undone.Revert!.Reverted == 1 && Placed() == 0, "Undo takes the kept place away.");
    Link();
    Check(PlacedByTheCorrection() == 3 && KindOf(kept) == "route", "The route places the photo again, with the camera's correction.");

    // Many photos, one named twice.
    var many = Run("keepRoutePosition", new { activityId = run }, second, third, second);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM intent_changes WHERE change_set_id = $id;", ("$id", many.ChangeSetId)), 2L, "Many photos are kept in one change set, each once.");
    Equal(LabelOf(many.ChangeSetId), "2 photos kept where the route puts them", "The label counts them.");
    Near(library.Scalar<double>("SELECT route_seconds FROM item_route_intent WHERE minnex_item_id = $id AND kind = 'placed';", ("$id", third)), 25 * 60, 0.05, "Each keeps the route time of its own link.");
    Check(KindOf(second) == "hand" && KindOf(third) == "hand", "Both are placed by the user.");
    Run("undo", new { changeSetId = many.ChangeSetId });
    Equal(Placed(), 0L, "One undo takes back the whole change set.");

    // Put back.
    Run("keepRoutePosition", new { activityId = run }, kept);
    var putBack = Run("putBack", new { field = IntentRouteCommands.PlacementField }, kept);
    Equal(LabelOf(putBack.ChangeSetId), "Reverted: Kept where the workout route puts it", "Revert says what it reverted.");
    Check(Placed() == 0 && KindOf(kept) == "route", "Put back gives the photo to the route again.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM intent_change_sets WHERE command = 'keepRoutePosition';"), 3L, "Each keep is one change set.");
  }

  private static IntentCommandResult RunOnWorkoutPage(IntentService intent, string command, object? payload, params string[] targets) =>
      intent.Execute(new IntentCommandRequest(command, targets, JsonSerializer.SerializeToElement(payload ?? new { }), "workout_page"));

  /// <summary>The field a command on the workout page is refused for.</summary>
  private static string FailsOnWorkoutPage(IntentService intent, string command, object? payload, params string[] targets)
  {
    try
    {
      RunOnWorkoutPage(intent, command, payload, targets);
    }
    catch (IntentValidationException exception)
    {
      return exception.Field;
    }

    throw new InvalidOperationException($"{command} should fail validation.");
  }

  private static void FindsTripsWithStableIds()
  {
    using var library = new StoryTestLibrary();
    var facts = new TestStoryFacts();
    library.SetSetting(IntentSettings.HomeCountry, "NO");
    for (var day = 1; day <= 6; day++)
    {
      library.AddItem($"2024-05-{day:00}T12:00:00", lat: 59.91, lon: 10.75);
      library.AddItem($"2024-05-{day:00}T15:00:00", lat: 59.912, lon: 10.752);
    }

    var away = new List<string>();
    for (var day = 10; day <= 12; day++)
    {
      var id = library.AddItem($"2024-06-{day:00}T11:00:00", lat: 41.9, lon: 12.49);
      facts.ByItem[id] = new StoryItemFacts(PlaceIds: new[] { "place:rome" }, PlaceName: "Rome", CountryCode: "IT");
      away.Add(id);
    }

    var sameDayNoPlace = library.AddItem("2024-06-11", precision: "date");
    facts.Places["place:rome"] = new TripPlace("Rome", false);
    library.AddItem("2024-06-15T09:00:00", lat: 59.91, lon: 10.75);

    var trips = new FindTripsStageExecutor(facts, library.Changes);
    library.RunOnItems(trips, library.AllItems());
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM trips;"), 1L, "One run away from home is one trip.");
    var tripId = library.Scalar<string>("SELECT id FROM trips;");
    Equal(library.Scalar<string>("SELECT title FROM trips;"), "Italy", "A trip abroad is named after its country.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM trip_items WHERE trip_id = $id;", ("$id", tripId)), 4L, "The trip holds its located items and the date-only item of its days.");
    Equal(library.Scalar<string>("SELECT trip_id FROM trip_items WHERE minnex_item_id = $id;", ("$id", sameDayNoPlace)), tripId, "A date-only item joins the trip by its day.");
    Equal(library.Scalar<string>("SELECT countries FROM trips;"), "[\"IT\"]", "The trip lists its countries.");
    Check(library.Changes.ItemsOf(StoryFacets.TripDimension).SetEquals(away.Append(sameDayNoPlace)), "The trip's items are published with the Trips dimension.");
    Check(library.Changes.ItemsOf(StoryFacets.EventDimension).SetEquals(away.Append(sameDayNoPlace)), "The trip's items are published with the Events dimension too, which the Library groups by.");

    library.Changes.Clear();
    var updatedAt = library.Scalar<string>("SELECT updated_at FROM trips;");
    library.RunOnItems(trips, away);
    Equal(library.Scalar<string>("SELECT id FROM trips;"), tripId, "The trip keeps its id when found again.");
    Equal(library.Scalar<string>("SELECT updated_at FROM trips;"), updatedAt, "An unchanged trip is not written again.");
    Equal(library.Changes.All.Count, 0, "Nothing changed, so nothing is published.");

    var extra = library.AddItem("2024-06-13T10:00:00", lat: 41.91, lon: 12.5);
    library.RunOnItems(trips, new[] { extra });
    Equal(library.Scalar<string>("SELECT id FROM trips;"), tripId, "A trip that grows keeps its id.");
    Equal(library.Scalar<string>("SELECT last_day FROM trips;"), "2024-06-13", "It now ends a day later.");

    // A workout imported after the trip was found, on a day of the trip with no photo taken during it.
    var gpx = Path.Combine(library.TrackFolder, "rome.gpx");
    File.WriteAllText(gpx, SyntheticTracks.Gpx(new SyntheticRoute(Utc(2024, 6, 11, 5), 41.95, 12.4, 61)));
    library.RunOnFiles(new ReadTracksStageExecutor(), new[] { gpx }, JsonSerializer.SerializeToElement(new { timeZone = "Europe/Rome" }));
    var derivations = new EngineDerivationRequests();
    library.RunOnFiles(new MergeWorkoutsStageExecutor(derivations: derivations), new[] { gpx });
    var workout = library.Scalar<string>("SELECT id FROM activities;");
    Equal(library.Scalar<string>("SELECT workout_ids FROM trips;"), "[]", "The trip does not list the workout until it is found again.");
    var asked = derivations.Take(_ => false);
    Equal(asked.Count, 1, "The workout import asks for one derivation.");
    Equal(asked[0].Derivation, EngineDerivationRequests.WorkoutStories, "It asks for the days and trips around the workout again.");
    Equal(asked[0].MinnexItemIds.Count, 1, "One member of the trip on the workout's days is enough, and no photo was linked.");
    Check(library.Scalar<string>("SELECT trip_id FROM trip_items WHERE minnex_item_id = $id;", ("$id", asked[0].MinnexItemIds[0])) == tripId, "The member asked for is of the trip.");
    library.RunOnItems(trips, asked[0].MinnexItemIds);
    Equal(library.Scalar<string>("SELECT workout_ids FROM trips;"), JsonSerializer.Serialize(new[] { workout }), "Found again, the trip lists the workout of its day.");

    library.RunOnFiles(new MergeWorkoutsStageExecutor(derivations: derivations), new[] { gpx });
    Equal(derivations.AnyPending, false, "A workout import that changes nothing asks for nothing.");

    // A library whose workouts were imported before a workout import made its trips again catches up at startup.
    foreach (var stored in new[] { 0, 2 })
    {
      library.Execute("CREATE TABLE IF NOT EXISTS story_rules (id INTEGER PRIMARY KEY CHECK (id = 1), version INTEGER NOT NULL); DELETE FROM story_rules;");
      if (stored > 0)
      {
        library.Execute("INSERT INTO story_rules (id, version) VALUES (1, $version);", ("$version", stored));
      }

      StoryRules.RequestStale(library.Path, derivations);
      var stale = derivations.Take(_ => false);
      Equal(stale.Count, 1, $"A library made by rules {stored} asks for its days and trips again.");
      Check(stale[0].Derivation == EngineDerivationRequests.StoryRules && stale[0].MinnexItemIds.Count == 1
          && library.Scalar<string>("SELECT trip_id FROM trip_items WHERE minnex_item_id = $id;", ("$id", stale[0].MinnexItemIds[0])) == tripId,
          $"Rules {stored}: one member of the trip is asked for, so the trip is found again.");
      StoryRules.RequestStale(library.Path, derivations);
      Equal(derivations.AnyPending, false, $"Rules {stored}: once caught up, a start asks for nothing.");
    }
  }

  private static void SummarizesDaysIncrementallyAndPlansChapters()
  {
    using var library = new StoryTestLibrary();
    var facts = new TestStoryFacts();
    ImportMorningRun(library);
    var home = new List<string>();
    for (var day = 1; day <= 6; day++)
    {
      home.Add(library.AddItem($"2024-05-{day:00}T12:00:00", lat: 59.91, lon: 10.75));
    }

    var during = library.AddItem(Local(20), lat: MorningRun.At(1_200).Latitude, lon: 10.0);
    var rough = library.AddItem("2024-05-01", precision: "month");
    for (var day = 10; day <= 12; day++)
    {
      var id = library.AddItem($"2024-06-{day:00}T11:00:00", lat: 41.9, lon: 12.49);
      facts.ByItem[id] = new StoryItemFacts(CountryCode: "IT");
    }

    library.RunOnItems(new LinkWorkoutsStageExecutor(), library.AllItems());
    library.RunOnItems(new FindTripsStageExecutor(facts), library.AllItems());
    var summarize = new SummarizeDaysStageExecutor(facts, library.Changes);
    library.RunOnItems(summarize, library.AllItems());
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM day_summaries;"), 11L, "One summary per day with items: six in May, the rough month's day, the run, three away.");
    Equal(library.Scalar<long>("SELECT rough_count FROM day_summaries WHERE date = '2024-05-15';"), 1L, "A rough month counts on its representative day.");
    Equal(library.Scalar<string>("SELECT chapter_kind FROM day_summaries WHERE date = '2024-06-11';"), "trip", "The days away are a trip chapter.");
    Equal(library.Scalar<long>("SELECT trip_day FROM day_summaries WHERE date = '2024-06-12';"), 3L, "The trip's third day.");
    var caption = JsonNode.Parse(library.Scalar<string>("SELECT caption FROM day_summaries WHERE date = '2024-06-01';"))!.AsArray();
    Check(caption.Any(bit => bit!["kind"]!.GetValue<string>() == "workout" && bit["target"]!["id"]!.GetValue<string>() == library.Scalar<string>("SELECT id FROM activities;")), "The day of the run names the workout in its caption.");
    var tripCaption = JsonNode.Parse(library.Scalar<string>("SELECT caption FROM day_summaries WHERE date = '2024-06-10';"))!.AsArray();
    Check(tripCaption.Any(bit => bit!["kind"]!.GetValue<string>() == "trip_day" && bit["text"]!.GetValue<string>() == "Day 1 of Italy"), "A trip day says which day of the trip it is.");
    var mayChapter = library.Scalar<string>("SELECT chapter_id FROM day_summaries WHERE date = '2024-05-03';");
    Equal(mayChapter, "month:2024-05/2024-05-01", "The everyday of May is one chapter from its first day.");

    // An item moves from 3 May to 20 May: both days change, nothing else is rewritten.
    var before = library.Scalar<string>("SELECT updated_at FROM day_summaries WHERE date = '2024-06-11';");
    library.Execute("UPDATE minnex_items SET captured_at = '2024-05-20T12:00:00' WHERE id = $id;", ("$id", home[2]));
    library.Changes.Clear();
    library.RunOnItems(new SummarizeDaysStageExecutor(facts, library.Changes, () => DateTimeOffset.UtcNow.AddMinutes(5)), new[] { home[2] });
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM day_summaries WHERE date = '2024-05-03';"), 0L, "The day the item left has no summary.");
    Equal(library.Scalar<long>("SELECT exact_count FROM day_summaries WHERE date = '2024-05-20';"), 1L, "The day it moved to has one.");
    Equal(library.Scalar<string>("SELECT updated_at FROM day_summaries WHERE date = '2024-06-11';"), before, "Days that did not change are not written.");
    Check(library.Changes.ItemsOf(StoryFacets.DayDimension).SetEquals(new[] { home[2] }), "The moved item is published with the Special days dimension.");

    // Chapters of the whole library and of a narrowed view.
    library.ShowAll();
    var chapters = new TimelineChapters(library.Path, facts);
    var ordinals = library.AllItems().Select(library.OrdinalOf).ToArray();
    var all = chapters.Query(ordinals, options: new TimelineChapterOptions(new[] { "trip:" + library.Scalar<string>("SELECT id FROM trips;") + "/2024-06-10" }));
    var list = all["chapters"]!.AsArray();
    Equal(list.Sum(chapter => chapter!["photos"]!.GetValue<int>() + chapter["videos"]!.GetValue<int>()), ordinals.Length, "Every dated item of the view is in one chapter.");
    var trip = list.Single(chapter => chapter!["kind"]!.GetValue<string>() == "trip")!;
    Equal(trip["title"]!.GetValue<string>(), "Italy", "The trip chapter carries the trip's title.");
    Equal(trip["dayCount"]!.GetValue<int>(), 3, "The trip chapter has its three days.");
    Check(trip["hasMap"]!.GetValue<bool>(), "Located items give the chapter a map.");
    Check(trip["captions"]!.AsArray()[0]!["label"]!.GetValue<string>().StartsWith("Day 1 · ", StringComparison.Ordinal), "An open trip chapter's days are labelled by trip day.");
    Check(list.Any(chapter => chapter!["id"]!.GetValue<string>() == mayChapter && chapter["title"] is null), "An everyday chapter has no stored title.");

    var runDay = new[] { library.OrdinalOf(during) };
    var narrowed = chapters.Query(runDay, options: new TimelineChapterOptions(new[] { library.Scalar<string>("SELECT chapter_id FROM day_summaries WHERE date = '2024-06-01';") }));
    var narrowedChapter = narrowed["chapters"]!.AsArray().Single()!;
    Equal(narrowedChapter["photos"]!.GetValue<int>(), 1, "A narrowed view counts only its items.");
    Check(narrowedChapter["captions"]!.AsArray()[0]!["bits"]!.AsArray().Any(bit => bit!["kind"]!.GetValue<string>() == "workout"), "A narrowed day's caption is worked out from the items in view.");
  }

  private static void ChaptersAnswerFromTheLastIndexWhileANewOneIsRead()
  {
    using var library = new StoryTestLibrary();
    var facts = new HeldStoryFacts();
    library.SetSetting(IntentSettings.HomeCountry, "NO");
    library.Execute("""
        INSERT INTO persons (id, name, state, created_by, created_at, updated_at) VALUES
          ('person_anna', 'Anna Berg', 'active', 'user', '2026-01-01', '2026-01-01'),
          ('person_ben', 'Ben Berg', 'active', 'user', '2026-01-01', '2026-01-01');
        """);
    var items = new List<string>();
    for (var day = 1; day <= 4; day++)
    {
      items.Add(library.AddItem($"2024-05-{day:00}T12:00:00", lat: 59.91, lon: 10.75));
      items.Add(library.AddItem($"2024-05-{day:00}T15:00:00", lat: 59.91, lon: 10.75));
    }

    for (var day = 10; day <= 12; day++)
    {
      var away = library.AddItem($"2024-06-{day:00}T11:00:00", lat: 41.9, lon: 12.49);
      facts.ByItem[away] = new StoryItemFacts(CountryCode: "IT", PersonIds: new[] { "person_ben" });
    }

    // Anna is in three photos of May (one names her twice), Ben in one; three of its eight photos are at home.
    library.SetMe("person_owner");
    library.Execute(
        """
        INSERT INTO persons (id, name, state, created_by, created_at, updated_at) VALUES ('person_owner', 'Owner', 'active', 'user', '2026-01-01', '2026-01-01');
        INSERT INTO homes (id, kind, latitude, longitude, radius_m, state, created_at, updated_at) VALUES ('home_mine', 'home', 59.91, 10.75, 80, 'active', '2026-01-01', '2026-01-01');
        INSERT INTO home_stays (id, home_id, person_id, state, created_at, updated_at) VALUES ('home_stay_mine', 'home_mine', 'person_owner', 'active', '2026-01-01', '2026-01-01');
        """);
    facts.ByItem[items[0]] = new StoryItemFacts(WhosePlace: "At home", WhosePlaceBaseline: true, PersonIds: new[] { "person_anna", "person_anna" }, WhosePlaceTarget: "home_mine");
    facts.ByItem[items[1]] = new StoryItemFacts(PersonIds: new[] { "person_anna", "person_ben" });
    facts.ByItem[items[2]] = new StoryItemFacts(WhosePlace: "At home", WhosePlaceBaseline: true, PersonIds: new[] { "person_anna" }, WhosePlaceTarget: "home_mine");
    facts.ByItem[items[3]] = new StoryItemFacts(WhosePlace: "At home", WhosePlaceBaseline: true, WhosePlaceTarget: "home_mine");
    library.RunOnItems(new FindTripsStageExecutor(facts), library.AllItems());
    library.RunOnItems(new SummarizeDaysStageExecutor(facts), library.AllItems());

    var told = 0;
    var chapters = new TimelineChapters(library.Path, facts) { ReloadPause = TimeSpan.Zero, ReloadWait = TimeSpan.Zero, Reloaded = () => Interlocked.Increment(ref told) };
    var ordinals = library.AllItems().Select(library.OrdinalOf).Reverse().ToArray();
    var all = chapters.Query(ordinals)["chapters"]!.AsArray();
    Equal(chapters.Loads, 1, "The first read loads the timeline index.");
    var may = all.Single(chapter => chapter!["kind"]!.GetValue<string>() == "everyday")!;
    Check(may["people"]!.AsArray().Select(person => (person!["name"]!.GetValue<string>(), person["count"]!.GetValue<int>())).SequenceEqual(new[] { ("Anna Berg", 3), ("Ben Berg", 1) }),
        $"A chapter counts each person once per photo, most often first: {may["people"]!.ToJsonString()}.");
    Equal(may["mostly"]?.GetValue<string>(), "mostly at home", $"An everyday chapter mostly at one place says so: {may.ToJsonString()}.");
    chapters.Query(ordinals);
    Equal(chapters.Loads, 1, "An unchanged library reads no new index.");

    // While a new index is read, every read answers from the last one; only one read of the index runs.
    library.Execute("UPDATE persons SET name = 'Anna Dahl', updated_at = '2026-02-01' WHERE id = 'person_anna';");
    facts.Hold();
    var during = Enumerable.Range(0, 3).Select(_ => chapters.Query(ordinals)).ToArray();
    Check(during.All(answer => answer["chapters"]!.AsArray().Any(chapter => chapter!["people"]!.AsArray().Any(person => person!["name"]!.GetValue<string>() == "Anna Berg"))), "Reads during the new read answer from the last index.");
    Check(chapters.Loading is not null, "A new index is being read.");
    Equal(told, 0, "Nothing is told while the new index is read.");
    facts.Release();
    WaitForLoads(chapters);
    // The reads are told just after the read of the index ended.
    SpinWait.SpinUntil(() => Volatile.Read(ref told) > 0, TimeSpan.FromSeconds(5));
    Equal(told, 1, "Once the new index is in, the reads that had the last one are told, once.");
    var after = chapters.Query(ordinals)["chapters"]!.AsArray();
    Equal(chapters.Loads, 2, "Many reads during a change read the index once.");
    Check(after.Any(chapter => chapter!["people"]!.AsArray().Any(person => person!["name"]!.GetValue<string>() == "Anna Dahl")), "Once read, the new index answers.");

    // A change while the index is read is read next; no further read or write is needed.
    facts.Hold();
    library.Execute("UPDATE persons SET name = 'Anna Eik', updated_at = '2026-03-01' WHERE id = 'person_anna';");
    chapters.Query(ordinals);
    Check(facts.WaitEntered(), "The new read has read the persons.");
    library.Execute("UPDATE persons SET name = 'Anna Fjell', updated_at = '2026-04-01' WHERE id = 'person_anna';");
    facts.Release();
    WaitForLoads(chapters);
    Equal(chapters.Loads, 4, "The change that came during the read is read after it.");
    Check(NamesIn(chapters.Query(ordinals)).Contains("Anna Fjell"), "The index has the last change.");

    // A change within the pause after a read is read once the pause ends.
    var paused = new TimelineChapters(library.Path, facts) { ReloadPause = TimeSpan.FromMilliseconds(300), ReloadWait = TimeSpan.Zero };
    paused.Query(ordinals);
    library.Execute("UPDATE persons SET name = 'Anna Grav', updated_at = '2026-05-01' WHERE id = 'person_anna';");
    Check(NamesIn(paused.Query(ordinals)).Contains("Anna Fjell"), "Within the pause the last index answers.");
    Check(paused.Loading is not null, "A read is waiting for the pause to end.");
    WaitForLoads(paused);
    Check(NamesIn(paused.Query(ordinals)).Contains("Anna Grav"), "Once the pause ended, the change is in without another write.");
    Equal(paused.Loads, 2, "The pause holds one read back, it does not drop it.");

    // A read waits a moment for a new index that is read quickly.
    var waiting = new TimelineChapters(library.Path, facts) { ReloadPause = TimeSpan.Zero, ReloadWait = TimeSpan.FromSeconds(10) };
    waiting.Query(ordinals);
    library.Execute("UPDATE persons SET name = 'Anna Hav', updated_at = '2026-06-01' WHERE id = 'person_anna';");
    Check(NamesIn(waiting.Query(ordinals)).Contains("Anna Hav"), "A read that waits for a quick new index answers from it.");

    // What a read may leave out.
    var trips = chapters.Query(ordinals, options: new TimelineChapterOptions(Kinds: new[] { "trip" }, WithDays: false))["chapters"]!.AsArray();
    var tripInAll = after.Single(chapter => chapter!["kind"]!.GetValue<string>() == "trip")!;
    Check(trips.Count == 1 && trips[0]!["id"]!.GetValue<string>() == tripInAll["id"]!.GetValue<string>() && trips[0]!["photos"]!.GetValue<int>() == tripInAll["photos"]!.GetValue<int>(), "Kinds keep only those chapters, with the same counts.");
    Check(trips[0]!["days"] is null && !trips[0]!["trip"]!.AsObject().ContainsKey("path") && tripInAll["days"] is JsonArray && tripInAll["trip"]!.AsObject().ContainsKey("path"), "Without days a chapter leaves out its days and the trip's path.");
    var caption = chapters.Query(ordinals, options: new TimelineChapterOptions(OnlyOpen: true, CaptionDays: new[] { "2024-05-02" }))["chapters"]!.AsArray();
    Check(caption.Count == 1 && caption[0]!["id"]!.GetValue<string>() == may["id"]!.GetValue<string>(), "Only the chapter of the asked day comes when only open chapters are asked for.");
    Check(caption[0]!["captions"]!.AsArray().Select(day => day!["date"]!.GetValue<string>()).SequenceEqual(new[] { "2024-05-02" }), "Captions come only for the asked days.");
    var open = chapters.Query(ordinals, options: new TimelineChapterOptions(new[] { may["id"]!.GetValue<string>() }))["chapters"]!.AsArray().Single(chapter => chapter!["id"]!.GetValue<string>() == may["id"]!.GetValue<string>())!;
    Check(JsonNode.DeepEquals(open["captions"]!.AsArray().Single(day => day!["date"]!.GetValue<string>() == "2024-05-02"), caption[0]!["captions"]![0]), "A day's caption is the same asked alone or with its chapter.");
  }

  private static void WaitForLoads(TimelineChapters chapters)
  {
    while (chapters.Loading is { } loading)
    {
      loading.GetAwaiter().GetResult();
    }
  }

  private static HashSet<string> NamesIn(JsonObject answer) =>
      answer["chapters"]!.AsArray().SelectMany(chapter => chapter!["people"]!.AsArray()).Select(person => person!["name"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);

  /// <summary>Story facts whose loading can be held up, to see what reads do while an index is read.</summary>
  private sealed class HeldStoryFacts : IStoryItemFacts
  {
    private readonly TestStoryFacts facts = new();
    private readonly ManualResetEventSlim open = new(initialState: true);
    private readonly ManualResetEventSlim entered = new();

    public Dictionary<string, StoryItemFacts> ByItem => facts.ByItem;

    public void Hold()
    {
      entered.Reset();
      open.Reset();
    }

    public void Release() => open.Set();

    /// <summary>Waits until a load has come to the held facts, having read everything before them.</summary>
    public bool WaitEntered() => entered.Wait(TimeSpan.FromSeconds(30));

    public void Load(Microsoft.Data.Sqlite.SqliteConnection connection, IReadOnlyList<StoryItem> items, StoryItemFacts?[] known, CancellationToken cancellationToken)
    {
      entered.Set();
      open.Wait(TimeSpan.FromSeconds(30));
      facts.Load(connection, items, known, cancellationToken);
    }

    public TripPlace? Place(Microsoft.Data.Sqlite.SqliteConnection connection, string placeId) => facts.Place(connection, placeId);
  }

  private static async Task WeatherLooksUpOnlyWhenTurnedOnAsync()
  {
    using var library = new StoryTestLibrary();
    ImportMorningRun(library);
    var hourly = library.AddItem("2024-06-01T12:10:00", lat: 60.0, lon: 10.0);
    var dayOnly = library.AddItem("2024-06-01", precision: "date", lat: 60.01, lon: 10.01);
    var rough = library.AddItem("2024-06-01", precision: "month", lat: 60.0, lon: 10.0);
    var nowhere = library.AddItem("2024-06-01T20:00:00");
    var nearby = library.AddItem("2024-06-01T12:40:00");
    var time = new WeatherTests.VirtualTime();
    var service = new WeatherTests.FakeService(time, WeatherTests.Answer());
    var client = new WeatherClient(new HttpClient(service), time.Pacing);
    var today = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    var items = new[] { hourly, dayOnly, rough, nowhere, nearby };

    var results = library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, client, null, library.Changes, () => today), items);
    Equal(service.Requests.Count, 0, "With weather off nothing is sent.");
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", hourly)), "off", "An item waiting for a lookup says weather is off.");
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", rough)), "rough_date", "A rough date gets no weather.");
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", nowhere)), "no_location", "No location, no weather.");
    var roughResult = results.Single(result => result.ItemId == $"work_{rough}").Result;
    Check(roughResult.Success && roughResult.OutputFields![StoryStageContracts.WeatherReadingField.Value] == "rough_date", "The rough date's item succeeds with its state, so the stages after weather still take it.");
    Equal(library.Scalar<string>("SELECT location_source FROM item_weather WHERE minnex_item_id = $id;", ("$id", nearby)), "nearby", "A photo with GPS 30 minutes away gives the location.");

    library.SetSetting(IntentSettings.Weather, true);
    library.Changes.Clear();
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, client, null, library.Changes, () => today), items);
    Check(service.Requests.Count >= 1, "With weather on the missing cell days are asked for.");
    Check(service.Requests.All(request => System.Text.RegularExpressions.Regex.IsMatch(request.Uri.Query, @"latitude=-?\d+\.\d\d&longitude=-?\d+\.\d\d&") && !request.Uri.Query.Contains("60.01", StringComparison.Ordinal)), "Only a cell centre with two decimals is sent, never the photo's own position.");
    Check(service.Requests.Any(request => request.Uri.Query.Contains("latitude=60.00&longitude=10.00", StringComparison.Ordinal)), "The photos' cell is asked for.");
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", hourly)), "hour", "The timed photo gets its hour's reading.");
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", dayOnly)), "day", "The date-only photo gets the day's reading.");
    Near(library.Scalar<double>("SELECT temperature FROM item_weather WHERE minnex_item_id = $id;", ("$id", hourly)), 3.0, 1e-9, "12:10 reads the 12:00 hour: 12 ÷ 2 − 3 °C in the fake service.");
    Equal(library.Scalar<string>("SELECT sky FROM item_weather WHERE minnex_item_id = $id;", ("$id", hourly)), "clear", "The hour's condition is stored for captions.");
    Check(library.WeatherDayCount() >= 1 && library.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE name = 'weather_cell_days';") == 0, "The cell days are kept apart from the library.");
    Check(library.Scalar<long>("SELECT COUNT(*) FROM activity_weather;") == 1, "The workout with a route gets its weather from the same cache.");
    Check(library.Changes.ItemsOf(StoryFacets.WeatherDimension).Contains(hourly), "Changed weather is published with the Weather dimension.");

    var sent = service.Requests.Count;
    var updated = library.Scalar<string>("SELECT updated_at FROM item_weather WHERE minnex_item_id = $id;", ("$id", hourly));
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, client, null, null, () => today.AddHours(1)), items);
    Equal(service.Requests.Count, sent, "A cached cell day is never asked for again.");
    Equal(library.Scalar<string>("SELECT updated_at FROM item_weather WHERE minnex_item_id = $id;", ("$id", hourly)), updated, "An item whose key did not change is not rewritten.");

    // The time changes: the key changes and the reading follows without a new request (the cell day is cached).
    library.Execute("UPDATE minnex_items SET captured_at = '2024-06-01T18:00:00' WHERE id = $id;", ("$id", hourly));
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, client, null, null, () => today), new[] { hourly });
    Near(library.Scalar<double>("SELECT temperature FROM item_weather WHERE minnex_item_id = $id;", ("$id", hourly)), 6.0, 1e-9, "A new time reads a new hour.");

    var offline = new UnreachableService();
    var away = library.AddItem("2023-02-01T12:00:00", lat: 45.0, lon: 7.0);
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, new WeatherClient(new HttpClient(offline), time.Pacing), null, null, () => today), new[] { away });
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", away)), "unreachable", "A lookup that reached no service says so.");
    Equal(library.Scalar<string>("SELECT failure FROM weather_cell_day_retries;"), "unreachable", "The failure is kept so the item can say why.");

    // The service answers HTTP 500: a failed request is "Service not reached", never "No data" or
    // "Not looked up yet", and a pass once the cell day is due asks again.
    var failing = library.AddItem("2023-03-01T12:00:00", lat: 50.0, lon: 8.0);
    var broken = new WeatherTests.FakeService(time, _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, new WeatherClient(new HttpClient(broken), time.Pacing), null, null, () => today), new[] { failing });
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", failing)), "unreachable", "A request the service failed leaves the item as not reached.");
    var retried = new WeatherTests.FakeService(time, WeatherTests.Answer());
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, new WeatherClient(new HttpClient(retried), time.Pacing), null, null, () => today), new[] { failing });
    Equal(retried.Requests.Count, 0, "A failed cell day is not asked for again before it is due.");
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, new WeatherClient(new HttpClient(retried), time.Pacing), null, null, () => today + WeatherRetryRows.Waits[0]), new[] { failing });
    Check(retried.Requests.Count >= 1, "Once it is due it is asked for again.");
    Equal(library.Scalar<string>("SELECT state FROM item_weather WHERE minnex_item_id = $id;", ("$id", failing)), "hour", "The retry gives the reading.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM weather_cell_day_retries WHERE latitude_steps = 1000;"), 0L, "A cell day that arrived is no longer retried.");

    // Rule 6 in a busy hour: many GPS photos around a photo without GPS, the nearest in time gives the place.
    for (var minutes = 0; minutes < 80; minutes++)
    {
      library.AddItem(new DateTime(2023, 4, 1, 10, 0, 0).AddMinutes(minutes).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), lat: 40.0, lon: 3.0);
      library.AddItem(new DateTime(2023, 4, 1, 14, 0, 0).AddMinutes(-minutes).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture), lat: 40.0, lon: 3.0);
    }

    library.AddItem("2023-04-01T11:59:00", lat: 41.0, lon: 2.0);
    var busy = library.AddItem("2023-04-01T12:00:00");
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, null, null, null, () => today), new[] { busy });
    Equal(library.Scalar<string>("SELECT location_source FROM item_weather WHERE minnex_item_id = $id;", ("$id", busy)), "nearby", "A photo without GPS takes a GPS photo within 2 hours.");
    Near(library.Scalar<double>("SELECT latitude FROM item_weather WHERE minnex_item_id = $id;", ("$id", busy)), 41.0, 1e-9, "It takes the nearest one in time, not the first of the window.");
    await Task.CompletedTask;
  }

  /// <summary>
  /// Turning weather on reads the weather of every photo in a job that makes no day and no trip: the weather stages ask
  /// for the days and trips of the photos whose temperature or sky changed, and of no other, so their captions and trip
  /// temperatures follow. A job that makes the days and trips itself, after the weather, asks for nothing.
  /// </summary>
  private static void TurningWeatherOnAsksForTheDaysAndTripsOfThePhotosItTold()
  {
    using var library = new StoryTestLibrary();
    var hourly = library.AddItem("2024-06-01T12:10:00", lat: 60.0, lon: 10.0);
    var cached = library.AddItem("2024-06-01T14:00:00", lat: 60.0, lon: 10.0);
    var nowhere = library.AddItem("2024-06-01T20:00:00");
    var items = new[] { hourly, cached, nowhere };
    var time = new WeatherTests.VirtualTime();
    var client = new WeatherClient(new HttpClient(new WeatherTests.FakeService(time, WeatherTests.Answer())), time.Pacing);
    var today = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    var requests = new EngineDerivationRequests(library.Path);
    FetchWeatherStageExecutor Stage(bool lookups) => new(library.Weather, client, null, null, () => today, lookups: lookups, derivations: requests);
    string[] Asked() => library.Column("SELECT r.derivation || ' ' || i.value FROM engine_requests AS r, json_each(r.minnex_item_ids) AS i ORDER BY 1;").ToArray();

    library.RunOnItems(Stage(lookups: true), items);
    Check(Asked().Length == 0, $"With weather off no photo has a temperature or sky to tell; got {string.Join(", ", Asked())}.");

    // Weather on: the lookup tells one photo's weather; the cache then tells the other's from the same cell day.
    library.SetSetting(IntentSettings.Weather, true);
    library.RunOnItems(Stage(lookups: true), new[] { hourly });
    Check(Asked().SequenceEqual(new[] { $"{EngineDerivationRequests.DaysAndTrips} {hourly}" }), $"The lookup asks for the days and trips of the photo it told; got {string.Join(", ", Asked())}.");
    library.RunOnItems(Stage(lookups: false), items);
    Check(
        Asked().SequenceEqual(new[] { hourly, cached }.Order(StringComparer.Ordinal).Select(id => $"{EngineDerivationRequests.DaysAndTrips} {id}")),
        $"The cache asks for the photo whose weather it told, and not for one without a place or one already told; got {string.Join(", ", Asked())}.");

    // In a job that makes the days and trips after the weather, a new time of a photo asks for nothing more.
    library.Execute("""
        INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
        VALUES ('job_story', 'enrichment', 'Dated again', 'running', '["fetch_weather","summarize_days","find_trips"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', '2026-01-01T00:00:00.000Z');
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, state, created_at)
        VALUES ('subtask_story_weather', 'job_story', 'fetch_weather', 'Weather', 'running', '2026-01-01'),
               ('subtask_story_days', 'job_story', 'summarize_days', 'Summarize days', 'pending', '2026-01-01'),
               ('subtask_story_trips', 'job_story', 'find_trips', 'Find trips', 'pending', '2026-01-01');
        """);
    var before = library.Scalar<double>("SELECT temperature FROM item_weather WHERE minnex_item_id = $id;", ("$id", hourly));
    library.Execute("UPDATE minnex_items SET captured_at = '2024-06-01T18:00:00' WHERE id = $id;", ("$id", hourly));
    library.RunOnItems(Stage(lookups: true), new[] { hourly });
    Check(library.Scalar<double>("SELECT temperature FROM item_weather WHERE minnex_item_id = $id;", ("$id", hourly)) != before, "The photo's weather follows its new time.");
    Equal(Asked().Length, 2, "A job that makes the days and trips itself asks for none.");
  }

  private sealed class UnreachableService : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new HttpRequestException("No route to host.");
  }

  private static void FacetSourcesGiveStableLeaves()
  {
    using var library = new StoryTestLibrary();
    var facts = new TestStoryFacts();
    ImportMorningRun(library);
    library.SetSetting(IntentSettings.HomeCountry, "NO");
    library.Execute("INSERT INTO persons (id, name, born, state, created_by, created_at, updated_at) VALUES ('person_anna', 'Anna Berg', '2019-06-01', 'active', 'user', '2026-01-01', '2026-01-01');");
    var during = library.AddItem(Local(20), lat: MorningRun.At(1_200).Latitude, lon: 10.0);
    var midsummer = library.AddItem("2024-06-20T21:00:00", lat: -33.9, lon: 151.2);
    var undated = library.AddItem(null);
    // A photo is of a birthday only with that person in it.
    facts.ByItem[during] = new StoryItemFacts(PersonIds: new[] { "person_anna" });
    var items = library.AllItems();
    library.RunOnItems(new LinkWorkoutsStageExecutor(), items);
    library.RunOnItems(new FindTripsStageExecutor(facts), items);
    library.RunOnItems(new SummarizeDaysStageExecutor(facts), items);
    library.SetSetting(IntentSettings.Weather, true);
    var time = new WeatherTests.VirtualTime();
    library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, new WeatherClient(new HttpClient(new WeatherTests.FakeService(time, WeatherTests.Answer())), time.Pacing), null, null, () => new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero)), items);

    var batch = new FacetIndexBatch();
    var facetItems = items.Select(id => new FacetItem(id, library.OrdinalOf(id))).ToArray();
    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      foreach (var source in StoryFacets.Sources(new ShownTrips(library.Path, facts), facts))
      {
        foreach (var definition in source.Dimensions)
        {
          batch.DefineDimension(definition);
        }
      }

      foreach (var ordinal in facetItems.Select(item => item.Ordinal))
      {
        batch.AddItem(ordinal);
      }

      foreach (var source in StoryFacets.Sources(new ShownTrips(library.Path, facts), facts))
      {
        source.Fill(batch, connection, facetItems, CancellationToken.None);
      }
    }

    var index = new FacetIndex();
    index.Apply(batch);
    var run = library.Scalar<string>("SELECT id FROM activities;");
    int Ordinal(string id) => library.OrdinalOf(id);
    Check(index.LeavesOf(Ordinal(during), StoryFacets.WorkoutDimension).SequenceEqual(new[] { WorkoutFacetSource.WorkoutId(run) }), "The photo taken during the run holds the workout as its leaf.");
    Equal(index.FindNode(StoryFacets.WorkoutDimension, WorkoutFacetSource.WorkoutId(run))!.ParentId, WorkoutFacetSource.SportId("running"), "Workouts sit under their sport.");
    Check(index.LeavesOf(Ordinal(during), StoryFacets.TripDimension).SequenceEqual(new[] { TripFacetSource.NoneId }), "A photo at home is not on a trip.");
    Check(index.LeavesOf(Ordinal(during), StoryFacets.EventDimension).SequenceEqual(new[] { EventFacetSource.NoneId }), "A photo at home on an ordinary day is not at an event.");
    Check(index.LeavesOf(Ordinal(during), StoryFacets.DayDimension).Contains("day:birthday:person_anna"), "1 June is Anna's birthday.");
    Check(index.LeavesOf(Ordinal(midsummer), StoryFacets.DayDimension).Contains("day:season:Midsummer"), "20 June 2024 is the June solstice.");
    Check(index.LeavesOf(Ordinal(undated), StoryFacets.DayDimension).Count == 0, "An undated item has no special day.");
    var weather = index.LeavesOf(Ordinal(during), StoryFacets.WeatherDimension);
    Check(weather.Contains("weather:data:gps") && weather.Contains("weather:temperature:cool"), $"The hourly reading gives its bands: {string.Join(", ", weather)}.");
    Check(index.LeavesOf(Ordinal(undated), StoryFacets.WeatherDimension).SequenceEqual(new[] { "weather:data:none:no-date" }), "An undated item says why it has no weather.");
    Check(index.LeavesOf(Ordinal(during), StoryFacets.SunDimension).Contains("sun:season:summer"), "June in Norway is summer.");
    Check(index.LeavesOf(Ordinal(midsummer), StoryFacets.SunDimension).Contains("sun:season:winter"), "June south of the equator is winter.");
    Check(index.LeavesOf(Ordinal(during), StoryFacets.SunDimension).Contains("sun:daylength:16-20"), "A day of 18 h 18 min of daylight.");
  }

  private static void DetailPartsAndQueriesAnswer()
  {
    using var library = new StoryTestLibrary();
    ImportMorningRun(library);
    library.Execute("INSERT INTO persons (id, name, born, state, created_by, created_at, updated_at) VALUES ('person_anna', 'Anna Berg', '2019-06-01', 'active', 'user', '2026-01-01', '2026-01-01');");
    var during = library.AddItem(Local(20), camera: "Cam");
    var earlier = library.AddItem("2023-06-01T09:00:00", lat: 59.9, lon: 10.7);
    var twoYears = library.AddItem("2022-06-01T09:00:00", lat: 59.9, lon: 10.7);
    var items = library.AllItems();
    library.RunOnItems(new LinkWorkoutsStageExecutor(), items);
    library.RunOnItems(new FindTripsStageExecutor(), items);
    library.RunOnItems(new SummarizeDaysStageExecutor(), items);
    var run = library.Scalar<string>("SELECT id FROM activities;");

    string Part(IMinnexItemDetailPart part, string id)
    {
      using var connection = PipelineSqlite.OpenRead(library.Path);
      using var stream = new MemoryStream();
      using (var writer = new Utf8JsonWriter(stream))
      {
        part.Write(writer, connection, id, CancellationToken.None);
      }

      return Encoding.UTF8.GetString(stream.ToArray());
    }

    var activity = JsonNode.Parse(Part(new ActivityDetailPart(), during))!;
    Equal(activity["activityId"]!.GetValue<string>(), run, "The activity part names the workout.");
    Check(activity["routePosition"] is not null && activity["state"]!.GetValue<string>() == "linked", "It has the route position.");
    Equal(JsonNode.Parse(Part(new ActivityDetailPart(), earlier))!["state"]!.GetValue<string>(), "none", "A photo on no workout says so.");
    Equal(JsonNode.Parse(Part(new WeatherDetailPart(), earlier))!["state"]!.GetValue<string>(), "not_run", "Weather that was never looked at says so.");
    Equal(JsonNode.Parse(Part(new TripDetailPart(new ShownTrips(library.Path)), earlier))!["state"]!.GetValue<string>(), "none", "A photo on no trip says so.");

    library.ShowAll();
    var queries = new StoryQueries(library.Path);
    var onThisDay = queries.OnThisDay(new DateOnly(2024, 6, 1));
    Check(onThisDay["years"]!.AsArray().Select(year => year!["year"]!.GetValue<int>()).SequenceEqual(new[] { 2023, 2022 }), "On this day lists the earlier years, newest first.");
    Equal(onThisDay["years"]![0]!["minnexItemIds"]![0]!.GetValue<string>(), earlier, "Each year carries its items.");
    var comingUp = queries.ComingUp(new DateOnly(2025, 5, 30), 42);
    Check(comingUp["specialDays"]!.AsArray().Any(day => day!["id"]!.GetValue<string>() == "birthday:person_anna" && day["date"]!.GetValue<string>() == "2025-06-01"), "Coming up lists Anna's birthday.");
    var yearly = queries.YearAfterYear();
    Check(yearly["specialDays"]!.AsArray().Any(day => day!["id"]!.GetValue<string>() == "birthday:person_anna" && day["years"]!.AsArray().Count == 3), "Anna's birthday has photos in three years.");
    Equal(queries.SpecialDaysMade, 1, "Coming up and Year after year count the special days once between them.");
    Equal(queries.YearAfterYear().ToJsonString(), yearly.ToJsonString(), "Asked again, Year after year answers the same.");
    Equal(queries.SpecialDaysMade, 1, "With nothing changed the special days are not counted again.");
    var calendar = queries.CalendarDays(new DateOnly(2024, 6, 1), new DateOnly(2024, 6, 30));
    Check(calendar["days"]!.AsArray().Any(day => day!["name"]!.GetValue<string>() == SeasonCalendar.Midsummer && day["date"]!.GetValue<string>() == "2024-06-20"), "The calendar holds the June solstice.");

    var workouts = queries.Activities(null, withPhotosOnly: true, 60);
    Equal(workouts["workouts"]!.AsArray().Count, 1, "The run has photos.");
    Equal(workouts["totals"]!["count"]!.GetValue<int>(), 1, "The totals count every workout.");
    Check(queries.Activities(null, withPhotosOnly: false, 60, withTotals: false)["totals"] is null, "A page asked for without the totals leaves them out.");
    var named = queries.Activities(null, withPhotosOnly: false, 60, ids: [run, "activity_missing"], withTotals: false)["workouts"]!.AsArray();
    Check(named.Count == 1 && named[0]!["id"]!.GetValue<string>() == run && named[0]!["photoCount"]!.GetValue<int>() == 1, "Workouts asked for by id come in the list's shape, unknown ids left out.");
    Equal(queries.Activities(null, withPhotosOnly: false, 60, ids: ["activity_missing"])["workouts"]!.AsArray().Count, 0, "Only the workouts named are listed.");
    var detail = queries.Activity(run)!;
    Equal(detail["items"]!.AsArray().Count, 1, "The workout lists its photo.");
    Equal(detail["items"]![0]!["spot"]!["kind"]!.GetValue<string>(), "route", "A photo without GPS sits at its route position.");
    Check(detail["routeFull"] is null && detail["route"]!.AsArray().Count > 1, "A workout carries its route to draw, and not its full route unless asked.");
    Check(Convert.FromBase64String(queries.Activity(run, includeRouteFull: true)!["routeFull"]!["data"]!.GetValue<string>()).Length == 5 + (361 * 21), "Asked for, the full route travels as its BLOB.");
    Check(queries.Activity("activity_missing") is null && queries.Trip("trip_missing") is null, "Unknown ids give nothing.");
    Equal(queries.Visits(Utc(2024, 1, 1), Utc(2025, 1, 1))["visits"]!.AsArray().Count, 0, "No timeline was imported.");

    // A hidden photo is in none of it: not a year on this day, not a workout's photo, not a count.
    library.Hide(earlier);
    library.Hide(during);
    Check(queries.OnThisDay(new DateOnly(2024, 6, 1))["years"]!.AsArray().Select(year => year!["year"]!.GetValue<int>()).SequenceEqual(new[] { 2022 }), "On this day leaves out a year whose only photo is hidden.");
    Check(!queries.YearAfterYear()["specialDays"]!.AsArray().Any(day => day!["id"]!.GetValue<string>() == "birthday:person_anna" && day["years"]!.AsArray().Count == 3), "Year after year does not count the hidden photos' years.");
    Equal(queries.SpecialDaysMade, 2, "Photos hidden, the special days are counted again.");
    Equal(queries.Activities(null, withPhotosOnly: true, 60)["workouts"]!.AsArray().Count, 0, "A workout whose only photo is hidden has no photos.");
    Equal(queries.Activities(null, withPhotosOnly: false, 60)["totals"]!["withPhotos"]!.GetValue<int>(), 0, "The totals count no workout with photos.");
    Equal(queries.Activity(run)!["items"]!.AsArray().Count, 0, "The workout does not list its hidden photo.");
    library.Execute("UPDATE item_sensitivity SET state = 'not_sensitive', override_state = NULL, out_of_sight = 0 WHERE minnex_item_id = $id;", ("$id", during));
    library.Execute("""
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES ('person_hidden', 'Hidden', 1, 'active', 'user', '2026-01-01', '2026-01-01');
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, 'person_hidden', 1);
        """, ("$id", during));
    Equal(queries.Activity(run)!["items"]!.AsArray().Count, 0, "A photo of a hidden person is left out too.");
    library.Execute("DELETE FROM item_people WHERE minnex_item_id = $id; DELETE FROM item_sensitivity WHERE minnex_item_id = $id;", ("$id", during));
    Equal(queries.Activity(run)!["items"]!.AsArray().Count, 1, "A photo whose check has not run is listed, as the Library shows it under the default settings.");
  }

  /// <summary>
  /// The workout list read a page at a time goes on after the workout the page before ended with: workouts added before
  /// it or taken out meanwhile neither bring a workout back nor push one out, and the last page says nothing follows.
  /// </summary>
  private static void WorkoutPagesGoOnWhereTheLastEnded()
  {
    using var library = new StoryTestLibrary();
    void Add(string id, string start) => library.Execute("""
        INSERT INTO activities (id, sport, name, app_label, start_utc, end_utc, utc_offset_minutes, local_date, duration_s, point_count, has_route, source_count, richest_source_key, updated_at)
        VALUES ($id, 'running', 'w', 'app', $start, $start, 0, substr($start, 1, 10), 60, 0, 0, 1, $id, '2026-10-01T00:00:00Z');
        """, ("$id", id), ("$start", start));
    Add("activity_e", "2024-06-05T08:00:00Z");
    Add("activity_d", "2024-06-04T08:00:00Z");
    // Two that start at the same second follow each other by id.
    Add("activity_c2", "2024-06-03T08:00:00Z");
    Add("activity_c1", "2024-06-03T08:00:00Z");
    Add("activity_a", "2024-06-01T08:00:00Z");
    var queries = new StoryQueries(library.Path);
    string[] Ids(JsonObject page) => page["workouts"]!.AsArray().Select(workout => workout!["id"]!.GetValue<string>()).ToArray();

    var first = queries.Activities(null, withPhotosOnly: false, 2);
    Check(Ids(first).SequenceEqual(["activity_e", "activity_d"]), "The first page holds the newest workouts.");
    Equal(first["next"]!.GetValue<string>(), "2024-06-04T08:00:00Z|activity_d", "Its next names the workout it ended with.");

    // An import adds two newer workouts and a merge takes out one already read before the next page is asked for.
    Add("activity_f", "2024-06-09T08:00:00Z");
    Add("activity_g", "2024-06-10T08:00:00Z");
    library.Execute("DELETE FROM activities WHERE id = 'activity_e';");
    var second = queries.Activities(null, withPhotosOnly: false, 2, StoryQueries.WorkoutsAfter.Parse(first["next"]!.GetValue<string>()), withTotals: false);
    Check(Ids(second).SequenceEqual(["activity_c1", "activity_c2"]), $"The next page goes on where the first ended, none twice and none left out: {string.Join(", ", Ids(second))}.");
    var third = queries.Activities(null, withPhotosOnly: false, 2, StoryQueries.WorkoutsAfter.Parse(second["next"]!.GetValue<string>()), withTotals: false);
    Check(Ids(third).SequenceEqual(["activity_a"]) && third["next"] is null, "The last page says nothing follows.");
    Check(queries.Activities(null, withPhotosOnly: false, 6)["next"] is null && queries.Activities(null, withPhotosOnly: false, 5)["next"] is not null, "A page that holds exactly every workout says nothing follows either.");
    Check(StoryQueries.WorkoutsAfter.Parse("activity_d") is null && StoryQueries.WorkoutsAfter.Parse("|activity_d") is null && StoryQueries.WorkoutsAfter.Parse("2024-06-04T08:00:00Z|") is null, "Text that is no page's next is refused.");
  }

  /// <summary>
  /// A pass finds the trips again only in windows around the days of its photos, and comes out as a pass over the
  /// whole library would: after a trip grows, a new trip starts, a photo of a trip turns out to be at home and a photo
  /// moves from one trip to another, a pass over the whole library finds nothing more to change, every trip's home
  /// included.
  /// </summary>
  private static void FindsTripsAroundTheChangedDaysAsAWholePassWould()
  {
    using var library = new StoryTestLibrary();
    var facts = new TestStoryFacts();
    library.SetSetting(IntentSettings.HomeCountry, "NO");
    library.AddPerson("person_me", "Me");
    library.SetMe("person_me");
    library.AddHome("person_me", 59.915, 10.755);
    var random = new Random(20261001);
    var start = new DateOnly(2022, 1, 1);
    var trips = new List<List<string>>();
    for (var day = 0; day < 730; day++)
    {
      var date = start.AddDays(day);
      var away = day % 45 is >= 20 and < 25;
      if (away && day % 45 == 20)
      {
        trips.Add(new List<string>());
      }

      for (var photo = 0; photo < 2; photo++)
      {
        var at = $"{date:yyyy-MM-dd}T{10 + (photo * 5):00}:{random.Next(60):00}:00";
        if (away)
        {
          var id = library.AddItem(at, lat: 41.9 + (random.NextDouble() / 10), lon: 12.49 + (random.NextDouble() / 10));
          facts.ByItem[id] = new StoryItemFacts(PlaceIds: new[] { "place:rome" }, PlaceName: "Rome", CountryCode: "IT");
          trips[^1].Add(id);
        }
        else
        {
          library.AddItem(at, lat: 59.91 + (random.NextDouble() / 100), lon: 10.75 + (random.NextDouble() / 100));
        }
      }

      if (day % 30 == 3)
      {
        library.AddItem($"{date:yyyy-MM-dd}", precision: "date");
      }
    }

    facts.Places["place:rome"] = new TripPlace("Rome", false);
    var next = 0;
    var finder = new FindTripsStageExecutor(facts, library.Changes, newId: () => $"trip_{++next:D4}");
    library.RunOnItems(finder, library.AllItems());
    var before = library.Scalar<long>("SELECT COUNT(*) FROM trips;");
    Equal(before, (long)trips.Count, "Every stay away is a trip.");

    // A trip grows by a day, a new trip starts, a photo of a trip is at home after all, and a photo moves to another trip.
    var grown = library.AddItem("2022-01-26T09:00:00", lat: 41.95, lon: 12.5);
    var newTrip = library.Column("SELECT id FROM minnex_items WHERE captured_at >= '2022-08-03' AND captured_at < '2022-08-05' AND latitude IS NOT NULL;").ToArray();
    library.Execute("UPDATE minnex_items SET latitude = 48.85, longitude = 2.35 WHERE id IN (SELECT value FROM json_each($ids));", ("$ids", JsonSerializer.Serialize(newTrip)));
    var backHome = trips[4][^1];
    library.Execute("UPDATE minnex_items SET latitude = 59.91, longitude = 10.75 WHERE id = $id;", ("$id", backHome));
    var moved = trips[6][2];
    library.Execute("UPDATE minnex_items SET captured_at = '2023-07-10T12:00:00' WHERE id = $id;", ("$id", moved));
    var changed = newTrip.Append(grown).Append(backHome).Append(moved).ToArray();

    library.Changes.Clear();
    library.RunOnItems(finder, changed);
    Check(!finder.LastPassReadTheWholeLibrary, "A pass over a few photos reads only the days around them.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM trips;"), before + 1, "The new stay away is a trip.");
    Equal(library.Scalar<string>("SELECT last_day FROM trips WHERE id = (SELECT trip_id FROM trip_items WHERE minnex_item_id = $id);", ("$id", grown)), "2022-01-26", "The trip grew by a day.");
    var trip = library.Scalar<string>("SELECT trip_id FROM trip_items WHERE minnex_item_id = $id;", ("$id", trips[6][0]));
    Check(library.Scalar<string>("SELECT trip_id FROM trip_items WHERE minnex_item_id = $id;", ("$id", moved)) != trip, "The moved photo left its trip.");

    // Every trip is as a pass over the whole library finds it, home included, and the pass over the whole library writes nothing.
    var snapshot = Snapshot(library);
    library.Changes.Clear();
    library.RunOnItems(new FindTripsStageExecutor(facts, library.Changes, () => DateTimeOffset.UtcNow.AddDays(1), () => $"trip_{++next:D4}"), library.AllItems().Take(1), JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = true, engine = true } }));
    var whole = Snapshot(library);
    var differ = whole.Split('\n').Except(snapshot.Split('\n')).Concat(snapshot.Split('\n').Except(whole.Split('\n')).Select(line => "was " + line)).ToArray();
    Check(differ.Length == 0, $"A pass over the whole library finds what the pass around the changed days wrote; differs: {string.Join(" / ", differ)}");
    Equal(library.Changes.All.Count, 0, "And no membership changes.");

    static string Snapshot(StoryTestLibrary library) => string.Join('\n', library.Column("""
        SELECT id || '|' || title || '|' || first_day || '|' || last_day || '|' || days || '|' || photo_days || '|' || item_count || '|' || countries || '|' || places
               || '|' || home_latitude || '|' || home_longitude || '|' || farthest_m || '|' || updated_at
        FROM trips ORDER BY id;
        """).Concat(library.Column("SELECT minnex_item_id || '>' || trip_id FROM trip_items ORDER BY minnex_item_id;")));
  }

  /// <summary>
  /// The passes of the trips, and of the days, of two jobs take turns: the second reads once the first committed, and
  /// both commit, where the second would be refused by the sweep version and run again. A pass whose lane stops before
  /// its commit gives the turn back. The passes waiting go in the order they asked, a pass of the user's change before
  /// those of other jobs.
  /// </summary>
  private static void PassesOfTwoJobsTakeTurns()
  {
    using var library = new StoryTestLibrary();
    var rome = library.AddItem("2024-07-10T10:00:00", lat: 41.9, lon: 12.49);
    var home = library.AddItem("2024-07-20T10:00:00", lat: 59.916, lon: 10.756);
    var facts = new TestStoryFacts();
    var forItems = JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = false } });
    var usersWrite = JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = false }, priority = "high" });
    foreach (var stage in new IBatchStageExecutor[] { new FindTripsStageExecutor(facts), new SummarizeDaysStageExecutor(facts) })
    {
      library.RunOnItems(stage, library.AllItems());
      var name = stage.StageId.Value;
      var first = Read(stage, rome, CancellationToken.None);
      var second = Task.Run(() => Read(stage, home, CancellationToken.None));
      TestWait.Until(() => StorySweepTurns.WaitingCount(library.Path, stage.StageId) == 1, $"{name}: the second job's pass should enter the turn queue.");
      Check(!second.Wait(TimeSpan.FromMilliseconds(300)), $"{name}: the second job's pass waits while the first holds the turn.");
      Check(Commit(first).Count == 1, $"{name}: the first pass commits.");
      Check(second.Wait(TestWait.Limit), $"{name}: the second pass reads once the first committed.");
      Check(Commit(second.Result).Count == 1, $"{name}: and it commits too, instead of being refused for the first one's commit.");

      using var stopping = new CancellationTokenSource();
      Read(stage, rome, stopping.Token);
      var after = Task.Run(() => Read(stage, home, CancellationToken.None));
      TestWait.Until(() => StorySweepTurns.WaitingCount(library.Path, stage.StageId) == 1, $"{name}: the waiting pass should enter the turn queue.");
      Check(!after.Wait(TimeSpan.FromMilliseconds(300)), $"{name}: a pass waits for one whose commit is still to come.");
      stopping.Cancel();
      Check(after.Wait(TestWait.Limit), $"{name}: a pass whose lane stopped before its commit gives the turn back.");
      Check(Commit(after.Result).Count == 1, $"{name}: the next pass commits.");

      // The passes waiting take the turn in the order they asked for it.
      var holding = Read(stage, rome, CancellationToken.None);
      var asked = Task.Run(() => Read(stage, home, CancellationToken.None));
      TestWait.Until(() => StorySweepTurns.WaitingCount(library.Path, stage.StageId) == 1, $"{name}: the first waiting pass should enter the turn queue.");
      var later = Task.Run(() => Read(stage, rome, CancellationToken.None));
      TestWait.Until(() => StorySweepTurns.WaitingCount(library.Path, stage.StageId) == 2, $"{name}: the second waiting pass should enter the turn queue.");
      Commit(holding);
      Check(asked.Wait(TestWait.Limit) && !later.Wait(TimeSpan.FromMilliseconds(300)), $"{name}: the pass that asked first goes first.");
      Commit(asked.Result);
      Check(later.Wait(TestWait.Limit) && Commit(later.Result).Count == 1, $"{name}: then the one that asked after it.");

      // A pass of a job the user's write caused goes before the waiting passes of other jobs, after the one that holds the turn.
      holding = Read(stage, rome, CancellationToken.None);
      var engines = Task.Run(() => Read(stage, home, CancellationToken.None));
      TestWait.Until(() => StorySweepTurns.WaitingCount(library.Path, stage.StageId) == 1, $"{name}: the engine pass should enter the turn queue.");
      var users = Task.Run(() => Read(stage, rome, CancellationToken.None, usersWrite));
      TestWait.Until(() => StorySweepTurns.WaitingCount(library.Path, stage.StageId) == 2, $"{name}: the user's pass should enter the turn queue.");
      Check(!users.Wait(TimeSpan.FromMilliseconds(100)), $"{name}: the user's pass waits for the one that holds the turn.");
      Commit(holding);
      Check(users.Wait(TestWait.Limit) && !engines.Wait(TimeSpan.FromMilliseconds(300)), $"{name}: then it goes before the pass of another job that asked earlier.");
      Commit(users.Result);
      Check(engines.Wait(TestWait.Limit) && Commit(engines.Result).Count == 1, $"{name}: then the other job's pass.");
    }

    StageBatchCommit Read(IBatchStageExecutor stage, string item, CancellationToken token, JsonElement? parameters = null)
    {
      using var lane = stage.OpenLane(new StageLaneContext(library.Path, "job_story", "subtask_story", stage.StageId, PipelineExecutionClass.ConvergenceSweep, parameters ?? forItems, 0, (_, _) => { }));
      return lane.ExecuteBatch(new[] { new PipelineWorkItem($"work_{item}", 0, null, null, item) }, token);
    }

    IReadOnlyList<StageItemResult> Commit(StageBatchCommit commit)
    {
      IReadOnlyList<StageItemResult> results;
      using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
      using (var transaction = connection.BeginTransaction(deferred: false))
      using (var command = connection.CreateCommand())
      {
        command.Transaction = transaction;
        results = commit(command);
        transaction.Commit();
      }

      foreach (var result in results)
      {
        result.AfterCommit?.Invoke();
      }

      return results;
    }
  }

  /// <summary>
  /// A photo found while a trips pass reads it is merged away as a copy before the pass commits, before it had a point of
  /// its own: the pass commits its point and its trip, and the engine writer's guard takes out what the commit wrote for
  /// the photo that went. The photo is noted as gone with them, so the next pass, whatever photos it is given, finds the
  /// trips again around it and forgets its point, as a pass over the whole library finds them.
  /// </summary>
  private static void APhotoMergedAwayWhileATripsPassReadsItIsFoundAgainAround()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.HomeCountry, "NO");
    library.AddPerson("person_me", "Me");
    library.SetMe("person_me");
    library.AddHome("person_me", 59.915, 10.755);
    // A year at home, but for the days in Rome.
    for (var date = new DateOnly(2024, 1, 1); date.Year == 2024; date = date.AddDays(1))
    {
      if (date is not { Month: 7, Day: >= 10 and <= 13 })
      {
        library.AddItem($"{date:yyyy-MM-dd}T09:00:00", lat: 59.916, lon: 10.756);
      }
    }

    var rome = new[] { "2024-07-10T10:00:00", "2024-07-10T15:00:00", "2024-07-11T10:00:00", "2024-07-11T15:00:00", "2024-07-12T10:00:00", "2024-07-12T15:00:00" }
        .Select(at => library.AddItem(at, lat: 41.9, lon: 12.49))
        .ToArray();
    var next = 0;
    var facts = new TestStoryFacts();
    var finder = new FindTripsStageExecutor(facts, newId: () => $"trip_{++next:D3}");
    library.RunOnItems(finder, library.AllItems());
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM trips;"), 1L, "The days in Rome are a trip.");

    // A copy of a photo in Rome arrives, dated a day later, and its pass reads it; it is merged away before the commit.
    var copy = library.AddItem("2024-07-13T10:00:00", lat: 41.9, lon: 12.49);
    var claimedAt = MinnexItems.FormatTimestamp(new DateTimeOffset(2026, 10, 4, 12, 0, 0, TimeSpan.Zero));
    var items = new[] { new PipelineWorkItem($"work_{copy}", 0, null, null, copy) };
    StageBatchCommit commit;
    using (var lane = finder.OpenLane(new StageLaneContext(library.Path, "job_story", "subtask_story", finder.StageId, PipelineExecutionClass.ConvergenceSweep, JsonSerializer.SerializeToElement(new { }), 0, (_, _) => { })))
    {
      commit = lane.ExecuteBatch(items, CancellationToken.None);
    }

    Equal(new MinnexItemService(library.Path, () => new DateTimeOffset(2026, 10, 4, 12, 0, 1, TimeSpan.Zero)).Merge(rome[0], copy, "copy_detection"), rome[0], "The copy is merged into the photo it copies.");
    IReadOnlyList<StageItemResult> results;
    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      var lastMerge = GoneMinnexItemRows.LastMergeSince(command, claimedAt)!;
      results = GoneMinnexItemRows.AfterStageCommit(command, items, claimedAt, anyMinnexItem: true, lastMerge, commit(command));
      transaction.Commit();
    }

    foreach (var result in results)
    {
      result.AfterCommit?.Invoke();
    }

    Check(results.Count == 1, "The pass commits: the merge left no point or trip of the copy to note.");
    Check(library.Scalar<long>("SELECT COUNT(*) FROM trip_items WHERE minnex_item_id = $id;", ("$id", copy)) == 0, "The guard takes out the copy's trip.");
    Check(library.Scalar<long>("SELECT COUNT(*) FROM trip_gone_items WHERE minnex_item_id = $id;", ("$id", copy)) == 1, "And notes the copy as gone.");

    var athome = library.AllItems().First();
    library.RunOnItems(finder, [athome]);
    Check(!finder.LastPassReadTheWholeLibrary, "The next pass reads only the days around the photos that changed.");
    Check(library.Scalar<long>("SELECT COUNT(*) FROM trip_points WHERE minnex_item_id = $id;", ("$id", copy)) == 0, "It forgets the copy's point.");
    var incremental = Snapshot(library);
    library.RunOnItems(new FindTripsStageExecutor(facts, newId: () => $"trip_{++next:D3}"), library.AllItems().Take(1), JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = true, engine = true } }));
    Equal(Snapshot(library), incremental, "A pass over the whole library finds the same trips and points.");

    static string Snapshot(StoryTestLibrary library) => string.Join('\n', library.Column("""
        SELECT id || '|' || first_day || '|' || last_day || '|' || item_count FROM trips ORDER BY id;
        """).Concat(library.Column("SELECT minnex_item_id || '>' || trip_id FROM trip_items ORDER BY minnex_item_id;"))
        .Concat(library.Column("SELECT minnex_item_id || '|' || day FROM trip_points ORDER BY minnex_item_id;"))
        .Concat(library.Column("SELECT 'gone ' || minnex_item_id FROM trip_gone_items ORDER BY minnex_item_id;")));
  }

  /// <summary>
  /// Two trips kept apart by a photo in neither of them join once it goes: a photo at home on a day between them,
  /// taken out of the library, and a photo far away that broke the run, dated to another month. A pass over those
  /// photos finds the trips again around the days they were taken on before, as a pass over the whole library does.
  /// </summary>
  private static void TripsJoinWhenAPhotoThatKeptThemApartGoes()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.HomeCountry, "NO");
    library.AddPerson("person_me", "Me");
    library.SetMe("person_me");
    library.AddHome("person_me", 59.915, 10.755);
    // A year at home, but for the days in Rome.
    for (var date = new DateOnly(2024, 1, 1); date.Year == 2024; date = date.AddDays(1))
    {
      if (date is not ({ Month: 7, Day: 10 or 12 or 13 } or { Month: 8, Day: >= 20 and <= 25 }))
      {
        library.AddItem($"{date:yyyy-MM-dd}T09:00:00", lat: 59.916, lon: 10.756);
      }
    }

    // Rome on the 10th, home on the 11th, Rome again from the evening of the 12th: 45 hours from the last photo of the first.
    foreach (var at in new[] { "2024-07-10T10:00:00", "2024-07-10T14:00:00", "2024-07-10T23:00:00", "2024-07-12T20:00:00", "2024-07-13T10:00:00", "2024-07-13T14:00:00" })
    {
      library.AddItem(at, lat: 41.9, lon: 12.49);
    }

    var between = library.Column("SELECT id FROM minnex_items WHERE captured_at = '2024-07-11T09:00:00';").Single();
    library.Execute("UPDATE minnex_items SET captured_at = '2024-07-11T12:00:00' WHERE id = $id;", ("$id", between));

    // Rome on 20 August and on the 25th, with a photo in Tokyo between them, more than 48 hours from each.
    foreach (var at in new[] { "2024-08-20T10:00:00", "2024-08-20T14:00:00", "2024-08-20T18:00:00", "2024-08-25T06:00:00", "2024-08-25T10:00:00", "2024-08-25T14:00:00" })
    {
      library.AddItem(at, lat: 41.9, lon: 12.49);
    }

    var tokyo = library.AddItem("2024-08-23T00:30:00", lat: 35.68, lon: 139.69);

    var next = 0;
    var facts = new TestStoryFacts();
    var finder = new FindTripsStageExecutor(facts, newId: () => $"trip_{++next:D3}");
    library.RunOnItems(finder, library.AllItems());
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM trips;"), 4L, "Each stay in Rome is a trip of its own.");
    Check(library.Scalar<long>("SELECT COUNT(*) FROM trip_items WHERE minnex_item_id IN ($between, $tokyo);", ("$between", between), ("$tokyo", tokyo)) == 0, "Neither photo that keeps them apart is in a trip.");

    library.Execute("UPDATE minnex_items SET state = 'deleted' WHERE id = $id;", ("$id", between));
    library.RunOnItems(finder, [between]);
    Check(!finder.LastPassReadTheWholeLibrary, "The photo taken out is a pass over the days around it.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM trips;"), 3L, "With the photo at home taken out, the first two stays in Rome are one trip.");

    library.Execute(
        "INSERT INTO item_capture_time_intent (minnex_item_id, kind, local_datetime, how, change_id) VALUES ($id, 'datetime', '2024-09-15T12:00:00', 'by_hand', 'change_test');",
        ("$id", tokyo));
    library.RunOnItems(finder, [tokyo]);
    Check(!finder.LastPassReadTheWholeLibrary, "The photo dated again is a pass over the days around it.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM trips;"), 2L, "With the photo in Tokyo dated to another month, the stays in Rome in August are one trip.");

    var incremental = Snapshot(library);
    library.RunOnItems(new FindTripsStageExecutor(facts, newId: () => $"trip_{++next:D3}"), library.AllItems().Take(1), JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = true, engine = true } }));
    Equal(Snapshot(library), incremental, "A pass over the whole library finds the same trips.");

    static string Snapshot(StoryTestLibrary library) => string.Join('\n', library.Column("""
        SELECT id || '|' || first_day || '|' || last_day || '|' || item_count || '|' || updated_at FROM trips ORDER BY id;
        """).Concat(library.Column("SELECT minnex_item_id || '>' || trip_id FROM trip_items ORDER BY minnex_item_id;")));
  }

  /// <summary>
  /// A home of the user's own for some months finds the trips of those months again, with the trips that reach into
  /// them, and no other: a job about the library, whose photo stands for it, reads only those days, and comes out as a
  /// pass over the whole library does.
  /// </summary>
  private static void AHomeOfTheUsersOwnFindsTheTripsOfItsMonthsAgain()
  {
    using var library = new StoryTestLibrary();
    library.SetSetting(IntentSettings.HomeCountry, "NO");
    library.AddPerson("person_me", "Me");
    library.SetMe("person_me");
    library.AddHome("person_me", 59.915, 10.755);
    for (var date = new DateOnly(2023, 1, 1); date.Year < 2025; date = date.AddDays(1))
    {
      // At home in Oslo, but for a long weekend in Trondheim at the start of every month.
      var away = date.Day <= 3;
      library.AddItem($"{date:yyyy-MM-dd}T10:00:00", lat: away ? 63.43 : 59.916, lon: away ? 10.39 : 10.756);
      library.AddItem($"{date:yyyy-MM-dd}T16:30:00", lat: away ? 63.431 : 59.917, lon: away ? 10.391 : 10.757);
    }

    var next = 0;
    var finder = new FindTripsStageExecutor(newId: () => $"trip_{++next:D3}");
    library.RunOnItems(finder, library.AllItems());
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM trips;"), 24L, "A trip to Trondheim every month.");

    // Lived in Trondheim in March and April 2024: those weekends were at home, and the days in Oslo away.
    library.AddHome("person_me", 63.43, 10.39, "2024-03", "2024-04");
    var homes = JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = true, changeSetIds = new[] { "change_home" } }, work = new { workId = "work_home", wholeLibrary = true, marker = true } });
    library.RunOnItems(finder, library.AllItems().Take(1), homes);
    Check(!finder.LastPassReadTheWholeLibrary, "The pass reads only the days around the months whose home changed.");
    Check(
        finder.LastPassWindows.Count == 1 && finder.LastPassWindows[0].From >= new DateOnly(2024, 2, 1) && finder.LastPassWindows[0].To <= new DateOnly(2024, 5, 31),
        $"Its days are those of March and April and of the trips that reach into them; got {string.Join(", ", finder.LastPassWindows)}.");
    Check(
        library.Scalar<long>("SELECT COUNT(*) FROM trips WHERE first_day IN ('2024-03-04', '2024-04-04');") == 2
          && library.Scalar<long>("SELECT COUNT(*) FROM trips WHERE first_day IN ('2024-03-01', '2024-04-01');") == 0,
        "The weekends in Trondheim are no trips then, and the weeks in Oslo are.");

    var incremental = Snapshot(library);
    library.RunOnItems(new FindTripsStageExecutor(newId: () => $"trip_{++next:D3}"), library.AllItems().Take(1), JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = true, engine = true } }));
    Equal(Snapshot(library), incremental, "A pass over the whole library finds the same trips.");

    static string Snapshot(StoryTestLibrary library) => string.Join('\n', library.Column("""
        SELECT id || '|' || title || '|' || first_day || '|' || last_day || '|' || item_count || '|' || home_latitude || '|' || updated_at FROM trips ORDER BY id;
        """).Concat(library.Column("SELECT minnex_item_id || '>' || trip_id FROM trip_items ORDER BY minnex_item_id;")));
  }

  /// <summary>
  /// An import that stopped after it found photos and before it fused them leaves no trip made of them and counts
  /// them on no day; once fused, they make their trip and are counted.
  /// </summary>
  private static void PhotosAnImportHasNotFusedMakeNoTripAndNoDay()
  {
    using var library = new StoryTestLibrary();
    var facts = new TestStoryFacts();
    library.SetSetting(IntentSettings.HomeCountry, "NO");
    for (var day = 1; day <= 6; day++)
    {
      library.AddItem($"2024-05-{day:00}T12:00:00", lat: 59.91, lon: 10.75);
    }

    var away = new List<string>();
    for (var day = 10; day <= 12; day++)
    {
      var id = library.AddItem($"2024-06-{day:00}T11:00:00", lat: 41.9, lon: 12.49);
      facts.ByItem[id] = new StoryItemFacts(PlaceIds: new[] { "place:rome" }, PlaceName: "Rome", CountryCode: "IT");
      away.Add(id);
    }

    facts.Places["place:rome"] = new TripPlace("Rome", false);
    library.AddItem("2024-06-15T09:00:00", lat: 59.91, lon: 10.75);
    var ids = $"[{string.Join(", ", away.Select(id => $"\"{id}\""))}]";
    library.Execute("""
        INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
        VALUES ('job_stopped', 'import', 'Stopped import', 'cancelled', '["fuse_metadata","summarize_days","find_trips"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', '2026-01-01T00:00:00.000Z');
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, state, created_at)
        VALUES ('subtask_stopped_fuse', 'job_stopped', 'fuse_metadata', 'Fuse metadata', 'cancelled', '2026-01-01');
        INSERT INTO job_source_folders (id, job_id, position, source_folder_id, selected_path, created_at)
        SELECT 'job_source_folder_stopped', 'job_stopped', 0, source_folder_id, 'photos', '2026-01-01' FROM file_copies LIMIT 1;
        INSERT INTO discovered_files (id, job_id, job_source_folder_id, file_copy_id, revision_id, outcome, relative_path, file_size, file_modified_date, file_format, discovered_at)
        SELECT 'discovered_' || c.id, 'job_stopped', 'job_source_folder_stopped', c.id, c.active_revision_id, 'new', c.relative_path, 42000, '2026-01-01', c.file_format, '2026-01-01'
        FROM file_copies AS c WHERE c.minnex_item_id IN (SELECT value FROM json_each($ids));
        """, ("$ids", ids));

    var trips = new FindTripsStageExecutor(facts, library.Changes);
    var days = new SummarizeDaysStageExecutor(facts, library.Changes);
    library.RunOnItems(trips, library.AllItems());
    library.RunOnItems(days, library.AllItems());
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM trips;"), 0L, "Photos the import has not fused make no trip.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_days WHERE minnex_item_id IN (SELECT value FROM json_each($ids));", ("$ids", ids)), 0L, "They are counted on no day.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_days;"), 7L, "The photos that came in whole are.");

    // The import's fusion runs later: the photos are whole, and its day and trip stages take them in.
    library.Execute("""
        INSERT INTO effective_values (minnex_item_id, captured_at_local, captured_at_precision, captured_at_source, canonical_chosen_by, shown_file_count, provenance, signature, fused_at)
        SELECT value, '2024-06-10T11:00:00', 'datetime', 'camera', 'score', 1, jsonb('{}'), 'fused', '2026-01-01' FROM json_each($ids);
        """, ("$ids", ids));
    library.RunOnItems(days, away);
    library.RunOnItems(trips, away);
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM trips;"), 1L, "Once fused, they make their trip.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_days WHERE minnex_item_id IN (SELECT value FROM json_each($ids));", ("$ids", ids)), 3L, "And they are counted on their days.");
  }

  private static void OnThisDayFindsEachEarlierYearByItsDate()
  {
    using var library = new StoryTestLibrary();
    library.AddItem("2020-02-29T12:00:00");
    library.AddItem("2021-03-01T12:00:00");
    var june = library.AddItem("2022-06-01T12:00:00");
    library.RunOnItems(new SummarizeDaysStageExecutor(), library.AllItems());
    library.ShowAll();
    var queries = new StoryQueries(library.Path);
    string[] Years(DateOnly date) => queries.OnThisDay(date)["years"]!.AsArray().Select(year => year!["date"]!.GetValue<string>()).ToArray();
    Check(Years(new DateOnly(2024, 2, 29)).SequenceEqual(["2020-02-29"]), "29 February finds the leap years before it.");
    Check(Years(new DateOnly(2025, 3, 1)).SequenceEqual(["2021-03-01"]), "1 March finds 1 March, not 29 February.");
    Check(Years(new DateOnly(2022, 6, 1)).Length == 0 && Years(new DateOnly(2023, 6, 1)).SequenceEqual(["2022-06-01"]), "Only earlier years count.");
    Equal(queries.OnThisDay(new DateOnly(2023, 6, 1))["years"]![0]!["minnexItemIds"]![0]!.GetValue<string>(), june, "Each year carries its items.");

    using var connection = PipelineSqlite.OpenRead(library.Path);
    using var command = connection.CreateCommand();
    command.CommandText = "EXPLAIN QUERY PLAN " + StoryQueries.OnThisDaySql;
    command.Parameters.AddWithValue("$dates", "[\"2020-06-01\",\"2021-06-01\"]");
    var plan = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        plan.Add(reader.GetString(3));
      }
    }

    Check(plan.Any(step => step.Contains("idx_item_days_date", StringComparison.Ordinal)), $"On this day finds its days through the date index: {string.Join(" / ", plan)}");
  }

  private static void ComingUpAndYearAfterYearListEveryDay()
  {
    // 130 people whose birthdays follow each other from 1 January, each with photos on it in 2022 and 2023.
    using var library = new StoryTestLibrary();
    var first = new DateOnly(2010, 1, 1);
    var people = Enumerable.Range(0, 130).Select(k => (Id: $"person_{k}", Born: first.AddDays(k))).ToArray();
    string Day(DateOnly day, string format) => day.ToString(format, CultureInfo.InvariantCulture);
    library.Execute("INSERT INTO persons (id, name, born, state, created_by, created_at, updated_at) VALUES "
        + string.Join(", ", people.Select(person => $"('{person.Id}', 'Person {person.Id}', '{Day(person.Born, "yyyy-MM-dd")}', 'active', 'user', '2026-01-01', '2026-01-01')")) + ";");
    foreach (var person in people)
    {
      library.AddItem($"2022-{Day(person.Born, "MM-dd")}T12:00:00");
      library.AddItem($"2023-{Day(person.Born, "MM-dd")}T12:00:00");
    }

    library.RunOnItems(new SummarizeDaysStageExecutor(), library.AllItems());
    library.ShowAll();
    var queries = new StoryQueries(library.Path);
    int Birthdays(JsonObject answer) => answer["specialDays"]!.AsArray().Count(day => day!["id"]!.GetValue<string>().StartsWith("birthday:", StringComparison.Ordinal));
    Equal(Birthdays(queries.ComingUp(new DateOnly(2024, 12, 31), 42)), 42, "Coming up lists every birthday of the next six weeks, not the first ten.");
    Equal(Birthdays(queries.YearAfterYear()), 130, "Year after year lists every day with photos in two or more years.");
  }

  private static async Task SpecialDaysFollowTheChecksForSensitiveContentAsync()
  {
    using var library = new StoryTestLibrary();
    library.Execute("INSERT INTO persons (id, name, born, state, created_by, created_at, updated_at) VALUES ('person_anna', 'Anna Berg', '2019-06-01', 'active', 'user', '2026-01-01', '2026-01-01');");
    library.AddItem("2022-06-01T09:00:00");
    library.AddItem("2023-06-01T09:00:00");
    var late = library.AddItem("2024-06-01T09:00:00");
    library.RunOnItems(new SummarizeDaysStageExecutor(), library.AllItems());
    library.ShowAll();
    library.Execute("UPDATE item_sensitivity SET assessed = 1, not_assessed_reason = NULL, state = 'blurred', out_of_sight = 1, assessed_at = '2026-01-01T12:00:00.000Z' WHERE minnex_item_id = $id;", ("$id", late));
    var queries = new StoryQueries(library.Path);
    int Years() => queries.YearAfterYear()["specialDays"]!.AsArray().Single(day => day!["id"]!.GetValue<string>() == "birthday:person_anna")!["years"]!.AsArray().Count;
    Equal(Years(), 2, "A photo the settings keep out after its check is not counted.");
    library.Execute("UPDATE item_sensitivity SET assessed = 1, not_assessed_reason = NULL, state = 'not_sensitive', out_of_sight = 0, assessed_at = '2026-01-02T00:00:00.000Z' WHERE minnex_item_id = $id;", ("$id", late));
    Equal(Years(), 3, "Its check ran again and the settings let it show: the special days are counted again.");
    Equal(queries.SpecialDaysMade, 2, "Once for each check.");

    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      using var command = connection.CreateCommand();
      command.CommandText = "EXPLAIN QUERY PLAN SELECT MAX(assessed_at) FROM item_sensitivity;";
      using var reader = command.ExecuteReader();
      Check(reader.Read() && reader.GetString(3).Contains("idx_item_sensitivity_assessed_at", StringComparison.Ordinal), "The last check is read from its index.");
    }

    // An answer only grown old is given at once while it is counted again.
    var aging = new StoryQueries(library.Path) { SpecialDaysMaxAge = TimeSpan.Zero };
    var first = aging.YearAfterYear().ToJsonString();
    Equal(aging.SpecialDaysMade, 1, "The first answer is counted.");
    library.Execute("UPDATE minnex_items SET state = 'deleted' WHERE id = $id;", ("$id", late));
    Equal(aging.YearAfterYear().ToJsonString(), first, "Grown old, the last answer is given while it is counted again.");
    await aging.SpecialDaysCounted();
    Equal(aging.SpecialDaysMade, 2, "It was counted again.");
    Check(!aging.YearAfterYear()["specialDays"]!.AsArray().Any(day => day!["id"]!.GetValue<string>() == "birthday:person_anna" && day["years"]!.AsArray().Count == 3), "The next request has the new count.");
  }

  private static void TripsAreToldByThePhotosTheLibraryShows()
  {
    using var library = new StoryTestLibrary();
    var shown = library.AddItem("2024-07-01T10:00:00", lat: 60.39, lon: 5.32);
    var hidden = library.AddItem("2024-07-02T10:00:00", lat: 60.47, lon: 5.10);
    var alone = library.AddItem("2024-08-01T10:00:00", lat: 60.39, lon: 5.32);
    library.ShowAll();
    library.Execute(
        """
        INSERT INTO trips (id, title, first_day, last_day, days, photo_days, home_latitude, home_longitude, home_from_record, path, path_m, farthest_m,
                           farthest_latitude, farthest_longitude, countries, places, people, temperature_min, temperature_max, workout_ids, event_id, item_count, updated_at)
        VALUES ('trip_a', 'Bergen', '2024-07-01', '2024-07-02', 2, 2, 59.9, 10.7, 0, x'', 0, 0, 60.4, 5.3, '["NO"]', '["Bergen"]', '["person_hidden","person_anna"]', NULL, NULL, '[]', NULL, 2, '2026-01-01'),
               ('trip_b', 'Bergen again', '2024-08-01', '2024-08-01', 1, 1, 59.9, 10.7, 0, x'', 0, 0, 60.4, 5.3, '["NO"]', '["Bergen"]', '[]', NULL, NULL, '[]', NULL, 1, '2026-01-01');
        INSERT INTO trip_items (minnex_item_id, trip_id) VALUES ($shown, 'trip_a'), ($hidden, 'trip_a'), ($alone, 'trip_b');
        INSERT INTO item_days (minnex_item_id, date, rough, located, video) VALUES ($shown, '2024-07-01', 0, 1, 0), ($hidden, '2024-07-02', 0, 1, 0), ($alone, '2024-08-01', 0, 1, 0);
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES ('person_hidden', 'Hidden', 1, 'active', 'user', '2026-01-01', '2026-01-01');
        INSERT INTO persons (id, name, state, created_by, created_at, updated_at) VALUES ('person_anna', 'Anna', 'active', 'user', '2026-01-01', '2026-01-01');
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($shown, 'person_anna', 1);
        """,
        ("$shown", shown),
        ("$hidden", hidden),
        ("$alone", alone));
    library.Execute("INSERT INTO item_weather (minnex_item_id, state, reading, stage_version, updated_at) VALUES ($id, 'hour', '{\"temperature\":14.5,\"condition\":\"clear\"}', 1, '2026-01-01');", ("$id", shown));
    var queries = new StoryQueries(library.Path, shownTrips: new ShownTrips(library.Path, new LibraryStoryFacts()));
    Equal(queries.Trip("trip_a", includeItems: true)!["minnexItemIds"]!.AsArray().Count, 2, "With nothing hidden the trip holds both photos.");
    var plain = queries.Trip("trip_a")!;
    Check(plain["minnexItemIds"] is null && plain["dayCounts"]!.AsArray().Select(day => $"{day!["date"]}:{day["count"]}").SequenceEqual(["2024-07-01:1", "2024-07-02:1"]) && plain["itemCount"]!.GetValue<int>() == 2,
        "A trip is answered with its photo count per day, and its photo ids only when asked.");
    var days = queries.TripDays("trip_a", 0, 24)!;
    Check(days["total"]!.GetValue<int>() == 2 && days["days"]!.AsArray().Select(day => $"{day!["date"]}:{day["count"]}").SequenceEqual(["2024-07-01:1", "2024-07-02:1"]), "The trip's days come with their counts.");
    Check(days["days"]![0]!["weather"]!["temperature"]!.GetValue<double>() == 14.5 && days["days"]![1]!["weather"] is null, "A day carries the weather of its first photo with a temperature.");
    var second = queries.TripDays("trip_a", 1, 1)!;
    Check(second["total"]!.GetValue<int>() == 2 && second["days"]!.AsArray().Single()!["date"]!.GetValue<string>() == "2024-07-02", "The days come a page at a time.");
    Check(queries.TripDays("trip_missing", 0, 24) is null, "An unknown trip has no days.");

    var full = queries.TripsText();
    Equal(queries.TripsText(), full, "The trips list is answered again from the list made before.");
    Equal(queries.TripsBuilt, 1, "With nothing changed the list is made once.");
    var card = queries.Trips(cards: true)["trips"]!.AsArray().Single(trip => trip!["id"]!.GetValue<string>() == "trip_a")!;
    Check(card["path"] is null && card["places"] is null && card["home"] is null && card["workoutCount"]!.GetValue<int>() == 0 && card["itemCount"]!.GetValue<int>() == 2 && card["days"]!.GetValue<int>() == 2,
        "A trip's card carries what a list draws and not its path or places.");
    Equal(queries.TripsBuilt, 1, "The cards come from the same list.");

    library.Hide(hidden);
    library.Hide(alone);
    var trips = queries.Trips()["trips"]!.AsArray();
    Equal(queries.TripsBuilt, 2, "Photos hidden, the list is made again.");
    Check(queries.Trips(cards: true)["trips"]!.AsArray().Single()!["itemCount"]!.GetValue<int>() == 1, "And so are the cards.");
    Check(queries.TripDays("trip_a", 0, 24)!["days"]!.AsArray().Select(day => day!["date"]!.GetValue<string>()).SequenceEqual(["2024-07-01"]), "A hidden photo makes no day of the trip.");
    Check(trips.Count == 1 && trips[0]!["id"]!.GetValue<string>() == "trip_a", "A trip whose photos are all hidden is not listed.");
    Check(trips[0]!["itemCount"]!.GetValue<int>() == 1 && trips[0]!["photoDays"]!.GetValue<int>() == 1, "A trip counts only the photos the library shows, and their days.");
    Check(trips[0]!["people"]!.AsArray().Select(person => person!.GetValue<string>()).SequenceEqual(new[] { "person_anna" }), "A hidden person is not among a trip's people.");
    var trip = queries.Trip("trip_a", includeItems: true)!;
    Check(trip["minnexItemIds"]!.AsArray().Select(id => id!.GetValue<string>()).SequenceEqual(new[] { shown }), "A hidden photo is not among a trip's photos.");
    Check(trip["dayCounts"]!.AsArray().Select(day => day!["date"]!.GetValue<string>()).SequenceEqual(new[] { "2024-07-01" }), "Nor does it count on its day.");
    Check(queries.Trip("trip_b") is null, "A trip of hidden photos only is not shown.");
    Check(queries.TripLegsOf("trip_a")!["days"]!.AsArray().All(day => day!["date"]!.GetValue<string>() == "2024-07-01"), "A hidden photo marks no stop on the trip's way.");

    library.Execute(
        """
        INSERT INTO intent_changes (id, change_set_id, seq, actor, target_kind, target_id, field) VALUES ('change_1', 'set_1', 1, 'user', 'face', 'face_1', 'person');
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($shown, 'person_ben', 1);
        """,
        ("$shown", shown));
    queries.TripsText();
    Equal(queries.TripsBuilt, 2, "A face confirmed of someone not hidden does not make the list again.");
    library.Execute("INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($shown, 'person_hidden', 1);", ("$shown", shown));
    Check(queries.Trips()["trips"]!.AsArray().Count == 0 && queries.TripsBuilt == 3, "A hidden person found in a trip's last photo makes the list again, without the trip.");
  }
}
