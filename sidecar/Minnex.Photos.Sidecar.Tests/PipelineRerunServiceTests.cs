using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

internal static class PipelineRerunServiceTests
{
  public static void Run()
  {
    RerunFailedScopeSeedsOnlyFailedSourceItemsAndKeepsOriginalImmutable();
    RerunFailedScopeWithStageSeedsOnlyThatStagesFailedItemsAndClearsOnlyItsProblem();
    RerunPendingScopeWithStageSeedsOnlyThatStagesPendingItems();
    RerunWithStageRejectsUnknownStageAllScopeAndEmptyStageSelection();
    RerunFailedScopeOfGeneratorJobPromotesFailedSourceItemsAtCreation();
    RerunFailedScopeOfJobFromBeforeTheItemQueueSeedsTheFailedFile();
    RerunAllScopeSeedsFullOriginalItemSet();
    RerunPendingScopeSeedsBlockedUnprocessedItems();
    RerunOfRerunReferencesImmediateSourceJob();
    RerunServiceRecomputesDagFromSourceCreationInputsAndCurrentRegistry();
    RerunPreservesPeerPriorityOverridesFromSource();
    RerunPreservesParallelismConfigFromSource();
    RerunLeavesOutReadingLocationHistoriesWithItsSettings();
    RerunRejectsNonTerminalSourceJob();
    RerunRejectsFingerprintWhenItsExecutorIsMissing();
    RerunAcceptsAvailableFingerprintStageWithoutMetadataToolProbe();
  }

  private static void RerunFailedScopeSeedsOnlyFailedSourceItemsAndKeepsOriginalImmutable()
  {
    using var database = CreateDatabase();
    var creation = CreateCreationService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_source", "job_rerun_failed"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Failure source",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        JobParams: ParseParams("{\"itemCount\":10}")));
    Execute(database.Path, """
            UPDATE job_subtask_items
            SET state = CASE WHEN item_index IN (0, 3, 6) THEN 'failed' ELSE 'completed' END,
                error_message = CASE WHEN item_index IN (0, 3, 6) THEN 'Test source failure' ELSE NULL END
            WHERE job_id = 'job_source';
            UPDATE job_subtasks
            SET state = 'completed_with_errors', completed_items = 7, failed_items = 3
            WHERE job_id = 'job_source';
            UPDATE jobs
            SET state = 'completed_with_errors', completed_items = 7, failed_items = 3, error_count = 3
            WHERE id = 'job_source';
            """);
    var failedSourceIdentities = ItemIdentities(database.Path, "job_source", state: "failed");
    Require(failedSourceIdentities.Count > 0, "Source fixture should produce failed items for rerun coverage.");
    var sourceSnapshot = JobSnapshot(database.Path, "job_source");

    var rerun = new PipelineRerunService(
        database.Path,
        PipelineReferenceStages.CreateRegistry(),
        () => DateTimeOffset.Parse("2026-01-01T00:01:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        jobIdFactory: Ids("job_rerun_failed"));
    rerun.CreateRerun(new PipelineRerunCreationRequest("job_source", RerunScope.Failed));

    Require(Scalar<string>(database.Path, "SELECT source_job_id FROM jobs WHERE id = 'job_rerun_failed';") == "job_source", "First-level rerun should persist source_job_id.");
    Require(Scalar<string>(database.Path, "SELECT rerun_scope FROM jobs WHERE id = 'job_rerun_failed';") == "failed", "First-level rerun should persist rerun_scope.");
    Require(ItemIdentities(database.Path, "job_rerun_failed").SetEquals(failedSourceIdentities), "Failed-scope rerun should seed only identities that failed in the source job.");
    Require(JobSnapshot(database.Path, "job_source") == sourceSnapshot, "Creating a rerun must not mutate the original job, item states, or event history.");

    RunScheduler(database.Path);
    var terminalCount = Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_rerun_failed' AND state IN ('completed', 'failed', 'blocked');");
    Require(terminalCount == failedSourceIdentities.Count, "Rerun jobs should execute through the shared scheduler item path.");
  }

  private static void RerunFailedScopeWithStageSeedsOnlyThatStagesFailedItemsAndClearsOnlyItsProblem()
  {
    using var database = CreateDatabase();
    var embedStage = new StageId("embed_image");
    var sensitivityStage = new StageId("detect_sensitivity");
    var registry = TwoStepStageRegistry(embedStage, sensitivityStage);
    var creation = CreateCreationService(database.Path, registry, jobIdFactory: Ids("job_stage_source"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Multi-step import",
        new[] { PipelineReferenceStages.LibraryIntakeStageId, embedStage, sensitivityStage },
        SeedItems: new[]
        {
          new PipelineSeedItem(MinnexItemId: "item_0"),
          new PipelineSeedItem(MinnexItemId: "item_1"),
          new PipelineSeedItem(MinnexItemId: "item_2"),
        }));
    Execute(database.Path, """
            UPDATE job_subtask_items SET state = 'completed' WHERE subtask_id = 'subtask_job_stage_source_library_intake';
            INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, error_message, created_at, completed_at)
            VALUES
              ('subtask_job_stage_source_embed_image:0', 'subtask_job_stage_source_embed_image', 'job_stage_source', 'item_0', 0, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('subtask_job_stage_source_embed_image:1', 'subtask_job_stage_source_embed_image', 'job_stage_source', 'item_1', 1, 'failed', 'Search model failed', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('subtask_job_stage_source_embed_image:2', 'subtask_job_stage_source_embed_image', 'job_stage_source', 'item_2', 2, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('subtask_job_stage_source_detect_sensitivity:0', 'subtask_job_stage_source_detect_sensitivity', 'job_stage_source', 'item_0', 0, 'failed', 'Sensitivity check failed', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('subtask_job_stage_source_detect_sensitivity:1', 'subtask_job_stage_source_detect_sensitivity', 'job_stage_source', 'item_1', 1, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('subtask_job_stage_source_detect_sensitivity:2', 'subtask_job_stage_source_detect_sensitivity', 'job_stage_source', 'item_2', 2, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z');
            UPDATE job_subtasks SET state = 'completed', total_items = 3, completed_items = 3 WHERE id = 'subtask_job_stage_source_library_intake';
            UPDATE job_subtasks SET state = 'completed_with_errors', total_items = 3, completed_items = 2, failed_items = 1 WHERE id = 'subtask_job_stage_source_embed_image';
            UPDATE job_subtasks SET state = 'completed_with_errors', total_items = 3, completed_items = 2, failed_items = 1 WHERE id = 'subtask_job_stage_source_detect_sensitivity';
            UPDATE jobs SET state = 'completed_with_errors', total_items = 3, completed_items = 1, failed_items = 2, error_count = 2 WHERE id = 'job_stage_source';
            """);

    var beforeSteps = ImportProblems.Read(database.Path, "job_stage_source")!["stepsFailed"]!.AsArray()
        .Select(step => (Stage: step!["stage"]!.GetValue<string>(), Items: step["items"]!.GetValue<long>())).ToArray();
    Require(beforeSteps.SequenceEqual(new[] { ("detect_sensitivity", 1L), ("embed_image", 1L) }), $"Expected both failed steps before retry; got {string.Join(", ", beforeSteps)}.");

    var created = CreateRerunService(database.Path, registry, Ids("job_stage_rerun"))
        .CreateRerun(new PipelineRerunCreationRequest("job_stage_source", RerunScope.Failed, Stage: sensitivityStage));

    Require(created.Name.Contains("rerun failed detect_sensitivity", StringComparison.Ordinal), $"Stage-scoped rerun should name the stage; got '{created.Name}'.");
    Require(ItemIdentities(database.Path, "job_stage_rerun").SetEquals(new[] { new ItemIdentity(string.Empty, "item_0") }), "Stage-scoped failed rerun must seed only items that failed in detect_sensitivity.");
    Require(Scalar<int>(database.Path, "SELECT item_index FROM job_subtask_items WHERE job_id = 'job_stage_rerun';") == 0, "Stage-scoped rerun must preserve source item_index.");

    Execute(database.Path, """
            INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at, completed_at)
            VALUES ('subtask_job_stage_rerun_detect_sensitivity:0', 'subtask_job_stage_rerun_detect_sensitivity', 'job_stage_rerun', 'item_0', 0, 'completed', '2026-01-01T00:01:00.000Z', '2026-01-01T00:01:01.000Z');
            """);

    var afterSteps = ImportProblems.Read(database.Path, "job_stage_source")!["stepsFailed"]!.AsArray()
        .Select(step => (Stage: step!["stage"]!.GetValue<string>(), Items: step["items"]!.GetValue<long>())).ToArray();
    Require(afterSteps.SequenceEqual(new[] { ("embed_image", 1L) }), $"Completing the stage-scoped rerun must clear only detect_sensitivity; got {string.Join(", ", afterSteps)}.");
  }

  private static void RerunPendingScopeWithStageSeedsOnlyThatStagesPendingItems()
  {
    using var database = CreateDatabase();
    var embedStage = new StageId("embed_image");
    var sensitivityStage = new StageId("detect_sensitivity");
    var registry = TwoStepStageRegistry(embedStage, sensitivityStage);
    var creation = CreateCreationService(database.Path, registry, jobIdFactory: Ids("job_stage_wait_source"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Waiting multi-step import",
        new[] { PipelineReferenceStages.LibraryIntakeStageId, embedStage, sensitivityStage },
        SeedItems: new[]
        {
          new PipelineSeedItem(MinnexItemId: "item_wait_sens"),
          new PipelineSeedItem(MinnexItemId: "item_wait_embed"),
          new PipelineSeedItem(MinnexItemId: "item_fail_sens"),
        }));
    Execute(database.Path, $"""
            UPDATE job_subtask_items SET state = 'completed' WHERE subtask_id = 'subtask_job_stage_wait_source_library_intake';
            INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, blocked_reason, error_message, created_at, completed_at)
            VALUES
              ('subtask_job_stage_wait_source_embed_image:0', 'subtask_job_stage_wait_source_embed_image', 'job_stage_wait_source', 'item_wait_sens', 0, 'completed', NULL, NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('subtask_job_stage_wait_source_embed_image:1', 'subtask_job_stage_wait_source_embed_image', 'job_stage_wait_source', 'item_wait_embed', 1, 'blocked', '{AiResults.ModelRuntimeWaitingReason}', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('subtask_job_stage_wait_source_embed_image:2', 'subtask_job_stage_wait_source_embed_image', 'job_stage_wait_source', 'item_fail_sens', 2, 'completed', NULL, NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('subtask_job_stage_wait_source_detect_sensitivity:0', 'subtask_job_stage_wait_source_detect_sensitivity', 'job_stage_wait_source', 'item_wait_sens', 0, 'blocked', '{AiResults.ModelRuntimeWaitingReason}', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('subtask_job_stage_wait_source_detect_sensitivity:1', 'subtask_job_stage_wait_source_detect_sensitivity', 'job_stage_wait_source', 'item_wait_embed', 1, 'completed', NULL, NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('subtask_job_stage_wait_source_detect_sensitivity:2', 'subtask_job_stage_wait_source_detect_sensitivity', 'job_stage_wait_source', 'item_fail_sens', 2, 'failed', NULL, 'Failed', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z');
            UPDATE jobs SET state = 'completed_with_errors' WHERE id = 'job_stage_wait_source';
            """);

    CreateRerunService(database.Path, registry, Ids("job_stage_wait_rerun"))
        .CreateRerun(new PipelineRerunCreationRequest("job_stage_wait_source", RerunScope.Pending, Stage: sensitivityStage));

    Require(ItemIdentities(database.Path, "job_stage_wait_rerun").SetEquals(new[] { new ItemIdentity(string.Empty, "item_wait_sens") }), "Stage-scoped pending rerun must seed only pending/blocked items of that stage.");
  }

  private static void RerunWithStageRejectsUnknownStageAllScopeAndEmptyStageSelection()
  {
    using var database = CreateDatabase();
    var embedStage = new StageId("embed_image");
    var sensitivityStage = new StageId("detect_sensitivity");
    var registry = TwoStepStageRegistry(embedStage, sensitivityStage);
    var creation = CreateCreationService(database.Path, registry, jobIdFactory: Ids("job_stage_neg_source"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Negative stage rerun source",
        new[] { PipelineReferenceStages.LibraryIntakeStageId, embedStage, sensitivityStage },
        SeedItems: new[] { new PipelineSeedItem(MinnexItemId: "item_0") }));
    Execute(database.Path, """
            UPDATE job_subtask_items SET state = 'completed' WHERE job_id = 'job_stage_neg_source';
            INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, error_message, created_at, completed_at)
            VALUES
              ('subtask_job_stage_neg_source_embed_image:0', 'subtask_job_stage_neg_source_embed_image', 'job_stage_neg_source', 'item_0', 0, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('subtask_job_stage_neg_source_detect_sensitivity:0', 'subtask_job_stage_neg_source_detect_sensitivity', 'job_stage_neg_source', 'item_0', 0, 'failed', 'Model error', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z');
            UPDATE jobs SET state = 'completed_with_errors' WHERE id = 'job_stage_neg_source';
            """);

    var reruns = CreateRerunService(database.Path, registry, Ids("job_neg_1", "job_neg_2", "job_neg_3"));

    var unknown = RequireThrows<PipelineJobCreationException>(
        () => reruns.CreateRerun(new PipelineRerunCreationRequest("job_stage_neg_source", RerunScope.Failed, Stage: new StageId("unknown_stage"))),
        "Unknown rerun stage must be rejected.");
    Require(unknown.Code == PipelineErrorCode.ValidationError && unknown.Rule == "invalid_rerun_stage", $"Expected ValidationError/invalid_rerun_stage; got {unknown.Code}/{unknown.Rule}.");

    var allScope = RequireThrows<PipelineJobCreationException>(
        () => reruns.CreateRerun(new PipelineRerunCreationRequest("job_stage_neg_source", RerunScope.All, Stage: sensitivityStage)),
        "Rerun stage with scope=all must be rejected.");
    Require(allScope.Code == PipelineErrorCode.ValidationError && allScope.Rule == "invalid_rerun_stage", $"Expected ValidationError/invalid_rerun_stage for scope=all; got {allScope.Code}/{allScope.Rule}.");

    var emptyStage = RequireThrows<PipelineJobCreationException>(
        () => reruns.CreateRerun(new PipelineRerunCreationRequest("job_stage_neg_source", RerunScope.Failed, Stage: embedStage)),
        "Stage with zero failed items must be rejected with conflict instead of creating an empty rerun.");
    Require(emptyStage.Code == PipelineErrorCode.Conflict && emptyStage.Rule == "no_rerun_stage_items", $"Expected Conflict/no_rerun_stage_items; got {emptyStage.Code}/{emptyStage.Rule}.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM jobs WHERE source_job_id = 'job_stage_neg_source';") == 0, "Rejected stage-scoped reruns must not persist any job row.");
  }

  private static IStageRegistry TwoStepStageRegistry(StageId first, StageId second) => new InMemoryStageRegistry(new[]
  {
    EchoContract("Library Intake"),
    new StageContract(
        first,
        new[] { PipelineReferenceStages.LibraryItemField },
        new[] { new FieldName("image_embedding") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.StreamingItemWorker,
        null,
        "Embed Image",
        "Test embedding stage.",
        StageCategory.Core,
        EstimatedCostPerItem: 1,
        Retryable: true,
        Idempotent: true),
    new StageContract(
        second,
        new[] { PipelineReferenceStages.LibraryItemField },
        new[] { new FieldName("sensitivity_scores") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.StreamingItemWorker,
        null,
        "Sensitivity Check",
        "Test sensitivity stage.",
        StageCategory.Core,
        EstimatedCostPerItem: 1,
        Retryable: true,
        Idempotent: true),
  });

  private static void RerunFailedScopeOfGeneratorJobPromotesFailedSourceItemsAtCreation()
  {
    using var database = CreateDatabase();
    var sourceFolder = Path.Combine(database.Root, "photos");
    Directory.CreateDirectory(sourceFolder);
    var creation = CreateCreationService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_walk_source"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Walk source",
        new[] { PipelineReferenceStages.DiscoveryStageId, PipelineReferenceStages.MetadataExtractionStageId },
        JobParams: ParseParams(JsonSerializer.Serialize(new { sourceFolders = new[] { sourceFolder } }))));
    // The finished source job: Discovery emitted three files and extraction failed the second one.
    Execute(database.Path, """
            INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, discovered_file_id, item_index, state, error_message, created_at, completed_at)
            VALUES
              ('subtask_job_walk_source_discovery:0', 'subtask_job_walk_source_discovery', 'job_walk_source', '/photos/a.jpg', 'file_a', 0, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
              ('subtask_job_walk_source_discovery:1', 'subtask_job_walk_source_discovery', 'job_walk_source', '/photos/b.jpg', 'file_b', 1, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
              ('subtask_job_walk_source_discovery:2', 'subtask_job_walk_source_discovery', 'job_walk_source', '/photos/c.jpg', 'file_c', 2, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
              ('subtask_job_walk_source_metadata_extraction:0', 'subtask_job_walk_source_metadata_extraction', 'job_walk_source', '/photos/a.jpg', 'file_a', 0, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('subtask_job_walk_source_metadata_extraction:1', 'subtask_job_walk_source_metadata_extraction', 'job_walk_source', '/photos/b.jpg', 'file_b', 1, 'failed', 'Test extraction failure', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('subtask_job_walk_source_metadata_extraction:2', 'subtask_job_walk_source_metadata_extraction', 'job_walk_source', '/photos/c.jpg', 'file_c', 2, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z');
            UPDATE job_subtasks SET state = 'completed', total_items = 3, completed_items = 3 WHERE id = 'subtask_job_walk_source_discovery';
            UPDATE job_subtasks SET state = 'completed_with_errors', total_items = 3, completed_items = 2, failed_items = 1 WHERE id = 'subtask_job_walk_source_metadata_extraction';
            UPDATE jobs SET state = 'completed_with_errors', total_items = 3, completed_items = 2, failed_items = 1, error_count = 1 WHERE id = 'job_walk_source';
            """);
    var sourceSnapshot = JobSnapshot(database.Path, "job_walk_source");

    CreateRerunService(database.Path, PipelineReferenceStages.CreateRegistry(), Ids("job_walk_rerun"))
        .CreateRerun(new PipelineRerunCreationRequest("job_walk_source", RerunScope.Failed));

    Require(ItemIdentities(database.Path, "job_walk_rerun").SetEquals(new[] { new ItemIdentity("/photos/b.jpg", string.Empty) }), "A failed-scope rerun should seed only the source item with a failed row.");
    Require(Scalar<int>(database.Path, "SELECT total_items FROM jobs WHERE id = 'job_walk_rerun';") == 1, "The rerun should count one source item.");
    Require(Scalar<string>(database.Path, "SELECT state || ':' || total_items || ':' || completed_items || ':' || ready_items FROM job_subtasks WHERE id = 'subtask_job_walk_rerun_discovery';") == "completed:1:1:0", "The rerun generator subtask should start completed with its seed row completed.");
    Require(Scalar<string>(database.Path, "SELECT state || ':' || discovered_file_id || ':' || item_index FROM job_subtask_items WHERE subtask_id = 'subtask_job_walk_rerun_discovery';") == "completed:file_b:1", "The seeded generator row should carry the source item identity and its number in the source job.");
    Require(Scalar<string>(database.Path, "SELECT state || ':' || total_items || ':' || ready_items FROM job_subtasks WHERE id = 'subtask_job_walk_rerun_metadata_extraction';") == "pending:1:1", "The seed should be promoted to the downstream stage at creation.");
    Require(Scalar<string>(database.Path, "SELECT state || ':' || file_path || ':' || discovered_file_id FROM job_subtask_items WHERE id = 'subtask_job_walk_rerun_metadata_extraction:1';") == "ready:/photos/b.jpg:file_b", "The promoted downstream row should be ready with the source item identity.");
    Require(JobSnapshot(database.Path, "job_walk_source") == sourceSnapshot, "Creating a rerun must not change the source job.");
  }

  /// <summary>
  /// Rows of a job from before the item queue number item_index per subtask: extraction numbered
  /// its rows in the order it finished them, so the index of its failed row names another file in
  /// Discovery. The failed scope finds the failed file by its identity.
  /// </summary>
  private static void RerunFailedScopeOfJobFromBeforeTheItemQueueSeedsTheFailedFile()
  {
    using var database = CreateDatabase();
    var sourceFolder = Path.Combine(database.Root, "photos");
    Directory.CreateDirectory(sourceFolder);
    var creation = CreateCreationService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_earlier_source"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Earlier source",
        new[] { PipelineReferenceStages.DiscoveryStageId, PipelineReferenceStages.MetadataExtractionStageId },
        JobParams: ParseParams(JsonSerializer.Serialize(new { sourceFolders = new[] { sourceFolder } }))));
    // Discovery found a, b and c in that order; extraction finished c, then a, then failed b.
    Execute(database.Path, """
            INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, item_index, state, error_message, created_at, completed_at)
            VALUES
              ('discovery_a', 'subtask_job_earlier_source_discovery', 'job_earlier_source', '/photos/a.jpg', 0, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
              ('discovery_b', 'subtask_job_earlier_source_discovery', 'job_earlier_source', '/photos/b.jpg', 1, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
              ('discovery_c', 'subtask_job_earlier_source_discovery', 'job_earlier_source', '/photos/c.jpg', 2, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z'),
              ('metadata_c', 'subtask_job_earlier_source_metadata_extraction', 'job_earlier_source', '/photos/c.jpg', 0, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:01.000Z'),
              ('metadata_a', 'subtask_job_earlier_source_metadata_extraction', 'job_earlier_source', '/photos/a.jpg', 1, 'completed', NULL, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:02.000Z'),
              ('metadata_b', 'subtask_job_earlier_source_metadata_extraction', 'job_earlier_source', '/photos/b.jpg', 2, 'failed', 'Test extraction failure', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:03.000Z');
            UPDATE job_subtasks SET state = 'completed', total_items = 3, completed_items = 3 WHERE id = 'subtask_job_earlier_source_discovery';
            UPDATE job_subtasks SET state = 'completed_with_errors', total_items = 3, completed_items = 2, failed_items = 1 WHERE id = 'subtask_job_earlier_source_metadata_extraction';
            UPDATE jobs SET state = 'completed_with_errors', total_items = 3, completed_items = 2, failed_items = 1, error_count = 1 WHERE id = 'job_earlier_source';
            """);

    CreateRerunService(database.Path, PipelineReferenceStages.CreateRegistry(), Ids("job_earlier_rerun"))
        .CreateRerun(new PipelineRerunCreationRequest("job_earlier_source", RerunScope.Failed));

    Require(ItemIdentities(database.Path, "job_earlier_rerun").SetEquals(new[] { new ItemIdentity("/photos/b.jpg", string.Empty) }), "A failed-scope rerun should seed the file whose row failed, not the file at that row's index in Discovery.");
    Require(Scalar<int>(database.Path, "SELECT total_items FROM jobs WHERE id = 'job_earlier_rerun';") == 1, "The rerun should count one source item.");
  }

  private static void RerunAllScopeSeedsFullOriginalItemSet()
  {
    using var database = CreateDatabase();
    var creation = CreateCreationService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_all_source", "job_rerun_all"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "All source",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        SeedItems: new[]
        {
                new PipelineSeedItem(FilePath: "/photos/a.jpg"),
                new PipelineSeedItem(FilePath: "/photos/b.jpg"),
                new PipelineSeedItem(FilePath: "/photos/c.jpg"),
        }));
    Execute(database.Path, "UPDATE jobs SET state = 'completed' WHERE id = 'job_all_source';");
    var sourceIdentities = ItemIdentities(database.Path, "job_all_source");

    CreateRerunService(database.Path, PipelineReferenceStages.CreateRegistry(), Ids("job_rerun_all"))
        .CreateRerun(new PipelineRerunCreationRequest("job_all_source", RerunScope.All));

    Require(ItemIdentities(database.Path, "job_rerun_all").SetEquals(sourceIdentities), "All-scope rerun should seed every distinct source item identity exactly once.");
    Require(Scalar<int>(database.Path, "SELECT total_items FROM jobs WHERE id = 'job_rerun_all';") == 3, "All-scope rerun total_items should match the full source item set.");
  }

  private static void RerunPendingScopeSeedsBlockedUnprocessedItems()
  {
    using var database = CreateDatabase();
    var creation = CreateCreationService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_pending_source", "job_rerun_pending"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Pending source",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        SeedItems: new[]
        {
                new PipelineSeedItem(MinnexItemId: "media_completed"),
                new PipelineSeedItem(MinnexItemId: "media_failed"),
                new PipelineSeedItem(MinnexItemId: "media_ready"),
                new PipelineSeedItem(MinnexItemId: "media_queued"),
                new PipelineSeedItem(MinnexItemId: "media_active"),
                new PipelineSeedItem(MinnexItemId: "media_blocked"),
        }));
    Execute(database.Path, "UPDATE job_subtask_items SET state = 'completed' WHERE job_id = 'job_pending_source' AND minnex_item_id = 'media_completed';");
    Execute(database.Path, "UPDATE job_subtask_items SET state = 'failed' WHERE job_id = 'job_pending_source' AND minnex_item_id = 'media_failed';");
    Execute(database.Path, "UPDATE job_subtask_items SET state = 'queued' WHERE job_id = 'job_pending_source' AND minnex_item_id = 'media_queued';");
    Execute(database.Path, "UPDATE job_subtask_items SET state = 'active' WHERE job_id = 'job_pending_source' AND minnex_item_id = 'media_active';");
    Execute(database.Path, "UPDATE job_subtask_items SET state = 'blocked', blocked_reason = 'Missing source media' WHERE job_id = 'job_pending_source' AND minnex_item_id = 'media_blocked';");
    Execute(database.Path, "UPDATE jobs SET state = 'cancelled' WHERE id = 'job_pending_source';");
    var pendingSourceIdentities = new HashSet<ItemIdentity>
        {
            new(string.Empty, "media_ready"),
            new(string.Empty, "media_queued"),
            new(string.Empty, "media_active"),
            new(string.Empty, "media_blocked"),
        };

    CreateRerunService(database.Path, PipelineReferenceStages.CreateRegistry(), Ids("job_rerun_pending"))
        .CreateRerun(new PipelineRerunCreationRequest("job_pending_source", RerunScope.Pending));

    Require(ItemIdentities(database.Path, "job_rerun_pending").SetEquals(pendingSourceIdentities), "Pending-scope rerun should seed ready, queued, active, and blocked source identities while skipping completed and failed items.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_rerun_pending' AND state = 'ready';") == pendingSourceIdentities.Count, "Pending rerun entry items should be ready for normal scheduler execution.");
  }

  private static void RerunOfRerunReferencesImmediateSourceJob()
  {
    using var database = CreateDatabase();
    var creation = CreateCreationService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_chain_source", "job_chain_rerun_1", "job_chain_rerun_2"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Chain source",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        JobParams: ParseParams("{\"itemCount\":2}")));
    Execute(database.Path, "UPDATE jobs SET state = 'completed' WHERE id = 'job_chain_source';");
    var rerunService = CreateRerunService(database.Path, PipelineReferenceStages.CreateRegistry(), Ids("job_chain_rerun_1", "job_chain_rerun_2"));

    rerunService.CreateRerun(new PipelineRerunCreationRequest("job_chain_source", RerunScope.All));
    Execute(database.Path, "UPDATE jobs SET state = 'completed' WHERE id = 'job_chain_rerun_1';");
    rerunService.CreateRerun(new PipelineRerunCreationRequest("job_chain_rerun_1", RerunScope.All));

    Require(Scalar<string>(database.Path, "SELECT source_job_id FROM jobs WHERE id = 'job_chain_rerun_2';") == "job_chain_rerun_1", "Rerunning a rerun should reference the immediate rerun source job.");
    Require(Scalar<string>(database.Path, "SELECT rerun_scope FROM jobs WHERE id = 'job_chain_rerun_2';") == "all", "Rerun-of-rerun should persist its own requested scope.");
  }

  private static void RerunServiceRecomputesDagFromSourceCreationInputsAndCurrentRegistry()
  {
    using var database = CreateDatabase();
    var sourceRegistry = new InMemoryStageRegistry(new[] { EchoContract("Library Intake Original") });
    var currentRegistry = new InMemoryStageRegistry(new[] { EchoContract("Library Intake Current") });
    var creation = CreateCreationService(database.Path, sourceRegistry, jobIdFactory: Ids("job_dag_source", "job_dag_rerun"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "DAG source",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        JobParams: ParseParams("{\"itemCount\":1}")));
    Execute(database.Path, "UPDATE jobs SET state = 'completed' WHERE id = 'job_dag_source';");

    CreateRerunService(database.Path, currentRegistry, Ids("job_dag_rerun"))
        .CreateRerun(new PipelineRerunCreationRequest("job_dag_source", RerunScope.All));

    Require(DagDisplayName(database.Path, "job_dag_source") == "Library Intake Original", "Original job should preserve its resolved DAG snapshot.");
    Require(DagDisplayName(database.Path, "job_dag_rerun") == "Library Intake Current", "Rerun should recompute the DAG from source creation inputs against the current registry.");
  }

  private static void RerunPreservesPeerPriorityOverridesFromSource()
  {
    using var database = CreateDatabase();
    var creation = CreateCreationService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_priority_source", "job_priority_rerun"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Priority source",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        JobParams: ParseParams("{\"itemCount\":1}"),
        PeerPriorityOverrides: new Dictionary<StageId, int> { [PipelineReferenceStages.LibraryIntakeStageId] = 42 }));
    Execute(database.Path, "UPDATE jobs SET state = 'completed' WHERE id = 'job_priority_source';");

    CreateRerunService(database.Path, PipelineReferenceStages.CreateRegistry(), Ids("job_priority_rerun"))
        .CreateRerun(new PipelineRerunCreationRequest("job_priority_source", RerunScope.All));

    Require(Scalar<string>(database.Path, "SELECT peer_priority_overrides FROM jobs WHERE id = 'job_priority_source';").Contains("\"library_intake\":42", StringComparison.Ordinal), "Source job should persist peer-priority overrides as creation inputs.");
    Require(Scalar<string>(database.Path, "SELECT peer_priority_overrides FROM jobs WHERE id = 'job_priority_rerun';").Contains("\"library_intake\":42", StringComparison.Ordinal), "Rerun should persist the source peer-priority overrides on the new job.");
    Require(DagPriority(database.Path, "job_priority_rerun") == 42, "Rerun DAG should be recomputed with the source peer-priority override.");
  }

  private static void RerunPreservesParallelismConfigFromSource()
  {
    using var database = CreateDatabase();
    var creation = CreateCreationService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_parallelism_source", "job_parallelism_rerun"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Parallelism source",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        Profile: "full",
        ParallelismConfig: new PipelineParallelismConfig(
            SubtaskSlots: 3,
            StageOverrides: new Dictionary<StageId, PipelineStageParallelismOverride>
            {
              [PipelineReferenceStages.LibraryIntakeStageId] = new(5),
            },
            ConvergenceBudget: 2),
        JobParams: ParseParams("{\"itemCount\":1}")));
    Execute(database.Path, "UPDATE jobs SET state = 'completed' WHERE id = 'job_parallelism_source';");

    CreateRerunService(database.Path, PipelineReferenceStages.CreateRegistry(), Ids("job_parallelism_rerun"))
        .CreateRerun(new PipelineRerunCreationRequest("job_parallelism_source", RerunScope.All));

    Require(Scalar<string>(database.Path, "SELECT profile FROM jobs WHERE id = 'job_parallelism_rerun';") == "full", "Rerun should preserve the source profile.");
    using var parallelism = JsonDocument.Parse(Scalar<string>(database.Path, "SELECT parallelism_config FROM jobs WHERE id = 'job_parallelism_rerun';"));
    var root = parallelism.RootElement;
    Require(root.GetProperty("subtaskSlots").GetInt32() == 3, "Rerun should preserve source subtaskSlots.");
    Require(root.GetProperty("convergenceBudget").GetInt32() == 2, "Rerun should preserve source convergenceBudget.");
    Require(root.GetProperty("stageOverrides").GetProperty("library_intake").GetProperty("itemWorkers").GetInt32() == 5, "Rerun should preserve source per-stage itemWorkers.");
  }

  /// <summary>
  /// Reading location histories takes its files from the job's parameters, not from items, so a rerun leaves it out,
  /// with the speed and priority settings the source job had for it.
  /// </summary>
  private static void RerunLeavesOutReadingLocationHistoriesWithItsSettings()
  {
    using var database = CreateDatabase();
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var creation = CreateCreationService(database.Path, registry, jobIdFactory: Ids("job_locations_source", "job_locations_rerun"));
    creation.Create(Minnex.Photos.Sidecar.Stories.LocationImports.JobRequest(Array.Empty<string>(), null, "Locations") with
    {
      ParallelismConfig = new PipelineParallelismConfig(
          SubtaskSlots: 2,
          StageOverrides: new Dictionary<StageId, PipelineStageParallelismOverride>
          {
            [LocationStageContracts.ReadLocationsStageId] = new(1),
            [LocationStageContracts.MergeTimelineStageId] = new(1),
          }),
      PeerPriorityOverrides = new Dictionary<StageId, int> { [LocationStageContracts.ReadLocationsStageId] = 5 },
    });
    Execute(database.Path, "UPDATE jobs SET state = 'cancelled' WHERE id = 'job_locations_source';");

    CreateRerunService(database.Path, registry, Ids("job_locations_rerun"))
        .CreateRerun(new PipelineRerunCreationRequest("job_locations_source", RerunScope.All));

    var stages = Scalar<string>(database.Path, "SELECT enabled_stages FROM jobs WHERE id = 'job_locations_rerun';");
    Require(!stages.Contains("read_locations", StringComparison.Ordinal) && stages.Contains("merge_timeline", StringComparison.Ordinal), $"The rerun leaves out reading location histories: {stages}.");
    var parallelism = Scalar<string>(database.Path, "SELECT parallelism_config FROM jobs WHERE id = 'job_locations_rerun';");
    Require(!parallelism.Contains("read_locations", StringComparison.Ordinal) && parallelism.Contains("merge_timeline", StringComparison.Ordinal), $"Its speed settings go with it: {parallelism}.");
  }

  private static void RerunRejectsNonTerminalSourceJob()
  {
    using var database = CreateDatabase();
    var creation = CreateCreationService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_active_source", "job_active_rerun"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Active source",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        JobParams: ParseParams("{\"itemCount\":1}")));

    var exception = RequireThrows<PipelineJobCreationException>(() =>
        CreateRerunService(database.Path, PipelineReferenceStages.CreateRegistry(), Ids("job_active_rerun"))
            .CreateRerun(new PipelineRerunCreationRequest("job_active_source", RerunScope.All)),
        "Rerun should reject non-terminal source jobs to avoid mixed source snapshots.");

    Require(exception.Rule == "non_terminal_rerun_source", "Non-terminal source rejection should use the stable rule code.");
  }

  private static void RerunAcceptsAvailableFingerprintStageWithoutMetadataToolProbe()
  {
    using var database = CreateDatabase();
    var sourceFolder = Path.Combine(database.Root, "photos");
    Directory.CreateDirectory(sourceFolder);
    var creation = CreateCreationService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_fingerprint_source", "job_fingerprint_rerun"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Fingerprint source",
        new[] { PipelineReferenceStages.DiscoveryStageId, PipelineReferenceStages.FingerprintStageId },
        JobParams: ParseParams(JsonSerializer.Serialize(new { sourceFolders = new[] { sourceFolder } }))));
    Execute(database.Path, "UPDATE jobs SET state = 'completed' WHERE id = 'job_fingerprint_source';");

    var availabilityProvider = new PipelineStageAvailabilityProvider(
            _ => throw new InvalidOperationException("Fingerprint availability must not require metadata tool probes."),
            new StageExecutorRegistry(new IPipelineStageExecutor[] { new FingerprintStageExecutor(database.Path) }));

    var rerun = CreateRerunService(
            database.Path,
            PipelineReferenceStages.CreateRegistry(),
            Ids("job_fingerprint_rerun"),
            stageAvailabilityProvider: availabilityProvider)
        .CreateRerun(new PipelineRerunCreationRequest("job_fingerprint_source", RerunScope.All));

    Require(rerun.JobId == "job_fingerprint_rerun", "Available Fingerprint reruns should persist the requested rerun job.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM jobs WHERE id = 'job_fingerprint_rerun';") == 1, "Available Fingerprint reruns should create one job row.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE job_id = 'job_fingerprint_rerun' AND stage_id = 'fingerprint';") == 1, "Available Fingerprint reruns should retain the Fingerprint subtask.");
  }

  private static void RerunRejectsFingerprintWhenItsExecutorIsMissing()
  {
    using var database = CreateDatabase();
    var sourceFolder = Path.Combine(database.Root, "photos");
    Directory.CreateDirectory(sourceFolder);
    var creation = CreateCreationService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_missing_fingerprint_source"));
    creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Missing Fingerprint executor source",
        new[] { PipelineReferenceStages.DiscoveryStageId, PipelineReferenceStages.FingerprintStageId },
        JobParams: ParseParams(JsonSerializer.Serialize(new { sourceFolders = new[] { sourceFolder } }))));
    Execute(database.Path, "UPDATE jobs SET state = 'completed' WHERE id = 'job_missing_fingerprint_source';");
    var availabilityProvider = new PipelineStageAvailabilityProvider(_ =>
        throw new InvalidOperationException("Fingerprint availability must not require metadata tool probes."));

    var exception = RequireThrows<PipelineJobCreationException>(() =>
        CreateRerunService(
                database.Path,
                PipelineReferenceStages.CreateRegistry(),
                Ids("job_missing_fingerprint_rerun"),
                stageAvailabilityProvider: availabilityProvider)
            .CreateRerun(new PipelineRerunCreationRequest("job_missing_fingerprint_source", RerunScope.All)),
        "Fingerprint reruns should fail closed when the production executor is absent.");

    Require(exception.Rule == "stage_unavailable" && exception.StageId == PipelineReferenceStages.FingerprintStageId, "Missing Fingerprint executors should use the stable stage_unavailable contract.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM jobs WHERE id = 'job_missing_fingerprint_rerun';") == 0, "Unavailable Fingerprint reruns must not persist partial job state.");
  }

  private static PipelineRerunService CreateRerunService(
      string databasePath,
      IStageRegistry registry,
      Func<string> jobIdFactory,
      IStageAvailabilityProvider? stageAvailabilityProvider = null) =>
      new(
          databasePath,
          registry,
          () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
          jobIdFactory,
          stageAvailabilityProvider: stageAvailabilityProvider);

  private static PipelineJobCreationService CreateCreationService(string databasePath, IStageRegistry registry, Func<string> jobIdFactory) =>
      new(databasePath, registry, () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), jobIdFactory);

  private static void RunScheduler(string databasePath)
  {
    var scheduler = new PipelineSchedulerService(databasePath, new PipelineSchedulerOptions(1), executorRegistry: new StageExecutorRegistry(new IStageExecutor[] { new ReferenceIntakeStageExecutor() }));
    for (var attempt = 0; attempt < 10; attempt++)
    {
      scheduler.Tick();
      if (Scalar<int>(databasePath, "SELECT COUNT(*) FROM job_subtask_items WHERE state IN ('ready', 'queued', 'active');") == 0
          && Scalar<int>(databasePath, "SELECT COUNT(*) FROM job_subtasks WHERE state IN ('pending', 'running');") == 0)
      {
        return;
      }
    }

    throw new InvalidOperationException("Scheduler did not drain rerun test work within 10 ticks.");
  }

  private static Func<string> Ids(params string[] ids)
  {
    var queue = new Queue<string>(ids);
    return () => queue.Dequeue();
  }

  private static JsonElement ParseParams(string json)
  {
    using var document = JsonDocument.Parse(json);
    return document.RootElement.Clone();
  }

  private static HashSet<ItemIdentity> ItemIdentities(string databasePath, string jobId, string? state = null)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
            SELECT COALESCE(file_path, ''), COALESCE(minnex_item_id, '')
            FROM job_subtask_items
            WHERE job_id = $jobId AND ($state IS NULL OR state = $state)
            ORDER BY file_path, minnex_item_id;
            """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$state", state ?? (object)DBNull.Value);
    using var reader = command.ExecuteReader();
    var identities = new HashSet<ItemIdentity>();
    while (reader.Read())
    {
      identities.Add(new ItemIdentity(reader.GetString(0), reader.GetString(1)));
    }

    return identities;
  }

  private static string JobSnapshot(string databasePath, string jobId) => string.Join("|", new[]
  {
        Scalar<string>(databasePath, "SELECT state FROM jobs WHERE id = $jobId;", jobId),
        Scalar<int>(databasePath, "SELECT COUNT(*) FROM job_events WHERE job_id = $jobId;", jobId).ToString(System.Globalization.CultureInfo.InvariantCulture),
        Scalar<int>(databasePath, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = $jobId AND state = 'ready';", jobId).ToString(System.Globalization.CultureInfo.InvariantCulture),
        Scalar<int>(databasePath, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = $jobId AND state = 'completed';", jobId).ToString(System.Globalization.CultureInfo.InvariantCulture),
        Scalar<int>(databasePath, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = $jobId AND state = 'failed';", jobId).ToString(System.Globalization.CultureInfo.InvariantCulture),
        Scalar<int>(databasePath, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = $jobId AND state = 'blocked';", jobId).ToString(System.Globalization.CultureInfo.InvariantCulture),
    });

  private static string DagDisplayName(string databasePath, string jobId)
  {
    using var dag = JsonDocument.Parse(Scalar<string>(databasePath, $"SELECT resolved_dag FROM jobs WHERE id = '{jobId}';"));
    return dag.RootElement.GetProperty("nodes")[0].GetProperty("displayName").GetString() ?? string.Empty;
  }

  private static int DagPriority(string databasePath, string jobId)
  {
    using var dag = JsonDocument.Parse(Scalar<string>(databasePath, $"SELECT resolved_dag FROM jobs WHERE id = '{jobId}';"));
    return dag.RootElement.GetProperty("nodes")[0].GetProperty("priority").GetInt32();
  }

  private static StageContract EchoContract(string displayName) => new(
      PipelineReferenceStages.LibraryIntakeStageId,
      Array.Empty<FieldName>(),
      new[] { PipelineReferenceStages.LibraryItemField },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      PipelineExecutionClass.StreamingItemWorker,
      null,
      displayName,
      "Test echo stage variant for rerun DAG recomputation coverage.",
      StageCategory.Core,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true);

  private static TestDatabase CreateDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "rerun-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "minnex-rerun.sqlite");
    var connectionString = new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWriteCreate,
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
    transaction.Commit();

    return new TestDatabase(root, databasePath);
  }

  private static T Scalar<T>(string databasePath, string sql)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var value = command.ExecuteScalar();
    if (value is null || value is DBNull)
    {
      throw new InvalidOperationException($"Expected scalar value for query: {sql}");
    }

    return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static T Scalar<T>(string databasePath, string sql, string jobId)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$jobId", jobId);
    var value = command.ExecuteScalar();
    if (value is null || value is DBNull)
    {
      throw new InvalidOperationException($"Expected scalar value for query: {sql}");
    }

    return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static void Execute(string databasePath, string sql)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  private static SqliteConnection OpenReadConnection(string databasePath)
  {
    var connectionString = new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWrite,
    }.ToString();
    var connection = new SqliteConnection(connectionString);
    connection.Open();
    return connection;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static TException RequireThrows<TException>(Action action, string message)
      where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException exception)
    {
      return exception;
    }

    throw new InvalidOperationException(message);
  }

  private readonly record struct ItemIdentity(string FilePath, string MinnexItemId);

  private sealed record TestDatabase(string Root, string Path) : IDisposable
  {
    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Root);
  }
}
