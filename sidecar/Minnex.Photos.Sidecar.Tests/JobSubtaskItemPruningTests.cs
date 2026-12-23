using System.Globalization;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>Tests for completed <c>job_subtask_items</c> pruning and incremental auto-vacuum hygiene (#322).</summary>
internal static class JobSubtaskItemPruningTests
{
  public static void Run()
  {
    NewDatabaseUsesIncrementalAutoVacuum();
    TerminalJobPruningPreservesSummariesAndDiagnostics();
    CancelledJobPrunesAbandonedQueueRows();
    BoundedBatchingAndIncrementalVacuumReclaimPages();
    AlreadyPrunedJobsSkipWithoutRunningBatches();
    PreservesUpstreamCompletedItemsForRetryFailedAndUsesClaimIndex();
    Console.WriteLine("Job subtask item pruning tests passed.");
  }

  private static void NewDatabaseUsesIncrementalAutoVacuum()
  {
    using var temp = new TempDir();
    var dbPath = Path.Combine(temp.Path, "fresh.sqlite");
    var bootstrap = DatabaseBootstrap.Run(dbPath, null);
    Require(bootstrap.Ready, $"Expected bootstrap ready, got: {bootstrap.ErrorMessage}");

    using var connection = OpenReadOnly(dbPath);
    using var cmd = connection.CreateCommand();
    cmd.CommandText = "PRAGMA auto_vacuum;";
    var mode = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    Require(mode == JobSubtaskItemPruning.AutoVacuumIncremental, $"Expected auto_vacuum=2 (INCREMENTAL), got {mode}.");
  }

  private static void TerminalJobPruningPreservesSummariesAndDiagnostics()
  {
    using var temp = new TempDir();
    var dbPath = Path.Combine(temp.Path, "prune.sqlite");
    Require(DatabaseBootstrap.Run(dbPath, null).Ready, "Bootstrap failed.");

    using (var conn = PipelineSqlite.OpenReadWrite(dbPath))
    using (var cmd = conn.CreateCommand())
    {
      SeedJob(cmd, "job_done", "completed_with_errors", total: 4, completed: 2, failed: 1);
      SeedItem(cmd, "item_d1", "sub_job_done", "job_done", 0, "completed");
      SeedItem(cmd, "item_d2", "sub_job_done", "job_done", 1, "completed");
      SeedItem(cmd, "item_f1", "sub_job_done", "job_done", 2, "failed", "corrupt header");
      SeedItem(cmd, "item_b1", "sub_job_done", "job_done", 3, "blocked", "disk offline");

      SeedJob(cmd, "job_run", "running", total: 2, completed: 1, failed: 0);
      SeedItem(cmd, "item_r1", "sub_job_run", "job_run", 0, "completed");
      SeedItem(cmd, "item_r2", "sub_job_run", "job_run", 1, "ready");
    }

    var result = JobSubtaskItemPruning.PruneHistoricalAndVacuum(dbPath);
    Require(result.DeletedRows == 2, $"Expected 2 completed rows deleted from terminal job, got {result.DeletedRows}.");
    Require(!result.HasMore, "Expected HasMore=false.");

    using var verify = OpenReadOnly(dbPath);
    Require(Count(verify, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_done' AND state = 'completed';") == 0, "Completed rows should be gone.");
    Require(Count(verify, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_done' AND state = 'failed';") == 1, "Failed diagnostic row must be preserved.");
    Require(Count(verify, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_done' AND state = 'blocked';") == 1, "Blocked diagnostic row must be preserved.");
    Require(Count(verify, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_run';") == 2, "Running job rows must never be pruned.");

    // Summary counts on jobs and job_subtasks must remain intact for Activity history.
    Require(Count(verify, "SELECT completed_items FROM jobs WHERE id = 'job_done';") == 2, "jobs.completed_items must stay intact.");
    Require(Count(verify, "SELECT failed_items FROM jobs WHERE id = 'job_done';") == 1, "jobs.failed_items must stay intact.");
    Require(Count(verify, "SELECT completed_items FROM job_subtasks WHERE id = 'sub_job_done';") == 2, "job_subtasks.completed_items must stay intact.");
    Require(Count(verify, "SELECT failed_items FROM job_subtasks WHERE id = 'sub_job_done';") == 1, "job_subtasks.failed_items must stay intact.");
  }

  private static void CancelledJobPrunesAbandonedQueueRows()
  {
    using var temp = new TempDir();
    var dbPath = Path.Combine(temp.Path, "cancel.sqlite");
    Require(DatabaseBootstrap.Run(dbPath, null).Ready, "Bootstrap failed.");

    using (var conn = PipelineSqlite.OpenReadWrite(dbPath))
    using (var cmd = conn.CreateCommand())
    {
      SeedJob(cmd, "job_cancel", "cancelled", total: 5, completed: 1, failed: 1);
      SeedItem(cmd, "c_done", "sub_job_cancel", "job_cancel", 0, "completed");
      SeedItem(cmd, "c_ready", "sub_job_cancel", "job_cancel", 1, "ready");
      SeedItem(cmd, "c_queued", "sub_job_cancel", "job_cancel", 2, "queued");
      SeedItem(cmd, "c_active", "sub_job_cancel", "job_cancel", 3, "active");
      SeedItem(cmd, "c_fail", "sub_job_cancel", "job_cancel", 4, "failed", "read error");
    }

    var result = JobSubtaskItemPruning.PruneHistoricalAndVacuum(dbPath);
    Require(result.DeletedRows == 4, $"Expected 4 rows deleted from cancelled job, got {result.DeletedRows}.");

    using var verify = OpenReadOnly(dbPath);
    Require(Count(verify, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_cancel' AND state = 'failed';") == 1, "Failed row on cancelled job must stay intact.");
    Require(Count(verify, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_cancel';") == 1, "Only failed row should remain.");
  }

  private static void BoundedBatchingAndIncrementalVacuumReclaimPages()
  {
    using var temp = new TempDir();
    var dbPath = Path.Combine(temp.Path, "vacuum.sqlite");
    Require(DatabaseBootstrap.Run(dbPath, null).Ready, "Bootstrap failed.");

    using (var conn = PipelineSqlite.OpenReadWrite(dbPath))
    using (var tx = conn.BeginTransaction())
    using (var cmd = conn.CreateCommand())
    {
      cmd.Transaction = tx;
      SeedJob(cmd, "job_bulk", "completed", total: 400, completed: 400, failed: 0);
      var bigPayload = new string('x', 1024);
      for (var i = 0; i < 400; i++)
      {
        cmd.Parameters.Clear();
        cmd.CommandText = """
            INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, item_index, state, error_message, created_at, completed_at)
            VALUES ($id, 'sub_job_bulk', 'job_bulk', $path, $idx, 'completed', $err, '2026-12-01T10:00:00Z', '2026-12-01T10:01:00Z');
            """;
        cmd.Parameters.AddWithValue("$id", $"bulk_{i}");
        cmd.Parameters.AddWithValue("$path", $"/sample/file_{i}.jpg");
        cmd.Parameters.AddWithValue("$idx", i);
        cmd.Parameters.AddWithValue("$err", bigPayload);
        cmd.ExecuteNonQuery();
      }

      tx.Commit();
    }

    var firstPass = JobSubtaskItemPruning.PruneHistoricalAndVacuum(dbPath, batchSize: 100, maxBatches: 2, maxVacuumPages: 512);
    Require(firstPass.DeletedRows == 200, $"Expected 200 deleted in bounded pass, got {firstPass.DeletedRows}.");
    Require(firstPass.BatchesRun == 2, $"Expected 2 batches, got {firstPass.BatchesRun}.");
    Require(firstPass.HasMore, "Expected HasMore=true when capped at 2 batches.");

    var secondPass = JobSubtaskItemPruning.PruneHistoricalAndVacuum(dbPath, batchSize: 100, maxBatches: 10, maxVacuumPages: 4096);
    Require(secondPass.DeletedRows == 200, $"Expected remaining 200 deleted, got {secondPass.DeletedRows}.");
    Require(!secondPass.HasMore, "Expected HasMore=false on second pass.");
    Require(secondPass.AutoVacuumMode == JobSubtaskItemPruning.AutoVacuumIncremental, "Expected incremental auto_vacuum.");
    Require(secondPass.FreelistBefore > 0 && secondPass.FreelistAfter < secondPass.FreelistBefore,
        $"Expected incremental_vacuum to reclaim pages: before={secondPass.FreelistBefore}, after={secondPass.FreelistAfter}.");
  }

  private static void AlreadyPrunedJobsSkipWithoutRunningBatches()
  {
    using var temp = new TempDir();
    var dbPath = Path.Combine(temp.Path, "skip.sqlite");
    Require(DatabaseBootstrap.Run(dbPath, null).Ready, "Bootstrap failed.");

    using (var conn = PipelineSqlite.OpenReadWrite(dbPath))
    using (var cmd = conn.CreateCommand())
    {
      SeedJob(cmd, "job_done_once", "completed", total: 2, completed: 2, failed: 0);
      SeedItem(cmd, "s1", "sub_job_done_once", "job_done_once", 0, "completed");
      SeedItem(cmd, "s2", "sub_job_done_once", "job_done_once", 1, "completed");
    }

    var first = JobSubtaskItemPruning.PruneHistoricalAndVacuum(dbPath);
    Require(first.DeletedRows == 2 && first.BatchesRun == 1 && !first.HasMore, $"First pass should prune both rows; got deleted={first.DeletedRows}, batches={first.BatchesRun}.");

    using (var verify = OpenReadOnly(dbPath))
    {
      Require(Count(verify, "SELECT items_pruned FROM jobs WHERE id = 'job_done_once';") == 1, "Exhausted terminal job must be marked items_pruned = 1.");
    }

    var second = JobSubtaskItemPruning.PruneHistoricalAndVacuum(dbPath);
    Require(second.DeletedRows == 0 && second.BatchesRun == 0 && !second.HasMore, $"Subsequent startup must skip already-pruned jobs with 0 batches; got deleted={second.DeletedRows}, batches={second.BatchesRun}.");
  }

  private static void PreservesUpstreamCompletedItemsForRetryFailedAndUsesClaimIndex()
  {
    using var temp = new TempDir();
    var dbPath = Path.Combine(temp.Path, "upstream.sqlite");
    Require(DatabaseBootstrap.Run(dbPath, null).Ready, "Bootstrap failed.");

    using (var conn = PipelineSqlite.OpenReadWrite(dbPath))
    using (var cmd = conn.CreateCommand())
    {
      SeedJob(cmd, "job_partial", "completed_with_errors", total: 2, completed: 1, failed: 1);
      cmd.CommandText = """
          INSERT INTO job_subtasks (id, job_id, stage_id, display_name, execution_class, state,
                                    total_items, ready_items, queued_items, active_items, completed_items, failed_items, blocked_items,
                                    blocked_reasons, created_at)
          VALUES ('sub_downstream', 'job_partial', 'metadata_extraction', 'Extract', 'streaming-item-worker', 'completed_with_errors',
                  2, 0, 0, 0, 1, 1, 0, '{}', '2026-12-01T10:00:00Z');
          """;
      cmd.ExecuteNonQuery();

      // item_index 0 completed in both discovery and metadata_extraction -> both deletable.
      SeedItem(cmd, "u0_disc", "sub_job_partial", "job_partial", 0, "completed");
      SeedItem(cmd, "u0_ext", "sub_downstream", "job_partial", 0, "completed");

      // item_index 1 completed in discovery, failed in metadata_extraction -> upstream discovery row must stay for RerunScope.Failed!
      SeedItem(cmd, "u1_disc", "sub_job_partial", "job_partial", 1, "completed");
      SeedItem(cmd, "u1_ext", "sub_downstream", "job_partial", 1, "failed", "exiftool crash");
    }

    using (var eqpConn = OpenReadOnly(dbPath))
    using (var eqpCmd = eqpConn.CreateCommand())
    {
      eqpCmd.CommandText = "EXPLAIN QUERY PLAN " + JobSubtaskItemPruning.SelectDeletableIdsBySubtaskSql;
      eqpCmd.Parameters.AddWithValue("$subtaskId", "sub_job_partial");
      eqpCmd.Parameters.AddWithValue("$jobId", "job_partial");
      eqpCmd.Parameters.AddWithValue("$preserveIncompleteItems", 1);
      eqpCmd.Parameters.AddWithValue("$includeCancelled", 0);
      eqpCmd.Parameters.AddWithValue("$batchSize", 100);
      var planSteps = new List<string>();
      using var reader = eqpCmd.ExecuteReader();
      while (reader.Read())
      {
        planSteps.Add(reader.GetString(3));
      }

      var plan = string.Join(" | ", planSteps);
      Require(planSteps.All(step => !step.StartsWith("SCAN", StringComparison.Ordinal)), $"Expected zero full-table SCANs in pruning selector; got: {plan}");
      Require(plan.Contains("idx_items_claim", StringComparison.Ordinal) && plan.Contains("idx_items_job_incomplete", StringComparison.Ordinal),
          $"Expected idx_items_claim and idx_items_job_incomplete in pruning selector; got: {plan}");
    }

    var result = JobSubtaskItemPruning.PruneHistoricalAndVacuum(dbPath);
    Require(result.DeletedRows == 2, $"Expected only the 2 rows of fully completed item_index 0 deleted; got {result.DeletedRows}.");

    using var verify = OpenReadOnly(dbPath);
    Require(Count(verify, "SELECT COUNT(*) FROM job_subtask_items WHERE id = 'u1_disc';") == 1, "Upstream completed row for failed item_index 1 must be preserved.");
    Require(Count(verify, "SELECT COUNT(*) FROM job_subtask_items WHERE id = 'u1_ext';") == 1, "Failed downstream row for item_index 1 must be preserved.");
    Require(Count(verify, "SELECT COUNT(*) FROM job_subtask_items WHERE item_index = 0;") == 0, "Fully completed item_index 0 rows must be deleted.");
  }

  private static void SeedJob(SqliteCommand cmd, string jobId, string state, int total, int completed, int failed)
  {
    cmd.Parameters.Clear();
    cmd.CommandText = """
        INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, profile, parallelism_config,
                          created_at, total_items, completed_items, failed_items, warning_count, error_count)
        VALUES ($id, 'import', 'Test job', $state, '["discovery"]', '[]', '{}', 'standard', '{}',
                '2026-12-01T10:00:00Z', $total, $completed, $failed, 0, $failed);
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, execution_class, state,
                                  total_items, ready_items, queued_items, active_items, completed_items, failed_items, blocked_items,
                                  blocked_reasons, created_at)
        VALUES ($subId, $id, 'discovery', 'Discovery', 'streaming-item-worker', $state,
                $total, 0, 0, 0, $completed, $failed, 0, '{}', '2026-12-01T10:00:00Z');
        """;
    cmd.Parameters.AddWithValue("$id", jobId);
    cmd.Parameters.AddWithValue("$subId", $"sub_{jobId}");
    cmd.Parameters.AddWithValue("$state", state);
    cmd.Parameters.AddWithValue("$total", total);
    cmd.Parameters.AddWithValue("$completed", completed);
    cmd.Parameters.AddWithValue("$failed", failed);
    cmd.ExecuteNonQuery();
  }

  private static void SeedItem(SqliteCommand cmd, string id, string subtaskId, string jobId, int index, string state, string? error = null)
  {
    cmd.Parameters.Clear();
    cmd.CommandText = """
        INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, item_index, state, error_message, created_at)
        VALUES ($id, $sub, $job, '/sample/photo.jpg', $idx, $state, $err, '2026-12-01T10:00:00Z');
        """;
    cmd.Parameters.AddWithValue("$id", id);
    cmd.Parameters.AddWithValue("$sub", subtaskId);
    cmd.Parameters.AddWithValue("$job", jobId);
    cmd.Parameters.AddWithValue("$idx", index);
    cmd.Parameters.AddWithValue("$state", state);
    cmd.Parameters.AddWithValue("$err", error is null ? DBNull.Value : error);
    cmd.ExecuteNonQuery();
  }

  private static SqliteConnection OpenReadOnly(string path)
  {
    var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    conn.Open();
    return conn;
  }

  private static long Count(SqliteConnection conn, string sql)
  {
    using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class TempDir : IDisposable
  {
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minnex-prune-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public void Dispose()
    {
      SqliteConnection.ClearAllPools();
      try { Directory.Delete(Path, recursive: true); } catch { }
    }
  }
}
