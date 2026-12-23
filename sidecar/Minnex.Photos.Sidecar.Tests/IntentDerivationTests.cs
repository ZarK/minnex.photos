using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The derivation dispatcher: intent change sets become high-priority enrichment jobs that run
/// the registered stages of their derivations in plan order, through the real scheduler, lanes
/// and writer. Two stages stand in for the effective values and place inference: one writes the
/// effective capture time from the capture time intent, the next reads that value, so their
/// order and the time the written value takes to be readable are real measurements.
/// </summary>
internal static partial class IntentDerivationTests
{
  private static readonly StageId FuseMetadata = new("fuse_metadata");
  private static readonly StageId ChooseVisualCopy = CopyStageContracts.ChooseVisualCopyStageId;
  private static readonly StageId PlaceInTime = new("place_in_time");
  private static readonly StageId FetchWeather = new("fetch_weather");
  private static readonly FieldName EffectiveTime = new("effective_capture_time");
  private static readonly StageId EffectiveLocation = new("effective_location");
  private static readonly StageId LoadStage = new("import_load");
  private static readonly StageId SummarizeDays = new("summarize_days");
  private static readonly StageId FindTrips = new("find_trips");
  private static readonly StageId AssessSensitivity = new("assess_sensitivity");
  private static readonly StageId LearnPeople = new("learn_people");
  private static readonly StageId NamePlaces = new("name_places");
  private static readonly StageId DetectFaces = new("detect_faces");
  private static readonly StageId ReadFaces = new("read_faces");
  private static readonly StageId MatchFaces = new("match_faces");
  private static readonly StageId ScoreItems = new("score_items");
  private static readonly FieldName FaceEmbedding = new("face_embedding");
  private static readonly FieldName FaceNeighbors = new("face_neighbors");
  private static readonly EngineReason MergedPhotos = EngineReason.ForRules(EngineDerivationRequests.DaysAndTrips, "merged_photos", FusionStore.RepairVersion);

  public static void Run()
  {
    EveryDerivationOfTheDefaultPlanHasARoute();
    ACaptureTimeWriteRunsItsRegisteredStagesInOrderAndReportsTheRest();
    AWriteToAnItemItsJobStillWorksOnWaitsAndThenRuns();
    AWriteWithoutMinnexItemsDerivesOverTheLibrary();
    AWriteWithoutStagesPublishesItsDimensionsAtOnce();
    AnUnavailableStageIsReportedAndDoesNotStopTheFeed();
    TheDispatcherContinuesWhereItStoppedAfterARestart();
    TheWrittenItemsDerivedValueIsReadableWithinHalfASecond();
    NamingAFaceFindsTheTripsOfItsPhotoAndHidingAPersonThoseOfTheirPhotosOnly();
    AChangeAboutAPetRefreshesThePhotosPutWithIt();
    MergingOrChangingPeopleWorksOnTheirPhotosAndDatesOnly();
    AChangeOfPlacesWorksOnThePhotosWithinReachOnly();
    NamingAFaceLearnsThePeopleBeforeTheTripsAndDaysOfItsPhoto();
    ANewShownCopyMatchesItsFacesBeforeLearningThePeopleTheTripsAndDaysRead();
    ShowingAnotherFileMergesNothingAndRunsNoTimeOrPlaceWork();
    TheEnginesRequestsGatherIntoOneJobWhileTheLastHasNotStarted();
    RequestsARunningJobAsksForBatchByBatchMakeOneJobOnceItEnded();
    AChangeAboutTheLibraryMakesTheDaysOnceNotForEachFewThousandItems();
    TheEnginesRequestsOutliveARestartAndTheirJobsAreFollowedToTheEnd();
    ARequestWaitsForAMissingStageWithoutKeepingTheLoopBusy();
    ARequestWhoseJobCannotBeMadeKeepsWaiting();
    RequestsOfOneDerivationForTwoReasonsAreTwoJobs();
    APhotoTwoReasonsAskForInOnePassIsOneJobsAtATime();
    ARequestAboutTheWholeLibraryIsWorkOverTheLibraryWithNoPhotosOfItsOwn();
    AnUndoneImportOfPhotosOnDaysOfTheirOwnTakesOutTheirDaysAndTrip();
    ARequestInACommitIsDurableWithTheCommitOnly();
    AVersionCheckWritesItsRequestWithItsVersion();
    ALibraryMadeBeforeCaptionsToldWhosePlaceAsksForTheDaysTakenAtPlaces();
    AJobOfChangesCarriesOneReasonForEachCommandAndOrigin();
    AStageOfAJobOfMixedReasonsAsksForTheOwnersChangesOnly();
    TheJobsOfOneReasonAreOneWorkWithItsStepsAndPhotos();
    TheWorksPhotosAreKeptAndGrowWithItsJobs();
    AWorkReadWhileItsJobIsMadeHasEveryPhotoOnceItIsMade();
    AChangeAboutTheLibraryIsOneWorkOverItsPhasesAndItsFollowUp();
    AChangeAboutTheLibraryCountsItsPhaseOverEveryPhoto();
    AChangeAboutTheLibraryCountsThePhotosOfTheDaysItReaches();
    AWorkWhoseJobsAreCancelledIsStoppingUntilTheyEnded();
    ARequestInAStageCommitCostsLittle();
    AWorkOfManyJobsIsReadQuicklyAndSmall();
    AListOfManyWorksKeepsEveryOneAddedUp();
    PauseAllHoldsDerivationsAndPausedJobsKeepGatheringUntilResumed();
    AQueuedNextBatchTransitionsEarlierDoneStepsToWaiting();
    Console.WriteLine("Intent derivation tests passed.");
  }

  private static void EveryDerivationOfTheDefaultPlanHasARoute()
  {
    var writeKinds = typeof(IntentWriteKind).GetFields(BindingFlags.Public | BindingFlags.Static).Select(field => (string)field.GetValue(null)!).ToArray();
    var planless = writeKinds.Where(kind => !IntentDerivationPlan.Default.For(kind).Any()).ToArray();
    Require(writeKinds.Length > 0 && planless.Length == 0, $"Every write kind should have derivations in the default plan; missing: {string.Join(", ", planless)}.");
    var unrouted = writeKinds
        .SelectMany(kind => IntentDerivationPlan.Default.For(kind))
        .Distinct(StringComparer.Ordinal)
        .Where(derivation => IntentDerivationRoutes.For(derivation) is null)
        .ToArray();
    Require(unrouted.Length == 0, $"Every derivation of the default plan should have a route; missing: {string.Join(", ", unrouted)}.");
    Require(IntentDerivationRoutes.For("leaves:date") is { Kind: DerivationRouteKind.Leaves, Dimension: "date" }, "A leaves derivation publishes its dimension.");
    Require(IntentDerivationRoutes.For("effective_time")!.StageIds.Single() == FuseMetadata, "The effective time is fused metadata.");
    Require(
        IntentDerivationRoutes.For(EngineDerivationRequests.ItemFolders) is { Kind: DerivationRouteKind.Stages } folders && folders.StageIds.SequenceEqual(new[] { FuseMetadata }),
        "The file names and folders of photos whose files changed their paths are merged values alone.");
    Require(IntentDerivationRoutes.For("no_such_derivation") is null, "An unknown derivation is not guessed.");
  }

  private static void ACaptureTimeWriteRunsItsRegisteredStagesInOrderAndReportsTheRest()
  {
    using var library = new DerivationLibrary();
    var item = library.Intent.AddItem();
    var written = library.Intent.Run("setCaptureTime", new { at = "2024-05-17T10:00:00" }, new[] { item });

    var pass = library.Dispatcher.RunPass();
    Require(pass.ChangeSets == 1 && pass.JobIds.Count == 1, $"One change set should become one job; got {pass}.");
    var jobId = pass.JobIds[0];
    Require(library.Intent.Scalar<string>("SELECT type FROM jobs WHERE id = $id;", ("$id", jobId)) == "enrichment", "The derivation job is an enrichment job.");
    Require(library.Intent.Scalar<string>("SELECT json_extract(job_params, '$.priority') FROM jobs WHERE id = $id;", ("$id", jobId)) == "high", "The derivation job runs at high priority.");
    Require(
        library.Intent.Rows("SELECT stage_id FROM job_subtasks WHERE job_id = $id ORDER BY stage_id;", ("$id", jobId)).SequenceEqual(new[] { "fetch_weather", "fuse_metadata", "place_in_time" }),
        "The job runs the registered stages of the queued derivations.");
    Require(
        library.Intent.Rows("SELECT i.minnex_item_id FROM job_subtask_items AS i JOIN job_subtasks AS s ON s.id = i.subtask_id WHERE s.job_id = $id AND s.stage_id = 'fuse_metadata';", ("$id", jobId)).SequenceEqual(new[] { item }),
        "The job is seeded with the written minnex item.");

    var report = IntentDerivationEndpoints.Read(library.Intent.Path, written.ChangeSetId!)!;
    var statuses = report["derivations"]!.AsArray().ToDictionary(node => node!["derivation"]!.GetValue<string>(), node => node!["state"]!.GetValue<string>());
    Require(statuses["effective_time"] == "queued" && statuses["inferred_place"] == "queued" && statuses["weather"] == "queued", "The derivations with registered stages are queued.");
    Require(statuses["place_name"] == "skipped" && statuses["trips"] == "skipped", "Derivations whose stage is not registered are skipped.");
    Require(
        report["derivations"]!.AsArray().Single(node => node!["derivation"]!.GetValue<string>() == "place_name")!["reason"]!.GetValue<string>() == "Stage 'name_places' is not registered.",
        "A skipped derivation says why.");
    Require(statuses["leaves:date"] == "published" && statuses["representatives"] == "on_read", "Leaves are published and query-time values are read.");
    Require(library.Sink.Changes.Count == 1 && library.Sink.Changes[0].Applied is { } applied && applied.ChangeSetIds.Single() == written.ChangeSetId, "intent.applied is published when the change set is queued.");
    Require(library.Sink.Changes[0].Applied!.Command == "setCaptureTime", "intent.applied names the command that wrote the change set.");

    library.Scheduler.Tick();
    var fused = library.Derived(item, FuseMetadata);
    var placed = library.Derived(item, PlaceInTime);
    Require(fused?.Value == "2024-05-17T10:00:00", $"The effective time should follow the write; got {fused}.");
    Require(placed?.Value == "2024-05-17T10:00:00" && placed.Sequence > fused!.Sequence, "Place inference runs after the effective time and reads the new value.");
    Require(library.Derived(item, FetchWeather)!.Sequence > placed!.Sequence, "Weather runs after place inference.");

    pass = library.Dispatcher.RunPass();
    Require(pass.FinishedJobs == 1, "The pass after the job ended finishes its change set.");
    Require(library.Intent.Scalar<string>("SELECT state FROM intent_derivation_runs WHERE change_set_id = $id;", ("$id", written.ChangeSetId)) == "done", "The change set's derivations are done.");
    var ended = library.Sink.Changes[^1];
    Require(ended.Applied is null && ended.MinnexItemIds.SequenceEqual(new[] { item }) && ended.Dimensions!.Contains("date") && ended.Dimensions!.Contains("tidy"), "The changed dimensions are published once the job ended.");
  }

  private static void AWriteToAnItemItsJobStillWorksOnWaitsAndThenRuns()
  {
    using var library = new DerivationLibrary();
    var item = library.Intent.AddItem();
    library.Intent.Run("setCaptureTime", new { at = "2024-05-17T10:00:00" }, new[] { item });
    var first = library.Dispatcher.RunPass();
    var second = library.Intent.Run("setCaptureTime", new { at = "2024-06-01T08:30:00" }, new[] { item });
    var third = library.Intent.Run("setCaptureTime", new { at = "2024-06-02T08:30:00" }, new[] { item });

    var announcedBefore = library.Sink.Changes.Count;
    var waiting = library.Dispatcher.RunPass();
    Require(first.JobIds.Count == 1 && waiting.ChangeSets == 0, "Writes to an item whose derivation job has not ended wait.");
    var announced = library.Sink.Changes.Skip(announcedBefore).ToArray();
    Require(
        announced.Length == 2
          && announced.Select(change => change.Applied?.ChangeSetIds.Single()).SequenceEqual(new[] { second.ChangeSetId, third.ChangeSetId })
          && announced.All(change => change.MinnexItemIds.SequenceEqual(new[] { item }) && change.Dimensions is null && change.Applied!.Command == "setCaptureTime")
          && announced.All(change => change.Applied!.Derivations.Count > 0 && change.Applied.Derivations.All(status => status.State == "waiting")),
        $"Waiting change sets are announced at once, in feed order, with their items to refresh; got {announced.Length}.");
    library.Dispatcher.RunPass();
    Require(library.Sink.Changes.Count == announcedBefore + 2, "A waiting change set is announced once, not on every pass.");

    library.Scheduler.Tick();
    var next = library.Dispatcher.RunPass();
    Require(next.FinishedJobs == 1 && next.ChangeSets == 2 && next.JobIds.Count == 1, $"Once the job ended, the waiting change sets run together in one job; got {next}.");
    var taken = library.Sink.Changes.Skip(announcedBefore + 2).ToArray();
    Require(
        taken.Length == 3 && taken.All(change => change.Applied is null && change.MinnexItemIds.SequenceEqual(new[] { item })),
        "A change set announced while it waited is refreshed when it is taken but not announced again.");
    library.Scheduler.Tick();
    Require(library.Derived(item, FuseMetadata)?.Value == "2024-06-02T08:30:00", "The newest write wins.");
  }

  private static void AWriteWithoutMinnexItemsDerivesOverTheLibrary()
  {
    using var library = new DerivationLibrary();
    var items = Enumerable.Range(0, 3).Select(index => library.AddLibraryItem(index)).ToArray();
    var written = library.Intent.Run("settings.set", new { key = "weather.enabled", value = true }, surface: "settings");

    var pass = library.Dispatcher.RunPass();
    Require(pass.JobIds.Count == 1, "A weather setting should run the weather stage.");
    Require(
        library.Intent.Rows("SELECT i.minnex_item_id FROM job_subtask_items AS i WHERE i.job_id = $id ORDER BY i.item_index;", ("$id", pass.JobIds[0])).SequenceEqual(items),
        "A change set without minnex items is seeded with every active minnex item.");
    var report = IntentDerivationEndpoints.Read(library.Intent.Path, written.ChangeSetId!)!;
    Require(report["wholeLibrary"]!.GetValue<bool>() && report["derivations"]![0]!["stageIds"]![0]!.GetValue<string>() == "fetch_weather", "The report says the derivation covers the library.");
    library.Scheduler.Tick();
    library.Dispatcher.RunPass();
    Require(library.Sink.Changes[^1] is { WholeLibrary: true, Applied: null }, "The library-wide change is published when the job ended.");
  }

  /// <summary>
  /// A change of place records works on the photos within reach of them, never on every photo of the library: a home of
  /// someone else names whose place again for the photos within its radius and those it was found at, in a job that
  /// counts them and makes no day or trip; a place people go makes the days and trips of its photos again once their
  /// places are named; a home of the user's own still sums up every day, with whose place named again for the photos
  /// within its reach only; and a change no photo is taken at runs no job.
  /// </summary>
  private static void AChangeOfPlacesWorksOnThePhotosWithinReachOnly()
  {
    using var library = new DerivationLibrary(stories: true, places: true);
    var items = Enumerable.Range(0, 6).Select(index => library.AddLibraryItem(index)).ToArray();
    void Place(string item, double lat, double lon)
    {
      using var connection = library.Intent.Open();
      using var command = connection.CreateCommand();
      command.CommandText = """
          INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, inputs, stage_version, derived_by, derived_at)
          VALUES ($item, $lat, $lon, 'gps', 1, 0, 'test', 1, 'name_places', '2026-01-01');
          """;
      command.Parameters.AddWithValue("$item", item);
      command.Parameters.AddWithValue("$lat", lat);
      command.Parameters.AddWithValue("$lon", lon);
      command.ExecuteNonQuery();
    }

    // Two photos by the house, one 300 m away and three in another town.
    Place(items[0], 59.9, 10.75);
    Place(items[1], 59.9002, 10.7503);
    Place(items[2], 59.9027, 10.75);
    foreach (var item in items[3..])
    {
      Place(item, 60.39, 5.32);
    }

    string[] Seeds(string jobId) => library.Intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id ORDER BY minnex_item_id;", ("$id", jobId)).ToArray();
    string[] Stages(string jobId) => library.Intent.Rows("SELECT stage_id FROM job_subtasks WHERE job_id = $id ORDER BY stage_id;", ("$id", jobId)).ToArray();
    JsonObject Work(string jobId) => JsonNode.Parse(library.Intent.Scalar<string>("SELECT json_extract(job_params, '$.work') FROM jobs WHERE id = $id;", ("$id", jobId))!)!.AsObject();
    string State(string changeSetId, string derivation) => IntentDerivationEndpoints.Read(library.Intent.Path, changeSetId)!["derivations"]!.AsArray()
        .Single(node => node!["derivation"]!.GetValue<string>() == derivation)!["state"]!.GetValue<string>();
    void Finish()
    {
      for (var round = 0; round < 4; round++)
      {
        library.Scheduler.Tick();
        library.Dispatcher.RunPass();
      }
    }

    var anna = library.Intent.Run("people.create", new { name = "Anna" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var me = library.Intent.Run("people.create", new { name = "Me" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Intent.Run("settings.set", new { key = IntentSettings.Me, value = me }, surface: "settings");
    library.Dispatcher.RunPass();
    Finish();

    var home = library.Intent.Run("homes.add", new { kind = "home", location = new { lat = 59.9, lon = 10.75 }, radius = 80 }, new[] { anna }, surface: "what_is_this_place");
    var pass = library.Dispatcher.RunPass();
    Require(pass.JobIds.Count == 1, $"A home of someone else runs one job; got {pass}.");
    var job = pass.JobIds[0];
    Require(Seeds(job).SequenceEqual(items[..2]), $"Its job works on the photos within the home's radius only; got {string.Join(", ", Seeds(job))}.");
    Require(Stages(job).SequenceEqual(new[] { "name_places", "summarize_days" }), $"It names whose place again and makes the days that tell it, but no trip; got {string.Join(", ", Stages(job))}.");
    Require(!Work(job)["wholeLibrary"]!.GetValue<bool>() && !Work(job)["marker"]!.GetValue<bool>(), "Its work is about its photos, not the whole library.");
    Require(library.Intent.Scalar<string>("SELECT name FROM jobs WHERE id = $id;", ("$id", job)) == "Updating 2 photos after your change", "It says how many photos it works on.");
    Require(State(home.ChangeSetId!, "whose_place") == "queued" && State(home.ChangeSetId!, "chapters") == "queued" && State(home.ChangeSetId!, "trips") == "skipped", "Whose place and the days are queued; the trips are not.");
    Finish();

    // The home moves to the other town: the photos it was found at and those within reach of it now.
    var homeId = home.Created["homeId"]!.GetValue<string>();
    using (var connection = library.Intent.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "INSERT INTO item_at_places (minnex_item_id, seq, target_kind, target_id, inferred) VALUES ($item, 0, 'home', $home, 0);";
      command.Parameters.AddWithValue("$item", items[0]);
      command.Parameters.AddWithValue("$home", homeId);
      command.ExecuteNonQuery();
    }

    library.Intent.Run("homes.update", new { location = new { lat = 60.39, lon = 5.32 } }, new[] { homeId }, surface: "what_is_this_place");
    job = library.Dispatcher.RunPass().JobIds.Single();
    Require(Seeds(job).SequenceEqual(items[3..].Prepend(items[0])), $"A moved home works on the photos it was found at and those within reach now; got {string.Join(", ", Seeds(job))}.");
    Finish();

    // A place people go names photos: their days and trips follow in the same job, once their places are named.
    var cafe = library.Intent.Run("venues.add", new { name = "Café", kind = "cafe", location = new { lat = 59.9, lon = 10.75 }, radius = 60 }, surface: "what_is_this_place");
    job = library.Dispatcher.RunPass().JobIds.Single();
    Require(
        Seeds(job).SequenceEqual(items[..2]) && Stages(job).SequenceEqual(new[] { "find_trips", "name_places", "summarize_days" }),
        $"A place people go names the places of the photos within its radius and makes their trips and days in one job; got {string.Join(", ", Stages(job))}.");
    Require(State(cafe.ChangeSetId!, "trips") == "queued", "Its trips are queued.");
    Finish();
    Require(library.Intent.Scalar<long>("SELECT COUNT(*) FROM jobs WHERE json_extract(job_params, '$.work.workId') = $work;", ("$work", Work(job)["workId"]!.GetValue<string>())) == 1, "No second job follows it.");

    // A home of the user's own names whose place again for the photos within its reach, finds the trips again where the
    // homes changed, and then makes again the days of those photos, which also makes the days whose captions read it.
    string NextJob(string jobId) => library.Intent.Scalar<string>(
        "SELECT id FROM jobs WHERE json_extract(job_params, '$.work.workId') = $work AND rowid > (SELECT rowid FROM jobs WHERE id = $id) ORDER BY rowid LIMIT 1;",
        ("$id", jobId),
        ("$work", Work(jobId)["workId"]!.GetValue<string>()))!;
    void Phases()
    {
      for (var round = 0; round < 2; round++)
      {
        library.Scheduler.Tick();
        library.Dispatcher.RunPass();
      }
    }

    library.ChangedDayPhotos = () => new[] { items[4] };
    library.Intent.Run("homes.add", new { kind = "home", location = new { lat = 59.9, lon = 10.75 }, radius = 80 }, new[] { me }, surface: "what_is_this_place");
    job = library.Dispatcher.RunPass().JobIds.Single();
    Require(Seeds(job).SequenceEqual(items[..2]) && Stages(job).SequenceEqual(new[] { "name_places" }) && !Work(job)["wholeLibrary"]!.GetValue<bool>(), "A home of the user's own names whose place for the photos within reach, in a job that counts them.");
    library.Scheduler.Tick();
    library.Dispatcher.RunPass();
    var trips = NextJob(job);
    Require(
        Work(trips)["marker"]!.GetValue<bool>() && !Work(trips)["wholeLibrary"]!.GetValue<bool>() && Stages(trips).SequenceEqual(new[] { "find_trips" }),
        "Then the trips, found again where the homes changed, in a job of no photos of its own.");
    library.Scheduler.Tick();
    library.Dispatcher.RunPass();
    var days = NextJob(trips);
    Require(
        Seeds(days).SequenceEqual(items[..2]) && Stages(days).SequenceEqual(new[] { "summarize_days" }) && !Work(days)["wholeLibrary"]!.GetValue<bool>() && !Work(days)["marker"]!.GetValue<bool>()
          && !Work(days)["changedDays"]!.GetValue<bool>() && !Work(trips)["changedDays"]!.GetValue<bool>(),
        $"Then the days of the photos within reach, whose captions say whose place they were taken at; got {string.Join(", ", Seeds(days))}.");
    Require(library.Intent.Scalar<string>("SELECT name FROM jobs WHERE id = $id;", ("$id", days)) == "Updating 2 photos after your change", "It says how many photos it works on.");
    Finish();

    // When no photo is within reach of the home before or after the change and no day's caption reads it, the work ends
    // with its trips; when much of the library's captions do, the days are made over the whole library.
    var ownHome = library.Intent.Scalar<string>("SELECT home_id FROM home_stays WHERE person_id = $me AND state = 'active';", ("$me", me))!;
    library.ChangedDayPhotos = () => Array.Empty<string>();
    var moved = library.Intent.Run("homes.update", new { location = new { lat = 59.91, lon = 10.75 } }, new[] { ownHome }, surface: "what_is_this_place");
    job = library.Dispatcher.RunPass().JobIds.Single();
    Phases();
    var phases = library.Intent.Rows("SELECT id FROM jobs WHERE json_extract(job_params, '$.work.workId') = $work ORDER BY rowid;", ("$work", Work(job)["workId"]!.GetValue<string>()))
        .Select(jobId => string.Join("+", Stages(jobId))).ToArray();
    Require(phases[^1] == "find_trips" && !phases.Contains("summarize_days"), $"A change no day's caption reads makes no day; got {string.Join(", ", phases)}.");
    Finish();
    Require(library.Intent.Scalar<string>("SELECT state FROM intent_derivation_runs WHERE change_set_id = $id;", ("$id", moved.ChangeSetId)) == "done", "Its run is done once its trips are.");
    library.ChangedDayPhotos = null;
    library.Intent.Run("homes.update", new { location = new { lat = 59.95, lon = 10.75 } }, new[] { ownHome }, surface: "what_is_this_place");
    job = library.Dispatcher.RunPass().JobIds.Single();
    Phases();
    Require(Stages(job).SequenceEqual(new[] { "find_trips" }), $"With no photo within reach, no place is named again and the trips come first; got {string.Join(", ", Stages(job))}.");
    var everyDay = NextJob(job);
    Require(
        Work(everyDay)["marker"]!.GetValue<bool>() && Work(everyDay)["wholeLibrary"]!.GetValue<bool>() && !Work(everyDay)["changedDays"]!.GetValue<bool>() && Stages(everyDay).SequenceEqual(new[] { "summarize_days" }),
        "Much of the library's days are made over the whole library.");
    Finish();

    // A member who never lived there changes no place.
    var ben = library.Intent.Run("people.create", new { name = "Ben" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Dispatcher.RunPass();
    Finish();
    var rejected = library.Intent.Run("homes.rejectMember", targets: new[] { homeId, ben }, surface: "person_page");
    Require(library.Dispatcher.RunPass().JobIds.Count == 0, "A change no photo is taken at runs no job.");
    Require(library.Intent.Scalar<string>("SELECT state FROM intent_derivation_runs WHERE change_set_id = $id;", ("$id", rejected.ChangeSetId)) == "done", "Its run is done at once.");
  }

  /// <summary>
  /// Naming a face is one job over its photo, whose trips and days wait for the people to be learnt: they read who is in
  /// the photo now, with no second job to wait a turn for.
  /// </summary>
  private static void NamingAFaceLearnsThePeopleBeforeTheTripsAndDaysOfItsPhoto()
  {
    using var library = new DerivationLibrary(stories: true, learning: true);
    var item = library.AddLibraryItem(0);
    using (var connection = library.Intent.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          INSERT INTO faces (id, minnex_item_id, detection_source, state, box_x, box_y, box_w, box_h, created_at, updated_at)
          VALUES ('face_drawn', $item, 'manual', 'current', 0.5, 0.5, 0.2, 0.2, '2026-01-01', '2026-01-01');
          """;
      command.Parameters.AddWithValue("$item", item);
      command.ExecuteNonQuery();
    }

    var anna = library.Intent.Run("people.create", new { name = "Anna" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    for (var round = 0; round < 4; round++)
    {
      library.Dispatcher.RunPass();
      library.Scheduler.Tick();
    }

    library.Dispatcher.RunPass();
    var named = library.Intent.Run("faces.assign", new { personId = anna }, new[] { "face_drawn" }, surface: "photo_faces");
    var job = library.Dispatcher.RunPass().JobIds.Single();
    string[] Stages(string jobId) => library.Intent.Rows("SELECT stage_id FROM job_subtasks WHERE job_id = $id ORDER BY stage_id;", ("$id", jobId)).ToArray();
    Require(Stages(job).SequenceEqual(new[] { "find_trips", "learn_people", "summarize_days" }), $"The people, trips and days are one job; got {string.Join(", ", Stages(job))}.");
    Require(
        library.Intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id;", ("$id", job)).SequenceEqual(new[] { item }),
        "Of the photo whose face was named.");
    Require(
        library.Intent.Rows("SELECT json_extract(value, '$.fromStageId') || '>' || json_extract(value, '$.toStageId') FROM jobs, json_each(jobs.resolved_dag, '$.edges') WHERE jobs.id = $id ORDER BY 1;", ("$id", job))
            .SequenceEqual(new[] { "learn_people>find_trips", "learn_people>summarize_days" }),
        "The trips and days wait for the people.");

    library.Scheduler.Tick();
    var learnt = library.Derived(item, LearnPeople)!.Sequence;
    Require(library.Derived(item, FindTrips)!.Sequence > learnt && library.Derived(item, SummarizeDays)!.Sequence > learnt, "The trips and days are made after the people are learnt.");
    var pass = library.Dispatcher.RunPass();
    Require(pass.FinishedJobs == 1 && pass.JobIds.Count == 0, $"The change is done with its one job, and no other follows it; got {pass}.");
    Require(library.Intent.Scalar<string>("SELECT state FROM intent_derivation_runs WHERE change_set_id = $id;", ("$id", named.ChangeSetId)) == "done", "Its run is done.");
  }

  /// <summary>
  /// A copy of a photo shown instead finds, reads and matches its faces again, learns the people from the faces it has
  /// now, and only then makes its trips, days and best photo, all in one job.
  /// </summary>
  private static void ANewShownCopyMatchesItsFacesBeforeLearningThePeopleTheTripsAndDaysRead()
  {
    using var library = new DerivationLibrary(stories: true, learning: true, faces: true, places: true);
    var item = library.Intent.AddItem("IMG_0001.JPG", "IMG_0001.HEIC");
    library.Intent.Run("showFileCopy", new { fileCopyId = library.Intent.Targets.CopyOf(item, 1) }, new[] { item });
    var job = library.Dispatcher.RunPass().JobIds.Single();
    var stages = library.Intent.Rows("SELECT stage_id FROM job_subtasks WHERE job_id = $id ORDER BY stage_id;", ("$id", job));
    Require(
        new[] { "choose_visual_copy", "detect_faces", "read_faces", "match_faces", "learn_people", "find_trips", "summarize_days", "score_items" }.All(stages.Contains),
        $"Choosing the visual copy, faces, people, trips, days and best photo are one job; got {string.Join(", ", stages)}.");
    var excluded = new[] { "fuse_metadata", "detect_stacks", "find_stack_levels", "place_in_time", "name_places", "weather_from_cache", "fetch_weather", "link_workouts" };
    Require(excluded.All(stage => !stages.Contains(stage)), $"Showing another file runs no merge, stack, time, place, weather or workout stage; got {string.Join(", ", stages)}.");

    library.Scheduler.Tick();
    long Ran(StageId stage) => library.Derived(item, stage)?.Sequence ?? throw new InvalidOperationException($"{stage.Value} did not run.");
    Require(Ran(ChooseVisualCopy) < Ran(DetectFaces), "Choosing the visual copy runs before faces are found.");
    Require(Ran(DetectFaces) < Ran(MatchFaces), "The faces are found before they are matched.");
    Require(Ran(MatchFaces) < Ran(LearnPeople), "The faces are matched before the people are learnt from them.");
    foreach (var reader in new[] { FindTrips, SummarizeDays, ScoreItems })
    {
      Require(Ran(LearnPeople) < Ran(reader), $"{reader.Value} reads the people learnt from the new faces.");
    }
  }

  private static void ShowingAnotherFileMergesNothingAndRunsNoTimeOrPlaceWork()
  {
    using var library = new DerivationLibrary();
    var item = library.Intent.AddItem("IMG_0001.JPG", "IMG_0001.HEIC");
    var second = library.Intent.Targets.CopyOf(item, 1);

    var shown = library.Intent.Run("showFileCopy", new { fileCopyId = second }, new[] { item });
    var expected = new[]
    {
      "visual_copy", "pixel_products", "trips", "pick_scores", "chapters", "leaves:day", "special_days",
      "leaves:file", "leaves:detail", "leaves:tidy",
    };
    Require(
        shown.Derivations.SequenceEqual(expected, StringComparer.Ordinal),
        $"showFileCopy queues only visual_copy, pixel products, people photo readers and file leaves; got {string.Join(", ", shown.Derivations)}.");

    var aside = library.Intent.Run("setFileCopyAside", new { aside = true }, new[] { second });
    Require(
        aside.Derivations.Take(2).SequenceEqual(new[] { "canonical_copy", "merged_values" }, StringComparer.Ordinal),
        $"setFileCopyAside still queues canonical_copy and merged_values first; got {string.Join(", ", aside.Derivations)}.");
  }

  private static void AWriteWithoutStagesPublishesItsDimensionsAtOnce()
  {
    using var library = new DerivationLibrary();
    var item = library.Intent.AddItem();
    var written = library.Intent.Service.Execute(IntentTestLibrary.Request("leaveOut", new { }, new[] { item }) with { TraceId = "trace_leave_out" });

    var pass = library.Dispatcher.RunPass();
    Require(pass.ChangeSets == 1 && pass.JobIds.Count == 0, "Leaving out runs no stage.");
    Require(library.Intent.Scalar<string>("SELECT state FROM intent_derivation_runs WHERE change_set_id = $id;", ("$id", written.ChangeSetId)) == "done", "It is done at once.");
    var change = library.Sink.Changes.Single();
    Require(change.Dimensions!.SequenceEqual(new[] { "export" }) && change.Applied!.Derivations.Single().State == "published", "intent.applied carries the export dimension.");
    Require(change.Applied!.Command == "leaveOut" && change.Applied.TraceId == "trace_leave_out" && change.Applied.PersonIds!.Count == 0, "intent.applied names the command, the people it touched and the write's trace id.");
  }

  private static void AnUnavailableStageIsReportedAndDoesNotStopTheFeed()
  {
    using var library = new DerivationLibrary(fuseAvailable: false);
    var item = library.Intent.AddItem();
    var failed = library.Intent.Run("setCaptureTime", new { at = "2024-05-17T10:00:00" }, new[] { item });
    var pass = library.Dispatcher.RunPass();
    var statuses = IntentDerivationEndpoints.Read(library.Intent.Path, failed.ChangeSetId!)!["derivations"]!.AsArray();
    var effective = statuses.Single(node => node!["derivation"]!.GetValue<string>() == "effective_time")!;
    Require(pass.JobIds.Count == 1 && effective["state"]!.GetValue<string>() == "skipped" && effective["reason"]!.GetValue<string>() == "Fusion is not available here.", "An unavailable stage is skipped with its reason and the rest still runs.");

    library.Intent.Run("leaveOut", targets: new[] { library.Intent.AddItem() });
    Require(library.Dispatcher.RunPass().ChangeSets == 1, "The feed moves on.");
  }

  private static void TheDispatcherContinuesWhereItStoppedAfterARestart()
  {
    using var library = new DerivationLibrary();
    var item = library.Intent.AddItem();
    library.Intent.Run("setCaptureTime", new { at = "2024-05-17T10:00:00" }, new[] { item });
    var first = library.Dispatcher.RunPass();

    var restarted = library.NewDispatcher();
    var again = restarted.RunPass();
    Require(first.JobIds.Count == 1 && again.ChangeSets == 0 && again.FinishedJobs == 0, "A restarted dispatcher does not queue a change set again.");
    library.Scheduler.Tick();
    Require(restarted.RunPass().FinishedJobs == 1, "A restarted dispatcher finishes the job it found open.");
    library.Intent.Run("setCaptureTime", new { at = "2024-05-18T10:00:00" }, new[] { item });
    Require(restarted.RunPass().JobIds.Count == 1, "A restarted dispatcher takes new change sets.");
  }

  /// <summary>
  /// A face answer queues the trips of the photo the face is in, in the change set's own job. Hiding a person runs only
  /// the days of their dates, which name them; pages leave them out when they are read. Their other days are left alone.
  /// photo of its own: the days and trips of the photos the person is in are asked for once the change set's job (over
  /// the library, for the veil) ended, and only for those photos, never for every photo of the library.
  /// </summary>
  private static void NamingAFaceFindsTheTripsOfItsPhotoAndHidingAPersonThoseOfTheirPhotosOnly()
  {
    Require(IntentDerivationPlan.Default.For(IntentWriteKind.FaceIntent).Contains("trips"), "A face answer queues the trips of its photo.");
    Require(IntentDerivationPlan.Default.For(IntentWriteKind.Place).Contains("inferred_place"), "A place the user gives places the photos around it again.");
    Require(!IntentDerivationPlan.Default.For(IntentWriteKind.PersonHidden).Contains("trips")
            && !IntentDerivationPlan.Default.For(IntentWriteKind.PersonHidden).Contains(EngineDerivationRequests.PeopleStories)
            && IntentDerivationPlan.Default.For(IntentWriteKind.PersonHidden).Contains(EngineDerivationRequests.HiddenPersonDays)
            && IntentDerivationPlan.Default.For(IntentWriteKind.PersonMerge).Contains(EngineDerivationRequests.PeopleStories),
        "Merging people asks for the days and trips of their photos, not of the library; hiding one only for the days of their dates.");

    var clock = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
    var requests = new EngineDerivationRequests();
    using var library = new DerivationLibrary(stories: true);
    var dispatcher = library.NewDispatcher(requests, () => clock);
    var items = Enumerable.Range(0, 3).Select(index => library.AddLibraryItem(index)).ToArray();
    var anna = library.Intent.Run("people.create", new { name = "Anna" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    using (var connection = library.Intent.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($item, $person, 1);";
      command.Parameters.AddWithValue("$item", items[1]);
      command.Parameters.AddWithValue("$person", anna);
      command.ExecuteNonQuery();
    }

    // Anna's record asks for her photo's days and trips; that runs to its end first.
    for (var round = 0; round < 4; round++)
    {
      dispatcher.RunPass();
      library.Scheduler.Tick();
      clock = clock.AddSeconds(1);
    }

    dispatcher.RunPass();
    Require(!requests.AnyPending, "Nothing is left asked for before the person is hidden.");
    using (var connection = library.Intent.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          UPDATE persons SET born = '1990-05-05' WHERE id = $person;
          INSERT INTO item_days (minnex_item_id, date, rough, located, video) VALUES ($birthday, '2024-05-05', 0, 0, 0), ($other, '2024-05-06', 0, 0, 0);
          """;
      command.Parameters.AddWithValue("$person", anna);
      command.Parameters.AddWithValue("$birthday", items[0]);
      command.Parameters.AddWithValue("$other", items[1]);
      command.ExecuteNonQuery();
    }

    var hidden = library.Intent.Run("setPersonHidden", new { hidden = true }, new[] { anna }, surface: "person_page");
    var pass = dispatcher.RunPass();
    Require(pass.JobIds.Count == 0, $"Hiding a person runs no job over the library: pages leave them out when they are read; got {pass}.");
    var filter = library.Sink.Changes.Last(change => change.Applied is not null);
    Require(filter.MinnexItemIds.SequenceEqual(new[] { items[1] }) && !filter.WholeLibrary && filter.Dimensions!.SequenceEqual(new[] { "person", "age", "home" }), "The People filter follows for the person's photos, at once.");
    var statuses = IntentDerivationEndpoints.Read(library.Intent.Path, hidden.ChangeSetId!)!["derivations"]!.AsArray();
    Require(statuses.Single(node => node!["derivation"]!.GetValue<string>() == EngineDerivationRequests.HiddenPersonDays)!["state"]!.GetValue<string>() == "queued", "The days of the person's dates are reported queued.");
    Require(requests.AnyPending, "With no job to wait for, the days of the person's dates are asked for at once.");
    clock = clock.AddSeconds(1);
    var followUp = dispatcher.RunPass();
    Require(followUp.JobIds.Count == 1, $"The request becomes one job; got {followUp}.");
    var jobId = followUp.JobIds[0];
    Require(
        library.Intent.Rows("SELECT stage_id FROM job_subtasks WHERE job_id = $id ORDER BY stage_id;", ("$id", jobId)).SequenceEqual(new[] { "summarize_days" }),
        "The job makes the days again, not the trips.");
    Require(
        library.Intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id;", ("$id", jobId)).SequenceEqual(new[] { items[0] }),
        "It is seeded with the photos of the days of the person's dates, not with the photos they are in.");
    Require(library.Intent.Scalar<string>("SELECT name FROM jobs WHERE id = $id;", ("$id", jobId)) == "Hiding selected people from days for 1 photo", "The job says what it does.");

    var before = library.Sink.Changes.Count;
    library.Scheduler.Tick();
    dispatcher.RunPass();
    var ended = library.Sink.Changes.Skip(before).ToArray();
    Require(
        ended.Length == 1 && ended[0].ChangedOnly && ended[0].Cause == LibraryChangeCause.Sweep && ended[0].MinnexItemIds.SequenceEqual(new[] { items[0] }),
        "When the job ended its photos are refreshed, and only those whose values changed are announced: its stages announced their own changes.");
    var writes = library.Sink.Changes.Take(before).Where(change => change.Applied is not null).ToArray();
    Require(writes.Length > 0 && writes.All(change => !change.ChangedOnly), "A write is announced with every photo it names when it is taken.");
    Require(
        library.Sink.Changes.Take(before).Where(change => change.Applied is null).All(change => change.ChangedOnly),
        "The refresh after the write's own job announces only what changed.");
  }

  /// <summary>
  /// A change about a pet names no photo of its own: hiding or showing it, renaming it, giving it another species or
  /// making it a person refreshes the Pets filter for the photos put with it, as hiding a person refreshes the People
  /// filter for theirs, at once and never by waiting for the next start.
  /// </summary>
  private static void AChangeAboutAPetRefreshesThePhotosPutWithIt()
  {
    using var library = new DerivationLibrary();
    var rex = library.Intent.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var photos = new[] { library.Intent.AddItem(), library.Intent.AddItem() }.Order(StringComparer.Ordinal).ToArray();
    library.Intent.Run("pets.addPhotos", new { petId = rex }, photos, surface: "person_page");
    library.Dispatcher.RunPass();
    var changes = new (string Command, object? Payload)[]
    {
      ("setPersonHidden", new { hidden = true }), ("setPersonHidden", new { hidden = false }), ("people.update", new { name = "Rexy" }),
      ("people.update", new { species = "cat" }), ("people.update", new { favourite = true }), ("pets.makePerson", null),
    };
    foreach (var (command, payload) in changes)
    {
      var before = library.Sink.Changes.Count;
      library.Intent.Run(command, payload, new[] { rex }, surface: "person_page");
      library.Dispatcher.RunPass();
      var change = library.Sink.Changes.Skip(before).Last(change => change.Applied is not null);
      var refreshed = change.WholeLibrary || change.MinnexItemIds.Order(StringComparer.Ordinal).SequenceEqual(photos);
      Require(refreshed && change.Dimensions?.Contains("pet") == true, $"{command} refreshes the Pets filter for the pet's photos; got {string.Join(",", change.MinnexItemIds)} [{string.Join(",", change.Dimensions ?? Array.Empty<string>())}] whole: {change.WholeLibrary}.");
    }
  }

  /// <summary>
  /// Merging two records of one person, or changing one, never works over every photo of the library: the people are
  /// learnt again, and the best photos, days and trips follow for the photos they are in and the days that tell their
  /// dates in any year. A birth or death date moves the days, so it is told over every day.
  /// </summary>
  private static void MergingOrChangingPeopleWorksOnTheirPhotosAndDatesOnly()
  {
    foreach (var kind in new[] { IntentWriteKind.PersonMerge, IntentWriteKind.PeopleRecords })
    {
      var plan = IntentDerivationPlan.Default.For(kind);
      Require(
          plan.Contains(EngineDerivationRequests.PeopleStories) && !plan.Any(derivation => derivation is "pick_scores" or "chapters" or "special_days" or "trips" or "leaves:day"),
          $"A change of the kind {kind} asks for what its people's photos tell, not every photo's; got {string.Join(", ", plan)}.");
    }

    Require(IntentDerivationPlan.Default.For(IntentWriteKind.LifeDates).Contains("special_days"), "A birth or death date tells its days again over every day.");

    var clock = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
    var requests = new EngineDerivationRequests();
    using var library = new DerivationLibrary(stories: true);
    var dispatcher = library.NewDispatcher(requests, () => clock);
    var items = Enumerable.Range(0, 4).Select(index => library.AddLibraryItem(index)).ToArray();
    var anna = library.Intent.Run("people.create", new { name = "Anna" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var bea = library.Intent.Run("people.create", new { name = "Bea" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Intent.Run("people.update", new { born = "1990-03-05" }, new[] { bea }, surface: "person_page");
    using (var connection = library.Intent.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          INSERT INTO item_days (minnex_item_id, date, rough, located, video) VALUES ($a, '2019-03-05', 0, 0, 0), ($b, '2020-06-01', 0, 0, 0), ($c, '2021-03-05', 0, 0, 0), ($d, '2021-07-07', 0, 0, 0);
          INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($b, $anna, 1);
          """;
      command.Parameters.AddWithValue("$a", items[0]);
      command.Parameters.AddWithValue("$b", items[1]);
      command.Parameters.AddWithValue("$c", items[2]);
      command.Parameters.AddWithValue("$d", items[3]);
      command.Parameters.AddWithValue("$anna", anna);
      command.ExecuteNonQuery();
    }

    // What the people's records asked for runs to its end first.
    for (var round = 0; round < 6; round++)
    {
      dispatcher.RunPass();
      library.Scheduler.Tick();
      clock = clock.AddSeconds(1);
    }

    Require(!requests.AnyPending, "Nothing is left asked for before the merge.");
    var jobsBefore = library.Intent.Scalar<long>("SELECT COUNT(*) FROM jobs;");
    library.Intent.Run("people.merge", new { intoPersonId = anna }, new[] { bea }, surface: "person_page");
    var pass = dispatcher.RunPass();
    Require(
        library.Intent.Scalar<long>("SELECT COUNT(*) FROM job_subtasks WHERE stage_id = 'summarize_days' AND job_id IN (SELECT id FROM jobs WHERE rowid > $before);", ("$before", jobsBefore)) == 0,
        $"The merge makes no days over the library; got {pass}.");
    Require(requests.AnyPending, "The best photos, days and trips of the merged people's photos and dates are asked for.");
    clock = clock.AddSeconds(1);
    var followUp = dispatcher.RunPass();
    Require(followUp.JobIds.Count == 1, $"The request becomes one job; got {followUp}.");
    Require(
        library.Intent.Rows("SELECT stage_id FROM job_subtasks WHERE job_id = $id ORDER BY stage_id;", ("$id", followUp.JobIds[0])).SequenceEqual(new[] { "find_trips", "summarize_days" }),
        "The job makes the days and trips again.");
    Require(
        library.Intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id ORDER BY minnex_item_id;", ("$id", followUp.JobIds[0])).SequenceEqual(new[] { items[0], items[1], items[2] }),
        "It is seeded with the photo Anna is in and the photos of Bea's birthday in every year, never the library.");
  }

  /// <summary>
  /// A change about the library (a calendar setting) makes the days again in one pass over every item: its job is
  /// seeded with one minnex item, not with every item of the library, which would run the pass once for each few
  /// thousand items.
  /// </summary>
  private static void AChangeAboutTheLibraryMakesTheDaysOnceNotForEachFewThousandItems()
  {
    using var library = new DerivationLibrary(stories: true);
    var dispatcher = library.NewDispatcher(new EngineDerivationRequests());
    var items = Enumerable.Range(0, 5).Select(index => library.AddLibraryItem(index)).ToArray();
    library.Intent.Run("settings.set", new { key = IntentSettings.SchoolHolidays, value = false }, surface: "settings");
    var pass = dispatcher.RunPass();
    Require(pass.JobIds.Count == 1, $"The change makes one job; got {pass}.");
    var jobId = pass.JobIds[0];
    Require(library.Intent.Rows("SELECT stage_id FROM job_subtasks WHERE job_id = $id;", ("$id", jobId)).SequenceEqual(new[] { "summarize_days" }), "It makes the days again.");
    Require(
        library.Intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id;", ("$id", jobId)).SequenceEqual(new[] { items[0] }),
        "It is seeded with one item, since the pass over the library reads every item.");
    Require(library.Intent.Scalar<long>("SELECT json_extract(job_params, '$.derivations.wholeLibrary') FROM jobs WHERE id = $id;", ("$id", jobId)) == 1, "The job says it covers the library.");
  }

  /// <summary>
  /// The engine asks for a derivation in many small batches. They gather for a moment into one job, and while that
  /// job has not started the next batches gather into the job after it, so an import makes few jobs, not dozens.
  /// </summary>
  private static void TheEnginesRequestsGatherIntoOneJobWhileTheLastHasNotStarted()
  {
    var clock = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
    var requests = new EngineDerivationRequests();
    using var library = new DerivationLibrary(stories: true);
    var dispatcher = library.NewDispatcher(requests, () => clock);
    var items = Enumerable.Range(0, 4).Select(index => library.AddLibraryItem(index)).ToArray();

    requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { items[0] }, MergedPhotos);
    Require(dispatcher.RunPass().JobIds.Count == 0, "A request gathers before it becomes a job.");
    clock = clock.AddMilliseconds(100);
    requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { items[1] }, MergedPhotos);
    Require(dispatcher.RunPass().JobIds.Count == 0, "It is still gathering.");
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    var first = dispatcher.RunPass();
    Require(first.JobIds.Count == 1, $"The gathered requests become one job; got {first}.");
    Require(
        library.Intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id ORDER BY minnex_item_id;", ("$id", first.JobIds[0])).SequenceEqual(new[] { items[0], items[1] }),
        "The job holds both batches.");

    requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { items[2] }, MergedPhotos);
    clock = clock.AddSeconds(1);
    requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { items[3] }, MergedPhotos);
    Require(dispatcher.RunPass().JobIds.Count == 0, "Later requests gather.");
    clock = clock.AddSeconds(1);
    Require(dispatcher.RunPass().JobIds.Count == 0, "While the last job has not started, later requests wait for the next job.");
    library.Scheduler.Tick();
    var next = dispatcher.RunPass();
    Require(next.JobIds.Count == 1, $"Once the last job ran, the waiting requests become one job; got {next}.");
    Require(
        library.Intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id ORDER BY minnex_item_id;", ("$id", next.JobIds[0])).SequenceEqual(new[] { items[2], items[3] }),
        "The next job holds every batch that waited.");
    Require(library.Intent.Scalar<string>("SELECT name FROM jobs WHERE id = $id;", ("$id", next.JobIds[0])) == "Updating days and trips for 2 photos", "The job says what it does.");
  }

  /// <summary>
  /// The engine path from a committed write to the item's derived value: the dispatcher woken by
  /// the commit, job creation with an interactive write turn, the scheduler woken, lanes claiming
  /// and running the stage, and the writer committing it. Measured through the running scheduler.
  /// </summary>
  private static void TheWrittenItemsDerivedValueIsReadableWithinHalfASecond()
  {
    using var library = new DerivationLibrary(runningScheduler: true);
    library.Dispatcher.Start();
    var samples = new List<double>();
    for (var index = 0; index < 40; index++)
    {
      var item = library.Intent.AddItem();
      var at = new DateTime(2024, 5, 1, 8, 0, 0).AddMinutes(index).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
      var clock = Stopwatch.StartNew();
      library.Intent.Run("setCaptureTime", new { at }, new[] { item });
      while (library.Derived(item, FuseMetadata)?.Value != at)
      {
        Require(clock.Elapsed < TimeSpan.FromSeconds(10), "The derived value never became readable.");
        Thread.Sleep(2);
      }

      samples.Add(clock.Elapsed.TotalMilliseconds);
    }

    samples.Sort();
    var p50 = samples[samples.Count / 2];
    var p95 = samples[(int)Math.Ceiling(samples.Count * 0.95) - 1];
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Intent derivations: write to derived value readable, n={samples.Count}, p50 {p50:F1} ms, p95 {p95:F1} ms, max {samples[^1]:F1} ms."));
    Require(p95 < 500, $"The written item's derived value should be readable within 500 ms at p95; got {p95:F1} ms.");
  }

  /// <summary>
  /// Opt-in: the time from a setCaptureTime or setPlace write to the item's derived value, while an
  /// import-sized job keeps every CPU permit and the writer busy (lanes that compute for a while per
  /// item and write one row each) and after it. The derivation job runs at high priority.
  /// </summary>
  public static void RunLatencyBenchmark()
  {
    var loadItems = int.Parse(Environment.GetEnvironmentVariable("MINNEX_DERIVATION_LOAD_ITEMS") ?? "20000", CultureInfo.InvariantCulture);
    using var library = new DerivationLibrary(runningScheduler: true, laneBudget: PipelineLaneBudget.DefaultPermits, load: true);
    library.Dispatcher.Start();
    var targets = Enumerable.Range(0, 200).Select(_ => library.Intent.AddItem()).ToArray();
    library.StartLoad(loadItems);
    var during = Measure(library, targets, () => library.LoadRunning, first: 0, maxWrites: 400);
    Require(!library.LoadRunning || during.Count > 0, "Writes were measured while the load ran.");
    library.WaitForLoad();
    var after = Measure(library, targets, () => true, first: 1_000, maxWrites: 100);
    Report("during load", during);
    Report("after load", after);
    Require(Percentile(during.Select(sample => sample.Ms).ToList(), 0.95) < 500 && Percentile(after.Select(sample => sample.Ms).ToList(), 0.95) < 500, "The derived value should be readable within 500 ms at p95, during and after the load.");
  }

  /// <summary>Writes values no earlier write gave, so each sample waits for its own derivation.</summary>
  private static List<(string Command, double Ms)> Measure(DerivationLibrary library, IReadOnlyList<string> targets, Func<bool> keepGoing, int first, int maxWrites)
  {
    var samples = new List<(string, double)>();
    for (var index = first; index < first + maxWrites && keepGoing(); index++)
    {
      var item = targets[index % targets.Count];
      var clock = Stopwatch.StartNew();
      Func<bool> done;
      string command;
      if (index % 2 == 0)
      {
        var at = new DateTime(2024, 5, 1, 8, 0, 0).AddMinutes(index).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        command = "setCaptureTime";
        library.Intent.Run(command, new { at }, new[] { item });
        done = () => library.Derived(item, FuseMetadata)?.Value == at;
      }
      else
      {
        var lat = 50 + index / 1000.0;
        var expected = string.Create(CultureInfo.InvariantCulture, $"{lat:F5},{10.5:F5}");
        command = "setPlace";
        library.Intent.Run(command, new { location = new { lat, lon = 10.5 } }, new[] { item });
        done = () => library.Derived(item, EffectiveLocation)?.Value == expected;
      }

      while (!done())
      {
        Require(clock.Elapsed < TimeSpan.FromSeconds(30), "The derived value never became readable.");
        Thread.Sleep(1);
      }

      samples.Add((command, clock.Elapsed.TotalMilliseconds));
      Thread.Sleep(50);
    }

    return samples;
  }

  private static void Report(string phase, List<(string Command, double Ms)> samples)
  {
    foreach (var command in new[] { "setCaptureTime", "setPlace" })
    {
      var ms = samples.Where(sample => sample.Command == command).Select(sample => sample.Ms).ToList();
      Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
          $"Intent derivations {phase}, {command}: n={ms.Count}, p50 {Percentile(ms, 0.5):F1} ms, p95 {Percentile(ms, 0.95):F1} ms, max {(ms.Count == 0 ? 0 : ms.Max()):F1} ms."));
    }
  }

  private static double Percentile(List<double> values, double quantile)
  {
    if (values.Count == 0)
    {
      return 0;
    }

    values.Sort();
    return values[Math.Max(0, (int)Math.Ceiling(values.Count * quantile) - 1)];
  }

  private static void Require(bool condition, string message) => IntentTestSupport.Require(condition, message);

  internal sealed record DerivedValue(string Value, long Sequence);

  /// <summary>An intent test library with a scheduler, a dispatcher and the two stand-in stages.</summary>
  private sealed class DerivationLibrary : IDisposable
  {
    private readonly InMemoryStageRegistry registry;
    private readonly Availability availability;

    /// <param name="learning">Registers a stand-in for the learning sweep over the library, so a change about people runs in phases.</param>
    /// <param name="places">Registers a stand-in for naming places, so a change of place records names the places of its photos.</param>
    /// <param name="faces">
    /// Registers stand-ins for finding, reading and matching faces and for the best photos, and lets learning read the
    /// matched faces, so a new shown copy runs the faces before the people.
    /// </param>
    public DerivationLibrary(bool runningScheduler = false, bool fuseAvailable = true, int laneBudget = 8, bool load = false, bool stories = false, bool learning = false, bool places = false, bool faces = false)
    {
      Intent = new IntentTestLibrary();
      using (var connection = Intent.Open())
      using (var command = connection.CreateCommand())
      {
        command.CommandText = "CREATE TABLE derived_values (minnex_item_id TEXT NOT NULL, stage_id TEXT NOT NULL, value TEXT, seq INTEGER NOT NULL, PRIMARY KEY (minnex_item_id, stage_id));";
        command.ExecuteNonQuery();
      }

      // The core import stages and the stand-ins, so the dispatcher is tested against stages whose output
      // the test reads, whatever other stages production registers.
      var standIns = new[]
      {
        Contract(FuseMetadata, PipelineReferenceStages.MinnexItemValuesField, EffectiveTime, PipelineExecutionClass.StreamingItemWorker),
        Contract(ChooseVisualCopy, PipelineReferenceStages.MinnexItemIdField, CopyStageContracts.VisualCopyField, PipelineExecutionClass.StreamingItemWorker),
        Contract(PlaceInTime, EffectiveTime, new FieldName("inferred_location"), PipelineExecutionClass.ConvergenceSweep),
        Contract(FetchWeather, new FieldName("inferred_location"), new FieldName("weather_reading"), PipelineExecutionClass.ProviderBound),
        Contract(LoadStage, PipelineReferenceStages.MinnexItemIdField, new FieldName("import_load_done"), PipelineExecutionClass.StreamingItemWorker),
      };
      // The day, trip and veil stages, for the derivations that follow people and the engine's own requests.
      var storyStandIns = stories
          ? new[]
          {
            Contract(SummarizeDays, PipelineReferenceStages.MinnexItemIdField, new FieldName("day_summary"), PipelineExecutionClass.StreamingItemWorker),
            Contract(FindTrips, PipelineReferenceStages.MinnexItemIdField, new FieldName("trip_id"), PipelineExecutionClass.StreamingItemWorker),
            Contract(AssessSensitivity, PipelineReferenceStages.MinnexItemIdField, new FieldName("sensitivity"), PipelineExecutionClass.StreamingItemWorker),
          }
          : Array.Empty<StageContract>();
      var learningStandIns = learning
          ? new[] { Contract(LearnPeople, faces ? FaceNeighbors : PipelineReferenceStages.MinnexItemIdField, new FieldName("people_learnt"), PipelineExecutionClass.StreamingItemWorker) }
          : Array.Empty<StageContract>();
      var faceStandIns = faces
          ? new[]
          {
            Contract(DetectFaces, PipelineReferenceStages.MinnexItemIdField, FaceEmbedding, PipelineExecutionClass.StreamingItemWorker),
            Contract(ReadFaces, FaceEmbedding, new FieldName("face_attributes"), PipelineExecutionClass.StreamingItemWorker),
            Contract(MatchFaces, FaceEmbedding, FaceNeighbors, PipelineExecutionClass.ConvergenceSweep),
            Contract(ScoreItems, PipelineReferenceStages.MinnexItemIdField, new FieldName("pick_score"), PipelineExecutionClass.StreamingItemWorker),
          }
          : Array.Empty<StageContract>();
      var placeStandIns = places
          ? new[] { Contract(NamePlaces, PipelineReferenceStages.MinnexItemIdField, new FieldName("place_id"), PipelineExecutionClass.StreamingItemWorker) }
          : Array.Empty<StageContract>();
      var core = new[]
      {
        PipelineReferenceStages.CreateDiscoveryContract(),
        PipelineReferenceStages.CreateMetadataExtractionContract(),
        PipelineReferenceStages.CreateResolveMetadataContract(),
        PipelineReferenceStages.CreateFingerprintContract(),
        CopyStageContracts.CreateJoinExactCopiesContract(),
        PipelineReferenceStages.CreateGenerateThumbnailsContract(),
      };
      registry = new InMemoryStageRegistry(core.Concat(standIns).Concat(storyStandIns).Concat(learningStandIns).Concat(placeStandIns).Concat(faceStandIns), new[] { PipelineReferenceStages.MinnexItemIdField });
      availability = new Availability { FuseAvailable = fuseAvailable };
      Scheduler = new PipelineSchedulerService(
          Intent.Path,
          new PipelineSchedulerOptions(8, TickInterval: TimeSpan.FromMilliseconds(250), LaneBudget: laneBudget),
          executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[]
          {
            new FuseStage(Intent.Path),
            new RecordingStage(ChooseVisualCopy, CopyStageContracts.VisualCopyField),
            new PlaceStage(Intent.Path),
            new RecordingStage(FetchWeather),
            new LoadingStage(),
            new RecordingStage(SummarizeDays),
            new RecordingStage(FindTrips),
            new RecordingStage(AssessSensitivity),
            new RecordingStage(LearnPeople),
            new RecordingStage(NamePlaces),
            new RecordingStage(DetectFaces, FaceEmbedding),
            new RecordingStage(ReadFaces, new FieldName("face_attributes")),
            new RecordingStage(MatchFaces, FaceNeighbors),
            new RecordingStage(ScoreItems),
          }));
      if (runningScheduler)
      {
        Scheduler.Start();
      }

      Dispatcher = NewDispatcher();
    }

    public IntentTestLibrary Intent { get; }

    public PipelineSchedulerService Scheduler { get; }

    private string? loadJobId;

    public bool LoadRunning => loadJobId is not null
        && !PipelineJobStateValues.IsTerminal(Intent.Scalar<string>("SELECT state FROM jobs WHERE id = $id;", ("$id", loadJobId)) ?? "failed");

    /// <summary>An import-sized job over minnex items whose stage computes about 20 ms per item and writes a row each, on every lane the profile gives.</summary>
    public void StartLoad(int items)
    {
      var created = new PipelineJobCreationService(Intent.Path, registry).Create(new PipelineJobCreationRequest(
          PipelineJobType.Import,
          "Import load",
          new[] { LoadStage },
          Profile: "max",
          SeedItems: Enumerable.Range(0, items).Select(index => new PipelineSeedItem(MinnexItemId: $"minnex_item_load_{index}")).ToArray()));
      loadJobId = created.JobId;
      Scheduler.Wake();
      var clock = Stopwatch.StartNew();
      while (Intent.Scalar<long>("SELECT COUNT(*) FROM derived_values WHERE stage_id = 'import_load';") < 200)
      {
        Require(clock.Elapsed < TimeSpan.FromSeconds(30), "The load job did not start.");
        Thread.Sleep(20);
      }
    }

    public void WaitForLoad()
    {
      var clock = Stopwatch.StartNew();
      while (LoadRunning)
      {
        Require(clock.Elapsed < TimeSpan.FromMinutes(20), "The load job did not end.");
        Thread.Sleep(200);
      }
    }

    public RecordingSink Sink { get; } = new();

    /// <summary>Whether fusion is available here, as a model or tool that is installed later makes a stage available.</summary>
    public bool FuseAvailable
    {
      set => availability.FuseAvailable = value;
    }

    public IntentDerivationDispatcher Dispatcher { get; }

    /// <summary>
    /// The photos of the days whose captions read what changed, as the day summaries tell them to the dispatcher; null,
    /// or a test that sets none, for much of the library.
    /// </summary>
    public Func<IReadOnlyList<string>?>? ChangedDayPhotos { get; set; }

    public IntentDerivationDispatcher NewDispatcher(EngineDerivationRequests? engineRequests = null, Func<DateTimeOffset>? utcNow = null)
    {
      var dispatcher = new IntentDerivationDispatcher(
          Intent.Path,
          Intent.Service,
          new PipelineJobCreationService(Intent.Path, registry, stageAvailabilityProvider: availability) { WriteTurn = WriteTurnPriority.Interactive },
          registry,
          Scheduler.Wake,
          Sink,
          availability,
          utcNow,
          engineRequests,
          () => ChangedDayPhotos?.Invoke(),
          isAllPaused: () => Scheduler.IsAllPaused);
      Intent.Service.ChangeSetCommitted += dispatcher.Notify;
      Scheduler.AllPausedChanged += dispatcher.Notify;
      return dispatcher;
    }

    /// <summary>Makes the jobs a test asks for itself, over the library's stages.</summary>
    public PipelineJobCreationService Jobs => new(Intent.Path, registry, stageAvailabilityProvider: availability);

    /// <summary>Makes jobs as <see cref="Jobs"/> does, asking <paramref name="itemIds"/> for the id of each seed row as it is written.</summary>
    public PipelineJobCreationService JobsWithItemIds(Func<string, string, int, string> itemIds) => new(Intent.Path, registry, itemIdFactory: itemIds, stageAvailabilityProvider: availability);

    /// <summary>Many minnex item rows in one write, for reads over a library of many photos.</summary>
    public IReadOnlyList<string> AddLibraryItems(int count)
    {
      var ids = Enumerable.Range(0, count).Select(index => string.Create(CultureInfo.InvariantCulture, $"minnex_item_many_{index:D7}")).ToArray();
      using var connection = Intent.Open();
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = """
          INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at)
          VALUES ($id, 'file_copy_' || $id, $id, '2026-09-29T10:00:00.000Z', '2026-09-29T10:00:00.000Z');
          """;
      var id = command.Parameters.Add("$id", SqliteType.Text);
      foreach (var item in ids)
      {
        id.Value = item;
        command.ExecuteNonQuery();
      }

      transaction.Commit();
      return ids;
    }

    /// <summary>A minnex item row, for derivations over the whole library.</summary>
    public string AddLibraryItem(int index)
    {
      var id = string.Create(CultureInfo.InvariantCulture, $"minnex_item_library_{index:D3}");
      using var connection = Intent.Open();
      using var command = connection.CreateCommand();
      command.CommandText = """
          INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at)
          VALUES ($id, $copy, $id, '2026-09-29T10:00:00.000Z', '2026-09-29T10:00:00.000Z');
          """;
      command.Parameters.AddWithValue("$id", id);
      command.Parameters.AddWithValue("$copy", "file_copy_" + id);
      command.ExecuteNonQuery();
      return id;
    }

    public DerivedValue? Derived(string minnexItemId, StageId stageId)
    {
      using var connection = PipelineSqlite.OpenRead(Intent.Path);
      return ReadDerived(connection, minnexItemId, stageId);
    }

    public void Dispose()
    {
      Dispatcher.StopAsync().GetAwaiter().GetResult();
      Scheduler.StopAsync().GetAwaiter().GetResult();
      Intent.Dispose();
    }

    private static StageContract Contract(StageId stageId, FieldName requires, FieldName produces, PipelineExecutionClass executionClass) => new(
        stageId,
        new[] { requires },
        new[] { produces },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        executionClass,
        executionClass == PipelineExecutionClass.ConvergenceSweep ? ScopePolicy.SelectedPlusNeighbors : null,
        stageId.Value,
        $"Stand-in for {stageId.Value}.",
        StageCategory.LocalEnrichment,
        EstimatedCostPerItem: 1,
        Retryable: true,
        Idempotent: true);
  }

  internal static DerivedValue? ReadDerived(SqliteConnection connection, string minnexItemId, StageId stageId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT value, seq FROM derived_values WHERE minnex_item_id = $item AND stage_id = $stage;";
    command.Parameters.AddWithValue("$item", minnexItemId);
    command.Parameters.AddWithValue("$stage", stageId.Value);
    using var reader = command.ExecuteReader();
    return reader.Read() ? new DerivedValue(reader.IsDBNull(0) ? string.Empty : reader.GetString(0), reader.GetInt64(1)) : null;
  }

  private static void WriteDerived(SqliteCommand command, string minnexItemId, StageId stageId, string? value)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO derived_values (minnex_item_id, stage_id, value, seq)
        VALUES ($item, $stage, $value, (SELECT COALESCE(MAX(seq), 0) + 1 FROM derived_values))
        ON CONFLICT (minnex_item_id, stage_id) DO UPDATE SET value = excluded.value, seq = excluded.seq;
        """;
    command.Parameters.AddWithValue("$item", minnexItemId);
    command.Parameters.AddWithValue("$stage", stageId.Value);
    command.Parameters.AddWithValue("$value", value is null ? DBNull.Value : value);
    command.ExecuteNonQuery();
  }

  /// <summary>Writes the item's effective capture time from its capture time intent.</summary>
  private sealed class FuseStage(string databasePath) : ItemStageExecutor
  {
    public override StageId StageId => FuseMetadata;

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
    {
      string? value;
      string? location;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      using (var command = connection.CreateCommand())
      {
        command.CommandText = "SELECT COALESCE(local_datetime, date) FROM item_capture_time_intent WHERE minnex_item_id = $id;";
        command.Parameters.AddWithValue("$id", item.MinnexItemId);
        value = command.ExecuteScalar() as string;
        command.CommandText = "SELECT printf('%.5f,%.5f', latitude, longitude) FROM item_place_intent WHERE minnex_item_id = $id;";
        location = command.ExecuteScalar() as string;
      }

      return new ItemOutcome(
          new StageExecutionResult(true, new Dictionary<string, string> { [EffectiveTime.Value] = value ?? string.Empty }),
          command =>
          {
            WriteDerived(command, item.MinnexItemId!, FuseMetadata, value);
            WriteDerived(command, item.MinnexItemId!, EffectiveLocation, location);
          });
    }
  }

  /// <summary>Reads the effective time the stage before it wrote, so its order shows in what it stores.</summary>
  private sealed class PlaceStage(string databasePath) : ItemStageExecutor
  {
    public override StageId StageId => PlaceInTime;

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var seen = ReadDerived(connection, item.MinnexItemId!, FuseMetadata)?.Value;
      return new ItemOutcome(
          new StageExecutionResult(true, new Dictionary<string, string> { ["inferred_location"] = "none" }),
          command => WriteDerived(command, item.MinnexItemId!, PlaceInTime, seen));
    }
  }

  /// <summary>Computes for about 20 ms per item, like a decode, and writes one row per item.</summary>
  private sealed class LoadingStage : ItemStageExecutor
  {
    public override StageId StageId => LoadStage;

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
    {
      var clock = Stopwatch.StartNew();
      var sum = 0.0;
      while (clock.ElapsedMilliseconds < 20)
      {
        sum += Math.Sqrt(sum + 1);
      }

      return new ItemOutcome(
          new StageExecutionResult(true, new Dictionary<string, string> { ["import_load_done"] = sum.ToString(CultureInfo.InvariantCulture) }),
          command =>
          {
            command.Parameters.Clear();
            command.CommandText = "INSERT INTO derived_values (minnex_item_id, stage_id, value, seq) VALUES ($item, 'import_load', 'done', 0) ON CONFLICT DO NOTHING;";
            command.Parameters.AddWithValue("$item", item.MinnexItemId);
            command.ExecuteNonQuery();
          });
    }
  }

  /// <summary>Records the order it runs in; gives the field the stages after it cannot run without, when it has one.</summary>
  private sealed class RecordingStage(StageId stageId, FieldName? produces = null) : ItemStageExecutor
  {
    public override StageId StageId => stageId;

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken) =>
        new(
            new StageExecutionResult(true, produces is { } field ? new Dictionary<string, string> { [field.Value] = "ran" } : new Dictionary<string, string>()),
            command => WriteDerived(command, item.MinnexItemId!, stageId, "ran"));
  }

  private sealed class Availability : IStageAvailabilityProvider
  {
    public bool FuseAvailable { get; set; } = true;

    public StageAvailabilityStatus GetAvailability(StageId stageId) => stageId == FuseMetadata && !FuseAvailable
        ? new StageAvailabilityStatus(false, "Fusion is not available here.")
        : StageAvailabilityStatus.AvailableStatus;
  }

  internal sealed class RecordingSink : ILibraryChangeSink
  {
    private readonly List<LibraryChange> changes = new();

    public IReadOnlyList<LibraryChange> Changes
    {
      get
      {
        lock (changes)
        {
          return changes.ToArray();
        }
      }
    }

    public void Publish(LibraryChange change)
    {
      lock (changes)
      {
        changes.Add(change);
      }
    }
  }
}
