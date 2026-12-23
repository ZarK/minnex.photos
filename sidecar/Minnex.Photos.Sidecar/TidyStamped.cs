// What Tidy works out over the whole library (the rooms' lists, the scanning sessions) is worked out once per
// change of the library, in the background, one computation at a time. A request never starts it over and
// never cancels it: a request that goes away only stops waiting. While a newer answer is worked out, the last
// one answers at once, marked stale, so a page shows its numbers without waiting on library-wide work. While
// the library keeps changing (an import), the next computation waits twice as long as the last one took, so
// the work never takes the engine over; one that fails waits longer each time. A library that does not change
// is never worked out again.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What the library looked like: which library view (a rebuilt view starts its versions over), the view's
/// version (raised by every change the feed applies), the newest user intent change set, when a person last
/// changed, and what the stages wrote that the feed does not hear of: how many jobs ended, and how many passes the
/// story sweeps (the trips among them) committed. A job that ended never runs again and a sweep's passes only add up,
/// so those two only grow, as the view's version and the intent do.
/// </summary>
internal readonly record struct TidyStamp(int Index, long View, long Intent, string People, long EndedJobs = 0, long SweepPasses = 0)
{
  /// <summary>Reads the stamp of the library now. Each part is one row, a small table or a count of an index.</summary>
  public static TidyStamp Read(SqliteConnection connection, LibraryFeed? feed)
  {
    var index = feed?.View.Index;
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT (SELECT COALESCE(MAX(rowid), 0) FROM intent_change_sets),
               (SELECT COALESCE(MAX(updated_at), '') || '#' || COUNT(*) FROM persons),
               (SELECT COUNT(*) FROM jobs WHERE state IN ('completed', 'completed_with_errors', 'failed', 'cancelled')),
               (SELECT COALESCE(SUM(version), 0) FROM story_sweep_versions);
        """;
    using var reader = command.ExecuteReader();
    reader.Read();
    return new TidyStamp(index is null ? 0 : RuntimeHelpers.GetHashCode(index), index?.Version ?? 0, reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3));
  }

  /// <summary>
  /// Whether a value worked out at this stamp is as new as <paramref name="other"/> asks: the same view, the same
  /// people, and nothing older.
  /// </summary>
  public bool Covers(TidyStamp other) =>
      Index == other.Index && View >= other.View && Intent >= other.Intent && EndedJobs >= other.EndedJobs && SweepPasses >= other.SweepPasses
      && string.Equals(People, other.People, StringComparison.Ordinal);
}

/// <summary>
/// A value worked out from the whole library once per <see cref="TidyStamp"/>, in the background and one at a
/// time. A stamp asked for while an older one is worked out is worked out next, without another request. A value
/// stands for its stamp for as long as the library does not change.
/// </summary>
internal sealed class TidyStampedValue<T>
    where T : class
{
  private static readonly TimeSpan FirstBackOff = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan LongestBackOff = TimeSpan.FromMinutes(5);

  private readonly Func<TidyStamp, Task<T>> compute;
  private readonly string name;
  private readonly bool paced;
  private readonly object gate = new();
  private (TidyStamp Stamp, T Value)? last;
  private Run? running;
  private TidyStamp? wanted;
  private long notBefore;
  private TimeSpan backOff;
  private ExceptionDispatchInfo? failed;
  private int computations;

  /// <param name="name">What the value is, for the log when it cannot be worked out.</param>
  /// <param name="paced">
  /// Whether the next computation waits twice as long as the last took; false for a value only computations that
  /// wait their own turn ask for, or that requests wait for.
  /// </param>
  public TidyStampedValue(string name, Func<TidyStamp, Task<T>> compute, bool paced = true)
  {
    this.name = name;
    this.compute = compute;
    this.paced = paced;
  }

  /// <summary>How many times the value was worked out.</summary>
  public int Computations => Volatile.Read(ref computations);

  /// <summary>The value last worked out, whatever stamp it was for; null before the first.</summary>
  public T? Last
  {
    get
    {
      lock (gate)
      {
        return last?.Value;
      }
    }
  }

  /// <summary>
  /// The value of <paramref name="stamp"/>, or of a newer one. Unless <paramref name="fresh"/>, the last value
  /// answers at once while the newer one is worked out (Stale), and only the very first call waits. With
  /// <paramref name="fresh"/> it waits for a value as new as the stamp. <paramref name="cancellationToken"/>
  /// stops the waiting only.
  /// </summary>
  public async Task<(T Value, bool Stale)> GetAsync(TidyStamp stamp, bool fresh, CancellationToken cancellationToken)
  {
    while (true)
    {
      Task<T> task;
      lock (gate)
      {
        if (Fits(stamp))
        {
          return (last!.Value.Value, false);
        }

        Ask(stamp);
        if (!fresh && last is { } previous)
        {
          return (previous.Value, true);
        }

        task = running!.Task;
      }

      var value = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
      if (!fresh)
      {
        lock (gate)
        {
          return (value, !Fits(stamp));
        }
      }
    }
  }

  /// <summary>
  /// The value of <paramref name="stamp"/>, or of a newer one, without waiting at all: while a newer value is worked
  /// out the last one answers, stale, and before the first one nothing does (null). A value that could not be worked
  /// out says so until the next try is due.
  /// </summary>
  public (T? Value, bool Stale) Now(TidyStamp stamp)
  {
    lock (gate)
    {
      if (Fits(stamp))
      {
        return (last!.Value.Value, false);
      }

      Ask(stamp);
      return (last?.Value, true);
    }
  }

  /// <summary>Whether the last computation failed and the next try is not due yet.</summary>
  public bool BackingOff
  {
    get
    {
      lock (gate)
      {
        return failed is not null && Stopwatch.GetTimestamp() < notBefore;
      }
    }
  }

  /// <summary>The last value when it is as new as <paramref name="stamp"/>; null otherwise. Nothing is worked out for it.</summary>
  public T? Covering(TidyStamp stamp)
  {
    lock (gate)
    {
      return Fits(stamp) ? last!.Value.Value : null;
    }
  }

  /// <summary>Has the stamp worked out: next, when another computation runs, else now; called under the gate.</summary>
  private void Ask(TidyStamp stamp)
  {
    if (running is { } run)
    {
      if (!run.Stamp.Covers(stamp) && (wanted is not { } next || !next.Covers(stamp)))
      {
        wanted = stamp;
      }

      return;
    }

    // Without a value to answer with, a failure answers until the next try is due.
    if (last is null && failed is { } failure && Stopwatch.GetTimestamp() < notBefore)
    {
      failure.Throw();
    }

    Start(stamp);
  }

  /// <summary>Whether the last value is as new as the stamp; called under the gate.</summary>
  private bool Fits(TidyStamp stamp) => last is { } hit && hit.Stamp.Covers(stamp);

  /// <summary>Starts working out a stamp; called under the gate, which the computation's own ending waits for.</summary>
  private void Start(TidyStamp stamp)
  {
    wanted = null;
    // The first value is worked out at once; a later one waits its turn, and answers with the last meanwhile.
    var wait = last is null ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Max(0, notBefore - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency);
    var run = new Run(stamp);
    run.Task = Task.Run(async () =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      try
      {
        if (wait > TimeSpan.Zero)
        {
          await Task.Delay(wait).ConfigureAwait(false);
        }

        lock (gate)
        {
          // What was asked for while this one waited is worked out now, in its place.
          if (wanted is { } newer && newer.Covers(run.Stamp))
          {
            run.Stamp = newer;
            wanted = null;
          }
        }

        Interlocked.Increment(ref computations);
        var began = Stopwatch.GetTimestamp();
        T value;
        try
        {
          value = await compute(run.Stamp).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
          lock (gate)
          {
            if (failed is null)
            {
              Console.Error.WriteLine($"Tidy could not work out {name}: {exception}");
            }

            failed = ExceptionDispatchInfo.Capture(exception);
            backOff = backOff == TimeSpan.Zero ? FirstBackOff : TimeSpan.FromTicks(Math.Min(backOff.Ticks * 2, LongestBackOff.Ticks));
            notBefore = Stopwatch.GetTimestamp() + (long)(backOff.TotalSeconds * Stopwatch.Frequency);
          }

          throw;
        }

        lock (gate)
        {
          var now = Stopwatch.GetTimestamp();
          last = (run.Stamp, value);
          failed = null;
          backOff = TimeSpan.Zero;
          notBefore = paced ? now + (2 * (now - began)) : now;
        }

        return value;
      }
      finally
      {
        lock (gate)
        {
          running = null;
          if (wanted is { } next && !Fits(next))
          {
            Start(next);
          }
        }
      }
    }, CancellationToken.None);
    running = run;
  }

  private sealed class Run(TidyStamp stamp)
  {
    public TidyStamp Stamp { get; set; } = stamp;

    public Task<T> Task { get; set; } = null!;
  }
}
