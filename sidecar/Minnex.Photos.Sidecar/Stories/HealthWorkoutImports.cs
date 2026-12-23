using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// Brings the workouts of Minnex Health into the library. Health is asked now and then whether its workouts changed (one
/// small call); when they did, or an hour has passed, its workouts are listed page by page and each one that is new,
/// changed or gone since it was read becomes an item of a <c>read_tracks</c> job, which <c>merge_workouts</c> follows
/// like any track import. A job takes a limited number of workouts, so a large store comes in as a series of small
/// jobs taken from the queue one listing made, and none starts while the last one runs. When Health does not run,
/// nothing is lost and nothing happens: the reason is kept (<see cref="Reason"/>) and the next round asks again.
/// </summary>
/// <remarks>
/// A workout that fails to be read waits before it is queued again, an hour at first and twice as long at each
/// attempt up to a day, and does not hold back the others. A listing that cannot be trusted removes nothing: one whose
/// total differs from the workouts it gave, and one that would remove all the workouts read or more than half of them,
/// until a second listing, at the next round, says the same. The counts that mark Health's workouts do not change for an
/// edit of a workout, so an edit that keeps them is seen at the next full listing, within the hour.
/// </remarks>
internal sealed class HealthWorkoutImports(
    string databasePath,
    HealthLink link,
    PipelineJobCreationService creation,
    PipelineSchedulerService scheduler,
    int pageSize = HealthWorkoutImports.PageSize,
    int workoutsPerJob = HealthWorkoutImports.WorkoutsPerJob,
    Func<DateTime>? utcNow = null) : IAsyncDisposable
{
  public const string JobName = "Workouts from Health";
  public const int PageSize = 200;
  public const int WorkoutsPerJob = 500;

  private static readonly TimeSpan Round = TimeSpan.FromMinutes(3);
  private static readonly TimeSpan FullCheck = TimeSpan.FromHours(1);

  private readonly CancellationTokenSource stopping = new();
  private readonly Func<DateTime> now = utcNow ?? (() => DateTime.UtcNow);
  private readonly Queue<(string Path, string Signature)> queue = new();
  private HashSet<string> heldRemovals = new(StringComparer.Ordinal);
  private DateTime? listedAt;
  private bool healthReached;
  private Task? running;

  /// <summary>What was last stored about Health's workouts: the mark that says they did not change.</summary>
  public static LibrarySchemaPart SchemaPart { get; } = new("health-workouts", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS health_workout_mark (
            id INTEGER PRIMARY KEY CHECK (id = 1),
            mark TEXT NOT NULL,
            marked_at TEXT NOT NULL
    );
    """,
    """
    CREATE TABLE IF NOT EXISTS health_workout_attempts (
            path TEXT PRIMARY KEY,
            signature TEXT NOT NULL,
            attempts INTEGER NOT NULL,
            retry_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
  });

  /// <summary>Why Health could not be read at the last round; null when it could.</summary>
  public string? Reason { get; private set; }

  public void Start() => running = Task.Run(async () =>
  {
    using var _ = PipelineSqlite.BeginBackgroundScope();
    await LoopAsync(stopping.Token).ConfigureAwait(false);
  });

  public async ValueTask DisposeAsync()
  {
    await stopping.CancelAsync().ConfigureAwait(false);
    if (running is not null)
    {
      try
      {
        await running.ConfigureAwait(false);
      }
      catch (OperationCanceledException)
      {
      }
    }

    stopping.Dispose();
  }

  private async Task LoopAsync(CancellationToken cancellationToken)
  {
    while (!cancellationToken.IsCancellationRequested)
    {
      try
      {
        await RunOnceAsync(cancellationToken).ConfigureAwait(false);
        await Task.Delay(Round, cancellationToken).ConfigureAwait(false);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        // Whatever goes wrong with Health, the library goes on, and asks again in a while.
        Console.Error.WriteLine($"The workouts of Minnex Health could not be read now: {ex.Message}");
        await Task.Delay(Round, cancellationToken).ConfigureAwait(false);
      }
    }
  }

  /// <summary>One round: the number of workouts it queued to be read or removed; 0 when none changed, a job still runs, or Health cannot be reached.</summary>
  public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
  {
    if (JobRuns())
    {
      return 0;
    }

    ForgetSettledAttempts();
    try
    {
      var profile = await link.CallAsync(api => api.ProfileAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
      healthReached = true;
      Reason = null;
      if (queue.Count > 0)
      {
        return QueueJob();
      }

      var mark = MarkOf(profile);
      if (mark is not null && mark == StoredMark() && listedAt is { } at && now() - at < FullCheck)
      {
        return 0;
      }

      var listed = await ListAsync(cancellationToken).ConfigureAwait(false);
      if (listed is null)
      {
        return 0;
      }

      listedAt = now();
      foreach (var item in Differences(listed))
      {
        queue.Enqueue(item);
      }

      if (queue.Count == 0)
      {
        if (heldRemovals.Count > 0)
        {
          // A second listing has to agree before workouts are removed.
          listedAt = null;
        }
        else if (mark is not null)
        {
          Store(mark);
        }

        return 0;
      }

      return QueueJob();
    }
    catch (HealthAbsentException ex)
    {
      if (Reason != ex.Message && (healthReached || !IsRoutineAbsence(ex.Message)))
      {
        Console.WriteLine($"{ex.Message} Its workouts already read stay; they are asked for again when it runs.");
      }

      Reason = ex.Message;
      return 0;
    }
  }

  private static bool IsRoutineAbsence(string message) =>
      message.Contains("not installed", StringComparison.OrdinalIgnoreCase)
      || message.Contains("running is null", StringComparison.OrdinalIgnoreCase)
      || message.Contains("is gone", StringComparison.OrdinalIgnoreCase);

  /// <summary>Makes the job for the next workouts of the queue.</summary>
  private int QueueJob()
  {
    var taken = new List<(string Path, string Signature)>();
    while (taken.Count < workoutsPerJob && queue.Count > 0)
    {
      taken.Add(queue.Dequeue());
    }

    RecordAttempts(taken);
    creation.Create(TrackImports.JobRequest(taken.Select(item => item.Path).ToArray(), null, JobName));
    scheduler.Wake();
    return taken.Count;
  }

  /// <summary>
  /// Health's workouts, page by page, each with what it says as a signature; null when the listing does not hold
  /// the workouts its total counts.
  /// </summary>
  private async Task<IReadOnlyList<(string Id, string Signature)>?> ListAsync(CancellationToken cancellationToken)
  {
    var listed = new List<(string, string)>();
    string? cursor = null;
    long? total = null;
    do
    {
      var page = await link.CallAsync(api => api.WorkoutsAsync(cursor, pageSize, cancellationToken), cancellationToken).ConfigureAwait(false);
      total ??= page["total"] is JsonValue count && count.TryGetValue<long>(out var counted) ? counted : null;
      foreach (var item in page["items"] as JsonArray ?? [])
      {
        if (item is JsonObject workout && workout["entityId"] is JsonValue id && id.TryGetValue<string>(out var text) && text.Length > 0)
        {
          listed.Add((text, HealthWorkoutReader.Signature(workout)));
        }
      }

      cursor = page["next"] is JsonValue next && next.TryGetValue<string>(out var following) ? following : null;
    }
    while (cursor is not null);
    if (total != listed.Count)
    {
      Console.Error.WriteLine($"Minnex Health listed {listed.Count} workouts of {total?.ToString(CultureInfo.InvariantCulture) ?? "an unknown number"}; the listing is not used.");
      return null;
    }

    return listed;
  }

  /// <summary>
  /// The workouts to read (new or changed, in Health's order) and then those that are gone, each with what Health said
  /// of it. A workout that failed waits for its time to try again.
  /// </summary>
  private IReadOnlyList<(string Path, string Signature)> Differences(IReadOnlyList<(string Id, string Signature)> listed)
  {
    var read = new Dictionary<string, string>(StringComparer.Ordinal);
    var waiting = new Dictionary<string, (string Signature, string RetryAt)>(StringComparer.Ordinal);
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT path, companions FROM track_file_paths WHERE path >= $from AND path < $to;";
      command.Parameters.AddWithValue("$from", HealthWorkoutRef.Prefix);
      command.Parameters.AddWithValue("$to", HealthWorkoutRef.Prefix + char.MaxValue);
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          read[reader.GetString(0)] = reader.GetString(1);
        }
      }

      command.Parameters.Clear();
      command.CommandText = "SELECT path, signature, retry_at FROM health_workout_attempts;";
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          waiting[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2));
        }
      }
    }

    bool Waits(string path, string signature) =>
        waiting.TryGetValue(path, out var attempt) && attempt.Signature == signature && string.CompareOrdinal(attempt.RetryAt, Stamp(now())) > 0;

    var queued = new List<(string, string)>();
    var present = new HashSet<string>(StringComparer.Ordinal);
    foreach (var (id, signature) in listed)
    {
      var path = HealthWorkoutRef.PathOf(id);
      present.Add(path);
      if ((!read.TryGetValue(path, out var seen) || seen != signature) && !Waits(path, signature))
      {
        queued.Add((path, signature));
      }
    }

    var gone = read.Keys.Where(path => !present.Contains(path)).Order(StringComparer.Ordinal).ToArray();
    var doubtful = read.Count > 0 && (listed.Count == 0 || gone.Length * 2 > read.Count);
    if (doubtful)
    {
      // Only what two listings in a row both leave out is removed.
      var agreed = gone.Where(heldRemovals.Contains).ToArray();
      heldRemovals = gone.ToHashSet(StringComparer.Ordinal);
      gone = agreed;
    }
    else
    {
      heldRemovals.Clear();
    }

    queued.AddRange(gone.Where(path => !Waits(path, GoneSignature)).Select(path => (path, GoneSignature)));
    return queued;
  }

  /// <summary>What was read, or removed, is no failure any more.</summary>
  private void ForgetSettledAttempts()
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive);
    using var command = connection.CreateCommand();
    command.CommandText = """
        DELETE FROM health_workout_attempts WHERE
            EXISTS (SELECT 1 FROM track_file_paths p WHERE p.path = health_workout_attempts.path AND p.companions = health_workout_attempts.signature)
            OR (signature = $gone AND NOT EXISTS (SELECT 1 FROM track_file_paths p WHERE p.path = health_workout_attempts.path));
        """;
    command.Parameters.AddWithValue("$gone", GoneSignature);
    command.ExecuteNonQuery();
  }

  /// <summary>Notes that the workouts were queued: each may be queued again, if it is not read by then, after a wait that doubles at each attempt.</summary>
  private void RecordAttempts(IReadOnlyList<(string Path, string Signature)> taken)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive);
    using var transaction = connection.BeginTransaction(deferred: false);
    foreach (var (path, signature) in taken)
    {
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = "SELECT attempts FROM health_workout_attempts WHERE path = $path AND signature = $signature;";
      command.Parameters.AddWithValue("$path", path);
      command.Parameters.AddWithValue("$signature", signature);
      var attempts = (command.ExecuteScalar() is long before ? (int)before : 0) + 1;
      command.Parameters.Clear();
      command.CommandText = """
          INSERT INTO health_workout_attempts (path, signature, attempts, retry_at) VALUES ($path, $signature, $attempts, $retry)
          ON CONFLICT (path) DO UPDATE SET signature = excluded.signature, attempts = excluded.attempts, retry_at = excluded.retry_at;
          """;
      command.Parameters.AddWithValue("$path", path);
      command.Parameters.AddWithValue("$signature", signature);
      command.Parameters.AddWithValue("$attempts", attempts);
      command.Parameters.AddWithValue("$retry", Stamp(now() + Backoff(attempts)));
      command.ExecuteNonQuery();
    }

    transaction.Commit();
  }

  /// <summary>An hour after the first attempt, twice as long after each one that follows, a day at most.</summary>
  internal static TimeSpan Backoff(int attempts) => TimeSpan.FromHours(Math.Min(24, Math.Pow(2, Math.Min(attempts - 1, 5))));

  private const string GoneSignature = "gone";

  private static string Stamp(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

  private bool JobRuns()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM jobs WHERE name = $name AND state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled'));";
    command.Parameters.AddWithValue("$name", JobName);
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
  }

  /// <summary>What says Health's workouts are the same: its dataset, date range and the counts of its workouts and their records.</summary>
  private static string? MarkOf(JsonObject profile)
  {
    var counts = profile["counts"] as JsonObject;
    var fields = new[] { profile["datasetId"], profile["from"], profile["to"], counts?["workouts"], counts?["workoutRecords"] };
    return fields.All(field => field is null)
        ? null
        : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', fields.Select(field => field?.ToJsonString() ?? string.Empty)))).AsSpan(0, 16));
  }

  private string? StoredMark()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT mark FROM health_workout_mark WHERE id = 1;";
    return command.ExecuteScalar() as string;
  }

  private void Store(string mark)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive);
    using var command = connection.CreateCommand();
    command.CommandText = """
        INSERT INTO health_workout_mark (id, mark, marked_at) VALUES (1, $mark, $at)
        ON CONFLICT (id) DO UPDATE SET mark = excluded.mark, marked_at = excluded.marked_at;
        """;
    command.Parameters.AddWithValue("$mark", mark);
    command.Parameters.AddWithValue("$at", now().ToString("O", CultureInfo.InvariantCulture));
    command.ExecuteNonQuery();
  }
}
