using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Fair turns: an import's own whole-library steps are never starved by the follow-up jobs the engine
/// makes; follow-ups for photos still inside an unfinished import wait until those photos entered the Library, so they
/// never redo the import's work; and a burst of requests for one derivation becomes one job, not dozens.
/// </summary>
internal static class FairTurnsTests
{
  private const string PhotoStep = "assess_sensitivity";

  /// <summary>The whole-library steps of a photo import, each a turn of its own.</summary>
  private static readonly string[] ImportSweeps =
  {
    "detect_duplicates", "find_similar", "match_faces", "fuse_metadata", "learn_people",
    "update_statistics", "detect_stacks", "find_stack_levels", "find_trips", "summarize_days",
  };

  private static readonly DateTimeOffset Start = new(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);

  public static void Run()
  {
    AnImportsWholeLibraryStepsStartWithinBoundedPassesWhileFollowUpsKeepComing();
    FollowUpsForPhotosStillInsideAnImportWaitUntilTheImportIsDoneWithThem();
    ABurstOfRequestsForOneDerivationBecomesOneJob();
    Console.WriteLine("Fair turns tests passed.");
  }

  /// <summary>The parameters the derivation dispatcher gives a job it makes for the engine's own request.</summary>
  private static readonly JsonElement FollowUpParameters = JsonDocument.Parse("""
      {"derivations": {"derivations": ["people_stories"], "engine": true, "wholeLibrary": false}}
      """).RootElement.Clone();

  /// <summary>
  /// With the whole-library turns the engine has in production, follow-up jobs keep coming, two in every scheduler pass,
  /// and each holds its turn for four passes. Once the import's whole-library steps can run, the first turn that comes
  /// free goes to one of them, and every one of them starts while the follow-ups still come: at least one turn is kept
  /// for the oldest running import, so the tenth starts at the latest after the nine before it each held a turn.
  /// </summary>
  public static void AnImportsWholeLibraryStepsStartWithinBoundedPassesWhileFollowUpsKeepComing()
  {
    const int TurnPasses = 4;
    const int FollowUpsPerPass = 2;
    const int ScanEndsAtPass = 6;
    var passes = ScanEndsAtPass + (ImportSweeps.Length + 2) * TurnPasses * 2;
    using var database = ThumbnailTestSupport.CreateDatabase();
    var clock = Start;
    var scanDone = new FieldName("scan_done");
    var registry = new InMemoryStageRegistry(
        new[] { Contract("scan", Array.Empty<FieldName>(), scanDone, PipelineExecutionClass.StreamingItemWorker, 10) }
            .Concat(ImportSweeps.Select((stage, index) => Contract(stage, new[] { scanDone }, new FieldName($"{stage}_done"), PipelineExecutionClass.ConvergenceSweep, 40 + index)))
            .ToArray());
    var nextJob = 0;
    var jobs = new PipelineJobCreationService(database.Path, registry, () => clock, () => $"job_{++nextJob:D4}");
    var photos = Enumerable.Range(0, 20).Select(index => new PipelineSeedItem(MinnexItemId: $"minnex_item_{index:D3}")).ToArray();
    var import = jobs.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Photos",
        new[] { new StageId("scan") }.Concat(ImportSweeps.Select(stage => new StageId(stage))).ToArray(),
        SeedItems: photos)).JobId;
    var turns = PipelineSchedulerOptions.CreateDefault().ConvergenceBudget;
    var scheduler = new PipelineSchedulerService(database.Path, new PipelineSchedulerOptions(Environment.ProcessorCount, ConvergenceBudget: turns), () => clock);
    var holding = new Dictionary<string, int>(StringComparer.Ordinal);
    var importStarts = new Dictionary<string, int>(StringComparer.Ordinal);
    var followUpStarts = 0;
    var followUpStartsBeforeImport = 0;
    for (var pass = 1; pass <= passes; pass++)
    {
      clock = clock.AddSeconds(1);
      for (var followUp = 0; followUp < FollowUpsPerPass; followUp++)
      {
        jobs.Create(new PipelineJobCreationRequest(
            PipelineJobType.Enrichment,
            "Updating the best photos, days and trips of 3 photos with the people who changed",
            new[] { new StageId("find_trips") },
            JobParams: FollowUpParameters,
            SeedItems: photos.Skip((pass + followUp) % 17).Take(3).ToArray()));
      }

      if (pass == ScanEndsAtPass)
      {
        // The import's scan ends: every photo is ready for its whole-library steps.
        FinishSubtask(database.Path, SubtaskId(import, "scan"), pass);
        foreach (var stage in ImportSweeps)
        {
          AddReadyRows(database.Path, import, SubtaskId(import, stage), photos.Select(photo => photo.MinnexItemId!).ToArray());
        }
      }

      // A whole-library step that held its turn for four passes is done.
      foreach (var subtask in holding.Where(held => pass - held.Value >= TurnPasses).Select(held => held.Key).ToArray())
      {
        FinishSubtask(database.Path, subtask, pass);
        holding.Remove(subtask);
      }

      foreach (var started in scheduler.Tick().StartedSubtasks.Where(started => started.StageId.Value != "scan"))
      {
        holding[started.SubtaskId] = pass;
        if (started.JobId == import)
        {
          importStarts[started.StageId.Value] = pass;
          continue;
        }

        followUpStarts++;
        if (pass >= ScanEndsAtPass && importStarts.Count == 0)
        {
          followUpStartsBeforeImport++;
        }
      }
    }

    var waited = ImportSweeps.ToDictionary(stage => stage, stage => importStarts.TryGetValue(stage, out var pass) ? pass - ScanEndsAtPass : (int?)null, StringComparer.Ordinal);
    var describe = string.Join(", ", waited.Select(entry => entry.Value is { } count ? $"{entry.Key} after {count} passes" : $"{entry.Key} never"));
    Require(
        waited.Values.Min() is { } first && first <= TurnPasses,
        $"Fair turns: the first turn that comes free after the import's whole-library steps can run goes to the import (within {TurnPasses} passes, {turns} turns); {followUpStartsBeforeImport} follow-up steps took turns first and the import's steps started: {describe}.");
    var bound = (ImportSweeps.Length + 1) * TurnPasses;
    Require(
        waited.Values.All(count => count is { } passesWaited && passesWaited <= bound),
        $"Fair turns: every whole-library step of an import starts within {bound} scheduler passes while follow-ups keep coming ({followUpStarts} follow-up steps started, {turns} turns); got {describe}.");
  }

  /// <summary>
  /// The import asks for the days and trips of its own photos again while it still works on one of them. That photo's
  /// follow-up waits until the import is done with it (its steps of the import ended); a photo the import does not
  /// hold gets its follow-up at once.
  /// </summary>
  public static void FollowUpsForPhotosStillInsideAnImportWaitUntilTheImportIsDoneWithThem()
  {
    using var library = new FollowUpLibrary();
    var inside = library.AddPhoto("inside");
    var outside = library.AddPhoto("outside");
    var import = library.Jobs.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Photos",
        new[] { new StageId(PhotoStep) },
        SeedItems: new[] { new PipelineSeedItem(MinnexItemId: inside) })).JobId;
    library.Scheduler.Tick();
    library.Requests.Request(EngineDerivationRequests.DaysAndTrips, new[] { inside, outside }, EngineReason.ForImport(import, EngineDerivationRequests.DaysAndTrips));
    library.Pass();

    var holding = library.JobsHolding(inside).Where(job => job != import).ToArray();
    Require(library.JobsHolding(outside).Count == 1, "A photo no import holds gets its follow-up job at once.");
    Require(
        holding.Length == 0,
        $"Fair turns: a follow-up for a photo still inside an unfinished import waits until the import is done with it, else it redoes the import's work; job {string.Join(", ", holding.Select(library.NameOf))} holds the photo while the import still works on it.");

    library.Finish(import);
    library.Pass();
    Require(library.JobsHolding(inside).Count(job => job != import) == 1, "Once the import is done with the photo, its follow-up runs.");
  }

  /// <summary>
  /// While the job of a derivation runs, 25 requests for the same derivation arrive over two and a half seconds, as the
  /// user names faces one after another. They become one job, made once the running one ended, not a job for every
  /// few of them.
  /// </summary>
  public static void ABurstOfRequestsForOneDerivationBecomesOneJob()
  {
    using var library = new FollowUpLibrary();
    var first = library.AddPhoto("first");
    library.Requests.Request(EngineDerivationRequests.PeopleStories, new[] { first }, NamedFace(0));
    library.Pass();
    var running = library.JobsOf(EngineDerivationRequests.PeopleStories).Single();
    library.Scheduler.Tick();
    Require(library.StateOf(running) == "running", "The first job of the derivation runs.");

    var burst = Enumerable.Range(1, 25).Select(index => library.AddPhoto($"named_{index:D2}")).ToArray();
    for (var index = 0; index < burst.Length; index++)
    {
      library.Requests.Request(EngineDerivationRequests.PeopleStories, new[] { burst[index] }, NamedFace(index + 1));
      library.Pass(TimeSpan.FromMilliseconds(100));
      library.Scheduler.Tick();
    }

    library.Pass();
    library.Scheduler.Tick();
    var whileRunning = library.JobsOf(EngineDerivationRequests.PeopleStories).Where(job => job != running).ToArray();
    library.Finish(running);
    library.Pass();
    var made = library.JobsOf(EngineDerivationRequests.PeopleStories).Where(job => job != running).ToArray();
    Require(
        made.Length == 1 && whileRunning.Length == 0,
        $"Fair turns: a burst of 25 requests for one derivation becomes one job, not dozens; while the derivation's job ran {whileRunning.Length} jobs were made, and {made.Length} in all, of {string.Join(", ", made.Select(job => library.ItemsOf(job).Count))} photos.");
    Require(library.ItemsOf(made[0]).Order(StringComparer.Ordinal).SequenceEqual(burst.Order(StringComparer.Ordinal)), "The one job holds every photo of the burst.");
  }

  private static EngineReason NamedFace(int index) =>
      EngineReason.ForChanges("faces.name", IntentActor.User, new[] { $"change_set_{index:D3}" }, new[] { "person_ada" }, 1);

  private static string SubtaskId(string jobId, string stageId) => $"subtask_{jobId}_{stageId}";

  /// <summary>Promotes ready rows to a subtask, as an upstream step that finished its items does.</summary>
  private static void AddReadyRows(string databasePath, string jobId, string subtaskId, IReadOnlyList<string> minnexItemIds)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at)
        VALUES ($id, $subtask, $job, $item, $index, 'ready', '2026-10-03T12:00:00.000Z');
        """;
    var id = command.Parameters.Add("$id", SqliteType.Text);
    command.Parameters.AddWithValue("$subtask", subtaskId);
    command.Parameters.AddWithValue("$job", jobId);
    var item = command.Parameters.Add("$item", SqliteType.Text);
    var index = command.Parameters.Add("$index", SqliteType.Integer);
    for (var position = 0; position < minnexItemIds.Count; position++)
    {
      id.Value = $"{subtaskId}:{position}";
      item.Value = minnexItemIds[position];
      index.Value = position;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
    PipelineItemStore.Recount(command, subtaskId);
    transaction.Commit();
  }

  /// <summary>Ends a subtask with every item done, as a step that worked through its items does.</summary>
  private static void FinishSubtask(string databasePath, string subtaskId, int pass)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var at = Start.AddSeconds(pass).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    command.CommandText = "UPDATE job_subtask_items SET state = 'completed', completed_at = $at WHERE subtask_id = $subtask;";
    command.Parameters.AddWithValue("$subtask", subtaskId);
    command.Parameters.AddWithValue("$at", at);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    PipelineItemStore.Recount(command, subtaskId);
    command.CommandText = "UPDATE job_subtasks SET state = 'completed', completed_at = $at WHERE id = $subtask;";
    command.Parameters.AddWithValue("$subtask", subtaskId);
    command.Parameters.AddWithValue("$at", at);
    command.ExecuteNonQuery();
    transaction.Commit();
  }

  private static StageContract Contract(string stageId, IReadOnlyList<FieldName> requires, FieldName produces, PipelineExecutionClass executionClass, int priority) => new(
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
      DefaultPriority: priority);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>
  /// A library with the derivation dispatcher over stand-ins of the days, trips, pick score and sensitivity steps, and a
  /// scheduler that starts jobs but runs none of their work, so a job the test does not end stays running.
  /// </summary>
  private sealed class FollowUpLibrary : IDisposable
  {
    private readonly IntentTestLibrary intent = new();
    private readonly InMemoryStageRegistry registry;
    private readonly IntentDerivationDispatcher dispatcher;
    private DateTimeOffset clock = Start;

    public FollowUpLibrary()
    {
      var minnexItem = PipelineReferenceStages.MinnexItemIdField;
      registry = new InMemoryStageRegistry(
          new[]
          {
            Contract("summarize_days", new[] { minnexItem }, new FieldName("day_summary"), PipelineExecutionClass.StreamingItemWorker, 70),
            Contract("find_trips", new[] { minnexItem }, new FieldName("trip_id"), PipelineExecutionClass.StreamingItemWorker, 80),
            Contract("score_items", new[] { minnexItem }, new FieldName("pick_score"), PipelineExecutionClass.StreamingItemWorker, 40),
            Contract(PhotoStep, new[] { minnexItem }, new FieldName("sensitivity_state"), PipelineExecutionClass.StreamingItemWorker, 33),
          },
          new[] { minnexItem });
      Jobs = new PipelineJobCreationService(intent.Path, registry, () => clock);
      Scheduler = new PipelineSchedulerService(intent.Path, new PipelineSchedulerOptions(64), () => clock);
      dispatcher = new IntentDerivationDispatcher(intent.Path, intent.Service, Jobs, registry, () => { }, utcNow: () => clock, engineRequests: Requests);
    }

    public EngineDerivationRequests Requests { get; } = new();

    public PipelineJobCreationService Jobs { get; }

    public PipelineSchedulerService Scheduler { get; }

    public string AddPhoto(string name)
    {
      var id = $"minnex_item_{name}";
      using var connection = intent.Open();
      using var command = connection.CreateCommand();
      command.CommandText = """
          INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at)
          VALUES ($id, $copy, $name, '2026-10-03T11:00:00.000Z', '2026-10-03T11:00:00.000Z');
          """;
      command.Parameters.AddWithValue("$id", id);
      command.Parameters.AddWithValue("$copy", $"file_copy_{name}");
      command.Parameters.AddWithValue("$name", $"{name}.jpg");
      command.ExecuteNonQuery();
      return id;
    }

    /// <summary>A dispatcher pass that sees the requests that arrived, and one more <paramref name="after"/> later (a second by default, past their gathering).</summary>
    public void Pass(TimeSpan? after = null)
    {
      dispatcher.RunPass();
      clock += after ?? TimeSpan.FromSeconds(1);
      dispatcher.RunPass();
    }

    public IReadOnlyList<string> JobsHolding(string minnexItemId) =>
        intent.Rows("SELECT DISTINCT job_id FROM job_subtask_items WHERE minnex_item_id = $id ORDER BY job_id;", ("$id", minnexItemId));

    public IReadOnlyList<string> JobsOf(string derivation) =>
        intent.Rows("SELECT id FROM jobs WHERE type = 'enrichment' AND EXISTS (SELECT 1 FROM json_each(jobs.job_params, '$.derivations.derivations') WHERE value = $derivation) ORDER BY created_at, id;", ("$derivation", derivation));

    public IReadOnlyList<string> ItemsOf(string jobId) =>
        intent.Rows("SELECT DISTINCT minnex_item_id FROM job_subtask_items WHERE job_id = $id ORDER BY minnex_item_id;", ("$id", jobId));

    public string NameOf(string jobId) => intent.Scalar<string>("SELECT name FROM jobs WHERE id = $id;", ("$id", jobId));

    public string StateOf(string jobId) => intent.Scalar<string>("SELECT state FROM jobs WHERE id = $id;", ("$id", jobId));

    /// <summary>Ends a job with all its work done.</summary>
    public void Finish(string jobId)
    {
      using var connection = intent.Open();
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = """
          UPDATE job_subtask_items SET state = 'completed', completed_at = '2026-10-03T12:30:00.000Z' WHERE job_id = $job;
          UPDATE job_subtasks SET state = 'completed', completed_at = '2026-10-03T12:30:00.000Z',
              ready_items = 0, queued_items = 0, active_items = 0, completed_items = total_items WHERE job_id = $job;
          UPDATE jobs SET state = 'completed', completed_at = '2026-10-03T12:30:00.000Z' WHERE id = $job;
          """;
      command.Parameters.AddWithValue("$job", jobId);
      command.ExecuteNonQuery();
      transaction.Commit();
    }

    public void Dispose()
    {
      dispatcher.DisposeAsync().AsTask().GetAwaiter().GetResult();
      intent.Dispose();
    }
  }
}
