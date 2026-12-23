using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// The order of the steps: steps that can run at the same time, one column of the pipeline, start in
/// the order of their priorities, never by their names, and the order a job carries (its peer priority overrides)
/// changes that order. The library's step order goes into every new job that brings no order of its own, and a job
/// keeps its order while it runs. The model lane runs a job's model work in the job's order too.
/// </summary>
internal static class StepOrderTests
{
  private static readonly DateTimeOffset Start = new(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);

  /// <summary>
  /// Three steps of one column whose priorities run against their names' order, with room for one of them at a time:
  /// whole-library steps with one turn, and steps that work photo by photo with one slot. They start best priority
  /// first; a job that carries its own order starts them in that order.
  /// </summary>
  public static void StepsThatCanRunAtTheSameTimeStartInTheirPriorityOrder()
  {
    foreach (var executionClass in new[] { PipelineExecutionClass.ConvergenceSweep, PipelineExecutionClass.StreamingItemWorker })
    {
      var steps = new[] { Step("people", 30, executionClass), Step("stacks", 20, executionClass), Step("trips", 10, executionClass) };
      var kind = executionClass == PipelineExecutionClass.ConvergenceSweep ? "whole-library steps" : "photo-by-photo steps";
      RequireStartOrder(steps, null, new[] { "trips", "stacks", "people" }, $"Step order: {kind} of one column start in the order of their priorities (trips 10, stacks 20, people 30), not by name");
      RequireStartOrder(
          steps,
          new Dictionary<StageId, int> { [new StageId("stacks")] = 1, [new StageId("people")] = 2, [new StageId("trips")] = 3 },
          new[] { "stacks", "people", "trips" },
          $"Step order: a job's own order (stacks 1, people 2, trips 3) decides the order its {kind} of one column start in");
    }
  }

  /// <summary>
  /// Two model steps of one job wait for the model lane while it is busy. Standing in the standard order, image
  /// embeddings (30) run before the sensitivity detector (31). A later job on the same model runtime that puts the sensitivity
  /// detector first gets its work run first: the lane takes each job's order, not the steps' standard priorities and
  /// not the order of the first job that used the models. The work runs on the machine's batch device, so on a graphics
  /// adapter both steps go through the row batchers that every caller of a model shares for the life of the engine.
  /// </summary>
  public static async Task TheModelLaneRunsAJobsModelWorkInTheJobsOrderAsync()
  {
    var registry = ModelTestSupport.LocalModels();
    Require(
        registry is not null && registry.Status(ModelCatalog.SensitivityDetectorId).State != ModelInstallState.NotInstalled,
        $"Step order: the model lane test needs the image model and the sensitivity detector under {PackStoreRoot.Resolve()}.");

    // One worker on each lane, so one long run holds the lane the work runs on.
    string? Setting(string name) => name switch
    {
      ModelRuntimeOptions.CpuWorkersEnvironmentName => "1",
      ModelRuntimeOptions.GpuWorkersEnvironmentName => "1",
      _ => Environment.GetEnvironmentVariable(name),
    };
    using var runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment(Setting), registry);
    var standard = await FirstModelStepAsync(runtime, null);
    Require(standard == AiStages.EmbedImageStageId.Value, $"Step order: in the standard order the image embeddings (30) run before the sensitivity detector (31); the lane ran {standard} first.");
    var reordered = await FirstModelStepAsync(runtime, new Dictionary<StageId, int> { [AiStages.DetectSensitivityStageId] = 5, [AiStages.EmbedImageStageId] = 50 });
    Require(
        reordered == AiStages.DetectSensitivityStageId.Value,
        $"Step order: the model lane runs a later job's model work in that job's order (detect_sensitivity 5 before embed_image 50) on {runtime.DeviceFor(VisionModelPath(registry!)).Key}; it ran {reordered} first, in the order of the job before it.");
  }

  /// <summary>
  /// Runs a job of the two model steps over one photo, so each step asks the lane once, while one long run holds the
  /// lane the image model runs on; returns the step whose work the lane runs once that run ended.
  /// </summary>
  private static async Task<string> FirstModelStepAsync(ModelRuntime runtime, IReadOnlyDictionary<StageId, int>? order)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var ai = AiFastPath.Create(database.Path, runtime, () => null);
    var tiers = Path.Combine(database.Root, "tiers");
    var photos = new[] { "photo" };
    AiTestSupport.AddItem(database.Path, database.Root, photos[0], AiTestSupport.WriteTier(tiers, "photo.jpg", 320, 240));

    var job = new PipelineJobCreationService(database.Path, PipelineReferenceStages.CreateProductionRegistry(), () => Start).Create(new PipelineJobCreationRequest(
        PipelineJobType.Enrichment,
        "Reading 1 photo again",
        new[] { AiStages.EmbedImageStageId, AiStages.DetectSensitivityStageId },
        SeedItems: photos.Select(photo => new PipelineSeedItem(MinnexItemId: photo)).ToArray(),
        PeerPriorityOverrides: order));
    var scheduler = new PipelineSchedulerService(database.Path, new PipelineSchedulerOptions(8), executorRegistry: new StageExecutorRegistry(ai.StageExecutors));

    var visionModel = VisionModelPath(runtime.Registry);
    var device = runtime.DeviceFor(visionModel).Key;
    ModelLaneStatus Lane() => runtime.Status().Lanes.First(lane => lane.Device == device);
    using var release = new ManualResetEventSlim();
    var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var hold = runtime.RunAsync(visionModel, ModelWorkPriority.Background("hold", 0), (_, _) =>
    {
      holding.SetResult();
      release.Wait();
      return 0;
    });
    await holding.Task.WaitAsync(TimeSpan.FromMinutes(2));
    var run = Task.Run(scheduler.Tick);
    try
    {
      var clock = Stopwatch.StartNew();
      while (Lane().PendingBackground < 2)
      {
        Require(clock.Elapsed < TimeSpan.FromMinutes(2) && !run.IsCompleted, $"Step order: both model steps of the job wait for the {device} lane; {Lane().PendingBackground} waits ({(run.IsFaulted ? run.Exception!.GetBaseException().Message : "the job runs")}).");
        await Task.Delay(10);
      }
    }
    finally
    {
      release.Set();
    }

    await hold;
    string? first = null;
    var watch = Stopwatch.StartNew();
    while (first is null && !run.IsCompleted && watch.Elapsed < TimeSpan.FromMinutes(2))
    {
      if (Lane().RunningBackground is { } running && running != "hold")
      {
        first = running;
      }
    }

    await run.WaitAsync(TimeSpan.FromMinutes(5));
    Require(first is not null, "Step order: the model lane ran the job's work.");
    Require(
        AiTestSupport.Scalar<long>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = $job AND state = 'completed';", ("$job", job.JobId)) == photos.Length * 2,
        "Step order: both model steps read every photo of the job.");
    return first!;
  }

  private static string VisionModelPath(ModelRegistry registry) => SiglipModel.Load(registry.Verify(ModelCatalog.SiglipBaseId)).VisionModelPath;

  /// <summary>
  /// The library's step order goes into every new job that brings no order of its own, as the job's peer priority
  /// overrides, and the job keeps it while it runs: a later change of the order is for the jobs made after it. The
  /// setting has history and undo, keeps only ids of the engine's steps, each once, and slots a step it does not name by
  /// its standard priority. A job's own order wins.
  /// </summary>
  public static void EveryNewJobTakesTheLibrarysStepOrder()
  {
    using var library = new IntentTestLibrary();
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var clock = Start;
    var made = 0;
    var creation = new PipelineJobCreationService(library.Path, registry, () => clock = clock.AddSeconds(1), () => $"job_{++made}");
    var steps = new[] { AiStages.ReadTextStageId, AiStages.EmbedImageStageId, CaptureStageContracts.AnalyzeColorStageId, AiStages.DetectSensitivityStageId };
    string Create(IReadOnlyDictionary<StageId, int>? order = null) => creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Enrichment,
        "Reading 2 photos again",
        steps,
        SeedItems: new[] { new PipelineSeedItem(MinnexItemId: "minnex_item_a"), new PipelineSeedItem(MinnexItemId: "minnex_item_b") },
        PeerPriorityOverrides: order)).JobId;
    string Order(string jobId) => string.Join(", ", ResolvedOrder(library.Path, jobId));

    var standard = Create();
    Require(
        StoredOverrides(library.Path, standard) is null && Order(standard) == "analyze_color, embed_image, detect_sensitivity, read_text",
        $"Step order: without an order of the library's own a job keeps the standard priorities and carries no order; got {Order(standard)}.");

    library.Fails("settings.set", new { key = IntentSettings.StageOrder, value = "embed_image" }, null, "payload.value", surface: "settings");
    library.Fails("settings.set", new { key = IntentSettings.StageOrder, value = new[] { "Embed image" } }, null, "payload.value", surface: "settings");
    var first = library.Run("settings.set", new { key = IntentSettings.StageOrder, value = new[] { "detect_sensitivity", "gone_step", "embed_image", "detect_sensitivity" } }, surface: "settings");
    Require(
        library.Scalar<string>("SELECT value FROM library_settings WHERE key = $key;", ("$key", IntentSettings.StageOrder)) == "[\"detect_sensitivity\",\"embed_image\"]",
        "Step order: the setting keeps the ids of the engine's steps, each once, in the order given.");
    string Name(StageId stageId) => registry.GetStage(stageId).DisplayName;
    string Label(string? changeSetId) => library.Scalar<string>("SELECT label FROM intent_change_sets WHERE id = $id;", ("$id", changeSetId));
    Require(
        Label(first.ChangeSetId) == $"Step order: {Name(AiStages.DetectSensitivityStageId)}, {Name(AiStages.EmbedImageStageId)}",
        $"Step order: the history names the steps of the order by their names, not their ids; got {Label(first.ChangeSetId)}.");

    var ordered = Create();
    var overrides = StoredOverrides(library.Path, ordered);
    Require(
        Order(ordered) == "analyze_color, detect_sensitivity, embed_image, read_text",
        $"Step order: a new job takes the library's order, and a step the order does not name is slotted in by its standard priority (analyze_color 30 before detect_sensitivity 31, read_text 45 after embed_image); got {Order(ordered)}.");
    Require(
        overrides is not null && overrides.Keys.Order(StringComparer.Ordinal).SequenceEqual(steps.Select(step => step.Value).Order(StringComparer.Ordinal))
            && ResolvedPriorities(library.Path, ordered).All(node => overrides[node.Key] == node.Value),
        "Step order: the job carries the order as the priorities of its own steps, the ones its resolved DAG runs by.");
    var own = Create(new Dictionary<StageId, int> { [AiStages.ReadTextStageId] = 1 });
    Require(
        StoredOverrides(library.Path, own) is { Count: 1 } ownOverrides && ownOverrides["read_text"] == 1 && Order(own) == "read_text, analyze_color, embed_image, detect_sensitivity",
        $"Step order: a job's own order wins over the library's; got {Order(own)}.");

    var second = library.Run("settings.set", new { key = IntentSettings.StageOrder, value = new[] { "read_text", "embed_image", "detect_sensitivity", "analyze_color" } }, surface: "settings");
    Require(
        Label(second.ChangeSetId) == $"Step order: {Name(AiStages.ReadTextStageId)}, {Name(AiStages.EmbedImageStageId)}, {Name(AiStages.DetectSensitivityStageId)} and 1 more",
        $"Step order: the history names the first steps of a longer order and counts the rest; got {Label(second.ChangeSetId)}.");
    var later = Create();
    Require(Order(later) == "read_text, embed_image, detect_sensitivity, analyze_color", $"Step order: a job made after the order changed takes the new order; got {Order(later)}.");
    Require(
        StoredOverrides(library.Path, ordered) is { } kept && kept.SequenceEqual(overrides!) && Order(ordered) == "analyze_color, detect_sensitivity, embed_image, read_text",
        "Step order: a job made before the order changed keeps the order it was made with.");
    foreach (var other in new[] { standard, own, later })
    {
      AiTestSupport.Execute(library.Path, "UPDATE jobs SET state = 'cancelled' WHERE id = $job;", ("$job", other));
    }

    var started = StartOrder(library.Path, steps.Length);
    Require(
        string.Join(", ", started) == "analyze_color, detect_sensitivity, embed_image, read_text",
        $"Step order: the scheduler starts a running job's steps in the order the job was made with, not in the library's later order; got {string.Join(", ", started)}.");

    library.Run("undo", new { changeSetId = second.ChangeSetId }, surface: "settings");
    var afterUndo = Create();
    Require(
        Order(afterUndo) == "analyze_color, detect_sensitivity, embed_image, read_text",
        $"Step order: an undone order change gives the next job the order before it; got {Order(afterUndo)}.");
    library.Run("undo", new { changeSetId = first.ChangeSetId }, surface: "settings");
    var standardAgain = Create();
    Require(
        StoredOverrides(library.Path, standardAgain) is null && Order(standardAgain) == Order(standard),
        $"Step order: with the order undone a new job keeps the standard priorities again; got {Order(standardAgain)}.");

    // An order saved by another build may name a step this one does not have: the step is left out.
    AiTestSupport.Execute(
        library.Path,
        "INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ($key, '[\"gone_step\",\"read_text\",\"analyze_color\"]', 'change_other_build', '2026-10-03T12:00:00.000Z');",
        ("$key", IntentSettings.StageOrder));
    var otherBuild = Create();
    Require(
        Order(otherBuild) == "embed_image, detect_sensitivity, read_text, analyze_color" && StoredOverrides(library.Path, otherBuild)!.Keys.All(stageId => steps.Any(step => step.Value == stageId)),
        $"Step order: a step the engine does not have is left out of the order, and the job's steps are slotted by the rest; got {Order(otherBuild)}.");

    // A stored order is read leniently, as another build or host may have written it: an entry that is no step id is
    // left out, and a value that is no list counts as no order. A bad setting never stops a job from being made.
    foreach (var (stored, expected, kind) in new[]
    {
      ("[1,\"read_text\",null,{\"stage\":\"embed_image\"},[\"embed_image\"],\"Read text\",\"analyze_color\"]", "embed_image, detect_sensitivity, read_text, analyze_color", "a list with entries that are no step ids"),
      ("{\"read_text\":1}", Order(standard), "an object"),
      ("\"read_text\"", Order(standard), "a single text"),
    })
    {
      AiTestSupport.Execute(
          library.Path,
          "INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ($key, $value, 'change_other_host', '2026-10-03T12:00:00.000Z');",
          ("$key", IntentSettings.StageOrder),
          ("$value", stored));
      var lenient = Create();
      Require(
          Order(lenient) == expected && (expected != Order(standard) || StoredOverrides(library.Path, lenient) is null),
          $"Step order: a stored order that is {kind} makes jobs in {expected}; got {Order(lenient)}.");
    }
  }

  /// <summary>
  /// A rerun keeps the order of the job it runs again, also after the library's order changed; a rerun of a job that
  /// carried no order takes the library's order, as every new job does.
  /// </summary>
  public static void ARerunKeepsTheOrderOfTheJobItRunsAgain()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var steps = new[] { Step("people", 30, PipelineExecutionClass.StreamingItemWorker), Step("stacks", 20, PipelineExecutionClass.StreamingItemWorker), Step("trips", 10, PipelineExecutionClass.StreamingItemWorker) };
    var registry = new InMemoryStageRegistry(steps);
    var clock = Start;
    var made = 0;
    var creation = new PipelineJobCreationService(database.Path, registry, () => clock = clock.AddSeconds(1), () => $"job_{++made}");
    string Create() => creation.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Photos",
        steps.Select(step => step.StageId).ToArray(),
        SeedItems: new[] { new PipelineSeedItem(MinnexItemId: "minnex_item_a") })).JobId;
    string Order(string jobId) => string.Join(", ", ResolvedOrder(database.Path, jobId));
    void SetOrder(string order) => AiTestSupport.Execute(
        database.Path,
        "INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ($key, $value, 'change_order', '2026-10-03T12:00:00.000Z');",
        ("$key", IntentSettings.StageOrder),
        ("$value", order));

    var standard = Create();
    SetOrder("[\"people\",\"stacks\",\"trips\"]");
    var ordered = Create();
    Require(Order(standard) == "trips, stacks, people" && Order(ordered) == "people, stacks, trips", $"Step order: the jobs stand in the standard order and in the library's; got {Order(standard)} and {Order(ordered)}.");

    SetOrder("[\"stacks\",\"people\",\"trips\"]");
    AiTestSupport.Execute(database.Path, "UPDATE jobs SET state = 'completed' WHERE id IN ($ordered, $standard);", ("$ordered", ordered), ("$standard", standard));
    var reruns = new PipelineRerunService(database.Path, registry, () => clock = clock.AddSeconds(1), () => $"job_{++made}");
    var rerun = reruns.CreateRerun(new PipelineRerunCreationRequest(ordered, RerunScope.All)).JobId;
    Require(
        StoredOverrides(database.Path, rerun) is { } kept && kept.SequenceEqual(StoredOverrides(database.Path, ordered)!) && Order(rerun) == "people, stacks, trips",
        $"Step order: a rerun keeps the order of the job it runs again; got {Order(rerun)}.");
    var rerunOfStandard = reruns.CreateRerun(new PipelineRerunCreationRequest(standard, RerunScope.All)).JobId;
    Require(Order(rerunOfStandard) == "stacks, people, trips", $"Step order: a rerun of a job that carried no order takes the library's order; got {Order(rerunOfStandard)}.");
  }

  /// <summary>
  /// An import made with the library's order runs the checking stages for pending revisions beside the steps it was
  /// asked for. Its rerun adds the checking stages again and keeps the order of every step it runs: none of them falls
  /// back to its standard priority beside the others, also after the library's order changed.
  /// </summary>
  public static void ARerunKeepsTheOrderOfTheCheckingStagesItAddsAgain()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var clock = Start;
    var made = 0;
    void SetOrder(params StageId[] order) => AiTestSupport.Execute(
        database.Path,
        "INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ($key, $value, 'change_order', '2026-10-03T12:00:00.000Z');",
        ("$key", IntentSettings.StageOrder),
        ("$value", JsonSerializer.Serialize(order.Select(stageId => stageId.Value))));
    SetOrder(
        PipelineReferenceStages.ResolveMetadataStageId,
        PipelineReferenceStages.GenerateThumbnailsStageId,
        PipelineReferenceStages.FingerprintStageId,
        PipelineReferenceStages.MetadataExtractionStageId,
        PipelineReferenceStages.DiscoveryStageId);
    var folder = Directory.CreateDirectory(Path.Combine(database.Root, "photos")).FullName;
    using var jobParams = JsonDocument.Parse(JsonSerializer.Serialize(new { sourceFolders = new[] { folder } }));
    var import = new PipelineJobCreationService(database.Path, registry, () => clock = clock.AddSeconds(1), () => $"job_{++made}").Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Photos",
        new[] { PipelineReferenceStages.DiscoveryStageId },
        JobParams: jobParams.RootElement.Clone())).JobId;
    var priorities = ResolvedPriorities(database.Path, import);
    Require(
        priorities.Count == 5 && StoredOverrides(database.Path, import) is { } stored && priorities.All(node => stored.GetValueOrDefault(node.Key, -1) == node.Value),
        $"Step order: the import carries the library's order for its own step and for the checking stages it adds; got {string.Join(", ", priorities.Select(node => $"{node.Key} {node.Value}"))}.");

    SetOrder(PipelineReferenceStages.DiscoveryStageId, PipelineReferenceStages.MetadataExtractionStageId, PipelineReferenceStages.FingerprintStageId);
    AiTestSupport.Execute(database.Path, "UPDATE jobs SET state = 'completed' WHERE id = $job;", ("$job", import));
    var rerun = new PipelineRerunService(database.Path, registry, () => clock = clock.AddSeconds(1), () => $"job_{++made}").CreateRerun(new PipelineRerunCreationRequest(import, RerunScope.All)).JobId;
    var rerunPriorities = ResolvedPriorities(database.Path, rerun);
    Require(
        rerunPriorities.Count == priorities.Count && rerunPriorities.All(node => priorities[node.Key] == node.Value),
        $"Step order: the rerun runs every step, the checking stages too, in the order of the import it runs again; got {string.Join(", ", rerunPriorities.Select(node => $"{node.Key} {node.Value}"))}, the import ran {string.Join(", ", priorities.Select(node => $"{node.Key} {node.Value}"))}.");
  }

  /// <summary>
  /// The priorities an order gives every step of the engine: the steps it names keep its order, the others keep their
  /// standard order and are slotted in by their standard priorities, each priority differs from the others and the
  /// priorities stay on the scale of the standard ones.
  /// </summary>
  public static void AnOrderGivesEveryStepAPriorityOnTheStandardScale()
  {
    var registry = PipelineReferenceStages.CreateProductionRegistry();
    var stages = registry.ListStages();
    var order = new[] { AiStages.ReadTextStageId, AiStages.DetectSensitivityStageId, AiStages.EmbedImageStageId };
    var priorities = LibraryStepOrder.Priorities(order, registry);
    Require(LibraryStepOrder.Priorities(Array.Empty<StageId>(), registry).Count == 0, "Step order: an empty order gives no priorities, so jobs keep the standard ones.");
    Require(priorities.Count == stages.Count && priorities.Values.Distinct().Count() == stages.Count, "Step order: every step of the engine gets a priority of its own.");
    var byPriority = priorities.OrderBy(entry => entry.Value).Select(entry => entry.Key).ToList();
    Require(byPriority.Where(order.Contains).SequenceEqual(order), "Step order: the steps the order names go in its order.");
    var unnamed = stages.Where(stage => !order.Contains(stage.StageId)).OrderBy(stage => stage.DefaultPriority).ThenBy(stage => stage.StageId.Value, StringComparer.Ordinal).Select(stage => stage.StageId);
    Require(byPriority.Where(stageId => !order.Contains(stageId)).SequenceEqual(unnamed), "Step order: the steps the order does not name keep their standard order.");
    Require(
        byPriority.TakeWhile(stageId => stageId != AiStages.ReadTextStageId).All(stageId => registry.GetStage(stageId).DefaultPriority < AiStages.ReadTextPriority)
            && byPriority.SkipWhile(stageId => stageId != AiStages.ReadTextStageId).Where(stageId => !order.Contains(stageId)).All(stageId => registry.GetStage(stageId).DefaultPriority >= AiStages.ReadTextPriority),
        "Step order: a step the order does not name goes before the first named step whose standard priority is higher.");
    Require(
        priorities.Values.Min() == stages.Min(stage => stage.DefaultPriority) && priorities.Values.Max() < stages.Max(stage => stage.DefaultPriority) + stages.Count,
        "Step order: the priorities stay on the scale of the standard ones, which the model lane and the CPU permits compare between jobs.");
  }

  private static void RequireStartOrder(IReadOnlyList<StageContract> steps, IReadOnlyDictionary<StageId, int>? order, IReadOnlyList<string> expected, string decision)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var registry = new InMemoryStageRegistry(steps);
    var job = new PipelineJobCreationService(database.Path, registry, () => Start, () => "job_order").Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Photos",
        steps.Select(step => step.StageId).ToArray(),
        SeedItems: new[] { new PipelineSeedItem(MinnexItemId: "minnex_item_a"), new PipelineSeedItem(MinnexItemId: "minnex_item_b") },
        PeerPriorityOverrides: order)).JobId;
    var started = StartOrder(database.Path, steps.Count);
    Require(started.SequenceEqual(expected), $"{decision}: expected {string.Join(", ", expected)}, got {string.Join(", ", started)} (job {job}).");
  }

  /// <summary>The steps the scheduler starts, one at a time, each ended as soon as it started.</summary>
  private static IReadOnlyList<string> StartOrder(string databasePath, int steps)
  {
    var scheduler = new PipelineSchedulerService(databasePath, new PipelineSchedulerOptions(1, ConvergenceBudget: 1), () => Start);
    var started = new List<string>();
    for (var pass = 0; pass < steps * 2 && started.Count < steps; pass++)
    {
      var now = scheduler.Tick().StartedSubtasks;
      started.AddRange(now.Select(subtask => subtask.StageId.Value));
      foreach (var subtask in now)
      {
        Finish(databasePath, subtask.SubtaskId);
      }
    }

    return started;
  }

  /// <summary>The job's steps in the order its resolved DAG runs them: by column, then priority, then id.</summary>
  private static IEnumerable<string> ResolvedOrder(string databasePath, string jobId)
  {
    using var dag = JsonDocument.Parse(AiTestSupport.Scalar<string>(databasePath, "SELECT resolved_dag FROM jobs WHERE id = $job;", ("$job", jobId)));
    return dag.RootElement.GetProperty("nodes").EnumerateArray()
        .Select(node => (Stage: node.GetProperty("stageId").GetString()!, Tier: node.GetProperty("tier").GetInt32(), Priority: node.GetProperty("priority").GetInt32()))
        .OrderBy(node => node.Tier)
        .ThenBy(node => node.Priority)
        .ThenBy(node => node.Stage, StringComparer.Ordinal)
        .Select(node => node.Stage)
        .ToArray();
  }

  private static IReadOnlyDictionary<string, int> ResolvedPriorities(string databasePath, string jobId)
  {
    using var dag = JsonDocument.Parse(AiTestSupport.Scalar<string>(databasePath, "SELECT resolved_dag FROM jobs WHERE id = $job;", ("$job", jobId)));
    return dag.RootElement.GetProperty("nodes").EnumerateArray()
        .ToDictionary(node => node.GetProperty("stageId").GetString()!, node => node.GetProperty("priority").GetInt32(), StringComparer.Ordinal);
  }

  /// <summary>The job's peer priority overrides as stored; null when it carries none.</summary>
  private static IReadOnlyDictionary<string, int>? StoredOverrides(string databasePath, string jobId)
  {
    var stored = AiTestSupport.Scalar<string?>(databasePath, "SELECT peer_priority_overrides FROM jobs WHERE id = $job;", ("$job", jobId));
    if (stored is null)
    {
      return null;
    }

    using var overrides = JsonDocument.Parse(stored);
    return overrides.RootElement.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetInt32(), StringComparer.Ordinal);
  }

  /// <summary>Ends a subtask with its items done, as a step that worked through them does.</summary>
  private static void Finish(string databasePath, string subtaskId)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "UPDATE job_subtask_items SET state = 'completed', completed_at = '2026-10-03T12:00:01.000Z' WHERE subtask_id = $subtask;";
    command.Parameters.AddWithValue("$subtask", subtaskId);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    PipelineItemStore.Recount(command, subtaskId);
    command.CommandText = "UPDATE job_subtasks SET state = 'completed', completed_at = '2026-10-03T12:00:01.000Z' WHERE id = $subtask;";
    command.Parameters.AddWithValue("$subtask", subtaskId);
    command.ExecuteNonQuery();
    transaction.Commit();
  }

  private static StageContract Step(string stageId, int priority, PipelineExecutionClass executionClass) => new(
      new StageId(stageId),
      Array.Empty<FieldName>(),
      new[] { new FieldName($"{stageId}_done") },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      executionClass,
      executionClass == PipelineExecutionClass.ConvergenceSweep ? ScopePolicy.LibraryWide : null,
      string.Create(CultureInfo.InvariantCulture, $"Find {stageId}"),
      $"Stands in for a step that finds {stageId}.",
      StageCategory.LocalEnrichment,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true,
      DefaultPriority: priority);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
