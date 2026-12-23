using System.Diagnostics;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// One pass at a time of a story sweep that keeps a version (<see cref="StorySweepVersions"/>), per stage and library:
/// the trips, the day captions. A pass takes the turn before it reads the library and gives it back once its commit is
/// durable, so no pass reads while another commits, and none is refused by the version for that: two jobs' passes run
/// one after the other instead of throwing away each other's work, and a long pass over the whole library never loses
/// to short passes again and again. The passes waiting take the turn in the order they asked for it, those of jobs the
/// user's writes caused before the others, so the pass of a change the user made waits for the pass that holds the turn
/// and those of other changes of theirs only, never for every pass of a large job. A pass whose commit is refused all the
/// same (a photo left the library meanwhile), fails or is rolled back gives the turn back then; one whose lane stops
/// gives it back when it stops; and a turn held longer than <see cref="Lease"/> is taken over, so a commit that is never
/// made holds the next pass up for a while at most.
/// </summary>
internal static class StorySweepTurns
{
  /// <summary>How long a turn is held at most before the next pass takes it over.</summary>
  public static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

  private static readonly object Gate = new();
  private static readonly Dictionary<string, StorySweepTurn> Held = new(StringComparer.OrdinalIgnoreCase);
  private static readonly Dictionary<string, LinkedList<StorySweepTurn>> Waiting = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>How many passes of <paramref name="stage"/> are currently queued waiting for the turn of <paramref name="databasePath"/>.</summary>
  internal static int WaitingCount(string databasePath, StageId stage)
  {
    var key = Key(databasePath, stage);
    lock (Gate)
    {
      return Waiting.TryGetValue(key, out var queue) ? queue.Count : 0;
    }
  }

  /// <summary>Waits until no other pass of the stage holds the library's turn and none goes before it, and takes it.</summary>
  /// <param name="usersWrite">The pass is of a job the user's writes caused (<see cref="PipelineJobPlan.IsHighPriority"/>).</param>
  public static StorySweepTurn Take(string databasePath, StageId stage, bool usersWrite, CancellationToken cancellationToken)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    var key = Key(databasePath, stage);
    var turn = new StorySweepTurn(key, usersWrite);
    using (cancellationToken.Register(() =>
    {
      lock (Gate)
      {
        Monitor.PulseAll(Gate);
      }
    }))
    {
      lock (Gate)
      {
        if (!Waiting.TryGetValue(key, out var queue))
        {
          queue = new LinkedList<StorySweepTurn>();
          Waiting[key] = queue;
        }

        var after = queue.First;
        while (usersWrite && after is not null && after.Value.UsersWrite)
        {
          after = after.Next;
        }

        var place = usersWrite && after is not null ? queue.AddBefore(after, turn) : queue.AddLast(turn);
        try
        {
          while (queue.First != place || (Held.TryGetValue(key, out var holder) && holder.HeldFor < Lease))
          {
            cancellationToken.ThrowIfCancellationRequested();
            Monitor.Wait(Gate, Held.TryGetValue(key, out var held) ? Max(Lease - held.HeldFor, TimeSpan.FromMilliseconds(1)) : Lease);
          }

          cancellationToken.ThrowIfCancellationRequested();
        }
        finally
        {
          queue.Remove(place);
          if (queue.Count == 0)
          {
            Waiting.Remove(key);
          }

          // The next pass asking, or every one when this one stopped waiting.
          Monitor.PulseAll(Gate);
        }

        turn.Granted();
        Held[key] = turn;
      }
    }

    turn.EndsWith(cancellationToken);
    return turn;
  }

  private static string Key(string databasePath, StageId stage) => stage.Value + "\n" + Path.GetFullPath(databasePath);

  private static TimeSpan Max(TimeSpan left, TimeSpan right) => left > right ? left : right;

  /// <summary>
  /// A pass's commit that gives the turn back once it is durable, after the first result's own action; at once when it
  /// has no result to carry it (a refused commit writes nothing), or when it fails.
  /// </summary>
  public static StageBatchCommit GivenBackAfterCommit(StageBatchCommit commit, StorySweepTurn turn)
  {
    ArgumentNullException.ThrowIfNull(commit);
    ArgumentNullException.ThrowIfNull(turn);
    return command =>
    {
      IReadOnlyList<StageItemResult> results;
      try
      {
        results = commit(command);
      }
      catch
      {
        turn.Dispose();
        throw;
      }

      if (results.Count == 0)
      {
        turn.Dispose();
        return results;
      }

      var given = results.ToArray();
      var first = given[0].AfterCommit;
      given[0] = given[0] with
      {
        AfterCommit = () =>
        {
          try
          {
            first?.Invoke();
          }
          finally
          {
            turn.Dispose();
          }
        },
      };
      return given;
    };
  }

  internal static void GiveBack(StorySweepTurn turn)
  {
    lock (Gate)
    {
      if (Held.TryGetValue(turn.Key, out var holder) && ReferenceEquals(holder, turn))
      {
        Held.Remove(turn.Key);
        Monitor.PulseAll(Gate);
      }
    }
  }
}

/// <summary>A pass's turn (<see cref="StorySweepTurns"/>); disposing it gives it back, once.</summary>
internal sealed class StorySweepTurn : IDisposable
{
  private long taken;
  private CancellationTokenRegistration stopped;
  private int given;

  internal StorySweepTurn(string key, bool usersWrite)
  {
    Key = key;
    UsersWrite = usersWrite;
  }

  internal string Key { get; }

  /// <summary>The pass is of a job the user's writes caused: it goes before the waiting passes of other jobs.</summary>
  internal bool UsersWrite { get; }

  /// <summary>How long the turn has been held since it was granted.</summary>
  internal TimeSpan HeldFor => Stopwatch.GetElapsedTime(taken);

  internal void Granted() => taken = Stopwatch.GetTimestamp();

  /// <summary>Gives the turn back when the pass's lane stops before its commit was made.</summary>
  internal void EndsWith(CancellationToken cancellationToken) => stopped = cancellationToken.Register(Dispose);

  public void Dispose()
  {
    if (Interlocked.Exchange(ref given, 1) == 1)
    {
      return;
    }

    stopped.Unregister();
    StorySweepTurns.GiveBack(this);
  }
}
