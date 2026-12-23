using System.Globalization;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// How many photos a second Detect Copies sweeps while the engine writer is busy. The library holds 20,000 photos, 1,500
/// of them copies of another by their bytes, half in the same batch and half in another; Detect Copies runs over all of
/// them through the engine while the eight lanes of another stage keep the writer busy, each commit holding it for
/// 20 ms. A sweep's lane reads its next batch while the writer commits the batch before and starts it, so the time the
/// busy writer takes for the lane's cycle is hidden behind the lane's own pass.
/// </summary>
internal static class SweepThroughputMeasurement
{
  private const int Photos = 20_000;
  private const int Copies = 1_500;
  private static readonly StageId BusyStageId = new("busy_writer");
  private static readonly TimeSpan BusyCommit = TimeSpan.FromMilliseconds(20);
  private static readonly TimeSpan WaitTimeout = TimeSpan.FromMinutes(10);

  public static void Run(int rounds = 3)
  {
    var seconds = new List<double>();
    for (var round = 1; round <= rounds; round++)
    {
      var (elapsed, merges, busyDone) = RunOnce();
      Require(merges == Copies, $"Detect Copies joins every copy; it merged {merges} of {Copies}.");
      Require(busyDone < 0.9, $"The writer stays busy while the sweep runs; the busy stage was {busyDone:P0} done.");
      seconds.Add(elapsed.TotalSeconds);
      Console.WriteLine(string.Create(
          CultureInfo.InvariantCulture,
          $"Round {round}: {Photos:N0} photos in {elapsed.TotalSeconds:0.00} s, {Photos / elapsed.TotalSeconds:0} photos/s; the busy stage was {busyDone:P0} done."));
    }

    seconds.Sort();
    var median = seconds[seconds.Count / 2];
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"Detect Copies while the writer is busy: median {median:0.00} s, {Photos / median:0} photos/s (from {seconds[0]:0.00} to {seconds[^1]:0.00} s)."));
  }

  /// <summary>Runs the sweep once on a new library and returns how long its subtask ran, how many photos it merged, and how much of the busy stage was done by then.</summary>
  private static (TimeSpan Elapsed, long Merges, double BusyDone) RunOnce()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "sweep-throughput", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "library.sqlite");
    try
    {
      var photos = Seed(databasePath, Path.Combine(root, "photos"));
      var sweep = new StageContract(
          CopyStageContracts.DetectDuplicatesStageId,
          Array.Empty<FieldName>(),
          new[] { CopyStageContracts.FileCopyMembershipField },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.ConvergenceSweep,
          ScopePolicy.ImportScope,
          "Detect Copies",
          "Detect Copies over the measured photos.",
          StageCategory.LocalEnrichment,
          EstimatedCostPerItem: 20,
          Retryable: true,
          Idempotent: true);
      var busy = new StageContract(
          BusyStageId,
          Array.Empty<FieldName>(),
          new[] { new FieldName("busy_writer_done") },
          Array.Empty<FieldName>(),
          Array.Empty<FieldName>(),
          PipelineExecutionClass.StreamingItemWorker,
          null,
          "Busy writer",
          "Commits that hold the writer.",
          StageCategory.Core,
          EstimatedCostPerItem: 1,
          Retryable: true,
          Idempotent: true);
      var registry = new InMemoryStageRegistry(new[] { sweep, busy });
      var jobIds = new Queue<string>(new[] { "job_busy", "job_sweep" });
      var jobs = new PipelineJobCreationService(databasePath, registry, jobIdFactory: () => jobIds.Dequeue());
      var seeds = photos.Select(id => new PipelineSeedItem(MinnexItemId: id)).ToArray();
      jobs.Create(new PipelineJobCreationRequest(PipelineJobType.Enrichment, "job_busy", new[] { BusyStageId }, ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 4), SeedItems: seeds));
      jobs.Create(new PipelineJobCreationRequest(PipelineJobType.Enrichment, "job_sweep", new[] { sweep.StageId }, ParallelismConfig: new PipelineParallelismConfig(SubtaskSlots: 4, ConvergenceBudget: 1), SeedItems: seeds));

      var scheduler = new PipelineSchedulerService(
          databasePath,
          new PipelineSchedulerOptions(8, TickInterval: TimeSpan.FromMilliseconds(10)),
          executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[]
          {
            new DetectDuplicatesStageExecutor(databasePath, new MinnexItemService(databasePath), new TestCaptureSource()),
            new BusyWriterStage(),
          }));
      scheduler.Start();
      double busyDone;
      try
      {
        var deadline = DateTimeOffset.UtcNow.Add(WaitTimeout);
        while (Text(databasePath, "SELECT state FROM jobs WHERE id = 'job_sweep';") is not ("completed" or "completed_with_errors" or "failed" or "cancelled"))
        {
          Require(DateTimeOffset.UtcNow < deadline, "The sweep ends within the timeout.");
          Thread.Sleep(10);
        }

        busyDone = Number(databasePath, "SELECT 1.0 * completed_items / total_items FROM job_subtasks WHERE job_id = 'job_busy';");
      }
      finally
      {
        scheduler.StopAsync().GetAwaiter().GetResult();
      }

      Require(Text(databasePath, "SELECT state || ':' || failed_items FROM jobs WHERE id = 'job_sweep';") == "completed:0", "The sweep completes with no failed item.");
      var started = DateTimeOffset.Parse(Text(databasePath, "SELECT started_at FROM job_subtasks WHERE job_id = 'job_sweep';")!, CultureInfo.InvariantCulture);
      var completed = DateTimeOffset.Parse(Text(databasePath, "SELECT completed_at FROM job_subtasks WHERE job_id = 'job_sweep';")!, CultureInfo.InvariantCulture);
      return (completed - started, (long)Number(databasePath, "SELECT COUNT(*) FROM minnex_item_aliases;"), busyDone);
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  /// <summary>
  /// A library of <see cref="Photos"/> photos found by a finished scan, each with its content hash and dHash; a copy has
  /// the bytes of the photo it copies. Returns the photos, in order.
  /// </summary>
  private static IReadOnlyList<string> Seed(string databasePath, string photosRoot)
  {
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString()))
    {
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
    }

    Directory.CreateDirectory(photosRoot);
    var keys = Enumerable.Range(0, Photos).Select(index => string.Create(CultureInfo.InvariantCulture, $"p{index:D5}")).ToArray();
    var revisions = LibraryTestRecords.SeedFiles(databasePath, "job_scan", photosRoot, keys.Select((key, index) => (key, $"photos/IMG_{index:D5}.jpg", 1_000_000L + index)).ToArray());
    var dhashes = new Random(17);
    var dhashOf = new Dictionary<int, long>();
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = """
          UPDATE jobs SET state = 'completed' WHERE id = 'job_scan';
          """;
      command.ExecuteNonQuery();
      command.CommandText = """
          INSERT INTO fingerprints (revision_id, content_hash, content_hash_hex, fast_hash, hash_status, bytes_hashed, hashed_at)
          VALUES ($revision, $blob, $hex, 0, 'complete', 1, $now);
          INSERT INTO perceptual_hashes (revision_id, dhash, phash, hash_version, hashed_at)
          VALUES ($revision, $dhash, 0, 1, $now);
          """;
      var revision = command.Parameters.Add("$revision", SqliteType.Text);
      var blob = command.Parameters.Add("$blob", SqliteType.Blob);
      var hex = command.Parameters.Add("$hex", SqliteType.Text);
      var dhash = command.Parameters.Add("$dhash", SqliteType.Integer);
      command.Parameters.AddWithValue("$now", LibraryTestRecords.SeededAt);
      for (var index = 0; index < Photos; index++)
      {
        var original = OriginalOf(index);
        if (!dhashOf.TryGetValue(original, out var value))
        {
          value = dhashes.NextInt64();
          dhashOf[original] = value;
        }

        var contentHash = string.Create(CultureInfo.InvariantCulture, $"{original:x64}");
        revision.Value = revisions[index];
        blob.Value = Convert.FromHexString(contentHash);
        hex.Value = contentHash;
        dhash.Value = value;
        command.ExecuteNonQuery();
      }

      transaction.Commit();
    }

    return keys.Select(key => $"{MinnexItems.IdPrefix}{key}").ToArray();
  }

  /// <summary>The photo whose bytes photo <paramref name="index"/> has: the one before it, one 10,005 before it, or itself.</summary>
  private static int OriginalOf(int index) =>
      index % 20 == 1 ? index - 1
      : index % 20 == 15 && index >= 10_005 ? index - 10_005
      : index;

  private static string? Text(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return command.ExecuteScalar() as string;
  }

  private static double Number(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return Convert.ToDouble(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>A stage of eight lanes whose every commit of eight items holds the writer for <see cref="BusyCommit"/>, as heavy commits of other stages do.</summary>
  private sealed class BusyWriterStage : IBatchStageExecutor
  {
    public StageId StageId => BusyStageId;

    public StageLaneProfile LaneProfile { get; } = new(8, 8);

    public IStageLane OpenLane(StageLaneContext context) => new SweepLane((items, _) => command =>
    {
      Thread.Sleep(BusyCommit);
      return items.Select(item => new StageItemResult(item.ItemId, new StageExecutionResult(Success: true, OutputFields: new Dictionary<string, string>(StringComparer.Ordinal), MinnexItemId: item.MinnexItemId))).ToArray();
    });
  }
}
