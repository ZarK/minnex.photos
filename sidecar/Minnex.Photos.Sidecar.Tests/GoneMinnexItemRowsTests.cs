using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The rows of minnex items that are gone. A stage that read a photo before it was merged away commits nothing for it,
/// and its item ends as done; a sweep that read the library before a merge, or before an undone import took photos
/// out, leaves no row for them; the guard after a commit looks only at the photos the commit may have written rows for
/// again; learning people never writes the persons of a photo merged away; and a library that holds such rows from
/// before is cleaned once at startup.
/// </summary>
internal static class GoneMinnexItemRowsTests
{
  private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);
  private static readonly StageId PhotoStageId = new("gone_rows_photo");
  private static readonly StageId SweepStageId = new("gone_rows_sweep");
  private static readonly FieldName FacesField = new("gone_rows_faces");

  public static void Run()
  {
    APhotoStageThatReadAPhotoBeforeItWasMergedAwayWritesNothingForIt();
    ASweepThatReadThePhotosBeforeOneWasMergedAwayWritesNothingForIt();
    ASweepThatReadThePhotosBeforeAnImportWasUndoneRunsAgain();
    AnUndoThatTookNoPhotoOutLetsASweepCommit();
    AnUndoThatWaitedForItsTurnIsTimedAfterASweepClaimedMeanwhile();
    ASweepReadsItsBatchWhileTheWriterStartsItAndKeepsNoRowOfAPhotoMergedAwayMeanwhile();
    TheGuardLooksOnlyAtWhatACommitMayHaveWrittenAgain();
    LearningPeopleBeforeAPhotoWasMergedAwayWritesNoPersonsForIt();
    TheStartupCleaningRemovesTheRowsOfGonePhotosOnce();
    Console.WriteLine("Gone photo rows tests passed.");
  }

  /// <summary>
  /// A photo stage reads each photo, which another writer then merges away before the stage commits. The faces, the
  /// face detection and the persons it writes for a photo merged away are gone with the commit, with their embeddings
  /// and nearest faces; a photo it read that stays keeps them. The item whose write failed, and the one the stage
  /// blocked, because their photo went, end as done like the others.
  /// </summary>
  private static void APhotoStageThatReadAPhotoBeforeItWasMergedAwayWritesNothingForIt()
  {
    using var library = new FaceTestLibrary();
    foreach (var key in new[] { "a1", "a2", "b1", "b2", "c1", "c2", "d" })
    {
      library.AddItem(key);
    }

    var survivors = new Dictionary<string, string>(StringComparer.Ordinal) { [Item("a2")] = Item("a1"), [Item("b2")] = Item("b1"), [Item("c2")] = Item("c1") };
    var merges = new MinnexItemService(library.Path);
    var stage = new ReadThenWriteStage(
        library.Path,
        afterRead: id =>
        {
          if (survivors.TryGetValue(id, out var survivor))
          {
            Require(merges.Merge(survivor, id, "duplicate") == survivor, $"{id} is merged into {survivor}.");
          }
        },
        blockedWhenGone: Item("c2"),
        failsWhenGone: Item("b2"));

    RunJob(library.Path, "job_photo_stage", new[] { Item("a2"), Item("b2"), Item("c2"), Item("d") }, Contract(PhotoStageId, PipelineExecutionClass.StreamingItemWorker), stage);

    foreach (var gone in survivors.Keys)
    {
      foreach (var table in new[] { "faces", "face_detections", "item_people" })
      {
        Require(Count(library, $"{table} WHERE minnex_item_id = '{gone}'") == 0, $"No {table} row names {gone}, merged away while the stage read it.");
      }
    }

    Require(Count(library, "face_embeddings WHERE face_ordinal NOT IN (SELECT ordinal FROM faces)") == 0 && Count(library, "face_neighbors WHERE face_ordinal NOT IN (SELECT ordinal FROM faces)") == 0, "No embedding or nearest-face row is left of a face that went.");
    Require(
        Count(library, $"faces WHERE minnex_item_id = '{Item("d")}'") == 2 && Count(library, $"face_detections WHERE minnex_item_id = '{Item("d")}'") == 1
          && Count(library, $"item_people WHERE minnex_item_id = '{Item("d")}'") == 1 && Count(library, "face_embeddings") == 2,
        "The photo that stays keeps what the stage wrote for it.");
    Require(stage.Read == 4, $"The stage read each photo once; it read {stage.Read}.");
    RequireDone(library, "job_photo_stage");
  }

  /// <summary>
  /// A sweep claims one photo and reads every photo of the library, and one of them is merged away before it commits:
  /// the persons it writes for every photo it read leave out the one merged away.
  /// </summary>
  private static void ASweepThatReadThePhotosBeforeOneWasMergedAwayWritesNothingForIt()
  {
    using var library = new FaceTestLibrary();
    foreach (var key in new[] { "e1", "e2", "f" })
    {
      library.AddItem(key);
    }

    var merges = new MinnexItemService(library.Path);
    var sweep = new LibrarySweep(library.Path, pass => Require(pass > 1 || merges.Merge(Item("e1"), Item("e2"), "duplicate") == Item("e1"), "e2 is merged into e1."));

    RunJob(library.Path, "job_sweep", new[] { Item("f") }, Contract(SweepStageId, PipelineExecutionClass.ConvergenceSweep), sweep);

    Require(Count(library, $"item_people WHERE minnex_item_id = '{Item("e2")}'") == 0, "The sweep writes no persons for the photo merged away while it read the library.");
    Require(Count(library, $"item_people WHERE minnex_item_id IN ('{Item("e1")}', '{Item("f")}')") == 2, "The photos that stay have theirs.");
    Require(sweep.Passes == 1, $"The sweep ran once; it ran {sweep.Passes} times.");
    RequireDone(library, "job_sweep");
  }

  /// <summary>
  /// A sweep reads every photo of the library, and an import is undone before it commits, taking out a photo the sweep
  /// read but did not claim: the commit writes nothing, the sweep runs again over the photos that are left, and no row
  /// names the photo that went.
  /// </summary>
  private static void ASweepThatReadThePhotosBeforeAnImportWasUndoneRunsAgain()
  {
    using var library = new FaceTestLibrary();
    LibraryTestRecords.SeedFiles(library.Path, "job_undone_import", library.SourceRoot, new[] { ("u", "undone/IMG_u.jpg", 41_000L) });
    library.Execute("UPDATE jobs SET state = 'completed' WHERE id = 'job_undone_import';");
    library.AddItem("k");
    var sweep = new LibrarySweep(library.Path, pass =>
    {
      if (pass == 1)
      {
        var undone = ImportUndo.Undo(library.Path, "job_undone_import", () => DateTimeOffset.UtcNow, new EngineDerivationRequests(library.Path))!.Value;
        Require(undone.Removed.SequenceEqual(new[] { Item("u") }), "The undo takes the photo out.");
      }
    });

    RunJob(library.Path, "job_sweep_undo", new[] { Item("k") }, Contract(SweepStageId, PipelineExecutionClass.ConvergenceSweep), sweep);

    Require(Count(library, $"item_people WHERE minnex_item_id = '{Item("u")}'") == 0, "No row names the photo the undo took out.");
    Require(Count(library, $"item_people WHERE minnex_item_id = '{Item("k")}'") == 1, "The photo that stays has its row.");
    Require(sweep.Passes == 2, $"The sweep ran again after the undo; it ran {sweep.Passes} times.");
    RequireDone(library, "job_sweep_undo");
  }

  /// <summary>
  /// A sweep reads every photo of the library, and an import is undone before it commits that takes no photo out: its
  /// one photo was changed, so the undo keeps it. The commit writes, the sweep runs once, and the kept photo has its row.
  /// </summary>
  private static void AnUndoThatTookNoPhotoOutLetsASweepCommit()
  {
    using var library = new FaceTestLibrary();
    LibraryTestRecords.SeedFiles(library.Path, "job_kept_import", library.SourceRoot, new[] { ("v", "kept/IMG_v.jpg", 43_000L) });
    library.Execute("UPDATE jobs SET state = 'completed' WHERE id = 'job_kept_import';");
    library.Execute($"UPDATE minnex_items SET has_user_intent = 1 WHERE id = '{Item("v")}';");
    library.AddItem("j");
    var sweep = new LibrarySweep(library.Path, pass =>
    {
      if (pass == 1)
      {
        var undone = ImportUndo.Undo(library.Path, "job_kept_import", () => DateTimeOffset.UtcNow, new EngineDerivationRequests(library.Path))!.Value;
        Require(undone.Removed.Count == 0 && undone.Plan is { Undone: true, Photos: 0, KeptChanged: 1 }, $"The undo keeps the changed photo and takes none out; got {undone.Plan}.");
        using var connection = PipelineSqlite.OpenRead(library.Path);
        using var command = connection.CreateCommand();
        Require(!GoneMinnexItemRows.TakenOutSince(command, undone.Plan.UndoneAt!), "An undo that took no photo out is not counted as one that did.");
      }
    });

    RunJob(library.Path, "job_sweep_kept", new[] { Item("j") }, Contract(SweepStageId, PipelineExecutionClass.ConvergenceSweep), sweep);

    Require(sweep.Passes == 1, $"The sweep ran once; it ran {sweep.Passes} times.");
    Require(Count(library, $"item_people WHERE minnex_item_id IN ('{Item("v")}', '{Item("j")}')") == 2, "The kept photo and the other photo have their rows.");
    RequireDone(library, "job_sweep_kept");
  }

  /// <summary>
  /// An undo is asked for while an engine writer holds the write turn, and that writer claims a sweep batch after the
  /// undo was asked for; the sweep reads the photo the undo takes out. The undo starts its transaction after the claim
  /// and is timed then, so the sweep's commit sees that photos went since its claim and runs again instead of writing
  /// rows for the photo.
  /// </summary>
  private static void AnUndoThatWaitedForItsTurnIsTimedAfterASweepClaimedMeanwhile()
  {
    using var library = new FaceTestLibrary();
    LibraryTestRecords.SeedFiles(library.Path, "job_waiting_undo", library.SourceRoot, new[] { ("w", "undone/IMG_w.jpg", 42_000L) });
    library.Execute("UPDATE jobs SET state = 'completed' WHERE id = 'job_waiting_undo';");
    using var asked = new ManualResetEventSlim();
    string claimedAt;
    var writerTurn = PipelineSqlite.TakeWriteTurn(library.Path);
    var undo = Task.Run(() =>
    {
      asked.Set();
      return ImportUndo.Undo(library.Path, "job_waiting_undo", () => DateTimeOffset.UtcNow, new EngineDerivationRequests(library.Path));
    });
    try
    {
      Require(asked.Wait(WaitTimeout), "The undo is asked for.");
      // Long enough for the undo to wait for its turn, and for the claim to come clock ticks after the undo was asked for.
      Thread.Sleep(50);
      claimedAt = MinnexItems.FormatTimestamp(DateTimeOffset.UtcNow);
      Require(Count(library, $"minnex_items WHERE id = '{Item("w")}'") == 1, "The sweep claimed in the writer's turn reads the photo the undo takes out.");
      Require(!undo.IsCompleted, "The undo waits for its turn.");
    }
    finally
    {
      writerTurn.Dispose();
    }

    Require(undo.Wait(WaitTimeout), "The undo runs once the writer's turn ends.");
    var undone = undo.Result!.Value;
    Require(undone.Removed.SequenceEqual(new[] { Item("w") }), "The undo takes the photo out.");
    Require(string.CompareOrdinal(undone.Plan.UndoneAt, claimedAt) >= 0, $"The undo is timed in its own turn, after the claim; undone at {undone.Plan.UndoneAt}, claimed at {claimedAt}.");
    using var connection = PipelineSqlite.OpenRead(library.Path);
    using var command = connection.CreateCommand();
    Require(GoneMinnexItemRows.TakenOutSince(command, claimedAt), "The sweep's commit sees that photos went since its claim, and runs again.");
  }

  /// <summary>
  /// A sweep reads its next batch as soon as it is claimed, while the writer still commits the batch before and starts
  /// it, and a photo it read is merged away in that time, before the writer's turn that starts the batch. The sweep
  /// claims one photo at a time: the writer is held once the second batch is claimed, the lane reads that batch while it
  /// waits, and the photo is merged away in the held turn. No commit leaves a row for the photo, though the merge came
  /// before the batch was started.
  /// </summary>
  private static void ASweepReadsItsBatchWhileTheWriterStartsItAndKeepsNoRowOfAPhotoMergedAwayMeanwhile()
  {
    using var library = new FaceTestLibrary();
    foreach (var key in new[] { "g1", "g2", "h1", "h2" })
    {
      library.AddItem(key);
    }

    const string JobId = "job_sweep_overlap";
    using var held = new ManualResetEventSlim();
    using var read = new ManualResetEventSlim();
    string? secondBatchWhenRead = null;
    Task<bool>? writer = null;
    var sweep = new LibrarySweep(
        library.Path,
        pass =>
        {
          if (pass == 1)
          {
            // The second batch is claimed: the writer's turns go to another writer until the lane read it.
            Require(SpinWait.SpinUntil(() => ItemState(library.Path, JobId, Item("h2")) == "queued", WaitTimeout), "The second batch is claimed while the first runs.");
            writer = Task.Run(() => MergeOnceRead(library.Path, held, read, Item("g1"), Item("g2")));
            Require(held.Wait(WaitTimeout), "The other writer holds the turn.");
          }
          else if (pass == 2)
          {
            secondBatchWhenRead = ItemState(library.Path, JobId, Item("h2"));
            read.Set();
          }
        },
        batchSize: 1);

    RunJob(library.Path, JobId, new[] { Item("h1"), Item("h2") }, Contract(SweepStageId, PipelineExecutionClass.ConvergenceSweep), sweep);

    Require(writer is not null && writer.Wait(WaitTimeout) && writer.Result, "The sweep read its second batch while the writer waited for its turn, and the photo was merged away then.");
    Require(secondBatchWhenRead == "queued", $"The sweep read its second batch before the writer started it; the batch was {secondBatchWhenRead}.");
    Require(
        string.CompareOrdinal(
            library.Scalar<string>("SELECT merged_at FROM minnex_item_aliases WHERE alias_id = $id;", ("$id", Item("g2"))),
            library.Scalar<string>("SELECT started_at FROM job_subtask_items WHERE job_id = $job AND minnex_item_id = $id;", ("$job", JobId), ("$id", Item("h2")))) < 0,
        "The photo was merged away before the second batch was started.");
    Require(Count(library, $"item_people WHERE minnex_item_id = '{Item("g2")}'") == 0, "No commit leaves a row for the photo merged away while the sweep read it.");
    Require(Count(library, $"item_people WHERE minnex_item_id IN ('{Item("g1")}', '{Item("h1")}', '{Item("h2")}')") == 3, "The photos that stay have theirs.");
    Require(sweep.Passes == 2, $"The sweep ran once per batch; it ran {sweep.Passes} times.");
    RequireDone(library, JobId);
  }

  /// <summary>
  /// Holds the write turn, as a user's write does, until the lane read (<paramref name="read"/>), then merges
  /// <paramref name="retired"/> into <paramref name="survivor"/> in that turn. Returns false when the lane never read
  /// while the turn was held.
  /// </summary>
  private static bool MergeOnceRead(string databasePath, ManualResetEventSlim held, ManualResetEventSlim read, string survivor, string retired)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
    held.Set();
    if (!read.Wait(TimeSpan.FromSeconds(10)))
    {
      return false;
    }

    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var merged = new MinnexItemService(databasePath).Merge(command, survivor, retired, "duplicate", MinnexItems.FormatTimestamp(DateTimeOffset.UtcNow)) == survivor;
    transaction.Commit();

    // The writer's next turn starts the batch at a later clock tick than the merge.
    Thread.Sleep(5);
    return merged;
  }

  private static string? ItemState(string databasePath, string jobId, string minnexItemId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT state FROM job_subtask_items WHERE job_id = $job AND minnex_item_id = $id;";
    command.Parameters.AddWithValue("$job", jobId);
    command.Parameters.AddWithValue("$id", minnexItemId);
    return command.ExecuteScalar() as string;
  }

  /// <summary>
  /// The guard after a commit looks only at the photos the commit may have written rows for again. A photo is merged
  /// away before a batch is claimed; two after, one of them into the photo its item names; and the batch's commit merges
  /// a fourth itself. Each photo merged away has a row, as a commit that wrote for every one would leave. A sweep's
  /// guard removes the rows of both photos merged away since the claim, which its lane may have read as they were;
  /// another stage's guard only that of the photo merged into the one its item names. Neither touches the photo merged
  /// away before the claim, which the lane read as it is, nor the one the commit merged itself, whose rows that merge
  /// retired.
  /// </summary>
  private static void TheGuardLooksOnlyAtWhatACommitMayHaveWrittenAgain()
  {
    foreach (var sweep in new[] { true, false })
    {
      using var library = new FaceTestLibrary();
      foreach (var key in new[] { "a1", "a2", "b1", "b2", "c1", "c2", "d1", "d2" })
      {
        library.AddItem(key);
      }

      var start = new DateTimeOffset(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);
      var now = start;
      var merges = new MinnexItemService(library.Path, () => now);
      Require(merges.Merge(Item("a1"), Item("a2"), "duplicate") == Item("a1"), "a2 is merged away before the batch is claimed.");
      var claimedAt = MinnexItems.FormatTimestamp(start.AddSeconds(1));
      now = start.AddSeconds(2);
      Require(merges.Merge(Item("b1"), Item("b2"), "duplicate") == Item("b1") && merges.Merge(Item("c1"), Item("c2"), "duplicate") == Item("c1"), "b2 and c2 are merged away after the claim.");

      using var connection = PipelineSqlite.OpenReadWrite(library.Path);
      using var transaction = connection.BeginTransaction(deferred: false);
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      var lastMerge = GoneMinnexItemRows.LastMergeSince(command, claimedAt);
      Require(lastMerge == MinnexItems.FormatTimestamp(start.AddSeconds(2)), $"The last merge before the commit is the one after the claim; got {lastMerge}.");

      // The commit merges d2 itself, and writes a row for every photo merged away.
      Require(merges.Merge(command, Item("d1"), Item("d2"), "copy_detection", MinnexItems.FormatTimestamp(start.AddSeconds(3))) == Item("d1"), "The commit merges d2 away.");
      foreach (var gone in new[] { "a2", "b2", "c2", "d2" })
      {
        FaceRecords.Execute(command, "INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($item, 'person_anna', 1);", ("$item", Item(gone)));
      }

      var items = new[] { new PipelineWorkItem("item_0", 0, null, null, Item("b1")) };
      var results = items.Select(item => new StageItemResult(item.ItemId, new StageExecutionResult(Success: true, MinnexItemId: item.MinnexItemId))).ToArray();
      GoneMinnexItemRows.AfterStageCommit(command, items, claimedAt, anyMinnexItem: sweep, lastMerge!, results);
      transaction.Commit();

      var left = library.Rows("SELECT minnex_item_id FROM item_people ORDER BY minnex_item_id;");
      var expected = (sweep ? new[] { "a2", "d2" } : new[] { "a2", "c2", "d2" }).Select(Item).ToArray();
      Require(left.SequenceEqual(expected), $"{(sweep ? "A sweep" : "Another stage")} leaves the rows of {string.Join(", ", expected)}; left {string.Join(", ", left)}.");
    }
  }

  /// <summary>
  /// The learn sweep learns who the faces are while a photo with a named face is merged away: its persons are not
  /// written back, through the engine writer or by the people service's own write, and the photo it was merged into
  /// keeps its person.
  /// </summary>
  private static void LearningPeopleBeforeAPhotoWasMergedAwayWritesNoPersonsForIt()
  {
    foreach (var throughEngine in new[] { true, false })
    {
      using var library = new FaceTestLibrary();
      var faces = new SyntheticFaces(11);
      var first = library.AddItem("p1");
      var copy = library.AddItem("p2");
      var other = library.AddItem("p3");
      var named = new[] { library.AddFace(first, faces.Face("anna")), library.AddFace(copy, faces.Face("anna")), library.AddFace(other, faces.Face("anna")) };
      var anna = library.Person("Anna");
      library.Run("faces.assign", new { personId = anna, twins = false }, named, surface: "photo_faces");
      var merge = () => Require(new MinnexItemService(library.Path).Merge(first, copy, "duplicate") == first, "p2 is merged into p1.");
      if (throughEngine)
      {
        RunJob(library.Path, "job_learn", new[] { first, other }, Contract(FaceStageContracts.LearnPeopleStageId, PipelineExecutionClass.ConvergenceSweep), new HeldSweep(new LearnPeopleStageExecutor(library.People), merge));
        RequireDone(library, "job_learn");
      }
      else
      {
        // The people service writes outside the engine writer too: the writes are applied as it applies them.
        var context = new StageLaneContext(library.Path, "job_learn", "subtask_learn", FaceStageContracts.LearnPeopleStageId, PipelineExecutionClass.ConvergenceSweep, default, 0, (_, _) => { });
        using var lane = new LearnPeopleStageExecutor(library.People).OpenLane(context);
        var commit = lane.ExecuteBatch(new[] { new PipelineWorkItem("item_0", 0, null, null, first) }, default);
        merge();
        using var connection = PipelineSqlite.OpenReadWrite(library.Path);
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        commit(command);
        transaction.Commit();
      }

      var how = throughEngine ? "through the engine writer" : "by the people service";
      Require(Count(library, $"item_people WHERE minnex_item_id = '{copy}'") == 0, $"No person is written {how} for the photo merged away.");
      Require(library.Scalar<string>("SELECT person_id FROM item_people WHERE minnex_item_id = $id;", ("$id", first)) == anna, $"The photo it was merged into keeps its person ({how}).");
      Require(library.Scalar<string>("SELECT person_id FROM item_people WHERE minnex_item_id = $id;", ("$id", other)) == anna, $"Another photo keeps its person ({how}).");
    }
  }

  /// <summary>
  /// A library whose rows still name photos merged away or taken out is cleaned once: their derived rows and faces go,
  /// with the rows of faces that went; a face the user answered goes to the survivor; a photo placed from a photo
  /// merged away is the survivor's, one placed from a photo taken out is placed again, as the library's own upkeep; the
  /// previews of revisions no photo holds go, with their files unless another preview names them; the answers about a
  /// face and the days of the day summaries stay. A second start changes nothing, and a cleaning run again finds only
  /// what came since.
  /// </summary>
  private static void TheStartupCleaningRemovesTheRowsOfGonePhotosOnce()
  {
    using var library = new FaceTestLibrary();
    foreach (var key in new[] { "l1", "x", "l2", "l3" })
    {
      library.AddItem(key);
    }

    Require(new MinnexItemService(library.Path).Merge(Item("l1"), Item("x"), "duplicate") == Item("l1"), "x is merged into l1.");
    const string Removed = "minnex_item_removed";
    foreach (var id in new[] { Item("l1"), Item("x"), Removed })
    {
      library.Execute($"""
          INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('{id}', 'person_anna', 1);
          INSERT INTO item_time_zones (minnex_item_id, zone) VALUES ('{id}', 'Europe/Oslo');
          INSERT INTO trip_items (minnex_item_id, trip_id) VALUES ('{id}', 'trip_1');
          INSERT INTO face_detections (minnex_item_id, state, face_count, detected_at) VALUES ('{id}', 'no_faces', 0, '2026-01-01');
          """);
    }

    library.Execute($"INSERT INTO item_days (minnex_item_id, date, rough, located, video) VALUES ('{Item("x")}', '2026-01-01', 0, 0, 0);");
    var embedding = new SyntheticFaces(5).Face("someone");
    var late = library.AddFace(Item("x"), embedding, revisionId: Revision("x"));
    var answered = library.AddFace(Item("x"), embedding, x: 0.2, revisionId: Revision("x"));
    var removedFace = library.AddFace(Removed, embedding, revisionId: Revision("x"));
    var kept = library.AddFace(Item("l1"), embedding, revisionId: Revision("l1"));
    var lateOrdinal = library.Scalar<long>("SELECT ordinal FROM faces WHERE id = $id;", ("$id", late));
    library.Execute($"""
        INSERT INTO face_neighbors (face_ordinal, model, neighbors) VALUES ({lateOrdinal}, 'model', x'');
        INSERT INTO face_people (face_id, owner_person_id, updated_at) VALUES ('{late}', 'person_anna', '2026-01-01');
        INSERT INTO face_answers (face_id, answer, person_id, change_id) VALUES ('{answered}', 'person', 'person_anna', 'intent_change_seed');
        INSERT INTO face_embeddings (face_ordinal, model, vector) VALUES (999999, 'model', zeroblob(512));
        INSERT INTO face_people (face_id, owner_person_id, updated_at) VALUES ('face_that_went', 'person_anna', '2026-01-01');
        INSERT INTO face_answers (face_id, answer, person_id, change_id) VALUES ('face_that_went', 'person', 'person_anna', 'intent_change_seed');
        INSERT INTO item_inferred_places (minnex_item_id, latitude, longitude, how, from_minnex_item_id, context_only, stage_version, inferred_at)
        VALUES ('{Item("l2")}', 59.9, 10.7, 'nearby', '{Item("x")}', 0, 1, '2026-01-01'),
               ('{Item("l3")}', 59.9, 10.7, 'nearby', '{Removed}', 0, 1, '2026-01-01');
        """);

    // Previews: one of a revision that went, with a file only it names; one of a revision that went, whose file a
    // preview of a photo that stays names too; and that preview.
    var cache = ThumbnailCacheRoot.Resolve(library.Path);
    Directory.CreateDirectory(cache);
    var goneFile = Path.Combine(cache, "gone.jpg");
    var sharedFile = Path.Combine(cache, "shared.jpg");
    File.WriteAllBytes(goneFile, new byte[] { 1 });
    File.WriteAllBytes(sharedFile, new byte[] { 2 });
    AddPreview(library, "preview_gone", "file_copy_revision_went", goneFile);
    AddPreview(library, "preview_gone_shared", "file_copy_revision_went_too", sharedFile);
    AddPreview(library, "preview_kept", Revision("l1"), sharedFile);

    var derivations = new EngineDerivationRequests(library.Path);
    var cleaned = GoneMinnexItemRows.Clean(library.Path, derivations, rowsPerTurn: 1);

    Require(cleaned == new GoneRowsCleaned(MinnexItems: 2, FaceRows: 2, Previews: 2, Files: 1, PlacedAgain: 1), $"The cleaning tells what it removed; got {cleaned}.");
    foreach (var table in new[] { "item_people", "item_time_zones", "trip_items", "face_detections" })
    {
      Require(Count(library, $"{table} WHERE minnex_item_id IN ('{Item("x")}', '{Removed}')") == 0, $"No {table} row names a photo merged away or taken out.");
      Require(Count(library, $"{table} WHERE minnex_item_id = '{Item("l1")}'") == 1, $"The survivor keeps its {table} row.");
    }

    Require(Count(library, $"faces WHERE id IN ('{late}', '{removedFace}')") == 0, "The faces found on a photo after it went go.");
    Require(Count(library, $"face_embeddings WHERE face_ordinal IN ({lateOrdinal}, 999999)") == 0 && Count(library, $"face_neighbors WHERE face_ordinal = {lateOrdinal}") == 0, "So do their embeddings and nearest faces, and an embedding of a face that went.");
    Require(Count(library, $"face_people WHERE face_id IN ('{late}', 'face_that_went')") == 0, "And what learning found for them.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM faces WHERE id = $id;", ("$id", answered)) == Item("l1") && Count(library, $"face_answers WHERE face_id = '{answered}'") == 1, "The face the user answered goes to the survivor with its answer.");
    Require(Count(library, $"faces WHERE id = '{kept}'") == 1 && Count(library, "face_embeddings") == 2, "The faces of the photo that stays stay.");
    Require(Count(library, "face_answers WHERE face_id = 'face_that_went'") == 1, "An answer is the user's and stays.");
    Require(library.Scalar<string>("SELECT from_minnex_item_id FROM item_inferred_places WHERE minnex_item_id = $id;", ("$id", Item("l2"))) == Item("l1"), "A photo placed from the photo merged away is the survivor's to place.");
    Require(Count(library, $"item_inferred_places WHERE minnex_item_id = '{Item("l3")}'") == 0, "A place given from a photo taken out goes.");
    Require(
        library.Rows("SELECT derivation || ' ' || json_extract(reason, '$.kind') || ' ' || json_extract(reason, '$.topic') || ' ' || minnex_item_ids FROM engine_requests;")
            .SequenceEqual(new[] { $"{EngineDerivationRequests.TimelinePlaces} {EngineReason.LibraryKind} {EngineReason.GonePhotosTopic} [\"{Item("l3")}\"]" }),
        $"The photo is asked to be placed again as the library's own upkeep after photos that are gone; asked: {string.Join(", ", library.Rows("SELECT derivation || ' ' || reason || ' ' || minnex_item_ids FROM engine_requests;"))}.");
    Require(Count(library, $"item_days WHERE minnex_item_id = '{Item("x")}'") == 1, "The day of the photo merged away is left for the day summaries to take it off.");
    Require(library.Rows("SELECT id FROM thumbnail_artifacts ORDER BY id;").SequenceEqual(new[] { "preview_kept" }), "Only the preview of the photo that stays is left.");
    Require(!File.Exists(goneFile) && File.Exists(sharedFile), "The file only a gone preview named goes; the one another preview names stays.");

    // A second start reads one row and changes nothing, even with a new row naming a photo that went.
    library.Execute($"INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('{Item("x")}', 'person_ben', 1);");
    var stopwatch = Stopwatch.StartNew();
    var again = GoneMinnexItemRows.Clean(library.Path, derivations);
    var second = stopwatch.Elapsed;
    Require(again == GoneRowsCleaned.None && Count(library, $"item_people WHERE minnex_item_id = '{Item("x")}'") == 1, "The cleaning runs once per library.");
    Require(second < TimeSpan.FromSeconds(1), $"A start after the cleaning only reads its version; it took {second.TotalMilliseconds:0} ms.");

    // Cleaned again from the start (a start that stopped part way), it finds only the new row.
    library.Execute("DELETE FROM gone_item_rows;");
    var rerun = GoneMinnexItemRows.Clean(library.Path, derivations);
    Require(rerun == new GoneRowsCleaned(1, 0, 0, 0, 0), $"Run again, the cleaning finds only what came since; got {rerun}.");
    Require(Count(library, $"item_people WHERE minnex_item_id = '{Item("x")}'") == 0 && Count(library, "item_people") == 1 && Count(library, "engine_requests") == 1, "It removes that row and asks for nothing more.");
  }

  /// <summary>
  /// The cleaning and the engine writer's guard on a library of a million photos with a row each in every derived
  /// table, a face each, two previews each, ten thousand photos merged away and five thousand taken out with their rows
  /// left behind, and fifty thousand embeddings of faces that went: how long the cleaning takes, how long a user's
  /// write waits for a turn while it runs, how long a start takes after it, and what the guard adds to a commit.
  /// </summary>
  public static void Measure(int photos = 1_000_000)
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "gone-rows-scale", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "library.sqlite");
    try
    {
      var build = Stopwatch.StartNew();
      var rows = BuildLibrary(databasePath, photos);
      Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Built {photos:N0} photos with {rows:N0} rows in {build.Elapsed.TotalSeconds:0} s."));

      var clean = Timed(() => GoneMinnexItemRows.Clean(databasePath, new EngineDerivationRequests(databasePath)), databasePath, out var cleanWait, out var cleanResult);
      Require(cleanResult == GoneRowsCleaned.None, $"A library without gone rows has nothing to clean; got {cleanResult}.");
      Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Cleaning a library with nothing to clean: {clean.TotalSeconds:0.0} s; a user's write waited at most {cleanWait.TotalMilliseconds:0} ms."));

      var orphans = LeaveGoneRows(databasePath, photos);
      Execute(databasePath, "DELETE FROM gone_item_rows;");
      var dirty = Timed(() => GoneMinnexItemRows.Clean(databasePath, new EngineDerivationRequests(databasePath)), databasePath, out var dirtyWait, out var dirtyResult);
      Require(dirtyResult.MinnexItems == orphans.MinnexItems && dirtyResult.FaceRows == orphans.FaceRows && dirtyResult.Previews == orphans.Previews, $"The cleaning finds every gone row; expected {orphans}, got {dirtyResult}.");
      var left = Scalar(databasePath, "SELECT " + string.Join(" + ", MinnexItemService.DerivedPerItem.Select(table => $"(SELECT COUNT(*) FROM {table} AS t WHERE NOT EXISTS (SELECT 1 FROM minnex_items AS m WHERE m.id = t.minnex_item_id))"))
          + " + (SELECT COUNT(*) FROM face_embeddings AS e WHERE NOT EXISTS (SELECT 1 FROM faces AS f WHERE f.ordinal = e.face_ordinal))"
          + " + (SELECT COUNT(*) FROM faces AS f WHERE NOT EXISTS (SELECT 1 FROM minnex_items AS m WHERE m.id = f.minnex_item_id));");
      Require(left == 0, $"No gone row is left; {left} are.");
      Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Cleaning {dirtyResult.MinnexItems:N0} gone photos, {dirtyResult.FaceRows:N0} rows of gone faces and {dirtyResult.Previews:N0} gone previews: {dirty.TotalSeconds:0.0} s; a user's write waited at most {dirtyWait.TotalMilliseconds:0} ms."));

      var start = Stopwatch.StartNew();
      Require(GoneMinnexItemRows.Clean(databasePath, new EngineDerivationRequests(databasePath)) == GoneRowsCleaned.None, "A cleaned library is not cleaned again.");
      Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"A start after the cleaning: {start.Elapsed.TotalMilliseconds:0.0} ms."));

      MeasureGuard(databasePath, photos);
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  /// <summary>
  /// What the guard adds to a batch commit, as the engine writer runs it: the read of the last merge, and the guard when
  /// a merge came after the claim. For a photo stage's batch of sixteen photos and for sweeps' batches of 2,048 and 8,192
  /// photos, with no photo merged away since the claim and with 1,000 and 50,000 merged away since, none into a photo the
  /// batch names: a sweep looks at every one of them, another stage asks for those merged into the photos its items
  /// name. That ask is also timed for batches of 2,048 and 8,192 photos.
  /// </summary>
  private static void MeasureGuard(string databasePath, int photos)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;

    // 49,000 merges, a claim, 1,000 merges, a claim: 50,000, 1,000 and no merges since the three claims.
    var at = DateTimeOffset.UtcNow;
    var claims = new (int Merged, string ClaimedAt)[] { (0, MinnexItems.FormatTimestamp(at.AddSeconds(4))), (1_000, MinnexItems.FormatTimestamp(at.AddSeconds(2))), (50_000, MinnexItems.FormatTimestamp(at)) };
    const int Survivor = 4;
    MergeAway(command, 49_000, "minnex_item_merged_", PhotoId(Survivor), MinnexItems.FormatTimestamp(at.AddSeconds(1)));
    MergeAway(command, 1_000, "minnex_item_merged_late_", PhotoId(Survivor), MinnexItems.FormatTimestamp(at.AddSeconds(3)));

    var lines = new List<string>();
    foreach (var (size, sweep) in new[] { (16, false), (2_048, true), (8_192, true), (2_048, false), (8_192, false) })
    {
      var items = Enumerable.Range(0, size).Select(index => new PipelineWorkItem($"item_{index}", index, null, null, PhotoId((index * 997) % photos))).ToArray();
      Require(items.All(item => item.MinnexItemId != PhotoId(Survivor)), "No item names the photo the others were merged into.");
      var results = items.Select(item => new StageItemResult(item.ItemId, new StageExecutionResult(Success: true, MinnexItemId: item.MinnexItemId))).ToArray();
      var times = new List<string>();
      foreach (var (merged, claimedAt) in claims)
      {
        var runs = merged == 50_000 && sweep ? 5 : 50;
        var each = new double[runs];
        for (var run = 0; run < runs; run++)
        {
          var stopwatch = Stopwatch.StartNew();
          if (GoneMinnexItemRows.LastMergeSince(command, claimedAt) is { } lastMerge)
          {
            GoneMinnexItemRows.AfterStageCommit(command, items, claimedAt, anyMinnexItem: sweep, lastMerge, results);
          }

          each[run] = stopwatch.Elapsed.TotalMilliseconds;
        }

        Array.Sort(each);
        times.Add(string.Create(CultureInfo.InvariantCulture, $"{each[runs / 2]:0.000} ms with {merged:N0} merged since the claim"));
      }

      lines.Add(string.Create(CultureInfo.InvariantCulture, $"  {(sweep ? "a sweep's" : "another stage's")} batch of {size:N0}: {string.Join(", ", times)}."));
    }

    transaction.Rollback();
    Console.WriteLine("The guard per commit (median):");
    foreach (var line in lines)
    {
      Console.WriteLine(line);
    }
  }

  /// <summary>Records <paramref name="count"/> minnex items merged away into <paramref name="survivor"/> at <paramref name="mergedAt"/>.</summary>
  private static void MergeAway(SqliteCommand command, int count, string prefix, string survivor, string mergedAt)
  {
    command.CommandText = $"""
        WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {count - 1})
        INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at)
        SELECT '{prefix}' || i, '{survivor}', '{mergedAt}' FROM n;
        """;
    command.ExecuteNonQuery();
  }

  /// <summary>Runs a cleaning while a user's write asks for a turn every 20 ms, and returns how long it took and the longest wait.</summary>
  private static TimeSpan Timed(Func<GoneRowsCleaned> clean, string databasePath, out TimeSpan longestWait, out GoneRowsCleaned result)
  {
    using var stop = new CancellationTokenSource();
    var longest = TimeSpan.Zero;
    var probe = Task.Run(() =>
    {
      while (!stop.IsCancellationRequested)
      {
        var asked = Stopwatch.StartNew();
        using (PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive))
        {
          if (asked.Elapsed > longest)
          {
            longest = asked.Elapsed;
          }
        }

        Thread.Sleep(20);
      }
    });
    var stopwatch = Stopwatch.StartNew();
    result = clean();
    var elapsed = stopwatch.Elapsed;
    stop.Cancel();
    probe.GetAwaiter().GetResult();
    longestWait = longest;
    return elapsed;
  }

  /// <summary>
  /// A library of <paramref name="photos"/> photos, each with a file, a revision, two previews, a face with its
  /// embedding and a row in every table derived per photo. Returns how many rows it holds.
  /// </summary>
  private static long BuildLibrary(string databasePath, int photos)
  {
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
    {
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = OFF;";
      command.ExecuteNonQuery();
      using (var transaction = connection.BeginTransaction())
      {
        command.Transaction = transaction;
        command.CommandText = "CREATE TABLE IF NOT EXISTS schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')), description TEXT NOT NULL);";
        command.ExecuteNonQuery();
        TestLibrarySchema.Apply(command);
        transaction.Commit();
      }

      command.Transaction = null;
      command.CommandText = "PRAGMA ignore_check_constraints = ON; PRAGMA foreign_keys = OFF;";
      command.ExecuteNonQuery();
      using (var transaction = connection.BeginTransaction())
      {
        command.Transaction = transaction;
        command.CommandText = $"""
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i < {photos - 1})
            INSERT INTO minnex_items (id, canonical_file_copy_id, shown_revision_id, display_name, created_at, updated_at)
            SELECT printf('minnex_item_%012d', i), printf('file_copy_%012d', i), printf('file_copy_revision_%012d', i), 'photo', '2026-01-01', '2026-01-01' FROM n;
            INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
            SELECT canonical_file_copy_id, 'source_folder_scale', 'p/' || id || '.jpg', 'p', id, 'jpg', id, 'present', 1, 1, shown_revision_id, '2026-01-01', '2026-01-01' FROM minnex_items;
            INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
            SELECT active_revision_id, id, 1, 'active', 1, 1, '2026-01-01' FROM file_copies;
            INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class, decode_path, encode_path, quality, settings, source_lineage)
            SELECT r.id || '_' || tier.name, r.id, tier.name, 'thumbnails/' || r.id || '_' || tier.name || '.webp', 1, 1, 1, 'webp', '2026-01-01', 'derived_thumbnail', 'libvips-still', 'x', 80, '{"{}"}', '{"{}"}'
            FROM file_copy_revisions AS r, (SELECT 'small' AS name UNION ALL SELECT 'large') AS tier;
            INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, px, score, detector_model, created_at, updated_at)
            SELECT 'face_' || m.ordinal, m.id, m.canonical_file_copy_id, m.shown_revision_id, 'auto', 'current', 0.5, 0.5, 0.1, 0.1, 100, 0.9, 'detector', '2026-01-01', '2026-01-01' FROM minnex_items AS m;
            INSERT INTO face_embeddings (face_ordinal, model, vector) SELECT ordinal, 'model', zeroblob(512) FROM faces;
            """;
        command.ExecuteNonQuery();
        foreach (var table in MinnexItemService.DerivedPerItem)
        {
          FillOnePerPhoto(command, table);
        }

        transaction.Commit();
      }

      command.Transaction = null;
      command.CommandText = "PRAGMA ignore_check_constraints = OFF; PRAGMA wal_checkpoint(TRUNCATE);";
      command.ExecuteNonQuery();
    }

    return Scalar(databasePath, "SELECT (SELECT COUNT(*) FROM minnex_items) + (SELECT COUNT(*) FROM file_copies) + (SELECT COUNT(*) FROM file_copy_revisions) + (SELECT COUNT(*) FROM thumbnail_artifacts) + (SELECT COUNT(*) FROM faces) + (SELECT COUNT(*) FROM face_embeddings) + "
        + string.Join(" + ", MinnexItemService.DerivedPerItem.Select(table => $"(SELECT COUNT(*) FROM {table})")) + ";");
  }

  /// <summary>One row per photo in a derived table, with the plainest value each column must have; the checks are off while the library is built.</summary>
  private static void FillOnePerPhoto(SqliteCommand command, string table)
  {
    var columns = new List<(string Name, string Type, bool NotNull, bool HasDefault, int Key)>();
    command.CommandText = $"SELECT name, type, \"notnull\", dflt_value IS NOT NULL, pk FROM pragma_table_info('{table}');";
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        columns.Add((reader.GetString(0), reader.GetString(1).ToUpperInvariant(), reader.GetInt64(2) == 1, reader.GetInt64(3) == 1, reader.GetInt32(4)));
      }
    }

    var keys = columns.Count(column => column.Key > 0);
    var names = new List<string>();
    var values = new List<string>();
    foreach (var column in columns)
    {
      if (column.Name == "minnex_item_id")
      {
        names.Add(column.Name);
        values.Add("m.id");
      }
      else if (column.Key > 0 && keys == 1 && column.Type == "INTEGER")
      {
        // The row id.
      }
      else if (column.Key > 0 || (column.NotNull && !column.HasDefault))
      {
        names.Add(column.Name);
        values.Add(column.Type.Contains("INT", StringComparison.Ordinal) ? "0" : column.Type.Contains("REAL", StringComparison.Ordinal) ? "0.5" : column.Type.Contains("BLOB", StringComparison.Ordinal) ? "x'00'" : "'x'");
      }
    }

    command.CommandText = $"INSERT INTO {table} ({string.Join(", ", names)}) SELECT {string.Join(", ", values)} FROM minnex_items AS m;";
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// Leaves gone rows as writes that committed late leave them: ten thousand photos merged into the photo before them,
  /// with their faces and derived rows; five thousand taken out with their files and revisions, their previews, faces
  /// and derived rows left; and fifty thousand faces of photos that stay deleted without their embeddings.
  /// </summary>
  private static GoneRowsCleaned LeaveGoneRows(string databasePath, int photos)
  {
    var merged = Enumerable.Range(0, photos).Where(index => index % 100 == 1).ToArray();
    var removed = Enumerable.Range(0, photos).Where(index => index % 200 == 3).ToArray();
    var at = MinnexItems.FormatTimestamp(DateTimeOffset.UtcNow);
    Execute(databasePath, $"""
        PRAGMA foreign_keys = OFF;
        CREATE TEMP TABLE merged (id TEXT PRIMARY KEY, survivor TEXT NOT NULL);
        CREATE TEMP TABLE removed (id TEXT PRIMARY KEY);
        INSERT INTO merged SELECT value, printf('minnex_item_%012d', CAST(substr(value, 12) AS INTEGER) - 1) FROM json_each('{JsonSerializer.Serialize(merged.Select(PhotoId))}');
        INSERT INTO removed SELECT value FROM json_each('{JsonSerializer.Serialize(removed.Select(PhotoId))}');
        INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at) SELECT id, survivor, '{at}' FROM merged;
        UPDATE file_copies SET minnex_item_id = (SELECT survivor FROM merged WHERE merged.id = file_copies.minnex_item_id) WHERE minnex_item_id IN (SELECT id FROM merged);
        DELETE FROM minnex_items WHERE id IN (SELECT id FROM merged) OR id IN (SELECT id FROM removed);
        DELETE FROM file_copy_revisions WHERE file_copy_id IN (SELECT id FROM file_copies WHERE minnex_item_id IN (SELECT id FROM removed));
        DELETE FROM file_copies WHERE minnex_item_id IN (SELECT id FROM removed);
        DELETE FROM faces WHERE ordinal % 20 = 7 AND minnex_item_id IN (SELECT id FROM minnex_items);
        """);
    var faceRows = (int)Scalar(databasePath, "SELECT COUNT(*) FROM face_embeddings AS e WHERE NOT EXISTS (SELECT 1 FROM faces AS f WHERE f.ordinal = e.face_ordinal);");
    var previews = (int)Scalar(databasePath, "SELECT COUNT(*) FROM thumbnail_artifacts AS t WHERE NOT EXISTS (SELECT 1 FROM file_copy_revisions AS r WHERE r.id = t.revision_id);");
    return new GoneRowsCleaned(merged.Length + removed.Length, faceRows, previews, 0, 0);
  }

  private static string PhotoId(int index) => string.Create(CultureInfo.InvariantCulture, $"minnex_item_{index:D12}");

  private static void RunJob(string databasePath, string jobId, IReadOnlyList<string> minnexItemIds, StageContract contract, IPipelineStageExecutor executor)
  {
    new PipelineJobCreationService(databasePath, new InMemoryStageRegistry(new[] { contract }), jobIdFactory: () => jobId).Create(new PipelineJobCreationRequest(
        PipelineJobType.Enrichment,
        jobId,
        new[] { contract.StageId },
        ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 4, ConvergenceBudget: 1),
        SeedItems: minnexItemIds.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray()));
    var scheduler = new PipelineSchedulerService(
        databasePath,
        new PipelineSchedulerOptions(4, TickInterval: TimeSpan.FromMilliseconds(10)),
        executorRegistry: new StageExecutorRegistry(new[] { executor }));
    scheduler.Start();
    try
    {
      var deadline = DateTimeOffset.UtcNow.Add(WaitTimeout);
      while (Text(databasePath, $"SELECT state FROM jobs WHERE id = '{jobId}';") is not ("completed" or "completed_with_errors" or "failed" or "cancelled"))
      {
        if (DateTimeOffset.UtcNow >= deadline)
        {
          throw new InvalidOperationException($"Job {jobId} should end; it is {Text(databasePath, $"SELECT state FROM jobs WHERE id = '{jobId}';")}.");
        }

        Thread.Sleep(10);
      }
    }
    finally
    {
      scheduler.StopAsync().GetAwaiter().GetResult();
    }
  }

  private static void RequireDone(FaceTestLibrary library, string jobId)
  {
    var states = library.Rows($"SELECT state || ' ' || coalesce(blocked_reason, '') || coalesce(error_message, '') FROM job_subtask_items WHERE job_id = '{jobId}';");
    Require(states.Count > 0 && states.All(state => state == "completed "), $"Every item of {jobId} is done, none failed or blocked; got {string.Join(", ", states)}.");
    Require(
        library.Scalar<string>("SELECT state || ':' || failed_items || ':' || error_count FROM jobs WHERE id = $id;", ("$id", jobId)) == "completed:0:0"
          && library.Scalar<long>("SELECT SUM(failed_items + blocked_items) FROM job_subtasks WHERE job_id = $id;", ("$id", jobId)) == 0,
        $"{jobId} completes with no failure or blocked item.");
  }

  private static StageContract Contract(StageId stageId, PipelineExecutionClass executionClass) => new(
      stageId,
      Array.Empty<FieldName>(),
      new[] { stageId == PhotoStageId ? FacesField : new FieldName(stageId.Value + "_done") },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      executionClass,
      executionClass == PipelineExecutionClass.ConvergenceSweep ? ScopePolicy.ImportScope : null,
      stageId.Value.Replace('_', ' '),
      $"Gone rows test stage {stageId.Value}.",
      StageCategory.Core,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true);

  private static string Item(string key) => $"{MinnexItems.IdPrefix}{key}";

  private static string Revision(string key) => $"{FileCopyRevisions.IdPrefix}{key}";

  private static void AddPreview(FaceTestLibrary library, string id, string revisionId, string file) => library.Execute(
      """
      PRAGMA foreign_keys = OFF;
      INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class, decode_path, encode_path, quality, settings, source_lineage)
      VALUES ($id, $revision, $tier, $path, 10, 10, 1, 'jpeg', '2026-01-01', 'derived_thumbnail', 'libvips-still', 'libvips', 80, '{}', '{}');
      """,
      ("$id", id),
      ("$revision", revisionId),
      ("$tier", id == "preview_kept" ? "large" : "small"),
      ("$path", LibraryFiles.Stored(LibraryFiles.Folder(library.Path), file)));

  private static long Count(FaceTestLibrary library, string from) => library.Scalar<long>($"SELECT COUNT(*) FROM {from};");

  private static long Scalar(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.CommandTimeout = 0;
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  private static string? Text(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return command.ExecuteScalar() as string;
  }

  private static void Execute(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.CommandTimeout = 0;
    command.ExecuteNonQuery();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>
  /// A photo stage that reads each photo as it is named now, lets another writer act (<c>afterRead</c>), and writes two
  /// faces with their embeddings and nearest faces, a face detection and a person for the photo it read. Read again
  /// after the other writer, the photo <c>blockedWhenGone</c> is blocked when it went; the write of
  /// <c>failsWhenGone</c> fails when its photo is not in the library.
  /// </summary>
  private sealed class ReadThenWriteStage(string databasePath, Action<string> afterRead, string blockedWhenGone, string failsWhenGone) : ItemStageExecutor
  {
    private int read;

    public override StageId StageId => PhotoStageId;

    public int Read => Volatile.Read(ref read);

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
    {
      string id;
      string fileCopyId;
      string revisionId;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        id = MinnexItems.ResolveId(connection, item.MinnexItemId!)!;
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT canonical_file_copy_id, shown_revision_id FROM minnex_items WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        reader.Read();
        fileCopyId = reader.GetString(0);
        revisionId = reader.GetString(1);
      }

      Interlocked.Increment(ref read);
      afterRead(id);
      if (id == blockedWhenGone && InLibrary(id) == false)
      {
        return new ItemOutcome(new StageExecutionResult(Success: false, BlockedReason: "Missing minnex item"));
      }

      return new ItemOutcome(
          new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string>(StringComparer.Ordinal) { [FacesField.Value] = "2" }, MinnexItemId: id),
          command => Write(command, id, fileCopyId, revisionId, mustBeInLibrary: id == failsWhenGone));
    }

    private bool InLibrary(string id)
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT EXISTS (SELECT 1 FROM minnex_items WHERE id = $id);";
      command.Parameters.AddWithValue("$id", id);
      return (long)command.ExecuteScalar()! == 1;
    }

    private static void Write(SqliteCommand command, string id, string fileCopyId, string revisionId, bool mustBeInLibrary)
    {
      if (mustBeInLibrary && FaceRecords.Scalar(command, "SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", id)) is null)
      {
        throw new InvalidOperationException("The photo is not in the library.");
      }

      foreach (var x in new[] { 0.3, 0.7 })
      {
        var faceId = $"face_{Guid.NewGuid():N}";
        FaceRecords.Execute(
            command,
            """
            INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, px, score, detector_model, created_at, updated_at)
            VALUES ($id, $item, $copy, $revision, 'auto', 'current', $x, 0.5, 0.1, 0.1, 100, 0.9, 'detector', '2026-01-01', '2026-01-01');
            """,
            ("$id", faceId),
            ("$item", id),
            ("$copy", fileCopyId),
            ("$revision", revisionId),
            ("$x", x));
        var ordinal = FaceRecords.Scalar(command, "SELECT ordinal FROM faces WHERE id = $id;", ("$id", faceId));
        FaceRecords.Execute(command, "INSERT INTO face_embeddings (face_ordinal, model, vector) VALUES ($ordinal, 'model', zeroblob(512));", ("$ordinal", ordinal));
        FaceRecords.Execute(command, "INSERT INTO face_neighbors (face_ordinal, model, neighbors) VALUES ($ordinal, 'model', x'');", ("$ordinal", ordinal));
      }

      FaceRecords.Execute(
          command,
          "INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detected_at) VALUES ($item, $revision, 'detected', 2, '2026-01-01');",
          ("$item", id),
          ("$revision", revisionId));
      FaceRecords.Execute(command, "INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($item, 'person_anna', 1);", ("$item", id));
    }
  }

  /// <summary>
  /// A sweep that reads every photo of the library, lets another writer act after it read (<c>afterRead</c>, with the
  /// number of the pass), and writes a person for every photo it read. It claims up to <c>batchSize</c> items a batch.
  /// </summary>
  private sealed class LibrarySweep(string databasePath, Action<int> afterRead, int batchSize = 64) : IBatchStageExecutor
  {
    private int passes;

    public StageId StageId => SweepStageId;

    public StageLaneProfile LaneProfile { get; } = new(batchSize, 1);

    public int Passes => Volatile.Read(ref passes);

    public IStageLane OpenLane(StageLaneContext context) => new SweepLane((items, _) =>
    {
      var photos = new List<string>();
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      using (var command = connection.CreateCommand())
      {
        command.CommandText = "SELECT id FROM minnex_items ORDER BY id;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          photos.Add(reader.GetString(0));
        }
      }

      afterRead(Interlocked.Increment(ref passes));
      return command =>
      {
        foreach (var photo in photos)
        {
          FaceRecords.Execute(command, "INSERT OR REPLACE INTO item_people (minnex_item_id, person_id, faced) VALUES ($item, 'person_anna', 1);", ("$item", photo));
        }

        return items.Select(item => new StageItemResult(item.ItemId, new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string>(StringComparer.Ordinal), MinnexItemId: item.MinnexItemId))).ToArray();
      };
    });
  }

  /// <summary>A sweep whose lane lets another writer act once, after its first pass read and before that pass commits.</summary>
  private sealed class HeldSweep(IBatchStageExecutor inner, Action afterRead) : IBatchStageExecutor
  {
    private int passes;

    public StageId StageId => inner.StageId;

    public StageLaneProfile LaneProfile => inner.LaneProfile;

    public IStageLane OpenLane(StageLaneContext context) => new HeldLane(inner.OpenLane(context), this);

    private void Read()
    {
      if (Interlocked.Increment(ref passes) == 1)
      {
        afterRead();
      }
    }

    private sealed class HeldLane(IStageLane lane, HeldSweep sweep) : IStageLane
    {
      public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
      {
        var commit = lane.ExecuteBatch(items, cancellationToken);
        sweep.Read();
        return commit;
      }

      public void Dispose() => lane.Dispose();
    }
  }
}
