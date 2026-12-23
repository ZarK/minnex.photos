using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The sizes and times of the forced checkpoint that starts a large WAL file over. The engine uses
/// <see cref="Default"/>; they are not settings.
/// </summary>
/// <param name="LargeBytes">The WAL file size from which a forced checkpoint is due.</param>
/// <param name="Gap">The gap after a forced checkpoint before the next one, and after one that emptied the file.</param>
/// <param name="LongestGap">The gap that the doubling after failed forced checkpoints never passes.</param>
/// <param name="BusyTimeout">How long one checkpoint call waits for readers.</param>
/// <param name="LastCallStart">The time after the write turn was taken after which no call starts.</param>
/// <param name="Interrupt">The time after the write turn was taken at which a running call is interrupted.</param>
/// <param name="TurnCopyBytes">The most that may be left to copy when the write turn is taken.</param>
/// <param name="CopyPause">The pause between two copies before the write turn while more than that is left.</param>
/// <param name="EmergencyWalBytes">The WAL file size at which Tier-2 pipeline reader draining engages.</param>
/// <param name="EmergencyGap">The longest retry gap allowed while the WAL stays at or above <see cref="EmergencyWalBytes"/>.</param>
/// <param name="DrainTimeout">How long Tier 2 waits for in-flight pipeline readers to finish before taking the write turn.</param>
internal sealed record ForcedCheckpointLimits(
    long LargeBytes,
    TimeSpan Gap,
    TimeSpan LongestGap,
    TimeSpan BusyTimeout,
    TimeSpan LastCallStart,
    TimeSpan Interrupt,
    long TurnCopyBytes,
    TimeSpan CopyPause,
    long EmergencyWalBytes,
    TimeSpan EmergencyGap,
    TimeSpan DrainTimeout)
{
  public static ForcedCheckpointLimits Default { get; } = new(
      256L * 1024 * 1024,
      TimeSpan.FromSeconds(30),
      TimeSpan.FromSeconds(240),
      TimeSpan.FromMilliseconds(500),
      TimeSpan.FromSeconds(2),
      TimeSpan.FromSeconds(2.5),
      32L * 1024 * 1024,
      TimeSpan.FromMilliseconds(333),
      1024L * 1024 * 1024,
      TimeSpan.FromSeconds(15),
      TimeSpan.FromSeconds(2));
}

/// <summary>
/// The checkpoints that start the WAL file of the library database over: forced while the pipeline writes, and once at
/// the stop of the engine.
/// </summary>
internal static partial class PipelineSqlite
{
  /// <summary>The waiting TRUNCATE calls a forced checkpoint makes at most before attempting RESTART fallback.</summary>
  internal const int ForcedWaitingCalls = 2;

  /// <summary>Maximum bounded PASSIVE catch-up passes after readers drain if writers appended frames during copy.</summary>
  private const int MaxDrainCatchUpCopies = 3;

  /// <summary>The copies a forced checkpoint makes at most before it takes the write turn.</summary>
  private const int CopiesBeforeTurn = 3;

  /// <summary>How often a call that met another checkpoint is run again before the write turn.</summary>
  private const int CheckpointLockTries = 50;

  /// <summary>What a failed forced checkpoint says when no connection of the engine held the file.</summary>
  private const string NoConnectionInTransaction = "no tracked connection is in a transaction";

  /// <summary>The pause before a call is run again when another checkpoint held the checkpoint lock.</summary>
  private static readonly TimeSpan CheckpointLockPause = TimeSpan.FromMilliseconds(20);

  /// <summary>The pause between Tier-2 reader-drain checks when polling non-snapshot read connections.</summary>
  private static readonly TimeSpan DrainPollPause = TimeSpan.FromMilliseconds(200);

  private const string DiagnosticLogFileName = "wal-checkpoints.log";
  private const long DiagnosticLogMaxBytes = 2L * 1024 * 1024;
  private static readonly object DiagnosticLogLock = new();
  private static readonly JsonSerializerOptions LogJsonOptions = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

  /// <summary>
  /// How often a try that runs past its time limit is interrupted again until it ends: an interrupt reaches only a call
  /// that already runs.
  /// </summary>
  private static readonly TimeSpan InterruptRepeat = TimeSpan.FromMilliseconds(1);

  /// <summary>The gap before the next forced checkpoint of the database, or null before the first one ended.</summary>
  internal static TimeSpan? ForcedCheckpointGap(string databasePath) => TurnOf(databasePath).ForcedGap;

  /// <summary>
  /// Starts the WAL file over at the stop of the engine, after every other user of the database ended: a TRUNCATE
  /// checkpoint on a connection of its own that waits up to two seconds for readers. A read that is still open makes
  /// the answer busy, and the frames up to that read are still copied. One line <c>wal.checkpoint.stop</c> says how it
  /// went; it never fails the stop.
  /// </summary>
  public static void CheckpointAtStop(string databasePath)
  {
    try
    {
      using var connection = Open(databasePath, LibraryConnectionMode.Checkpoint, "PRAGMA busy_timeout = 2000;", pooling: false);
      using var command = connection.CreateCommand();
      var answer = TruncateWal(command);
      WriteLine(new { @event = "wal.checkpoint.stop", busy = answer[0] != 0, answer, walBytesAfter = WalBytes(databasePath) });
    }
    catch (Exception exception) when (exception is SqliteException or IOException)
    {
      WriteLine(new { @event = "wal.checkpoint.stop", error = exception.Message, walBytesAfter = WalBytes(databasePath) });
    }
  }

  /// <summary>Runs <c>PRAGMA wal_checkpoint(TRUNCATE)</c> on the command and answers its row: busy, frames, copied.</summary>
  internal static long[] TruncateWal(SqliteCommand command) => Checkpoint(command, "TRUNCATE");

  /// <summary>Runs <c>PRAGMA wal_checkpoint(RESTART)</c> on the command and answers its row: busy, frames, copied.</summary>
  internal static long[] RestartWal(SqliteCommand command) => Checkpoint(command, "RESTART");

  private static long[] Checkpoint(SqliteCommand command, string mode)
  {
    command.CommandText = $"PRAGMA wal_checkpoint({mode});";
    using var reader = command.ExecuteReader();
    return reader.Read() ? new[] { reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2) } : new[] { 1L, -1L, -1L };
  }

  /// <summary>The size of the WAL file of the database, 0 when there is none.</summary>
  internal static long WalBytes(string databasePath)
  {
    try
    {
      var wal = new FileInfo(databasePath + "-wal");
      return wal.Exists ? wal.Length : 0;
    }
    catch (IOException)
    {
      return 0;
    }
  }

  /// <summary>
  /// Queues a forced checkpoint when the WAL file is large and the gap since the last one has passed. A PASSIVE
  /// checkpoint waits for no reader, so while reads overlap SQLite never starts the file over and it grows with all
  /// that is written; a forced checkpoint waits for the readers of older snapshots in the write turn.
  /// </summary>
  private static void ForceCheckpointInBackgroundIfLarge(string databasePath, WriteTurn turn, ForcedCheckpointLimits limits)
  {
    var walBytes = WalBytes(databasePath);
    if (walBytes < limits.LargeBytes)
    {
      return;
    }

    var emergency = walBytes >= limits.EmergencyWalBytes;
    if (!turn.StartForcedCheckpoint(limits, emergency, databasePath))
    {
      return;
    }

    ThreadPool.UnsafeQueueUserWorkItem(path => ForceCheckpoint(path, turn, limits), databasePath, preferLocal: false);
  }

  /// <summary>
  /// One forced checkpoint. It waits until no PASSIVE checkpoint of this process runs and keeps one from starting. Before
  /// it takes the write turn it copies what the readers allow and flushes the database file
  /// (<see cref="CopyBeforeTurn"/>), so the turn holds little disk work: the flush after a copy cannot be interrupted and
  /// takes seconds after hundreds of megabytes. Then it takes the write turn and runs TRUNCATE checkpoints: a call that
  /// did not wait because another checkpoint held the checkpoint lock is run again, at most three calls wait for
  /// readers, none starts after <see cref="ForcedCheckpointLimits.LastCallStart"/>, and a call still running at
  /// <see cref="ForcedCheckpointLimits.Interrupt"/> is interrupted; the pages it did not copy are copied by the next
  /// PASSIVE checkpoint. Every try writes one line <c>wal.checkpoint.forced</c>. No exception leaves it.
  /// </summary>
  private static void ForceCheckpoint(string databasePath, WriteTurn turn, ForcedCheckpointLimits limits)
  {
    var attempt = new ForcedAttempt(databasePath);
    var tookCheckpointing = false;
    var drainingReads = false;
    var ready = false;
    IDisposable? writeTurn = null;
    try
    {
      turn.TakeCheckpointing();
      tookCheckpointing = true;
      attempt.WalBytesBefore = WalBytes(databasePath);
      attempt.Tier2 = attempt.WalBytesBefore >= limits.EmergencyWalBytes;
      var busyTimeout = (long)limits.BusyTimeout.TotalMilliseconds;
      using var connection = Open(databasePath, LibraryConnectionMode.Checkpoint, $"PRAGMA busy_timeout = {busyTimeout};", pooling: false);
      using var command = connection.CreateCommand();
      if (attempt.Tier2)
      {
        // Pre-copy already-unlocked WAL frames before closing the reader gate so the DrainTimeout
        // budget is spent waiting for short in-flight readers and copying the final tail.
        var preCopyClock = Stopwatch.StartNew();
        attempt.PreCopy = CopyWhatReadersAllow(command);
        attempt.PreCopyMilliseconds = preCopyClock.ElapsedMilliseconds;
        if (attempt.PreCopy[2] >= 0)
        {
          attempt.CheckpointedFrames = Math.Max(attempt.CheckpointedFrames, attempt.PreCopy[2]);
        }

        turn.BeginReadDrain();
        drainingReads = true;
        ready = DrainAndCopyBeforeTurn(databasePath, turn, connection, command, limits, attempt);
      }
      else
      {
        ready = CopyBeforeTurn(connection, command, limits, attempt);
      }

      if (ready)
      {
        writeTurn = turn.Take(attempt.Tier2 ? WriteTurnPriority.Dispatch : WriteTurnPriority.Pipeline);
        attempt.Held.Start();
        attempt.Emptied = TruncateInTurn(connection, command, limits, attempt, allowRestartFallback: attempt.Tier2);
      }
    }
    catch (Exception exception)
    {
      attempt.Error = exception.Message;
    }
    finally
    {
      attempt.Held.Stop();
      writeTurn?.Dispose();
      if (drainingReads)
      {
        turn.EndReadDrain();
      }

      attempt.WalBytesAfter = WalBytes(databasePath);
      turn.FinishForcedCheckpoint(
          tookCheckpointing,
          attempt.Emptied,
          attempt.Tier2,
          ready,
          attempt.CheckpointedFrames,
          attempt.PinningConnections,
          limits);
    }

    WriteForcedLine(attempt);
  }

  /// <summary>
  /// Copies pages back with PASSIVE checkpoints, outside the write turn, until at most
  /// <see cref="ForcedCheckpointLimits.TurnCopyBytes"/> are left, and then flushes the database file. A read keeps the
  /// pages written after it began from being copied; while more is left it pauses and copies again, three times at
  /// most. False when a read still held more back: the try then fails and takes no write turn, so a long read stops no
  /// write.
  /// </summary>
  private static bool CopyBeforeTurn(SqliteConnection connection, SqliteCommand command, ForcedCheckpointLimits limits, ForcedAttempt attempt)
  {
    var clock = Stopwatch.StartNew();
    try
    {
      command.CommandText = "PRAGMA page_size;";
      var pageBytes = Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
      for (var copy = 0; copy < CopiesBeforeTurn; copy++)
      {
        if (copy > 0)
        {
          Thread.Sleep(limits.CopyPause);
        }

        var answer = CopyWhatReadersAllow(command);
        attempt.BeforeTurn.Add(answer);
        if (answer[1] >= 0 && (answer[1] - answer[2]) * pageBytes <= limits.TurnCopyBytes)
        {
          // Without the flush the try still goes on: the checkpoint in the turn then flushes what was copied, which
          // can make its hold longer, so the line says that the flush failed.
          attempt.FlushFailed = SqliteNative.FlushDatabaseFile(connection) ? null : true;
          return true;
        }

        attempt.Connections.Take();
      }

      return false;
    }
    finally
    {
      attempt.BeforeTurnMilliseconds = clock.ElapsedMilliseconds;
    }
  }

  /// <summary>
  /// Tier-2 emergency drain: while new non-interactive pipeline reads are paused at the gate, waits up to
  /// <see cref="ForcedCheckpointLimits.DrainTimeout"/> for active pipeline readers to finish before running a PASSIVE
  /// checkpoint outside the write turn. When <see cref="ForcedCheckpointLimits.DrainTimeout"/> expires and more than
  /// <see cref="ForcedCheckpointLimits.TurnCopyBytes"/> remain uncopied, returns false immediately so the write turn
  /// is never held for a doomed checkpoint.
  /// </summary>
  private static bool DrainAndCopyBeforeTurn(
      string databasePath,
      WriteTurn turn,
      SqliteConnection connection,
      SqliteCommand command,
      ForcedCheckpointLimits limits,
      ForcedAttempt attempt)
  {
    var clock = Stopwatch.StartNew();
    try
    {
      command.CommandText = "PRAGMA page_size;";
      var pageBytes = Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
      while (true)
      {
        var readersDrained = false;
        while (true)
        {
          var remaining = limits.DrainTimeout - clock.Elapsed;
          var activeDrained = turn.ActiveReaders == 0 || (remaining > TimeSpan.Zero && turn.WaitForActiveReadersToDrain(remaining));
          if (activeDrained && !AnyNonCheckpointConnectionInTransaction(databasePath))
          {
            readersDrained = true;
            break;
          }

          remaining = limits.DrainTimeout - clock.Elapsed;
          if (remaining <= TimeSpan.Zero)
          {
            break;
          }

          Thread.Sleep(remaining < DrainPollPause ? remaining : DrainPollPause);
        }

        var answer = CopyWhatReadersAllow(command);
        attempt.BeforeTurn.Add(answer);
        if (answer[2] >= 0)
        {
          attempt.CheckpointedFrames = Math.Max(attempt.CheckpointedFrames, answer[2]);
        }

        var tailWithinBudget = answer[1] >= 0 && (answer[1] - answer[2]) * pageBytes <= limits.TurnCopyBytes;
        // When all readers drained but writers committed new frames during PASSIVE, run bounded catch-up copies
        // while making forward progress so we can enter WriteTurn and truncate before writers outrun TurnCopyBytes.
        var catchUpCopies = 0;
        var lastCopied = answer[2];
        while (readersDrained && !tailWithinBudget && catchUpCopies < MaxDrainCatchUpCopies && clock.Elapsed < limits.DrainTimeout)
        {
          var next = CopyWhatReadersAllow(command);
          attempt.BeforeTurn.Add(next);
          if (next[2] >= 0)
          {
            attempt.CheckpointedFrames = Math.Max(attempt.CheckpointedFrames, next[2]);
          }

          tailWithinBudget = next[1] >= 0 && (next[1] - next[2]) * pageBytes <= limits.TurnCopyBytes;
          if (tailWithinBudget || next[2] <= lastCopied)
          {
            break;
          }

          lastCopied = next[2];
          catchUpCopies++;
        }

        if (readersDrained && tailWithinBudget)
        {
          attempt.Drained = true;
          attempt.FlushFailed = SqliteNative.FlushDatabaseFile(connection) ? null : true;
          return true;
        }

        if (clock.Elapsed >= limits.DrainTimeout)
        {
          attempt.Connections.Take();
          if (!tailWithinBudget)
          {
            attempt.PinningConnections = new HashSet<LibraryConnection>(
                LibraryConnections.InTransaction(databasePath)
                    .Where(entry => entry.Note.Mode != LibraryConnectionMode.Checkpoint)
                    .Select(entry => entry.Connection),
                ReferenceEqualityComparer.Instance);
            return false;
          }

          attempt.FlushFailed = SqliteNative.FlushDatabaseFile(connection) ? null : true;
          return true;
        }

        attempt.Connections.Take();
        var pause = limits.DrainTimeout - clock.Elapsed;
        if (pause > TimeSpan.Zero)
        {
          Thread.Sleep(pause < DrainPollPause ? pause : DrainPollPause);
        }
      }
    }
    finally
    {
      var elapsed = clock.ElapsedMilliseconds;
      attempt.BeforeTurnMilliseconds = elapsed;
      attempt.DrainMilliseconds = elapsed;
    }
  }

  private static bool AnyNonCheckpointConnectionInTransaction(string databasePath) =>
      LibraryConnections.InTransaction(databasePath).Any(entry => entry.Note.Mode != LibraryConnectionMode.Checkpoint);

  /// <summary>One PASSIVE checkpoint, run again after a pause while another checkpoint holds the checkpoint lock.</summary>
  private static long[] CopyWhatReadersAllow(SqliteCommand command)
  {
    var answer = Checkpoint(command, "PASSIVE");
    for (var tries = 1; tries < CheckpointLockTries && answer[1] == -1 && answer[2] == -1; tries++)
    {
      Thread.Sleep(CheckpointLockPause);
      answer = Checkpoint(command, "PASSIVE");
    }

    return answer;
  }

  private static bool TruncateInTurn(SqliteConnection connection, SqliteCommand command, ForcedCheckpointLimits limits, ForcedAttempt attempt, bool allowRestartFallback)
  {
    var held = attempt.Held;
    using var interrupter = new CheckpointInterrupter(connection, limits.Interrupt - held.Elapsed);
    command.CommandTimeout = (int)Math.Ceiling(limits.Interrupt.TotalSeconds) + 1;
    var waitingCalls = 0;
    while (waitingCalls < ForcedWaitingCalls && held.Elapsed <= limits.LastCallStart)
    {
      long[] answer;
      try
      {
        answer = TruncateWal(command);
      }
      catch (SqliteException exception) when (exception.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT)
      {
        return false;
      }

      attempt.Answers.Add(answer);
      if (answer[0] == 0)
      {
        return true;
      }

      if (answer[1] == -1 && answer[2] == -1)
      {
        Thread.Sleep(CheckpointLockPause);
        continue;
      }

      // A busy answer after a wait: some read or write that began before this call still lasts.
      attempt.Connections.Take();
      waitingCalls++;
    }

    if (allowRestartFallback && held.Elapsed <= limits.LastCallStart)
    {
      try
      {
        var answer = RestartWal(command);
        attempt.Answers.Add(answer);
        if (answer[0] == 0)
        {
          attempt.Restarted = true;
          return true;
        }
      }
      catch (SqliteException exception) when (exception.SqliteErrorCode == SQLitePCL.raw.SQLITE_INTERRUPT)
      {
        return false;
      }

      attempt.Connections.Take();
    }

    return false;
  }

  /// <summary>
  /// The line of one forced checkpoint. A try that had a busy answer names the connections of the engine that were
  /// inside a transaction or ran a statement at its busy answers; a connection that is only open holds no state of the
  /// database and is not named. A failed try that found none says so.
  /// </summary>
  private static void WriteForcedLine(ForcedAttempt attempt)
  {
    var walBytesBefore = attempt.WalBytesBefore;
    var walBytesAfter = attempt.WalBytesAfter;
    var emptied = attempt.Emptied;
    var heldMilliseconds = attempt.Held.ElapsedMilliseconds;
    var beforeTurnMilliseconds = attempt.BeforeTurnMilliseconds;
    var beforeTurn = attempt.BeforeTurn;
    var preCopy = attempt.Tier2 ? attempt.PreCopy : null;
    long? preCopyMilliseconds = attempt.Tier2 ? attempt.PreCopyMilliseconds : null;
    var answers = attempt.Answers;
    var error = attempt.Error;
    var flushFailed = attempt.FlushFailed;
    int? tier = attempt.Tier2 ? 2 : null;
    bool? drained = attempt.Tier2 ? attempt.Drained : null;
    long? drainMilliseconds = attempt.Tier2 ? attempt.DrainMilliseconds : null;
    bool? restarted = attempt.Restarted ? true : null;
    var samples = attempt.Connections.Count;
    var connections = attempt.Connections.Held(DateTimeOffset.UtcNow);
    object payload;
    if (connections.Length > 0)
    {
      payload = new { @event = "wal.checkpoint.forced", tier, drained, drainMilliseconds, preCopyMilliseconds, preCopy, restarted, walBytesBefore, walBytesAfter, emptied, heldMilliseconds, beforeTurnMilliseconds, beforeTurn, flushFailed, answers, samples, connections, error };
    }
    else if (emptied)
    {
      payload = new { @event = "wal.checkpoint.forced", tier, drained, drainMilliseconds, preCopyMilliseconds, preCopy, restarted, walBytesBefore, walBytesAfter, emptied, heldMilliseconds, beforeTurnMilliseconds, beforeTurn, flushFailed, answers };
    }
    else
    {
      payload = new { @event = "wal.checkpoint.forced", tier, drained, drainMilliseconds, preCopyMilliseconds, preCopy, restarted, walBytesBefore, walBytesAfter, emptied, heldMilliseconds, beforeTurnMilliseconds, beforeTurn, flushFailed, answers, samples, note = NoConnectionInTransaction, error };
    }

    var json = JsonSerializer.Serialize(payload, LogJsonOptions);
    Console.WriteLine(json);
    if (!emptied || attempt.Tier2)
    {
      PersistDiagnosticLine(attempt.DatabasePath, json);
    }
  }

  private static void WriteLine(object line) =>
      Console.WriteLine(JsonSerializer.Serialize(line, LogJsonOptions));

  private static void PersistDiagnosticLine(string databasePath, string json)
  {
    try
    {
      var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
      if (string.IsNullOrEmpty(directory))
      {
        return;
      }

      var logPath = Path.Combine(directory, DiagnosticLogFileName);
      lock (DiagnosticLogLock)
      {
        var info = new FileInfo(logPath);
        if (info.Exists && info.Length >= DiagnosticLogMaxBytes)
        {
          File.Move(logPath, logPath + ".1", overwrite: true);
        }

        File.AppendAllText(logPath, json + Environment.NewLine);
      }
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
      // Diagnostic logging must never break a checkpoint.
    }
  }

  /// <summary>What one forced checkpoint did, for its line.</summary>
  private sealed class ForcedAttempt(string databasePath)
  {
    public string DatabasePath { get; } = databasePath;

    /// <summary>The time the write turn is held.</summary>
    public Stopwatch Held { get; } = new();

    /// <summary>The answers of the copies before the write turn.</summary>
    public List<long[]> BeforeTurn { get; } = new();

    /// <summary>The answers of the calls in the write turn.</summary>
    public List<long[]> Answers { get; } = new();

    public LibraryConnectionSamples Connections { get; } = new(databasePath);

    public long BeforeTurnMilliseconds { get; set; }

    public long PreCopyMilliseconds { get; set; }

    public long[]? PreCopy { get; set; }

    public long CheckpointedFrames { get; set; } = -1;

    public HashSet<LibraryConnection>? PinningConnections { get; set; }

    public long DrainMilliseconds { get; set; }

    public bool Tier2 { get; set; }

    public bool Drained { get; set; }

    public bool Restarted { get; set; }

    public long WalBytesBefore { get; set; }

    public long WalBytesAfter { get; set; }

    public bool Emptied { get; set; }

    /// <summary>True when the flush of the database file before the write turn failed, else null.</summary>
    public bool? FlushFailed { get; set; }

    public string? Error { get; set; }
  }

  /// <summary>
  /// Interrupts the checkpoint call of a connection once its time is up, and again every few milliseconds until it is
  /// disposed: an interrupt that comes while no call runs is lost, so a call that starts after the time is still ended.
  /// </summary>
  private sealed class CheckpointInterrupter : IDisposable
  {
    private readonly object gate = new();
    private readonly SqliteConnection connection;
    private readonly Timer timer;
    private bool stopped;

    public CheckpointInterrupter(SqliteConnection connection, TimeSpan due)
    {
      this.connection = connection;
      timer = new Timer(_ => Interrupt(), null, due < TimeSpan.Zero ? TimeSpan.Zero : due, InterruptRepeat);
    }

    public void Dispose()
    {
      lock (gate)
      {
        stopped = true;
      }

      timer.Dispose();
    }

    private void Interrupt()
    {
      lock (gate)
      {
        if (!stopped)
        {
          SQLitePCL.raw.sqlite3_interrupt(connection.Handle);
        }
      }
    }
  }
}
