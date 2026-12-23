using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>Outcome of pruning transient <c>job_subtask_items</c> rows from terminal jobs.</summary>
public sealed record JobSubtaskItemPruneResult(
    int DeletedRows,
    int BatchesRun,
    bool HasMore,
    int AutoVacuumMode,
    long FreelistBefore,
    long FreelistAfter);

/// <summary>
/// Prunes transient completed work-queue rows from <c>job_subtask_items</c> after a job reaches a terminal state
/// while preserving <c>jobs</c>, <c>job_subtasks</c>, <c>subtask_counts</c>, <c>job_events</c>, <c>job_warnings</c>,
/// and any <c>failed</c>/<c>blocked</c> item diagnostics needed for troubleshooting and retry-failed flows.
/// </summary>
public static class JobSubtaskItemPruning
{
  /// <summary>Maximum rows deleted in a single SQL statement to keep write transactions bounded.</summary>
  public const int DefaultBatchSize = 2000;

  /// <summary>Maximum batches run during engine startup cleanup (up to 100,000 rows).</summary>
  public const int DefaultStartupMaxBatches = 50;

  /// <summary>Maximum freelist pages returned to the OS during a single startup incremental vacuum pass.</summary>
  public const int DefaultIncrementalVacuumPages = 1024;

  /// <summary>SQLite <c>PRAGMA auto_vacuum</c> value for incremental vacuuming.</summary>
  public const int AutoVacuumIncremental = 2;

  internal const string SelectDeletableIdsBySubtaskSql = """
      SELECT id
      FROM job_subtask_items
      WHERE subtask_id = $subtaskId
        AND (
          (state = 'completed' AND (
            $preserveIncompleteItems = 0
            OR NOT EXISTS (
              SELECT 1
              FROM job_subtask_items AS sibling
              WHERE sibling.job_id = $jobId
                AND sibling.item_index = job_subtask_items.item_index
                AND sibling.state IN ('failed', 'blocked')
            )
          ))
          OR ($includeCancelled = 1 AND state IN ('ready', 'queued', 'active'))
        )
      LIMIT $batchSize
      """;

  /// <summary>
  /// Bounded startup cleanup for libraries that accumulated historical completed <c>job_subtask_items</c> rows.
  /// Checks <c>jobs.items_pruned = 0</c> first so already-pruned libraries skip in under 1 ms without acquiring
  /// a write lock. Deletes per subtask via <c>idx_items_claim(subtask_id, state, item_index)</c> in short per-batch
  /// transactions, preserves completed upstream items whose <c>item_index</c> still has a <c>failed</c> or <c>blocked</c>
  /// sibling row on <c>completed_with_errors</c>/<c>failed</c> jobs so retry-failed flows retain upstream <c>output_fields</c>,
  /// marks each exhausted terminal job <c>items_pruned = 1</c>, and runs bounded <c>PRAGMA incremental_vacuum(N)</c>
  /// when the database uses <c>auto_vacuum = INCREMENTAL</c>.
  /// </summary>
  public static JobSubtaskItemPruneResult PruneHistoricalAndVacuum(
      string databasePath,
      int batchSize = DefaultBatchSize,
      int maxBatches = DefaultStartupMaxBatches,
      int maxVacuumPages = DefaultIncrementalVacuumPages,
      CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    var safeBatchSize = Math.Max(1, batchSize);
    var safeMaxBatches = Math.Max(1, maxBatches);
    var safeVacuumPages = Math.Max(1, maxVacuumPages);

    var unprunedJobs = new List<(string JobId, bool IsCancelled, bool HasFailuresOrBlocks, List<string> SubtaskIds)>();
    int initialAutoVacuumMode;
    long initialFreelist;
    using (var readConnection = PipelineSqlite.OpenRead(databasePath))
    using (var readCommand = readConnection.CreateCommand())
    {
      readCommand.CommandText = """
          SELECT id, state
          FROM jobs
          WHERE state IN ('completed', 'completed_with_errors', 'failed', 'cancelled')
            AND items_pruned = 0
          ORDER BY completed_at ASC, id ASC;
          """;
      using (var reader = readCommand.ExecuteReader())
      {
        while (reader.Read())
        {
          var state = reader.GetString(1);
          unprunedJobs.Add((
              reader.GetString(0),
              string.Equals(state, "cancelled", StringComparison.Ordinal),
              state is "completed_with_errors" or "failed",
              new List<string>()));
        }
      }

      if (unprunedJobs.Count == 0)
      {
        readCommand.CommandText = "PRAGMA auto_vacuum;";
        initialAutoVacuumMode = Convert.ToInt32(readCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        readCommand.CommandText = "PRAGMA freelist_count;";
        initialFreelist = Convert.ToInt64(readCommand.ExecuteScalar(), CultureInfo.InvariantCulture);
        return new JobSubtaskItemPruneResult(0, 0, false, initialAutoVacuumMode, initialFreelist, initialFreelist);
      }

      for (var index = 0; index < unprunedJobs.Count; index++)
      {
        readCommand.Parameters.Clear();
        readCommand.CommandText = "SELECT id FROM job_subtasks WHERE job_id = $jobId ORDER BY id ASC;";
        readCommand.Parameters.AddWithValue("$jobId", unprunedJobs[index].JobId);
        using var subReader = readCommand.ExecuteReader();
        while (subReader.Read())
        {
          unprunedJobs[index].SubtaskIds.Add(subReader.GetString(0));
        }
      }
    }

    var totalDeleted = 0;
    var batchesRun = 0;
    var hasMore = false;

    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    {
      for (var jobIndex = 0; jobIndex < unprunedJobs.Count; jobIndex++)
      {
        var (jobId, isCancelled, preserveIncompleteItems, subtaskIds) = unprunedJobs[jobIndex];
        var jobExhausted = true;

        for (var subIndex = 0; subIndex < subtaskIds.Count; subIndex++)
        {
          var subtaskId = subtaskIds[subIndex];
          while (batchesRun < safeMaxBatches)
          {
            if (cancellationToken.IsCancellationRequested)
            {
              hasMore = true;
              jobExhausted = false;
              break;
            }

            int deleted;
            using (var turn = PipelineSqlite.TakeWriteTurn(databasePath))
            using (var transaction = connection.BeginTransaction(deferred: false))
            using (var command = connection.CreateCommand())
            {
              command.Transaction = transaction;
              command.CommandText = $"""
                  DELETE FROM job_subtask_items
                  WHERE id IN (
                    {SelectDeletableIdsBySubtaskSql}
                  );
                  """;
              command.Parameters.AddWithValue("$subtaskId", subtaskId);
              command.Parameters.AddWithValue("$jobId", jobId);
              command.Parameters.AddWithValue("$preserveIncompleteItems", preserveIncompleteItems && !isCancelled ? 1 : 0);
              command.Parameters.AddWithValue("$includeCancelled", isCancelled ? 1 : 0);
              command.Parameters.AddWithValue("$batchSize", safeBatchSize);
              deleted = command.ExecuteNonQuery();
              transaction.Commit();
            }

            batchesRun++;
            totalDeleted += deleted;
            if (deleted < safeBatchSize)
            {
              break;
            }

            if (batchesRun >= safeMaxBatches)
            {
              hasMore = true;
              jobExhausted = false;
              break;
            }
          }

          if (!jobExhausted)
          {
            break;
          }

          if (batchesRun >= safeMaxBatches && subIndex < subtaskIds.Count - 1)
          {
            hasMore = true;
            jobExhausted = false;
            break;
          }
        }

        if (jobExhausted)
        {
          using var turn = PipelineSqlite.TakeWriteTurn(databasePath);
          using var transaction = connection.BeginTransaction(deferred: false);
          using var command = connection.CreateCommand();
          command.Transaction = transaction;
          command.CommandText = "UPDATE jobs SET items_pruned = 1 WHERE id = $jobId;";
          command.Parameters.AddWithValue("$jobId", jobId);
          command.ExecuteNonQuery();
          transaction.Commit();
        }

        if (hasMore || batchesRun >= safeMaxBatches || cancellationToken.IsCancellationRequested)
        {
          if (batchesRun >= safeMaxBatches && !hasMore)
          {
            hasMore = jobIndex < unprunedJobs.Count - 1;
          }

          break;
        }
      }

      int autoVacuumMode = 0;
      long freelistBefore = 0;
      long freelistAfter = 0;
      if (!cancellationToken.IsCancellationRequested)
      {
        using var vacuumTurn = PipelineSqlite.TakeWriteTurn(databasePath);
        (autoVacuumMode, freelistBefore, freelistAfter) = RunIncrementalVacuumIfEnabled(connection, safeVacuumPages);
      }

      return new JobSubtaskItemPruneResult(totalDeleted, batchesRun, hasMore, autoVacuumMode, freelistBefore, freelistAfter);
    }
  }

  /// <summary>
  /// Runs bounded <c>PRAGMA incremental_vacuum(N)</c> when <c>PRAGMA auto_vacuum</c> is set to <c>INCREMENTAL</c> (2)
  /// and there are free pages to return to the operating system.
  /// </summary>
  internal static (int AutoVacuumMode, long FreelistBefore, long FreelistAfter) RunIncrementalVacuumIfEnabled(
      SqliteConnection connection,
      int maxPages = DefaultIncrementalVacuumPages)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var safePages = Math.Max(1, maxPages);
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA auto_vacuum;";
    var mode = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);

    command.CommandText = "PRAGMA freelist_count;";
    var freelistBefore = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    if (mode != AutoVacuumIncremental || freelistBefore <= 0)
    {
      return (mode, freelistBefore, freelistBefore);
    }

    command.CommandText = string.Create(CultureInfo.InvariantCulture, $"PRAGMA incremental_vacuum({safePages});");
    command.ExecuteNonQuery();

    command.CommandText = "PRAGMA freelist_count;";
    var freelistAfter = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    return (mode, freelistBefore, freelistAfter);
  }

  /// <summary>Runs bounded historical pruning at startup and emits one structured JSON log line when rows or pages are reclaimed.</summary>
  public static void RunStartupCleanup(string databasePath, CancellationToken cancellationToken = default)
  {
    var clock = Stopwatch.StartNew();
    try
    {
      var result = PruneHistoricalAndVacuum(databasePath, cancellationToken: cancellationToken);
      if (result.DeletedRows > 0 || result.FreelistAfter < result.FreelistBefore)
      {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
          @event = "jobs.items.pruned",
          deletedRows = result.DeletedRows,
          batchesRun = result.BatchesRun,
          hasMore = result.HasMore,
          autoVacuumMode = result.AutoVacuumMode,
          freelistBefore = result.FreelistBefore,
          freelistAfter = result.FreelistAfter,
          milliseconds = clock.ElapsedMilliseconds,
        }));
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or InvalidOperationException or OperationCanceledException)
    {
      Console.Error.WriteLine($"Completed job item pruning skipped: {ex.Message}");
    }
  }
}
