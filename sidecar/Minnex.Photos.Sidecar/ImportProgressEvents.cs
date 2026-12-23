using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Pushes the progress of running imports onto the library event stream (engine contract 3.7):
/// <c>library.arrivals</c> with the new arrivals of a job (source, year and town each), and
/// <c>jobs.tallies</c> with the parts of a job's digest that changed since the last push. It looks
/// at the running imports twice a second, and once more after a job ends; the digest it reads is
/// the one the tallies route serves, so a push costs no more than a poll.
/// </summary>
internal sealed class ImportProgressEvents : IDisposable
{
  public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

  private readonly string databasePath;
  private readonly ImportDigestService digests;
  private readonly LibraryEvents events;
  private readonly Dictionary<string, Followed> followed = new(StringComparer.Ordinal);
  private readonly object gate = new();
  private readonly Timer timer;
  private bool disposed;

  public ImportProgressEvents(string databasePath, ImportDigestService digests, LibraryEvents events)
  {
    this.databasePath = databasePath;
    this.digests = digests;
    this.events = events;
    timer = new Timer(_ => Tick(), null, Timeout.Infinite, Timeout.Infinite);
  }

  public void Start() => timer.Change(Interval, Interval);

  /// <summary>Pushes what changed for every running import and every import that ended since the last look.</summary>
  public void Tick()
  {
    if (!Monitor.TryEnter(gate))
    {
      return;
    }

    try
    {
      if (disposed)
      {
        return;
      }

      IReadOnlyList<(string Id, bool Running)> jobs;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        jobs = ImportJobs(connection, followed.Keys);
      }

      foreach (var (jobId, running) in jobs)
      {
        if (!followed.TryGetValue(jobId, out var state))
        {
          followed[jobId] = state = new Followed();
        }

        PushArrivals(jobId, state);
        PushTallies(jobId, state);
        if (!running)
        {
          followed.Remove(jobId);
        }
      }
    }
    catch (Exception exception) when (exception is SqliteException or InvalidOperationException or IOException)
    {
      // A library that is being replaced or closed: the next look starts again.
    }
    finally
    {
      Monitor.Exit(gate);
    }
  }

  public void Dispose()
  {
    lock (gate)
    {
      disposed = true;
    }

    timer.Dispose();
  }

  private void PushArrivals(string jobId, Followed state)
  {
    if (digests.Arrivals(jobId, state.ArrivalSeq) is not { } feed)
    {
      return;
    }

    var newest = feed["newestSeq"]!.GetValue<long>();
    if (newest <= state.ArrivalSeq)
    {
      return;
    }

    state.ArrivalSeq = newest;
    var arrivals = feed["arrivals"]!.AsArray();
    if (arrivals.Count > 0)
    {
      events.Emit(LibraryEventNames.Arrivals, new JsonObject
      {
        ["jobId"] = jobId,
        ["newestSeq"] = newest,
        ["arrivals"] = arrivals.DeepClone(),
      });
    }
  }

  private void PushTallies(string jobId, Followed state)
  {
    // A digest that was not made again since the last look has nothing new to compare, copy or send.
    if (digests.TalliesIfNewer(jobId, state.Version, out var version) is not { } digest)
    {
      return;
    }

    state.Version = version;
    var changed = new JsonObject { ["jobId"] = jobId };
    foreach (var (key, value) in digest)
    {
      var text = value?.ToJsonString() ?? "null";
      if (state.Parts.TryGetValue(key, out var previous) && previous == text)
      {
        continue;
      }

      state.Parts[key] = text;
      if (key != "jobId")
      {
        changed[key] = value?.DeepClone();
      }
    }

    if (changed.Count > 1)
    {
      events.Emit(LibraryEventNames.JobTallies, changed);
    }
  }

  /// <summary>
  /// The imports that are not finished, and the followed ones with the state they have now. An import that a rerun
  /// goes on with (a paused import resumed) runs while the rerun does: its photos keep arriving in it.
  /// </summary>
  private static IReadOnlyList<(string Id, bool Running)> ImportJobs(SqliteConnection connection, IEnumerable<string> followedIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        WITH continued AS (
            SELECT source_job_id AS id FROM jobs
            WHERE type = 'rerun' AND source_job_id IS NOT NULL AND state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled'))
        SELECT j.id, j.state, j.id IN (SELECT id FROM continued) FROM jobs AS j
        WHERE (j.type = 'import' AND (j.state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled') OR j.id IN (SELECT id FROM continued)))
           OR j.id IN (SELECT value FROM json_each($followed));
        """;
    command.Parameters.AddWithValue("$followed", System.Text.Json.JsonSerializer.Serialize(followedIds));
    var jobs = new List<(string, bool)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      jobs.Add((reader.GetString(0), !PipelineJobStateValues.IsTerminal(reader.GetString(1)) || reader.GetBoolean(2)));
    }

    return jobs;
  }

  private sealed class Followed
  {
    public long ArrivalSeq { get; set; }

    /// <summary>The version of the digest last compared, or -1 before the first.</summary>
    public long Version { get; set; } = -1;

    public Dictionary<string, string> Parts { get; } = new(StringComparer.Ordinal);
  }
}
