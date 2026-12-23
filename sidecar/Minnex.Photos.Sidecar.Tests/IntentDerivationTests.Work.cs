using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The engine's requests kept in the library, and the work the Activity shows: every job says why it runs, the jobs of
/// one reason are one work with its steps and photos, and no request is lost when the engine stops.
/// </summary>
internal static partial class IntentDerivationTests
{
  private static readonly DateTimeOffset Start = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

  /// <summary>
  /// A request is a row of the library before it is pending: an engine that stops before the dispatcher took it asks
  /// again at its next start, and one that stops while the request's job runs follows that job to its end, holds the
  /// job's photos back from other jobs meanwhile, and lets the request go with the job.
  /// </summary>
  private static void TheEnginesRequestsOutliveARestartAndTheirJobsAreFollowedToTheEnd()
  {
    var clock = Start;
    using var library = new DerivationLibrary(stories: true);
    var items = Enumerable.Range(0, 3).Select(index => library.AddLibraryItem(index)).ToArray();
    var reason = EngineReason.ForImport("job_import", EngineDerivationRequests.WorkoutStories, workouts: 7);
    new EngineDerivationRequests(library.Intent.Path).Request(EngineDerivationRequests.WorkoutStories, new[] { items[0], items[1] }, reason);

    // The engine stopped before the dispatcher took the request.
    var requests = new EngineDerivationRequests(library.Intent.Path);
    var dispatcher = library.NewDispatcher(requests, () => clock);
    Require(dispatcher.RunPass().JobIds.Count == 0 && requests.AnyPending, "The request the library kept is pending again after a start.");
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    var pass = dispatcher.RunPass();
    Require(pass.JobIds.Count == 1, $"The kept request becomes its job; got {pass}.");
    var jobId = pass.JobIds[0];
    var work = Work(library, jobId);
    var jobReason = work["reasons"]!.AsArray().Single()!;
    Require(
        jobReason["kind"]!.GetValue<string>() == "import" && jobReason["topic"]!.GetValue<string>() == EngineDerivationRequests.WorkoutStories
          && jobReason["refs"]!["importJobId"]!.GetValue<string>() == "job_import"
          && jobReason["counts"]!["workouts"]!.GetValue<int>() == 7 && jobReason["counts"]!["items"]!.GetValue<int>() == 2
          && !work["wholeLibrary"]!.GetValue<bool>(),
        $"The job says why it runs: the import, its workouts and its photos; got {work.ToJsonString()}.");
    Require(library.Intent.Scalar<string>("SELECT job_id FROM engine_requests;") == jobId, "The request's row goes with its job.");
    Require(
        new PipelineRestQueryService(library.Intent.Path).ListJobs(new PipelineJobListQuery(Array.Empty<string>(), null, null, 10, 0)).Jobs.Single(job => job.JobId == jobId).WorkId == work["workId"]!.GetValue<string>(),
        "The job list tells each job's work, by its id only: its reasons are read with the work.");

    // The engine stopped while the job runs.
    var restarted = new EngineDerivationRequests(library.Intent.Path);
    var again = library.NewDispatcher(restarted, () => clock);
    Require(again.RunPass().JobIds.Count == 0 && !restarted.AnyPending, "A request whose job runs is not made into a job again.");
    restarted.Request(EngineDerivationRequests.DaysAndTrips, new[] { items[0] }, MergedPhotos);
    again.RunPass();
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    Require(again.RunPass().JobIds.Count == 0 && restarted.AnyPending, "A photo the followed job works on waits for it.");

    library.Scheduler.Tick();
    var before = library.Sink.Changes.Count;
    var ended = again.RunPass();
    Require(ended.FinishedJobs == 1, $"The restarted dispatcher follows the job to its end; got {ended}.");
    Require(
        library.Sink.Changes.Skip(before).Any(change => change.ChangedOnly && change.Cause == LibraryChangeCause.Sweep && change.MinnexItemIds.Order(StringComparer.Ordinal).SequenceEqual(new[] { items[0], items[1] })),
        "Its photos are refreshed when it ended, as before the stop.");
    Require(library.Intent.Scalar<long>("SELECT COUNT(*) FROM engine_requests WHERE job_id = $id;", ("$id", jobId)) == 0, "The request is done with its job.");
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    Require(again.RunPass().JobIds.Count == 1, "The photo that waited runs once the job ended.");
  }

  /// <summary>
  /// A request whose stages are not available here (a model or tool that is missing) is kept and waits, without
  /// keeping the dispatcher's loop busy; the work says what it waits for, and it runs once the stages are there.
  /// </summary>
  private static void ARequestWaitsForAMissingStageWithoutKeepingTheLoopBusy()
  {
    var clock = Start;
    using var library = new DerivationLibrary(fuseAvailable: false);
    var item = library.AddLibraryItem(0);
    var requests = new EngineDerivationRequests(library.Intent.Path);
    var dispatcher = library.NewDispatcher(requests, () => clock);
    requests.Request(EngineDerivationRequests.CopyTimeRules, new[] { item }, EngineReason.ForRules(EngineDerivationRequests.CopyTimeRules, "copy_time_rules", 1));
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    Require(dispatcher.RunPass().JobIds.Count == 0, "No job runs without its stage.");
    Require(!requests.AnyPending && requests.PendingDerivations.SequenceEqual(new[] { EngineDerivationRequests.CopyTimeRules }), "The request is kept, and waits without asking for a pass every 50 ms.");
    Require(library.Intent.Scalar<long>("SELECT COUNT(*) FROM engine_requests WHERE job_id IS NULL;") == 1, "Its row stays.");
    var waiting = Works(library).List(requests.Snapshot()).Single()!;
    Require(
        waiting["state"]!.GetValue<string>() == "waiting"
          && waiting["waiting"]!["stageIds"]!.AsArray().Select(id => id!.GetValue<string>()).SequenceEqual(new[] { "fuse_metadata" })
          && waiting["waiting"]!["items"]!.GetValue<int>() == 1
          && waiting["reasons"]![0]!["rules"]!["name"]!.GetValue<string>() == "copy_time_rules",
        $"The work says it waits for the missing stage; got {waiting.ToJsonString()}.");

    library.FuseAvailable = true;
    dispatcher.RunPass();
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    Require(dispatcher.RunPass().JobIds.Count == 1, "Once the stage is there, the request runs.");
  }

  /// <summary>
  /// A request whose job cannot be made is given back with why and waits until the engine starts again, while one
  /// given back because the library was busy is taken again on the next pass; neither is dropped.
  /// </summary>
  private static void ARequestWhoseJobCannotBeMadeKeepsWaiting()
  {
    using var library = new IntentTestLibrary();
    var requests = new EngineDerivationRequests(library.Path);
    requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { "minnex_item_a", "minnex_item_b" }, MergedPhotos);
    var busy = requests.Take(_ => false).Single();
    requests.Return(busy);
    Require(requests.AnyPending && requests.Take(_ => false).Single().MinnexItemIds.Count == 2, "A request the library was too busy for is taken again.");

    requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { "minnex_item_c" }, MergedPhotos);
    var failed = requests.Take(_ => false).Single();
    requests.Return(failed, new EngineRequestWaiting(new[] { "summarize_days" }, "missing_producer"));
    requests.Wait(EngineDerivationRequests.DaysAndTrips, null);
    Require(!requests.AnyPending && requests.Snapshot().Single().Waiting?.Code == "missing_producer", "A request whose job could not be made waits, whatever the stages do.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM engine_requests WHERE job_id IS NULL;") == 2, "Its rows stay for the next start.");
    var restarted = new EngineDerivationRequests(library.Path);
    restarted.Restore();
    Require(restarted.AnyPending && restarted.Take(_ => false).Single().MinnexItemIds.Count == 3, "The next start takes every kept request again.");
  }

  /// <summary>Requests of one derivation gather by their reason: two reasons are two jobs, each saying why it runs.</summary>
  private static void RequestsOfOneDerivationForTwoReasonsAreTwoJobs()
  {
    var clock = Start;
    using var library = new DerivationLibrary(stories: true);
    var items = Enumerable.Range(0, 2).Select(index => library.AddLibraryItem(index)).ToArray();
    var requests = new EngineDerivationRequests(library.Intent.Path);
    var dispatcher = library.NewDispatcher(requests, () => clock);
    requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { items[0] }, MergedPhotos);
    requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { items[1] }, EngineReason.ForImport("job_import", EngineDerivationRequests.DaysAndTrips));
    dispatcher.RunPass();
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    var pass = dispatcher.RunPass();
    Require(pass.JobIds.Count == 2, $"Each reason makes its own job; got {pass}.");
    var kinds = pass.JobIds.Select(jobId => Work(library, jobId)["reasons"]![0]!["kind"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
    Require(kinds.SequenceEqual(new[] { "import", "rules" }), $"Each job carries its own reason; got {string.Join(", ", kinds)}.");
    Require(pass.JobIds.Select(jobId => Work(library, jobId)["workId"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).Count() == 2, "Two reasons are two works.");
  }

  /// <summary>
  /// A photo two reasons ask one derivation of in the same pass is worked on by one job at a time: the job made first
  /// takes it, and the other reason's request for it waits until that job ended.
  /// </summary>
  private static void APhotoTwoReasonsAskForInOnePassIsOneJobsAtATime()
  {
    var clock = Start;
    using var library = new DerivationLibrary(stories: true);
    var items = Enumerable.Range(0, 3).Select(index => library.AddLibraryItem(index)).ToArray();
    var requests = new EngineDerivationRequests(library.Intent.Path);
    var dispatcher = library.NewDispatcher(requests, () => clock);
    requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { items[0], items[1] }, MergedPhotos);
    requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { items[1], items[2] }, EngineReason.ForImport("job_import", EngineDerivationRequests.DaysAndTrips));
    dispatcher.RunPass();
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    var pass = dispatcher.RunPass();
    IReadOnlyList<string> Seeds(string jobId) => library.Intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id ORDER BY minnex_item_id;", ("$id", jobId));
    var seeded = pass.JobIds.SelectMany(Seeds).ToArray();
    Require(
        pass.JobIds.Count == 2 && seeded.Order(StringComparer.Ordinal).SequenceEqual(items),
        $"Each photo is in one job of the pass, the one both asked for in the first; got {string.Join(", ", seeded)}.");
    Require(requests.Snapshot().Single() is { Items: 1, Reason.Kind: EngineReason.ImportKind }, "The other reason's request for it waits.");

    library.Scheduler.Tick();
    dispatcher.RunPass();
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    var after = dispatcher.RunPass();
    Require(after.JobIds.Count == 1 && Seeds(after.JobIds[0]).SequenceEqual(new[] { items[1] }), $"Once the job ended, the photo runs for the other reason; got {after}.");
    Require(Work(library, after.JobIds[0])["reasons"]![0]!["kind"]!.GetValue<string>() == "import", "In the name of that reason.");
  }

  /// <summary>
  /// A request about the whole library (an undone import that leaves no photo to work out again) names no photo: its
  /// job is seeded with one that stands for the library, and the work says it is about the whole library, with no
  /// photos of its own and no counts, also when the engine started again before it ran.
  /// </summary>
  private static void ARequestAboutTheWholeLibraryIsWorkOverTheLibraryWithNoPhotosOfItsOwn()
  {
    var clock = Start;
    using var library = new DerivationLibrary(stories: true, learning: true);
    for (var index = 0; index < 3; index++)
    {
      library.AddLibraryItem(index);
    }

    var reason = EngineReason.ForUndo("job_undone", EngineDerivationRequests.ImportUndone);
    var requests = new EngineDerivationRequests(library.Intent.Path);
    Action requested;
    using (var connection = PipelineSqlite.OpenReadWrite(library.Intent.Path))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      requested = requests.SaveForLibrary(command, EngineDerivationRequests.ImportUndone, reason);
      transaction.Commit();
    }

    requested();
    Require(library.Intent.Scalar<string>("SELECT minnex_item_ids FROM engine_requests;") == "[]", "The request names no photo.");
    var restarted = new EngineDerivationRequests(library.Intent.Path);
    restarted.Restore();
    Require(restarted.Snapshot().Single() is { WholeLibrary: true, Items: 0 } && restarted.AnyPending, "A start finds it about the whole library again.");
    restarted.AssignWorks(_ => "work_undone");
    var waiting = Works(library).List(restarted.Snapshot()).Single()!;
    Require(waiting["state"]!.GetValue<string>() == "queued" && waiting["wholeLibrary"]!.GetValue<bool>(), $"Before it runs, its work is about the whole library; got {waiting.ToJsonString()}.");

    var dispatcher = library.NewDispatcher(restarted, () => clock);
    dispatcher.RunPass();
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    var jobId = dispatcher.RunPass().JobIds.Single();
    var work = Work(library, jobId);
    Require(
        work["wholeLibrary"]!.GetValue<bool>() && work["marker"]!.GetValue<bool>() && work["reasons"]![0]!["counts"]!["items"] is null
          && library.Intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id;", ("$id", jobId)).Count == 1,
        $"Its job is seeded with one photo that stands for the library; got {work.ToJsonString()}.");
    Require(
        library.Intent.Scalar<long>("SELECT json_extract(job_params, '$.derivations.wholeLibrary') FROM jobs WHERE id = $id;", ("$id", jobId)) == 1,
        "And it tells its stages it is about the whole library, so the days and trips read every photo.");
    Require(
        library.Intent.Scalar<string>("SELECT name FROM jobs WHERE id = $id;", ("$id", jobId)) == "Cleaning up the library after undo",
        "Its job's name says it works on the library.");
    var photos = new EngineWorkPhotos(library.Intent.Path);
    var works = new EngineWork(library.Intent.Path, photos);
    var workId = work["workId"]!.GetValue<string>();
    var listed = works.List(restarted.Snapshot()).Single()!;
    var detail = works.Detail(workId, restarted.Snapshot(), library.Scheduler.WaitReasons())!;
    Require(
        listed["wholeLibrary"]!.GetValue<bool>() && listed["progress"] is null
          && detail["photos"]!["wholeLibrary"]!.GetValue<bool>() && detail["photos"]!["count"] is null
          && detail["steps"]!.AsArray().All(step => step!["done"] is null),
        $"The work is about the whole library, with no photo of its own and no counts; got {detail.ToJsonString()}.");
    Require(photos.Of(workId) is { WholeLibrary: true, Photos: null }, "A library scope of the work has no photos to open.");

    library.Scheduler.Tick();
    var before = library.Sink.Changes.Count;
    Require(dispatcher.RunPass().FinishedJobs == 1, "The dispatcher follows the job to its end.");
    Require(
        library.Sink.Changes.Skip(before).Any(change => change.WholeLibrary && change.Cause == LibraryChangeCause.Sweep),
        "Once it ended, the whole library is published, not the photo that stood for it.");
  }

  /// <summary>
  /// An undone import whose photos shared no day, stack or place with another photo leaves no photo to work out again:
  /// the job that follows is about the whole library, so the days and the trip that only those photos made go, also
  /// when the engine started again while the job ran, and the whole library is published once it ended.
  /// </summary>
  private static void AnUndoneImportOfPhotosOnDaysOfTheirOwnTakesOutTheirDaysAndTrip()
  {
    var clock = Start;
    using var library = new DerivationLibrary(stories: true);
    var path = library.Intent.Path;
    var folder = Path.Combine(Path.GetDirectoryName(path)!, "photos");
    var facts = new TestStoryFacts();
    facts.Places["place:rome"] = new TripPlace("Rome", false);
    string Photo(string? importJobId, string key, string at, double lat, double lon)
    {
      var id = LibraryTestRecords.AddFile(path, importJobId, folder, $"{key}.jpg", key).MinnexItemId;
      using var connection = library.Intent.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "UPDATE minnex_items SET captured_at = $at, captured_at_precision = 'datetime', latitude = $lat, longitude = $lon WHERE id = $id;";
      command.Parameters.AddWithValue("$at", at);
      command.Parameters.AddWithValue("$lat", lat);
      command.Parameters.AddWithValue("$lon", lon);
      command.Parameters.AddWithValue("$id", id);
      command.ExecuteNonQuery();
      return id;
    }

    // Days at home over more than a year, so the days around one photo are a small part of the library, then three
    // days in Rome and a day in the garden that only the import's photos show.
    foreach (var day in Enumerable.Range(1, 6))
    {
      Photo(null, $"home{day}", $"2024-05-{day:00}T12:00:00", 59.91, 10.75);
    }

    Photo(null, "back", "2024-06-15T09:00:00", 59.91, 10.75);
    Photo(null, "winter", "2026-01-10T12:00:00", 59.91, 10.75);
    foreach (var day in new[] { 10, 11, 12 })
    {
      facts.ByItem[Photo("job_rome", $"rome{day}", $"2024-06-{day:00}T11:00:00", 41.9, 12.49)] = new StoryItemFacts(PlaceIds: new[] { "place:rome" }, PlaceName: "Rome", CountryCode: "IT");
    }

    Photo("job_rome", "garden", "2024-05-20T12:00:00", 59.91, 10.75);
    using (var connection = library.Intent.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          UPDATE jobs SET state = 'completed' WHERE id = 'job_rome';
          INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ($key, '"NO"', 'change_test', '2026-01-01T00:00:00Z');
          """;
      command.Parameters.AddWithValue("$key", IntentSettings.HomeCountry);
      command.ExecuteNonQuery();
    }

    var trips = new FindTripsStageExecutor(facts);
    var days = new SummarizeDaysStageExecutor(facts);
    var all = library.Intent.Rows("SELECT id FROM minnex_items WHERE state = 'active' ORDER BY ordinal;").Select((id, index) => new PipelineWorkItem($"work_{id}", index, null, null, id)).ToArray();
    PipelineEngineTestSupport.RunLaneBatch(trips, path, "job_story", "subtask_trips", trips.StageId, all, JsonSerializer.SerializeToElement(new { }));
    PipelineEngineTestSupport.RunLaneBatch(days, path, "job_story", "subtask_days", days.StageId, all, JsonSerializer.SerializeToElement(new { }));
    var keptDays = new[] { "2024-05-01", "2024-05-02", "2024-05-03", "2024-05-04", "2024-05-05", "2024-05-06", "2024-06-15", "2026-01-10" };
    IReadOnlyList<string> Days() => library.Intent.Rows("SELECT date FROM day_summaries ORDER BY date;");
    Require(
        library.Intent.Scalar<long>("SELECT COUNT(*) FROM trips;") == 1 && Days().SequenceEqual(keptDays.Append("2024-05-20").Append("2024-06-10").Append("2024-06-11").Append("2024-06-12").Order(StringComparer.Ordinal)),
        $"The import's photos make a trip and days of their own; got {string.Join(", ", Days())}.");

    var requests = new EngineDerivationRequests(path);
    var undone = ImportUndo.Undo(path, "job_rome", () => DateTimeOffset.Parse("2026-10-01T12:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), requests)!.Value;
    Require(
        undone.Removed.Count == 4 && undone.RemainingNeighbours.Count == 0 && requests.Snapshot().Single() is { WholeLibrary: true },
        "No photo shared a day, a stack or a place with them, so what follows asks for the whole library.");
    Require(library.Intent.Scalar<long>("SELECT COUNT(*) FROM trips;") == 1 && Days().Count == 12, "Until it ran, their trip and days are still there.");

    var dispatcher = library.NewDispatcher(requests, () => clock);
    dispatcher.RunPass();
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    var jobId = dispatcher.RunPass().JobIds.Single();

    // The engine stops before the job ran; the next start follows it to its end.
    var restarted = library.NewDispatcher(new EngineDerivationRequests(path), () => clock);
    Require(restarted.RunPass().JobIds.Count == 0, "A start makes no job again for the request its job runs.");
    new PipelineSchedulerService(path, new PipelineSchedulerOptions(1), executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { new PlaceStage(path), trips, days })).Tick();
    Require(library.Intent.Scalar<string>("SELECT state FROM jobs WHERE id = $id;", ("$id", jobId)) == "completed", "The job that follows the undo runs.");
    Require(
        library.Intent.Scalar<long>("SELECT COUNT(*) FROM trips;") == 0 && Days().SequenceEqual(keptDays),
        $"The trip and the days only the undone photos made are gone, the other days stay; got {library.Intent.Scalar<long>("SELECT COUNT(*) FROM trips;")} trips and days {string.Join(", ", Days())}.");

    var before = library.Sink.Changes.Count;
    Require(restarted.RunPass().FinishedJobs == 1, "The restarted dispatcher follows the job to its end.");
    Require(
        library.Sink.Changes.Skip(before).Any(change => change.WholeLibrary && change.Cause == LibraryChangeCause.Sweep),
        "Once it ended, the whole library is published, as before the stop.");
  }

  /// <summary>
  /// A work whose jobs are being cancelled says it is stopping, not running, and leaves the list once they ended; one
  /// with a job that still runs is running.
  /// </summary>
  private static void AWorkWhoseJobsAreCancelledIsStoppingUntilTheyEnded()
  {
    using var library = new DerivationLibrary(stories: true);
    var items = Enumerable.Range(0, 2).Select(index => library.AddLibraryItem(index)).ToArray();
    string Job(string seed)
    {
      using var document = JsonDocument.Parse(new JsonObject { [IntentDerivationDispatcher.WorkParameter] = new JsonObject { ["workId"] = "work_stopped", ["wholeLibrary"] = false } }.ToJsonString());
      return library.Jobs.Create(new PipelineJobCreationRequest(PipelineJobType.Enrichment, "Updating photos", new[] { SummarizeDays }, JobParams: document.RootElement.Clone(), SeedItems: new[] { new PipelineSeedItem(MinnexItemId: seed) })).JobId;
    }

    var jobs = items.Select(Job).ToArray();
    void Set(string jobId, string state)
    {
      using var connection = library.Intent.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "UPDATE jobs SET state = $state WHERE id = $id;";
      command.Parameters.AddWithValue("$id", jobId);
      command.Parameters.AddWithValue("$state", state);
      command.ExecuteNonQuery();
    }

    string State() => Works(library).List(Array.Empty<EngineRequestPending>()).SingleOrDefault()?["state"]?.GetValue<string>() ?? "gone";
    Set(jobs[0], "cancelling");
    Set(jobs[1], "running");
    Require(State() == "running", "A work with a job that runs is running.");
    Set(jobs[1], "cancelling");
    Require(State() == "stopping", "A work whose every job is being cancelled is stopping.");
    Set(jobs[0], "cancelled");
    Set(jobs[1], "cancelled");
    Require(State() == "gone", "Once they ended, it leaves the list.");
  }

  /// <summary>
  /// A job that tells the weather of every photo asks for the days and trips of the photos it told, batch by batch: the
  /// requests gather while it runs and make one job once it ended, not a job for each batch whose trips passes block
  /// each other. A job that runs for long has what it asked for made after <see cref="IntentDerivationDispatcher.AskingJobGathering"/>
  /// all the same.
  /// </summary>
  private static void RequestsARunningJobAsksForBatchByBatchMakeOneJobOnceItEnded()
  {
    var clock = Start;
    using var library = new DerivationLibrary(stories: true);
    var items = Enumerable.Range(0, 4).Select(index => library.AddLibraryItem(index)).ToArray();
    var requests = new EngineDerivationRequests(library.Intent.Path);
    var dispatcher = library.NewDispatcher(requests, () => clock);
    void Write(string sql)
    {
      using var connection = PipelineSqlite.OpenReadWrite(library.Intent.Path);
      using var command = connection.CreateCommand();
      command.CommandText = sql;
      command.ExecuteNonQuery();
    }

    void Ask(string jobId, string item, EngineReason reason)
    {
      Action requested;
      using (var connection = PipelineSqlite.OpenReadWrite(library.Intent.Path))
      using (var transaction = connection.BeginTransaction(deferred: false))
      using (var command = connection.CreateCommand())
      {
        command.Transaction = transaction;
        requested = requests.Save(command, EngineDerivationRequests.DaysAndTrips, new[] { item }, reason, askingJobId: jobId);
        transaction.Commit();
      }

      requested();
    }

    string[] Seeds(string jobId) => library.Intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id ORDER BY minnex_item_id;", ("$id", jobId)).ToArray();
    Write("""
        INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
        VALUES ('job_weather', 'enrichment', 'Weather', 'running', '["fetch_weather"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', '2026-01-01T00:00:00.000Z'),
               ('job_lookups', 'enrichment', 'Weather', 'running', '["fetch_weather"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', '2026-01-01T00:00:00.000Z');
        """);

    var turnedOn = EngineReason.ForLibrary(EngineDerivationRequests.DaysAndTrips);
    Ask("job_weather", items[0], turnedOn);
    Require(dispatcher.RunPass().JobIds.Count == 0, "A request gathers before it becomes a job.");
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    Require(dispatcher.RunPass().JobIds.Count == 0, "While the job that asks runs, what it asked for gathers.");
    clock = clock.AddMinutes(1);
    Ask("job_weather", items[1], turnedOn);
    clock = clock.AddMinutes(1);
    Ask("job_weather", items[2], turnedOn);
    Require(dispatcher.RunPass().JobIds.Count == 0, "Its later batches gather with the first.");
    Write("UPDATE jobs SET state = 'completed' WHERE id = 'job_weather';");
    var made = dispatcher.RunPass();
    Require(made.JobIds.Count == 1 && Seeds(made.JobIds[0]).SequenceEqual(items.Take(3).Order(StringComparer.Ordinal)), $"Once it ended, every batch it asked for is one job; got {made}.");

    var lookedUp = EngineReason.ForImport("job_lookups", EngineDerivationRequests.DaysAndTrips);
    Ask("job_lookups", items[3], lookedUp);
    Require(dispatcher.RunPass().JobIds.Count == 0, "Another request gathers before it becomes a job.");
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    Require(dispatcher.RunPass().JobIds.Count == 0, "A job that looks the weather up for long holds what it asked for back for a while.");
    clock += IntentDerivationDispatcher.AskingJobGathering;
    var meanwhile = dispatcher.RunPass();
    Require(meanwhile.JobIds.Count == 1 && Seeds(meanwhile.JobIds[0]).SequenceEqual(new[] { items[3] }), $"But not for longer than the gathering of asked requests; got {meanwhile}.");
  }

  /// <summary>A request a stage makes in its commit is written in the commit's own transaction: kept with it, or gone with it.</summary>
  private static void ARequestInACommitIsDurableWithTheCommitOnly()
  {
    using var library = new IntentTestLibrary();
    var requests = new EngineDerivationRequests(library.Path);
    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      requests.Save(command, EngineDerivationRequests.PixelProducts, new[] { "minnex_item_a" }, EngineReason.ForImport("job_import", EngineDerivationRequests.PixelProducts));
      transaction.Rollback();
    }

    Require(library.Scalar<long>("SELECT COUNT(*) FROM engine_requests;") == 0 && !requests.AnyPending, "A commit that rolled back asks for nothing.");

    Action requested;
    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      requested = requests.Save(command, EngineDerivationRequests.PixelProducts, new[] { "minnex_item_a" }, EngineReason.ForImport("job_import", EngineDerivationRequests.PixelProducts));
      Require(!requests.AnyPending, "Nothing is pending before the commit.");
      transaction.Commit();
    }

    requested();
    Require(library.Scalar<long>("SELECT COUNT(*) FROM engine_requests WHERE job_id IS NULL;") == 1 && requests.AnyPending, "A commit that committed keeps its request and makes it pending.");
    var restarted = new EngineDerivationRequests(library.Path);
    Require(restarted.Restore().Count == 0 && restarted.Take(_ => false).Single().Reason is { Kind: EngineReason.ImportKind, ImportJobId: "job_import" }, "The kept request comes back with its reason.");
  }

  /// <summary>
  /// A check of the rules a library was made by writes its request and its version in one transaction: a start that
  /// stops after it finds both, and asks for nothing more.
  /// </summary>
  private static void AVersionCheckWritesItsRequestWithItsVersion()
  {
    using var library = new IntentTestLibrary();
    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at)
          VALUES ('minnex_item_people', 'file_copy_people', 'people', '2026-09-29T10:00:00.000Z', '2026-09-29T10:00:00.000Z');
          INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('minnex_item_people', 'person_a', 1);
          """;
      command.ExecuteNonQuery();
    }

    var requests = new EngineDerivationRequests(library.Path);
    Minnex.Photos.Sidecar.Stories.StoryRules.RequestStale(library.Path, requests);
    Require(
        library.Scalar<long>("SELECT version FROM story_rules WHERE id = 1;") == Minnex.Photos.Sidecar.Stories.StoryRules.Version
          && library.Scalar<string>("SELECT derivation || ':' || minnex_item_ids FROM engine_requests;") == EngineDerivationRequests.StoryRules + ":[\"minnex_item_people\"]",
        "The request and the version are both written.");
    Require(
        requests.Take(_ => false).Single().Reason is { Kind: EngineReason.RulesKind, RulesName: "story_rules", RulesVersion: Minnex.Photos.Sidecar.Stories.StoryRules.Version },
        "The request names the rules that changed.");
    Minnex.Photos.Sidecar.Stories.StoryRules.RequestStale(library.Path, new EngineDerivationRequests(library.Path));
    Require(library.Scalar<long>("SELECT COUNT(*) FROM engine_requests;") == 1, "A start that finds the version asks for nothing more.");
  }

  /// <summary>
  /// A library whose days were made before their captions told whose place the photos were taken at asks for the days
  /// of the photos taken at homes and workplaces again, and not for those the earlier rules asked for; with more of them
  /// than one pass of the days and trips holds, for one pass over the library instead of a pass for each few thousand.
  /// </summary>
  private static void ALibraryMadeBeforeCaptionsToldWhosePlaceAsksForTheDaysTakenAtPlaces()
  {
    foreach (var atPlaces in new[] { 3, Minnex.Photos.Sidecar.Stories.FindTripsStageExecutor.ItemsPerPass + 1 })
    {
      using var library = new IntentTestLibrary();
      using (var connection = library.Open())
      using (var command = connection.CreateCommand())
      {
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS story_rules (id INTEGER PRIMARY KEY CHECK (id = 1), version INTEGER NOT NULL);
            INSERT INTO story_rules (id, version) VALUES (1, 3);
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i + 1 < $count)
            INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at)
            SELECT printf('minnex_item_%05d', i), printf('file_copy_%05d', i), 'photo', '2026-09-29T10:00:00.000Z', '2026-09-29T10:00:00.000Z' FROM n;
            INSERT INTO item_at_places (minnex_item_id, seq, target_kind, target_id, inferred) SELECT id, 0, 'home', 'home_a', 0 FROM minnex_items;
            INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at)
            VALUES ('minnex_item_people', 'file_copy_people', 'people', '2026-09-29T10:00:00.000Z', '2026-09-29T10:00:00.000Z');
            INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('minnex_item_people', 'person_a', 1);
            """;
        command.Parameters.AddWithValue("$count", atPlaces);
        command.ExecuteNonQuery();
      }

      var requests = new EngineDerivationRequests(library.Path);
      Minnex.Photos.Sidecar.Stories.StoryRules.RequestStale(library.Path, requests);
      var batch = requests.Take(_ => false).Single();
      Require(library.Scalar<long>("SELECT version FROM story_rules WHERE id = 1;") == Minnex.Photos.Sidecar.Stories.StoryRules.Version, "The version is written.");
      if (atPlaces <= Minnex.Photos.Sidecar.Stories.FindTripsStageExecutor.ItemsPerPass)
      {
        Require(
            !batch.WholeLibrary && batch.MinnexItemIds.SequenceEqual(["minnex_item_00000", "minnex_item_00001", "minnex_item_00002"]),
            $"The days of the photos taken at places are asked for, and not those of the photos with people, which the earlier rules made: {string.Join(", ", batch.MinnexItemIds)}.");
      }
      else
      {
        Require(batch.WholeLibrary && batch.MinnexItemIds.Count == 0, $"More photos than one pass holds are one pass over the library: {batch.MinnexItemIds.Count} photos.");
      }
    }
  }

  /// <summary>
  /// A burst of changes of different kinds is one job, which carries one reason for each command and origin: the
  /// owner's changes, and the engine's own (never called the owner's). Reasons name ids, never a label or a name.
  /// </summary>
  private static void AJobOfChangesCarriesOneReasonForEachCommandAndOrigin()
  {
    Require(
        EngineReason.ForChanges("minnexItems.merge", IntentActor.Engine, new[] { "change_set_a" }, Array.Empty<string>(), 2) is { Kind: EngineReason.LibraryKind, Topic: EngineReason.CopiesTopic, Origin: IntentActor.Engine },
        "Copies the engine merged are the library's own upkeep, not the owner's change.");
    using var library = new DerivationLibrary();
    var items = Enumerable.Range(0, 3).Select(_ => library.Intent.AddItem()).ToArray();
    var first = library.Intent.Run("setCaptureTime", new { at = "2024-05-17T10:00:00" }, new[] { items[0] });
    var second = library.Intent.Run("setPlace", new { location = new { lat = 59.9, lon = 10.7 } }, new[] { items[1] }, label: "Placed at Anna's cabin");
    var engineMade = library.Intent.Run("setCaptureTime", new { at = "2024-05-18T10:00:00" }, new[] { items[2] }, origin: IntentActor.Engine);
    var pass = library.Dispatcher.RunPass();
    Require(pass.ChangeSets == 3 && pass.JobIds.Count == 1, $"The burst is one job; got {pass}.");
    var work = Work(library, pass.JobIds[0]);
    var reasons = work["reasons"]!.AsArray().Select(reason => (
        Kind: reason!["kind"]!.GetValue<string>(),
        Topic: reason["topic"]!.GetValue<string>(),
        Origin: reason["refs"]!["origin"]!.GetValue<string>(),
        Changes: string.Join(",", reason["refs"]!["changeSetIds"]!.AsArray().Select(id => id!.GetValue<string>())))).OrderBy(reason => reason.Changes, StringComparer.Ordinal).ToArray();
    var expected = new[]
    {
      (Kind: "change", Topic: "setCaptureTime", Origin: IntentActor.User, Changes: first.ChangeSetId!),
      (Kind: "change", Topic: "setPlace", Origin: IntentActor.User, Changes: second.ChangeSetId!),
      (Kind: "library", Topic: "setCaptureTime", Origin: IntentActor.Engine, Changes: engineMade.ChangeSetId!),
    }.OrderBy(reason => reason.Changes, StringComparer.Ordinal).ToArray();
    Require(reasons.SequenceEqual(expected), $"One reason for each command and origin; got {work.ToJsonString()}.");
    var parameters = library.Intent.Scalar<string>("SELECT job_params FROM jobs WHERE id = $id;", ("$id", pass.JobIds[0]));
    Require(!parameters.Contains("Anna", StringComparison.Ordinal), "A job's reasons never tell a change's label.");
    Require(
        library.Intent.Scalar<string>("SELECT name FROM jobs WHERE id = $id;", ("$id", pass.JobIds[0])) == "Updating 3 photos after 2 changes",
        "The job's name is a plain sentence that counts the owner's changes only.");

    var found = library.Intent.Service.ChangesById(new[] { second.ChangeSetId!, first.ChangeSetId!, "change_set_unknown" })["changeSets"]!.AsArray();
    Require(
        found.Select(set => set!["changeSetId"]!.GetValue<string>()).SequenceEqual(new[] { first.ChangeSetId, second.ChangeSetId })
          && found.All(set => set!["cursor"]!.GetValue<long>() > 0 && set["createdAt"] is not null),
        "The changes a work follows are read by id, in feed order, with where they are in the feed.");
  }

  /// <summary>
  /// A stage of a job that runs for copies the engine found and for the owner's changes asks in the name of the owner's
  /// changes, with their change sets only: the engine's are never called the owner's, and the owner's are never upkeep.
  /// </summary>
  private static void AStageOfAJobOfMixedReasonsAsksForTheOwnersChangesOnly()
  {
    using var library = new DerivationLibrary();
    var items = Enumerable.Range(0, 3).Select(_ => library.Intent.AddItem()).ToArray();
    var engineMade = library.Intent.Run("setCaptureTime", new { at = "2024-05-18T10:00:00" }, new[] { items[0] }, origin: IntentActor.Engine);
    var placed = library.Intent.Run("setPlace", new { location = new { lat = 59.9, lon = 10.7 } }, new[] { items[1] });
    var timed = library.Intent.Run("setCaptureTime", new { at = "2024-05-17T10:00:00" }, new[] { items[2] });
    var jobId = library.Dispatcher.RunPass().JobIds.Single();
    Require(Work(library, jobId)["reasons"]![0]!["kind"]!.GetValue<string>() == "library", "The engine's change comes first in the job.");
    using var connection = PipelineSqlite.OpenRead(library.Intent.Path);
    using var command = connection.CreateCommand();
    var reason = EngineReason.OfJob(command, jobId, EngineDerivationRequests.NeighbourPlaces);
    Require(
        reason is { Kind: EngineReason.ChangeKind, Origin: IntentActor.User, Topic: EngineDerivationRequests.NeighbourPlaces }
          && reason.ChangeSetIds.SequenceEqual(new[] { placed.ChangeSetId!, timed.ChangeSetId! }.Order(StringComparer.Ordinal))
          && !reason.ChangeSetIds.Contains(engineMade.ChangeSetId!),
        $"The stage asks for the owner's changes only; got {reason.ToJson().ToJsonString()}.");
  }

  /// <summary>
  /// The jobs made for one reason while an earlier one of it had not ended are one work: the Activity lists it once,
  /// with its photos and how far its steps are, and opens exactly its photos.
  /// </summary>
  private static void TheJobsOfOneReasonAreOneWorkWithItsStepsAndPhotos()
  {
    var clock = Start;
    using var library = new DerivationLibrary(stories: true);
    var items = Enumerable.Range(0, 5).Select(index => library.AddLibraryItem(index)).ToArray();
    var requests = new EngineDerivationRequests(library.Intent.Path);
    var dispatcher = library.NewDispatcher(requests, () => clock);
    var photos = new EngineWorkPhotos(library.Intent.Path);
    var works = new EngineWork(library.Intent.Path, photos);
    Require(works.List(requests.Snapshot()).Count == 0, "Nothing runs, so there is no work.");
    requests.Request(EngineDerivationRequests.WorkoutStories, items.Take(3), EngineReason.ForImport("job_import", EngineDerivationRequests.WorkoutStories, workouts: 4));
    dispatcher.RunPass();
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    var first = dispatcher.RunPass().JobIds.Single();
    requests.Request(EngineDerivationRequests.WorkoutStories, items.Skip(3), EngineReason.ForImport("job_import", EngineDerivationRequests.WorkoutStories, workouts: 1));
    clock = clock.AddSeconds(1);
    dispatcher.RunPass();
    library.Scheduler.Tick();
    clock = clock.AddSeconds(1);
    var second = dispatcher.RunPass().JobIds.Single();
    var workId = Work(library, first)["workId"]!.GetValue<string>();
    Require(Work(library, second)["workId"]!.GetValue<string>() == workId, "A job made for the same reason while the first had not ended goes on with its work.");

    var listed = works.List(requests.Snapshot()).Single()!;
    Require(
        listed["workId"]!.GetValue<string>() == workId
          && Ids(listed["openJobIds"]).SequenceEqual(new[] { second })
          && listed["reasons"]!.AsArray().Single()!["counts"]!["workouts"]!.GetValue<int>() == 5
          && listed["progress"]!["done"]!.GetValue<long>() == 3 && listed["progress"]!["total"]!.GetValue<long>() == 5
          && listed["state"]!.GetValue<string>() == "queued",
        $"One line for the reason, with how many of its photos went through every step: each photo once, whatever its steps; got {listed.ToJsonString()}.");
    var detail = works.Detail(workId, requests.Snapshot(), library.Scheduler.WaitReasons())!;
    var steps = detail["steps"]!.AsArray().ToDictionary(step => step!["stageId"]!.GetValue<string>(), step => step!);
    Require(
        steps.Count == 2 && steps["summarize_days"]["done"]!.GetValue<long>() == 3 && steps["summarize_days"]["total"]!.GetValue<long>() == 5
          && steps["find_trips"]["state"]!.GetValue<string>() == "waiting",
        $"Each step says how many of the work's photos it has done; got {detail["steps"]!.ToJsonString()}.");
    Require(
        detail["photos"]!["count"]!.GetValue<int>() == 5 && !detail["photos"]!["wholeLibrary"]!.GetValue<bool>() && detail["completedAt"] is null,
        $"The work tells its photos and that it has not ended; got {detail.ToJsonString()}.");

    var ordinals = items.Select(item => library.Intent.Scalar<long>("SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", item))).Select(ordinal => (int)ordinal).ToArray();
    Require(photos.Of(workId) is { WholeLibrary: false, Photos: { } held } && held.ToArray().SequenceEqual(ordinals), "A library scope of the work holds exactly its photos.");

    library.Scheduler.Tick();
    dispatcher.RunPass();
    Require(works.List(requests.Snapshot()).Count == 0, "A work whose jobs ended leaves the list.");
    var finished = works.Detail(workId, requests.Snapshot(), library.Scheduler.WaitReasons())!;
    Require(finished["completedAt"] is not null && finished["state"]!.GetValue<string>() == "done", "Its details say it is done, and when it ended.");
  }

  /// <summary>
  /// The photos of a work are read once and kept: a job that joins the work adds its photos, and a photo merged into
  /// another is the one it joined.
  /// </summary>
  private static void TheWorksPhotosAreKeptAndGrowWithItsJobs()
  {
    using var library = new DerivationLibrary(stories: true);
    var items = Enumerable.Range(0, 4).Select(index => library.AddLibraryItem(index)).ToArray();
    int Ordinal(string item) => (int)library.Intent.Scalar<long>("SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", item));
    using (var connection = library.Intent.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at) VALUES ('minnex_item_merged_away', $item, '2026-10-01T12:00:00.000Z');";
      command.Parameters.AddWithValue("$item", items[3]);
      command.ExecuteNonQuery();
    }

    string Job(string workId, params string[] seeds)
    {
      using var document = JsonDocument.Parse(new JsonObject { [IntentDerivationDispatcher.WorkParameter] = new JsonObject { ["workId"] = workId, ["wholeLibrary"] = false } }.ToJsonString());
      return library.Jobs.Create(new PipelineJobCreationRequest(PipelineJobType.Enrichment, "Updating photos", new[] { SummarizeDays }, JobParams: document.RootElement.Clone(), SeedItems: seeds.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray())).JobId;
    }

    var photos = new EngineWorkPhotos(library.Intent.Path);
    Require(photos.Of("work_unknown") is null, "A work without jobs has no photos.");
    Job("work_kept", items[0], items[1]);
    var kept = photos.Of("work_kept")!.Photos!;
    Require(kept.ToArray().SequenceEqual(new[] { Ordinal(items[0]), Ordinal(items[1]) }), "The work's photos are its job's.");
    Require(ReferenceEquals(photos.Of("work_kept")!.Photos, kept), "A work whose jobs stay the same is not read again.");
    Job("work_kept", items[1], items[2], "minnex_item_merged_away");
    Require(photos.Of("work_kept")!.Photos!.ToArray().SequenceEqual(items.Select(Ordinal)), "A job that joins adds its photos, a merged-away photo as the one it joined.");
    Require(kept.ToArray().Length == 2, "What a read gave is never changed by a later one.");
    Require(new EngineWorkPhotos(library.Intent.Path).Of("work_kept")!.Photos!.ToArray().SequenceEqual(items.Select(Ordinal)), "A fresh read finds the same photos.");
  }

  /// <summary>
  /// A job of more photos than one write of its seeds takes is in the library, still being made, after its first write:
  /// a work read meanwhile has the photos written so far, and every photo of the job once it is made.
  /// </summary>
  private static void AWorkReadWhileItsJobIsMadeHasEveryPhotoOnceItIsMade()
  {
    const int Seeds = 12_000;
    using var library = new DerivationLibrary(stories: true);
    var items = library.AddLibraryItems(Seeds);
    var photos = new EngineWorkPhotos(library.Intent.Path);
    EngineWorkScope? whileMade = null;
    string? stateWhileMade = null;
    var jobs = library.JobsWithItemIds((jobId, subtaskId, index) =>
    {
      // The first seed of the second write: the first write is in the library, and the job is still being made.
      if (index == 5_000 && whileMade is null)
      {
        stateWhileMade = library.Intent.Scalar<string>("SELECT state FROM jobs WHERE id = $id;", ("$id", jobId));
        whileMade = photos.Of("work_made");
      }

      return PipelineItemIds.For(subtaskId, index);
    });
    using var document = JsonDocument.Parse(new JsonObject { [IntentDerivationDispatcher.WorkParameter] = new JsonObject { ["workId"] = "work_made", ["wholeLibrary"] = false } }.ToJsonString());
    jobs.Create(new PipelineJobCreationRequest(PipelineJobType.Enrichment, "Updating photos", new[] { SummarizeDays }, JobParams: document.RootElement.Clone(), SeedItems: items.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray()));
    Require(
        stateWhileMade == "creating" && whileMade is { WholeLibrary: false, Photos.Cardinality: 5_000 },
        $"A read while the job is made has the photos of its first write; got {stateWhileMade}, {whileMade?.Photos?.Cardinality}.");
    var made = photos.Of("work_made")!.Photos!;
    Require(made.Cardinality == Seeds, $"Once the job is made, the work has every photo of it; got {made.Cardinality}.");
    Require(ReferenceEquals(photos.Of("work_made")!.Photos, made), "A work whose jobs are made and stay the same is not read again.");
  }

  /// <summary>
  /// A change about the library runs in phases, each a job of one work, and what follows it for the photos of its
  /// people goes on with the same work: one line from the change to its end. Its steps work on one photo that stands
  /// for the library, so they say working or done, with no counts; the work lists only the photos of what follows.
  /// </summary>
  private static void AChangeAboutTheLibraryIsOneWorkOverItsPhasesAndItsFollowUp()
  {
    var clock = Start;
    using var library = new DerivationLibrary(stories: true, learning: true);
    var requests = new EngineDerivationRequests(library.Intent.Path);
    var dispatcher = library.NewDispatcher(requests, () => clock);
    var items = Enumerable.Range(0, 3).Select(index => library.AddLibraryItem(index)).ToArray();
    var bea = library.Intent.Run("people.create", new { name = "Bea" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    using (var connection = library.Intent.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($item, $person, 1);";
      command.Parameters.AddWithValue("$item", items[1]);
      command.Parameters.AddWithValue("$person", bea);
      command.ExecuteNonQuery();
    }

    for (var round = 0; round < 6; round++)
    {
      dispatcher.RunPass();
      library.Scheduler.Tick();
      clock = clock.AddSeconds(1);
    }

    dispatcher.RunPass();
    var born = library.Intent.Run("people.update", new { born = "1990-03-05" }, new[] { bea }, surface: "person_page");
    var pass = dispatcher.RunPass();
    var learning = pass.JobIds.Single();
    var work = Work(library, learning);
    var workId = work["workId"]!.GetValue<string>();
    Require(
        work["wholeLibrary"]!.GetValue<bool>() && work["reasons"]![0]!["kind"]!.GetValue<string>() == "change"
          && work["reasons"]![0]!["topic"]!.GetValue<string>() == "people.update"
          && work["reasons"]![0]!["refs"]!["changeSetIds"]![0]!.GetValue<string>() == born.ChangeSetId
          && work["reasons"]![0]!["refs"]!["personIds"]![0]!.GetValue<string>() == bea,
        $"The change's job says which change and which person, by id; got {work.ToJsonString()}.");
    Require(!library.Intent.Scalar<string>("SELECT job_params FROM jobs WHERE id = $id;", ("$id", learning)).Contains("Bea", StringComparison.Ordinal), "It never tells the person's name.");
    var photos = new EngineWorkPhotos(library.Intent.Path);
    var works = new EngineWork(library.Intent.Path, photos);
    var detail = works.Detail(workId, requests.Snapshot(), library.Scheduler.WaitReasons())!;
    Require(
        detail["steps"]!.AsArray().Select(step => $"{step!["stageId"]}:{step["state"]}:{step["done"]?.ToJsonString() ?? "-"}").SequenceEqual(new[] { "learn_people:waiting:-", "summarize_days:waiting:-" })
          && detail["photos"]!["wholeLibrary"]!.GetValue<bool>() && detail["photos"]!["count"] is null && detail["progress"] is null,
        $"The phase to come is a step that waits, and steps over the library have no counts; got {detail.ToJsonString()}.");
    Require(photos.Of(workId) is { WholeLibrary: true, Photos: null }, "A work over the whole library has no photos for a library scope.");

    library.Scheduler.Tick();
    var phase = dispatcher.RunPass();
    var days = library.Intent.Scalar<string>("SELECT id FROM jobs WHERE id NOT IN ($a) AND json_extract(job_params, '$.work.workId') = $work;", ("$a", learning), ("$work", workId));
    Require(days is not null && library.Intent.Rows("SELECT stage_id FROM job_subtasks WHERE job_id = $id;", ("$id", days)).SequenceEqual(new[] { "summarize_days" }), $"The next phase is a job of the same work; got {phase}.");
    var both = works.List(requests.Snapshot()).Single()!;
    Require(both["workId"]!.GetValue<string>() == workId && Ids(both["openJobIds"]).SequenceEqual(new[] { days }), $"Both phases are one line; got {both.ToJsonString()}.");

    library.Scheduler.Tick();
    dispatcher.RunPass();
    Require(requests.Snapshot().Single().WorkId == workId, "What follows for the person's photos goes on with the change's work.");
    Require(
        library.Intent.Scalar<string>("SELECT state FROM intent_derivation_runs WHERE change_set_id = $id;", ("$id", born.ChangeSetId)) == "done"
          && library.Intent.Scalar<long>("SELECT COUNT(*) FROM engine_requests WHERE job_id IS NULL;") == 1,
        "What follows is kept in the library with the end of the change's run.");
    var between = works.Detail(workId, requests.Snapshot(), library.Scheduler.WaitReasons())!;
    Require(
        between["state"]!.GetValue<string>() == "queued" && !between["wholeLibrary"]!.GetValue<bool>()
          && between["photos"]!["count"] is null && !between["photos"]!["wholeLibrary"]!.GetValue<bool>() && between["waiting"]!["items"]!.GetValue<int>() == 1,
        $"Between its phases the work waits for the photo of what follows, and never says it works on no photos; got {between.ToJsonString()}.");
    clock = clock.AddSeconds(1);
    var followUp = dispatcher.RunPass().JobIds.Single();
    var followed = Work(library, followUp);
    Require(
        followed["workId"]!.GetValue<string>() == workId
          && followed["reasons"]![0]!["refs"]!["changeSetIds"]![0]!.GetValue<string>() == born.ChangeSetId
          && Ids(followed["reasons"]![0]!["refs"]!["personIds"]).SequenceEqual(new[] { bea }),
        $"The follow-up's job names the change and its person; got {followed.ToJsonString()}.");
    var ordinal = (int)library.Intent.Scalar<long>("SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", items[1]));
    Require(
        photos.Of(workId) is { WholeLibrary: true, Photos: { } held } && held.ToArray().SequenceEqual(new[] { ordinal })
          && works.Detail(workId, requests.Snapshot(), library.Scheduler.WaitReasons())!["photos"]!["count"]!.GetValue<int>() == 1,
        "The work's photos are those of what follows for the person, never those of the library.");
  }

  /// <summary>
  /// A change about the library makes its days in a job over the photos of the days whose captions read it: while the
  /// people are learnt over the library the work says it works on the whole library, and once that phase ended it counts
  /// the photos of the days it makes, never the whole library again.
  /// </summary>
  private static void AChangeAboutTheLibraryCountsThePhotosOfTheDaysItReaches()
  {
    var clock = Start;
    using var library = new DerivationLibrary(stories: true, learning: true);
    var requests = new EngineDerivationRequests(library.Intent.Path);
    var dispatcher = library.NewDispatcher(requests, () => clock);
    var items = Enumerable.Range(0, 3).Select(index => library.AddLibraryItem(index)).ToArray();
    var bea = library.Intent.Run("people.create", new { name = "Bea" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    for (var round = 0; round < 6; round++)
    {
      dispatcher.RunPass();
      library.Scheduler.Tick();
      clock = clock.AddSeconds(1);
    }

    dispatcher.RunPass();
    library.ChangedDayPhotos = () => new[] { items[0], items[2] };
    library.Intent.Run("people.update", new { born = "1990-03-05" }, new[] { bea }, surface: "person_page");
    var learning = dispatcher.RunPass().JobIds.Single();
    var works = new EngineWork(library.Intent.Path, new EngineWorkPhotos(library.Intent.Path));
    var listed = works.List(requests.Snapshot()).Single()!;
    Require(listed["wholeLibrary"]!.GetValue<bool>() && listed["progress"] is null, $"While the people are learnt over the library, the work says so; got {listed.ToJsonString()}.");

    library.Scheduler.Tick();
    dispatcher.RunPass();
    var workId = Work(library, learning)["workId"]!.GetValue<string>();
    var days = library.Intent.Scalar<string>("SELECT id FROM jobs WHERE id <> $a AND json_extract(job_params, '$.work.workId') = $work;", ("$a", learning), ("$work", workId))!;
    Require(
        library.Intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id ORDER BY minnex_item_id;", ("$id", days)).SequenceEqual(new[] { items[0], items[2] }.Order(StringComparer.Ordinal))
          && !Work(library, days)["wholeLibrary"]!.GetValue<bool>() && !Work(library, days)["marker"]!.GetValue<bool>() && Work(library, days)["changedDays"]!.GetValue<bool>(),
        "The days are made in a job over the photos of the days that read the change, which stand for their days.");
    listed = works.List(requests.Snapshot()).Single()!;
    Require(
        !listed["wholeLibrary"]!.GetValue<bool>() && listed["progress"]!["done"]!.GetValue<long>() == 0 && listed["progress"]!["total"]!.GetValue<long>() == 2,
        $"Then the work counts the photos of those days; got {listed.ToJsonString()}.");
  }

  /// <summary>
  /// A change about the library whose phase works on every photo counts them like any job, so the Activity tells how
  /// far it is, while its phase seeded with one photo that stands for the library says working or done; the work lists
  /// no photos. Its reasons name each setting the owner changed by its key, with whether it is on now.
  /// </summary>
  private static void AChangeAboutTheLibraryCountsItsPhaseOverEveryPhoto()
  {
    var clock = Start;
    using var library = new DerivationLibrary(stories: true);
    var requests = new EngineDerivationRequests(library.Intent.Path);
    var dispatcher = library.NewDispatcher(requests, () => clock);
    var items = Enumerable.Range(0, 3).Select(index => library.AddLibraryItem(index)).ToArray();
    var weather = library.Intent.Run("settings.set", new { key = IntentSettings.Weather, value = true }, surface: "settings");
    var holidays = library.Intent.Run("settings.set", new { key = IntentSettings.SchoolHolidays, value = false }, surface: "settings");
    var everyPhoto = dispatcher.RunPass().JobIds.Single();
    var work = Work(library, everyPhoto);
    var workId = work["workId"]!.GetValue<string>();
    var reasons = work["reasons"]!.AsArray().Select(reason => (
        Setting: reason!["setting"]!["key"]!.GetValue<string>(),
        On: reason["setting"]!["on"]!.GetValue<bool>(),
        Change: reason["refs"]!["changeSetIds"]!.AsArray().Single()!.GetValue<string>())).ToArray();
    Require(
        work["wholeLibrary"]!.GetValue<bool>() && !work["marker"]!.GetValue<bool>()
          && reasons.SequenceEqual(new[] { (IntentSettings.Weather, true, weather.ChangeSetId!), (IntentSettings.SchoolHolidays, false, holidays.ChangeSetId!) }),
        $"The job over every photo counts them, and says which setting each change set, by its key; got {work.ToJsonString()}.");
    Require(
        library.Intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id ORDER BY minnex_item_id;", ("$id", everyPhoto)).SequenceEqual(items),
        "The phase that works photo by photo is seeded with every photo.");

    var photos = new EngineWorkPhotos(library.Intent.Path);
    var works = new EngineWork(library.Intent.Path, photos);
    string Step(JsonNode? step) => $"{step!["stageId"]}:{step["state"]}:{step["done"]?.ToJsonString() ?? "-"}/{step["total"]?.ToJsonString() ?? "-"}";
    var listed = works.List(requests.Snapshot()).Single()!;
    var detail = works.Detail(workId, requests.Snapshot(), library.Scheduler.WaitReasons())!;
    Require(
        listed["progress"]!["done"]!.GetValue<long>() == 0 && listed["progress"]!["total"]!.GetValue<long>() == 3
          && detail["steps"]!.AsArray().Select(Step).SequenceEqual(new[] { "fetch_weather:waiting:0/3", "summarize_days:waiting:-/-" })
          && detail["photos"]!["wholeLibrary"]!.GetValue<bool>() && detail["photos"]!["count"] is null,
        $"The phase over every photo says how many it has done, and the work lists none; got {detail.ToJsonString()}.");

    library.Scheduler.Tick();
    dispatcher.RunPass();
    var days = library.Intent.Scalar<string>("SELECT id FROM jobs WHERE id <> $a AND json_extract(job_params, '$.work.workId') = $work;", ("$a", everyPhoto), ("$work", workId));
    Require(Work(library, days)["marker"]!.GetValue<bool>(), "The days are made in a job seeded with one photo that stands for the library.");
    listed = works.List(requests.Snapshot()).Single()!;
    detail = works.Detail(workId, requests.Snapshot(), library.Scheduler.WaitReasons())!;
    Require(
        Ids(listed["openJobIds"]).SequenceEqual(new[] { days })
          && listed["progress"]!["done"]!.GetValue<long>() == 3 && listed["progress"]!["total"]!.GetValue<long>() == 3
          && detail["steps"]!.AsArray().Select(Step).SequenceEqual(new[] { "fetch_weather:done:3/3", "summarize_days:waiting:-/-" }),
        $"The steps keep their counts while the next phase works without; got {detail.ToJsonString()}.");
    Require(photos.Of(workId) is { WholeLibrary: true, Photos: null }, "A work over the whole library has no photos of its own.");
  }

  /// <summary>
  /// The cost a request adds to a stage's commit: one row with the ids as JSON, written in the commit's transaction.
  /// Measured on commits like a lane's (300 rows), with and without a request for their 300 photos, and once for
  /// 100,000 photos (a check at startup).
  /// </summary>
  private static void ARequestInAStageCommitCostsLittle()
  {
    using var library = new IntentTestLibrary();
    var requests = new EngineDerivationRequests(library.Path);
    using var connection = PipelineSqlite.OpenReadWrite(library.Path);
    using (var create = connection.CreateCommand())
    {
      create.CommandText = "CREATE TABLE stage_rows (id TEXT PRIMARY KEY, value TEXT NOT NULL);";
      create.ExecuteNonQuery();
    }

    var reason = EngineReason.ForImport("job_import", EngineDerivationRequests.NeighbourPlaces);
    var without = new List<double>();
    var with = new List<double>();
    for (var round = 0; round < 400; round++)
    {
      var ids = Enumerable.Range(0, 300).Select(index => string.Create(CultureInfo.InvariantCulture, $"minnex_item_{round:D4}_{index:D4}")).ToArray();
      var request = round % 2 == 1;
      var clock = Stopwatch.StartNew();
      using (var transaction = connection.BeginTransaction(deferred: false))
      using (var command = connection.CreateCommand())
      {
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO stage_rows (id, value) VALUES ($id, 'done') ON CONFLICT (id) DO UPDATE SET value = excluded.value;";
        var id = command.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
        foreach (var item in ids)
        {
          id.Value = item;
          command.ExecuteNonQuery();
        }

        if (request)
        {
          requests.Save(command, EngineDerivationRequests.NeighbourPlaces, ids, reason);
        }

        transaction.Commit();
      }

      (request ? with : without).Add(clock.Elapsed.TotalMilliseconds);
    }

    var large = Enumerable.Range(0, 100_000).Select(index => string.Create(CultureInfo.InvariantCulture, $"minnex_item_{index:D8}")).ToArray();
    var once = Stopwatch.StartNew();
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      requests.Save(command, EngineDerivationRequests.StoryRules, large, MergedPhotos);
      transaction.Commit();
    }

    var largeMs = once.Elapsed.TotalMilliseconds;
    double Median(List<double> values) => values.Order().ElementAt(values.Count / 2);
    double P95(List<double> values) => values.Order().ElementAt((int)Math.Ceiling(values.Count * 0.95) - 1);
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"Engine requests: a 300-row commit p50 {Median(without):F2} ms, p95 {P95(without):F2} ms; with a request for its 300 photos p50 {Median(with):F2} ms, p95 {P95(with):F2} ms; a request for 100,000 photos {largeMs:F1} ms."));
    Require(Median(with) - Median(without) < 2, "A request adds little to a stage's commit.");
  }

  /// <summary>
  /// A work of many jobs (an import that kept finding copies makes a job of them every few seconds) is read about as
  /// quickly and as small as a short one: the list sums its jobs in the library and tells a few ids of each reason with
  /// how many there are, and the jobs that ended and the work's photos are read once and kept. Measured on a work of
  /// 3,000 jobs of six stages over 72,000 photos, the size of the owner's library.
  /// </summary>
  private static void AWorkOfManyJobsIsReadQuicklyAndSmall()
  {
    const int JobCount = 3000;
    const int PhotosPerJob = 24;
    const string WorkId = "work_many";
    using var library = new DerivationLibrary(stories: true);
    var items = library.AddLibraryItems((JobCount + 1) * PhotosPerJob);
    var stages = new[] { FuseMetadata, PlaceInTime, FetchWeather, SummarizeDays, FindTrips, AssessSensitivity };
    var jobs = library.Jobs;
    string Job(int index)
    {
      var changes = Enumerable.Range(0, 3).Select(change => string.Create(CultureInfo.InvariantCulture, $"change_set_{index:D4}_{change}")).ToArray();
      var reason = EngineReason.ForChanges("minnexItems.merge", IntentActor.Engine, changes, Array.Empty<string>(), PhotosPerJob);
      var parameters = new JsonObject
      {
        [IntentDerivationDispatcher.JobParameter] = new JsonObject { ["changeSetIds"] = new JsonArray(changes.Select(id => (JsonNode?)id).ToArray()), ["derivations"] = new JsonArray("effective_time"), ["wholeLibrary"] = false },
        [IntentDerivationDispatcher.WorkParameter] = new JsonObject { ["workId"] = WorkId, ["wholeLibrary"] = false, ["reasons"] = new JsonArray(reason.ToJson()) },
      };
      using var document = JsonDocument.Parse(parameters.ToJsonString());
      return jobs.Create(new PipelineJobCreationRequest(
          PipelineJobType.Enrichment,
          "Updating 240 photos after finding copies",
          stages,
          JobParams: document.RootElement.Clone(),
          SeedItems: items.Skip(index * PhotosPerJob).Take(PhotosPerJob).Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray())).JobId;
    }

    var jobIds = Enumerable.Range(0, JobCount).Select(Job).ToArray();
    using (var connection = library.Intent.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          UPDATE job_subtasks SET state = 'completed', completed_items = total_items WHERE job_id IN (SELECT value FROM json_each($ended));
          UPDATE jobs SET state = 'completed', completed_items = total_items, started_at = created_at, completed_at = created_at WHERE id IN (SELECT value FROM json_each($ended));
          """;
      command.Parameters.AddWithValue("$ended", JsonSerializer.Serialize(jobIds.Take(JobCount - 2)));
      command.ExecuteNonQuery();
    }

    double Median(Action read)
    {
      var times = new List<double>();
      for (var round = 0; round < 15; round++)
      {
        var clock = Stopwatch.StartNew();
        read();
        times.Add(clock.Elapsed.TotalMilliseconds);
      }

      return times.Order().ElementAt(times.Count / 2);
    }

    var requests = new EngineDerivationRequests(library.Intent.Path);
    var photos = new EngineWorkPhotos(library.Intent.Path);
    var works = new EngineWork(library.Intent.Path, photos);
    var first = Stopwatch.StartNew();
    var listed = works.List(requests.Snapshot()).Single()!;
    var firstListMs = first.Elapsed.TotalMilliseconds;
    var listMs = Median(() => listed = works.List(requests.Snapshot()).Single()!);
    var reason = listed["reasons"]!.AsArray().Single()!;
    Require(
        listed["openJobIds"]!.AsArray().Count == 2
          && listed["progress"]!["total"]!.GetValue<long>() == JobCount * PhotosPerJob
          && listed["progress"]!["done"]!.GetValue<long>() == (JobCount - 2) * PhotosPerJob
          && reason["counts"]!["changes"]!.GetValue<int>() == JobCount * 3
          && Ids(reason["refs"]!["changeSetIds"]).SequenceEqual(Enumerable.Range(0, EngineWork.ListedIds).Select(index => string.Create(CultureInfo.InvariantCulture, $"change_set_{JobCount - 1 - (index / 3):D4}_{2 - (index % 3)}"))),
        $"The line counts every job and change, and lists the newest changes; got {listed.ToJsonString()}.");
    var detailBytes = 0;
    var firstDetail = Stopwatch.StartNew();
    works.Detail(WorkId, requests.Snapshot(), NoWaits);
    var firstDetailMs = firstDetail.Elapsed.TotalMilliseconds;
    var detailMs = Median(() => detailBytes = works.Detail(WorkId, requests.Snapshot(), NoWaits)!.ToJsonString().Length);
    var detail = works.Detail(WorkId, requests.Snapshot(), NoWaits)!;
    Require(
        detail["photos"]!["count"]!.GetValue<int>() == JobCount * PhotosPerJob
          && detail["steps"]!.AsArray().Count == stages.Length && detail["reasons"]![0]!["refs"]!["changeSetIds"]!.AsArray().Count == Math.Min(JobCount * 3, EngineWork.DetailIds),
        "The details tell every photo and step, and the changes as far as one read of them takes.");

    // A job joins and one ends: the next reads take in those two only.
    var joined = Job(JobCount);
    using (var connection = library.Intent.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          UPDATE job_subtasks SET state = 'completed', completed_items = total_items WHERE job_id = $ended;
          UPDATE jobs SET state = 'completed', completed_items = total_items, started_at = created_at, completed_at = created_at WHERE id = $ended;
          """;
      command.Parameters.AddWithValue("$ended", jobIds[^2]);
      command.ExecuteNonQuery();
    }

    var grown = Stopwatch.StartNew();
    listed = works.List(requests.Snapshot()).Single()!;
    var grownListMs = grown.Elapsed.TotalMilliseconds;
    Require(
        Ids(listed["openJobIds"]).SequenceEqual(new[] { jobIds[^1], joined })
          && listed["progress"]!["total"]!.GetValue<long>() == (JobCount + 1) * PhotosPerJob
          && listed["progress"]!["done"]!.GetValue<long>() == (JobCount - 1) * PhotosPerJob
          && listed["reasons"]![0]!["counts"]!["changes"]!.GetValue<int>() == (JobCount + 1) * 3,
        $"A read takes in the job that joined and the one that ended; got {listed.ToJsonString()}.");
    var scope = Stopwatch.StartNew();
    var all = photos.Of(WorkId)!.Photos!;
    var grownScopeMs = scope.Elapsed.TotalMilliseconds;
    var keptScopeMs = Median(() => photos.Of(WorkId));
    Require(all.Cardinality == (JobCount + 1) * PhotosPerJob, "A job that joins adds its photos.");
    var listBytes = listed.ToJsonString().Length;
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"Work of {JobCount:N0} jobs over {JobCount * PhotosPerJob:N0} photos: list {listMs:F2} ms ({firstListMs:F1} ms the first time, {grownListMs:F1} ms after a job joined and one ended), {listBytes:N0} bytes; details {detailMs:F2} ms ({firstDetailMs:F1} ms the first time), {detailBytes:N0} bytes; its photos for a library scope {keptScopeMs:F2} ms ({grownScopeMs:F1} ms after a job joined)."));
    Require(listBytes < 4_000, $"A long work stays small; got {listBytes} bytes.");
    if (TestWait.EnforceLatencyBudgets)
    {
      Require(listMs < 10 && detailMs < 25 && keptScopeMs < 5, $"A long work is read quickly; list {listMs:F2} ms, detail {detailMs:F2} ms, scope {keptScopeMs:F2} ms.");
    }
    else
    {
      Require(listMs < TestWait.Limit.TotalMilliseconds && detailMs < TestWait.Limit.TotalMilliseconds && keptScopeMs < TestWait.Limit.TotalMilliseconds, "A long work read stays within the hang guard.");
    }
  }

  /// <summary>
  /// A list of more works than are kept besides it keeps every one of them added up, so the next list reads only each
  /// work's new jobs and those that had not ended, and never again all the jobs of each work.
  /// </summary>
  private static void AListOfManyWorksKeepsEveryOneAddedUp()
  {
    const int WorkCount = 40;
    using var library = new DerivationLibrary(stories: true);
    var items = library.AddLibraryItems(WorkCount);
    string Job(int work)
    {
      var parameters = new JsonObject { [IntentDerivationDispatcher.WorkParameter] = new JsonObject { ["workId"] = string.Create(CultureInfo.InvariantCulture, $"work_{work:D2}"), ["wholeLibrary"] = false } };
      using var document = JsonDocument.Parse(parameters.ToJsonString());
      return library.Jobs.Create(new PipelineJobCreationRequest(PipelineJobType.Enrichment, "Updating photos", new[] { SummarizeDays }, JobParams: document.RootElement.Clone(), SeedItems: new[] { new PipelineSeedItem(MinnexItemId: items[work]) })).JobId;
    }

    void Execute(string sql, IEnumerable<string> jobIds)
    {
      using var connection = library.Intent.Open();
      using var command = connection.CreateCommand();
      command.CommandText = sql;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(jobIds));
      command.ExecuteNonQuery();
    }

    // Each work has a job that ended and one that has not.
    var ended = Enumerable.Range(0, WorkCount).Select(Job).ToArray();
    for (var work = 0; work < WorkCount; work++)
    {
      Job(work);
    }

    Execute("UPDATE jobs SET state = 'completed', completed_items = total_items WHERE id IN (SELECT value FROM json_each($ids));", ended);
    var works = Works(library);
    long Done(JsonArray list) => list.Sum(work => work!["progress"]!["done"]!.GetValue<long>());
    var first = works.List(Array.Empty<EngineRequestPending>());
    Require(first.Count == WorkCount && Done(first) == WorkCount, $"Every work is listed with the photo its ended job did; got {first.Count} works, {Done(first)} photos done.");

    // A job that ended never changes, so a work kept added up does not read it again: were one read again, it would show.
    Execute("UPDATE jobs SET completed_items = 0 WHERE id IN (SELECT value FROM json_each($ids));", ended);
    Require(Done(works.List(Array.Empty<EngineRequestPending>())) == WorkCount, "Every work of the list was kept added up: none was read again from all of its jobs.");
    Require(Done(Works(library).List(Array.Empty<EngineRequestPending>())) == 0, "A read afresh adds up the jobs as they are.");
  }

  /// <summary>
  /// PauseAllJobs holds background derivation dispatch until resumed, and a paused engine-request job keeps gathering
  /// instead of spawning a duplicate running job under the same work.
  /// </summary>
  private static void PauseAllHoldsDerivationsAndPausedJobsKeepGatheringUntilResumed()
  {
    var clock = Start;
    using var library = new DerivationLibrary(stories: true);
    var items = Enumerable.Range(0, 2).Select(index => library.AddLibraryItem(index)).ToArray();
    var intentItem = library.Intent.AddItem();
    var requests = new EngineDerivationRequests(library.Intent.Path);
    var dispatcher = library.NewDispatcher(requests, () => clock);

    // 1. Dispatch an initial engine-request job.
    requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { items[0] }, MergedPhotos);
    dispatcher.RunPass();
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    var first = dispatcher.RunPass();
    Require(first.JobIds.Count == 1, $"Initial request should create 1 job; got {first}.");
    var job1 = first.JobIds[0];

    // 2. Pause all sets IsAllPaused and pauses job1; neither new user intent writes nor engine requests spawn jobs while held.
    var paused = library.Scheduler.PauseAllJobs();
    Require(library.Scheduler.IsAllPaused, "PauseAllJobs should set IsAllPaused.");
    Require(paused.PausedJobIds.SequenceEqual(new[] { job1 }, StringComparer.Ordinal), $"Expected [{job1}] paused; got [{string.Join(", ", paused.PausedJobIds)}].");

    library.Intent.Run("setCaptureTime", new { at = "2024-05-17T10:00:00" }, new[] { intentItem });
    requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { items[1] }, MergedPhotos);
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    var held = dispatcher.RunPass();
    Require(held.ChangeSets == 0 && held.JobIds.Count == 0, $"While IsAllPaused is true, dispatcher must spawn 0 jobs; got {held}.");

    // 3. Even if IsAllPaused is cleared while job1 remains paused, Gathering() holds back duplicate engine requests for job1's key.
    library.Scheduler.ClearAllPaused();
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    var whileJob1Paused = dispatcher.RunPass();
    Require(whileJob1Paused.ChangeSets == 1 && whileJob1Paused.JobIds.Count == 1, $"User change on unrelated item dispatches while job1's key stays gathered; got {whileJob1Paused}.");
    var job2 = whileJob1Paused.JobIds[0];
    Require(requests.AnyPending, "Engine request for paused job1's derivation key must remain pending rather than spawning a duplicate running job.");

    // 4. Pause all pauses job2, then ResumeAllJobs resumes both job1 and job2 and clears IsAllPaused.
    var paused2 = library.Scheduler.PauseAllJobs();
    Require(paused2.PausedJobIds.SequenceEqual(new[] { job2 }, StringComparer.Ordinal), $"Expected [{job2}] paused; got [{string.Join(", ", paused2.PausedJobIds)}].");
    var resumed = library.Scheduler.ResumeAllJobs();
    Require(!library.Scheduler.IsAllPaused, "ResumeAllJobs must clear IsAllPaused.");
    Require(resumed.ResumedJobIds.Order(StringComparer.Ordinal).SequenceEqual(new[] { job1, job2 }.Order(StringComparer.Ordinal), StringComparer.Ordinal),
        $"Expected both paused jobs resumed; got [{string.Join(", ", resumed.ResumedJobIds)}].");

    // 5. Once job1 completes, the held engine request for items[1] dispatches cleanly.
    library.Scheduler.Tick();
    dispatcher.RunPass();
    clock += IntentDerivationDispatcher.EngineRequestGathering;
    var afterComplete = dispatcher.RunPass();
    Require(afterComplete.JobIds.Count == 1, $"After job1 finishes, the waiting request should dispatch; got {afterComplete}.");
  }

  /// <summary>
  /// When earlier jobs of a work have completed and a new pending batch arrives for the same work,
  /// Detail transitions the stages needed by the pending batch from done to waiting instead of
  /// leaving every step as done while the work is queued.
  /// </summary>
  private static void AQueuedNextBatchTransitionsEarlierDoneStepsToWaiting()
  {
    const string WorkId = "work_multi_batch";
    using var library = new DerivationLibrary(stories: true);
    var items = library.AddLibraryItems(3);
    var reason = EngineReason.ForRules(EngineDerivationRequests.DaysAndTrips, "merged_photos", FusionStore.RepairVersion);
    var parameters = new JsonObject
    {
      [IntentDerivationDispatcher.WorkParameter] = new JsonObject
      {
        ["workId"] = WorkId,
        ["wholeLibrary"] = false,
        ["reasons"] = new JsonArray(reason.ToJson()),
      },
    };
    using var document = JsonDocument.Parse(parameters.ToJsonString());
    var jobId = library.Jobs.Create(new PipelineJobCreationRequest(
        PipelineJobType.Enrichment,
        "Updating days and trips",
        new[] { SummarizeDays, FindTrips },
        JobParams: document.RootElement.Clone(),
        SeedItems: items.Take(2).Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray())).JobId;

    using (var connection = library.Intent.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          UPDATE job_subtasks SET state = 'completed', completed_items = total_items WHERE job_id = $job;
          UPDATE jobs SET state = 'completed', completed_items = total_items, started_at = created_at, completed_at = created_at WHERE id = $job;
          """;
      command.Parameters.AddWithValue("$job", jobId);
      command.ExecuteNonQuery();
    }

    var pending = new[]
    {
      new EngineRequestPending(EngineDerivationRequests.DaysAndTrips, reason, WholeLibrary: false, Items: 1, WorkId: WorkId, Waiting: null),
    };
    var detail = Works(library).Detail(WorkId, pending, NoWaits)!;
    Require(detail["state"]!.GetValue<string>() == "queued", $"Expected queued state while next batch waits; got {detail["state"]}.");
    Require(detail["completedAt"] is null, "A work with a queued next batch must not report completedAt.");
    var steps = detail["steps"]!.AsArray().OfType<JsonObject>().ToArray();
    Require(steps.Length == 2, $"Stages must not be duplicated when transitioning to waiting; got {steps.Length}.");
    foreach (var stageId in new[] { SummarizeDays.Value, FindTrips.Value })
    {
      var step = steps.Single(entry => entry["stageId"]!.GetValue<string>() == stageId);
      Require(
          step["state"]!.GetValue<string>() == "waiting"
              && step["done"]!.GetValue<long>() == 2
              && step["total"]!.GetValue<long>() == 2,
          $"Stage {stageId} should transition from done to waiting while keeping completed batch counts; got {step.ToJsonString()}.");
    }
  }

  /// <summary>No step of the library's jobs waits: the jobs of the benchmark were written, not run.</summary>
  private static readonly IReadOnlyDictionary<string, string> NoWaits = new Dictionary<string, string>();

  /// <summary>The background work of the library, read afresh.</summary>
  private static EngineWork Works(DerivationLibrary library) => new(library.Intent.Path, new EngineWorkPhotos(library.Intent.Path));

  /// <summary>The work a job's parameters tell.</summary>
  private static JsonObject Work(DerivationLibrary library, string jobId) =>
      JsonNode.Parse(library.Intent.Scalar<string>("SELECT json_extract(job_params, '$.work') FROM jobs WHERE id = $id;", ("$id", jobId)))!.AsObject();

  private static IReadOnlyList<string> Ids(JsonNode? node) => node is JsonArray array ? array.Select(id => id!.GetValue<string>()).ToArray() : Array.Empty<string>();
}
