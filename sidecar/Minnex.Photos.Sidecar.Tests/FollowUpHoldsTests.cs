using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The engine's follow-ups wait for what they would otherwise redo or repeat: a photo an import scanned in waits until
/// the import is done with every file of it, the files of a photo merged into it too, or ended, and so does a photo of
/// the library while the import works on a file that joined it, but not one of an import from before the engine
/// numbered its items; a follow-up asked for after the engine started again still waits for the job its derivation
/// already has; and one whose job the user paused does not.
/// </summary>
internal static class FollowUpHoldsTests
{
  private const string ImportJobId = "job_import";
  private static readonly DateTimeOffset Start = new(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);

  public static void Run()
  {
    PhotosAnImportScannedInWaitUntilTheImportIsDoneWithThem();
    AFollowUpGoesOnceTheImportIsDoneWithItsPhotoWhileTheImportRuns();
    AFollowUpWaitsForEveryFileOfItsPhotoInTheImport();
    AnImportFromBeforeTheEngineNumberedItsItemsHoldsBackOnlyWhatItsRerunWorksOn();
    APhotoThatTakesInAnotherWaitsForTheOthersItemsToo();
    APhotoARerunHeldGoesWhenTheRerunEndsWhileItsImportRunsOn();
    AFollowUpAfterARestartWaitsForTheJobItsDerivationHas();
    APausedJobDoesNotHoldBackTheNextRequestsOfItsDerivation();
    ARequestThatWaitedForAJobMakesNoJobForPhotosThatNoLongerNeedIt();
    Console.WriteLine("Follow-up hold tests passed.");
  }

  /// <summary>
  /// An import that scans folders made two photos and found a file that joined a photo the library had: each is held
  /// until the import is done with its file, the photo of the library too, as the import still works on the file that
  /// joined it, and those still held go once the import ended. A photo that only arrived in Incoming is still held: its
  /// other steps have not ended.
  /// </summary>
  private static void PhotosAnImportScannedInWaitUntilTheImportIsDoneWithThem()
  {
    using var intent = new IntentTestLibrary();
    using (var connection = intent.Open())
    {
      AddScanningImport(connection);
      AddPhoto(connection, "minnex_item_older", "2026-10-01T09:00:00.000Z", itemIndex: 0);
      AddPhoto(connection, "minnex_item_first", "2026-10-03T12:01:00.000Z", itemIndex: 1);
      AddPhoto(connection, "minnex_item_second", "2026-10-03T12:02:00.000Z", itemIndex: 2);
      AddPhoto(connection, "minnex_item_elsewhere", "2026-10-03T12:03:00.000Z", itemIndex: null);
    }

    var holds = new ImportFollowUpHolds();
    var asked = new[] { "minnex_item_older", "minnex_item_first", "minnex_item_second", "minnex_item_elsewhere" };
    using (var connection = PipelineSqlite.OpenRead(intent.Path))
    {
      Require(holds.Refresh(connection).ImportStarted, "The first read sees the import start.");
      Require(asked.All(minnexItemId => !holds.Known(minnexItemId)), "While an import runs, a photo is looked up before its follow-up goes.");
      holds.Check(connection, asked);
      Require(holds.Holds("minnex_item_first") && holds.Holds("minnex_item_second"), "The photos the import made wait.");
      Require(holds.Holds("minnex_item_older"), "A photo of the library that one of the import's files joined waits while the import works on that file.");
      Require(!holds.Holds("minnex_item_elsewhere"), "A photo the import did not find does not wait.");
      Require(asked.All(holds.Known), "Every photo was looked up once.");
    }

    using (var connection = intent.Open())
    {
      Execute(connection, "INSERT INTO job_arrivals (job_id, seq, minnex_item_id, arrived_at) VALUES ($import, 1, 'minnex_item_second', '2026-10-03T12:04:00.000Z');");
      EndOwnSteps(connection, ImportJobId, itemIndex: 1, "minnex_item_first");
    }

    using (var connection = PipelineSqlite.OpenRead(intent.Path))
    {
      var change = holds.Refresh(connection);
      Require(
          change.Released.SequenceEqual(new[] { "minnex_item_first" }) && change.Ended.Count == 0 && !change.ImportStarted,
          $"The photo the import is done with is let go, and no import ended or started; let go {string.Join(", ", change.Released)}.");
      Require(!holds.Holds("minnex_item_first") && holds.Holds("minnex_item_second"), "A photo the import is done with goes; the one that only arrived still waits.");
    }

    using (var connection = intent.Open())
    {
      Execute(connection, "UPDATE jobs SET state = 'cancelled' WHERE id = $import;");
    }

    using (var connection = PipelineSqlite.OpenRead(intent.Path))
    {
      var change = holds.Refresh(connection);
      Require(
          change.Released.Order(StringComparer.Ordinal).SequenceEqual(new[] { "minnex_item_older", "minnex_item_second" }) && change.Ended.SetEquals(change.Released),
          $"The import that ended lets its waiting photos go; it let go {string.Join(", ", change.Released)}.");
      Require(!holds.Holds("minnex_item_second") && holds.Known("minnex_item_second"), "Without an import nothing waits.");
    }
  }

  /// <summary>
  /// The import asks for the days and trips of a photo it is still working on: the follow-up waits, and once the import
  /// is done with the photo it becomes a job while the import goes on with its other photos.
  /// </summary>
  private static void AFollowUpGoesOnceTheImportIsDoneWithItsPhotoWhileTheImportRuns()
  {
    using var intent = new IntentTestLibrary();
    var clock = Start;
    var minnexItem = PipelineReferenceStages.MinnexItemIdField;
    var registry = new InMemoryStageRegistry(
        new[] { Stage("summarize_days", minnexItem, "day_summary"), Stage("find_trips", minnexItem, "trip_id"), Stage(ImportArrivals.FeedingStageId, minnexItem, "sensitivity_state") },
        new[] { minnexItem });
    var jobs = new PipelineJobCreationService(intent.Path, registry, () => clock);
    using (var connection = intent.Open())
    {
      Execute(connection, "INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at) VALUES ('minnex_item_inside', 'file_copy_inside', 'inside.jpg', '2026-10-03T11:00:00.000Z', '2026-10-03T11:00:00.000Z');");
    }

    var import = jobs.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Photos",
        new[] { new StageId(ImportArrivals.FeedingStageId) },
        SeedItems: new[] { new PipelineSeedItem(MinnexItemId: "minnex_item_inside") })).JobId;
    var requests = new EngineDerivationRequests(intent.Path);
    var dispatcher = new IntentDerivationDispatcher(intent.Path, intent.Service, jobs, registry, () => { }, utcNow: () => clock, engineRequests: requests);
    try
    {
      string[] Holding() => intent.Rows("SELECT DISTINCT job_id FROM job_subtask_items WHERE minnex_item_id = 'minnex_item_inside' AND job_id <> $import;", ("$import", import)).ToArray();
      requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { "minnex_item_inside" }, EngineReason.ForImport(import, EngineDerivationRequests.DaysAndTrips));
      dispatcher.RunPass();
      clock += TimeSpan.FromSeconds(1);
      dispatcher.RunPass();
      Require(Holding().Length == 0, "The follow-up of a photo the import still works on waits.");

      using (var connection = intent.Open())
      {
        EndOwnSteps(connection, import, itemIndex: 0, "minnex_item_inside");
      }

      dispatcher.RunPass();
      clock += TimeSpan.FromSeconds(1);
      dispatcher.RunPass();
      Require(Holding().Length == 1, "Once the import is done with the photo, its follow-up becomes a job while the import runs.");
      Require(intent.Scalar<string>("SELECT state FROM jobs WHERE id = $import;", ("$import", import)) == "pending", "The import has not ended.");
    }
    finally
    {
      dispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
  }

  /// <summary>
  /// An import finds two files of one photo, a picture and the clip it was taken with. The clip's own steps end first,
  /// while the picture still waits for one of its own: the follow-up the import asked for the photo waits until the
  /// picture's own steps end too, and then becomes a job while the import still runs a step that learns from the photos.
  /// </summary>
  private static void AFollowUpWaitsForEveryFileOfItsPhotoInTheImport()
  {
    using var intent = new IntentTestLibrary();
    var clock = Start;
    const string Photo = "minnex_item_pair";
    var minnexItem = PipelineReferenceStages.MinnexItemIdField;
    var path = PipelineReferenceStages.DiscoveredFilePathField;
    var read = new FieldName("file_read");
    var detail = new FieldName("file_detail");
    var registry = new InMemoryStageRegistry(
        new[]
        {
          PipelineReferenceStages.CreateDiscoveryContract(),
          Contract("read_file", new[] { path }, new[] { read, detail }, PipelineExecutionClass.StreamingItemWorker),
          Contract("read_detail", new[] { detail }, new[] { new FieldName("detail_read") }, PipelineExecutionClass.StreamingItemWorker),
          Contract("learn_photos", new[] { read }, new[] { new FieldName("photos_learnt") }, PipelineExecutionClass.ConvergenceSweep),
          Stage("summarize_days", minnexItem, "day_summary"),
          Stage("find_trips", minnexItem, "trip_id"),
        },
        new[] { minnexItem });
    var jobs = new PipelineJobCreationService(intent.Path, registry, () => clock);
    var folder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(intent.Path)!, "Photos")).FullName;
    using var jobParams = JsonDocument.Parse(JsonSerializer.Serialize(new { sourceFolders = new[] { folder } }));
    var import = jobs.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Photos",
        new[] { PipelineReferenceStages.DiscoveryStageId, new StageId("read_file"), new StageId("read_detail"), new StageId("learn_photos") },
        ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 8),
        JobParams: jobParams.RootElement.Clone())).JobId;
    using (var connection = intent.Open())
    {
      Execute(connection, $"""
          INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at)
          VALUES ('{Photo}', 'file_copy_picture', 'IMG_0001.HEIC', '2026-10-03T12:00:01.000Z', '2026-10-03T12:00:01.000Z');
          """, import);
      foreach (var name in new[] { "picture", "clip" })
      {
        Execute(connection, $"""
            INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, first_seen_at, state_changed_at)
            VALUES ('file_copy_{name}', 'source_folder_test', '{name}', '', '{name}', 'jpeg', '{Photo}', 'present', 1, 0, '2026-10-03T12:00:01.000Z', '2026-10-03T12:00:01.000Z');
            INSERT INTO discovered_files (id, job_id, job_source_folder_id, file_copy_id, revision_id, outcome, relative_path, file_size, file_modified_date, file_format, discovered_at)
            VALUES ('discovered_file_{name}', $import, 'job_source_folder_test', 'file_copy_{name}', 'revision_{name}', 'new', '{name}', 1, '2026-10-03T12:00:00.000Z', 'jpeg', '2026-10-03T12:00:01.000Z');
            """, import);
      }
    }

    using var detailGate = new SemaphoreSlim(0);
    using var learnGate = new SemaphoreSlim(0);
    var scheduler = new PipelineSchedulerService(
        intent.Path,
        new PipelineSchedulerOptions(8, ConvergenceBudget: 2, LaneBudget: 8),
        () => clock,
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[]
        {
          new PictureAndClip(Photo),
          // Only the picture has a detail to read; the clip's own steps end with this step.
          new Step("read_file", item => item.ItemIndex == 0 ? new[] { read, detail } : new[] { read }),
          new Step("read_detail", _ => new[] { new FieldName("detail_read") }, detailGate),
          new Step("learn_photos", _ => new[] { new FieldName("photos_learnt") }, learnGate),
          new Step("summarize_days", _ => new[] { new FieldName("day_summary") }),
          new Step("find_trips", _ => new[] { new FieldName("trip_id") }),
        }));
    var requests = new EngineDerivationRequests(intent.Path);
    var dispatcher = new IntentDerivationDispatcher(intent.Path, intent.Service, jobs, registry, scheduler.Wake, utcNow: () => clock, engineRequests: requests);
    string[] Holding() => intent.Rows("SELECT DISTINCT job_id FROM job_subtask_items WHERE minnex_item_id = $photo AND job_id <> $import;", ("$photo", Photo), ("$import", import)).ToArray();
    string RowState(string stageId, int itemIndex) =>
        intent.Scalar<string>("SELECT state FROM job_subtask_items WHERE id = $id;", ("$id", PipelineItemIds.For($"subtask_{import}_{stageId}", itemIndex)));
    var tick = Task.Run(scheduler.Tick);
    try
    {
      WaitUntil(() => RowState("read_detail", 1) == "blocked" && RowState("read_detail", 0) == "active", "The clip's own steps end while the picture's last own step runs.");
      requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { Photo }, EngineReason.ForImport(import, EngineDerivationRequests.DaysAndTrips));
      dispatcher.RunPass();
      clock += TimeSpan.FromSeconds(1);
      dispatcher.RunPass();
      Require(Holding().Length == 0, "The follow-up of the photo waits while the import still works on one of its files.");

      detailGate.Release();
      WaitUntil(() => RowState("read_detail", 0) == "completed", "The picture's last own step ends.");
      dispatcher.RunPass();
      clock += TimeSpan.FromSeconds(1);
      dispatcher.RunPass();
      Require(Holding().Length == 1, "Once the import is done with both files of the photo, its follow-up becomes a job.");
      Require(intent.Scalar<string>("SELECT state FROM jobs WHERE id = $import;", ("$import", import)) == "running", "The import still runs the step that learns from the photos.");
    }
    finally
    {
      detailGate.Release(10);
      learnGate.Release(10);
      tick.GetAwaiter().GetResult();
      dispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
  }

  /// <summary>
  /// A paused import from before the engine numbered the items of each photo, as a library made then has it: one photo
  /// it finished, one it still has to read. Neither waits, the photo it finished least of all: the import numbered no
  /// item, so it holds nothing back. The import ends with the second photo failed and a rerun goes on with it: the
  /// rerun numbers its item, so that photo waits until the rerun is done with it, and the finished photo, which the
  /// rerun never touches, still does not wait.
  /// </summary>
  private static void AnImportFromBeforeTheEngineNumberedItsItemsHoldsBackOnlyWhatItsRerunWorksOn()
  {
    using var intent = new IntentTestLibrary();
    var clock = Start;
    var minnexItem = PipelineReferenceStages.MinnexItemIdField;
    var registry = new InMemoryStageRegistry(
        new[]
        {
          Stage("read", minnexItem, "read_item"),
          Contract("learn", new[] { new FieldName("read_item") }, new[] { new FieldName("learnt_item") }, PipelineExecutionClass.ConvergenceSweep),
        },
        new[] { minnexItem });
    var jobs = new PipelineJobCreationService(intent.Path, registry, () => clock);
    using (var connection = intent.Open())
    {
      AddPhoto(connection, "minnex_item_finished", "2026-10-03T11:00:00.000Z", itemIndex: null);
      AddPhoto(connection, "minnex_item_unread", "2026-10-03T11:00:00.000Z", itemIndex: null);
    }

    var import = jobs.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Photos",
        new[] { new StageId("read"), new StageId("learn") },
        SeedItems: new[] { new PipelineSeedItem(MinnexItemId: "minnex_item_finished"), new PipelineSeedItem(MinnexItemId: "minnex_item_unread") })).JobId;
    using (var connection = intent.Open())
    {
      Execute(connection, """
          DELETE FROM job_photo_items WHERE job_id = $import;
          UPDATE job_subtask_items SET state = 'completed' WHERE job_id = $import AND minnex_item_id = 'minnex_item_finished';
          UPDATE jobs SET state = 'paused' WHERE id = $import;
          """, import);
    }

    var holds = new ImportFollowUpHolds();
    var asked = new[] { "minnex_item_finished", "minnex_item_unread" };
    using (var connection = PipelineSqlite.OpenRead(intent.Path))
    {
      Require(holds.Refresh(connection).ImportStarted, "The first read sees the paused import.");
      holds.Check(connection, asked);
      Require(!holds.Holds("minnex_item_finished"), "The follow-up of a photo the import finished before the engine numbered its items does not wait.");
      Require(!holds.Holds("minnex_item_unread"), "Nor does any other photo of it: the import numbered none of its items.");
    }

    using (var connection = intent.Open())
    {
      Execute(connection, """
          UPDATE job_subtask_items SET state = 'failed' WHERE job_id = $import AND minnex_item_id = 'minnex_item_unread';
          UPDATE jobs SET state = 'completed_with_errors', completed_at = '2026-10-03T12:10:00.000Z' WHERE id = $import;
          """, import);
    }

    clock += TimeSpan.FromMinutes(15);
    var rerun = new PipelineRerunService(intent.Path, registry, () => clock).CreateRerun(new PipelineRerunCreationRequest(import, RerunScope.Failed)).JobId;
    Require(
        intent.Rows("SELECT minnex_item_id || ':' || item_index FROM job_photo_items WHERE job_id = $rerun;", ("$rerun", rerun)).SequenceEqual(new[] { "minnex_item_unread:1" }),
        "The rerun numbers the item it goes on with, by the item's number in the import.");
    using (var connection = PipelineSqlite.OpenRead(intent.Path))
    {
      Require(holds.Refresh(connection).ImportStarted, "The rerun starts a job of the import.");
      holds.Check(connection, asked);
      Require(holds.Holds("minnex_item_unread"), "The photo the rerun reads again waits.");
      Require(!holds.Holds("minnex_item_finished"), "The photo the rerun never touches does not wait.");
    }

    using (var connection = intent.Open())
    {
      EndOwnSteps(connection, rerun, itemIndex: 1, "minnex_item_unread");
    }

    using (var connection = PipelineSqlite.OpenRead(intent.Path))
    {
      var change = holds.Refresh(connection);
      Require(change.Released.SequenceEqual(new[] { "minnex_item_unread" }) && change.Ended.Count == 0, $"Once the rerun is done with the photo it goes; let go {string.Join(", ", change.Released)}.");
    }
  }

  /// <summary>
  /// An import runs, and a rerun goes on with one of its photos beside it. The photo waits while the rerun reads it;
  /// once the user stops the rerun, the photo no longer waits, although the import runs on and the rerun's row of it
  /// was never read.
  /// </summary>
  private static void APhotoARerunHeldGoesWhenTheRerunEndsWhileItsImportRunsOn()
  {
    using var intent = new IntentTestLibrary();
    using (var connection = intent.Open())
    {
      AddScanningImport(connection);
      AddPhoto(connection, "minnex_item_again", "2026-10-03T12:01:00.000Z", itemIndex: null);
      Execute(connection, """
          INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, profile, parallelism_config, created_at, source_job_id)
          VALUES ('job_rerun', 'rerun', 'Photos again', 'running', '[]', '[]', '{"nodes":[],"edges":[]}', 'standard', '{}', '2026-10-03T12:20:00.000Z', $import);
          INSERT INTO job_subtasks (id, job_id, stage_id, display_name, execution_class, state, created_at)
          VALUES ('subtask_job_rerun_read', 'job_rerun', 'read', 'Read', 'streaming-item-worker', 'running', '2026-10-03T12:20:00.000Z');
          INSERT INTO job_photo_items (job_id, minnex_item_id, item_index) VALUES ('job_rerun', 'minnex_item_again', 4);
          INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at)
          VALUES ('subtask_job_rerun_read:4', 'subtask_job_rerun_read', 'job_rerun', 'minnex_item_again', 4, 'ready', '2026-10-03T12:20:00.000Z');
          """);
    }

    var holds = new ImportFollowUpHolds();
    using (var connection = PipelineSqlite.OpenRead(intent.Path))
    {
      holds.Refresh(connection);
      holds.Check(connection, new[] { "minnex_item_again" });
      Require(holds.Holds("minnex_item_again"), "The photo the rerun reads waits.");
    }

    using (var connection = intent.Open())
    {
      Execute(connection, "UPDATE jobs SET state = 'cancelled' WHERE id = 'job_rerun';");
    }

    using (var connection = PipelineSqlite.OpenRead(intent.Path))
    {
      var change = holds.Refresh(connection);
      Require(
          change.Released.SequenceEqual(new[] { "minnex_item_again" }) && change.Ended.Count == 0,
          $"Once the rerun ended the photo goes, while its import runs on; let go {string.Join(", ", change.Released)}.");
    }
  }

  /// <summary>
  /// An import made two photos and is done with the first, whose follow-up does not wait, while the second's does. The
  /// copy pass merges the second into the first: the first photo now has the second's file, which the import still
  /// reads, so it is looked up again and waits, as the second does under the first's id; both go once the import is
  /// done with that file.
  /// </summary>
  private static void APhotoThatTakesInAnotherWaitsForTheOthersItemsToo()
  {
    using var intent = new IntentTestLibrary();
    using (var connection = intent.Open())
    {
      AddScanningImport(connection);
      AddPhoto(connection, "minnex_item_first", "2026-10-03T12:01:00.000Z", itemIndex: 0);
      AddPhoto(connection, "minnex_item_copy", "2026-10-03T12:02:00.000Z", itemIndex: 1);
      EndOwnSteps(connection, ImportJobId, itemIndex: 0, "minnex_item_first");
    }

    var holds = new ImportFollowUpHolds();
    var asked = new[] { "minnex_item_first", "minnex_item_copy" };
    using (var connection = PipelineSqlite.OpenRead(intent.Path))
    {
      holds.Refresh(connection);
      holds.Check(connection, asked);
      Require(!holds.Holds("minnex_item_first") && holds.Holds("minnex_item_copy"), "The photo the import is done with does not wait; the one it still reads does.");
    }

    Require(new MinnexItemService(intent.Path).Merge("minnex_item_first", "minnex_item_copy", "copy_detection") == "minnex_item_first", "The copy joins the photo made first.");
    using (var connection = PipelineSqlite.OpenRead(intent.Path))
    {
      var change = holds.Refresh(connection);
      Require(change.Merged.SequenceEqual(new[] { "minnex_item_first" }) && change.Released.Count == 0, $"The photo that took in the copy is looked up again; got {string.Join(", ", change.Merged)}.");
      Require(!holds.Known("minnex_item_first"), "Until it is looked up again its follow-up waits.");
      holds.Check(connection, change.Merged);
      Require(holds.Holds("minnex_item_first") && holds.Holds("minnex_item_copy"), "Both wait while the import still reads the copy's file.");
    }

    using (var connection = intent.Open())
    {
      EndOwnSteps(connection, ImportJobId, itemIndex: 1, "minnex_item_copy");
    }

    using (var connection = PipelineSqlite.OpenRead(intent.Path))
    {
      var change = holds.Refresh(connection);
      Require(
          change.Released.Order(StringComparer.Ordinal).SequenceEqual(new[] { "minnex_item_copy", "minnex_item_first" }),
          $"Once the import is done with the copy's file, both go; let go {string.Join(", ", change.Released)}.");
    }
  }

  /// <summary>
  /// The days and trips of a photo run in a job when the engine stops. After the start, a request of the same derivation
  /// and reason for another photo waits for that job, as it would have without the stop, and becomes one job once it
  /// ended.
  /// </summary>
  private static void AFollowUpAfterARestartWaitsForTheJobItsDerivationHas()
  {
    using var intent = new IntentTestLibrary();
    var clock = Start;
    var minnexItem = PipelineReferenceStages.MinnexItemIdField;
    var registry = new InMemoryStageRegistry(
        new[] { Stage("summarize_days", minnexItem, "day_summary"), Stage("find_trips", minnexItem, "trip_id") },
        new[] { minnexItem });
    var jobs = new PipelineJobCreationService(intent.Path, registry, () => clock);
    using (var connection = intent.Open())
    {
      foreach (var name in new[] { "first", "second" })
      {
        Execute(connection, $"INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at) VALUES ('minnex_item_{name}', 'file_copy_{name}', '{name}.jpg', '2026-10-03T11:00:00.000Z', '2026-10-03T11:00:00.000Z');");
      }
    }

    var reason = EngineReason.ForImport(ImportJobId, EngineDerivationRequests.DaysAndTrips);
    string running;
    var before = new EngineDerivationRequests(intent.Path);
    var first = new IntentDerivationDispatcher(intent.Path, intent.Service, jobs, registry, () => { }, utcNow: () => clock, engineRequests: before);
    try
    {
      before.Request(EngineDerivationRequests.DaysAndTrips, new[] { "minnex_item_first" }, reason);
      first.RunPass();
      clock += TimeSpan.FromSeconds(1);
      running = first.RunPass().JobIds.Single();
    }
    finally
    {
      first.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    var after = new EngineDerivationRequests(intent.Path);
    var second = new IntentDerivationDispatcher(intent.Path, intent.Service, jobs, registry, () => { }, utcNow: () => clock, engineRequests: after);
    try
    {
      second.RunPass();
      after.Request(EngineDerivationRequests.DaysAndTrips, new[] { "minnex_item_second" }, reason);
      second.RunPass();
      clock += TimeSpan.FromSeconds(1);
      Require(second.RunPass().JobIds.Count == 0, "After the start, the request waits for the job its derivation and reason already have.");
      using (var connection = intent.Open())
      {
        Execute(connection, $"UPDATE jobs SET state = 'completed', completed_at = '2026-10-03T12:30:00.000Z' WHERE id = '{running}';");
      }

      var made = second.RunPass().JobIds;
      Require(made.Count == 1, $"Once that job ended, the waiting request becomes one job; got {made.Count}.");
      Require(
          intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id;", ("$id", made[0])).SequenceEqual(new[] { "minnex_item_second" }),
          "The job holds the photo that waited.");
    }
    finally
    {
      second.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
  }

  /// <summary>
  /// The days and trips of a photo run in a job that the user pauses. A request of the same derivation and reason for
  /// another photo does not wait until the job is resumed: it becomes a job of its own.
  /// </summary>
  private static void APausedJobDoesNotHoldBackTheNextRequestsOfItsDerivation()
  {
    using var intent = new IntentTestLibrary();
    var clock = Start;
    var minnexItem = PipelineReferenceStages.MinnexItemIdField;
    var registry = new InMemoryStageRegistry(
        new[] { Stage("summarize_days", minnexItem, "day_summary"), Stage("find_trips", minnexItem, "trip_id") },
        new[] { minnexItem });
    var jobs = new PipelineJobCreationService(intent.Path, registry, () => clock);
    using (var connection = intent.Open())
    {
      foreach (var name in new[] { "first", "second" })
      {
        Execute(connection, $"INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at) VALUES ('minnex_item_{name}', 'file_copy_{name}', '{name}.jpg', '2026-10-03T11:00:00.000Z', '2026-10-03T11:00:00.000Z');");
      }
    }

    var reason = EngineReason.ForImport(ImportJobId, EngineDerivationRequests.DaysAndTrips);
    var requests = new EngineDerivationRequests(intent.Path);
    var dispatcher = new IntentDerivationDispatcher(intent.Path, intent.Service, jobs, registry, () => { }, utcNow: () => clock, engineRequests: requests);
    try
    {
      requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { "minnex_item_first" }, reason);
      dispatcher.RunPass();
      clock += TimeSpan.FromSeconds(1);
      var paused = dispatcher.RunPass().JobIds.Single();
      using (var connection = intent.Open())
      {
        Execute(connection, $"UPDATE jobs SET state = 'paused' WHERE id = '{paused}';");
      }

      requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { "minnex_item_second" }, reason);
      dispatcher.RunPass();
      clock += TimeSpan.FromSeconds(1);
      var made = dispatcher.RunPass().JobIds;
      Require(made.Count == 1, $"While the derivation's job is paused, the next request becomes a job of its own; got {made.Count}.");
      Require(
          intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id;", ("$id", made[0])).SequenceEqual(new[] { "minnex_item_second" }),
          "The job holds the photo that was asked for.");
    }
    finally
    {
      dispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
  }

  /// <summary>
  /// A running import that scans folders, started at noon, with one step of the photo's own (read) and a step that
  /// learns from the photos.
  /// </summary>
  private static void AddScanningImport(SqliteConnection connection) => Execute(connection, """
      INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, profile, parallelism_config, created_at)
      VALUES ($import, 'import', 'Photos', 'running', '[]', '[]', '{"nodes":[],"edges":[]}', 'standard', '{}', '2026-10-03T12:00:00.000Z');
      INSERT INTO job_subtasks (id, job_id, stage_id, display_name, execution_class, state, created_at) VALUES
          ('subtask_job_import_discovery', $import, 'discovery', 'Discovery', 'streaming-item-worker', 'completed', '2026-10-03T12:00:00.000Z'),
          ('subtask_job_import_read', $import, 'read', 'Read', 'streaming-item-worker', 'running', '2026-10-03T12:00:00.000Z'),
          ('subtask_job_import_learn', $import, 'learn', 'Learn', 'convergence-sweep', 'pending', '2026-10-03T12:00:00.000Z');
      """);

  /// <summary>
  /// A photo; with <paramref name="itemIndex"/>, one the import made an item of that is still at its read step and
  /// waits for the step that learns from it.
  /// </summary>
  private static void AddPhoto(SqliteConnection connection, string minnexItemId, string createdAt, int? itemIndex)
  {
    Execute(connection, $"""
        INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at)
        VALUES ('{minnexItemId}', 'file_copy_{minnexItemId}', '{minnexItemId}.jpg', '{createdAt}', '{createdAt}');
        """);
    if (itemIndex is { } index)
    {
      Execute(connection, $"""
          INSERT INTO job_photo_items (job_id, minnex_item_id, item_index) VALUES ($import, '{minnexItemId}', {index});
          INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at) VALUES
              ('subtask_job_import_discovery:{index}', 'subtask_job_import_discovery', $import, '{minnexItemId}', {index}, 'completed', '{createdAt}'),
              ('subtask_job_import_read:{index}', 'subtask_job_import_read', $import, '{minnexItemId}', {index}, 'ready', '{createdAt}'),
              ('subtask_job_import_learn:{index}', 'subtask_job_import_learn', $import, '{minnexItemId}', {index}, 'ready', '{createdAt}');
          """);
    }
  }

  /// <summary>
  /// Ends the own steps of an item of a job as the engine does: its rows there are done, the item is numbered done. Its
  /// rows in the steps that learn from the photos stay open.
  /// </summary>
  private static void EndOwnSteps(SqliteConnection connection, string jobId, int itemIndex, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        UPDATE job_subtask_items SET state = 'completed'
        WHERE job_id = $job AND item_index = $index AND subtask_id IN (SELECT id FROM job_subtasks WHERE job_id = $job AND execution_class <> 'convergence-sweep');
        INSERT INTO job_items_done (job_id, seq, item_index, minnex_item_id, done_at)
        VALUES ($job, (SELECT COALESCE(MAX(seq), 0) + 1 FROM job_items_done WHERE job_id = $job), $index, $photo, '2026-10-03T12:05:00.000Z');
        """;
    command.Parameters.AddWithValue("$job", jobId);
    command.Parameters.AddWithValue("$index", itemIndex);
    command.Parameters.AddWithValue("$photo", minnexItemId);
    command.ExecuteNonQuery();
  }

  /// <summary>Runs SQL on a connection that leaves foreign keys unchecked, so a test writes only the rows the holds read.</summary>
  /// <summary>
  /// The check for places named from other geodata asks again, at a start or after a map download, for photos a job is
  /// still naming. The request waits for that job. When the job ended and named them, the request makes no second job
  /// for them; a photo that still needs its place named gets its job.
  /// </summary>
  private static void ARequestThatWaitedForAJobMakesNoJobForPhotosThatNoLongerNeedIt()
  {
    using var intent = new IntentTestLibrary();
    var clock = Start;
    var minnexItem = PipelineReferenceStages.MinnexItemIdField;
    var registry = new InMemoryStageRegistry(
        new[] { Stage("name_places", minnexItem, "place_id"), Stage("summarize_days", minnexItem, "day_summary"), Stage("find_trips", minnexItem, "trip_id") },
        new[] { minnexItem });
    var jobs = new PipelineJobCreationService(intent.Path, registry, () => clock);
    var photos = new[] { "minnex_item_one", "minnex_item_three", "minnex_item_two" };
    using (var connection = intent.Open())
    {
      foreach (var id in photos)
      {
        Execute(connection, $"INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at) VALUES ('{id}', 'file_copy_{id}', '{id}.jpg', '2026-10-03T11:00:00.000Z', '2026-10-03T11:00:00.000Z');");
      }
    }

    // What the first job has not named yet: every photo at first.
    var stale = new HashSet<string>(photos, StringComparer.Ordinal);
    var asked = new List<string>();
    var requests = new EngineDerivationRequests(intent.Path)
    {
      StillNeeded = (derivation, _, ids) =>
      {
        asked.Add(derivation);
        return ids.Where(stale.Contains).ToArray();
      },
    };
    var reason = EngineReason.ForLibrary(EngineReason.MapDataTopic);
    var dispatcher = new IntentDerivationDispatcher(intent.Path, intent.Service, jobs, registry, () => { }, utcNow: () => clock, engineRequests: requests);
    try
    {
      requests.Request(EngineDerivationRequests.PlaceNames, photos, reason);
      dispatcher.RunPass();
      clock += TimeSpan.FromSeconds(1);
      var first = dispatcher.RunPass().JobIds.Single();
      Require(
          intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id ORDER BY 1;", ("$id", first)).SequenceEqual(photos),
          "The first request names every photo.");

      // The check asks again while the job runs: it finds the photos the job has not come to.
      requests.Request(EngineDerivationRequests.PlaceNames, photos, reason);
      dispatcher.RunPass();
      clock += TimeSpan.FromSeconds(1);
      Require(dispatcher.RunPass().JobIds.Count == 0, "The request waits while the job has its photos.");

      // The job names two of them and ends; one is still named from other geodata (its map came while the job ran).
      stale.Remove("minnex_item_one");
      stale.Remove("minnex_item_two");
      using (var connection = intent.Open())
      {
        Execute(connection, $"UPDATE jobs SET state = 'completed', completed_at = '2026-10-03T12:30:00.000Z' WHERE id = '{first}';");
      }

      var made = dispatcher.RunPass().JobIds.ToList();
      clock += TimeSpan.FromSeconds(1);
      made.AddRange(dispatcher.RunPass().JobIds);
      Require(made.Count == 1, $"The photos that still need it get one job; got {made.Count}.");
      Require(
          intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id;", ("$id", made[0])).SequenceEqual(new[] { "minnex_item_three" }),
          "The second job names only the photo that is still named from other geodata, not the photos the first job named.");
      Require(asked.Count > 0 && asked.All(derivation => derivation == EngineDerivationRequests.PlaceNames), "The check is asked with the derivation of the request.");

      // Asked once more after everything is named: no job at all, and nothing left waiting.
      stale.Clear();
      using (var connection = intent.Open())
      {
        Execute(connection, $"UPDATE jobs SET state = 'completed', completed_at = '2026-10-03T12:40:00.000Z' WHERE id = '{made[0]}';");
      }

      dispatcher.RunPass();
      requests.Request(EngineDerivationRequests.PlaceNames, photos, reason);
      dispatcher.RunPass();
      clock += TimeSpan.FromSeconds(1);
      Require(dispatcher.RunPass().JobIds.Count == 0, "A request for photos that are all named makes no job.");
      Require(!requests.AnyPending, "The request is settled, not left waiting.");
      Require(intent.Scalar<long>("SELECT COUNT(*) FROM engine_requests WHERE job_id IS NULL;") == 0, "No row of the request stays waiting in the library.");
    }
    finally
    {
      dispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
  }

  private static void Execute(SqliteConnection connection, string sql, string importJobId = ImportJobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA foreign_keys = OFF; " + sql;
    command.Parameters.AddWithValue("$import", importJobId);
    command.ExecuteNonQuery();
  }

  private static StageContract Stage(string stageId, FieldName requires, string produces) =>
      Contract(stageId, new[] { requires }, new[] { new FieldName(produces) }, PipelineExecutionClass.StreamingItemWorker);

  private static StageContract Contract(string stageId, IReadOnlyList<FieldName> requires, IReadOnlyList<FieldName> produces, PipelineExecutionClass executionClass) => new(
      new StageId(stageId),
      requires,
      produces,
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      executionClass,
      executionClass == PipelineExecutionClass.ConvergenceSweep ? ScopePolicy.LibraryWide : null,
      stageId.Replace('_', ' '),
      $"Stands in for {stageId}.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true);

  /// <summary>Bounded wait for engine progress; the condition is the assertion.</summary>
  private static void WaitUntil(Func<bool> condition, string message)
  {
    var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
    while (!condition())
    {
      if (DateTimeOffset.UtcNow >= deadline)
      {
        throw new InvalidOperationException(message);
      }

      Thread.Sleep(10);
    }
  }

  /// <summary>A scan that finds two files of one photo: a picture and its clip.</summary>
  private sealed class PictureAndClip(string minnexItemId) : IItemSourceExecutor
  {
    public StageId StageId => PipelineReferenceStages.DiscoveryStageId;

    public void Generate(ItemSourceContext context, IItemSink sink, CancellationToken cancellationToken) =>
        sink.Emit(_ => new[] { "picture", "clip" }
            .Select(name => new EmittedItem(name, $"discovered_file_{name}", minnexItemId, new Dictionary<string, string> { [PipelineReferenceStages.DiscoveredFilePathField.Value] = name }))
            .ToArray());
  }

  /// <summary>A step that gives each item the fields <paramref name="fields"/> names, after its gate lets it through.</summary>
  private sealed class Step(string stageId, Func<PipelineWorkItem, IReadOnlyList<FieldName>> fields, SemaphoreSlim? gate = null) : ItemStageExecutor
  {
    public override StageId StageId { get; } = new(stageId);

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
    {
      gate?.Wait(TimeSpan.FromSeconds(30), cancellationToken);
      return new ItemOutcome(new StageExecutionResult(Success: true, OutputFields: fields(item).ToDictionary(field => field.Value, _ => item.ItemId)));
    }
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
