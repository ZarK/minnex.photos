using System.Diagnostics;
using System.Globalization;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Jobs whose item rows were taken out without their transitions, as an undone import takes out the rows of its
/// photos: their counters follow the rows that are left, a job left with nothing ends, no convergence turn stays held
/// by rows that are gone, a cancel ends, and an engine start counts the counters of unfinished jobs again.
/// </summary>
internal static class TakenOutRowsTests
{
  private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(20);
  private static readonly StageId StreamStageId = new("rows_stream");
  private static readonly StageId SweepStageId = new("rows_sweep");
  private static readonly StageId LoneSweepStageId = new("rows_lone_sweep");
  private static readonly FieldName StreamField = new("rows_stream_item");

  public static void Run()
  {
    UndoingAnImportLeavesNoGhostJobs();
    ASweepWithoutOpenRowsHoldsNoTurn();
    CancellingAJobWhoseCountersOutliveItsRowsEndsIt();
    AStartCountsTheCountersOfUnfinishedJobsAgain();
    Console.WriteLine("Taken-out rows tests passed.");
  }

  /// <summary>
  /// An import is undone while the jobs that follow its photos run, a sweep and a streaming stage holding items of its
  /// photos in their lanes. The job left without a photo ends and says why, the job with photos of another import
  /// counts only those and completes, and the convergence turns they held go to a later job's sweep.
  /// </summary>
  private static void UndoingAnImportLeavesNoGhostJobs()
  {
    using var database = CreateDatabase();
    var root = Path.Combine(database.Root, "photos");
    var undone = SeedImport(database.Path, "job_undone_import", root, "undone", 6);
    var kept = SeedImport(database.Path, "job_kept_import", root, "kept", 2);
    Execute(database.Path, "UPDATE jobs SET state = 'completed' WHERE type = 'import';");
    CreateJob(database.Path, "job_mixed", undone.Take(4).Concat(kept), StreamStageId, SweepStageId);
    CreateJob(database.Path, "job_undone_only", undone.Skip(4), StreamStageId, SweepStageId);
    using var release = new ManualResetEventSlim();
    // The streaming stage holds one photo of the undone import; the sweeps hold every item they run.
    var stream = new HeldStage(StreamStageId, StreamField.Value, item => item.MinnexItemId == undone[0], release);
    var sweep = new HeldStage(SweepStageId, null, _ => true, release);
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(8, TickInterval: TimeSpan.FromMilliseconds(10), ConvergenceBudget: 2, LaneBudget: 8),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { stream, sweep }));
    scheduler.Start();
    try
    {
      try
      {
        WaitUntil(
            () => Scalar<long>(database.Path, $"SELECT COUNT(*) FROM job_subtasks WHERE stage_id = '{SweepStageId.Value}' AND state = 'running' AND active_items > 0;") == 2
                && Scalar<long>(database.Path, $"SELECT active_items FROM job_subtasks WHERE job_id = 'job_mixed' AND stage_id = '{StreamStageId.Value}';") == 1,
            "Both sweeps should run items while the streaming stage holds a photo of the import.");
        CreateJob(database.Path, "job_later", kept.Take(1), StreamStageId, SweepStageId);
        WaitUntil(
            () => Scalar<long>(database.Path, $"SELECT ready_items FROM job_subtasks WHERE job_id = 'job_later' AND stage_id = '{SweepStageId.Value}';") == 1,
            "The later job's sweep should have its item ready.");
        Require(SubtaskState(database.Path, "job_later", SweepStageId) == "pending", "With both convergence turns held, the later job's sweep waits.");

        var result = ImportUndo.Undo(database.Path, "job_undone_import", () => DateTimeOffset.Parse("2026-10-03T16:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), new EngineDerivationRequests(database.Path))!.Value;
        Require(result.Removed.Count == 6, $"The undo takes out the import's six photos; it took {result.Removed.Count}.");
      }
      finally
      {
        release.Set();
      }

      WaitUntil(
          () => Scalar<long>(database.Path, "SELECT COUNT(*) FROM jobs WHERE type = 'enrichment' AND state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled');") == 0,
          "Every job should end after the undo; still open: "
          + Text(database.Path, "SELECT group_concat(s.job_id || ' ' || s.stage_id || ' ' || s.state || ' ' || s.ready_items || '/' || s.queued_items || '/' || s.active_items, ', ') FROM job_subtasks AS s JOIN jobs AS j ON j.id = s.job_id WHERE j.state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled') AND j.type = 'enrichment';"));
    }
    finally
    {
      scheduler.StopAsync().GetAwaiter().GetResult();
    }

    Require(Text(database.Path, "SELECT state FROM jobs WHERE id = 'job_later';") == "completed", "The later job's sweep got a turn and its job completed.");
    Require(Text(database.Path, "SELECT state FROM jobs WHERE id = 'job_mixed';") == "completed", "The job with photos of the other import completed.");
    Require(Text(database.Path, "SELECT state FROM jobs WHERE id = 'job_undone_only';") is "completed" or "cancelled", "The job left without a photo ended.");
    Require(
        Scalar<long>(database.Path, "SELECT COUNT(*) FROM job_events WHERE job_id = 'job_undone_only' AND event_type = 'info' AND message LIKE '%import was undone%';") == 1,
        "The job left without a photo says why it has nothing left.");
    Require(
        Scalar<long>(database.Path, $"SELECT completed_items FROM job_subtasks WHERE job_id = 'job_mixed' AND stage_id = '{SweepStageId.Value}';") == 2,
        "The sweep of the mixed job counts the two photos of the other import.");
    Require(
        Scalar<long>(database.Path, $"SELECT COUNT(*) FROM job_subtask_items WHERE minnex_item_id IN ({string.Join(", ", undone.Select(id => $"'{id}'"))});") == 0,
        "No item row names a photo that went.");
    var drifted = Text(database.Path, """
        SELECT group_concat(s.job_id || ' ' || s.stage_id, ', ') FROM job_subtasks AS s
        WHERE s.job_id IN ('job_mixed', 'job_undone_only', 'job_later')
          AND (s.total_items <> (SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = s.id)
            OR s.ready_items + s.queued_items + s.active_items <> (SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = s.id AND state IN ('ready', 'queued', 'active'))
            OR s.completed_items <> (SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = s.id AND state = 'completed'));
        """);
    Require(drifted is null, $"Every counter follows the rows that are left; these do not: {drifted}.");
  }

  /// <summary>
  /// A sweep whose counters still say it runs thousands of items, with no row left that is ready, claimed or active,
  /// holds no convergence turn: an older import's sweep that waits for the only turn starts.
  /// </summary>
  private static void ASweepWithoutOpenRowsHoldsNoTurn()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_older_import", new[] { "minnex_item_a", "minnex_item_b" }, LoneSweepStageId);
    CreateJob(database.Path, "job_ghost", new[] { "minnex_item_c" }, LoneSweepStageId);
    Execute(database.Path, """
        UPDATE jobs SET state = 'running', started_at = created_at WHERE id = 'job_ghost';
        UPDATE job_subtasks SET state = 'running', started_at = created_at, total_items = 9406, ready_items = 1055, queued_items = 3351, active_items = 5000 WHERE job_id = 'job_ghost';
        DELETE FROM job_subtask_items WHERE job_id = 'job_ghost';
        """);
    var scheduler = new PipelineSchedulerService(database.Path, new PipelineSchedulerOptions(4, ConvergenceBudget: 1));

    var started = scheduler.Tick().StartedSubtasks;

    Require(started.Any(subtask => subtask.JobId == "job_older_import"), "The older import's sweep takes the turn the sweep without rows does not hold.");
  }

  /// <summary>
  /// A cancel ends a job whose counters say items are claimed and active while no row is: a running job at once, and a
  /// job an earlier cancel left cancelling at the next cancel. Its counters then follow the rows.
  /// </summary>
  private static void CancellingAJobWhoseCountersOutliveItsRowsEndsIt()
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_running_ghost", new[] { "minnex_item_a", "minnex_item_b" }, LoneSweepStageId);
    CreateJob(database.Path, "job_cancelling_ghost", new[] { "minnex_item_c" }, LoneSweepStageId);
    Execute(database.Path, """
        UPDATE jobs SET state = 'running', started_at = created_at WHERE id = 'job_running_ghost';
        UPDATE jobs SET state = 'cancelling', started_at = created_at, control_requested = 'cancel', control_requested_at = created_at WHERE id = 'job_cancelling_ghost';
        UPDATE job_subtasks SET state = 'running', started_at = created_at, ready_items = 0, queued_items = 3351, active_items = 5000 WHERE job_id IN ('job_running_ghost', 'job_cancelling_ghost');
        UPDATE job_subtasks SET control_requested = 'cancel', control_requested_at = created_at WHERE job_id = 'job_cancelling_ghost';
        DELETE FROM job_subtask_items WHERE job_id IN ('job_running_ghost', 'job_cancelling_ghost');
        """);
    var scheduler = new PipelineSchedulerService(database.Path, new PipelineSchedulerOptions(4));

    scheduler.CancelJob("job_running_ghost");
    scheduler.CancelJob("job_cancelling_ghost");

    foreach (var jobId in new[] { "job_running_ghost", "job_cancelling_ghost" })
    {
      Require(Text(database.Path, $"SELECT state FROM jobs WHERE id = '{jobId}';") == "cancelled", $"{jobId} should end cancelled; it is {Text(database.Path, $"SELECT state FROM jobs WHERE id = '{jobId}';")}.");
      Require(Text(database.Path, $"SELECT state || ':' || total_items || ':' || queued_items || ':' || active_items FROM job_subtasks WHERE job_id = '{jobId}';") == "cancelled:0:0:0", $"The subtask of {jobId} is cancelled with counters that follow its rows.");
    }
  }

  /// <summary>
  /// At an engine start, jobs left cancelling with a sweep whose counters say items are active, and no row left, end
  /// cancelled; a running job whose counters count rows that went counts the rows that are left; a second start changes
  /// nothing. Then a start over many unfinished jobs is measured.
  /// </summary>
  private static void AStartCountsTheCountersOfUnfinishedJobsAgain()
  {
    using (var database = CreateDatabase())
    {
      CreateJob(database.Path, "job_stuck_cancelling", new[] { "minnex_item_a", "minnex_item_b", "minnex_item_c" }, LoneSweepStageId);
      CreateJob(database.Path, "job_partly_taken_out", new[] { "minnex_item_d", "minnex_item_e", "minnex_item_f", "minnex_item_g" }, LoneSweepStageId);
      Execute(database.Path, """
          UPDATE jobs SET state = 'cancelling', started_at = created_at, control_requested = 'cancel', control_requested_at = created_at WHERE id = 'job_stuck_cancelling';
          UPDATE job_subtasks SET state = 'running', started_at = created_at, ready_items = 0, active_items = 3, control_requested = 'cancel', control_requested_at = created_at WHERE job_id = 'job_stuck_cancelling';
          DELETE FROM job_subtask_items WHERE job_id = 'job_stuck_cancelling';
          UPDATE jobs SET state = 'running', started_at = created_at WHERE id = 'job_partly_taken_out';
          UPDATE job_subtasks SET state = 'running', started_at = created_at WHERE job_id = 'job_partly_taken_out';
          DELETE FROM job_subtask_items WHERE job_id = 'job_partly_taken_out' AND minnex_item_id IN ('minnex_item_d', 'minnex_item_e');
          """);

      new PipelineSchedulerService(database.Path, new PipelineSchedulerOptions(4)).RecoverAfterRestart();

      Require(Text(database.Path, "SELECT state FROM jobs WHERE id = 'job_stuck_cancelling';") == "cancelled", "A job left cancelling with no row left ends cancelled at the start.");
      Require(Text(database.Path, "SELECT state || ':' || active_items FROM job_subtasks WHERE job_id = 'job_stuck_cancelling';") == "cancelled:0", "Its sweep is cancelled and counts no active item.");
      Require(
          Text(database.Path, "SELECT state || ':' || total_items || ':' || ready_items FROM job_subtasks WHERE job_id = 'job_partly_taken_out';") == "running:2:2",
          $"The running job counts the two rows that are left; it counts {Text(database.Path, "SELECT state || ':' || total_items || ':' || ready_items FROM job_subtasks WHERE job_id = 'job_partly_taken_out';")}.");
      var counters = Text(database.Path, "SELECT group_concat(id || ':' || state || ':' || total_items || ':' || ready_items || ':' || queued_items || ':' || active_items, '|') FROM job_subtasks;");
      var events = Scalar<long>(database.Path, "SELECT COUNT(*) FROM job_events;");

      new PipelineSchedulerService(database.Path, new PipelineSchedulerOptions(4)).RecoverAfterRestart();

      Require(Text(database.Path, "SELECT group_concat(id || ':' || state || ':' || total_items || ':' || ready_items || ':' || queued_items || ':' || active_items, '|') FROM job_subtasks;") == counters, "A second start changes no counter.");
      Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM job_events;") == events, "A second start records nothing more.");
    }

    MeasureAStartOverManyUnfinishedJobs(jobs: 200, itemsPerJob: 500);
  }

  /// <summary>Times a start over many running jobs of two stages, their counters true, and again with every one drifted.</summary>
  private static void MeasureAStartOverManyUnfinishedJobs(int jobs, int itemsPerJob)
  {
    using var database = CreateDatabase();
    CreateJob(database.Path, "job_many", Enumerable.Range(0, itemsPerJob).Select(index => $"minnex_item_{index:D6}"), StreamStageId, SweepStageId);
    Execute(database.Path, """
        UPDATE jobs SET state = 'running', started_at = created_at WHERE id = 'job_many';
        UPDATE job_subtasks SET state = 'running', started_at = created_at WHERE job_id = 'job_many';
        """);
    // The stream ran half its items; the sweep has the other half ready.
    Execute(database.Path, $"""
        UPDATE job_subtask_items SET state = 'completed', completed_at = created_at WHERE job_id = 'job_many' AND item_index < {itemsPerJob / 2};
        INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at)
          SELECT replace(i.id, i.subtask_id, s.id), s.id, i.job_id, i.minnex_item_id, i.item_index, 'ready', i.created_at
          FROM job_subtask_items AS i JOIN job_subtasks AS s ON s.job_id = i.job_id AND s.stage_id = '{SweepStageId.Value}'
          WHERE i.job_id = 'job_many' AND i.state = 'completed';
        UPDATE job_subtasks SET total_items = {itemsPerJob}, ready_items = {itemsPerJob - (itemsPerJob / 2)}, completed_items = {itemsPerJob / 2} WHERE job_id = 'job_many' AND stage_id = '{StreamStageId.Value}';
        UPDATE job_subtasks SET total_items = {itemsPerJob / 2}, ready_items = {itemsPerJob / 2} WHERE job_id = 'job_many' AND stage_id = '{SweepStageId.Value}';
        """);
    Execute(database.Path, $"""
        WITH RECURSIVE copies(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM copies WHERE n < {jobs - 1})
        INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, profile, parallelism_config, job_params, created_at, started_at, total_items)
          SELECT id || '_' || n, type, name, state, enabled_stages, enabled_gates, resolved_dag, profile, parallelism_config, job_params, created_at, started_at, total_items
          FROM jobs, copies WHERE id = 'job_many';
        WITH RECURSIVE copies(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM copies WHERE n < {jobs - 1})
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, execution_class, state, total_items, ready_items, queued_items, active_items, completed_items, failed_items, blocked_items, blocked_reasons, created_at, started_at)
          SELECT replace(id, 'job_many', 'job_many_' || n), job_id || '_' || n, stage_id, display_name, execution_class, state, total_items, ready_items, queued_items, active_items, completed_items, failed_items, blocked_items, blocked_reasons, created_at, started_at
          FROM job_subtasks, copies WHERE job_id = 'job_many';
        WITH RECURSIVE copies(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM copies WHERE n < {jobs - 1})
        INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at, completed_at)
          SELECT replace(id, 'job_many', 'job_many_' || n), replace(subtask_id, 'job_many', 'job_many_' || n), job_id || '_' || n, minnex_item_id, item_index, state, created_at, completed_at
          FROM job_subtask_items, copies WHERE job_id = 'job_many';
        """);
    var rows = Scalar<long>(database.Path, "SELECT COUNT(*) FROM job_subtask_items;");

    var stopwatch = Stopwatch.StartNew();
    new PipelineSchedulerService(database.Path, new PipelineSchedulerOptions(4)).RecoverAfterRestart();
    var whole = stopwatch.Elapsed;
    Require(Scalar<long>(database.Path, "SELECT COUNT(*) FROM jobs WHERE state = 'running';") == jobs, "A start leaves running jobs whose counters are true running.");

    // Every job loses a tenth of its ready items while its counters still count them.
    Execute(database.Path, $"DELETE FROM job_subtask_items WHERE state = 'ready' AND item_index % 10 = 0;");
    stopwatch.Restart();
    new PipelineSchedulerService(database.Path, new PipelineSchedulerOptions(4)).RecoverAfterRestart();
    var drifted = stopwatch.Elapsed;
    var wrong = Scalar<long>(database.Path, """
        SELECT COUNT(*) FROM job_subtasks AS s
        WHERE s.ready_items <> (SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = s.id AND state = 'ready')
           OR s.total_items <> (SELECT COUNT(*) FROM job_subtask_items WHERE subtask_id = s.id);
        """);
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Start over {jobs} running jobs ({jobs * 2} subtasks, {rows} item rows): {whole.TotalMilliseconds:0} ms with true counters, {drifted.TotalMilliseconds:0} ms counting every subtask again after rows went."));
    Require(wrong == 0, $"After the start every counter follows the rows; {wrong} subtasks do not.");
  }

  private static IReadOnlyList<string> SeedImport(string databasePath, string jobId, string root, string folder, int count)
  {
    LibraryTestRecords.SeedFiles(databasePath, jobId, root, Enumerable.Range(0, count).Select(index => ($"{folder}_{index}", $"{folder}/IMG_{index:D4}.jpg", 40_000L + index)).ToArray());
    return Enumerable.Range(0, count).Select(index => $"{MinnexItems.IdPrefix}{folder}_{index}").ToArray();
  }

  private static void CreateJob(string databasePath, string jobId, IEnumerable<string> minnexItemIds, params StageId[] stages) =>
      new PipelineJobCreationService(databasePath, StageRegistry(), jobIdFactory: () => jobId).Create(new PipelineJobCreationRequest(
          PipelineJobType.Enrichment,
          jobId,
          stages,
          ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 4, ConvergenceBudget: 1),
          SeedItems: minnexItemIds.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray()));

  private static InMemoryStageRegistry StageRegistry() => new(new[]
  {
    Stage(StreamStageId, Array.Empty<FieldName>(), StreamField, PipelineExecutionClass.StreamingItemWorker),
    Stage(SweepStageId, new[] { StreamField }, new FieldName("rows_sweep_item"), PipelineExecutionClass.ConvergenceSweep),
    Stage(LoneSweepStageId, Array.Empty<FieldName>(), new FieldName("rows_lone_sweep_item"), PipelineExecutionClass.ConvergenceSweep),
  });

  private static StageContract Stage(StageId stageId, IReadOnlyList<FieldName> requires, FieldName produces, PipelineExecutionClass executionClass) => new(
      stageId,
      requires,
      new[] { produces },
      Array.Empty<FieldName>(),
      Array.Empty<FieldName>(),
      executionClass,
      executionClass == PipelineExecutionClass.ConvergenceSweep ? ScopePolicy.ImportScope : null,
      stageId.Value.Replace('_', ' '),
      $"Taken-out rows test stage {stageId.Value}.",
      StageCategory.Core,
      EstimatedCostPerItem: 1,
      Retryable: true,
      Idempotent: true);

  private static string SubtaskState(string databasePath, string jobId, StageId stageId) =>
      Text(databasePath, $"SELECT state FROM job_subtasks WHERE job_id = '{jobId}' AND stage_id = '{stageId.Value}';") ?? string.Empty;

  private static void WaitUntil(Func<bool> condition, string message)
  {
    var deadline = DateTimeOffset.UtcNow.Add(WaitTimeout);
    while (!condition())
    {
      if (DateTimeOffset.UtcNow >= deadline)
      {
        throw new InvalidOperationException(message);
      }

      Thread.Sleep(10);
    }
  }

  private static T Scalar<T>(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return (T)Convert.ChangeType(command.ExecuteScalar()!, typeof(T), CultureInfo.InvariantCulture);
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
    command.ExecuteNonQuery();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static TestDatabase CreateDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "taken-out-rows-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "library.sqlite");
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA journal_mode = WAL;";
    command.ExecuteNonQuery();
    using var transaction = connection.BeginTransaction();
    command.Transaction = transaction;
    command.CommandText = "CREATE TABLE IF NOT EXISTS schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')), description TEXT NOT NULL);";
    command.ExecuteNonQuery();
    TestLibrarySchema.Apply(command);
    transaction.Commit();
    return new TestDatabase(root, databasePath);
  }

  /// <summary>A per-item stage that completes every item, holding the items <c>hold</c> picks until released.</summary>
  private sealed class HeldStage(StageId stageId, string? outputField, Func<PipelineWorkItem, bool> hold, ManualResetEventSlim release) : ItemStageExecutor
  {
    public override StageId StageId { get; } = stageId;

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken)
    {
      if (hold(item))
      {
        release.Wait(WaitTimeout);
      }

      var fields = outputField is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [outputField] = item.ItemId };
      return new ItemOutcome(new StageExecutionResult(Success: true, OutputFields: fields));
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
