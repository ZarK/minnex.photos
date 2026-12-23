using System.Collections.Concurrent;
using System.Diagnostics;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>Interactive writes: their write turn goes first, and a long pipeline group commits early for them.</summary>
internal static class IntentWriteTurnTests
{
  public static void Run()
  {
    AnInteractiveTurnGoesBeforeWaitingPipelineTurns();
    InteractiveTurnsKeepTheirOrder();
    TheEngineWriterCommitsEarlyForAWaitingInteractiveWrite();
    CommitsLeaveTheCheckpointToTheWriterAfterItsTurn();
    Console.WriteLine("Intent write turn tests passed.");
  }

  private static void AnInteractiveTurnGoesBeforeWaitingPipelineTurns()
  {
    var path = Path.Combine(Path.GetTempPath(), "minnex.photos", "intent-turns", Guid.NewGuid().ToString("N"), "library.sqlite");
    var order = new ConcurrentQueue<string>();
    var holder = PipelineSqlite.TakeWriteTurn(path);
    Require(!PipelineSqlite.InteractiveWriteWaiting(path), "Nobody waits yet.");
    var baselinePipeline = PipelineSqlite.TicketsTaken(path).Pipeline;
    var pipeline = StartTaker(path, WriteTurnPriority.Pipeline, "pipeline", order);
    TestWait.Until(() => PipelineSqlite.TicketsTaken(path).Pipeline == baselinePipeline + 1, "The pipeline write should take its ticket before the interactive write arrives.");
    var interactive = StartTaker(path, WriteTurnPriority.Interactive, "interactive", order);
    TestWait.Until(() => PipelineSqlite.InteractiveWriteWaiting(path), "The interactive write should be waiting.");
    holder.Dispose();
    pipeline.Join();
    interactive.Join();

    Require(order.SequenceEqual(new[] { "interactive", "pipeline" }), $"The interactive turn goes before the pipeline turn that waited longer; got {string.Join(", ", order)}.");
    Require(!PipelineSqlite.InteractiveWriteWaiting(path), "Nobody waits once the turns are taken.");
  }

  private static void InteractiveTurnsKeepTheirOrder()
  {
    var path = Path.Combine(Path.GetTempPath(), "minnex.photos", "intent-turns", Guid.NewGuid().ToString("N"), "library.sqlite");
    var order = new ConcurrentQueue<string>();
    var holder = PipelineSqlite.TakeWriteTurn(path, WriteTurnPriority.Interactive);
    var takers = new List<Thread>();
    for (var index = 0; index < 4; index++)
    {
      takers.Add(StartTaker(path, WriteTurnPriority.Interactive, $"interactive-{index}", order));
      var expectedTickets = index + 2;
      TestWait.Until(() => PipelineSqlite.TicketsTaken(path).Interactive == expectedTickets, $"Interactive taker {index} should take ticket {expectedTickets - 1}.");
    }

    holder.Dispose();
    takers.ForEach(taker => taker.Join());
    Require(order.SequenceEqual(Enumerable.Range(0, 4).Select(index => $"interactive-{index}")), $"Interactive turns are granted in arrival order; got {string.Join(", ", order)}.");
  }

  /// <summary>
  /// A group of slow pipeline requests holds the write turn for seconds. An interactive write that
  /// starts waiting while the group runs gets the turn after the request being applied, and every
  /// request of the group still commits.
  /// </summary>
  private static void TheEngineWriterCommitsEarlyForAWaitingInteractiveWrite()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "intent-turns", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "library.sqlite");
    CreateDatabase(databasePath);
    var writer = new PipelineEngineWriter(
        databasePath,
        new PipelineJobPlanCache(_ => false),
        new PipelineStoreSettings("intent-test-worker", _ => TimeSpan.FromMinutes(5), 100, 1.0, _ => 1),
        () => DateTimeOffset.UtcNow,
        new PipelineWriterCallbacks((_, _) => true, () => { }, (_, _, _) => { }, _ => { }, _ => { }));
    // Each renewal names many item ids, so each request takes a while to apply.
    var ids = Enumerable.Range(0, 150_000).Select(index => $"item_{index}").ToArray();
    var requests = new List<Task>();
    var singleRequest = Stopwatch.StartNew();
    writer.RenewLeases(new[] { new PipelineLeaseRenewal(ids, TimeSpan.FromMinutes(1)) }).GetAwaiter().GetResult();
    var requestTime = singleRequest.Elapsed;

    using (PipelineSqlite.TakeWriteTurn(databasePath))
    {
      // Held, so every request queues into one group.
      for (var index = 0; index < 40; index++)
      {
        requests.Add(writer.RenewLeases(new[] { new PipelineLeaseRenewal(ids, TimeSpan.FromMinutes(1)) }));
      }

      Thread.Sleep(50);
    }

    // Let the group start, then wait for an interactive turn.
    Thread.Sleep(requestTime * 3);
    var waited = Stopwatch.StartNew();
    using (PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive))
    {
      waited.Stop();
    }

    Task.WaitAll(requests.ToArray(), TimeSpan.FromMinutes(2));
    writer.Close();
    TestFileSystem.DeleteDirectoryWithRetry(root);
    Require(requests.All(request => request.IsCompletedSuccessfully), "Every request of the group commits, before or after the interactive write.");
    var groupTime = requestTime * requests.Count;
    // Without the early commit the interactive write waits for nearly the whole group.
    Require(waited.Elapsed < groupTime / 2, $"The interactive write waits for about one request ({requestTime.TotalMilliseconds:F0} ms), not the group ({groupTime.TotalMilliseconds:F0} ms); it waited {waited.Elapsed.TotalMilliseconds:F0} ms.");
    Console.WriteLine($"Intent: an interactive write waited {waited.Elapsed.TotalMilliseconds:F0} ms behind a pipeline group of {requests.Count} requests of {requestTime.TotalMilliseconds:F0} ms each.");
  }

  /// <summary>
  /// A counted writer's commit copies nothing back into the database file, however much it wrote;
  /// the checkpoint it runs after releasing its turn does, once 1,000 pages were written since the last one.
  /// </summary>
  private static void CommitsLeaveTheCheckpointToTheWriterAfterItsTurn()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "intent-turns", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "library.sqlite");
    CreateDatabase(databasePath);
    using (var connection = PipelineSqlite.OpenInteractiveWriter(databasePath))
    {
      Require(Scalar(connection, "PRAGMA wal_autocheckpoint;") == 0, "A user intent connection never checkpoints inside a commit.");
      using (var writer = PipelineSqlite.OpenWriter(databasePath))
      {
        Require(Scalar(writer, "PRAGMA wal_autocheckpoint;") == 0, "The engine writer's connection never checkpoints inside a commit.");
      }

      using (var uncounted = PipelineSqlite.OpenReadWrite(databasePath))
      {
        Require(Scalar(uncounted, "PRAGMA wal_autocheckpoint;") == 0, "Every write connection disables automatic mid-commit checkpoints so the background WAL checkpoint controller manages checkpoints.");
      }

      Execute(connection, "CREATE TABLE checkpoint_probe (bytes BLOB NOT NULL); PRAGMA wal_checkpoint(TRUNCATE);");
      var sizeBefore = new FileInfo(databasePath).Length;
      WriteBlobs(connection, databasePath, 500);
      PipelineSqlite.CheckpointIfDue(connection, databasePath);
      Require(new FileInfo(databasePath).Length < sizeBefore + 1_048_576, "About 500 pages are not yet worth a checkpoint.");
      WriteBlobs(connection, databasePath, 1_500);
      Require(new FileInfo(databasePath).Length < sizeBefore + 1_048_576, "The commits copied nothing back into the database file.");
      PipelineSqlite.CheckpointIfDue(connection, databasePath);
      Require(new FileInfo(databasePath).Length > sizeBefore + 7_000_000, "The checkpoint after the turn copied both commits into the database file.");
    }

    TestFileSystem.DeleteDirectoryWithRetry(root);
  }

  /// <summary>One write transaction of about <paramref name="pages"/> pages, counted as a writer counts its commits.</summary>
  private static void WriteBlobs(SqliteConnection connection, string databasePath, int pages)
  {
    using (PipelineSqlite.TakeWriteTurn(databasePath))
    {
      using var transaction = connection.BeginTransaction(deferred: false);
      using var insert = connection.CreateCommand();
      insert.Transaction = transaction;
      insert.CommandText = "INSERT INTO checkpoint_probe (bytes) VALUES (randomblob(4000));";
      for (var index = 0; index < pages; index++)
      {
        insert.ExecuteNonQuery();
      }

      transaction.Commit();
      PipelineSqlite.NoteCommit(connection, databasePath);
    }
  }

  private static long Scalar(SqliteConnection connection, string sql)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static void Execute(SqliteConnection connection, string sql)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  private static void CreateDatabase(string path)
  {
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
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

  private static Thread StartTaker(string path, WriteTurnPriority priority, string name, ConcurrentQueue<string> order)
  {
    var thread = new Thread(() =>
    {
      using (PipelineSqlite.TakeWriteTurn(path, priority))
      {
        order.Enqueue(name);
        Thread.Sleep(20);
      }
    })
    {
      IsBackground = true,
    };
    thread.Start();
    return thread;
  }

  private static void WaitUntil(Func<bool> condition, string message)
  {
    var deadline = Stopwatch.StartNew();
    while (!condition())
    {
      if (deadline.Elapsed > TimeSpan.FromSeconds(10))
      {
        throw new InvalidOperationException(message);
      }

      Thread.Sleep(5);
    }
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
