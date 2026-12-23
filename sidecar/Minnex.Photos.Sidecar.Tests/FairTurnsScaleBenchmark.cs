using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Opt-in measures of the fair turns at library scale (MINNEX_SIDECAR_TEST_FILTER=fair-turns-scale; photos from
/// MINNEX_FAIR_TURNS_PHOTOS, 72,000 by default): a dispatch pass of the scheduler while an import of that many photos
/// runs beside 100 follow-up jobs, the look-up of the photos an import still works on, the writer's check whether an
/// import is done with an item and its numbering of the items of each photo, and the CPU permit queue with an import's
/// lanes.
/// </summary>
internal static class FairTurnsScaleBenchmark
{
  private const int FollowUpJobs = 100;
  private const int SweepsWithRows = 10;
  private static readonly DateTimeOffset Start = new(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);

  public static void Run()
  {
    var photos = int.Parse(Environment.GetEnvironmentVariable("MINNEX_FAIR_TURNS_PHOTOS") ?? "72000", CultureInfo.InvariantCulture);
    DispatchPass(photos);
    ImportHolds(photos);
    ItemsDone(photos);
    PermitQueue();
  }

  /// <summary>
  /// An import with a scan, ten steps that work photo by photo and ten whole-library steps whose rows are all ready,
  /// beside 100 follow-up jobs whose whole-library step waits: the time of a dispatch pass once nothing more can start.
  /// </summary>
  private static void DispatchPass(int photos)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var clock = Start;
    var scanDone = new FieldName("scan_done");
    var streaming = Enumerable.Range(0, 10).Select(index => Contract($"step_{index:D2}", new[] { scanDone }, PipelineExecutionClass.StreamingItemWorker)).ToArray();
    var sweeps = Enumerable.Range(0, 10).Select(index => Contract($"sweep_{index:D2}", new[] { scanDone }, PipelineExecutionClass.ConvergenceSweep)).ToArray();
    var import = new[] { Contract("scan", Array.Empty<FieldName>(), PipelineExecutionClass.StreamingItemWorker) }.Concat(streaming).Concat(sweeps).ToArray();
    new PipelineJobCreationService(database.Path, new InMemoryStageRegistry(import), () => clock, () => "job_import").Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Photos",
        import.Select(stage => stage.StageId).ToArray(),
        SeedItems: new[] { new PipelineSeedItem(MinnexItemId: "minnex_item_seed") }));
    var followUp = JsonDocument.Parse("""{"derivations": {"derivations": ["people_stories"], "engine": true, "wholeLibrary": false}}""").RootElement.Clone();
    var trips = Contract("find_trips", Array.Empty<FieldName>(), PipelineExecutionClass.ConvergenceSweep);
    for (var index = 0; index < FollowUpJobs; index++)
    {
      clock = clock.AddSeconds(1);
      new PipelineJobCreationService(database.Path, new InMemoryStageRegistry(new[] { trips }), () => clock, () => $"job_follow_up_{index:D3}").Create(new PipelineJobCreationRequest(
          PipelineJobType.Enrichment,
          "Best photos, days and trips again",
          new[] { trips.StageId },
          JobParams: followUp,
          SeedItems: Enumerable.Range(0, 3).Select(item => new PipelineSeedItem(MinnexItemId: $"minnex_item_{index:D3}_{item}")).ToArray()));
    }

    var filling = Stopwatch.StartNew();
    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = "UPDATE job_subtasks SET state = 'running', started_at = '2026-10-03T12:00:00.000Z' WHERE job_id = 'job_import' AND stage_id NOT LIKE 'sweep_%'; UPDATE jobs SET state = 'running' WHERE id = 'job_import';";
      command.ExecuteNonQuery();
      command.CommandText = """
          WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i + 1 < $photos)
          INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at)
          SELECT $subtask || ':' || (i + 1), $subtask, 'job_import', 'minnex_item_' || i, i + 1, $state, '2026-10-03T12:00:00.000Z' FROM n;
          """;
      var subtask = command.Parameters.Add("$subtask", SqliteType.Text);
      var state = command.Parameters.Add("$state", SqliteType.Text);
      command.Parameters.AddWithValue("$photos", photos);
      foreach (var sweep in sweeps.Take(SweepsWithRows))
      {
        subtask.Value = $"subtask_job_import_{sweep.StageId.Value}";
        state.Value = "ready";
        command.ExecuteNonQuery();
      }

      subtask.Value = "subtask_job_import_scan";
      state.Value = "completed";
      command.ExecuteNonQuery();
      command.Parameters.Clear();
      foreach (var stage in import)
      {
        PipelineItemStore.Recount(command, $"subtask_job_import_{stage.StageId.Value}");
      }

      transaction.Commit();
    }

    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Fair turns scale: {photos:N0} photos, {SweepsWithRows} whole-library steps with every row ready ({(long)photos * SweepsWithRows:N0} rows) and {FollowUpJobs} follow-up jobs written in {filling.Elapsed.TotalSeconds:F1} s."));
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(32, ConvergenceBudget: 4, ConvergenceTriggerThresholds: sweeps.ToDictionary(sweep => sweep.StageId, _ => 100)),
        () => clock);
    for (var warm = 0; warm < 3; warm++)
    {
      scheduler.Tick();
    }

    var samples = new List<double>();
    for (var pass = 0; pass < 30; pass++)
    {
      var timer = Stopwatch.StartNew();
      scheduler.Tick();
      samples.Add(timer.Elapsed.TotalMilliseconds);
    }

    samples.Sort();
    var running = Scalar(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE state = 'running';");
    var pending = Scalar(database.Path, "SELECT COUNT(*) FROM job_subtasks WHERE state = 'pending';");
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Fair turns scale: a dispatch pass with {running} running and {pending} pending subtasks took p50 {samples[samples.Count / 2]:F2} ms, p95 {samples[(int)(samples.Count * 0.95)]:F2} ms, max {samples[^1]:F2} ms."));
  }

  /// <summary>
  /// An import that found as many files as photos, each its own photo, with 20 steps of the photo's own and 3 that
  /// learn from them; each photo is somewhere along its own steps, the rows before done and one ready. Follow-ups name
  /// every one of them: the dispatcher's first pass, which looks them all up and sets them aside, a later pass, and a
  /// pass after the import was done with a thousand of them.
  /// </summary>
  private static void ImportHolds(int photos)
  {
    const int OwnSteps = 20;
    using var intent = new IntentTestLibrary();
    var filling = Stopwatch.StartNew();
    using (var connection = intent.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = """
          PRAGMA defer_foreign_keys = ON;
          INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, profile, parallelism_config, created_at)
          VALUES ('job_import', 'import', 'Photos', 'running', '[]', '[]', '{"nodes":[],"edges":[]}', 'standard', '{}', '2026-10-03T12:00:00.000Z');
          INSERT INTO job_subtasks (id, job_id, stage_id, display_name, execution_class, state, created_at)
          VALUES ('subtask_job_import_discovery', 'job_import', 'discovery', 'Discovery', 'streaming-item-worker', 'running', '2026-10-03T12:00:00.000Z');
          WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i + 1 < $photos)
          INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at)
          SELECT 'minnex_item_' || i, 'file_copy_' || i, i || '.jpg', '2026-10-03T12:01:00.000Z', '2026-10-03T12:01:00.000Z' FROM n;
          WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i + 1 < $photos)
          INSERT INTO job_photo_items (job_id, minnex_item_id, item_index) SELECT 'job_import', 'minnex_item_' || i, i FROM n;
          """;
      command.Parameters.AddWithValue("$photos", photos);
      command.ExecuteNonQuery();
      command.Parameters.Clear();
      command.CommandText = """
          INSERT INTO job_subtasks (id, job_id, stage_id, display_name, execution_class, state, created_at)
          VALUES ($subtask, 'job_import', $stage, $stage, $class, 'running', '2026-10-03T12:00:00.000Z');
          """;
      var subtask = command.Parameters.Add("$subtask", SqliteType.Text);
      var stage = command.Parameters.Add("$stage", SqliteType.Text);
      var executionClass = command.Parameters.Add("$class", SqliteType.Text);
      foreach (var (stageId, sweep) in Enumerable.Range(0, OwnSteps).Select(step => ($"step_{step:D2}", false)).Concat(Enumerable.Range(0, 3).Select(step => ($"learn_{step:D2}", true))))
      {
        subtask.Value = $"subtask_job_import_{stageId}";
        stage.Value = stageId;
        executionClass.Value = sweep ? "convergence-sweep" : "streaming-item-worker";
        command.ExecuteNonQuery();
      }

      // Photo i is at its own step i % 20: the steps before are done, that one is ready.
      command.Parameters.Clear();
      command.CommandText = """
          WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i + 1 < $photos)
          INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at)
          SELECT $subtask || ':' || i, $subtask, 'job_import', 'minnex_item_' || i, i, CASE WHEN i % $steps = $step THEN 'ready' ELSE 'completed' END, '2026-10-03T12:00:00.000Z'
          FROM n WHERE i % $steps >= $step;
          """;
      command.Parameters.AddWithValue("$photos", photos);
      command.Parameters.AddWithValue("$steps", OwnSteps);
      var step = command.Parameters.Add("$step", SqliteType.Integer);
      subtask = command.Parameters.Add("$subtask", SqliteType.Text);
      for (var index = 0; index < OwnSteps; index++)
      {
        step.Value = index;
        subtask.Value = $"subtask_job_import_step_{index:D2}";
        command.ExecuteNonQuery();
      }

      transaction.Commit();
    }

    // The dispatcher's look at the follow-ups of every photo of the import, as DispatchEngineRequests makes it each pass.
    var asked = Enumerable.Range(0, photos).Select(index => string.Create(CultureInfo.InvariantCulture, $"minnex_item_{index}")).ToArray();
    var requests = new EngineDerivationRequests();
    requests.Request(EngineDerivationRequests.DaysAndTrips, asked, EngineReason.ForImport("job_import", EngineDerivationRequests.DaysAndTrips));
    var holds = new ImportFollowUpHolds();
    using var read = PipelineSqlite.OpenRead(intent.Path);
    var lookUpAll = false;
    int Pass()
    {
      var change = holds.Refresh(read);
      requests.Unpark(change.Released);
      var fresh = requests.TakeFresh();
      lookUpAll = !holds.Check(read, change.ImportStarted || lookUpAll ? requests.PendingItems() : fresh.Concat(change.Merged).ToArray());
      var taken = requests.Take(id => !holds.Known(id), _ => true, holds.Holds);
      foreach (var batch in taken)
      {
        requests.Return(batch);
      }

      return taken.Sum(batch => batch.MinnexItemIds.Count);
    }

    // The first passes look up as many photos as one look-up reads, until every photo is known.
    var lookUps = new List<double>();
    var goneFirst = 0;
    do
    {
      var timer = Stopwatch.StartNew();
      goneFirst += Pass();
      lookUps.Add(timer.Elapsed.TotalMilliseconds);
    }
    while (lookUpAll);

    var firstMs = lookUps.Sum();
    Require(
        lookUps.Count == (photos + ImportFollowUpHolds.PhotosPerCheck - 1) / ImportFollowUpHolds.PhotosPerCheck && asked.All(holds.Known),
        $"Each pass looks up at most {ImportFollowUpHolds.PhotosPerCheck:N0} photos, until all are known; it took {lookUps.Count} passes.");
    var samples = new List<double>();
    for (var pass = 0; pass < 20; pass++)
    {
      var timer = Stopwatch.StartNew();
      Pass();
      samples.Add(timer.Elapsed.TotalMilliseconds);
    }

    samples.Sort();
    const int Done = 1_000;
    using (var connection = intent.Open())
    using (var command = connection.CreateCommand())
    {
      // The import's last own step ends for a thousand photos; the engine numbers each item done.
      command.CommandText = $"""
          WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i + 1 < $done)
          UPDATE job_subtask_items SET state = 'completed' WHERE id IN (SELECT 'subtask_job_import_step_' || printf('%02d', i % {OwnSteps}) || ':' || i FROM n);
          WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i + 1 < $done)
          INSERT INTO job_items_done (job_id, seq, item_index, minnex_item_id, done_at) SELECT 'job_import', i + 1, i, 'minnex_item_' || i, '2026-10-03T12:05:00.000Z' FROM n;
          """;
      command.Parameters.AddWithValue("$done", Done);
      command.ExecuteNonQuery();
    }

    var done = Stopwatch.StartNew();
    var goneAfterDone = Pass();
    var doneMs = done.Elapsed.TotalMilliseconds;
    Require(goneFirst == 0 && goneAfterDone == Done, $"Every photo is held until the import is done with it; {goneFirst} went at first and {goneAfterDone} after {Done:N0} were done.");
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Fair turns scale: {photos:N0} photos an import found written in {filling.Elapsed.TotalSeconds:F1} s; with follow-ups for all of them pending, the first {lookUps.Count} passes looked them up and held them back in {firstMs:F0} ms ({firstMs * 1000 / photos:F1} µs a photo, longest pass {lookUps.Max():F0} ms, {goneFirst} went), a later pass took p50 {samples[samples.Count / 2]:F2} ms, max {samples[^1]:F2} ms, and the pass after the import was done with {Done:N0} of them took {doneMs:F1} ms and let {goneAfterDone:N0} go."));
  }

  /// <summary>
  /// The writer's check at the end of an item's last own step in an import of that many photos, each with 20 steps of
  /// its own and 6 whole-library steps that learn from it, every row written: one read of the item's rows by their
  /// ids, and the item numbered as done, for every item in writes of 100, as the writer groups them. The commits are not
  /// timed: the writer commits its groups whether or not it checks. Once the read alone, once the read with the
  /// numbering. Then the numbering of each photo's item in the writes of a scan that emits them.
  /// </summary>
  private static void ItemsDone(int photos)
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var first = Contract("step_00", Array.Empty<FieldName>(), PipelineExecutionClass.StreamingItemWorker);
    var own = Enumerable.Range(1, 19).Select(index => Contract($"step_{index:D2}", new[] { new FieldName("step_00_done") }, PipelineExecutionClass.StreamingItemWorker));
    var learning = Enumerable.Range(0, 6).Select(index => Contract($"learn_{index:D2}", new[] { new FieldName("step_00_done") }, PipelineExecutionClass.ConvergenceSweep));
    var stages = new[] { first }.Concat(own).Concat(learning).ToArray();
    var jobId = new PipelineJobCreationService(database.Path, new InMemoryStageRegistry(stages), () => Start, () => "job_import").Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        "Photos",
        stages.Select(stage => stage.StageId).ToArray(),
        SeedItems: new[] { new PipelineSeedItem(MinnexItemId: "minnex_item_seed") })).JobId;
    var filling = Stopwatch.StartNew();
    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = "DELETE FROM job_subtask_items WHERE job_id = $job;";
      command.Parameters.AddWithValue("$job", jobId);
      command.ExecuteNonQuery();
      command.CommandText = """
          WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i + 1 < $photos)
          INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at)
          SELECT $subtask || ':' || i, $subtask, $job, 'minnex_item_' || i, i, $state, '2026-10-03T12:00:00.000Z' FROM n;
          """;
      command.Parameters.AddWithValue("$photos", photos);
      var subtask = command.Parameters.Add("$subtask", SqliteType.Text);
      var state = command.Parameters.Add("$state", SqliteType.Text);
      foreach (var stage in stages)
      {
        subtask.Value = $"subtask_{jobId}_{stage.StageId.Value}";
        state.Value = stage.ExecutionClass == PipelineExecutionClass.ConvergenceSweep ? "ready" : "completed";
        command.ExecuteNonQuery();
      }

      transaction.Commit();
    }

    var plans = new PipelineJobPlanCache(_ => false);
    var settings = new PipelineStoreSettings("fair-turns-scale", _ => TimeSpan.FromMinutes(5), 1, 0, _ => 1);
    TimeSpan Check(bool number)
    {
      var timer = new Stopwatch();
      var commands = new Dictionary<string, SqliteCommand>(StringComparer.Ordinal);
      using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
      {
        for (var photo = 0; photo < photos; photo += 100)
        {
          using var transaction = connection.BeginTransaction();
          using (var ctx = new PipelineWriteContext(connection, transaction, plans, settings, Start, commands))
          {
            timer.Start();
            var plan = ctx.Plan(jobId);
            for (var item = photo; item < Math.Min(photos, photo + 100); item++)
            {
              var rows = PipelineItemStore.CountFinishedSourceItem(ctx, plan, item)!;
              if (number && rows.All(row => !plan.PhotoSubtaskIds.Contains(row.SubtaskId) || row.State is not ("ready" or "queued" or "active")))
              {
                ImportPhotoItems.Done(ctx, jobId, item, string.Create(CultureInfo.InvariantCulture, $"minnex_item_{item}"));
              }
            }

            timer.Stop();
          }

          transaction.Commit();
        }
      }

      foreach (var command in commands.Values)
      {
        command.Dispose();
      }

      return timer.Elapsed;
    }

    var read = Check(number: false);
    var numbered = Check(number: true);
    var done = Scalar(database.Path, $"SELECT COUNT(*) FROM job_items_done WHERE job_id = '{jobId}';");

    // The items of each photo, numbered in the writes that emit them, 100 a write as a scan emits them.
    var emitting = new Stopwatch();
    using (var connection = PipelineSqlite.OpenReadWrite(database.Path))
    {
      for (var photo = 0; photo < photos; photo += 100)
      {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        emitting.Start();
        ImportPhotoItems.Add(command, jobId, Enumerable.Range(photo, Math.Min(100, photos - photo)).Select(item => (item, string.Create(CultureInfo.InvariantCulture, $"minnex_item_{item}"))));
        emitting.Stop();
        transaction.Commit();
      }
    }

    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Fair turns scale: {(long)photos * stages.Length:N0} rows of {photos:N0} photos written in {filling.Elapsed.TotalSeconds:F1} s; the writer's check whether the import is done with an item took {read.TotalMilliseconds * 1000 / photos:F1} µs an item for the read of its {stages.Length} rows alone and {numbered.TotalMilliseconds * 1000 / photos:F1} µs with the item numbered ({numbered.TotalSeconds:F2} s for all {done:N0}); numbering the item of each photo as the scan emits it took {emitting.Elapsed.TotalMilliseconds * 1000 / photos:F1} µs a photo."));
  }

  /// <summary>The permit queue as an import's 160 lanes share 64 permits with a small job's lanes: the time of an offer between two batches.</summary>
  private static void PermitQueue()
  {
    const int Permits = 64;
    const int Lanes = 160;
    var queue = new PipelinePermitQueue(Permits);
    var holders = new Queue<LaneRank>();
    for (var lane = 0; lane < Lanes; lane++)
    {
      var rank = new LaneRank("job_import", lane % 9, 10 + (lane % 7), "2026-10-03T12:00:00.000Z", string.Create(CultureInfo.InvariantCulture, $"subtask_import_{lane % 20}"));
      if (queue.Enter(rank) is null)
      {
        holders.Enqueue(rank);
      }
    }

    for (var lane = 0; lane < 12; lane++)
    {
      queue.Enter(new LaneRank("job_small", lane % 3, 20, "2026-10-03T13:00:00.000Z", string.Create(CultureInfo.InvariantCulture, $"subtask_small_{lane % 3}"), FollowUp: lane % 2 == 0));
    }

    const int Offers = 200_000;
    var handed = 0;
    var timer = Stopwatch.StartNew();
    for (var offer = 0; offer < Offers; offer++)
    {
      var holder = holders.Dequeue();
      if (queue.Offer(holder) is { Granted: { } granted })
      {
        handed++;
        holders.Enqueue(granted.Rank);
      }
      else
      {
        holders.Enqueue(holder);
      }
    }

    var perOffer = timer.Elapsed.TotalMilliseconds * 1000 / Offers;
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Fair turns scale: {Offers:N0} offers between batches with {Permits} permits and {queue.Waiting} lanes waiting took {perOffer:F2} µs each; {handed:N0} handed the permit on."));
  }

  private static StageContract Contract(string stageId, IReadOnlyList<FieldName> requires, PipelineExecutionClass executionClass) => new(
      new StageId(stageId),
      requires,
      new[] { new FieldName($"{stageId}_done") },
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

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static long Scalar(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }
}
