using System.Diagnostics;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

internal static class PipelineJobCreationServiceTests
{
  public static void Run()
  {
    CreatesImportEnrichmentAndRerunJobsThroughSameService();
    PersistsResolvedDagAndSubtasks();
    ResolvesParallelismProfilesFromStubbedHardwareFacts();
    ImportStagesTakeTheStreamingWorkerDefault();
    AppliesPerJobParallelismOverridesAfterProfileDefaults();
    AllowsItemWorkerOnlyOverridesToInheritProfileDefaults();
    RejectsUnknownStageParallelismOverride();
    SeedsTenItemEchoJobWithReadyItems();
    CreatesDiscoveryImportWithoutPreseededItems();
    AcceptsDuplicateAndOverlappingDiscoverySourceFolders();
    SeedsOnlyRootStagesWithDeterministicItemIds();
    DiscoversGenerateThumbnailsAndBlocksUntilVirtualMediaExists();
    SupportsExplicitSeedItemsForImportAndEnrichmentShapes();
    RejectsDiscoveryImportWithoutSourceFolders();
    RejectsDiscoveryImportWithMalformedSourceFolders();
    RejectsDiscoveryImportWithInvalidSourceFolderPaths();
    RejectsDiscoveryImportWithMalformedImportOptions();
    RejectsUnknownStage();
    RejectsUnknownParallelismProfile();
    RejectsNoStages();
    RejectsUnknownGateWithoutPartialRows();
    RejectsInvalidGateCycle();
    RejectsInvalidRerunSource();
    RollsBackWhenSubtaskPersistenceFails();
    RollsBackWhenItemSeedingFails();
    FailsAChunkedCreationThatThrowsAfterItsFirstTransaction();
    KeepsPersistedDagStableAfterRegistryChanges();
    RecordsCreationBaselineForFiveStagePlan();
  }

  private static void CreatesImportEnrichmentAndRerunJobsThroughSameService()
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_import", "job_enrichment", "job_rerun"));

    var importJob = service.Create(Request(PipelineJobType.Import, "Import", PipelineReferenceStages.LibraryIntakeStageId));
    var enrichmentJob = service.Create(Request(PipelineJobType.Enrichment, "Enrichment", PipelineReferenceStages.LibraryIntakeStageId));
    MarkJobCompleted(database.Path, importJob.JobId);
    var rerunJob = service.Create(Request(
        PipelineJobType.Rerun,
        "Rerun failed echo items",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        sourceJobId: importJob.JobId,
        rerunScope: RerunScope.Failed));

    Require(importJob.Type == PipelineJobType.Import, "Import-shaped requests should use the shared creation service.");
    Require(enrichmentJob.Type == PipelineJobType.Enrichment, "Enrichment-shaped requests should use the shared creation service.");
    Require(rerunJob.Type == PipelineJobType.Rerun, "Rerun-shaped requests should use the shared creation service.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM jobs;") == 3, "All job shapes should persist through the same jobs table path.");
    Require(Scalar<string>(database.Path, "SELECT source_job_id FROM jobs WHERE id = 'job_rerun';") == importJob.JobId, "Rerun jobs should persist source_job_id.");
    Require(Scalar<string>(database.Path, "SELECT rerun_scope FROM jobs WHERE id = 'job_rerun';") == "failed", "Rerun jobs should persist rerun scope.");
  }

  private static void PersistsResolvedDagAndSubtasks()
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_echo"));
    var jobParams = JsonDocument.Parse("{\"itemCount\":100,\"sourceFolders\":[\"/photos/2024\"]}");

    var created = service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Import — Echo",
        new[] { PipelineReferenceStages.MetadataProjectionStageId, PipelineReferenceStages.LibraryIntakeStageId },
        Profile: "standard",
        ParallelismConfig: new PipelineParallelismConfig(4, new Dictionary<StageId, PipelineStageParallelismOverride>
        {
          [PipelineReferenceStages.LibraryIntakeStageId] = new(8),
        }),
        JobParams: jobParams.RootElement));

    Require(created.JobId == "job_echo", "Created job should expose the persisted job id.");
    Require(created.State == JobState.Pending, "Job creation should return a consistently observable pending state after persistence.");
    Require(created.Subtasks.Count == 2, "A subtask should be created for each resolved DAG node.");
    Require(created.Subtasks.Select(subtask => subtask.StageId.Value).SequenceEqual(new[] { "library_intake", "metadata_projection" }, StringComparer.Ordinal), "Subtasks should follow resolved DAG order.");
    Require(created.Subtasks.All(subtask => subtask.State == SubtaskState.Pending), "New subtasks should start pending.");

    using var job = QuerySingle(database.Path, "SELECT state, enabled_stages, enabled_gates, resolved_dag, profile, parallelism_config, job_params FROM jobs WHERE id = 'job_echo';");
    Require(job.GetString(0) == "pending", "Persisted job should be pending after creation commits.");
    Require(JsonArray(job.GetString(1)).SequenceEqual(new[] { "library_intake", "metadata_projection" }, StringComparer.Ordinal), "enabled_stages should persist the resolved stage IDs.");
    Require(JsonArray(job.GetString(2)).Length == 0, "enabled_gates should default to an empty JSON array.");
    Require(job.GetString(4) == "standard", "Profile should be persisted.");

    using var dag = JsonDocument.Parse(job.GetString(3));
    Require(dag.RootElement.GetProperty("nodes").GetArrayLength() == 2, "resolved_dag should persist both DAG nodes.");
    var edge = dag.RootElement.GetProperty("edges").EnumerateArray().Single();
    Require(edge.GetProperty("fromStageId").GetString() == "library_intake", "resolved_dag should persist dependency source stage.");
    Require(edge.GetProperty("toStageId").GetString() == "metadata_projection", "resolved_dag should persist dependency target stage.");
    Require(edge.GetProperty("fieldName").GetString() == "library_item", "resolved_dag should persist dependency field labels.");

    using var parallelism = JsonDocument.Parse(job.GetString(5));
    Require(parallelism.RootElement.GetProperty("subtaskSlots").GetInt32() == 4, "parallelism_config should persist subtask slots.");
    Require(parallelism.RootElement.GetProperty("stageOverrides").GetProperty("library_intake").GetProperty("itemWorkers").GetInt32() == 8, "parallelism_config should persist stage overrides.");
    using var persistedParams = JsonDocument.Parse(job.GetString(6));
    Require(persistedParams.RootElement.GetProperty("itemCount").GetInt32() == 100, "job_params should persist job-type parameters.");

    var subtasks = QueryAll(database.Path, "SELECT stage_id, display_name, state FROM job_subtasks WHERE job_id = 'job_echo' ORDER BY stage_id;");
    Require(subtasks.Count == 2, "Two job_subtasks rows should be persisted.");
    Require(subtasks[0].GetString(0) == "library_intake" && subtasks[0].GetString(1) == "Library Intake", "Subtask display names should come from stage contracts.");
    Require(subtasks[1].GetString(0) == "metadata_projection" && subtasks[1].GetString(1) == "Metadata Projection", "Subtask display names should come from stage contracts.");
    Require(subtasks.All(row => row.GetString(2) == "pending"), "Persisted subtasks should start pending.");
  }

  private static void ResolvesParallelismProfilesFromStubbedHardwareFacts()
  {
    var resolver = new PipelineParallelismProfileResolver(new StubHardwareFactsProvider(new PipelineHardwareFacts(8, 16L * 1024 * 1024 * 1024, PipelineDiskKind.Ssd, HasGpu: true)));

    var safe = resolver.ResolveProfile("safe");
    var standard = resolver.ResolveProfile("standard");
    var full = resolver.ResolveProfile("full");
    var max = resolver.ResolveProfile("max");

    Require(safe.SubtaskSlots == 2 && safe.StreamingItemWorkers == 1 && safe.ConvergenceBudget == 1, "Safe profile should use low-background resource defaults.");
    Require(standard.SubtaskSlots == 4 && standard.StreamingItemWorkers == 2 && standard.ConvergenceBudget == 2, "Standard profile should use half CPU cores for subtask slots and a quarter of the cores, at least two, for streaming workers, and let two sweeps stream.");
    Require(full.SubtaskSlots == 8 && full.StreamingItemWorkers == 4 && full.ConvergenceBudget == 2, "Full profile should use all CPU cores for subtask slots and half cores for streaming workers.");
    Require(max.SubtaskSlots == 10 && max.StreamingItemWorkers == 8 && max.ConvergenceBudget == 3, "Max profile should use CPU cores plus two subtask slots and CPU cores for streaming workers on SSD hardware.");
    Require(max.ItemWorkersByExecutionClass[PipelineExecutionClass.ModelBoundBatch] == 2, "GPU hardware should allow bounded model-batch workers.");

    var hddResolver = new PipelineParallelismProfileResolver(new StubHardwareFactsProvider(new PipelineHardwareFacts(8, 8L * 1024 * 1024 * 1024, PipelineDiskKind.Hdd, HasGpu: false)));
    var hddMax = hddResolver.ResolveProfile("max");
    Require(hddMax.StreamingItemWorkers == 2, "Max profile should conservatively cap streaming workers on HDD hardware.");
    Require(hddMax.ItemWorkersByExecutionClass[PipelineExecutionClass.ModelBoundBatch] == 1, "CPU-only hardware should keep model-batch workers conservative.");

    var lowMemoryResolver = new PipelineParallelismProfileResolver(new StubHardwareFactsProvider(new PipelineHardwareFacts(8, 512L * 1024 * 1024, PipelineDiskKind.Ssd, HasGpu: false)));
    var lowMemoryStandard = lowMemoryResolver.ResolveProfile("standard");
    var lowMemoryMax = lowMemoryResolver.ResolveProfile("max");
    Require(lowMemoryStandard.SubtaskSlots == 1 && lowMemoryStandard.StreamingItemWorkers == 1, "Standard profile should cap slots and workers on low-memory hardware.");
    Require(lowMemoryMax.SubtaskSlots == 3 && lowMemoryMax.StreamingItemWorkers == 1, "Max profile should keep its extra scheduling headroom while capping item workers on low-memory hardware.");
  }

  private static void ImportStagesTakeTheStreamingWorkerDefault()
  {
    var ssdResolver = new PipelineParallelismProfileResolver(new StubHardwareFactsProvider(new PipelineHardwareFacts(8, 16L * 1024 * 1024 * 1024, PipelineDiskKind.Ssd, HasGpu: false)));
    var hddResolver = new PipelineParallelismProfileResolver(new StubHardwareFactsProvider(new PipelineHardwareFacts(8, 16L * 1024 * 1024 * 1024, PipelineDiskKind.Hdd, HasGpu: false)));
    var largeResolver = new PipelineParallelismProfileResolver(new StubHardwareFactsProvider(new PipelineHardwareFacts(32, 64L * 1024 * 1024 * 1024, PipelineDiskKind.Ssd, HasGpu: false)));
    var stages = new[]
    {
      PipelineReferenceStages.DiscoveryStageId,
      PipelineReferenceStages.FingerprintStageId,
      PipelineReferenceStages.GenerateThumbnailsStageId,
      PipelineReferenceStages.MetadataExtractionStageId,
      PipelineReferenceStages.ResolveMetadataStageId,
    };
    var dag = new PipelineDagResolver(PipelineReferenceStages.CreateRegistry()).Resolve(new PipelineDagResolutionRequest(stages));

    var ssdFull = ssdResolver.ResolveForJob("full", overrides: null, dag.Nodes);
    var ssdMax = ssdResolver.ResolveForJob("max", overrides: null, dag.Nodes);
    var hddMax = hddResolver.ResolveForJob("max", overrides: null, dag.Nodes);
    var largeStandard = largeResolver.ResolveForJob("standard", overrides: null, dag.Nodes);

    Require(stages.All(stage => ssdFull.StageOverrides![stage].ItemWorkers == 4), "Every import stage should take the full profile's streaming workers.");
    Require(stages.All(stage => ssdMax.StageOverrides![stage].ItemWorkers == 8), "Every import stage should take the max profile's streaming workers on SSD hardware.");
    Require(stages.All(stage => hddMax.StageOverrides![stage].ItemWorkers == 2), "Every import stage should take the max profile's rotational-storage cap.");
    Require(stages.All(stage => largeStandard.StageOverrides![stage].ItemWorkers == 8), "The standard profile should give every import stage a quarter of 32 cores.");
  }

  private static void AppliesPerJobParallelismOverridesAfterProfileDefaults()
  {
    using var database = CreateDatabase();
    var resolver = new PipelineParallelismProfileResolver(new StubHardwareFactsProvider(new PipelineHardwareFacts(8, 16L * 1024 * 1024 * 1024, PipelineDiskKind.Ssd, HasGpu: true)));
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_profile_override"), parallelismProfileResolver: resolver);

    service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Profile override",
        new[] { PipelineReferenceStages.LibraryIntakeStageId, PipelineReferenceStages.MetadataProjectionStageId },
        Profile: "full",
        ParallelismConfig: new PipelineParallelismConfig(
            3,
            new Dictionary<StageId, PipelineStageParallelismOverride>
            {
              [PipelineReferenceStages.LibraryIntakeStageId] = new(9),
            },
            ConvergenceBudget: 1)));

    using var parallelism = JsonDocument.Parse(Scalar<string>(database.Path, "SELECT parallelism_config FROM jobs WHERE id = 'job_profile_override';"));
    var root = parallelism.RootElement;
    Require(root.GetProperty("subtaskSlots").GetInt32() == 3, "Per-job subtask slot override should win over the full profile default.");
    Require(root.GetProperty("convergenceBudget").GetInt32() == 1, "Per-job convergence budget override should win over the full profile default.");
    var overrides = root.GetProperty("stageOverrides");
    Require(overrides.GetProperty("library_intake").GetProperty("itemWorkers").GetInt32() == 9, "Explicit stage item-worker override should win over profile defaults.");
    Require(overrides.GetProperty("metadata_projection").GetProperty("itemWorkers").GetInt32() == 4, "Stages without explicit overrides should inherit the full profile streaming worker default.");
  }

  private static void AllowsItemWorkerOnlyOverridesToInheritProfileDefaults()
  {
    using var database = CreateDatabase();
    var resolver = new PipelineParallelismProfileResolver(new StubHardwareFactsProvider(new PipelineHardwareFacts(8, 16L * 1024 * 1024 * 1024, PipelineDiskKind.Ssd, HasGpu: false)));
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_item_only_override"), parallelismProfileResolver: resolver);

    service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Item-only override",
        new[] { PipelineReferenceStages.LibraryIntakeStageId, PipelineReferenceStages.MetadataProjectionStageId },
        Profile: "standard",
        ParallelismConfig: new PipelineParallelismConfig(
            StageOverrides: new Dictionary<StageId, PipelineStageParallelismOverride>
            {
              [PipelineReferenceStages.LibraryIntakeStageId] = new(7),
            })));

    using var parallelism = JsonDocument.Parse(Scalar<string>(database.Path, "SELECT parallelism_config FROM jobs WHERE id = 'job_item_only_override';"));
    var root = parallelism.RootElement;
    Require(root.GetProperty("subtaskSlots").GetInt32() == 4, "Item-worker-only overrides should inherit standard profile subtask slots.");
    Require(root.GetProperty("convergenceBudget").GetInt32() == 2, "Item-worker-only overrides should inherit standard profile convergence budget.");
    var overrides = root.GetProperty("stageOverrides");
    Require(overrides.GetProperty("library_intake").GetProperty("itemWorkers").GetInt32() == 7, "Explicit item-worker override should be applied.");
    Require(overrides.GetProperty("metadata_projection").GetProperty("itemWorkers").GetInt32() == 2, "Other streaming stages should retain standard profile item workers.");
  }

  private static void RejectsUnknownStageParallelismOverride()
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry());

    var exception = RequireThrows<PipelineJobCreationException>(() => service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Unknown stage override",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        ParallelismConfig: new PipelineParallelismConfig(
            StageOverrides: new Dictionary<StageId, PipelineStageParallelismOverride>
            {
              [new StageId("missing_stage")] = new(2),
            }))), "Unknown stage overrides should fail job creation with a domain validation error.");

    Require(exception.Code == PipelineErrorCode.ValidationError, "Unknown stage overrides should return validation errors.");
    Require(exception.Rule == "unknown_stage_override", "Unknown stage overrides should use the stable unknown_stage_override rule.");
    Require(NoJobsOrSubtasks(database.Path), "Unknown stage override failures should not leave partial rows.");
  }

  private static void SeedsTenItemEchoJobWithReadyItems()
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_echo_seed"));

    service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Seed echo items",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        JobParams: JsonDocument.Parse("{\"itemCount\":10}").RootElement));

    var subtaskId = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE stage_id = 'library_intake';");
    Require(Scalar<int>(database.Path, "SELECT total_items FROM jobs WHERE id = 'job_echo_seed';") == 10, "Job total_items should match the seeded item count.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_echo_seed';") == 10, "Echo jobs should seed one item row per input item.");
    Require(Scalar<int>(database.Path, $"SELECT total_items FROM job_subtasks WHERE id = '{subtaskId}';") == 10, "Echo subtask total_items should match seeded items.");
    Require(Scalar<int>(database.Path, $"SELECT ready_items FROM job_subtasks WHERE id = '{subtaskId}';") == 10, "Entry-point echo subtask should start with ready items.");
    Require(Scalar<int>(database.Path, $"SELECT blocked_items FROM job_subtasks WHERE id = '{subtaskId}';") == 0, "Entry-point echo subtask should not start blocked.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = '{subtaskId}' AND state = 'ready';") == 10, "Echo item rows should start ready.");
    Require(Scalar<string>(database.Path, $"SELECT minnex_item_id FROM job_subtask_items WHERE subtask_id = '{subtaskId}' ORDER BY minnex_item_id LIMIT 1;") == "library_item_000001", "Generated echo fixture identities should be deterministic.");
  }

  private static void SeedsOnlyRootStagesWithDeterministicItemIds()
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_metadata_projection_seed"));

    service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Seed echo dependent items",
        new[] { PipelineReferenceStages.LibraryIntakeStageId, PipelineReferenceStages.MetadataProjectionStageId },
        JobParams: JsonDocument.Parse("{\"itemCount\":10}").RootElement));

    var echoSubtaskId = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE stage_id = 'library_intake';");
    var dependentSubtaskId = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE stage_id = 'metadata_projection';");
    Require(Scalar<int>(database.Path, "SELECT total_items FROM jobs WHERE id = 'job_metadata_projection_seed';") == 10, "Job total_items should count source items once.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_metadata_projection_seed';") == 10, "Only the root stage should get item rows at creation.");
    Require(Scalar<int>(database.Path, $"SELECT ready_items FROM job_subtasks WHERE id = '{echoSubtaskId}';") == 10, "Entry-point subtask should have ready item counts.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = '{echoSubtaskId}' AND state = 'ready';") == 10, "Entry-point item aggregate should match ready_items.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = '{echoSubtaskId}' AND id = '{echoSubtaskId}:' || item_index;") == 10, "Seed item ids should derive from the subtask id and the item index.");
    Require(Scalar<int>(database.Path, $"SELECT MAX(item_index) FROM job_subtask_items WHERE subtask_id = '{echoSubtaskId}';") == 9, "Seed item indexes should run from 0 to n-1.");
    Require(Scalar<int>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = '{dependentSubtaskId}';") == 0, "Dependent subtasks should start without item rows.");
    Require(Scalar<int>(database.Path, $"SELECT total_items + ready_items + blocked_items FROM job_subtasks WHERE id = '{dependentSubtaskId}';") == 0, "Dependent subtasks should start with zero counts.");
    Require(Scalar<string>(database.Path, $"SELECT blocked_reasons FROM job_subtasks WHERE id = '{dependentSubtaskId}';") == "{}", "Dependent subtasks should start without blocked reasons.");
  }

  private static void DiscoversGenerateThumbnailsAndBlocksUntilVirtualMediaExists()
  {
    using var database = CreateDatabase();
    using var sourceRoot = CreateRoot();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_generate_thumbnails_seed"));

    service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Generate Thumbnails readiness",
        new[]
        {
          PipelineReferenceStages.DiscoveryStageId,
          PipelineReferenceStages.MetadataExtractionStageId,
          PipelineReferenceStages.ResolveMetadataStageId,
          PipelineReferenceStages.GenerateThumbnailsStageId,
        },
        JobParams: JobParams(new[] { sourceRoot.Path })));

    var thumbnailSubtaskId = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE stage_id = 'generate_thumbnails';");
    Require(Scalar<string>(database.Path, "SELECT display_name FROM job_subtasks WHERE id = '" + thumbnailSubtaskId + "';") == "Generate Thumbnails", "Job creation should discover Generate Thumbnails from the stage registry.");
    Require(Scalar<string>(database.Path, "SELECT execution_class FROM job_subtasks WHERE id = '" + thumbnailSubtaskId + "';") == "streaming-item-worker", "Generate Thumbnails should persist as a streaming item worker.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_generate_thumbnails_seed';") == 0, "A discovery-backed Generate Thumbnails import should not pre-seed items before library materialization.");
  }

  private static void CreatesDiscoveryImportWithoutPreseededItems()
  {
    using var database = CreateDatabase();
    using var sourceRoot = CreateRoot();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_discovery_seed"));

    service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Discovery import",
        new[] { PipelineReferenceStages.DiscoveryStageId },
        JobParams: JobParams(new[] { sourceRoot.Path })));

    var subtaskId = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE stage_id = 'discovery';");
    Require(Scalar<int>(database.Path, "SELECT total_items FROM jobs WHERE id = 'job_discovery_seed';") == 0, "Discovery imports should start with unknown total_items.");
    Require(Scalar<int>(database.Path, $"SELECT total_items FROM job_subtasks WHERE id = '{subtaskId}';") == 0, "Discovery subtask should start with unknown total_items.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_discovery_seed';") == 0, "Discovery imports should not seed item rows before the scan.");
    Require(Scalar<string>(database.Path, "SELECT json_extract(job_params, '$.sourceFolders[0]') FROM jobs WHERE id = 'job_discovery_seed';") == sourceRoot.Path, "The job should keep the selected folder string.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_source_folders WHERE job_id = 'job_discovery_seed';") == 0, "Selected folders become the job's source folders when its scan starts, not at job creation.");
  }

  private static void AcceptsDuplicateAndOverlappingDiscoverySourceFolders()
  {
    using var database = CreateDatabase();
    using var sourceRoot = CreateRoot();
    var child = Directory.CreateDirectory(Path.Combine(sourceRoot.Path, "child")).FullName;
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_duplicate_sources"));

    service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Duplicate source folders",
        new[] { PipelineReferenceStages.DiscoveryStageId },
        JobParams: JobParams(new[] { sourceRoot.Path, sourceRoot.Path, child })));

    var selected = QueryAll(database.Path, "SELECT value FROM jobs, json_each(jobs.job_params, '$.sourceFolders') WHERE jobs.id = 'job_duplicate_sources' ORDER BY json_each.key;");
    Require(selected.Count == 3, "Duplicate and parent-child selected folders should all be kept.");
    Require(selected[0].GetString(0) == sourceRoot.Path && selected[1].GetString(0) == sourceRoot.Path, "Duplicate selections should be kept in selection order.");
    Require(selected[2].GetString(0) == child, "Parent-child overlaps should keep the child selection.");
  }

  private static void SupportsExplicitSeedItemsForImportAndEnrichmentShapes()
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry(), jobIdFactory: Ids("job_import_paths", "job_enrichment_virtual"));

    service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Import explicit paths",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        SeedItems: new[]
        {
                new PipelineSeedItem(FilePath: "/photos/a.jpg"),
                new PipelineSeedItem(FilePath: "/photos/b.jpg"),
        }));
    service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Enrichment,
        "Enrichment explicit IDs",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        SeedItems: new[]
        {
                new PipelineSeedItem(MinnexItemId: "media_a"),
                new PipelineSeedItem(MinnexItemId: "media_b"),
                new PipelineSeedItem(MinnexItemId: "media_c"),
        }));

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_import_paths' AND file_path IS NOT NULL AND minnex_item_id IS NULL;") == 2, "Import-shaped requests should seed source file paths.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_enrichment_virtual' AND minnex_item_id IS NOT NULL AND file_path IS NULL;") == 3, "Enrichment-shaped requests should seed target item IDs.");
  }

  private static void RejectsDiscoveryImportWithoutSourceFolders()
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry());

    var exception = RequireThrows<PipelineJobCreationException>(() => service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Discovery without source folders",
        new[] { PipelineReferenceStages.DiscoveryStageId },
        JobParams: JsonDocument.Parse("{}").RootElement)), "Discovery imports without source folders should fail fast.");

    Require(exception.Code == PipelineErrorCode.ValidationError, "Missing Discovery source folders should be a validation error.");
    Require(exception.Rule == "missing_source_folders", "Missing Discovery source folders should use the stable missing_source_folders rule.");
    Require(NoJobsOrSubtasks(database.Path), "Source-folder validation failures should not leave partial rows.");

    var seeded = RequireThrows<PipelineJobCreationException>(() => service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Discovery with seed items",
        new[] { PipelineReferenceStages.DiscoveryStageId },
        JobParams: JsonDocument.Parse("{}").RootElement,
        SeedItems: new[] { new PipelineSeedItem(FilePath: "/photos/a.jpg") })), "Discovery imports with seed items should fail fast.");
    Require(seeded.Code == PipelineErrorCode.ValidationError && seeded.Rule == "seed_items_with_generator", "Seed items for a generator import should use the stable seed_items_with_generator rule.");
  }

  private static void RejectsDiscoveryImportWithMalformedSourceFolders()
  {
    using var sourceRoot = CreateRoot();
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry());

    var exception = RequireThrows<PipelineJobCreationException>(() => service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Discovery with malformed source folders",
        new[] { PipelineReferenceStages.DiscoveryStageId },
        JobParams: JobParams(new[] { sourceRoot.Path, string.Empty }))), "Discovery imports with malformed source folder entries should fail fast.");

    Require(exception.Code == PipelineErrorCode.ValidationError, "Malformed Discovery source folders should be a validation error.");
    Require(exception.Rule == "missing_source_folders", "Malformed Discovery source folders should use the stable missing_source_folders rule.");
    Require(NoJobsOrSubtasks(database.Path), "Malformed source-folder validation failures should not leave partial rows.");
  }

  private static void RejectsDiscoveryImportWithInvalidSourceFolderPaths()
  {
    using var fileRoot = CreateRoot();
    var filePath = Path.Combine(fileRoot.Path, "not-a-folder.jpg");
    File.WriteAllText(filePath, "media");

    AssertDiscoverySourceFolderError("relative/photos", "invalid_source_folder");
    AssertDiscoverySourceFolderError(Path.Combine(fileRoot.Path, "missing"), "source_folder_not_found");
    AssertDiscoverySourceFolderError(filePath, "non_folder_path");
  }

  private static void RejectsDiscoveryImportWithMalformedImportOptions()
  {
    using var sourceRoot = CreateRoot();
    AssertDiscoveryJobParamsError(JsonDocument.Parse(JsonSerializer.Serialize(new
    {
      sourceFolders = new[] { sourceRoot.Path },
      scanOptions = new { followSymlinks = "yes" },
    })).RootElement, "invalid_scan_options");
    AssertDiscoveryJobParamsError(JsonDocument.Parse(JsonSerializer.Serialize(new
    {
      sourceFolders = new[] { sourceRoot.Path },
      fileFilters = new { minSize = -1 },
    })).RootElement, "invalid_file_filters");
  }

  private static void RejectsUnknownStage()
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry());

    var exception = RequireThrows<PipelineJobCreationException>(() => service.Create(Request(PipelineJobType.Import, "Unknown", new StageId("unknown_stage"))), "Unknown stages should fail job creation.");
    Require(exception.Code == PipelineErrorCode.NotFound, "Unknown stages should return a NOT_FOUND domain error.");
    Require(exception.Rule == "stage_not_found", "Unknown stages should preserve the registry rule.");
    Require(NoJobsOrSubtasks(database.Path), "Unknown stage failures should not leave partial rows.");
  }

  private static void RejectsUnknownParallelismProfile()
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry());

    var exception = RequireThrows<PipelineJobCreationException>(() => service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Unknown profile",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        Profile: "turbo")), "Unknown profiles should fail job creation with a domain validation error.");

    Require(exception.Code == PipelineErrorCode.ValidationError, "Unknown profiles should return validation errors.");
    Require(exception.Rule == "invalid_profile", "Unknown profiles should use the stable invalid_profile rule.");
    Require(NoJobsOrSubtasks(database.Path), "Unknown profile failures should not leave partial rows.");
  }

  private static void RejectsNoStages()
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry());

    var exception = RequireThrows<PipelineJobCreationException>(() => service.Create(Request(PipelineJobType.Import, "No stages")), "Empty stage lists should fail job creation.");
    Require(exception.Code == PipelineErrorCode.ValidationError, "No-stage jobs should return validation errors.");
    Require(exception.Rule == "no_enabled_stages", "No-stage jobs should preserve the DAG resolver rule.");
    Require(NoJobsOrSubtasks(database.Path), "No-stage failures should not leave partial rows.");
  }

  private static void RejectsUnknownGateWithoutPartialRows()
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry());

    var exception = RequireThrows<PipelineJobCreationException>(() => service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Unknown gate",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        new[] { new FieldName("library_item") })), "Unknown enabled gates should fail job creation.");

    Require(exception.Code == PipelineErrorCode.ValidationError, "Unknown gates should return validation errors.");
    Require(exception.Rule == "unknown_optional_gate", "Unknown gates should preserve the DAG resolver rule.");
    Require(exception.FieldName?.Value == "library_item", "Unknown gate errors should identify the gate field.");
    Require(NoJobsOrSubtasks(database.Path), "Unknown gate failures should not leave partial rows.");
  }

  private static void RejectsInvalidGateCycle()
  {
    using var database = CreateDatabase();
    var registry = new InMemoryStageRegistry(new[]
    {
            Stage("stage_a", produces: new[] { "field_a" }, optionalGates: new[] { "field_b" }),
            Stage("stage_b", produces: new[] { "field_b" }, optionalGates: new[] { "field_a" }),
        });
    var service = CreateService(database.Path, registry);

    var exception = RequireThrows<PipelineJobCreationException>(() => service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Enrichment,
        "Gate cycle",
        new[] { new StageId("stage_a"), new StageId("stage_b") },
        new[] { new FieldName("field_a"), new FieldName("field_b") })), "Enabled gates that make an impossible DAG should fail.");

    Require(exception.Code == PipelineErrorCode.ValidationError, "Invalid gate cycles should preserve the DAG resolver validation error.");
    Require(exception.Rule == "cycle_detected", "Invalid gate cycles should preserve the DAG cycle rule.");
    Require(NoJobsOrSubtasks(database.Path), "Invalid gate/cycle failures should not leave partial rows.");
  }

  private static void RejectsInvalidRerunSource()
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry());

    var exception = RequireThrows<PipelineJobCreationException>(() => service.Create(Request(
        PipelineJobType.Rerun,
        "Missing source",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        sourceJobId: "missing_job",
        rerunScope: RerunScope.Failed)), "Reruns should reject missing source jobs.");

    Require(exception.Code == PipelineErrorCode.NotFound, "Invalid rerun references should return NOT_FOUND.");
    Require(exception.Rule == "rerun_source_not_found", "Invalid rerun references should use a stable rule.");
    Require(NoJobsOrSubtasks(database.Path), "Invalid rerun failures should not leave partial rows.");
  }

  private static void RollsBackWhenSubtaskPersistenceFails()
  {
    using var database = CreateDatabase();
    var service = CreateService(
        database.Path,
        PipelineReferenceStages.CreateRegistry(),
        jobIdFactory: Ids("job_rollback"),
        subtaskIdFactory: (_, _) => "duplicate_subtask");

    var exception = RequireThrows<PipelineJobCreationException>(() => service.Create(Request(
        PipelineJobType.Import,
        "Rollback",
        PipelineReferenceStages.LibraryIntakeStageId,
        PipelineReferenceStages.MetadataProjectionStageId)), "Subtask persistence failures should surface as domain errors.");

    Require(exception.Code == PipelineErrorCode.Conflict, "Persistence failures should return conflict errors.");
    Require(exception.Rule == "job_persistence_failed", "Persistence failures should use a stable rule.");
    Require(NoJobsOrSubtasks(database.Path), "A failure after inserting the job must roll back the whole execution plan.");
  }

  private static void RollsBackWhenItemSeedingFails()
  {
    using var database = CreateDatabase();
    var service = CreateService(
        database.Path,
        PipelineReferenceStages.CreateRegistry(),
        jobIdFactory: Ids("job_item_rollback"),
        itemIdFactory: (_, _, _) => "duplicate_item");

    var exception = RequireThrows<PipelineJobCreationException>(() => service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Rollback item seeding",
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        JobParams: JsonDocument.Parse("{\"itemCount\":2}").RootElement)), "Item seeding failures should surface as domain errors.");

    Require(exception.Code == PipelineErrorCode.Conflict, "Item persistence failures should return conflict errors.");
    Require(exception.Rule == "job_persistence_failed", "Item persistence failures should use a stable rule.");
    Require(NoJobsSubtasksOrItems(database.Path), "A failure while seeding items must roll back jobs, subtasks, and item rows.");
  }

  /// <summary>
  /// A job whose seed rows take more than one transaction is 'creating' until its last rows are
  /// written. When a later transaction throws, the job and its subtasks fail instead of staying
  /// 'creating', and the error surfaces.
  /// </summary>
  private static void FailsAChunkedCreationThatThrowsAfterItsFirstTransaction()
  {
    using var database = CreateDatabase();
    var service = CreateService(
        database.Path,
        PipelineReferenceStages.CreateRegistry(),
        jobIdFactory: Ids("job_chunked", "job_chunked_failure"),
        itemIdFactory: (jobId, subtaskId, itemIndex) => jobId == "job_chunked_failure" && itemIndex == 5_000
            ? throw new FormatException("The seed row id could not be made.")
            : $"{subtaskId}:{itemIndex}");
    PipelineJobCreationRequest ChunkedRequest(string name) => new(
        PipelineJobType.Import,
        name,
        new[] { PipelineReferenceStages.LibraryIntakeStageId },
        JobParams: JsonDocument.Parse("{\"itemCount\":5001}").RootElement);

    var created = service.Create(ChunkedRequest("Chunked"));
    var exception = RequireThrows<FormatException>(() => service.Create(ChunkedRequest("Chunked failure")), "A failure after the first creation transaction should surface.");

    Require(created.State == JobState.Pending && Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_chunked';") == "pending", "A job created in two transactions should end pending.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_chunked';") == 5_001, "Every seed row should be written.");
    Require(exception.Message == "The seed row id could not be made.", "The original failure should surface unchanged.");
    Require(Scalar<string>(database.Path, "SELECT state FROM jobs WHERE id = 'job_chunked_failure';") == "failed", "A job whose creation failed after its first transaction should fail, not stay 'creating'.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE job_id = 'job_chunked_failure' AND state <> 'failed';") == 0, "Its subtasks should fail.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_events WHERE job_id = 'job_chunked_failure' AND event_type = 'error';") == 1, "Its failed creation should be recorded as one error event.");
  }

  private static void KeepsPersistedDagStableAfterRegistryChanges()
  {
    using var database = CreateDatabase();
    var registry = PipelineReferenceStages.CreateRegistry();
    var service = CreateService(database.Path, registry, jobIdFactory: Ids("job_stable"));

    service.Create(Request(PipelineJobType.Import, "Stable DAG", PipelineReferenceStages.LibraryIntakeStageId));
    var before = Scalar<string>(database.Path, "SELECT resolved_dag FROM jobs WHERE id = 'job_stable';");
    registry.Register(Stage("later_stage", produces: new[] { "later_output" }));
    registry.Validate();
    var after = Scalar<string>(database.Path, "SELECT resolved_dag FROM jobs WHERE id = 'job_stable';");

    Require(before == after, "Persisted DAG snapshots must not change when the live registry changes later.");
    using var dag = JsonDocument.Parse(after);
    Require(dag.RootElement.GetProperty("nodes").GetArrayLength() == 1, "Persisted DAG should still contain only the originally enabled stage.");
  }

  private static void RecordsCreationBaselineForFiveStagePlan()
  {
    using var database = CreateDatabase();
    var stages = Enumerable.Range(1, 5)
        .Select(index => Stage($"stage_{index}", requires: index == 1 ? null : new[] { $"field_{index - 1}" }, produces: new[] { $"field_{index}" }))
        .ToArray();
    var service = CreateService(database.Path, new InMemoryStageRegistry(stages));
    var stopwatch = Stopwatch.StartNew();

    service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "100 item baseline",
        stages.Select(stage => stage.StageId).ToArray(),
        JobParams: JsonDocument.Parse("{\"itemCount\":100}").RootElement));
    stopwatch.Stop();

    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtasks;") == 5, "Five-stage baseline should create five subtasks.");
    var baselineMilliseconds = stopwatch.Elapsed.TotalMilliseconds;
    Require(double.IsFinite(baselineMilliseconds) && baselineMilliseconds >= 0.0, "Job creation baseline timing should be measured for performance tracking.");
  }

  private static PipelineJobCreationRequest Request(PipelineJobType type, string name, params StageId[] stages) =>
      Request(type, name, (IReadOnlyList<StageId>)stages);

  private static PipelineJobCreationRequest Request(
      PipelineJobType type,
      string name,
      IReadOnlyList<StageId> stages,
      string? sourceJobId = null,
      RerunScope? rerunScope = null) =>
      new(type, name, stages, SourceJobId: sourceJobId, RerunScope: rerunScope);

  private static PipelineJobCreationService CreateService(
      string databasePath,
      IStageRegistry registry,
      Func<string>? jobIdFactory = null,
      Func<string, StageId, string>? subtaskIdFactory = null,
      Func<string, string, int, string>? itemIdFactory = null,
      PipelineParallelismProfileResolver? parallelismProfileResolver = null) =>
      new(
          databasePath,
          registry,
          () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
          jobIdFactory,
          subtaskIdFactory,
          itemIdFactory,
          parallelismProfileResolver: parallelismProfileResolver);

  private static JsonElement JobParams(IReadOnlyList<string> sourceFolders)
  {
    using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
    {
      sourceFolders,
      fileFilters = new
      {
        minSize = 0,
        maxSize = (int?)null,
        excludePatterns = new[] { "Thumbs.db" },
      },
      scanOptions = new
      {
        followSymlinks = true,
        includeHidden = false,
      },
    }));
    return document.RootElement.Clone();
  }

  private static void AssertDiscoverySourceFolderError(string sourceFolder, string rule)
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry());

    var exception = RequireThrows<PipelineJobCreationException>(() => service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        $"Invalid source {rule}",
        new[] { PipelineReferenceStages.DiscoveryStageId },
        JobParams: JobParams(new[] { sourceFolder }))), $"Discovery imports should reject source folders with {rule}.");

    Require(exception.Code == PipelineErrorCode.ValidationError, "Invalid source folders should be validation errors.");
    Require(exception.Rule == rule, $"Invalid source folders should use the stable {rule} rule.");
    Require(NoJobCreationRows(database.Path), "Invalid source-folder validation failures should not leave partial job, source path, or discovery rows.");
  }

  private static void AssertDiscoveryJobParamsError(JsonElement jobParams, string rule)
  {
    using var database = CreateDatabase();
    var service = CreateService(database.Path, PipelineReferenceStages.CreateRegistry());

    var exception = RequireThrows<PipelineJobCreationException>(() => service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        $"Invalid params {rule}",
        new[] { PipelineReferenceStages.DiscoveryStageId },
        JobParams: jobParams)), $"Discovery imports should reject malformed import options with {rule}.");

    Require(exception.Code == PipelineErrorCode.ValidationError, "Malformed import options should be validation errors.");
    Require(exception.Rule == rule, $"Malformed import options should use the stable {rule} rule.");
    Require(NoJobCreationRows(database.Path), "Malformed import option validation failures should not leave partial job, source path, or discovery rows.");
  }

  private static Func<string> Ids(params string[] ids)
  {
    var queue = new Queue<string>(ids);
    return () => queue.Dequeue();
  }

  private static StageContract Stage(
      string stageId,
      IReadOnlyList<string>? requires = null,
      IReadOnlyList<string>? produces = null,
      IReadOnlyList<string>? optionalGates = null) =>
      new(
          new StageId(stageId),
          (requires ?? Array.Empty<string>()).Select(field => new FieldName(field)).ToArray(),
          (produces ?? new[] { $"{stageId}_output" }).Select(field => new FieldName(field)).ToArray(),
          Array.Empty<FieldName>(),
          (optionalGates ?? Array.Empty<string>()).Select(field => new FieldName(field)).ToArray(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          stageId.Replace('_', ' '),
          $"Test-only job creation fixture for {stageId}.",
          StageCategory.Core,
          EstimatedCostPerItem: 1,
          Retryable: true,
          Idempotent: true);

  private static TestDatabase CreateDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "job-creation-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "minnex-job-creation.sqlite");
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

  private static bool NoJobsOrSubtasks(string databasePath) =>
      Scalar<int>(databasePath, "SELECT COUNT(*) FROM jobs;") == 0
      && Scalar<int>(databasePath, "SELECT COUNT(*) FROM job_subtasks;") == 0;

  private static bool NoJobsSubtasksOrItems(string databasePath) =>
      NoJobsOrSubtasks(databasePath)
      && Scalar<int>(databasePath, "SELECT COUNT(*) FROM job_subtask_items;") == 0;

  private static bool NoJobCreationRows(string databasePath) =>
      NoJobsSubtasksOrItems(databasePath)
      && Scalar<int>(databasePath, "SELECT COUNT(*) FROM job_source_folders;") == 0
      && Scalar<int>(databasePath, "SELECT COUNT(*) FROM discovered_files;") == 0;

  private static TestRoot CreateRoot()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "job-creation-source-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    return new TestRoot(root);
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

  private static void Execute(string databasePath, string sql)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  private static void MarkJobCompleted(string databasePath, string jobId)
  {
    Execute(databasePath, $"UPDATE job_subtask_items SET state = 'completed', completed_at = '2026-01-01T00:00:01.000Z' WHERE job_id = '{jobId}';");
    Execute(databasePath, $"UPDATE job_subtasks SET state = 'completed', ready_items = 0, queued_items = 0, active_items = 0, completed_items = total_items, completed_at = '2026-01-01T00:00:01.000Z' WHERE job_id = '{jobId}';");
    Execute(databasePath, $"UPDATE jobs SET state = 'completed', completed_items = total_items, completed_at = '2026-01-01T00:00:01.000Z' WHERE id = '{jobId}';");
  }

  private static SqliteDataReader QuerySingle(string databasePath, string sql)
  {
    var connection = OpenReadConnection(databasePath);
    var command = connection.CreateCommand();
    command.CommandText = sql;
    var reader = command.ExecuteReader(System.Data.CommandBehavior.CloseConnection);
    Require(reader.Read(), $"Expected one row for query: {sql}");
    return reader;
  }

  private static List<RowSnapshot> QueryAll(string databasePath, string sql)
  {
    using var connection = OpenReadConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    var rows = new List<RowSnapshot>();
    while (reader.Read())
    {
      rows.Add(new RowSnapshot(Enumerable.Range(0, reader.FieldCount)
          .Select(index => Convert.ToString(reader.GetValue(index), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty)
          .ToArray()));
    }

    return rows;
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

  private static string[] JsonArray(string json)
  {
    using var document = JsonDocument.Parse(json);
    return document.RootElement.EnumerateArray().Select(element => element.GetString() ?? string.Empty).ToArray();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static TException RequireThrows<TException>(Action action, string message) where TException : Exception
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

  private sealed record TestDatabase(string Root, string Path) : IDisposable
  {
    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Root);
  }

  private sealed record TestRoot(string Path) : IDisposable
  {
    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Path);
  }

  private sealed record RowSnapshot(string[] Values)
  {
    public string GetString(int ordinal) => Values[ordinal];

    public int GetInt32(int ordinal) => int.Parse(Values[ordinal], System.Globalization.CultureInfo.InvariantCulture);
  }

  private sealed class StubHardwareFactsProvider : IPipelineHardwareFactsProvider
  {
    private readonly PipelineHardwareFacts facts;

    public StubHardwareFactsProvider(PipelineHardwareFacts facts)
    {
      this.facts = facts;
    }

    public PipelineHardwareFacts Detect() => facts;
  }
}
