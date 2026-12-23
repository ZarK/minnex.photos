using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

internal static class PipelineEngineTests
{
  private static readonly StageId TestStageId = new("lane_test");

  public static void Run()
  {
    ItemLaneRunsWritesInCommitInItemOrder();
    ItemLaneStopsBatchWhenCancelled();
    ItemLaneFailsOnlyTheThrowingItem();
    ARuntimeFailureLeavesPhotosWaitingUntilTheRuntimeRuns();
    SiblingStagesRunAtTheSameTime();
    DownstreamItemsCompleteWhileUpstreamRuns();
    GeneratedItemsCompleteDownstreamBeforeGenerateReturns();
    DiscoveryStreamsFilesToDownstreamStages();
    ItemWorkersRunInParallelLanes();
    PauseAndCancelWithActiveLanes();
    ClaimedAheadItemKeepsItsLeaseWhileAnotherItemRuns();
    InvalidStageParametersFailOnlyTheirSubtask();
    RestartRecoveryCompletesEveryItemOnce();
    JobStateAndCountersAreTruthful();
    SlowIoReducesFingerprintLanesAndWarnsOncePerChange();
    PerItemLanesClaimMoreOnlyWhileTheWriterIsSlow();
    IdleLanesClaimAheadOfQueuedCommits();
    StagesArePreparedWhenTheirJobStarts();
    AFileCopyIsLeftToItsPhotoByEveryStageThatRunsOncePerPhoto();
    AFailureOfAnotherStepLeavesACopyToItsPhotoWithoutBlockedRows();
    APictureDecisionLeavesACopyToItsPhotoAndReadsTheFileAPhotoShowsNow();
    ANewerJobsLaneGetsTheCpuPermitWhileAnOlderJobKeepsItBusy();
    AFollowUpsStepGivesItsSlotToAnImportsStepAtItsBatchEnd();
    AnImportIsDoneWithAnItemOnceItsOwnStepsEndedBeforeTheStepsThatLearnFromIt();
  }

  private static readonly StageId PreviewStageId = new("engine_preview");
  private static readonly StageId PictureDecisionStageId = new("engine_picture_decision");

  /// <summary>
  /// After the copy decision by the bytes and the previews, the decision by the picture: a file that joined a photo as
  /// a copy it does not show is skipped by the stages that read pixels and the stages after them, with rows that name
  /// its photo; a file that joined a photo and is the file it shows now runs them, for its photo; a photo runs them; and
  /// a picture decision that failed holds no photo back. Every item ends completed and none is blocked.
  /// </summary>
  private static void APictureDecisionLeavesACopyToItsPhotoAndReadsTheFileAPhotoShowsNow()
  {
    const string jobId = "job_picture_decision";
    const int itemCount = 9;
    using var database = CreateEngineDatabase();
    var preview = new FieldName("preview_item");
    var registry = new InMemoryStageRegistry(new[]
    {
      EngineStage(SourceStageId, Array.Empty<FieldName>(), new[] { SourceField }),
      EngineStage(DecideStageId, new[] { SourceField }, new[] { CopyStageContracts.CopyDecisionField }),
      EngineStage(PreviewStageId, new[] { SourceField }, new[] { preview }) with { OptionalGates = new[] { CopyStageContracts.CopyDecisionField } },
      EngineStage(PictureDecisionStageId, new[] { preview }, new[] { CopyStageContracts.NearDuplicateDecisionField }),
      EngineStage(PixelStageId, new[] { preview }, new[] { new FieldName("pixel_item") }) with { OptionalGates = new[] { CopyStageContracts.NearDuplicateDecisionField } },
      EngineStage(ReadingStageId, new[] { new FieldName("pixel_item") }, new[] { new FieldName("reading_item") }),
    });
    using var jobParams = JsonDocument.Parse($"{{\"itemCount\":{itemCount}}}");
    new PipelineJobCreationService(database.Path, registry, jobIdFactory: () => jobId).Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        jobId,
        new[] { SourceStageId, DecideStageId, PreviewStageId, PictureDecisionStageId, PixelStageId, ReadingStageId },
        ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 8),
        JobParams: jobParams.RootElement.Clone()));

    // Of each three files: a photo, a copy of it, and a richer file of it the photo shows now; the fourth file's
    // picture decision fails.
    string PhotoOf(int index) => $"library_item_{index - index % 3}";
    var decide = new RecordingStage(DecideStageId, item => new StageExecutionResult(
        Success: true,
        OutputFields: new Dictionary<string, string> { [CopyStageContracts.CopyDecisionField.Value] = CopyDecisions.Photo },
        MinnexItemId: $"item_{item.ItemIndex}"));
    var previews = new RecordingStage(PreviewStageId, item => new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string> { [preview.Value] = "made" }, MinnexItemId: item.MinnexItemId));
    var picture = new RecordingStage(PictureDecisionStageId, item => item.ItemIndex == 4
        ? new StageExecutionResult(Success: false, ErrorMessage: "The pictures could not be read.")
        : new StageExecutionResult(
            Success: true,
            OutputFields: new Dictionary<string, string> { [CopyStageContracts.NearDuplicateDecisionField.Value] = (item.ItemIndex % 3) switch { 1 => CopyDecisions.Copy, 2 => CopyDecisions.Shown, _ => CopyDecisions.Photo } },
            MinnexItemId: PhotoOf(item.ItemIndex)));
    var pixel = new RecordingStage(PixelStageId, _ => new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string> { ["pixel_item"] = "read" }));
    var reading = new RecordingStage(ReadingStageId, _ => new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string> { ["reading_item"] = "read" }));
    CreateEngineScheduler(database.Path, new GatedItemExecutor(SourceStageId, _ => true, SourceField.Value), decide, previews, picture, pixel, reading).Tick();

    var copies = new[] { 1, 7 };
    var reads = Enumerable.Range(0, itemCount).Except(copies).ToArray();
    RequireEngine(previews.Ran.Order().SequenceEqual(Enumerable.Range(0, itemCount)), "Every photo of its own after the bytes makes its previews.");
    RequireEngine(pixel.Ran.Order().SequenceEqual(reads) && reading.Ran.Order().SequenceEqual(reads), $"The pixel stages read every photo, every file a photo shows now and the file whose decision failed, never a copy; pixel ran {string.Join(",", pixel.Ran.Order())}.");
    RequireEngine(pixel.MinnexItemOf[2] == PhotoOf(2) && pixel.MinnexItemOf[8] == PhotoOf(8), "A file a photo shows now is read for its photo.");
    foreach (var stage in new[] { PixelStageId, ReadingStageId })
    {
      var skipped = ScalarValue<string>(database.Path, $"SELECT group_concat(item_index || ':' || minnex_item_id, ',') FROM (SELECT item_index, minnex_item_id FROM job_subtask_items WHERE subtask_id = 'subtask_{jobId}_{stage.Value}' AND state = 'completed' AND json_extract(output_fields, '$.skipped') = 'copy' ORDER BY item_index);");
      RequireEngine(skipped == string.Join(",", copies.Select(index => $"{index}:{PhotoOf(index)}")), $"{stage.Value} has a completed row for each copy that says it skipped it and names its photo; got {skipped}.");
    }

    RequireEngine(ScalarValue<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE job_id = '{jobId}' AND state = 'blocked';") == 0, "No row of the job is blocked.");
  }

  private static readonly StageId ResolveStageId = new("engine_resolve");
  private static readonly StageId DecideStageId = new("engine_decide");
  private static readonly StageId PixelStageId = new("engine_pixel");
  private static readonly StageId ReadingStageId = new("engine_reading");
  private static readonly StageId MergeStageId = new("engine_merge");

  /// <summary>
  /// Every second item is a file that joined the photo of the item before it. The stage that waits for the copy
  /// decision, and the stage after it that takes its fields only from it, run each photo once and never a copy: a copy
  /// gets a completed row there that says it skipped it and names its photo, with no blocked row and no work. The stage
  /// that also takes a field every file has runs for every file, the copy with its photo's id. The job completes with
  /// every item counted as completed.
  /// </summary>
  private static void AFileCopyIsLeftToItsPhotoByEveryStageThatRunsOncePerPhoto()
  {
    const string jobId = "job_copy_decision";
    const int itemCount = 8;
    using var database = CreateEngineDatabase();
    var registry = new InMemoryStageRegistry(new[]
    {
      EngineStage(SourceStageId, Array.Empty<FieldName>(), new[] { SourceField }),
      EngineStage(DecideStageId, new[] { SourceField }, new[] { CopyStageContracts.CopyDecisionField }),
      EngineStage(PixelStageId, new[] { SourceField }, new[] { new FieldName("pixel_item") }) with { OptionalGates = new[] { CopyStageContracts.CopyDecisionField } },
      EngineStage(ReadingStageId, new[] { new FieldName("pixel_item") }, new[] { new FieldName("reading_item") }),
      EngineStage(MergeStageId, new[] { SourceField, new FieldName("pixel_item") }, new[] { new FieldName("merge_item") }),
    });
    using var jobParams = JsonDocument.Parse($"{{\"itemCount\":{itemCount}}}");
    new PipelineJobCreationService(database.Path, registry, jobIdFactory: () => jobId).Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        jobId,
        new[] { SourceStageId, DecideStageId, PixelStageId, ReadingStageId, MergeStageId },
        ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 8),
        JobParams: jobParams.RootElement.Clone()));
    var photoOf = new Dictionary<int, string>();
    for (var index = 0; index < itemCount; index++)
    {
      photoOf[index] = $"library_item_{index - index % 2 + 1:000000}";
    }

    var decide = new RecordingStage(DecideStageId, item => new StageExecutionResult(
        Success: true,
        OutputFields: new Dictionary<string, string> { [CopyStageContracts.CopyDecisionField.Value] = item.ItemIndex % 2 == 1 ? CopyDecisions.Copy : CopyDecisions.Photo },
        MinnexItemId: photoOf[item.ItemIndex]));
    var pixel = new RecordingStage(PixelStageId, _ => new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string> { ["pixel_item"] = "read" }));
    var reading = new RecordingStage(ReadingStageId, _ => new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string> { ["reading_item"] = "read" }));
    var merge = new RecordingStage(MergeStageId, _ => new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string> { ["merge_item"] = "merged" }));
    CreateEngineScheduler(database.Path, new GatedItemExecutor(SourceStageId, _ => true, SourceField.Value), decide, pixel, reading, merge).Tick();

    var photos = Enumerable.Range(0, itemCount).Where(index => index % 2 == 0).ToArray();
    RequireEngine(pixel.Ran.Order().SequenceEqual(photos) && reading.Ran.Order().SequenceEqual(photos), $"The stages that run once per photo run each photo once and no copy; pixel ran {string.Join(",", pixel.Ran.Order())}, reading ran {string.Join(",", reading.Ran.Order())}.");
    RequireEngine(merge.Ran.Order().SequenceEqual(Enumerable.Range(0, itemCount)), "The stage that also takes a field every file has runs every file.");
    RequireEngine(merge.MinnexItemOf.All(pair => pair.Value == photoOf[pair.Key]), "A copy reaches that stage with its photo's id.");
    foreach (var stage in new[] { PixelStageId, ReadingStageId })
    {
      var skipped = ScalarValue<string>(database.Path, $"SELECT group_concat(item_index || ':' || minnex_item_id, ',') FROM (SELECT item_index, minnex_item_id FROM job_subtask_items WHERE subtask_id = 'subtask_{jobId}_{stage.Value}' AND state = 'completed' AND json_extract(output_fields, '$.skipped') = 'copy' ORDER BY item_index);");
      RequireEngine(
          skipped == string.Join(",", Enumerable.Range(0, itemCount).Where(index => index % 2 == 1).Select(index => $"{index}:{photoOf[index]}")),
          $"{stage.Value} has a completed row for each copy that says it skipped it and names its photo; got {skipped}.");
      RequireEngine(
          ScalarValue<string>(database.Path, $"SELECT state || ' ' || total_items || ' ' || completed_items || ' ' || blocked_items FROM job_subtasks WHERE job_id = '{jobId}' AND stage_id = '{stage.Value}';") == $"completed {itemCount} {itemCount} 0",
          $"{stage.Value} counts every file finished and none blocked.");
    }

    RequireEngine(ScalarValue<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE job_id = '{jobId}' AND state = 'blocked';") == 0, "No row of the job is blocked.");
    RequireEngine(
        ScalarValue<string>(database.Path, $"SELECT state || ' ' || completed_items || ' ' || failed_items FROM jobs WHERE id = '{jobId}';") == $"completed {itemCount} 0",
        "The job completes with every item counted as completed.");
  }

  /// <summary>
  /// A stage that runs once per photo also takes a field from a stage every file runs, which fails for some files.
  /// Whether that stage fails before the copy decision or after it, a copy whose file it failed for is still skipped
  /// there and after it, with no blocked row, and a photo whose file it failed for is blocked there and after it.
  /// </summary>
  private static void AFailureOfAnotherStepLeavesACopyToItsPhotoWithoutBlockedRows()
  {
    foreach (var failsBeforeTheDecision in new[] { true, false })
    {
      var jobId = failsBeforeTheDecision ? "job_fails_before" : "job_fails_after";
      const int itemCount = 6;
      var failing = new[] { 1, 2, 3, 4 };
      using var database = CreateEngineDatabase();
      var resolved = new FieldName("resolved_item");
      var registry = new InMemoryStageRegistry(new[]
      {
        EngineStage(SourceStageId, Array.Empty<FieldName>(), new[] { SourceField }),
        EngineStage(ResolveStageId, new[] { SourceField }, new[] { resolved }),
        EngineStage(DecideStageId, new[] { SourceField }, new[] { CopyStageContracts.CopyDecisionField }),
        EngineStage(PixelStageId, new[] { resolved }, new[] { new FieldName("pixel_item") }) with { OptionalGates = new[] { CopyStageContracts.CopyDecisionField } },
        EngineStage(ReadingStageId, new[] { new FieldName("pixel_item") }, new[] { new FieldName("reading_item") }),
      });
      using var jobParams = JsonDocument.Parse($"{{\"itemCount\":{itemCount}}}");
      new PipelineJobCreationService(database.Path, registry, jobIdFactory: () => jobId).Create(new PipelineJobCreationRequest(
          PipelineJobType.Import,
          jobId,
          new[] { SourceStageId, ResolveStageId, DecideStageId, PixelStageId, ReadingStageId },
          ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 8),
          JobParams: jobParams.RootElement.Clone()));

      // One stage waits until the other ended every item, so its rows land first.
      void AwaitEnded(StageId stage)
      {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var sql = $"SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = 'subtask_{jobId}_{stage.Value}' AND state IN ('completed', 'failed', 'blocked');";
        while (ScalarValue<int>(database.Path, sql) < itemCount)
        {
          RequireEngine(clock.Elapsed < TimeSpan.FromSeconds(30), $"{stage.Value} ends every item.");
          Thread.Sleep(10);
        }
      }

      var resolve = new RecordingStage(ResolveStageId, item =>
      {
        if (!failsBeforeTheDecision)
        {
          AwaitEnded(DecideStageId);
        }

        return failing.Contains(item.ItemIndex)
            ? new StageExecutionResult(Success: false, ErrorMessage: "The file's metadata cannot be read.")
            : new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string> { [resolved.Value] = "resolved" });
      });
      var decide = new RecordingStage(DecideStageId, item =>
      {
        if (failsBeforeTheDecision)
        {
          AwaitEnded(ResolveStageId);
        }

        return new StageExecutionResult(
            Success: true,
            OutputFields: new Dictionary<string, string> { [CopyStageContracts.CopyDecisionField.Value] = item.ItemIndex % 2 == 1 ? CopyDecisions.Copy : CopyDecisions.Photo },
            MinnexItemId: $"library_item_{item.ItemIndex - item.ItemIndex % 2}");
      });
      var pixel = new RecordingStage(PixelStageId, _ => new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string> { ["pixel_item"] = "read" }));
      var reading = new RecordingStage(ReadingStageId, _ => new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string> { ["reading_item"] = "read" }));
      CreateEngineScheduler(database.Path, new GatedItemExecutor(SourceStageId, _ => true, SourceField.Value), resolve, decide, pixel, reading).Tick();

      var when = failsBeforeTheDecision ? "before" : "after";
      RequireEngine(pixel.Ran.Order().SequenceEqual(new[] { 0 }) && reading.Ran.Order().SequenceEqual(new[] { 0 }), $"Failing {when} the decision, only the photo with every field runs the stages once per photo.");
      foreach (var stage in new[] { PixelStageId, ReadingStageId })
      {
        var rows = ScalarValue<string>(database.Path, $"SELECT group_concat(item_index || ':' || state || ':' || COALESCE(json_extract(output_fields, '$.skipped'), '-'), ',') FROM (SELECT item_index, state, output_fields FROM job_subtask_items WHERE subtask_id = 'subtask_{jobId}_{stage.Value}' ORDER BY item_index);");
        RequireEngine(
            rows == "0:completed:-,1:completed:copy,2:blocked:-,3:completed:copy,4:blocked:-,5:completed:copy",
            $"Failing {when} the decision, {stage.Value} skips every copy, whatever failed for it, and blocks the photos it cannot run; got {rows}.");
        RequireEngine(
            ScalarValue<string>(database.Path, $"SELECT total_items || ' ' || completed_items || ' ' || blocked_items FROM job_subtasks WHERE job_id = '{jobId}' AND stage_id = '{stage.Value}';") == $"{itemCount} 4 2",
            $"Failing {when} the decision, {stage.Value} counts the copies finished and blocks only the photos.");
      }
    }
  }

  /// <summary>A per-item stage that answers each item with a result of its own and records the items it ran, with their minnex items.</summary>
  private sealed class RecordingStage(StageId stageId, Func<PipelineWorkItem, StageExecutionResult> answer) : ItemStageExecutor
  {
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, string?> ran = new();

    public override StageId StageId { get; } = stageId;

    public IReadOnlyList<int> Ran => ran.Keys.ToArray();

    public IReadOnlyDictionary<int, string?> MinnexItemOf => ran;

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
    {
      ran[item.ItemIndex] = item.MinnexItemId;
      return new ItemOutcome(answer(item));
    }
  }

  /// <summary>
  /// An import of two photos, one item of each, runs a step on each, a second step after it, the merge of their values
  /// and a whole-library step that learns from them. Neither item is done while its second step waits. Once its second
  /// step and the merge ended, the item is done in the import, while the step that learns from it still runs, and each
  /// is numbered once, also after the import ended.
  /// </summary>
  private static void AnImportIsDoneWithAnItemOnceItsOwnStepsEndedBeforeTheStepsThatLearnFromIt()
  {
    using var database = CreateEngineDatabase();
    var leftField = new FieldName("left_item");
    var mergedField = new FieldName("merged_item");
    var registry = new InMemoryStageRegistry(new[]
    {
      EngineStage(SourceStageId, Array.Empty<FieldName>(), new[] { SourceField }),
      EngineStage(LeftStageId, new[] { SourceField }, new[] { leftField }),
      EngineSweep(CopyStageContracts.FuseMetadataStageId, leftField, mergedField),
      EngineSweep(LearnStageId, SourceField, new FieldName("learnt_item")),
    });
    using var jobParams = JsonDocument.Parse("{\"itemCount\":2}");
    var jobId = new PipelineJobCreationService(database.Path, registry, jobIdFactory: () => "job_import_done").Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Photos",
        new[] { SourceStageId, LeftStageId, CopyStageContracts.FuseMetadataStageId, LearnStageId },
        JobParams: jobParams.RootElement.Clone())).JobId;
    using var left = new SemaphoreSlim(0);
    using var learn = new SemaphoreSlim(0);
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(8, ConvergenceBudget: 2, LaneBudget: 8),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[]
        {
          new GatedItemExecutor(SourceStageId, _ => true, SourceField.Value),
          new GatedItemExecutor(LeftStageId, _ => left.Wait(EngineWaitTimeout), leftField.Value),
          new GatedItemExecutor(CopyStageContracts.FuseMetadataStageId, _ => true, mergedField.Value),
          new GatedItemExecutor(LearnStageId, _ => learn.Wait(EngineWaitTimeout), "learnt_item"),
        }));
    string[] Done() => Rows(database.Path, $"SELECT minnex_item_id FROM job_items_done WHERE job_id = '{jobId}' ORDER BY seq;");
    RequireEngine(
        Rows(database.Path, $"SELECT minnex_item_id FROM job_photo_items WHERE job_id = '{jobId}' ORDER BY minnex_item_id;").SequenceEqual(new[] { "library_item_000001", "library_item_000002" }),
        "The import numbers its item of each photo it is seeded with.");
    var tick = Task.Run(scheduler.Tick);
    try
    {
      WaitUntil(() => CompletedItems(database.Path, jobId, SourceStageId) == 2, "The first step ends for both photos.");
      RequireEngine(Done().Length == 0, "No item is done while its second step waits.");
      left.Release(2);
      WaitUntil(() => CompletedItems(database.Path, jobId, CopyStageContracts.FuseMetadataStageId) == 2, "The values of both photos are merged.");
      WaitUntil(() => Done().Length == 2, "Both items are done once their own steps ended.");
      RequireEngine(CompletedItems(database.Path, jobId, LearnStageId) == 0, "They are done while the step that learns from them still runs.");
    }
    finally
    {
      left.Release(10);
      learn.Release(10);
      tick.GetAwaiter().GetResult();
    }

    RequireEngine(
        Done().Order(StringComparer.Ordinal).SequenceEqual(new[] { "library_item_000001", "library_item_000002" }),
        $"Each item is numbered once in the import; got {string.Join(", ", Done())}.");
  }

  /// <summary>
  /// An older job's lane holds the only CPU permit and always has its next item claimed. A newer job's lane waits for
  /// the permit, and says so; the older lane offers the permit between its batches and keeps it while it comes first,
  /// and after three such batches, long before the older job runs out of work, the newer lane gets it for one batch,
  /// then gives it back. While the newer lane runs, every item the older lane ran is written and none is held: the
  /// older lane wrote what it finished and handed back what it had claimed ahead before it gave the permit away.
  /// </summary>
  private static void ANewerJobsLaneGetsTheCpuPermitWhileAnOlderJobKeepsItBusy()
  {
    using var database = CreateEngineDatabase();
    using var older = new SemaphoreSlim(0);
    var executed = new List<string>();
    (int Ran, int Written, int Held)? olderWhileNewerRan = null;
    var source = new GatedItemExecutor(SourceStageId, item =>
    {
      var job = item.ItemId.Contains("job_1_older", StringComparison.Ordinal) ? "older" : "newer";
      lock (executed)
      {
        if (job == "newer" && olderWhileNewerRan is null)
        {
          olderWhileNewerRan = (
              executed.Count,
              CompletedItems(database.Path, "job_1_older", SourceStageId),
              ScalarValue<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_1_older' AND state IN ('queued', 'active');"));
        }

        executed.Add($"{job}:{item.ItemIndex}");
      }

      return job == "newer" || older.Wait(EngineWaitTimeout);
    }, SourceField.Value);
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(8, LaneBudget: 1),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { source }));
    const int OlderItems = 40;
    CreateEngineJob(database.Path, "job_1_older", new[] { SourceStageId }, itemCount: OlderItems, sourceItemWorkers: 1);
    var tick = Task.Run(scheduler.Tick);
    try
    {
      string[] Executed()
      {
        lock (executed)
        {
          return executed.ToArray();
        }
      }

      WaitUntil(() => Executed().Contains("older:0"), "The older job's lane works on its first item.");
      Thread.Sleep(20);
      CreateEngineJob(database.Path, "job_2_newer", new[] { SourceStageId }, itemCount: 2, sourceItemWorkers: 1);
      scheduler.Wake();
      var newerSubtask = $"subtask_job_2_newer_{SourceStageId.Value}";
      WaitUntil(() => scheduler.WaitReasons().GetValueOrDefault(newerSubtask) == PipelineWaitReason.Permit, "The newer job's step waits for a CPU permit, and says so.");

      for (var released = 1; released < OlderItems && !Executed().Any(entry => entry.StartsWith("newer:", StringComparison.Ordinal)); released++)
      {
        older.Release();
        WaitUntil(() => Executed().Length > released, $"The engine goes on after the older job's item {released - 1}.");
      }

      var order = Executed();
      var firstNewer = Array.FindIndex(order, entry => entry.StartsWith("newer:", StringComparison.Ordinal));
      RequireEngine(
          firstNewer > PipelinePermitQueue.MaxPassOvers && firstNewer < OlderItems / 2,
          $"The newer job's lane gets the permit after the older lane kept it for {PipelinePermitQueue.MaxPassOvers} batches, long before the older job runs out of work; ran {string.Join(", ", order)}.");
      Console.WriteLine($"CPU permits: a newer job's lane got the only permit after {firstNewer} items of an older job's lane that always had work.");
      RequireEngine(
          olderWhileNewerRan is { } seen && seen.Written == seen.Ran && seen.Held == 0,
          $"While the newer lane runs, the older lane's items are all written and none is held; it ran {olderWhileNewerRan?.Ran}, {olderWhileNewerRan?.Written} were written and {olderWhileNewerRan?.Held} held.");
      WaitUntil(() => Executed().Length > firstNewer + 1, "The engine goes on after the newer job's batch.");
      RequireEngine(Executed()[firstNewer + 1].StartsWith("older:", StringComparison.Ordinal), $"The older job's lane gets the permit back after the newer lane's batch; ran {string.Join(", ", Executed())}.");
    }
    finally
    {
      older.Release(100);
      tick.GetAwaiter().GetResult();
    }

    RequireEngine(CompletedItems(database.Path, "job_2_newer", SourceStageId) == 2 && CompletedItems(database.Path, "job_1_older", SourceStageId) == OlderItems, "Both jobs complete every item.");
  }

  /// <summary>
  /// While the writer works through a queue of slow upstream commits, a downstream lane that holds
  /// nothing gets the item that became ready within about one commit, not after the queued ones:
  /// each downstream item starts soon after the commit that made it ready.
  /// </summary>
  private static void IdleLanesClaimAheadOfQueuedCommits()
  {
    const string jobId = "job_idle_claims";
    const int itemCount = 32;
    var write = TimeSpan.FromMilliseconds(80);
    using var database = CreateEngineDatabase();
    CreateEngineJob(database.Path, jobId, new[] { SourceStageId, LeftStageId }, itemCount, sourceItemWorkers: 6, leftItemWorkers: 12);
    var committed = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
    var started = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
    var source = new TimedItemExecutor(SourceStageId, write, SourceField.Value, onCommitted: index => committed[index] = System.Diagnostics.Stopwatch.GetTimestamp());
    var downstream = new TimedItemExecutor(LeftStageId, TimeSpan.Zero, null, onStarted: index => started.TryAdd(index, System.Diagnostics.Stopwatch.GetTimestamp()));
    new PipelineSchedulerService(database.Path, new PipelineSchedulerOptions(32, LaneBudget: 32), executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { source, downstream })).Tick();

    RequireEngine(CompletedItems(database.Path, jobId, LeftStageId) == itemCount, "Every downstream item should complete.");
    var gaps = started.Keys.Where(committed.ContainsKey)
        .Select(index => System.Diagnostics.Stopwatch.GetElapsedTime(committed[index], started[index]).TotalMilliseconds)
        .Order()
        .ToArray();
    var median = gaps[gaps.Length / 2];
    Console.WriteLine($"Idle lane claims: {gaps.Length} downstream items started a median {median:0} ms after their commit; each upstream commit takes {write.TotalMilliseconds:0} ms.");
    RequireEngine(gaps.Length == itemCount, "Every downstream item should start after the commit of its upstream item.");
    RequireEngine(median < 3 * write.TotalMilliseconds, $"A downstream item should start within a few commits of the one that made it ready; the median gap was {median:0} ms with {write.TotalMilliseconds:0} ms commits.");
  }

  /// <summary>A stage that opens something slow is asked to prepare it once, when its job starts, before its first item runs.</summary>
  private static void StagesArePreparedWhenTheirJobStarts()
  {
    const string jobId = "job_prepared";
    using var database = CreateEngineDatabase();
    CreateEngineJob(database.Path, jobId, new[] { SourceStageId, LeftStageId }, itemCount: 4);
    using var releaseSource = new ManualResetEventSlim();
    var source = new GatedItemExecutor(SourceStageId, _ => releaseSource.Wait(EngineWaitTimeout), SourceField.Value);
    var downstream = new PreparingItemExecutor(LeftStageId);
    var scheduler = CreateEngineScheduler(database.Path, source, downstream);
    var tick = Task.Run(() => scheduler.Tick());
    try
    {
      WaitUntil(() => downstream.Prepared == 1, "The downstream stage should be prepared while the job's first stage still runs.");
      RequireEngine(downstream.ItemsBeforePrepared == 0 && CompletedItems(database.Path, jobId, LeftStageId) == 0, "The stage should be prepared before any of its items runs.");
    }
    finally
    {
      releaseSource.Set();
      tick.GetAwaiter().GetResult();
    }

    RequireEngine(CompletedItems(database.Path, jobId, LeftStageId) == 4 && downstream.Prepared == 1, "The stage should run every item and be prepared once for its job.");
  }

  private static void ItemLaneRunsWritesInCommitInItemOrder()
  {
    using var database = CreateDatabase();
    var log = new List<string>();
    var executor = new RecordingItemExecutor(log, failItemId: null);
    var items = WorkItems(3);

    var results = PipelineEngineTestSupport.RunLaneBatch(executor, database.Path, "job_lane", "subtask_lane", TestStageId, items, EmptyJobParams());

    Require(
        log.SequenceEqual(new[] { "execute:item_0", "execute:item_1", "execute:item_2", "write:item_0", "write:item_1", "write:item_2" }),
        $"Item writes should run in the commit, after every item executed, in item order; got {string.Join(", ", log)}.");
    Require(results.Select(result => result.ItemId).SequenceEqual(items.Select(item => item.ItemId)), "Results should come back in item order.");
    Require(results.All(result => result.Result.Success), "Every item should succeed.");
    Require(
        ReadWrittenItemIds(database.Path).SequenceEqual(items.Select(item => item.ItemId)),
        "The commit should persist each item's write in item order.");
  }

  private static void ItemLaneStopsBatchWhenCancelled()
  {
    using var database = CreateDatabase();
    using var cancellation = new CancellationTokenSource();
    var executed = new List<string>();
    var executor = new CancellingStageExecutor(executed, cancelOnItemId: "item_1", cancellation);
    var items = WorkItems(3);
    var context = new StageLaneContext(database.Path, "job_lane", "subtask_lane", TestStageId, PipelineExecutionClass.StreamingItemWorker, EmptyJobParams(), 0, (_, _) => { });

    using var lane = ItemLane.ForStageExecutor(executor, context);
    var commit = lane.ExecuteBatch(items, cancellation.Token);
    IReadOnlyList<StageItemResult> results;
    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      results = commit(command);
      transaction.Commit();
    }

    Require(executed.SequenceEqual(new[] { "item_0", "item_1" }), $"The batch should stop at the cancelled item; executed {string.Join(", ", executed)}.");
    Require(results.Count == 1 && results[0].ItemId == "item_0" && results[0].Result.Success, "Only the item finished before cancellation should have a result.");
  }

  private static void ItemLaneFailsOnlyTheThrowingItem()
  {
    using var database = CreateDatabase();
    var log = new List<string>();
    var executor = new RecordingItemExecutor(log, failItemId: "item_1");
    var items = WorkItems(3);

    var results = PipelineEngineTestSupport.RunLaneBatch(executor, database.Path, "job_lane", "subtask_lane", TestStageId, items, EmptyJobParams());

    Require(results.Select(result => result.ItemId).SequenceEqual(items.Select(item => item.ItemId)), "Every item should have a result, in item order.");
    Require(results[0].Result.Success && results[2].Result.Success, "Items around the failing item should succeed.");
    var failed = results[1].Result;
    Require(!failed.Success, "The throwing item should fail.");
    Require(failed.ErrorMessage == "Decoder crashed.", $"The failure should carry the exception message; got '{failed.ErrorMessage}'.");
    Require(!string.IsNullOrWhiteSpace(failed.ErrorStack), "The failure should carry the exception stack.");
    Require(
        ReadWrittenItemIds(database.Path).SequenceEqual(new[] { "item_0", "item_2" }),
        "Only the items that succeeded should write.");
  }

  private static IReadOnlyList<PipelineWorkItem> WorkItems(int count) =>
      Enumerable.Range(0, count)
          .Select(index => new PipelineWorkItem($"item_{index}", index, $"C:/Photos/{index}.jpg", $"file_{index}", null))
          .ToArray();

  private static JsonElement EmptyJobParams()
  {
    using var document = JsonDocument.Parse("{}");
    return document.RootElement.Clone();
  }

  private static IReadOnlyList<string> ReadWrittenItemIds(string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT item_id FROM lane_writes ORDER BY sequence;";
    using var reader = command.ExecuteReader();
    var itemIds = new List<string>();
    while (reader.Read())
    {
      itemIds.Add(reader.GetString(0));
    }

    return itemIds;
  }

  private static TestDatabase CreateDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "engine-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "minnex-engine.sqlite");
    var connectionString = new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWriteCreate,
      Pooling = false,
    }.ToString();
    using var connection = new SqliteConnection(connectionString);
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
            PRAGMA journal_mode = WAL;
            CREATE TABLE lane_writes (sequence INTEGER PRIMARY KEY AUTOINCREMENT, item_id TEXT NOT NULL);
            """;
    command.ExecuteNonQuery();
    return new TestDatabase(root, databasePath);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class RecordingItemExecutor : ItemStageExecutor
  {
    private readonly List<string> log;
    private readonly string? failItemId;

    public RecordingItemExecutor(List<string> log, string? failItemId)
    {
      this.log = log;
      this.failItemId = failItemId;
    }

    public override StageId StageId => TestStageId;

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
    {
      log.Add($"execute:{item.ItemId}");
      if (item.ItemId == failItemId)
      {
        throw new InvalidOperationException("Decoder crashed.");
      }

      return new ItemOutcome(
          new StageExecutionResult(Success: true),
          command =>
          {
            log.Add($"write:{item.ItemId}");
            command.Parameters.Clear();
            command.CommandText = "INSERT INTO lane_writes (item_id) VALUES ($itemId);";
            command.Parameters.AddWithValue("$itemId", item.ItemId);
            command.ExecuteNonQuery();
          });
    }
  }

  private sealed class CancellingStageExecutor : IStageExecutor
  {
    private readonly List<string> executed;
    private readonly string cancelOnItemId;
    private readonly CancellationTokenSource cancellation;

    public CancellingStageExecutor(List<string> executed, string cancelOnItemId, CancellationTokenSource cancellation)
    {
      this.executed = executed;
      this.cancelOnItemId = cancelOnItemId;
      this.cancellation = cancellation;
    }

    public StageId StageId => TestStageId;

    public StageExecutionResult Execute(StageExecutionContext context)
    {
      executed.Add(context.ItemId);
      if (context.ItemId == cancelOnItemId)
      {
        cancellation.Cancel();
        context.CancellationToken.ThrowIfCancellationRequested();
      }

      return new StageExecutionResult(Success: true);
    }
  }

  /// <summary>The safety net of every wait on the engine; a wait ends on its event, so only a hang reaches it.</summary>
  private static readonly TimeSpan EngineWaitTimeout = TimeSpan.FromSeconds(60);
  private static readonly StageId SourceStageId = new("engine_source");
  private static readonly StageId LeftStageId = new("engine_left");
  private static readonly StageId RightStageId = new("engine_right");
  private static readonly StageId FileSinkStageId = new("engine_file_sink");
  private static readonly FieldName SourceField = new("source_item");
  private static readonly StageId LearnStageId = new("engine_learn");

  private static void SiblingStagesRunAtTheSameTime()
  {
    using var database = CreateEngineDatabase();
    CreateEngineJob(database.Path, "job_siblings", new[] { SourceStageId, LeftStageId, RightStageId }, itemCount: 1);
    using var bothSiblingsInside = new Barrier(2);
    var left = new GatedItemExecutor(LeftStageId, _ => bothSiblingsInside.SignalAndWait(EngineWaitTimeout));
    var right = new GatedItemExecutor(RightStageId, _ => bothSiblingsInside.SignalAndWait(EngineWaitTimeout));
    var scheduler = CreateEngineScheduler(database.Path, new SourceExecutor(), left, right);

    scheduler.Tick();

    RequireEngine(left.GateResults.SequenceEqual(new[] { true }) && right.GateResults.SequenceEqual(new[] { true }), "Both sibling stages should execute their item at the same time.");
    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_siblings';") == "completed", "The sibling job should complete.");
  }

  private static void DownstreamItemsCompleteWhileUpstreamRuns()
  {
    using var database = CreateEngineDatabase();
    CreateEngineJob(database.Path, "job_streaming", new[] { SourceStageId, LeftStageId }, itemCount: 2);
    using var releaseSecondItem = new ManualResetEventSlim();
    var source = new GatedItemExecutor(SourceStageId, item => item.ItemIndex == 0 || releaseSecondItem.Wait(EngineWaitTimeout), SourceField.Value);
    var scheduler = CreateEngineScheduler(database.Path, source, new GatedItemExecutor(LeftStageId, _ => true));

    var tick = Task.Run(() => scheduler.Tick());
    try
    {
      WaitUntil(() => CompletedItems(database.Path, "job_streaming", LeftStageId) == 1, "The downstream stage should complete the first item.");
      RequireEngine(SubtaskState(database.Path, "job_streaming", SourceStageId) == "running", "The upstream subtask should still run while the downstream item completes.");
    }
    finally
    {
      releaseSecondItem.Set();
      tick.GetAwaiter().GetResult();
    }

    RequireEngine(CompletedItems(database.Path, "job_streaming", LeftStageId) == 2, "The downstream stage should complete every item.");
    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_streaming';") == "completed", "The streaming job should complete.");
  }

  private static void GeneratedItemsCompleteDownstreamBeforeGenerateReturns()
  {
    using var database = CreateEngineDatabase();
    var sourceFolder = Directory.CreateDirectory(Path.Combine(database.Root, "source")).FullName;
    CreateGeneratorJob(database.Path, "job_generator_streaming", sourceFolder);
    using var finishWalk = new ManualResetEventSlim();
    var generator = new GatedGenerator(Path.Combine(sourceFolder, "a.jpg"), itemCount: 1, afterEmit: () => finishWalk.Wait(EngineWaitTimeout));
    var scheduler = CreateEngineScheduler(database.Path, generator, new GatedItemExecutor(FileSinkStageId, _ => true));

    var tick = Task.Run(() => scheduler.Tick());
    try
    {
      WaitUntil(() => CompletedItems(database.Path, "job_generator_streaming", FileSinkStageId) == 1, "The downstream stage should complete the generated item.");
      RequireEngine(!generator.Returned, "The generated item should complete downstream before Generate returns.");
      RequireEngine(SubtaskState(database.Path, "job_generator_streaming", PipelineReferenceStages.DiscoveryStageId) == "running", "The generator subtask should still run.");
    }
    finally
    {
      finishWalk.Set();
      tick.GetAwaiter().GetResult();
    }

    RequireEngine(SubtaskState(database.Path, "job_generator_streaming", PipelineReferenceStages.DiscoveryStageId) == "completed", "The generator subtask should complete after Generate returns.");
    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_generator_streaming';") == "completed", "The generator job should complete.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT total_items FROM jobs WHERE id = 'job_generator_streaming';") == 1, "Generated items should count as source items.");
  }

  /// <summary>
  /// The real discovery generator over a tree that takes several flushes. Commit order is recorded
  /// by triggers, so the test sees downstream rows become ready and complete while discovery runs.
  /// </summary>
  private static void DiscoveryStreamsFilesToDownstreamStages()
  {
    const string jobId = "job_discovery_streaming";
    const int folderCount = 4;
    const int filesPerFolder = 400;
    const int fileCount = folderCount * filesPerFolder;
    using var database = CreateEngineDatabase();
    var sourceFolder = Directory.CreateDirectory(Path.Combine(database.Root, "source")).FullName;
    for (var folder = 0; folder < folderCount; folder++)
    {
      var directory = Directory.CreateDirectory(Path.Combine(sourceFolder, $"folder_{folder}")).FullName;
      for (var index = 0; index < filesPerFolder; index++)
      {
        // The first file of each folder is empty, so discovery warns about four zero-byte files.
        File.WriteAllBytes(Path.Combine(directory, $"photo_{index:D4}.jpg"), index == 0 ? Array.Empty<byte>() : new byte[] { 0xFF, 0xD8, (byte)index });
      }
    }

    var sourceTreeBefore = SourceTreeSnapshot(sourceFolder);
    CreateGeneratorJob(database.Path, jobId, sourceFolder);
    var discoverySubtaskId = ScalarValue<string>(database.Path, $"SELECT id FROM job_subtasks WHERE job_id = '{jobId}' AND stage_id = 'discovery';");
    var sinkSubtaskId = ScalarValue<string>(database.Path, $"SELECT id FROM job_subtasks WHERE job_id = '{jobId}' AND stage_id = '{FileSinkStageId.Value}';");
    ExecuteEngineSql(database.Path, $"""
            CREATE TABLE commit_order (sequence INTEGER PRIMARY KEY AUTOINCREMENT, event TEXT NOT NULL);
            CREATE TRIGGER record_sink_ready AFTER INSERT ON job_subtask_items
            WHEN NEW.subtask_id = '{sinkSubtaskId}' AND NEW.state = 'ready'
            BEGIN
              INSERT INTO commit_order (event) VALUES ('sink_ready');
            END;
            CREATE TRIGGER record_sink_started AFTER UPDATE OF state ON job_subtasks
            WHEN NEW.id = '{sinkSubtaskId}' AND NEW.state = 'running' AND OLD.state <> 'running'
            BEGIN
              INSERT INTO commit_order (event) VALUES ('sink_started');
            END;
            CREATE TRIGGER record_discovery_finished AFTER UPDATE OF state ON job_subtasks
            WHEN NEW.id = '{discoverySubtaskId}' AND NEW.state <> OLD.state AND NEW.state NOT IN ('pending', 'running', 'paused')
            BEGIN
              INSERT INTO commit_order (event) VALUES ('discovery_finished');
            END;
            """);
    var sink = new FileSinkExecutor();
    var scheduler = CreateEngineScheduler(database.Path, new DiscoveryStageExecutor(database.Path, contentCheck: MediaContentCheck.ByExtensionOnly), sink);

    scheduler.Tick();

    var discoveryFinished = ScalarValue<long>(database.Path, "SELECT sequence FROM commit_order WHERE event = 'discovery_finished';");
    RequireEngine(ScalarValue<long>(database.Path, "SELECT MIN(sequence) FROM commit_order WHERE event = 'sink_ready';") < discoveryFinished, "Downstream items should become ready before discovery finishes.");
    // The walk runs ahead of the emits, so these files take only a few emits; the dispatcher's
    // write turn still comes before the commit that finishes discovery.
    RequireEngine(ScalarValue<long>(database.Path, "SELECT MIN(sequence) FROM commit_order WHERE event = 'sink_started';") < discoveryFinished, "The downstream stage should start before discovery finishes.");
    RequireEngine(SubtaskState(database.Path, jobId, PipelineReferenceStages.DiscoveryStageId) == "completed", "Discovery should end completed; zero-byte warnings do not make it an error.");
    RequireEngine(ScalarValue<string>(database.Path, $"SELECT state FROM jobs WHERE id = '{jobId}';") == "completed", "The discovery job should complete.");
    RequireEngine(ScalarValue<string>(database.Path, $"SELECT total_items || ':' || completed_items || ':' || failed_items FROM jobs WHERE id = '{jobId}';") == $"{fileCount}:{fileCount}:0", "Every discovered file should be one source item and complete.");
    RequireEngine(
        ScalarValue<string>(database.Path, $"SELECT COUNT(*) || ':' || COUNT(DISTINCT item_index) || ':' || MIN(item_index) || ':' || MAX(item_index) FROM job_subtask_items WHERE subtask_id = '{discoverySubtaskId}';") == $"{fileCount}:{fileCount}:0:{fileCount - 1}",
        "Discovery item rows should carry the job-level item indexes 0..n-1.");
    RequireEngine(
        ScalarValue<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items AS item JOIN discovered_files AS file ON file.id = item.discovered_file_id AND file.job_id = item.job_id AND replace(item.file_path, char(92), '/') LIKE '%/' || replace(file.relative_path, char(92), '/') WHERE item.subtask_id = '{discoverySubtaskId}';") == fileCount,
        "Each discovery item row should carry its discovered file id.");
    RequireEngine(
        ScalarValue<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items AS sink JOIN job_subtask_items AS discovered ON discovered.subtask_id = '{discoverySubtaskId}' AND discovered.discovered_file_id = sink.discovered_file_id AND discovered.item_index = sink.item_index WHERE sink.subtask_id = '{sinkSubtaskId}' AND sink.state = 'completed';") == fileCount,
        "Each downstream row should keep its source item's index and discovered file id.");
    RequireEngine(sink.ExecutedPaths.Count == fileCount && sink.ExecutedPaths.Distinct(StringComparer.OrdinalIgnoreCase).Count() == fileCount, "The downstream stage should run each file once.");
    RequireEngine(ScalarValue<int>(database.Path, $"SELECT COUNT(*) FROM job_events WHERE job_id = '{jobId}' AND event_type = 'info' AND subtask_id IS NOT NULL;") == 0, "Discovery should not write per-file info events.");
    RequireEngine(
        ScalarValue<string>(database.Path, $"SELECT COUNT(*) || ':' || SUM(item_count) FROM job_warnings WHERE job_id = '{jobId}' AND warning_type = 'zero_byte_file';") == $"1:{folderCount}",
        "The zero-byte files should aggregate into one warning row.");
    RequireEngine(
        ScalarValue<int>(database.Path, $"SELECT COUNT(DISTINCT occurrence.value ->> '$.path') FROM job_warnings, json_each(job_warnings.details, '$.occurrences') AS occurrence WHERE job_id = '{jobId}' AND warning_type = 'zero_byte_file';") == folderCount,
        "The aggregated warning should keep the path of every zero-byte file.");
    RequireEngine(SourceTreeSnapshot(sourceFolder).SequenceEqual(sourceTreeBefore), "Discovery should leave the source tree unchanged.");
  }

  private static IReadOnlyList<string> SourceTreeSnapshot(string root) =>
      Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
          .Order(StringComparer.Ordinal)
          .Select(path => File.Exists(path)
              ? $"{path}|{new FileInfo(path).Length}|{File.GetLastWriteTimeUtc(path).Ticks}"
              : $"{path}|dir")
          .ToArray();

  private static void ItemWorkersRunInParallelLanes()
  {
    using var database = CreateEngineDatabase();
    CreateEngineJob(database.Path, "job_lanes", new[] { SourceStageId }, itemCount: 4, sourceItemWorkers: 4);
    using var allLanesInside = new Barrier(4);
    var source = new GatedItemExecutor(SourceStageId, _ => allLanesInside.SignalAndWait(EngineWaitTimeout), SourceField.Value);
    var scheduler = CreateEngineScheduler(database.Path, source);

    scheduler.Tick();

    RequireEngine(source.GateResults.Count == 4 && source.GateResults.All(result => result), "Four lanes should run four items inside the executor at once.");
    RequireEngine(CompletedItems(database.Path, "job_lanes", SourceStageId) == 4, "Every item should complete.");
  }

  /// <summary>
  /// A follow-up's step holds the only slot and always has its next item ready when an import's step becomes ready.
  /// The follow-up's lane finishes the item it runs, hands back the one it claimed ahead and claims no other; the
  /// import's step gets the slot and does all its items while the follow-up waits for it, and the follow-up goes on
  /// once the import's step is done.
  /// </summary>
  private static void AFollowUpsStepGivesItsSlotToAnImportsStepAtItsBatchEnd()
  {
    using var database = CreateEngineDatabase();
    using var followUpItem = new SemaphoreSlim(0);
    var executed = new List<string>();
    var source = new GatedItemExecutor(SourceStageId, item =>
    {
      var job = item.ItemId.Contains("job_1_follow_up", StringComparison.Ordinal) ? "follow-up" : "import";
      lock (executed)
      {
        executed.Add($"{job}:{item.ItemIndex}");
      }

      return job == "import" || followUpItem.Wait(EngineWaitTimeout);
    }, SourceField.Value);
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1, LaneBudget: 8),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { source }));
    const int FollowUpItems = 20;
    CreateEngineJob(database.Path, "job_1_follow_up", new[] { SourceStageId }, itemCount: FollowUpItems, sourceItemWorkers: 1, followUp: true);
    var tick = Task.Run(scheduler.Tick);
    try
    {
      string[] Executed()
      {
        lock (executed)
        {
          return executed.ToArray();
        }
      }

      WaitUntil(() => Executed().Contains("follow-up:0"), "The follow-up's lane works on its first item.");
      CreateEngineJob(database.Path, "job_2_import", new[] { SourceStageId }, itemCount: 3, sourceItemWorkers: 1);
      scheduler.Wake();
      WaitUntil(
          () => scheduler.WaitReasons().GetValueOrDefault($"subtask_job_2_import_{SourceStageId.Value}") == PipelineWaitReason.Turn,
          "The import's step waits for the slot the follow-up works off.");
      followUpItem.Release();
      WaitUntil(() => CompletedItems(database.Path, "job_2_import", SourceStageId) == 3, "The import's step gets the follow-up's slot and does its items.");
      var order = Executed();
      RequireEngine(
          order.Take(4).SequenceEqual(new[] { "follow-up:0", "import:0", "import:1", "import:2" }),
          $"The follow-up runs no item after the one in hand until the import's step is done; ran {string.Join(", ", order)}.");
    }
    finally
    {
      followUpItem.Release(100);
      tick.GetAwaiter().GetResult();
    }

    RequireEngine(CompletedItems(database.Path, "job_1_follow_up", SourceStageId) == FollowUpItems, "The follow-up goes on after the import's step and does every item.");
  }

  private static void PauseAndCancelWithActiveLanes()
  {
    PauseKeepsTheExecutingItemAndReleasesClaimedAheadItems();
    CancelKeepsTheExecutingItemAndReleasesClaimedAheadItems();
    CancelledJobCountsNoUnfinishedItem();
    PauseThenResumeWithoutTickCompletesItemsJob();
    PauseThenResumeWithoutTickCompletesGeneratorJob();
    GeneratorEndThatFailsOnceIsRecordedOnRetry();
    GeneratorEndThatCannotBeRecordedFailsItsSubtask();
  }

  private static void PauseKeepsTheExecutingItemAndReleasesClaimedAheadItems()
  {
    using var database = CreateEngineDatabase();
    using var lanes = ActiveLanes.Start(database.Path, "job_pause_lanes");

    lanes.Scheduler.PauseJob("job_pause_lanes");
    lanes.ReleaseExecutingItem();

    RequireEngine(CompletedItems(database.Path, "job_pause_lanes", SourceStageId) == 1, "The executing item should finish after the pause.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_pause_lanes' AND state = 'ready';") == 3, "The claimed-ahead item and the unclaimed items should be ready.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT ready_items * 100 + queued_items * 10 + active_items FROM job_subtasks WHERE job_id = 'job_pause_lanes';") == 300, "The subtask counters should show three ready items and nothing claimed or active.");
    RequireEngine(SubtaskState(database.Path, "job_pause_lanes", SourceStageId) == "paused", "The subtask should pause once its lanes drained.");
    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_pause_lanes';") == "paused", "The job should stay paused.");
    RequireEngine(lanes.ExecutedItemIndexes.SequenceEqual(new[] { 0 }), "Only the executing item should have run.");

    lanes.Scheduler.ResumeJob("job_pause_lanes");
    lanes.Scheduler.Tick();

    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_pause_lanes';") == "completed", "The resumed job should complete.");
    RequireEngine(lanes.ExecutedItemIndexes.Order().SequenceEqual(new[] { 0, 1, 2, 3 }), "Every item should run exactly once across the pause.");
  }

  private static void CancelKeepsTheExecutingItemAndReleasesClaimedAheadItems()
  {
    using var database = CreateEngineDatabase();
    using var lanes = ActiveLanes.Start(database.Path, "job_cancel_lanes");
    var subtaskId = ScalarValue<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_cancel_lanes';");

    var cancel = lanes.Scheduler.CancelSubtask("job_cancel_lanes", subtaskId);
    lanes.ReleaseExecutingItem();

    RequireEngine(cancel.CurrentState == "running", "A subtask with an executing item should keep running until it drains.");
    RequireEngine(CompletedItems(database.Path, "job_cancel_lanes", SourceStageId) == 1, "The executing item should finish after the cancel.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_cancel_lanes' AND state = 'ready';") == 3, "The claimed-ahead item and the unclaimed items should be ready.");
    RequireEngine(SubtaskState(database.Path, "job_cancel_lanes", SourceStageId) == "cancelled", "The subtask should be cancelled once its lanes drained.");
    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_cancel_lanes';") == "cancelled", "The job should end cancelled.");
    RequireEngine(
        ScalarValue<string>(database.Path, "SELECT completed_items || ':' || failed_items || ':' || total_items FROM jobs WHERE id = 'job_cancel_lanes';") == "1:0:4",
        "The cancelled job should count only the item that ran as completed.");
    RequireEngine(lanes.ExecutedItemIndexes.SequenceEqual(new[] { 0 }), "Only the executing item should have run.");
  }

  /// <summary>
  /// A two-stage job is cancelled while item 0 executes in the source stage. Item 0 finishes there
  /// but never reaches the skipped downstream stage, so no item counts as finished, and a pending
  /// rerun takes all four items.
  /// </summary>
  private static void CancelledJobCountsNoUnfinishedItem()
  {
    const string jobId = "job_cancel_counts";
    using var database = CreateEngineDatabase();
    CreateEngineJob(database.Path, jobId, new[] { SourceStageId, LeftStageId }, itemCount: 4);
    using var release = new ManualResetEventSlim();
    using var executing = new ManualResetEventSlim();
    var source = new GatedItemExecutor(SourceStageId, item =>
    {
      if (item.ItemIndex != 0)
      {
        return true;
      }

      executing.Set();
      return release.Wait(EngineWaitTimeout);
    }, SourceField.Value);
    var left = new GatedItemExecutor(LeftStageId, _ => true);
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(8, LaneBudget: 1),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { source, left }));

    var tick = Task.Run(() => scheduler.Tick());
    try
    {
      // The active count is written while the lane starts the item, so it does not show that the item executes.
      // A cancel that comes before the executor is entered releases the item, so the test waits for the entry.
      RequireEngine(executing.Wait(EngineWaitTimeout), "The source stage should execute item 0.");
      scheduler.CancelJob(jobId);
    }
    finally
    {
      release.Set();
      tick.GetAwaiter().GetResult();
    }

    RequireEngine(ScalarValue<string>(database.Path, $"SELECT state FROM jobs WHERE id = '{jobId}';") == "cancelled", "The job should end cancelled.");
    RequireEngine(CompletedItems(database.Path, jobId, SourceStageId) == 1, "The executing item should finish the source stage.");
    RequireEngine(left.GateResults.Count == 0, "The skipped downstream stage should run nothing.");
    RequireEngine(
        ScalarValue<string>(database.Path, $"SELECT completed_items || ':' || failed_items || ':' || total_items FROM jobs WHERE id = '{jobId}';") == "0:0:4",
        "No item ran every stage, so none should count as completed or failed.");

    var rerun = new PipelineRerunService(database.Path, EngineStageRegistry(), jobIdFactory: () => "job_cancel_counts_rerun")
        .CreateRerun(new PipelineRerunCreationRequest(jobId, RerunScope.Pending));
    RequireEngine(
        ScalarValue<int>(database.Path, $"SELECT total_items FROM jobs WHERE id = '{rerun.JobId}';") == 4,
        "A pending rerun should take every unfinished item, including the one that finished only the source stage.");
  }

  private static void PauseThenResumeWithoutTickCompletesItemsJob()
  {
    using var database = CreateEngineDatabase();
    using var lanes = ActiveLanes.Start(database.Path, "job_quick_resume");

    lanes.Scheduler.PauseJob("job_quick_resume");
    lanes.Scheduler.ResumeJob("job_quick_resume");
    lanes.ReleaseExecutingItem();

    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_quick_resume';") == "completed", "A job resumed right after its pause should complete.");
    RequireEngine(CompletedItems(database.Path, "job_quick_resume", SourceStageId) == 4, "Every item should complete.");
    RequireEngine(lanes.ExecutedItemIndexes.Order().SequenceEqual(new[] { 0, 1, 2, 3 }), "Every item should run exactly once.");
  }

  private static void PauseThenResumeWithoutTickCompletesGeneratorJob()
  {
    using var database = CreateEngineDatabase();
    var sourceFolder = Directory.CreateDirectory(Path.Combine(database.Root, "source")).FullName;
    CreateGeneratorJob(database.Path, "job_quick_resume_generator", sourceFolder);
    using var firstEmitted = new ManualResetEventSlim();
    using var finishWalk = new ManualResetEventSlim();
    var files = new[] { "a.jpg", "b.jpg", "c.jpg" }.Select(name => Path.Combine(sourceFolder, name)).ToArray();
    var generator = new WalkingGenerator(files, afterFirstEmit: () =>
    {
      firstEmitted.Set();
      finishWalk.Wait(EngineWaitTimeout);
    });
    var sunk = new List<string>();
    var sink = new GatedItemExecutor(FileSinkStageId, item =>
    {
      lock (sunk)
      {
        sunk.Add(item.FilePath ?? string.Empty);
      }

      return true;
    });
    var scheduler = CreateEngineScheduler(database.Path, generator, sink);

    var tick = Task.Run(() => scheduler.Tick());
    try
    {
      WaitUntil(() => firstEmitted.IsSet, "The generator should emit its first file.");
      scheduler.PauseJob("job_quick_resume_generator");
      scheduler.ResumeJob("job_quick_resume_generator");
    }
    finally
    {
      finishWalk.Set();
      tick.GetAwaiter().GetResult();
    }

    RequireEngine(generator.Walks == 2, $"The stopped generator should end and a fresh one should walk again; walks: {generator.Walks}.");
    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_quick_resume_generator';") == "completed", "A generator job resumed right after its pause should complete.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT total_items FROM jobs WHERE id = 'job_quick_resume_generator';") == 3, "Each file should become one source item across both walks.");
    RequireEngine(CompletedItems(database.Path, "job_quick_resume_generator", FileSinkStageId) == 3, "The downstream stage should complete every file.");
    lock (sunk)
    {
      RequireEngine(sunk.Order(StringComparer.Ordinal).SequenceEqual(files), "The downstream stage should run each file exactly once.");
    }
  }

  /// <summary>
  /// A lane executes item 0 past the lease duration while it holds item 1 claimed ahead. The
  /// heartbeat renews both leases, a lease reclaim finds nothing, and every item runs once.
  /// </summary>
  private static void ClaimedAheadItemKeepsItsLeaseWhileAnotherItemRuns()
  {
    const string jobId = "job_claimed_ahead_lease";
    using var database = CreateEngineDatabase();
    CreateEngineJob(database.Path, jobId, new[] { SourceStageId }, itemCount: 4, sourceItemWorkers: 2);
    using var release = new ManualResetEventSlim();
    var executed = new List<int>();
    var source = new GatedItemExecutor(SourceStageId, item =>
    {
      lock (executed)
      {
        executed.Add(item.ItemIndex);
      }

      return item.ItemIndex != 0 || release.Wait(EngineWaitTimeout);
    }, SourceField.Value);
    var clock = new ManualClock(DateTimeOffset.UtcNow);
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(
            8,
            LeaseDurations: new Dictionary<PipelineExecutionClass, TimeSpan> { [PipelineExecutionClass.StreamingItemWorker] = TimeSpan.FromSeconds(1) },
            LeaseHeartbeatInterval: TimeSpan.FromMilliseconds(100),
            LaneBudget: 1),
        clock.Now,
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { source }));

    var tick = Task.Run(() => scheduler.Tick());
    try
    {
      WaitUntil(
          () => ScalarValue<int>(database.Path, $"SELECT active_items * 10 + queued_items FROM job_subtasks WHERE job_id = '{jobId}';") == 11,
          "One lane should execute item 0 while it holds item 1 claimed ahead.");
      clock.Advance(TimeSpan.FromSeconds(2));
      var later = clock.Now().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
      WaitUntil(
          () => ScalarValue<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE job_id = '{jobId}' AND state IN ('queued', 'active') AND lease_expires_at > '{later}';") == 2,
          "The heartbeat should renew the leases of the executing and the claimed-ahead item.");
      RequireEngine(scheduler.ReclaimExpiredLeases().ReclaimedItemCount == 0, "A lease reclaim should find no expired lease while the lane holds both items.");
    }
    finally
    {
      release.Set();
      tick.GetAwaiter().GetResult();
    }

    lock (executed)
    {
      RequireEngine(executed.Order().SequenceEqual(new[] { 0, 1, 2, 3 }), $"Every item should run exactly once; ran {string.Join(", ", executed)}.");
    }

    RequireEngine(ScalarValue<string>(database.Path, $"SELECT state FROM jobs WHERE id = '{jobId}';") == "completed", "The job should complete.");
  }

  /// <summary>
  /// Job creation rejects invalid fingerprint parameters. A job whose parameters became invalid
  /// after creation fails only its fingerprint subtask; another job runs to completion.
  /// </summary>
  private static void InvalidStageParametersFailOnlyTheirSubtask()
  {
    using var database = CreateEngineDatabase();
    using var invalidParams = JsonDocument.Parse("{\"itemCount\":1,\"fingerprint\":\"bad\"}");
    var rejected = false;
    try
    {
      new PipelineJobCreationService(database.Path, EngineStageRegistry(), jobIdFactory: () => "job_rejected").Create(new PipelineJobCreationRequest(
          PipelineJobType.Import,
          "job_rejected",
          new[] { PipelineReferenceStages.FingerprintStageId },
          JobParams: invalidParams.RootElement.Clone()));
    }
    catch (PipelineJobCreationException ex) when (ex.Rule == "invalid_fingerprint_params")
    {
      rejected = true;
    }

    RequireEngine(rejected, "Job creation should reject invalid fingerprint parameters.");
    CreateEngineJob(database.Path, "job_bad_params", new[] { PipelineReferenceStages.FingerprintStageId }, itemCount: 1);
    CreateEngineJob(database.Path, "job_good_params", new[] { SourceStageId }, itemCount: 1);
    ExecuteEngineSql(database.Path, "UPDATE jobs SET job_params = '{\"itemCount\":1,\"fingerprint\":\"bad\"}' WHERE id = 'job_bad_params';");
    var fingerprint = new GatedItemExecutor(PipelineReferenceStages.FingerprintStageId, _ => true);
    var errors = new List<Exception>();
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(8, LaneBudget: 8),
        loopErrorHandler: error =>
        {
          lock (errors)
          {
            errors.Add(error);
          }
        },
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { fingerprint, new SourceExecutor() }),
        resourceGovernor: new PipelineResourceGovernor(new PipelineResourceGovernorOptions(MemoryPressureThreshold: 1, DiskFreeSpaceThresholdBytes: 0)));

    scheduler.Tick();

    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_good_params';") == "completed", "The other job should run to completion.");
    RequireEngine(SubtaskState(database.Path, "job_bad_params", PipelineReferenceStages.FingerprintStageId) == "failed", "The subtask with invalid parameters should fail.");
    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_bad_params';") == "failed", "The job with invalid parameters should end failed instead of hanging.");
    RequireEngine(fingerprint.GateResults.Count == 0, "No item should run with invalid parameters.");
    lock (errors)
    {
      RequireEngine(errors.Count > 0 && errors.All(error => error is ArgumentException), "The invalid parameters should be reported.");
    }
  }

  /// <summary>A test clock that moves only when the test advances it.</summary>
  private sealed class ManualClock
  {
    private long ticks;

    public ManualClock(DateTimeOffset start)
    {
      ticks = start.UtcTicks;
    }

    public DateTimeOffset Now() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);

    public void Advance(TimeSpan by) => Interlocked.Add(ref ticks, by.Ticks);
  }

  /// <summary>
  /// Recording the end of the walk fails once, because its warning details cannot be written the
  /// first time. The end is tried again and recorded with the warning; the sources are walked once.
  /// </summary>
  private static void GeneratorEndThatFailsOnceIsRecordedOnRetry()
  {
    const string jobId = "job_generator_end_retried";
    using var database = CreateEngineDatabase();
    var sourceFolder = Directory.CreateDirectory(Path.Combine(database.Root, "source")).FullName;
    CreateGeneratorJob(database.Path, jobId, sourceFolder);
    var generator = new WarningGenerator(Path.Combine(sourceFolder, "a.jpg"), failingWrites: 1);
    var errors = new List<Exception>();
    var scheduler = CreateGeneratorScheduler(database.Path, generator, errors);

    scheduler.Tick();

    RequireEngine(generator.Walks == 1, $"The sources should be walked once; walks: {generator.Walks}.");
    RequireEngine(SubtaskState(database.Path, jobId, PipelineReferenceStages.DiscoveryStageId) == "completed", "The retried end should complete the discovery subtask.");
    RequireEngine(ScalarValue<string>(database.Path, $"SELECT state FROM jobs WHERE id = '{jobId}';") == "completed", "The job should complete.");
    RequireEngine(ScalarValue<int>(database.Path, $"SELECT COUNT(*) FROM job_warnings WHERE job_id = '{jobId}' AND warning_type = 'unwritable_details';") == 1, "The retried end should record the walk's warning.");
    RequireEngine(CompletedItems(database.Path, jobId, FileSinkStageId) == 1, "The file should be processed once downstream.");
    lock (errors)
    {
      RequireEngine(errors.Count > 0 && errors.All(error => error is InvalidOperationException), "The failed first attempt should be reported.");
    }
  }

  /// <summary>
  /// Recording the end of the walk always fails, because its warning details cannot be written.
  /// After one retry the end is recorded without the warning and fails the discovery subtask, so
  /// the sources are not walked again and again.
  /// </summary>
  private static void GeneratorEndThatCannotBeRecordedFailsItsSubtask()
  {
    const string jobId = "job_generator_end_failed";
    using var database = CreateEngineDatabase();
    var sourceFolder = Directory.CreateDirectory(Path.Combine(database.Root, "source")).FullName;
    CreateGeneratorJob(database.Path, jobId, sourceFolder);
    var generator = new WarningGenerator(Path.Combine(sourceFolder, "a.jpg"), failingWrites: int.MaxValue);
    var errors = new List<Exception>();
    var scheduler = CreateGeneratorScheduler(database.Path, generator, errors);

    scheduler.Tick();

    RequireEngine(generator.Walks == 1, $"The sources should not be walked again; walks: {generator.Walks}.");
    RequireEngine(SubtaskState(database.Path, jobId, PipelineReferenceStages.DiscoveryStageId) == "failed", "The discovery subtask should fail.");
    RequireEngine(
        ScalarValue<int>(database.Path, $"SELECT COUNT(*) FROM job_events WHERE job_id = '{jobId}' AND event_type = 'error' AND message = 'These details cannot be written.';") == 1,
        "The subtask failure should carry the error that kept the end from being recorded.");
    RequireEngine(ScalarValue<int>(database.Path, $"SELECT COUNT(*) FROM job_warnings WHERE job_id = '{jobId}' AND warning_type = 'unwritable_details';") == 0, "The warning that cannot be written should be left out.");
    RequireEngine(CompletedItems(database.Path, jobId, FileSinkStageId) == 1, "The file the walk emitted should still be processed downstream.");
    RequireEngine(ScalarValue<string>(database.Path, $"SELECT state FROM jobs WHERE id = '{jobId}';") == "failed", "The job should fail with its discovery subtask.");
    lock (errors)
    {
      RequireEngine(errors.Count > 0 && errors.All(error => error is InvalidOperationException), "The failed attempts should be reported.");
    }
  }

  private static PipelineSchedulerService CreateGeneratorScheduler(string databasePath, IItemSourceExecutor generator, List<Exception> errors) =>
      new(
          databasePath,
          new PipelineSchedulerOptions(8, LaneBudget: 8),
          loopErrorHandler: error =>
          {
            lock (errors)
            {
              errors.Add(error);
            }
          },
          executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { generator, new GatedItemExecutor(FileSinkStageId, _ => true) }));

  /// <summary>
  /// Emits one file on every walk and leaves a warning whose details cannot be written the first
  /// <c>failingWrites</c> times.
  /// </summary>
  private sealed class WarningGenerator : IItemSourceExecutor
  {
    private readonly string filePath;
    private readonly UnwritableDetails details;
    private int walks;

    public WarningGenerator(string filePath, int failingWrites)
    {
      this.filePath = filePath;
      details = new UnwritableDetails(failingWrites);
    }

    public StageId StageId => PipelineReferenceStages.DiscoveryStageId;

    public int Walks => Volatile.Read(ref walks);

    public void Generate(ItemSourceContext context, IItemSink sink, CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref walks);
      sink.Emit(command =>
      {
        command.Parameters.Clear();
        command.CommandText = "INSERT INTO engine_source_files (file_path) VALUES ($filePath) ON CONFLICT DO NOTHING RETURNING file_path;";
        command.Parameters.AddWithValue("$filePath", filePath);
        return command.ExecuteScalar() is string inserted
            ? new[] { new EmittedItem(inserted, "file_a", OutputFields: new Dictionary<string, string> { [PipelineReferenceStages.DiscoveredFilePathField.Value] = inserted }) }
            : Array.Empty<EmittedItem>();
      });
      sink.Warn(new StageExecutionWarning("unwritable_details", "A warning whose details cannot be written."), details);
    }
  }

  private sealed class UnwritableDetails
  {
    private int failingWrites;

    public UnwritableDetails(int failingWrites)
    {
      this.failingWrites = failingWrites;
    }

    public string Value => Interlocked.Decrement(ref failingWrites) >= 0
        ? throw new InvalidOperationException("These details cannot be written.")
        : "written";
  }

  private static void RestartRecoveryCompletesEveryItemOnce()
  {
    using var database = CreateEngineDatabase();
    ExecuteEngineSql(database.Path, """
            CREATE TABLE item_completions (item_id TEXT NOT NULL);
            CREATE TRIGGER count_item_completions AFTER UPDATE OF state ON job_subtask_items
            WHEN NEW.state = 'completed' AND OLD.state <> 'completed'
            BEGIN
              INSERT INTO item_completions (item_id) VALUES (NEW.id);
            END;
            """);
    CreateEngineJob(database.Path, "job_restart", new[] { SourceStageId, LeftStageId }, itemCount: 6, sourceItemWorkers: 2);
    using var interrupted = new ManualResetEventSlim();
    var interruptedSource = new GatedItemExecutor(
        SourceStageId,
        (item, cancellationToken) =>
        {
          if (item.ItemIndex == 3)
          {
            interrupted.Set();
            cancellationToken.WaitHandle.WaitOne(EngineWaitTimeout);
            cancellationToken.ThrowIfCancellationRequested();
          }

          return true;
        },
        SourceField.Value);
    var first = CreateRunningEngineScheduler(database.Path, interruptedSource, new GatedItemExecutor(LeftStageId, _ => true));

    first.Start();
    WaitUntil(() => interrupted.IsSet, "The first scheduler should reach the interrupted item.");
    first.StopAsync().GetAwaiter().GetResult();

    RequireEngine(ScalarValue<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_restart' AND state IN ('queued', 'active');") == 0, "Shutdown should return claimed-ahead and interrupted items to ready.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE job_id = 'job_restart' AND state IN ('cancelled', 'skipped', 'failed');") == 0, "Shutdown should not cancel or fail any subtask.");
    RequireEngine(SubtaskState(database.Path, "job_restart", SourceStageId) == "running", "The interrupted subtask should stay running across the shutdown.");
    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_restart';") == "running", "The job should stay running across the shutdown.");

    var second = CreateRunningEngineScheduler(database.Path, new GatedItemExecutor(SourceStageId, _ => true, SourceField.Value), new GatedItemExecutor(LeftStageId, _ => true));
    second.Start();
    try
    {
      WaitUntil(() => ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_restart';") == "completed", "A new scheduler should finish the job after the restart.");
    }
    finally
    {
      second.StopAsync().GetAwaiter().GetResult();
    }

    RequireEngine(ScalarValue<int>(database.Path, "SELECT COUNT(*) FROM item_completions;") == 12, "Each item should complete once in each of the two stages.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT COUNT(DISTINCT item_id) FROM item_completions;") == 12, "No item should complete twice.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT completed_items FROM jobs WHERE id = 'job_restart';") == 6, "Each source item should be counted once.");
  }

  private static PipelineSchedulerService CreateRunningEngineScheduler(string databasePath, params IPipelineStageExecutor[] executors) =>
      new(
          databasePath,
          new PipelineSchedulerOptions(8, TickInterval: TimeSpan.FromMilliseconds(10), LaneBudget: 8),
          executorRegistry: new StageExecutorRegistry(executors));

  /// <summary>
  /// A one-stage job with two lanes but one CPU permit, run by a manual Tick: the lane that holds
  /// the permit executes item 0 behind a gate and has item 1 claimed ahead, the other lane waits
  /// for the permit.
  /// </summary>
  private sealed class ActiveLanes : IDisposable
  {
    private readonly ManualResetEventSlim release = new();
    private readonly List<int> executed = new();
    private Task? tick;

    private ActiveLanes(string databasePath)
    {
      var source = new GatedItemExecutor(SourceStageId, item =>
      {
        lock (executed)
        {
          executed.Add(item.ItemIndex);
        }

        return item.ItemIndex != 0 || release.Wait(EngineWaitTimeout);
      }, SourceField.Value);
      Scheduler = new PipelineSchedulerService(
          databasePath,
          new PipelineSchedulerOptions(8, LaneBudget: 1),
          executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { source }));
    }

    public PipelineSchedulerService Scheduler { get; }

    public IReadOnlyList<int> ExecutedItemIndexes
    {
      get
      {
        lock (executed)
        {
          return executed.ToArray();
        }
      }
    }

    public static ActiveLanes Start(string databasePath, string jobId)
    {
      CreateEngineJob(databasePath, jobId, new[] { SourceStageId }, itemCount: 4, sourceItemWorkers: 2);
      var lanes = new ActiveLanes(databasePath);
      lanes.tick = Task.Run(() => lanes.Scheduler.Tick());
      WaitUntil(
          () => lanes.ExecutedItemIndexes.Contains(0)
              && ScalarValue<int>(databasePath, $"SELECT active_items * 10 + queued_items FROM job_subtasks WHERE job_id = '{jobId}';") == 11,
          "One lane should execute item 0 while it holds item 1 claimed ahead.");
      return lanes;
    }

    /// <summary>Lets item 0 finish and waits for the Tick to end.</summary>
    public void ReleaseExecutingItem()
    {
      release.Set();
      tick?.GetAwaiter().GetResult();
      tick = null;
    }

    public void Dispose()
    {
      release.Set();
      tick?.GetAwaiter().GetResult();
      release.Dispose();
    }
  }

  /// <summary>
  /// A generator that walks a fixed list of files. Its commit inserts each file into
  /// engine_source_files and emits it only when the row is new, so a second walk emits only the
  /// files the first walk did not reach.
  /// </summary>
  private sealed class WalkingGenerator : IItemSourceExecutor
  {
    private readonly IReadOnlyList<string> files;
    private readonly Action afterFirstEmit;
    private int walks;

    public WalkingGenerator(IReadOnlyList<string> files, Action afterFirstEmit)
    {
      this.files = files;
      this.afterFirstEmit = afterFirstEmit;
    }

    public StageId StageId => PipelineReferenceStages.DiscoveryStageId;

    public int Walks => Volatile.Read(ref walks);

    public void Generate(ItemSourceContext context, IItemSink sink, CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref walks);
      for (var index = 0; index < files.Count; index++)
      {
        var path = files[index];
        var discoveredFileId = $"file_{index}";
        sink.Emit(command =>
        {
          command.Parameters.Clear();
          command.CommandText = "INSERT INTO engine_source_files (file_path) VALUES ($filePath) ON CONFLICT DO NOTHING RETURNING file_path;";
          command.Parameters.AddWithValue("$filePath", path);
          return command.ExecuteScalar() is string inserted
              ? new[] { new EmittedItem(inserted, discoveredFileId, OutputFields: new Dictionary<string, string> { [PipelineReferenceStages.DiscoveredFilePathField.Value] = inserted }) }
              : Array.Empty<EmittedItem>();
        });
        if (index == 0)
        {
          afterFirstEmit();
        }
      }
    }
  }

  private static void JobStateAndCountersAreTruthful()
  {
    GeneratorFailureKeepsJobRunningWhileDownstreamWorks();
    FailedItemFeedingTwoStagesCountsOnce();
    ItemBlockedByAbsentValueCountsAsCompleted();
  }

  private static void GeneratorFailureKeepsJobRunningWhileDownstreamWorks()
  {
    using var database = CreateEngineDatabase();
    var sourceFolder = Directory.CreateDirectory(Path.Combine(database.Root, "source")).FullName;
    CreateGeneratorJob(database.Path, "job_generator_failure", sourceFolder);
    using var releaseDownstream = new ManualResetEventSlim();
    var generator = new GatedGenerator(Path.Combine(sourceFolder, "a.jpg"), itemCount: 2, afterEmit: () => throw new InvalidOperationException("The source folder disappeared."));
    var scheduler = CreateEngineScheduler(database.Path, generator, new GatedItemExecutor(FileSinkStageId, _ => releaseDownstream.Wait(EngineWaitTimeout)));

    var tick = Task.Run(() => scheduler.Tick());
    try
    {
      WaitUntil(() => SubtaskState(database.Path, "job_generator_failure", PipelineReferenceStages.DiscoveryStageId) == "failed", "The generator subtask should fail.");
      WaitUntil(() => ScalarValue<int>(database.Path, "SELECT ready_items + queued_items + active_items FROM job_subtasks WHERE job_id = 'job_generator_failure' AND stage_id = 'engine_file_sink';") > 0, "The downstream stage should hold open items.");
      RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_generator_failure';") == "running", "The job should keep running while downstream work remains after the generator failed.");
    }
    finally
    {
      releaseDownstream.Set();
      tick.GetAwaiter().GetResult();
    }

    RequireEngine(CompletedItems(database.Path, "job_generator_failure", FileSinkStageId) == 2, "The downstream stage should finish the emitted items.");
    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_generator_failure';") == "failed", "The job should end failed once every subtask is terminal.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT error_count FROM jobs WHERE id = 'job_generator_failure';") == 1, "The generator failure should count as one error.");
  }

  private static void FailedItemFeedingTwoStagesCountsOnce()
  {
    using var database = CreateEngineDatabase();
    CreateEngineJob(database.Path, "job_failed_fan_out", new[] { SourceStageId, LeftStageId, RightStageId }, itemCount: 2);
    var failingSource = new GatedItemExecutor(SourceStageId, _ => true, SourceField.Value, fail: true);
    var scheduler = CreateEngineScheduler(database.Path, failingSource, new GatedItemExecutor(LeftStageId, _ => true), new GatedItemExecutor(RightStageId, _ => true));

    scheduler.Tick();

    RequireEngine(ScalarValue<int>(database.Path, "SELECT failed_items FROM jobs WHERE id = 'job_failed_fan_out';") == 2, "Each failed source item should count once although it blocks two stages.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT completed_items FROM jobs WHERE id = 'job_failed_fan_out';") == 0, "No item should count as completed.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT error_count FROM jobs WHERE id = 'job_failed_fan_out';") == 2, "Only the failed stage items should count as errors.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_failed_fan_out' AND state = 'blocked' AND blocked_reason = 'Missing source_item';") == 4, "Both downstream stages should block the failed items.");
    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_failed_fan_out';") == "failed", "A job with a failed stage should end failed.");
  }

  /// <summary>
  /// A model stage whose runtime cannot run its model (the runtime throws its session error) leaves its photos waiting,
  /// not failed, and the stage behind them blocked on the missing input. Once the runtime runs, the retry of the engine
  /// reruns them, and both stages finish; a second look makes no second rerun.
  /// </summary>
  private static void ARuntimeFailureLeavesPhotosWaitingUntilTheRuntimeRuns()
  {
    using var database = CreateEngineDatabase();
    CreateEngineJob(database.Path, "job_runtime_wait", new[] { SourceStageId, LeftStageId }, itemCount: 2);
    var runtimeRuns = false;
    var source = new GatedItemExecutor(SourceStageId, _ => runtimeRuns ? true : throw new Minnex.Node.Runtime.ModelSessionException("No session for vision_model.onnx on CPU: the device was lost"), SourceField.Value);
    var scheduler = CreateEngineScheduler(database.Path, source, new GatedItemExecutor(LeftStageId, _ => true));

    scheduler.Tick();

    RequireEngine(ScalarValue<int>(database.Path, "SELECT failed_items FROM jobs WHERE id = 'job_runtime_wait';") == 0, "A runtime that cannot run fails no photo.");
    RequireEngine(ScalarValue<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_runtime_wait' AND state = 'blocked' AND blocked_reason = '{AiResults.ModelRuntimeWaitingReason}';") == 2, "The photos wait for the model runtime.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_runtime_wait' AND state = 'blocked' AND blocked_reason = 'Missing source_item';") == 2, "The stage behind them waits for their input.");
    RequireEngine(PipelineJobStateValues.IsTerminal(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_runtime_wait';")), "The job ends.");

    runtimeRuns = true;
    var reruns = new PipelineRerunService(database.Path, EngineStageRegistry(), () => DateTimeOffset.UtcNow.AddSeconds(1));
    var made = DeviceLossRetry.Run(database.Path, reruns);
    RequireEngine(made.Count == 1 && made[0].JobId == "job_runtime_wait", "The retry reruns the job whose photos waited.");
    var again = made[0].RerunJobId;
    RequireEngine(ScalarValue<string>(database.Path, $"SELECT rerun_scope FROM jobs WHERE id = '{again}';") == "pending", "The rerun takes the waiting and blocked photos.");

    scheduler.Tick();

    RequireEngine(CompletedItems(database.Path, again, SourceStageId) == 2 && CompletedItems(database.Path, again, LeftStageId) == 2, "Both stages finish the photos once the runtime runs.");
    RequireEngine(DeviceLossRetry.Run(database.Path, reruns).Count == 0, "A second look makes no second rerun.");
  }

  private static void ItemBlockedByAbsentValueCountsAsCompleted()
  {
    using var database = CreateEngineDatabase();
    CreateEngineJob(database.Path, "job_absent_value", new[] { SourceStageId, LeftStageId }, itemCount: 1);
    var scheduler = CreateEngineScheduler(database.Path, new GatedItemExecutor(SourceStageId, _ => true), new GatedItemExecutor(LeftStageId, _ => true));

    scheduler.Tick();

    RequireEngine(ScalarValue<string>(database.Path, "SELECT blocked_reason FROM job_subtask_items WHERE job_id = 'job_absent_value' AND state = 'blocked';") == "Missing source_item", "The downstream stage should block the item on the absent value.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT completed_items FROM jobs WHERE id = 'job_absent_value';") == 1, "An item blocked only by an absent value should count as completed.");
    RequireEngine(ScalarValue<int>(database.Path, "SELECT failed_items FROM jobs WHERE id = 'job_absent_value';") == 0, "An item blocked only by an absent value should not count as failed.");
    RequireEngine(ScalarValue<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_absent_value';") == "completed_with_errors", "The blocked stage should leave the job completed with errors.");
  }

  /// <summary>
  /// A fingerprint stage on four lanes whose reads report slow I/O through the lane context. The
  /// four items that start first run at the same time and keep reporting samples until the
  /// governor has capped the stage at one lane twice, so the runner already has one lane when
  /// they return; every item that starts later must run alone.
  /// </summary>
  private static void SlowIoReducesFingerprintLanesAndWarnsOncePerChange()
  {
    const string jobId = "job_slow_io";
    using var database = CreateEngineDatabase();
    using var jobParams = JsonDocument.Parse("{\"itemCount\":40}");
    new PipelineJobCreationService(database.Path, EngineStageRegistry(), jobIdFactory: () => jobId).Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        jobId,
        new[] { PipelineReferenceStages.FingerprintStageId },
        ParallelismConfig: new PipelineParallelismConfig(
            SubtaskSlots: 8,
            StageOverrides: new Dictionary<StageId, PipelineStageParallelismOverride> { [PipelineReferenceStages.FingerprintStageId] = new(4) }),
        JobParams: jobParams.RootElement.Clone()));
    var governor = new OneLaneObservingGovernor(new PipelineResourceGovernor(probe: new NoPressureProbe()));
    var executor = new SlowIoExecutor(governor.CappedAtOneLane);
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(8, TickInterval: TimeSpan.FromMilliseconds(10), LaneBudget: 8),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { executor }),
        resourceGovernor: governor);

    scheduler.Start();
    try
    {
      WaitUntil(() => ScalarValue<string>(database.Path, $"SELECT state FROM jobs WHERE id = '{jobId}';") == "completed", "The slow-I/O job should complete.");
    }
    finally
    {
      scheduler.StopAsync().GetAwaiter().GetResult();
    }

    RequireEngine(executor.FourRanAtOnce, "Four fingerprint items should run at the same time before the slow reads are measured.");
    RequireEngine(executor.PeakAfterThrottle == 1, $"Items that start after the slow-I/O throttle should run one at a time; peak was {executor.PeakAfterThrottle}.");
    RequireEngine(CompletedItems(database.Path, jobId, PipelineReferenceStages.FingerprintStageId) == 40, "Every item should complete.");
    var slowIo = ScalarValue<string>(database.Path, $"SELECT COUNT(*) || ':' || COALESCE(SUM(item_count), 0) FROM job_warnings WHERE job_id = '{jobId}' AND warning_type = 'slow_io_detected';");
    var throttle = ScalarValue<string>(database.Path, $"SELECT COUNT(*) || ':' || COALESCE(SUM(item_count), 0) FROM job_warnings WHERE job_id = '{jobId}' AND warning_type = 'worker_throttle';");
    RequireEngine(slowIo == throttle && slowIo is "1:1" or "1:2" or "1:3", $"Each lane reduction from four to one should write the slow_io_detected and worker_throttle warnings once, not on every pass; got {slowIo} and {throttle}.");
  }

  /// <summary>
  /// One lane of a per-item stage whose items take a fixed time. With a fast writer a claim is one
  /// item. While another writer holds the database for most of each cycle, as extraction and resolve
  /// do during an import, the lane claims several items per cycle. The lane counts the items of each
  /// claim it runs, so the check does not depend on how long the run takes.
  /// </summary>
  private static void PerItemLanesClaimMoreOnlyWhileTheWriterIsSlow()
  {
    var fast = RunPacedJob("job_claims_fast", itemCount: 12, itemTime: TimeSpan.FromMilliseconds(200), writerHold: null);
    // A slow cycle on a loaded machine may let a lane claim two items at once; most claims stay single and
    // none grows past two, while a slow writer below makes the lane claim up to its batch size.
    RequireEngine(
        fast.ClaimSizes.Max() <= 2 && fast.ClaimSizes.Count(size => size == 1) >= fast.ClaimSizes.Count * 3 / 4,
        $"With a fast writer no claim should exceed two items and at least 75 % should be one; got claims of {string.Join(",", fast.ClaimSizes)}.");

    const int slowItems = 60;
    var hold = TimeSpan.FromMilliseconds(200);
    var slow = RunPacedJob("job_claims_slow", slowItems, itemTime: TimeSpan.FromMilliseconds(20), writerHold: hold);
    RequireEngine(slow.ClaimSizes.Max() <= PacedItemExecutor.MaxBatch, $"No claim may exceed the profile's batch size; got claims of {string.Join(",", slow.ClaimSizes)}.");
    Console.WriteLine($"Per-item claims: fast writer {string.Join(",", fast.ClaimSizes)}; slow writer {slowItems} items in {slow.Elapsed.TotalSeconds:0.00} s, claims {string.Join(",", slow.ClaimSizes)}.");

    // One item per claim needs one writer cycle per item: at most half as many claims means at least
    // two items per cycle on average.
    RequireEngine(
        slow.ClaimSizes.Count <= slowItems / 2,
        $"With a slow writer the lane should claim at least two items per cycle on average; got {slow.ClaimSizes.Count} claims of {string.Join(",", slow.ClaimSizes)}.");
  }

  private static (IReadOnlyList<int> ClaimSizes, TimeSpan Elapsed) RunPacedJob(string jobId, int itemCount, TimeSpan itemTime, TimeSpan? writerHold)
  {
    using var database = CreateEngineDatabase();
    CreateEngineJob(database.Path, jobId, new[] { SourceStageId }, itemCount, sourceItemWorkers: 1);
    var executor = new PacedItemExecutor(itemTime);
    var scheduler = CreateEngineScheduler(database.Path, executor);
    using var stopHolding = new CancellationTokenSource();
    Thread? holder = null;
    if (writerHold is { } hold)
    {
      // Another writer of the process that takes every write turn it can get and keeps it.
      holder = new Thread(() =>
      {
        while (!stopHolding.IsCancellationRequested)
        {
          using (PipelineSqlite.TakeWriteTurn(database.Path))
          {
            Thread.Sleep(hold);
          }
        }
      })
      {
        IsBackground = true,
      };
      holder.Start();
    }

    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
    try
    {
      scheduler.Tick();
    }
    finally
    {
      stopwatch.Stop();
      stopHolding.Cancel();
      holder?.Join();
    }

    RequireEngine(CompletedItems(database.Path, jobId, SourceStageId) == itemCount, "Every item should complete.");
    return (executor.ClaimSizes, stopwatch.Elapsed);
  }

  private static PipelineSchedulerService CreateEngineScheduler(string databasePath, params IPipelineStageExecutor[] executors) =>
      new(
          databasePath,
          new PipelineSchedulerOptions(8, LaneBudget: 8),
          executorRegistry: new StageExecutorRegistry(executors));

  private static InMemoryStageRegistry EngineStageRegistry() => new(new[]
  {
    EngineStage(SourceStageId, Array.Empty<FieldName>(), new[] { SourceField }),
    EngineStage(LeftStageId, new[] { SourceField }, new[] { new FieldName("left_item") }),
    EngineStage(RightStageId, new[] { SourceField }, new[] { new FieldName("right_item") }),
    EngineStage(PipelineReferenceStages.FingerprintStageId, Array.Empty<FieldName>(), new[] { new FieldName("fingerprint_item") }),
    PipelineReferenceStages.CreateDiscoveryContract(),
    EngineStage(FileSinkStageId, new[] { PipelineReferenceStages.DiscoveredFilePathField }, new[] { new FieldName("file_sink_item") }),
  });

  private static StageContract EngineStage(StageId stageId, IReadOnlyList<FieldName> requires, IReadOnlyList<FieldName> produces) => new(
      stageId,
      requires,
      produces,
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.StreamingItemWorker,
      null,
      stageId.Value.Replace('_', ' '),
      $"Engine test stage {stageId.Value}.",
      StageCategory.Core,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true);

  /// <summary>A whole-library step of the engine tests.</summary>
  private static StageContract EngineSweep(StageId stageId, FieldName requires, FieldName produces) => new(
      stageId,
      new[] { requires },
      new[] { produces },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.ConvergenceSweep,
      ScopePolicy.LibraryWide,
      stageId.Value.Replace('_', ' '),
      $"Engine test whole-library stage {stageId.Value}.",
      StageCategory.Core,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true);

  private static string[] Rows(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var rows = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(reader.GetString(0));
    }

    return rows.ToArray();
  }

  /// <param name="followUp">The job is one the engine made for its own request, as the derivation dispatcher makes them.</param>
  private static void CreateEngineJob(string databasePath, string jobId, IReadOnlyList<StageId> stages, int itemCount, int? sourceItemWorkers = null, int? leftItemWorkers = null, bool followUp = false)
  {
    var overrides = new Dictionary<StageId, PipelineStageParallelismOverride>();
    if (sourceItemWorkers is { } itemWorkers)
    {
      overrides[SourceStageId] = new PipelineStageParallelismOverride(itemWorkers);
    }

    if (leftItemWorkers is { } leftWorkers)
    {
      overrides[LeftStageId] = new PipelineStageParallelismOverride(leftWorkers);
    }

    using var jobParams = JsonDocument.Parse(followUp
        ? $"{{\"itemCount\":{itemCount},\"derivations\":{{\"derivations\":[\"people_stories\"],\"engine\":true,\"wholeLibrary\":false}}}}"
        : $"{{\"itemCount\":{itemCount}}}");
    new PipelineJobCreationService(databasePath, EngineStageRegistry(), jobIdFactory: () => jobId).Create(new PipelineJobCreationRequest(
        followUp ? PipelineJobType.Enrichment : PipelineJobType.Import,
        jobId,
        stages,
        ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 8, StageOverrides: overrides),
        JobParams: jobParams.RootElement.Clone()));
  }

  private static void CreateGeneratorJob(string databasePath, string jobId, string sourceFolder)
  {
    using var jobParams = JsonDocument.Parse(JsonSerializer.Serialize(new { sourceFolders = new[] { sourceFolder } }));
    new PipelineJobCreationService(databasePath, EngineStageRegistry(), jobIdFactory: () => jobId).Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        jobId,
        new[] { PipelineReferenceStages.DiscoveryStageId, FileSinkStageId },
        ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 8),
        JobParams: jobParams.RootElement.Clone()));
  }

  private static int CompletedItems(string databasePath, string jobId, StageId stageId) =>
      ScalarValue<int>(databasePath, $"SELECT COUNT(*) FROM job_subtask_items WHERE job_id = '{jobId}' AND subtask_id = (SELECT id FROM job_subtasks WHERE job_id = '{jobId}' AND stage_id = '{stageId.Value}') AND state = 'completed';");

  private static string SubtaskState(string databasePath, string jobId, StageId stageId) =>
      ScalarValue<string>(databasePath, $"SELECT state FROM job_subtasks WHERE job_id = '{jobId}' AND stage_id = '{stageId.Value}';");

  /// <summary>Bounded wait for engine progress; the condition is the assertion.</summary>
  private static void WaitUntil(Func<bool> condition, string message)
  {
    var deadline = DateTimeOffset.UtcNow.Add(EngineWaitTimeout);
    while (!condition())
    {
      if (DateTimeOffset.UtcNow >= deadline)
      {
        throw new InvalidOperationException(message);
      }

      Thread.Sleep(10);
    }
  }

  private static T ScalarValue<T>(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var value = command.ExecuteScalar();
    if (value is null || value is DBNull)
    {
      throw new InvalidOperationException($"Expected scalar value for query: {sql}");
    }

    return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static void RequireEngine(bool condition, string message) => Require(condition, message);

  private static TestDatabase CreateEngineDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "engine-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "minnex-engine.sqlite");
    var connectionString = new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWriteCreate,
      Pooling = false,
    }.ToString();
    using var connection = new SqliteConnection(connectionString);
    connection.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                migration_id TEXT PRIMARY KEY,
                applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
                description TEXT NOT NULL
            );
            """;
    command.ExecuteNonQuery();
    TestLibrarySchema.Apply(command);
    command.CommandText = "CREATE TABLE engine_source_files (file_path TEXT PRIMARY KEY);";
    command.ExecuteNonQuery();
    transaction.Commit();
    return new TestDatabase(root, databasePath);
  }

  private static void ExecuteEngineSql(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// A per-item stage whose gate runs inside ExecuteItem. It completes with its output field, or
  /// with no fields when none is given, or fails.
  /// </summary>
  private sealed class GatedItemExecutor : ItemStageExecutor
  {
    private readonly Func<PipelineWorkItem, CancellationToken, bool> gate;
    private readonly string? outputField;
    private readonly bool fail;
    private readonly List<bool> gateResults = new();

    public GatedItemExecutor(StageId stageId, Func<PipelineWorkItem, bool> gate, string? outputField = null, bool fail = false)
        : this(stageId, (item, _) => gate(item), outputField, fail)
    {
    }

    public GatedItemExecutor(StageId stageId, Func<PipelineWorkItem, CancellationToken, bool> gate, string? outputField = null, bool fail = false)
    {
      StageId = stageId;
      this.gate = gate;
      this.outputField = outputField;
      this.fail = fail;
    }

    public override StageId StageId { get; }

    public IReadOnlyList<bool> GateResults
    {
      get
      {
        lock (gateResults)
        {
          return gateResults.ToArray();
        }
      }
    }

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
    {
      var passed = gate(item, cancellationToken);
      lock (gateResults)
      {
        gateResults.Add(passed);
      }

      if (fail)
      {
        return new ItemOutcome(new StageExecutionResult(Success: false, ErrorMessage: "Engine test stage failed.", ErrorStack: "GatedItemExecutor"));
      }

      var fields = outputField is null
          ? new Dictionary<string, string>()
          : new Dictionary<string, string> { [outputField] = item.ItemId };
      return new ItemOutcome(new StageExecutionResult(Success: true, OutputFields: fields));
    }
  }

  /// <summary>
  /// A per-item stage whose writes each hold the engine writer for a fixed time. It reports when an
  /// item starts and when its write committed, by item index.
  /// </summary>
  private sealed class TimedItemExecutor(StageId stageId, TimeSpan write, string? outputField, Action<int>? onStarted = null, Action<int>? onCommitted = null) : ItemStageExecutor
  {
    public override StageId StageId { get; } = stageId;

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
    {
      onStarted?.Invoke(item.ItemIndex);
      var fields = outputField is null
          ? new Dictionary<string, string>()
          : new Dictionary<string, string> { [outputField] = item.ItemId };
      return new ItemOutcome(
          new StageExecutionResult(Success: true, OutputFields: fields),
          Write: write > TimeSpan.Zero ? _ => Thread.Sleep(write) : null,
          AfterCommit: onCommitted is null ? null : () => onCommitted(item.ItemIndex));
    }
  }

  /// <summary>A per-item stage that counts how often it was prepared and the items that ran before.</summary>
  private sealed class PreparingItemExecutor(StageId stageId) : ItemStageExecutor, IPreparedStageExecutor
  {
    private int prepared;
    private int items;

    public override StageId StageId { get; } = stageId;

    public int Prepared => Volatile.Read(ref prepared);

    public int ItemsBeforePrepared { get; private set; } = -1;

    public void Prepare()
    {
      ItemsBeforePrepared = Volatile.Read(ref items);
      Interlocked.Increment(ref prepared);
    }

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
    {
      Interlocked.Increment(ref items);
      return new ItemOutcome(new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string>()));
    }
  }

  /// <summary>
  /// A per-item stage whose items each take a fixed time, with room for eight items per claim. It
  /// opens its lanes through the item lane and counts the items of every claim a lane runs.
  /// </summary>
  private sealed class PacedItemExecutor : ItemStageExecutor, IBatchStageExecutor
  {
    public const int MaxBatch = 8;

    private readonly TimeSpan itemTime;
    private readonly System.Collections.Concurrent.ConcurrentQueue<int> claimSizes = new();

    /// <summary>The number of items of each claim, in the order the lanes ran them.</summary>
    public IReadOnlyList<int> ClaimSizes => claimSizes.ToArray();

    IStageLane IBatchStageExecutor.OpenLane(StageLaneContext context) => new ClaimCountingLane(OpenLane(context), claimSizes);

    public PacedItemExecutor(TimeSpan itemTime)
    {
      this.itemTime = itemTime;
    }

    public override StageId StageId => SourceStageId;

    public override StageLaneProfile LaneProfile { get; } = new(MaxBatch, int.MaxValue);

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
    {
      Thread.Sleep(itemTime);
      return new ItemOutcome(new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string> { [SourceField.Value] = item.ItemId }));
    }
  }

  /// <summary>Runs each claim on the item lane and records how many items it holds.</summary>
  private sealed class ClaimCountingLane : IStageLane
  {
    private readonly IStageLane lane;
    private readonly System.Collections.Concurrent.ConcurrentQueue<int> claimSizes;

    public ClaimCountingLane(IStageLane lane, System.Collections.Concurrent.ConcurrentQueue<int> claimSizes)
    {
      this.lane = lane;
      this.claimSizes = claimSizes;
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      claimSizes.Enqueue(items.Count);
      return lane.ExecuteBatch(items, cancellationToken);
    }

    public void Dispose() => lane.Dispose();
  }

  /// <summary>
  /// A fingerprint stage whose reads take one second per mebibyte. The first four items wait for
  /// each other and then report samples until the throttle event is set.
  /// </summary>
  private sealed class SlowIoExecutor : ItemStageExecutor
  {
    private readonly ManualResetEventSlim throttled;
    private readonly CountdownEvent firstFour = new(4);
    private int runningAfterThrottle;
    private int peakAfterThrottle;
    private volatile bool fourRanAtOnce;

    public SlowIoExecutor(ManualResetEventSlim throttled)
    {
      this.throttled = throttled;
    }

    public override StageId StageId => PipelineReferenceStages.FingerprintStageId;

    public bool FourRanAtOnce => fourRanAtOnce;

    public int PeakAfterThrottle => Volatile.Read(ref peakAfterThrottle);

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
    {
      if (throttled.IsSet)
      {
        var running = Interlocked.Increment(ref runningAfterThrottle);
        InterlockedMax(ref peakAfterThrottle, running);
        context.ReportIoSample(1024 * 1024, TimeSpan.FromSeconds(1));
        Thread.Sleep(2);
        Interlocked.Decrement(ref runningAfterThrottle);
      }
      else
      {
        firstFour.Signal();
        fourRanAtOnce = firstFour.Wait(EngineWaitTimeout);
        var deadline = DateTime.UtcNow.Add(EngineWaitTimeout);
        do
        {
          context.ReportIoSample(1024 * 1024, TimeSpan.FromSeconds(1));
        }
        while (!throttled.Wait(5) && DateTime.UtcNow < deadline);
      }

      return new ItemOutcome(new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string> { ["fingerprint_item"] = item.ItemId }));
    }

    private static void InterlockedMax(ref int target, int value)
    {
      var current = Volatile.Read(ref target);
      while (value > current)
      {
        var seen = Interlocked.CompareExchange(ref target, value, current);
        if (seen == current)
        {
          return;
        }

        current = seen;
      }
    }
  }

  /// <summary>
  /// The real governor, observed. Once it has capped the fingerprint stage at one lane in two
  /// passes, the first cap is already applied to the runner.
  /// </summary>
  private sealed class OneLaneObservingGovernor : IPipelineResourceGovernor
  {
    private readonly IPipelineResourceGovernor inner;
    private int oneLaneVerdicts;

    public OneLaneObservingGovernor(IPipelineResourceGovernor inner)
    {
      this.inner = inner;
    }

    public ManualResetEventSlim CappedAtOneLane { get; } = new();

    public PipelineResourceDecision EvaluateSubtask(PipelineResourceContext context) => inner.EvaluateSubtask(context);

    public PipelineResourceDecision EvaluateItem(PipelineResourceContext context, int configuredItemWorkerCap)
    {
      var decision = inner.EvaluateItem(context, configuredItemWorkerCap);
      if (context.StageId == PipelineReferenceStages.FingerprintStageId && decision.ItemWorkerCap == 1 && Interlocked.Increment(ref oneLaneVerdicts) >= 2)
      {
        CappedAtOneLane.Set();
      }

      return decision;
    }

    public IDisposable AcquireExternalToolSlot(CancellationToken cancellationToken) => inner.AcquireExternalToolSlot(cancellationToken);

    public void RecordIoSample(PipelineResourceContext context, long bytesRead, TimeSpan elapsed) => inner.RecordIoSample(context, bytesRead, elapsed);

    public void RecordProviderRateLimit(StageId stageId, StageId providerId, TimeSpan? retryAfter, DateTimeOffset now) => inner.RecordProviderRateLimit(stageId, providerId, retryAfter, now);

    public IReadOnlyList<StageId> BackedOffProviderIds(DateTimeOffset now) => inner.BackedOffProviderIds(now);
  }

  /// <summary>No memory or disk pressure, so only the I/O throttle limits lanes.</summary>
  private sealed class NoPressureProbe : IPipelineResourceProbe
  {
    public PipelineResourceSnapshot Capture(string diskMonitorPath) => new(null, null, null);
  }

  /// <summary>A plain per-item stage after discovery that records the files it ran.</summary>
  private sealed class FileSinkExecutor : IStageExecutor
  {
    private readonly List<string> executedPaths = new();

    public StageId StageId => FileSinkStageId;

    public IReadOnlyList<string> ExecutedPaths
    {
      get
      {
        lock (executedPaths)
        {
          return executedPaths.ToArray();
        }
      }
    }

    public StageExecutionResult Execute(StageExecutionContext context)
    {
      lock (executedPaths)
      {
        executedPaths.Add(context.FilePath ?? string.Empty);
      }

      return new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string> { ["file_sink_item"] = context.ItemId });
    }
  }

  /// <summary>A stage that completes every item with its output field.</summary>
  private sealed class SourceExecutor : IStageExecutor
  {
    public StageId StageId => SourceStageId;

    public StageExecutionResult Execute(StageExecutionContext context) => new(
        Success: true,
        OutputFields: new Dictionary<string, string> { [SourceField.Value] = context.ItemId });
  }

  /// <summary>A generator that emits items one per emit, then runs <c>afterEmit</c> before it returns.</summary>
  private sealed class GatedGenerator : IItemSourceExecutor
  {
    private readonly string filePath;
    private readonly int itemCount;
    private readonly Action afterEmit;
    private volatile bool returned;

    public GatedGenerator(string filePath, int itemCount, Action afterEmit)
    {
      this.filePath = filePath;
      this.itemCount = itemCount;
      this.afterEmit = afterEmit;
    }

    public StageId StageId => PipelineReferenceStages.DiscoveryStageId;

    public bool Returned => returned;

    public void Generate(ItemSourceContext context, IItemSink sink, CancellationToken cancellationToken)
    {
      try
      {
        for (var index = 0; index < itemCount; index++)
        {
          var path = index == 0 ? filePath : $"{filePath}.{index}";
          sink.Emit(_ => new[]
          {
            new EmittedItem(path, null, OutputFields: new Dictionary<string, string> { [PipelineReferenceStages.DiscoveredFilePathField.Value] = path }),
          });
        }

        afterEmit();
      }
      finally
      {
        returned = true;
      }
    }
  }

  private sealed record TestDatabase(string Root, string Path) : IDisposable
  {
    public void Dispose()
    {
      SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(Root);
    }
  }
}
