using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The scheduler's turns over a library: whole-library steps of older jobs are not passed by newer ones, a step that
/// cannot claim holds no turn, a follow-up gives its turn and its slot to an import, and each waiting step, and each
/// step of a work, tells why it waits.
/// </summary>
internal static class FairTurnsSchedulerTests
{
  private static readonly DateTimeOffset Start = new(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);
  private static readonly FieldName ScanDone = new("scan_done");

  private static readonly JsonElement FollowUpParameters = JsonDocument.Parse("""
      {"derivations": {"derivations": ["people_stories"], "engine": true, "wholeLibrary": false}}
      """).RootElement.Clone();

  public static void Run()
  {
    AnOlderJobsWholeLibraryStepStartsBeforeANewerJobs();
    AStepBelowItsThresholdHoldsNoTurn();
    AFollowUpGivesItsTurnToAnImportsStep();
    AFollowUpGivesItsSlotToAnImportsStepThatBecomesReady();
    EachWaitingStepTellsWhyItWaits();
    EachStepOfAWorkTellsWhyItWaits();
    Console.WriteLine("Fair turns scheduler tests passed.");
  }

  /// <summary>
  /// While an import scans, its last whole-library step by name cannot start (its threshold is out of reach), so it is
  /// the last step a round looks at; a newer job's step and one of the import's own become ready together, with one
  /// turn. The import's goes first: the turns go by the jobs' age, not by where the previous round stopped looking.
  /// </summary>
  private static void AnOlderJobsWholeLibraryStepStartsBeforeANewerJobs()
  {
    using var library = new TurnLibrary(new Dictionary<StageId, int> { [new StageId("zz_statistics")] = 10_000 });
    var import = library.Create(PipelineJobType.Import, "Photos", Steps.Scan, Steps.Sweep("detect_duplicates", ScanDone), Steps.Sweep("zz_statistics", ScanDone));
    library.Scheduler.Tick();
    library.Clock += TimeSpan.FromSeconds(1);
    var newer = library.Create(PipelineJobType.Enrichment, "Days and trips again", Steps.Sweep("find_trips"));
    library.AddReadyRows(import, "detect_duplicates", 3);
    library.AddReadyRows(import, "zz_statistics", 3);

    var started = library.Scheduler.Tick().StartedSubtasks;
    Require(
        started.Select(subtask => subtask.JobId).SequenceEqual(new[] { import }),
        $"With one turn, the older import's whole-library step starts before the newer job's; started {string.Join(", ", started.Select(subtask => subtask.SubtaskId))}.");
    Require(library.Waiting(newer, "find_trips") == PipelineWaitReason.Turn, "The newer job's step waits for a turn.");
    Require(library.Waiting(import, "zz_statistics") == PipelineWaitReason.Threshold, "The step whose threshold is out of reach waits for its threshold.");
  }

  /// <summary>
  /// A whole-library step that ran a pass and has 26 photos ready again, below the 100 it gathers, while its upstream
  /// step still runs, can claim nothing: it holds no turn, and another job's step that can run gets the only one.
  /// </summary>
  private static void AStepBelowItsThresholdHoldsNoTurn()
  {
    using var library = new TurnLibrary(new Dictionary<StageId, int> { [new StageId("fuse_metadata")] = 100 });
    var gathering = library.Create(PipelineJobType.Import, "Photos", Steps.Scan, Steps.Sweep("fuse_metadata", ScanDone));
    library.SetState(gathering, "scan", "running");
    library.SetState(gathering, "fuse_metadata", "running");
    library.AddReadyRows(gathering, "fuse_metadata", 26);
    library.Clock += TimeSpan.FromSeconds(1);
    var other = library.Create(PipelineJobType.Enrichment, "Days and trips again", Steps.Sweep("find_trips"));

    var started = library.Scheduler.Tick().StartedSubtasks;
    Require(started.Select(subtask => subtask.JobId).SequenceEqual(new[] { other }), $"The other job's step gets the turn; started {string.Join(", ", started.Select(subtask => subtask.SubtaskId))}.");
    Require(library.Waiting(gathering, "fuse_metadata") == PipelineWaitReason.Threshold, $"The gathering step waits for its threshold; it waits for {library.Waiting(gathering, "fuse_metadata") ?? "nothing"}.");
  }

  /// <summary>
  /// A follow-up holds the only turn when an import's whole-library step becomes ready: the follow-up gives the turn
  /// back after its batch in hand (it has none here), the import's step starts, and the follow-up gets it back once the
  /// import's step is done.
  /// </summary>
  private static void AFollowUpGivesItsTurnToAnImportsStep()
  {
    using var library = new TurnLibrary();
    var import = library.Create(PipelineJobType.Import, "Photos", Steps.Scan, Steps.Sweep("detect_duplicates", ScanDone));
    library.Clock += TimeSpan.FromSeconds(1);
    var followUp = library.Create(PipelineJobType.Enrichment, "Best photos, days and trips again", FollowUpParameters, Steps.Sweep("find_trips"));
    var first = library.Scheduler.Tick().StartedSubtasks;
    Require(first.Any(subtask => subtask.JobId == followUp), "With nothing else to run, the follow-up's step takes the turn.");

    library.FinishSubtask(import, "scan");
    library.AddReadyRows(import, "detect_duplicates", 5);
    var started = library.Scheduler.Tick().StartedSubtasks;
    Require(started.Select(subtask => subtask.JobId).SequenceEqual(new[] { import }), "The import's step gets the follow-up's turn.");
    Require(library.Waiting(followUp, "find_trips") == PipelineWaitReason.Turn, "The follow-up's step waits for a turn again.");

    library.FinishSubtask(import, "detect_duplicates");
    library.Scheduler.Tick();
    Require(library.Waiting(followUp, "find_trips") is null, "Once the import's step is done, the follow-up's step has its turn back.");
  }

  /// <summary>
  /// A follow-up's two steps that work photo by photo hold both slots, one of them with a batch in hand, when an import
  /// starts. The step without a batch gives its slot to the import's scan in the same pass. When the import's next step
  /// becomes ready, the other follow-up step gives its slot too: the import's step waits only until that batch is done,
  /// and starts in the next pass. The follow-up's steps wait meanwhile, and get their slots back once the import's
  /// steps are done.
  /// </summary>
  private static void AFollowUpGivesItsSlotToAnImportsStepThatBecomesReady()
  {
    using var library = new TurnLibrary(subtaskSlots: 2);
    var followUp = library.Create(PipelineJobType.Enrichment, "Tags of 3 photos again", FollowUpParameters, Steps.Step("read_image"), Steps.Step("embed_image"));
    Require(library.Scheduler.Tick().StartedSubtasks.Count == 2, "With nothing else to run, the follow-up's two steps take both slots.");
    library.AddReadyRows(followUp, "read_image", 2);
    library.AddReadyRows(followUp, "embed_image", 2);
    library.SetFirstRow(followUp, "embed_image", "active");

    library.Clock += TimeSpan.FromSeconds(1);
    var import = library.Create(PipelineJobType.Import, "Photos", Steps.Scan, Steps.Step("read_text", ScanDone));
    var started = library.Scheduler.Tick().StartedSubtasks;
    Require(
        started.Select(subtask => subtask.SubtaskId).SequenceEqual(new[] { $"subtask_{import}_scan" }),
        $"The follow-up's step without a batch in hand gives its slot to the import's scan at once; started {string.Join(", ", started.Select(subtask => subtask.SubtaskId))}.");
    Require(library.Waiting(followUp, "read_image") == PipelineWaitReason.Turn, "The follow-up's step that gave its slot waits for one.");

    library.AddReadyRows(import, "read_text", 3);
    started = library.Scheduler.Tick().StartedSubtasks;
    Require(started.Count == 0 && library.Waiting(import, "read_text") == PipelineWaitReason.Turn, "The import's next step waits while the follow-up works off its batch.");

    library.SetFirstRow(followUp, "embed_image", "completed");
    started = library.Scheduler.Tick().StartedSubtasks;
    Require(
        started.Select(subtask => subtask.SubtaskId).SequenceEqual(new[] { $"subtask_{import}_read_text" }),
        $"Once the batch is done, the import's step starts in the next pass; started {string.Join(", ", started.Select(subtask => subtask.SubtaskId))}.");
    Require(library.Waiting(followUp, "embed_image") == PipelineWaitReason.Turn, "The follow-up's other step waits for a slot as well.");

    library.FinishSubtask(import, "scan");
    library.FinishSubtask(import, "read_text");
    library.Scheduler.Tick();
    Require(
        library.Waiting(followUp, "read_image") is null && library.Waiting(followUp, "embed_image") is null,
        "Once the import's steps are done, the follow-up's steps have their slots back.");
  }

  /// <summary>
  /// A step with nothing from its upstream yet waits for upstream; a whole-library step with fewer photos than its
  /// threshold waits for its threshold; a step that could start but finds the slots held waits for a turn.
  /// </summary>
  private static void EachWaitingStepTellsWhyItWaits()
  {
    using var library = new TurnLibrary(new Dictionary<StageId, int> { [new StageId("find_similar")] = 100 }, subtaskSlots: 1);
    var job = library.Create(PipelineJobType.Import, "Photos", Steps.Scan, Steps.Step("thumbnails", ScanDone), Steps.Sweep("find_similar", ScanDone));
    library.Clock += TimeSpan.FromSeconds(1);
    var other = library.Create(PipelineJobType.Enrichment, "Colours again", Steps.Step("analyze_color"));
    library.Scheduler.Tick();
    Require(library.Waiting(job, "scan") is null, "The scan works.");
    Require(library.Waiting(job, "thumbnails") == PipelineWaitReason.Upstream, "The thumbnails wait for the scan.");
    library.AddReadyRows(job, "find_similar", 10);
    library.Scheduler.Tick();
    Require(library.Waiting(job, "find_similar") == PipelineWaitReason.Threshold, "The look-alike pass waits for its threshold.");
    Require(library.Waiting(other, "analyze_color") == PipelineWaitReason.Turn, "The other job's step waits for the only slot.");
  }

  /// <summary>
  /// Two jobs of one work, beside an older job that holds one of the two slots. In the details of the work each step
  /// says why it waits: none for a step one of whose jobs works on it, else the first of turn, permit, threshold and
  /// upstream its jobs wait for. Each step of each job says why it waits as the jobs' subtasks show it.
  /// </summary>
  private static void EachStepOfAWorkTellsWhyItWaits()
  {
    using var library = new TurnLibrary(new Dictionary<StageId, int> { [new StageId("find_similar")] = 100 }, subtaskSlots: 2);
    library.Create(PipelineJobType.Enrichment, "Colours again", Steps.Step("analyze_color"));
    library.Clock += TimeSpan.FromSeconds(1);
    var work = JsonDocument.Parse("{\"work\": {\"workId\": \"work_steps\", \"wholeLibrary\": false, \"marker\": false, \"reasons\": []}}").RootElement.Clone();
    var first = library.Create(PipelineJobType.Enrichment, "Photos again", work, Steps.Step("files"), Steps.Step("text"), Steps.Step("thumbnails", new FieldName("files_done")), Steps.Sweep("find_similar", new FieldName("files_done")));
    library.Clock += TimeSpan.FromSeconds(1);
    var second = library.Create(PipelineJobType.Enrichment, "Photos again", work, Steps.Step("files"), Steps.Step("text", new FieldName("files_done")));
    library.AddReadyRows(first, "find_similar", 10);
    var started = library.Scheduler.Tick().StartedSubtasks;
    Require(started.Select(subtask => subtask.StageId.Value).SequenceEqual(new[] { "analyze_color", "files" }), $"The older job's step and the first job's scan take the two slots; started {string.Join(", ", started.Select(subtask => subtask.SubtaskId))}.");

    var subtasks = new Dictionary<string, string?>
    {
      [$"{first}:files"] = library.Waiting(first, "files"),
      [$"{first}:text"] = library.Waiting(first, "text"),
      [$"{first}:thumbnails"] = library.Waiting(first, "thumbnails"),
      [$"{first}:find_similar"] = library.Waiting(first, "find_similar"),
      [$"{second}:files"] = library.Waiting(second, "files"),
      [$"{second}:text"] = library.Waiting(second, "text"),
    };
    var expected = new Dictionary<string, string?>
    {
      [$"{first}:files"] = null,
      [$"{first}:text"] = PipelineWaitReason.Turn,
      [$"{first}:thumbnails"] = PipelineWaitReason.Upstream,
      [$"{first}:find_similar"] = PipelineWaitReason.Threshold,
      [$"{second}:files"] = PipelineWaitReason.Turn,
      [$"{second}:text"] = PipelineWaitReason.Upstream,
    };
    Require(
        expected.All(entry => subtasks[entry.Key] == entry.Value),
        $"Each subtask says why it waits; got {string.Join(", ", subtasks.Select(entry => $"{entry.Key}={entry.Value ?? "null"}"))}.");

    var engineWork = new EngineWork(library.DatabasePath, new EngineWorkPhotos(library.DatabasePath));
    var waitReasons = library.Scheduler.WaitReasons();
    var detail = engineWork.Detail("work_steps", Array.Empty<EngineRequestPending>(), waitReasons)!;
    var steps = detail["steps"]!.AsArray().ToDictionary(step => step!["stageId"]!.GetValue<string>(), step => step!["waiting"]?.GetValue<string>());
    var expectedSteps = new Dictionary<string, string?>
    {
      ["files"] = null,
      ["text"] = PipelineWaitReason.Turn,
      ["thumbnails"] = PipelineWaitReason.Upstream,
      ["find_similar"] = PipelineWaitReason.Threshold,
    };
    Require(
        steps.Count == expectedSteps.Count && expectedSteps.All(entry => steps.TryGetValue(entry.Key, out var waiting) && waiting == entry.Value),
        $"Each step of the work says why it waits: none while one of its jobs works on it, else turn before threshold before upstream; got {string.Join(", ", steps.Select(entry => $"{entry.Key}={entry.Value ?? "null"}"))}.");
    Require(detail["waitingForTurn"]?.GetValue<bool>() == false, "A work with an actively executing subtask is not waitingForTurn.");

    // A separate running work whose unfinished subtasks are all parked behind active work reports waitingForTurn: true in both List and Detail.
    library.Clock += TimeSpan.FromSeconds(1);
    var parkedWork = JsonDocument.Parse("{\"work\": {\"workId\": \"work_parked\", \"wholeLibrary\": false, \"marker\": false, \"reasons\": []}}").RootElement.Clone();
    var parkedJob = library.Create(PipelineJobType.Enrichment, "Parked follow-up", parkedWork, Steps.Step("files"), Steps.Step("text", new FieldName("files_done")));
    using (var connection = PipelineSqlite.OpenInteractiveWriter(library.DatabasePath))
    using (var markRunning = connection.CreateCommand())
    {
      markRunning.CommandText = "UPDATE jobs SET state = 'running' WHERE id = $id;";
      markRunning.Parameters.AddWithValue("$id", parkedJob);
      markRunning.ExecuteNonQuery();
    }

    library.Scheduler.Tick();
    var updatedWaits = library.Scheduler.WaitReasons();
    var parkedDetail = engineWork.Detail("work_parked", Array.Empty<EngineRequestPending>(), updatedWaits)!;
    Require(parkedDetail["waitingForTurn"]?.GetValue<bool>() == true, "A running work whose unfinished subtasks all wait on turn/upstream reports waitingForTurn: true in Detail.");
    var listed = engineWork.List(Array.Empty<EngineRequestPending>(), updatedWaits)
        .OfType<System.Text.Json.Nodes.JsonObject>()
        .ToDictionary(item => item["workId"]!.GetValue<string>(), item => item["waitingForTurn"]?.GetValue<bool>() == true);
    Require(listed.GetValueOrDefault("work_steps") == false && listed.GetValueOrDefault("work_parked") == true, "EngineWork.List reports waitingForTurn per work accurately.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>Stand-ins of the steps of a job: a scan, steps that work photo by photo and whole-library steps.</summary>
  private static class Steps
  {
    public static StageContract Scan { get; } = Contract("scan", Array.Empty<FieldName>(), ScanDone, PipelineExecutionClass.StreamingItemWorker);

    public static StageContract Step(string stageId, params FieldName[] requires) => Contract(stageId, requires, new FieldName($"{stageId}_done"), PipelineExecutionClass.StreamingItemWorker);

    public static StageContract Sweep(string stageId, params FieldName[] requires) => Contract(stageId, requires, new FieldName($"{stageId}_done"), PipelineExecutionClass.ConvergenceSweep);

    private static StageContract Contract(string stageId, IReadOnlyList<FieldName> requires, FieldName produces, PipelineExecutionClass executionClass) => new(
        new StageId(stageId),
        requires,
        new[] { produces },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        executionClass,
        executionClass == PipelineExecutionClass.ConvergenceSweep ? ScopePolicy.LibraryWide : null,
        stageId.Replace('_', ' '),
        $"Stands in for {stageId}.",
        StageCategory.LocalEnrichment,
        EstimatedCostPerItem: 1,
        Retryable: true,
        Idempotent: true,
        DefaultPriority: 50);
  }

  /// <summary>A library whose scheduler starts subtasks but runs none of their items: a test ends each step itself.</summary>
  private sealed class TurnLibrary : IDisposable
  {
    private readonly ThumbnailTestSupport.TestDatabase database = ThumbnailTestSupport.CreateDatabase();
    private int jobs;

    public TurnLibrary(IReadOnlyDictionary<StageId, int>? thresholds = null, int subtaskSlots = 8)
    {
      Scheduler = new PipelineSchedulerService(
          database.Path,
          new PipelineSchedulerOptions(subtaskSlots, ConvergenceBudget: 1, ConvergenceTriggerThresholds: thresholds),
          () => Clock);
    }

    public DateTimeOffset Clock { get; set; } = Start;

    public PipelineSchedulerService Scheduler { get; }

    public string DatabasePath => database.Path;

    public string Create(PipelineJobType type, string name, params StageContract[] stages) => Create(type, name, null, stages);

    public string Create(PipelineJobType type, string name, JsonElement? parameters, params StageContract[] stages)
    {
      var jobId = $"job_{++jobs:D2}";
      new PipelineJobCreationService(database.Path, new InMemoryStageRegistry(stages), () => Clock, () => jobId).Create(new PipelineJobCreationRequest(
          type,
          name,
          stages.Select(stage => stage.StageId).ToArray(),
          JobParams: parameters,
          SeedItems: new[] { new PipelineSeedItem(MinnexItemId: $"minnex_item_{jobId}") }));
      return jobId;
    }

    public string? Waiting(string jobId, string stageId) => Scheduler.WaitReasons().GetValueOrDefault($"subtask_{jobId}_{stageId}");

    public void SetState(string jobId, string stageId, string state) =>
        Execute("UPDATE job_subtasks SET state = $state, started_at = $at WHERE id = $subtask; UPDATE jobs SET state = 'running' WHERE id = $job;", ("$state", state), ("$at", At()), ("$subtask", $"subtask_{jobId}_{stageId}"), ("$job", jobId));

    /// <summary>Promotes ready rows to a subtask, as an upstream step that finished its items does.</summary>
    public void AddReadyRows(string jobId, string stageId, int count)
    {
      using var connection = PipelineSqlite.OpenReadWrite(database.Path);
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      var subtaskId = $"subtask_{jobId}_{stageId}";
      command.CommandText = """
          INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at)
          VALUES ($id, $subtask, $job, $item, $index, 'ready', $at);
          """;
      var id = command.Parameters.Add("$id", SqliteType.Text);
      command.Parameters.AddWithValue("$subtask", subtaskId);
      command.Parameters.AddWithValue("$job", jobId);
      command.Parameters.AddWithValue("$at", At());
      var item = command.Parameters.Add("$item", SqliteType.Text);
      var index = command.Parameters.Add("$index", SqliteType.Integer);
      for (var position = 0; position < count; position++)
      {
        id.Value = $"{subtaskId}:ready_{position}";
        item.Value = $"minnex_item_{jobId}_{position}";
        index.Value = 100 + position;
        command.ExecuteNonQuery();
      }

      command.Parameters.Clear();
      PipelineItemStore.Recount(command, subtaskId);
      transaction.Commit();
    }

    /// <summary>Sets the state of a subtask's first row: active while a lane runs it, completed once it ran.</summary>
    public void SetFirstRow(string jobId, string stageId, string state)
    {
      var subtaskId = $"subtask_{jobId}_{stageId}";
      using var connection = PipelineSqlite.OpenReadWrite(database.Path);
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = "UPDATE job_subtask_items SET state = $state WHERE id = $id;";
      command.Parameters.AddWithValue("$state", state);
      command.Parameters.AddWithValue("$id", PipelineItemIds.For(subtaskId, 0));
      command.ExecuteNonQuery();
      command.Parameters.Clear();
      PipelineItemStore.Recount(command, subtaskId);
      transaction.Commit();
    }

    /// <summary>Ends a subtask with every item done, as a step that worked through its items does.</summary>
    public void FinishSubtask(string jobId, string stageId)
    {
      var subtaskId = $"subtask_{jobId}_{stageId}";
      using var connection = PipelineSqlite.OpenReadWrite(database.Path);
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = "UPDATE job_subtask_items SET state = 'completed', completed_at = $at WHERE subtask_id = $subtask;";
      command.Parameters.AddWithValue("$subtask", subtaskId);
      command.Parameters.AddWithValue("$at", At());
      command.ExecuteNonQuery();
      command.Parameters.Clear();
      PipelineItemStore.Recount(command, subtaskId);
      command.CommandText = "UPDATE job_subtasks SET state = 'completed', started_at = COALESCE(started_at, $at), completed_at = $at WHERE id = $subtask;";
      command.Parameters.AddWithValue("$subtask", subtaskId);
      command.Parameters.AddWithValue("$at", At());
      command.ExecuteNonQuery();
      transaction.Commit();
    }

    public void Dispose() => database.Dispose();

    private string At() => Clock.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
      using var connection = PipelineSqlite.OpenReadWrite(database.Path);
      using var command = connection.CreateCommand();
      command.CommandText = sql;
      foreach (var (parameter, value) in parameters)
      {
        command.Parameters.AddWithValue(parameter, value);
      }

      command.ExecuteNonQuery();
    }
  }
}
