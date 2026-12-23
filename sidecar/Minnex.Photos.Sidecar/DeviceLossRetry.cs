using Minnex.Node.Runtime;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Tries again the items a lost graphics device failed, and the photos that wait for the model runtime. Before the model
/// lanes made their sessions again after a loss, every later item of an import failed at once with the device's error;
/// those items sit in the library as failed, and the photos behind them as blocked. A photo whose model could not run is
/// blocked as waiting for the model runtime (<see cref="AiResults.ModelRuntimeWaitingReason"/>). A finished job that has
/// such items gets a rerun, once: of its failed items when the device failed them, else of its waiting items (the
/// pending scope, which takes the photos blocked behind them too); a job with both gets both. A job that already has a
/// rerun of that scope made after its last such item is left alone, and a chain of more than <see cref="MostReruns"/> such reruns stops, so a runtime that keeps
/// failing does not rerun the same photos for ever. It runs at each start and, while the model runtime can run, every
/// <see cref="Interval"/>.
/// </summary>
internal static class DeviceLossRetry
{
  /// <summary>How often the engine looks for such jobs while it runs.</summary>
  public static TimeSpan Interval { get; } = TimeSpan.FromMinutes(10);

  /// <summary>The most reruns in a row that this retry makes for the same photos.</summary>
  public const int MostReruns = 3;

  /// <summary>The reruns made, as pairs of the job and its rerun.</summary>
  public static IReadOnlyList<(string JobId, string RerunJobId)> Run(string databasePath, PipelineRerunService reruns, Action<string>? log = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    ArgumentNullException.ThrowIfNull(reruns);
    var made = new List<(string, string)>();
    foreach (var (jobId, lastFailure, scope) in JobsToRetry(databasePath))
    {
      var what = scope == RerunScope.Failed ? "the items that a lost graphics device failed" : "the photos that waited for the model runtime";
      try
      {
        var rerun = reruns.CreateRerun(new PipelineRerunCreationRequest(jobId, scope));
        made.Add((jobId, rerun.JobId));
        log?.Invoke($"Tries again {what} in {jobId}: {rerun.JobId}.");
      }
      catch (Exception ex) when (ex is PipelineJobCreationException or SqliteException or InvalidOperationException)
      {
        log?.Invoke($"Could not try again {what} in {jobId} (last at {lastFailure}): {ex.Message}");
      }
    }

    return made;
  }

  /// <summary>
  /// The finished jobs that have an item a lost device failed or a photo that waits for the model runtime, without a rerun
  /// made since the last of them, with the time of that last item and the scope of their rerun. The items are read
  /// through the index of items by state.
  /// </summary>
  private static IReadOnlyList<(string JobId, string LastItem, RerunScope Scope)> JobsToRetry(string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    var markers = string.Join(" OR ", ModelDeviceLoss.Markers.Select((_, index) => $"i.error_message LIKE '%' || $m{index} || '%'"));
    command.CommandText = $"""
        SELECT j.id, MAX(i.completed_at), 'failed'
        FROM jobs AS j
        CROSS JOIN job_subtasks AS s ON s.job_id = j.id
        CROSS JOIN job_subtask_items AS i ON i.subtask_id = s.id AND i.state = 'failed'
        WHERE j.type IN ('import', 'rerun')
          AND j.state IN ('completed', 'completed_with_errors', 'failed', 'cancelled')
          AND s.failed_items > 0
          AND ({markers})
        GROUP BY j.id
        UNION ALL
        SELECT j.id, MAX(i.completed_at), 'pending'
        FROM jobs AS j
        CROSS JOIN job_subtasks AS s ON s.job_id = j.id
        CROSS JOIN job_subtask_items AS i INDEXED BY idx_items_blocked_reason
            ON i.subtask_id = s.id AND i.state = 'blocked' AND i.blocked_reason = $waiting
        WHERE j.type IN ('import', 'rerun')
          AND j.state IN ('completed', 'completed_with_errors', 'failed', 'cancelled')
          AND s.blocked_items > 0
        GROUP BY j.id;
        """;
    for (var index = 0; index < ModelDeviceLoss.Markers.Count; index++)
    {
      command.Parameters.AddWithValue($"$m{index}", ModelDeviceLoss.Markers[index]);
    }

    command.Parameters.AddWithValue("$waiting", AiResults.ModelRuntimeWaitingReason);
    // A failed rerun takes the failed items and the photos blocked behind them; it does not take the waiting photos of
    // the job, so each scope is looked at on its own.
    var found = new List<(string JobId, string LastItem, RerunScope Scope)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        found.Add((reader.GetString(0), reader.IsDBNull(1) ? string.Empty : reader.GetString(1), reader.GetString(2) == "failed" ? RerunScope.Failed : RerunScope.Pending));
      }
    }

    var jobs = new List<(string, string, RerunScope)>();
    foreach (var (jobId, lastItem, scope) in found)
    {
      command.Parameters.Clear();
      command.CommandText = """
          SELECT EXISTS (SELECT 1 FROM jobs AS r WHERE r.source_job_id = $job AND r.rerun_scope = $scope AND r.created_at >= $lastItem);
          """;
      command.Parameters.AddWithValue("$job", jobId);
      command.Parameters.AddWithValue("$lastItem", lastItem);
      command.Parameters.AddWithValue("$scope", scope == RerunScope.Failed ? "failed" : "pending");
      if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0)
      {
        continue;
      }

      if (RerunsBefore(command, jobId) < MostReruns)
      {
        jobs.Add((jobId, lastItem, scope));
      }
    }

    return jobs;
  }

  /// <summary>How many reruns lead to <paramref name="jobId"/>: 0 for an import, 1 for its rerun, and so on.</summary>
  private static int RerunsBefore(SqliteCommand command, string jobId)
  {
    command.Parameters.Clear();
    command.CommandText = """
        WITH RECURSIVE chain(id, source, depth) AS (
          SELECT id, source_job_id, 0 FROM jobs WHERE id = $job
          UNION ALL
          SELECT j.id, j.source_job_id, chain.depth + 1 FROM jobs AS j JOIN chain ON j.id = chain.source WHERE chain.depth < 100
        )
        SELECT MAX(depth) FROM chain;
        """;
    command.Parameters.AddWithValue("$job", jobId);
    return Convert.ToInt32(command.ExecuteScalar() ?? 0, System.Globalization.CultureInfo.InvariantCulture);
  }
}
