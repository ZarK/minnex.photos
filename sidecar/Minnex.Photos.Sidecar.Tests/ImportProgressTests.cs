using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

/// <summary>
/// The import digest and arrival feed of the Incoming view, over a job whose identity records,
/// item rows, resolutions, provenance and evidence are written the way the stages write them.
/// </summary>
internal static class ImportProgressTests
{
  internal const string JobId = "job_incoming";

  public static void Run()
  {
    TheDigestCountsTheJobsFilesFromItsRowsAndResolvedValues();
    ReadRatesUseTheLastTwentySecondsOfTheRunningJob();
    ArrivalsAreAssessedItemsThatShowNowInFeedOrder();
    ThePreviewStageNumbersEachItemInItsJobsFeed();
    DeviceLabelsFollowTheMakerAndModelRules();
    PhotosThatNeverArriveAndHiddenNamesAreNotTold();
    TheDigestsOfAsManyImportsAsAPageAsksForAreKeptAndNotWorkedOutAgainAtEveryRead();
    AnImportThatEndedIsWorkedOutAgainOnlyWhenSomethingMovedAndKeepsTheSameDigest();
    ADigestIsOnlySentAgainWhenItWasMadeAgain();
    TheSummaryTellsWhereAnImportStandsWithoutItsPhotosOrPeople();
    TheNewestImportsOfPhotoFoldersAreListedWithTheirSummaryAndOwnJobs();
    AnImportBeingUndoneSaysSoAndOneUndoneSaysWhatItTookOutAndWhen();
    OnlyTheImportsNamedAreListedAndOneThatCannotBeReadIsLeftOut();
    ABurstOfChangesWorksAnImportThatEndedOutAgainOnceAMinuteAndKeepsItsFactsForAWhile();
    WhatTheEngineLearnedOfThePeopleAndJobsThatEndedWorkAnImportThatEndedOutAgain();
    FilesBelowAFolderThatCannotBeReachedAreNotLookedFor();
    TheJobsAreFoundBySourceJobThroughAnIndex();
    OnlyTheFirstFailedFilesOfAStepAreLookedForOnDisk();
    TheWorkoutsOfAnImportAreTotalledWithoutTheirRoutesAndTheNewestAreDrawn();
    TheWeatherFromEarlierLookupsCountsThePhotosTheCacheSettledAlsoWhenTheImportWentOnInAJobOfItsOwn();
    TheDigestListsTheSkippedFilesByKind();
    AWatchScanDigestLabelsWatchScanAndKeepsItsOwnWork();
    AStoredDigestWithANewContinuationAnswersAtOnceAndRefreshesBehindIt();
    UncachedDigestWithBackgroundRefreshReturnsFastHeaderWithComputingTrue();
    Console.WriteLine("Import progress tests passed.");
  }

  private static void TheDigestListsTheSkippedFilesByKind()
  {
    using var library = new IncomingLibrary();
    library.Execute($"""
        INSERT INTO subtask_counts (subtask_id, counter, label, total) VALUES
            ('subtask_discovery_{JobId}', 'in_skipped_folders', '', 4),
            ('subtask_discovery_{JobId}', 'companion_sidecars', '', 19),
            ('subtask_discovery_{JobId}', 'not_media_files', '', 2),
            ('subtask_discovery_{JobId}', 'not_media_bytes', '', 2048),
            ('subtask_discovery_{JobId}', 'hidden_files', '', 3),
            ('subtask_discovery_{JobId}', 'hidden_bytes', '', 512),
            ('subtask_discovery_{JobId}', 'skipped_files', 'txt', 12),
            ('subtask_discovery_{JobId}', 'skipped_bytes', 'txt', 40100),
            ('subtask_discovery_{JobId}', 'skipped_files', '.', 3),
            ('subtask_discovery_{JobId}', 'skipped_bytes', '.', 8113),
            ('subtask_discovery_{JobId}', 'skipped_files', 'pdf', 3),
            ('subtask_discovery_{JobId}', 'skipped_bytes', 'pdf', 9000),
            ('subtask_discovery_{JobId}', 'skipped_files', 'doc', 3),
            ('subtask_discovery_{JobId}', 'skipped_bytes', 'doc', 8113),
            ('subtask_discovery_{JobId}', 'skipped_files', 'empty', 1);
        """);

    var digest = library.Service().Tallies(JobId)!;
    Require(digest["skipped"]!.GetValue<long>() == 22, $"skipped sums skipped_files over every kind; got {digest["skipped"]}.");
    var skippedFiles = digest["skippedFiles"]!.AsObject();
    Require(skippedFiles["files"]!.GetValue<long>() == 22, $"skippedFiles.files should be 22; got {skippedFiles["files"]}.");
    Require(skippedFiles["bytes"]!.GetValue<long>() == 65326, $"skippedFiles.bytes should be 65326; got {skippedFiles["bytes"]}.");
    Require(skippedFiles["companionSidecars"]!.GetValue<long>() == 19, $"skippedFiles.companionSidecars should be 19; got {skippedFiles["companionSidecars"]}.");
    Require(skippedFiles["notMedia"]!["count"]!.GetValue<long>() == 2 && skippedFiles["notMedia"]!["bytes"]!.GetValue<long>() == 2048,
        $"skippedFiles.notMedia should report count=2 and bytes=2048; got {skippedFiles["notMedia"]}.");
    Require(skippedFiles["hiddenFiles"]!["count"]!.GetValue<long>() == 3 && skippedFiles["hiddenFiles"]!["bytes"]!.GetValue<long>() == 512,
        $"skippedFiles.hiddenFiles should report count=3 and bytes=512; got {skippedFiles["hiddenFiles"]}.");
    Require(skippedFiles["inSkippedFolders"]!.GetValue<long>() == 4, $"skippedFiles.inSkippedFolders should be 4; got {skippedFiles["inSkippedFolders"]}.");

    var kinds = skippedFiles["kinds"]!.AsArray()
        .Select(node => $"{node!["kind"]!.GetValue<string>()}:{node["files"]!.GetValue<long>()}:{node["bytes"]!.GetValue<long>()}")
        .ToArray();
    // Order: files DESC, bytes DESC, kind ordinal ASC ('.' < 'doc' in ASCII/ordinal). Zero-byte kind keeps bytes=0.
    var expected = new[] { "txt:12:40100", "pdf:3:9000", ".:3:8113", "doc:3:8113", "empty:1:0" };
    Require(kinds.SequenceEqual(expected, StringComparer.Ordinal),
        $"skippedFiles.kinds ordering mismatch: expected [{string.Join(", ", expected)}], got [{string.Join(", ", kinds)}].");

    // A job without a Discover Files subtask returns null for both skipped and skippedFiles.
    LibraryTestRecords.EnsureJob(library.Path, "job_no_discovery", "metadata_extraction");
    var withoutDiscovery = library.Service().Tallies("job_no_discovery")!;
    Require(withoutDiscovery["skipped"] is null && withoutDiscovery["skippedFiles"] is null,
        "A job without a Discover Files subtask returns null for skipped and skippedFiles.");
  }

  private static void AWatchScanDigestLabelsWatchScanAndKeepsItsOwnWork()
  {
    using var library = new IncomingLibrary();
    var baseline = library.Service().Tallies(JobId)!;
    var baselineRead = baseline["read"]!.GetValue<long>();
    var baselinePreviewed = baseline["previewed"]!.GetValue<long>();
    Require(baseline["watchScan"]!.GetValue<bool>() == false, "A normal import is not marked as a watch scan.");

    library.Execute($$"""
        UPDATE jobs SET job_params = '{"watchScan":true}' WHERE id = '{{JobId}}';
        UPDATE discovered_files SET outcome = 'unfinished' WHERE id = 'discovered_file_a';
        """);

    var service = library.Service();
    var digest = service.Tallies(JobId)!;
    var summary = service.Summary(JobId)!;
    Require(digest["watchScan"]!.GetValue<bool>() == true, "A watch scan digest reports watchScan = true.");
    Require(summary["watchScan"]!.GetValue<bool>() == true, "A watch scan summary reports watchScan = true.");
    Require(digest["read"]!.GetValue<long>() == baselineRead,
        $"A watch scan digest must keep counting its own emitted items including companion-change reruns (expected {baselineRead}, got {digest["read"]}).");
    Require(digest["previewed"]!.GetValue<long>() == baselinePreviewed,
        $"A watch scan digest must keep counting its own previewed items including companion-change reruns (expected {baselinePreviewed}, got {digest["previewed"]}).");
  }

  private static void TheDigestCountsTheJobsFilesFromItsRowsAndResolvedValues()
  {
    using var library = new IncomingLibrary();
    var digest = library.Service().Tallies(JobId)!;

    Require(digest["phase"]!.GetValue<string>() == "reading", "Extraction still runs: the phase is reading.");
    Require(digest["found"]!.GetValue<long>() == 6 && digest["resumed"]!.GetValue<long>() == 3, "Found counts new and changed files; resumed counts unchanged ones.");
    Require(digest["read"]!.GetValue<long>() == 5 && digest["previewed"]!.GetValue<long>() == 3, "Read counts finished extraction rows, previewed completed thumbnail rows.");
    Require(digest["failed"]!.GetValue<long>() == 2 && digest["blocked"]!.GetValue<long>() == 0, "A file that failed extraction and is blocked in thumbnails counts once, as failed.");
    Require(digest["bytes"]!["found"]!.GetValue<long>() == 6_000 && digest["bytes"]!["read"]!.GetValue<long>() == 5_000, "Bytes of found and read files.");
    Require(
        digest["datedByCamera"]!.GetValue<long>() == 2 && digest["datedByName"]!.GetValue<long>() == 1 && digest["datedByFile"]!.GetValue<long>() == 1,
        "Capture time sources come from the provenance category of each read and resolved time; e is not read yet.");
    Require(digest["datedByFileFolderMismatch"]!.GetValue<long>() == 1, "One file-dated item sits in a month folder of another month.");
    Require(digest["withPosition"]!.GetValue<long>() == 2 && digest["liveClips"]!.GetValue<long>() == 1, "Positions and Live Photo clips.");
    var devices = digest["devices"]!.AsArray().Select(node => $"{node!["label"]}|{node["kind"]}|{node["count"]}").ToArray();
    Require(
        devices.SequenceEqual(new[] { "Canon EOS 5D|camera|2", "iPhone 12 mini|phone|2" }),
        $"Devices are counted by label, largest first; got {string.Join(", ", devices)}.");
    Require(digest["photosWithNames"]!.GetValue<long>() == 2, "Two photos have names written in them.");
    var names = digest["namesInFiles"]!.AsArray().Select(node => $"{node!["name"]}|{node["count"]}").ToArray();
    Require(names.SequenceEqual(new[] { "Anna|2", "Bo|1" }), $"Names in files are counted per photo, letter case ignored; got {string.Join(", ", names)}.");
    var years = digest["years"]!.AsObject();
    Require(years["2019"]!["photos"]!.GetValue<long>() == 2 && years["2020"]!["photos"]!.GetValue<long>() == 1 && years["2021"]!["photos"]!.GetValue<long>() == 0, "Years count their previewed items.");
    Require(digest["arrivalSeq"]!.GetValue<long>() == 3, "The feed's newest sequence number.");
    Require(years["2019"]!["samples"]!.AsArray().Count == 1 && years["2021"]!["samples"]!.AsArray().Count == 1, "Each year's samples are its arrivals that show.");
    Require(digest["sourceFolders"]!.AsArray().Single()!["name"]!.GetValue<string>() == "incoming", "The job's source folder.");

    var part = digest["fromPart"]!.GetValue<int>();
    Require(part == 5, "A registered digest part adds its fields over the job's items that were read.");
    Require(digest["datedBySidecar"]!.GetValue<long>() == 0, "No sidecar-dated files in the base fixture.");

    // A sidecar-dated item (osxphotos) is counted in datedBySidecar rather than datedByCamera or dropped.
    library.Execute("UPDATE file_copy_provenance SET doc = jsonb_set(doc, '$.fields.captured_at.category', 'osxphotos') WHERE revision_id = 'file_copy_revision_b';");
    var withSidecar = library.Service().Tallies(JobId)!;
    Require(
        withSidecar["datedByCamera"]!.GetValue<long>() == 1 && withSidecar["datedBySidecar"]!.GetValue<long>() == 1,
        $"Sidecar-dated arrival must count in datedBySidecar instead of datedByCamera; got camera={withSidecar["datedByCamera"]}, sidecar={withSidecar["datedBySidecar"]}.");
  }

  private static void TheDigestsOfAsManyImportsAsAPageAsksForAreKeptAndNotWorkedOutAgainAtEveryRead()
  {
    using var library = new IncomingLibrary();
    var now = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    var part = new CountingPart();
    var service = library.Service(() => now, refreshInBackground: true, part: part);
    var jobIds = Enumerable.Range(0, 14).Select(index => $"job_many_{index:00}").ToArray();
    foreach (var jobId in jobIds)
    {
      library.AddEmptyImport(jobId);
      Require(service.Tallies(jobId) is not null, $"{jobId} has a digest.");
    }

    var fillDeadline = DateTime.UtcNow.AddSeconds(10);
    while (part.Fills < jobIds.Length && DateTime.UtcNow < fillDeadline)
    {
      Thread.Sleep(20);
    }

    Require(part.Fills == jobIds.Length, $"Each import is worked out once the first time it is read; got {part.Fills}.");
    for (var round = 0; round < 3; round++)
    {
      foreach (var jobId in jobIds)
      {
        service.Tallies(jobId);
      }
    }

    // A read that is not fresh starts the next digest behind it, so give anything started a moment to show.
    Thread.Sleep(300);
    Require(part.Fills == jobIds.Length, $"Reading all of them again and again at once works none of them out again; got {part.Fills}.");
  }

  private static void AnImportThatEndedIsWorkedOutAgainOnlyWhenSomethingMovedAndKeepsTheSameDigest()
  {
    using var library = new IncomingLibrary();
    library.Execute("UPDATE jobs SET state = 'completed', completed_at = '2026-09-29T12:00:00.000Z' WHERE id = 'job_incoming';");
    var now = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    var part = new CountingPart();
    var service = library.Service(() => now, part: part);
    var first = service.Tallies(JobId)!.ToJsonString();
    Require(part.Fills == 1, "The first read works the digest out.");

    now = now.AddMinutes(5);
    Require(service.Tallies(JobId)!.ToJsonString() == first && part.Fills == 1, "Nothing moved in five minutes: the digest of an import that ended is not worked out again.");
    now = now.AddHours(2);
    service.Tallies(JobId);
    Require(part.Fills == 1, "Nor two hours later.");

    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    using (var command = connection.CreateCommand())
    {
      ImportArrivals.Append(command, JobId, new[] { "minnex_item_d" }, "2026-09-29T12:00:00.000Z");
    }

    now = now.AddSeconds(90);
    var after = service.Tallies(JobId)!;
    Require(part.Fills == 2 && after["arrivalSeq"]!.GetValue<long>() == 4, "A photo that arrived since is told at the next read.");
    var again = new ImportDigestService(library.Path, new IImportDigestPart[] { new CountingPart() }, library.Assessments, () => "http://127.0.0.1:1", () => now);
    Require(again.Tallies(JobId)!.ToJsonString() == after.ToJsonString(), "The facts of an import that ended are let go; worked out again from the rows, the digest is the same.");
  }

  private static void ADigestIsOnlySentAgainWhenItWasMadeAgain()
  {
    using var library = new IncomingLibrary();
    var now = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    var service = library.Service(() => now);
    Require(service.TalliesIfNewer(JobId, -1, out var version) is not null && version >= 1, "A reader with no version gets the digest.");
    Require(service.TalliesIfNewer(JobId, version, out var same) is null && same == version, "A reader with the latest version gets nothing: no copy is made of a digest that did not change.");
    library.Execute($"UPDATE job_subtask_items SET state = 'completed' WHERE id = 'subtask_metadata_extraction_{JobId}:4';");
    now = now.AddSeconds(30);
    Require(service.TalliesIfNewer(JobId, version, out var newer) is { } digest && newer > version && digest["read"]!.GetValue<long>() == 6, "Once it was made again, the new digest is sent.");
    Require(service.TalliesIfNewer("job_unknown", -1, out var unknown) is null && unknown == -1, "An unknown job has no version.");
    var text = JsonNode.Parse(service.TalliesJson(JobId, new JsonObject { ["undone"] = new JsonObject { ["photos"] = 2 } })!)!.AsObject();
    Require(text["read"]!.GetValue<long>() == 6 && text["failuresSkipped"]!.GetValue<bool>() == false && text["undone"]!["photos"]!.GetValue<int>() == 2, "The digest as text carries what is read at every read, and what the caller adds.");
    Require(service.TalliesJson("job_unknown") is null, "An unknown job has no text.");
  }

  private static void TheSummaryTellsWhereAnImportStandsWithoutItsPhotosOrPeople()
  {
    using var library = new IncomingLibrary();
    var summary = library.Service().Summary(JobId)!;
    var keys = summary.Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
    Require(
        keys.SequenceEqual(new[] { "arrivalSeq", "blocked", "continuedBy", "failed", "failuresSkipped", "found", "importFinishedAt", "jobId", "jobState", "liveClips", "phase", "photos", "previewed", "resumedBy", "scan", "sourceFolders", "startedAt", "stepsUnfinished", "watchScan", "weather" }),
        $"The summary has only what a list of imports reads; got {string.Join(", ", keys)}.");
    Require(summary["found"]!.GetValue<long>() == 6 && summary["previewed"]!.GetValue<long>() == 3 && summary["failed"]!.GetValue<long>() == 2, "Its counts are the digest's.");
    Require(summary["scan"]!["new"]!.GetValue<long>() == 6 && summary["scan"]!["inTheCloud"]!.GetValue<long>() == 0 && summary["weather"]!["waiting"]!.GetValue<long>() == 0, "Its scan and weather are the few numbers a line needs.");
    Require(summary["photos"]!["total"] is not null && summary["sourceFolders"]!.AsArray().Count == 1 && summary["arrivalSeq"]!.GetValue<long>() == 3, "Its photos, folders and newest arrival.");
    Require(library.Service().Summary("job_unknown") is null, "An unknown job has no summary.");
  }

  private static void TheNewestImportsOfPhotoFoldersAreListedWithTheirSummaryAndOwnJobs()
  {
    using var library = new IncomingLibrary();
    LibraryTestRecords.EnsureJob(library.Path, "job_workouts");
    library.Execute("UPDATE jobs SET name = 'Library test job: workouts', total_items = 7, created_at = '2026-09-29T12:30:00.000Z' WHERE id = 'job_workouts';");
    var imports = ImportProgressEndpoints.RecentImports(library.Path, library.Service(), 12, CancellationToken.None);
    Require(imports.Count == 1, $"Only an import of photo folders is listed, not the job it started for its workouts; got {imports.Count}.");
    var entry = imports[0]!.AsObject();
    Require(entry["job"]!["jobId"]!.GetValue<string>() == JobId && entry["job"]!["state"]!.GetValue<string>() == "running" && entry["job"]!["counts"]!["totalItems"] is not null, "The job's row.");
    Require(entry["summary"]!["jobId"]!.GetValue<string>() == JobId && entry["summary"]!["found"]!.GetValue<long>() == 6, "The summary of its digest.");
    Require(entry["own"]!["workouts"]!.GetValue<long>() == 7 && entry["own"]!["locationHistories"] is null, "The workouts its own job read, and none for location histories.");
  }

  private static void AnImportBeingUndoneSaysSoAndOneUndoneSaysWhatItTookOutAndWhen()
  {
    using var library = new IncomingLibrary();
    var service = library.Service();
    JsonObject Summary() => ImportProgressEndpoints.RecentImports(library.Path, service, 12, CancellationToken.None)[0]!["summary"]!.AsObject();
    JsonObject? State() => ImportProgressEndpoints.UndoState(ImportUndo.UndoneImports(library.Path), library.Path, JobId);
    Require(State() is null && Summary()["undone"] is null && Summary()["undoing"] is null, "An import never undone says nothing of undoing.");

    using var events = new LibraryEvents();
    JsonObject Told()
    {
      events.FlushPending();
      return events.Read(events.Cursor - 1, 10).Events.Single().Payload;
    }

    using (ImportUndoEndpoints.Undoing(library.Path, JobId, events))
    {
      Require(State()?["undoing"]?.GetValue<bool>() == true && Summary()["undoing"]?.GetValue<bool>() == true && Summary()["undone"] is null, "While its undo runs, the import says it is being undone.");
      Require(ImportProgressEndpoints.UndoState(new Dictionary<string, ImportUndoPlan>(), library.Path + "-other", JobId) is null, "An undo of another library's import is not this one's.");
      Require(Told() is var started && started["jobId"]!.GetValue<string>() == JobId && started["undoing"]!.GetValue<bool>(), "The pages that follow the import's tallies are told its undo started.");
    }

    Require(State() is null && Summary()["undoing"] is null, "Once the undo ends, the import no longer says it is being undone.");
    Require(Told() is var ended && ended["jobId"]!.GetValue<string>() == JobId && !ended["undoing"]!.GetValue<bool>(), "The pages are told its undo ended.");
    ImportUndo.Plan(library.Path, JobId);
    library.Execute($"INSERT INTO import_undos (job_id, undone_at, photos, kept_changed, kept_shared) VALUES ('{JobId}', '2026-10-01T12:00:00.000Z', 4, 1, 1);");
    using (ImportUndoEndpoints.Undoing(library.Path, JobId))
    {
      var undone = Summary()["undone"]!;
      Require(
          undone["photos"]!.GetValue<int>() == 4 && undone["keptChanged"]!.GetValue<int>() == 1 && undone["keptShared"]!.GetValue<int>() == 1
            && undone["at"]!.GetValue<string>() == "2026-10-01T12:00:00.000Z" && Summary()["undoing"] is null,
          "Once the undo is written, the import says what it took out and kept and when, and no longer that it is being undone.");
    }

    var tallies = JsonNode.Parse(service.TalliesJson(JobId, State())!)!;
    Require(tallies["undone"]!["at"]!.GetValue<string>() == "2026-10-01T12:00:00.000Z" && tallies["found"]!.GetValue<long>() == 6, "The tallies of the undone import say the same beside the digest as it ran.");

    // An undo of only the workouts keeps the photos: the pages are told to read the routes again, not that it was undone.
    var workoutsOnly = new ImportUndoPlan(JobId, 0, 0, 0, false, Workouts: new TrackUndoPlan("job_workouts", 7, 0, true));
    ImportUndoEndpoints.Written(events, JobId, new ImportUndoParts(false, true, false), workoutsOnly);
    Require(
        Told() is var tracks && tracks["jobId"]!.GetValue<string>() == JobId && tracks["tracksUndone"]!.GetValue<bool>() && tracks["undone"] is null,
        "The pages are told an undo took out the import's workouts, so they draw its routes again.");
  }

  private static void OnlyTheImportsNamedAreListedAndOneThatCannotBeReadIsLeftOut()
  {
    using var library = new IncomingLibrary();
    library.AddEmptyImport("job_second");
    library.AddEmptyImport("job_broken");
    var service = library.Service(part: new RefusingPart("job_broken"));
    var named = ImportProgressEndpoints.RecentImports(library.Path, service, 12, CancellationToken.None, new[] { "job_second", "job_unknown" });
    Require(named.Select(entry => entry!["job"]!["jobId"]!.GetValue<string>()).SequenceEqual(new[] { "job_second" }), "Only the import named is listed, and an unknown one is not.");
    var all = ImportProgressEndpoints.RecentImports(library.Path, service, 12, CancellationToken.None);
    Require(all.Select(entry => entry!["job"]!["jobId"]!.GetValue<string>()).Order(StringComparer.Ordinal).SequenceEqual(new[] { JobId, "job_second" }), "An import whose digest cannot be worked out is left out; the others are listed.");
    Require(ImportProgressEndpoints.RecentImports(library.Path, service, 12, CancellationToken.None, Array.Empty<string>()).Count == 0, "Naming no import lists none.");
  }

  private static void ABurstOfChangesWorksAnImportThatEndedOutAgainOnceAMinuteAndKeepsItsFactsForAWhile()
  {
    using var library = new IncomingLibrary();
    library.Execute("UPDATE jobs SET state = 'completed', completed_at = '2026-09-29T12:00:00.000Z' WHERE id = 'job_incoming';");
    var now = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    var part = new CountingPart();
    var service = library.Service(() => now, part: part);
    service.Tallies(JobId);
    var facts = service.FactsKept(JobId);
    Require(part.Fills == 1 && facts > 0, "The first read works the digest out and keeps the facts of its files.");
    for (var change = 0; change < 5; change++)
    {
      library.Execute($"INSERT INTO intent_change_sets (id, command, action, label, surface, origin, group_id, created_at, change_count) VALUES ('change_burst_{change}', 'people.create', 'x', 'x', 'test', 'user', 'group_burst_{change}', '2026-09-29T12:00:00.000Z', 1);");
      now = now.AddSeconds(10);
      service.Tallies(JobId);
    }

    Require(part.Fills == 1, $"Changes within a minute do not work the digest out again; got {part.Fills}.");
    now = now.AddSeconds(30);
    service.Tallies(JobId);
    Require(part.Fills == 2, $"The first read after the minute works it out once for all of them; got {part.Fills}.");
    Require(service.FactsKept(JobId) == facts, "Its facts are kept while changes come, so working it out again does not read every file again.");
    now = now.AddMinutes(11);
    service.Tallies(JobId);
    Require(part.Fills == 2 && service.FactsKept(JobId) == 0, "Once nothing moved for a good while, the facts are let go and the digest stands.");
    library.Execute("INSERT INTO intent_change_sets (id, command, action, label, surface, origin, group_id, created_at, change_count) VALUES ('change_late', 'people.create', 'x', 'x', 'test', 'user', 'group_late', '2026-09-29T12:20:00.000Z', 1);");
    service.Tallies(JobId);
    Require(part.Fills == 3 && service.FactsKept(JobId) == facts, "A later change works the digest out again from the rows, and the facts are kept again.");
  }

  private static void WhatTheEngineLearnedOfThePeopleAndJobsThatEndedWorkAnImportThatEndedOutAgain()
  {
    using var library = new IncomingLibrary();
    library.Execute("UPDATE jobs SET state = 'completed', completed_at = '2026-09-29T12:00:00.000Z' WHERE id = 'job_incoming';");
    var now = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    var part = new CountingPart();
    long people = 7;
    var service = library.Service(() => now, part: part, peopleVersion: () => Interlocked.Read(ref people));
    service.Tallies(JobId);
    // Faces recognized or named by the engine itself write no change set of the user's.
    Interlocked.Increment(ref people);
    now = now.AddSeconds(5);
    service.Tallies(JobId);
    Require(part.Fills == 1, "Not before the minute has passed since it was made.");
    now = now.AddMinutes(1);
    service.Tallies(JobId);
    Require(part.Fills == 2, "What the engine learned of the people since is seen at the next read after the minute.");
    now = now.AddMinutes(3);
    service.Tallies(JobId);
    Require(part.Fills == 2, "Nothing moved since: the digest is not worked out again.");
    LibraryTestRecords.EnsureJob(library.Path, "job_enrichment");
    library.Execute("UPDATE jobs SET type = 'enrichment', state = 'completed', completed_at = '2026-09-29T12:30:00.000Z' WHERE id = 'job_enrichment';");
    now = now.AddMinutes(2);
    service.Tallies(JobId);
    Require(part.Fills == 3, "A job that ended since, which may have written readings and sensitivity, is seen at the next read.");
  }

  private static void FilesBelowAFolderThatCannotBeReachedAreNotLookedFor()
  {
    using var library = new IncomingLibrary();
    var gone = Path.Combine(Path.GetTempPath(), "minnex.photos", "unreachable-" + Guid.NewGuid().ToString("N"));
    library.Execute($"UPDATE jobs SET job_params = json_set(COALESCE(job_params, '{{}}'), '$.sourceFolders', json_array('{gone.Replace("'", "''")}')) WHERE id = '{JobId}';");
    var values = string.Join(",", Enumerable.Range(0, 60).Select(index => $"('subtask_metadata_extraction_{JobId}:{200 + index}', 'subtask_metadata_extraction_{JobId}', '{JobId}', '{gone.Replace("'", "''")}/{index:000}.jpg', {200 + index}, 'failed', '2026-09-29T12:00:00.000Z')"));
    library.Execute($"INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, item_index, state, created_at) VALUES {values}; UPDATE job_subtasks SET failed_items = failed_items + 60 WHERE id = 'subtask_metadata_extraction_{JobId}';");
    var problems = ImportProblems.Read(library.Path, JobId)!;
    Require(problems["missingFolders"]!.AsArray().Count == 1, "The folder that is not there is told.");
    var below = problems["failed"]!["files"]!.AsArray().Select(node => node!.AsObject()).Where(file => file["path"]!.GetValue<string>().StartsWith(gone, StringComparison.Ordinal)).ToArray();
    Require(below.Length == 60 && below.All(file => file["exists"]?.GetValue<bool>() == false), "Every file below it is told as not there, also those past the ones looked for.");
  }

  private static void TheJobsAreFoundBySourceJobThroughAnIndex()
  {
    using var library = new IncomingLibrary();
    using var connection = PipelineSqlite.OpenRead(library.Path);
    using var command = connection.CreateCommand();
    command.CommandText = "EXPLAIN QUERY PLAN SELECT id, state FROM jobs WHERE source_job_id = $jobId ORDER BY created_at DESC LIMIT 1;";
    command.Parameters.AddWithValue("$jobId", JobId);
    using var reader = command.ExecuteReader();
    var plan = new List<string>();
    while (reader.Read())
    {
      plan.Add(reader.GetString(3));
    }

    Require(plan.Any(step => step.Contains("idx_jobs_source", StringComparison.Ordinal)), $"The job an import went on in is found through the index; got {string.Join("; ", plan)}.");
  }

  private static void OnlyTheFirstFailedFilesOfAStepAreLookedForOnDisk()
  {
    using var library = new IncomingLibrary();
    var gone = Path.Combine(Path.GetTempPath(), "minnex.photos", "gone-" + Guid.NewGuid().ToString("N"));
    var values = string.Join(",", Enumerable.Range(0, 60).Select(index => $"('subtask_metadata_extraction_{JobId}:{100 + index}', 'subtask_metadata_extraction_{JobId}', '{JobId}', '{gone.Replace("'", "''")}/{index:000}.jpg', {100 + index}, 'failed', '2026-09-29T12:00:00.000Z')"));
    library.Execute($"INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, item_index, state, created_at) VALUES {values}; UPDATE job_subtasks SET failed_items = failed_items + 60 WHERE id = 'subtask_metadata_extraction_{JobId}';");
    var failed = ImportProblems.Read(library.Path, JobId)!["failed"]!;
    var files = failed["files"]!.AsArray().Select(node => node!.AsObject()).ToArray();
    var ofReading = files.Where(file => file["stage"]!.GetValue<string>() == "metadata_extraction").ToArray();
    Require(failed["total"]!.GetValue<long>() == ofReading.Length + files.Count(file => file["stage"]!.GetValue<string>() != "metadata_extraction") && ofReading.Length == 60, $"Every failed file is listed once; got {ofReading.Length}.");
    Require(ofReading.Take(ImportProblems.ExistingChecked).All(file => file["exists"]?.GetValue<bool>() == false), "The first files of a step are looked for, and are not there.");
    Require(ofReading.Skip(ImportProblems.ExistingChecked).All(file => file["exists"] is null), "The files after them are not looked for: whether they are there is unknown.");
  }

  private static void TheWorkoutsOfAnImportAreTotalledWithoutTheirRoutesAndTheNewestAreDrawn()
  {
    using var library = new IncomingLibrary();
    LibraryTestRecords.EnsureJob(library.Path, "job_workouts", "read_tracks");
    library.Execute("UPDATE jobs SET name = 'Library test job: workouts', created_at = '2026-09-29T12:30:00.000Z' WHERE id = 'job_workouts';");
    library.Execute("INSERT INTO track_files (file_key, format, size, reader_version, read_state, read_at, read_job) VALUES ('track_file_a', 'gpx', 10, 1, 'read', '2026-09-29T12:31:00.000Z', 'job_workouts');");
    var route = WorkoutRouteBlob.Encode(new[] { new RoutePoint(59.9, 10.7, 0, null, null, null), new RoutePoint(59.91, 10.72, 60, null, null, null) });
    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    {
      // Three workouts of one file (the third with no route), and one of a file this job did not read.
      var workouts = new[]
      {
        ("activity_1", "track_file_a", "run", "2020-05-01", 5_000L, route),
        ("activity_2", "track_file_a", "ride", "2021-06-02", 20_000L, route),
        ("activity_3", "track_file_a", "run", "2019-04-03", 3_000L, null),
        ("activity_4", "track_file_other", "run", "2018-01-01", 9_000L, route),
      };
      foreach (var (id, fileKey, sport, date, metres, blob) in workouts)
      {
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO activities (id, sport, name, app_label, start_utc, end_utc, utc_offset_minutes, local_date, duration_s, distance_m, point_count, has_route, route_simplified, source_count, richest_source_key, updated_at)
            VALUES ($id, $sport, 'w', 'app', $start, $start, 0, $date, 60, $metres, 2, $has, $blob, 1, $source, '2026-09-29T12:31:00.000Z');
            INSERT INTO activity_sources (source_key, file_key, format, origin, name, app_label, sport, start_utc, end_utc, utc_offset_minutes, offset_source, numbers, point_count, activity_id)
            VALUES ($source, $file, 'gpx', 'device', 'w', 'app', $sport, $start, $start, 0, 'recorded', '{}', 2, $id);
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$sport", sport);
        command.Parameters.AddWithValue("$date", date);
        command.Parameters.AddWithValue("$start", date + "T10:00:00Z");
        command.Parameters.AddWithValue("$metres", metres);
        command.Parameters.AddWithValue("$has", blob is null ? 0 : 1);
        command.Parameters.AddWithValue("$blob", (object?)blob ?? DBNull.Value);
        command.Parameters.AddWithValue("$source", "source_" + id);
        command.Parameters.AddWithValue("$file", fileKey);
        command.ExecuteNonQuery();
      }
    }

    var tracks = Minnex.Photos.Sidecar.Stories.ImportTracks.Read(library.Path, JobId)!;
    var read = tracks["workouts"]!;
    Require(read["count"]!.GetValue<long>() == 3 && read["distanceMetres"]!.GetValue<long>() == 28_000, "The workouts of the files the job read are counted, and not another file's.");
    Require(read["firstDate"]!.GetValue<string>() == "2019-04-03" && read["lastDate"]!.GetValue<string>() == "2021-06-02", "Their first and last day.");
    var sports = read["sports"]!.AsArray().Select(node => $"{node!["sport"]}|{node["count"]}|{node["distanceMetres"]}").ToArray();
    Require(sports.SequenceEqual(new[] { "run|2|8000", "ride|1|20000" }), $"Their sports, most first; got {string.Join(", ", sports)}.");
    var drawn = read["routes"]!.AsArray().Select(node => node!["id"]!.GetValue<string>()).ToArray();
    Require(drawn.SequenceEqual(new[] { "activity_2", "activity_1" }), $"The routes drawn are those of workouts that have one, newest first; got {string.Join(", ", drawn)}.");
    Require(tracks["locations"] is null, "An import that started no location job has none.");
  }

  private static void PhotosThatNeverArriveAndHiddenNamesAreNotTold()
  {
    using var library = new IncomingLibrary();
    library.Execute("""
        INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES
          ('sensitive.enabled', 'true', 'c', '2026-09-29T12:00:00.000Z');
        INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at) VALUES
          ('minnex_item_b', 1, NULL, 'p', 'faces', 'not_installed', 'blurred', 1, '2026-09-29T12:00:00.000Z');
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES
          ('person_bo', 'Bo', 1, 'active', 'user', '2026-09-29T12:00:00.000Z', '2026-09-29T12:00:00.000Z');
        """);
    var digest = library.Service().Tallies(JobId)!;
    Require(digest["years"]!["2019"]!["photos"]!.GetValue<long>() == 1, "A photo kept out of sight never arrives, so its year does not count it.");
    var devices = digest["devices"]!.AsArray().Select(node => $"{node!["label"]}|{node["count"]}").ToArray();
    Require(devices.Contains("Canon EOS 5D|1") && digest["withPosition"]!.GetValue<long>() == 1 && digest["datedByCamera"]!.GetValue<long>() == 1, "Its camera, position and dating are not counted either.");
    var names = digest["namesInFiles"]!.AsArray().Select(node => $"{node!["name"]}|{node["count"]}").ToArray();
    Require(names.SequenceEqual(new[] { "Anna|1" }) && digest["photosWithNames"]!.GetValue<long>() == 1, $"A hidden person's name and the names in a photo that never arrives are not told; got {string.Join(", ", names)}.");
    Require(digest["read"]!.GetValue<long>() == 5 && digest["previewed"]!.GetValue<long>() == 3, "The progress of the import still counts every file.");
  }

  private static void ReadRatesUseTheLastTwentySecondsOfTheRunningJob()
  {
    using var library = new IncomingLibrary();
    var now = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    var service = library.Service(() => now);
    var first = service.Tallies(JobId)!;
    Require(first["readRate"] is null, "One sample gives no rate.");

    now = now.AddSeconds(4);
    library.Execute($"UPDATE job_subtask_items SET state = 'completed' WHERE id = 'subtask_metadata_extraction_{JobId}:4';");
    var second = service.Tallies(JobId)!;
    Require(second["read"]!.GetValue<long>() == 6 && second["datedByFile"]!.GetValue<long>() == 2, "The new read shows, with its facts.");
    Require(
        second["devices"]!.AsArray().Select(node => node!["label"]!.GetValue<string>()).Contains(DeviceLabels.NoCameraData),
        "A file without a camera model counts as no camera data.");
    Require(second["readRate"]!.GetValue<long>() == 0 && second["thumbnailRate"]!.GetValue<long>() == 0, "One more read in four seconds rounds to zero per second.");

    library.Execute($"UPDATE job_subtasks SET state = 'completed', completed_at = '2026-09-29T12:00:05.000Z' WHERE id = 'subtask_metadata_extraction_{JobId}';");
    now = now.AddSeconds(1);
    var previews = service.Tallies(JobId)!;
    Require(previews["phase"]!.GetValue<string>() == "finishing" && previews["importFinishedAt"] is null, "Reading done, previews still running: the phase is finishing.");

    library.Execute($"UPDATE job_subtasks SET state = 'completed', completed_at = '2026-09-29T12:00:07.000Z' WHERE id = 'subtask_generate_thumbnails_{JobId}';");
    now = now.AddSeconds(1);
    var imported = service.Tallies(JobId)!;
    Require(
        imported["phase"]!.GetValue<string>() == "finished" && imported["importFinishedAt"]!.GetValue<string>() == "2026-09-29T12:00:07.000Z" && imported["jobState"]!.GetValue<string>() == "running",
        "Every file left the previews: the import is finished while the job's later stages may still work.");

    library.Execute("UPDATE jobs SET state = 'completed' WHERE id = 'job_incoming';");
    now = now.AddSeconds(4);
    var done = service.Tallies(JobId)!;
    Require(done["readRate"] is null && done["phase"]!.GetValue<string>() == "finished", "A finished job has no rate.");

    // Paused, then resumed: the import finished when its resume did, not when it was paused.
    library.Execute("""
        INSERT INTO jobs (id, type, name, state, enabled_stages, resolved_dag, parallelism_config, source_job_id, rerun_scope, created_at, completed_at)
        VALUES ('job_resume', 'rerun', 'Resume', 'completed', '[]', '{}', '{}', 'job_incoming', 'pending', '2026-09-29T12:01:00.000Z', '2026-09-29T12:09:00.000Z');
        """);
    now = now.AddSeconds(4);
    var resumed = service.Tallies(JobId)!;
    Require(resumed["importFinishedAt"]!.GetValue<string>() == "2026-09-29T12:09:00.000Z", $"A resumed import finished with its resume: {resumed["importFinishedAt"]}");
  }

  private static void ArrivalsAreAssessedItemsThatShowNowInFeedOrder()
  {
    using var library = new IncomingLibrary();
    var service = library.Service();
    var feed = service.Arrivals(JobId, 0)!;
    var arrivals = feed["arrivals"]!.AsArray();
    Require(feed["newestSeq"]!.GetValue<long>() == 3, "The feed's newest number counts every assessed item.");
    Require(arrivals.Select(node => node!["seq"]!.GetValue<long>()).SequenceEqual(new long[] { 1, 3 }), "The flagged item is left out; the others come in ascending order.");
    Require(arrivals[0]!["minnexItemId"]!.GetValue<string>() == "minnex_item_a" && arrivals[0]!["year"]!.GetValue<string>() == "2019", "An arrival names its minnex item and year.");
    Require(arrivals[0]!["capturedAt"]!.GetValue<string>() == "2019-07-01T10:00:00" && arrivals[0]!["pickScore"]!.GetValue<int>() == 55, "An arrival carries its capture time and pick score.");
    Require(arrivals[0]!["thumbnailUrl"]!.GetValue<string>().StartsWith("http://127.0.0.1:1/api/app/minnex-items/minnex_item_a/thumbnail?size=small&v=", StringComparison.Ordinal), "An arrival links its small tier with its version.");
    Require(service.Arrivals(JobId, 1)!["arrivals"]!.AsArray().Single()!["seq"]!.GetValue<long>() == 3, "A read after a number returns the arrivals after it.");

    library.Assessments.Flagged.Clear();
    Require(service.Arrivals(JobId, 0)!["arrivals"]!.AsArray().Count == 3, "An override that clears the flag shows the item at the next read.");
    Require(new ImportDigestService(library.Path).Arrivals(JobId, 0)!["arrivals"]!.AsArray().Count == 0, "Without assessments no item can be shown.");
    Require(service.Arrivals("job_unknown", 0) is null && service.Tallies("job_unknown") is null, "An unknown job has no digest.");

    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    using (var command = connection.CreateCommand())
    {
      ImportArrivals.Append(command, JobId, new[] { "minnex_item_a", "minnex_item_d" }, "2026-09-29T12:00:00.000Z");
    }

    Require(service.Arrivals(JobId, 3)!["arrivals"]!.AsArray().Single()!["seq"]!.GetValue<long>() == 4, "An item arrives once; a new one gets the next number.");
  }

  /// <summary>The engine numbers an item in its job's feed in the write that stores its preview, once, whether its check has run or not.</summary>
  private static void ThePreviewStageNumbersEachItemInItsJobsFeed()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var assess = new StageId(ImportArrivals.FeedingStageId);
    var registry = new InMemoryStageRegistry(new[]
    {
      new StageContract(
          assess,
          Array.Empty<FieldName>(),
          new[] { PipelineReferenceStages.ThumbnailPathField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Generate previews",
          "Stand-in that stores a preview of each item, and skips a copy.",
          StageCategory.Ai,
          EstimatedCostPerItem: 1,
          Retryable: true,
          Idempotent: true),
    });
    var items = new[] { "minnex_item_one", "minnex_item_two", "minnex_item_three" };
    var seeded = items.Append(CompletingStage.CopyId).ToArray();
    new PipelineJobCreationService(database.Path, registry, jobIdFactory: () => "job_assess").Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Assess",
        new[] { assess },
        SeedItems: seeded.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray()));
    new PipelineJobCreationService(database.Path, registry, jobIdFactory: () => "job_reassess").Create(new PipelineJobCreationRequest(
        PipelineJobType.Enrichment,
        "Assess again",
        new[] { assess },
        SeedItems: items.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray()));
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(4, LaneBudget: 4),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { new CompletingStage(assess) }));
    // No item has its check yet: each arrives with its preview, and the copy, which has none of its own, does not.
    scheduler.Tick();

    using var connection = PipelineSqlite.OpenRead(database.Path);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT seq, minnex_item_id FROM job_arrivals WHERE job_id = 'job_assess' ORDER BY seq;";
    var rows = new List<(long Seq, string Id)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        rows.Add((reader.GetInt64(0), reader.GetString(1)));
      }
    }

    Require(rows.Select(row => row.Seq).SequenceEqual(new long[] { 1, 2, 3 }) && rows.Select(row => row.Id).Order(StringComparer.Ordinal).SequenceEqual(items.Order(StringComparer.Ordinal)), "Every item with a preview is numbered once, before its check, and a copy is not.");
    command.CommandText = "SELECT (SELECT state FROM jobs WHERE id = 'job_reassess'), (SELECT COUNT(*) FROM job_arrivals WHERE job_id = 'job_reassess');";
    using (var reader = command.ExecuteReader())
    {
      reader.Read();
      Require(reader.GetString(0) == "completed" && reader.GetInt64(1) == 0, "An enrichment job that assesses the items again adds no arrivals: only an import has a feed.");
    }

    // A paused import resumed: its rerun's photos arrive in the import, after the ones it had; one it had stays once.
    // Paused before it ran: the import ended with its items not done, and a resume takes them on.
    new PipelineJobCreationService(database.Path, registry, jobIdFactory: () => "job_paused").Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Paused",
        new[] { assess },
        SeedItems: new[] { "minnex_item_one", "minnex_item_four" }.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray()));
    ThumbnailTestSupport.Execute(database.Path, "INSERT INTO job_arrivals (job_id, seq, minnex_item_id, arrived_at) VALUES ('job_paused', 1, 'minnex_item_one', '2026-09-29T12:00:00.000Z'); UPDATE jobs SET state = 'cancelled' WHERE id = 'job_paused';");
    new PipelineRerunService(database.Path, registry, jobIdFactory: () => "job_resumed").CreateRerun(new PipelineRerunCreationRequest("job_paused", RerunScope.Pending));
    scheduler.Tick();
    var resumed = ArrivalRows(database.Path, "job_paused");
    Require(
        resumed.Select(row => row.Seq).SequenceEqual(new long[] { 1, 2 }) && resumed[1].Id == "minnex_item_four" && ArrivalRows(database.Path, "job_resumed").Count == 0,
        $"A resumed import's photos arrive in the import itself, each once: {string.Join(", ", resumed.Select(row => $"{row.Seq}:{row.Id}"))}");
  }

  private static List<(long Seq, string Id)> ArrivalRows(string databasePath, string jobId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT seq, minnex_item_id FROM job_arrivals WHERE job_id = $jobId ORDER BY seq;";
    command.Parameters.AddWithValue("$jobId", jobId);
    var rows = new List<(long Seq, string Id)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add((reader.GetInt64(0), reader.GetString(1)));
    }

    return rows;
  }

  private sealed class CompletingStage(StageId stageId) : ItemStageExecutor
  {
    public const string CopyId = "minnex_item_copy";

    public override StageId StageId => stageId;

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken) =>
        new(new StageExecutionResult(true, item.MinnexItemId == CopyId
            ? new Dictionary<string, string> { ["skipped"] = "copy" }
            : new Dictionary<string, string> { [PipelineReferenceStages.ThumbnailPathField.Value] = "previews/" + item.MinnexItemId }));
  }

  private static void DeviceLabelsFollowTheMakerAndModelRules()
  {
    Require(DeviceLabels.Of("Canon", "EOS 5D") == ("Canon EOS 5D", "camera"), "The maker's first word goes in front.");
    Require(DeviceLabels.Of("Apple", "iPhone 12 mini") == ("iPhone 12 mini", "phone"), "Apple is not put in front.");
    Require(DeviceLabels.Of("SONY", "D5503") == ("SONY D5503", "camera"), "A phone without a phone word is a camera by the word lists.");
    Require(DeviceLabels.Of("NIKON CORPORATION", "NIKON D750") == ("NIKON D750", "camera"), "A model that names the maker keeps its own name.");
    Require(DeviceLabels.Of("GoPro", "HERO9 Black") == ("GoPro HERO9 Black", "action"), "Action cameras.");
    Require(DeviceLabels.Of("Apple", "iPad Air") == ("iPad Air", "tablet"), "Tablets come before phones.");
    Require(DeviceLabels.Of(null, "[None]") == (DeviceLabels.NoCameraData, "other"), "No model is no camera data.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>
  /// Six files of one running import: a, b in 2019/07 by the camera (a Canon); c named by its
  /// file name in 2019/08 but dated 2019-07 (no mismatch: not file-dated); d file-dated in folder
  /// 2020/01 but dated 2020-03 (mismatch); e file-dated, a Live Photo clip; f failed extraction.
  /// </summary>
  private static void TheWeatherFromEarlierLookupsCountsThePhotosTheCacheSettledAlsoWhenTheImportWentOnInAJobOfItsOwn()
  {
    using var library = new IncomingLibrary();
    const string cache = "weather_from_cache";
    // a and b got their weather from the cache, c was looked up online, d waits for the weather service.
    library.Execute($$"""
        INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('weather.enabled', 'true', 'c', '2026-09-29T12:00:00.000Z');
        INSERT INTO item_weather (minnex_item_id, state, stage_version, updated_at) VALUES
          ('minnex_item_a', 'hour', 1, '2026-09-29T12:00:00.000Z'), ('minnex_item_b', 'day', 1, '2026-09-29T12:00:00.000Z'),
          ('minnex_item_c', 'hour', 1, '2026-09-29T12:00:00.000Z'), ('minnex_item_d', 'pending', 1, '2026-09-29T12:00:00.000Z');
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_{{JobId}}_{{cache}}', '{{JobId}}', '{{cache}}', '{{cache}}', '2026-09-29T12:00:00.000Z');
        INSERT INTO subtask_counts (subtask_id, counter, label, total) VALUES ('subtask_{{JobId}}_{{cache}}', '{{WeatherImportDigestPart.FromCacheCounter}}', '', 2);
        """);
    JsonNode Weather() => library.Service(part: new WeatherImportDigestPart()).Tallies(JobId)!["weather"]!;
    var weather = Weather();
    Require(
        weather["done"]!.GetValue<long>() == 3 && weather["waiting"]!.GetValue<long>() == 1 && weather["fromCache"]!.GetValue<long>() == 2,
        $"Three photos have weather, two of them from the cache; got {weather.ToJsonString()}.");

    // The import went on in a job of its own, whose cache stage settled d as well.
    library.Execute($$"""
        INSERT INTO jobs (id, type, name, state, enabled_stages, resolved_dag, parallelism_config, source_job_id, rerun_scope, created_at, completed_at)
        VALUES ('job_resume', 'rerun', 'Resume', 'completed', '[]', '{}', '{}', '{{JobId}}', 'pending', '2026-09-29T12:01:00.000Z', '2026-09-29T12:09:00.000Z');
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_job_resume_{{cache}}', 'job_resume', '{{cache}}', '{{cache}}', '2026-09-29T12:01:00.000Z');
        INSERT INTO subtask_counts (subtask_id, counter, label, total) VALUES ('subtask_job_resume_{{cache}}', '{{WeatherImportDigestPart.FromCacheCounter}}', '', 1);
        UPDATE item_weather SET state = 'day' WHERE minnex_item_id = 'minnex_item_d';
        """);
    weather = Weather();
    Require(
        weather["done"]!.GetValue<long>() == 4 && weather["waiting"]!.GetValue<long>() == 0 && weather["fromCache"]!.GetValue<long>() == 3,
        $"The photos the resume's cache stage settled count as from the cache too; got {weather.ToJsonString()}.");
  }

  internal sealed class IncomingLibrary : IDisposable
  {
    private readonly ThumbnailTestSupport.TestDatabase database = ThumbnailTestSupport.CreateDatabase();

    public IncomingLibrary()
    {
      var root = Directory.CreateDirectory(System.IO.Path.Combine(database.Root, "incoming")).FullName;
      var files = new[]
      {
        ("a", "2019/07/a.jpg"), ("b", "2019/07/b.jpg"), ("c", "2019/08/20190701_c.jpg"),
        ("d", "2020/01/d.jpg"), ("e", "e.mov"), ("f", "f.jpg"),
      };
      foreach (var (key, relativePath) in files)
      {
        LibraryTestRecords.AddFile(database.Path, JobId, root, relativePath, key, size: 1_000);
      }

      LibraryTestRecords.EnsureJob(database.Path, JobId, "discovery", "metadata_extraction", "generate_thumbnails");
      Execute($"""
          UPDATE jobs SET enabled_stages = '["discovery","metadata_extraction","resolve_metadata","generate_thumbnails"]', started_at = '2026-09-29T11:59:00.000Z' WHERE id = '{JobId}';
          UPDATE job_subtasks SET state = CASE stage_id WHEN 'discovery' THEN 'completed' ELSE 'running' END WHERE job_id = '{JobId}';
          UPDATE file_copies SET capture_role = 'motion_clip' WHERE id = 'file_copy_e';
          INSERT INTO subtask_counts (subtask_id, counter, label, total) VALUES
            ('subtask_discovery_{JobId}', 'new', '', 6), ('subtask_discovery_{JobId}', 'unchanged', '', 3), ('subtask_discovery_{JobId}', 'checked', '', 9);
          """);
      var states = new Dictionary<string, (string Extraction, string? Thumbnail)>
      {
        ["a"] = ("completed", "completed"),
        ["b"] = ("completed", "completed"),
        ["c"] = ("completed", "failed"),
        ["d"] = ("completed", "completed"),
        ["e"] = ("active", null),
        ["f"] = ("failed", "blocked"),
      };
      var index = 0;
      foreach (var (key, _) in files)
      {
        var (extraction, thumbnail) = states[key];
        Item("discovery", index, key, "completed");
        Item("metadata_extraction", index, key, extraction);
        if (thumbnail is not null)
        {
          Item("generate_thumbnails", index, key, thumbnail);
        }

        index++;
      }

      Resolve("a", "2019-07-01T10:00:00", "exif", "Canon", "Canon EOS 5D", 59.9, 10.7);
      Resolve("b", "2019-07-02T10:00:00", "exif", "Canon", "Canon EOS 5D", 60.0, 10.8);
      Resolve("c", "2019-07-01T09:00:00", "filename", "Apple", "iPhone 12 mini", null, null);
      Resolve("d", "2020-03-01T09:00:00", "filesystem", "Apple", "iPhone 12 mini", null, null);
      Resolve("e", "2021-05-01T09:00:00", "filesystem", null, null, null, null);
      Evidence("a", """{"media":{"exiftool":[{"XMP-mwg-rs:RegionName":["Anna","Bo"],"XMP-iptcExt:PersonInImage":"anna"}]}}""");
      Evidence("b", """{"media":{"exiftool":[{"XMP-mwg-rs:RegionType":"Face"}]},"sidecars":[{"name":"b.json","output":{"people":[{"name":"Anna"}]}}]}""");
      Evidence("c", """{"media":{"exiftool":[{"EXIF:Make":"Apple"}]}}""");
      Execute("""
          INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class, decode_path, encode_path, quality, settings, source_lineage)
          VALUES ('tier_a', 'file_copy_revision_a', 'small', 'a.jpg', 256, 192, 100, 'jpeg', '2026-09-29T12:00:00.000Z', 'derived_thumbnail', 'libvips-still', 'libvips', 80, '{}', '{}');
          """);
      using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
      using (var command = connection.CreateCommand())
      {
        ImportArrivals.Append(command, JobId, new[] { "minnex_item_a", "minnex_item_b", "minnex_item_e" }, "2026-09-29T12:00:00.000Z");
      }

      Assessments.Flagged.Add("minnex_item_b");
    }

    public TestAssessments Assessments { get; } = new();

    public string Path => database.Path;

    public ImportDigestService Service(Func<DateTimeOffset>? utcNow = null, bool refreshInBackground = false, IImportDigestPart? part = null, Func<long>? peopleVersion = null) =>
        new(database.Path, new[] { part ?? new CountingPart() }, Assessments, () => "http://127.0.0.1:1", utcNow, refreshInBackground, peopleVersion);

    /// <summary>An import of the same folder as the library's own, with no files yet.</summary>
    public void AddEmptyImport(string jobId)
    {
      LibraryTestRecords.EnsureJob(database.Path, jobId, "discovery", "metadata_extraction", "generate_thumbnails");
      Execute($"""
          UPDATE jobs SET enabled_stages = '["discovery","metadata_extraction","resolve_metadata","generate_thumbnails"]', started_at = '2026-09-29T11:59:00.000Z' WHERE id = '{jobId}';
          INSERT INTO job_source_folders (id, job_id, position, source_folder_id, relative_root, selected_path, created_at)
          SELECT 'job_source_folder_{jobId}', '{jobId}', 0, source_folder_id, relative_root, selected_path, created_at FROM job_source_folders WHERE job_id = '{JobId}' LIMIT 1;
          """);
    }

    public void Execute(string sql) => ThumbnailTestSupport.Execute(database.Path, sql);

    public void Dispose() => database.Dispose();

    private void Item(string stageId, int index, string key, string state)
    {
      var counterUpdate = state switch
      {
        "failed" => $"UPDATE job_subtasks SET failed_items = failed_items + 1 WHERE id = 'subtask_{stageId}_{JobId}';",
        "blocked" => $"UPDATE job_subtasks SET blocked_items = blocked_items + 1 WHERE id = 'subtask_{stageId}_{JobId}';",
        _ => string.Empty,
      };
      Execute($"""
          INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, discovered_file_id, minnex_item_id, item_index, state, created_at)
          VALUES ('subtask_{stageId}_{JobId}:{index}', 'subtask_{stageId}_{JobId}', '{JobId}', 'x', 'discovered_file_{key}', 'minnex_item_{key}', {index}, '{state}', '2026-09-29T12:00:00.000Z');
          {counterUpdate}
          """);
    }

    private void Resolve(string key, string capturedAt, string category, string? make, string? model, double? latitude, double? longitude)
    {
      using var connection = PipelineSqlite.OpenReadWrite(database.Path);
      using var command = connection.CreateCommand();
      command.CommandText = """
          INSERT INTO file_copy_resolutions (revision_id, captured_at, captured_at_precision, latitude, longitude, camera_make, camera_model, display_name, resolution_version, resolved_at)
          VALUES ($revision, $capturedAt, 'datetime', $lat, $lon, $make, $model, $revision, '1', '2026-09-29T12:00:00.000Z');
          INSERT INTO file_copy_provenance (revision_id, schema_version, evidence_version, resolve_job_id, resolved_at, conflict_count, null_field_count, doc)
          VALUES ($revision, 1, 1, $job, '2026-09-29T12:00:00.000Z', 0, 0, jsonb($doc));
          UPDATE minnex_items SET captured_at = $capturedAt WHERE id = 'minnex_item_' || $key;
          """;
      command.Parameters.AddWithValue("$revision", "file_copy_revision_" + key);
      command.Parameters.AddWithValue("$key", key);
      command.Parameters.AddWithValue("$capturedAt", capturedAt);
      command.Parameters.AddWithValue("$lat", (object?)latitude ?? DBNull.Value);
      command.Parameters.AddWithValue("$lon", (object?)longitude ?? DBNull.Value);
      command.Parameters.AddWithValue("$make", (object?)make ?? DBNull.Value);
      command.Parameters.AddWithValue("$model", (object?)model ?? DBNull.Value);
      command.Parameters.AddWithValue("$job", JobId);
      var doc = new JsonObject { ["fields"] = new JsonObject { ["captured_at"] = new JsonObject { ["value"] = capturedAt, ["by"] = "rule:x", ["category"] = category } } };
      command.Parameters.AddWithValue("$doc", doc.ToJsonString());
      command.ExecuteNonQuery();
    }

    private void Evidence(string key, string doc)
    {
      using var connection = PipelineSqlite.OpenReadWrite(database.Path);
      using var command = connection.CreateCommand();
      command.CommandText = """
          INSERT INTO file_evidence (revision_id, schema_version, evidence_version, extraction_job_id, extracted_at, doc)
          VALUES ($revision, 2, 1, $job, '2026-09-29T12:00:00.000Z', jsonb($doc));
          """;
      command.Parameters.AddWithValue("$revision", "file_copy_revision_" + key);
      command.Parameters.AddWithValue("$job", JobId);
      command.Parameters.AddWithValue("$doc", doc);
      command.ExecuteNonQuery();
    }
  }

  internal sealed class TestAssessments : IArrivalAssessments
  {
    public HashSet<string> Flagged { get; } = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, ArrivalReading> Read(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds) =>
        minnexItemIds.ToDictionary(id => id, id => new ArrivalReading(!Flagged.Contains(id), "photo", 55), StringComparer.Ordinal);
  }

  /// <summary>A digest part that cannot work the digest of one job out.</summary>
  private sealed class RefusingPart(string jobId) : IImportDigestPart
  {
    public void Fill(ImportDigestContext context, CancellationToken cancellationToken)
    {
      if (context.JobId == jobId)
      {
        throw new InvalidOperationException("This import cannot be read now.");
      }
    }
  }

  private static void AStoredDigestWithANewContinuationAnswersAtOnceAndRefreshesBehindIt()
  {
    using var library = new IncomingLibrary();
    var now = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    var stored = new JsonObject
    {
      ["jobId"] = JobId,
      ["jobState"] = "running",
      ["read"] = 5L,
      ["resumedBy"] = null,
      ["continuedBy"] = null,
      ["fromPart"] = 99,
    };
    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "INSERT INTO job_digests (job_id, digest, made_at) VALUES ($jobId, $digest, $madeAt);";
      command.Parameters.AddWithValue("$jobId", JobId);
      command.Parameters.AddWithValue("$digest", stored.ToJsonString());
      command.Parameters.AddWithValue("$madeAt", now.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
      command.ExecuteNonQuery();
    }

    LibraryTestRecords.EnsureJob(library.Path, "job_resume", "discovery");
    library.Execute($"UPDATE jobs SET source_job_id = '{JobId}', state = 'running', created_at = '2026-09-29T12:05:00.000Z' WHERE id = 'job_resume';");

    using var refreshStarted = new ManualResetEventSlim();
    using var allowRefresh = new ManualResetEventSlim();
    var part = new GatedPart(refreshStarted, allowRefresh);
    var service = library.Service(() => now, refreshInBackground: true, part: part);

    var first = service.Tallies(JobId)!;
    Require(first["fromPart"]!.GetValue<int>() == 99, $"Expected stored digest to answer at once before background refresh finishes; got fromPart={first["fromPart"]}.");
    Require(first["resumedBy"]?.GetValue<string>() == "job_resume" && first["continuedBy"]?.GetValue<string>() == "job_resume", $"Expected continuation fields to be updated at once; got resumedBy={first["resumedBy"]}, continuedBy={first["continuedBy"]}.");
    Require(refreshStarted.Wait(TimeSpan.FromSeconds(5)), "Expected background refresh to start.");

    allowRefresh.Set();
    var deadline = DateTime.UtcNow.AddSeconds(10);
    int fromPart;
    do
    {
      Thread.Sleep(20);
      fromPart = service.Tallies(JobId)!["fromPart"]!.GetValue<int>();
    }
    while (fromPart != 5 && DateTime.UtcNow < deadline);
    Require(fromPart == 5, $"Expected background refresh to replace the stored digest; got fromPart={fromPart}.");
  }

  private static void UncachedDigestWithBackgroundRefreshReturnsFastHeaderWithComputingTrue()
  {
    using var library = new IncomingLibrary();
    var now = new DateTimeOffset(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);
    using var refreshStarted = new ManualResetEventSlim();
    using var allowRefresh = new ManualResetEventSlim();
    var part = new GatedPart(refreshStarted, allowRefresh);
    var service = library.Service(() => now, refreshInBackground: true, part: part);

    var clock = System.Diagnostics.Stopwatch.StartNew();
    var fast = service.Tallies(JobId);
    clock.Stop();
    Require(fast is not null, "Uncached digest should immediately return a synthesized fast-header digest.");
    Require(fast!["computing"]?.GetValue<bool>() == true, $"Expected computing=true on uncached fallback; got {fast["computing"]}.");
    Require(fast["jobId"]?.GetValue<string>() == JobId, "Fast header must carry jobId.");
    Require(fast["jobState"]?.GetValue<string>() == "running", "Fast header must carry live jobState.");
    Require(fast["found"]?.GetValue<long>() == 6, $"Fast header must read found count from subtask_counts; got {fast["found"]}.");
    Require(fast["sourceFolders"]?.AsArray().Count == 1, "Fast header must carry sourceFolders.");
    Require(fast["years"] is JsonObject && fast["places"] is JsonArray && fast["devices"] is JsonArray && fast["faces"] is JsonObject, "Fast header must include empty breakdown containers so UI never throws on missing keys.");
    Require(clock.ElapsedMilliseconds < 1000, $"Fast header read must not block on ComputeGate; took {clock.ElapsedMilliseconds} ms.");
    Require(refreshStarted.Wait(TimeSpan.FromSeconds(5)), "Uncached fallback must queue background compute.");

    var fastJson = JsonNode.Parse(service.TalliesJson(JobId)!)!.AsObject();
    Require(fastJson["computing"]?.GetValue<bool>() == true, "TalliesJson must also report computing=true while background compute runs.");
    Require(service.Tallies("job_unknown") is null, "Unknown job must still return null with background refresh enabled.");

    allowRefresh.Set();
    var deadline = DateTime.UtcNow.AddSeconds(10);
    JsonObject? computed = null;
    while (DateTime.UtcNow < deadline)
    {
      computed = service.Tallies(JobId);
      if (computed?["computing"]?.GetValue<bool>() == false)
      {
        break;
      }

      Thread.Sleep(20);
    }

    Require(computed is not null && computed["computing"]?.GetValue<bool>() == false, "Once background compute completes, digest must report computing=false.");
    Require(computed!["fromPart"]?.GetValue<int>() == 5, $"Computed digest should carry full part data; got {computed["fromPart"]}.");
  }

  /// <summary>A digest part that waits for a signal so a test can prove reads do not block on background refresh.</summary>
  private sealed class GatedPart(ManualResetEventSlim started, ManualResetEventSlim release) : IImportDigestPart
  {
    public void Fill(ImportDigestContext context, CancellationToken cancellationToken)
    {
      started.Set();
      release.Wait(TimeSpan.FromSeconds(10), cancellationToken);
      context.Digest["fromPart"] = context.Items.Count;
    }
  }

  /// <summary>A digest part that writes how many items it was given.</summary>
  internal sealed class CountingPart : IImportDigestPart
  {
    private int fills;

    /// <summary>How many digests were worked out with this part.</summary>
    public int Fills => Volatile.Read(ref fills);

    public void Fill(ImportDigestContext context, CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref fills);
      context.Digest["fromPart"] = context.Items.Count;
    }
  }
}
