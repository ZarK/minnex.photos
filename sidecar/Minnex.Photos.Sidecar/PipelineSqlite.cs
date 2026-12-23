namespace Minnex.Photos.Sidecar;

using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

/// <summary>Who waits for a write turn. Interactive and dispatch turns go before every waiting pipeline turn.</summary>
internal enum WriteTurnPriority
{
  Pipeline,

  /// <summary>A write the user waits for, such as a user intent command.</summary>
  Interactive,

  /// <summary>
  /// The scheduler's dispatch pass, which starts the stages that items became ready for. It is
  /// short, and the first batch of each started stage waits for it, so it takes its turn with the
  /// interactive writes, in arrival order among them.
  /// </summary>
  Dispatch,
}

/// <summary>
/// The one connection factory for pipeline code. Every connection enables foreign keys, uses
/// synchronous=NORMAL (the database runs in WAL mode) and waits up to five seconds for a lock.
/// Pipeline write transactions take a write turn first (<see cref="TakeWriteTurn"/>). The engine
/// writer and user intent writes never checkpoint the WAL inside a commit; they count what they
/// wrote (<see cref="NoteCommit"/>) and checkpoint after they release the turn
/// (<see cref="CheckpointIfDue"/>). Other write connections keep an automatic checkpoint at a
/// high threshold, so the WAL stays bounded while only they write. Every connection it opens is noted
/// (<see cref="LibraryConnections"/>) until it closes.
/// </summary>
internal static partial class PipelineSqlite
{
  private const string CommonPragmas = "PRAGMA foreign_keys = ON; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000;";
  private const string ReadPragmas = "PRAGMA temp_store = MEMORY; PRAGMA cache_size = -32768; PRAGMA mmap_size = 1073741824;";
  private const string WriterPragmas = "PRAGMA temp_store = MEMORY; PRAGMA cache_size = -131072; PRAGMA mmap_size = 1073741824; PRAGMA journal_size_limit = 67108864;";

  /// <summary>
  /// A commit never checkpoints the WAL by itself: an automatic checkpoint runs inside the commit
  /// that crosses its threshold, while the write turn is held, and can take hundreds of
  /// milliseconds of disk work that every waiting writer, the user's included, waits behind.
  /// </summary>
  private const string NoAutomaticCheckpoint = "PRAGMA wal_autocheckpoint = 0;";

  /// <summary>
  /// A checkpoint is due once this many pages were written to the WAL since the last one: the
  /// threshold of SQLite's own automatic checkpoint, so checkpoints come as often as they did
  /// inside commits.
  /// </summary>
  private const int CheckpointPages = 1_000;

  private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, WriteTurn> WriteTurns = new(StringComparer.OrdinalIgnoreCase);
  private static readonly AsyncLocal<bool> InteractiveRequest = new();

  /// <summary>True while the current async flow is serving an interactive HTTP request.</summary>
  public static bool IsInteractiveRequest => InteractiveRequest.Value;

  /// <summary>
  /// Marks the current async flow as an interactive request until disposed, so UI reads never
  /// block behind a background WAL reader drain.
  /// </summary>
  public static IDisposable BeginInteractiveRequest()
  {
    var previous = InteractiveRequest.Value;
    InteractiveRequest.Value = true;
    return new InteractiveRequestScope(previous);
  }

  /// <summary>
  /// Clears the interactive-request marker for the current async flow until disposed, so background work
  /// spawned during an HTTP request never inherits <see cref="IsInteractiveRequest"/> and bypasses Tier-2
  /// WAL reader draining.
  /// </summary>
  public static IDisposable BeginBackgroundScope()
  {
    var previous = InteractiveRequest.Value;
    InteractiveRequest.Value = false;
    return new InteractiveRequestScope(previous);
  }

  public static SqliteConnection OpenReadWrite(string databasePath, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) =>
      Open(databasePath, LibraryConnectionMode.ReadWrite, CommonPragmas + " " + NoAutomaticCheckpoint, callerFile, callerLine);

  /// <summary>
  /// A write connection for user intent commands: it never checkpoints inside a commit. Its
  /// writer calls <see cref="NoteCommit"/> after each commit and checkpoints after the turn.
  /// </summary>
  public static SqliteConnection OpenInteractiveWriter(string databasePath, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) =>
      Open(databasePath, LibraryConnectionMode.InteractiveWriter, CommonPragmas + " " + NoAutomaticCheckpoint, callerFile, callerLine);

  public static SqliteConnection OpenRead(string databasePath, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) =>
      Open(databasePath, LibraryConnectionMode.Read, CommonPragmas + " " + ReadPragmas, callerFile, callerLine);

  /// <summary>True when <paramref name="tableName"/> exists in <c>sqlite_master</c> on <paramref name="connection"/>.</summary>
  public static bool TableExists(SqliteConnection connection, string tableName, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
    command.Parameters.AddWithValue("$name", tableName);
    return command.ExecuteScalar() is long exists && exists == 1;
  }

  /// <summary>
  /// Until it is disposed, every read on the connection sees the database as it was at the first of them, whatever
  /// commits meanwhile: a pass that reads the library in several queries and keeps what it read (a hash, a version)
  /// reads it this way, so a change committed between two of its reads never leaves it keeping the newer state with
  /// work made from the older one. In WAL mode a reader never holds a writer up. The commands of the connection need
  /// no transaction of their own.
  /// </summary>
  public static IDisposable ReadSnapshot(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    LibraryConnection? library = connection is LibraryConnection { Mode: LibraryConnectionMode.Read } read ? read : null;
    WriteTurn? readTurn = null;
    if (library is not null && !IsInteractiveRequest)
    {
      readTurn = TurnOf(library.DatabasePath);
      readTurn.EnterRead();
    }

    try
    {
      using var command = connection.CreateCommand();
      command.CommandText = "BEGIN;";
      command.ExecuteNonQuery();
    }
    catch
    {
      readTurn?.ExitRead();
      throw;
    }

    return new Snapshot(connection, readTurn);
  }

  /// <summary>Connection for the single engine writer: a 128 MB page cache, memory temp store, 1 GB mmap, and a bounded WAL file.</summary>
  public static SqliteConnection OpenWriter(string databasePath, [CallerFilePath] string callerFile = "", [CallerLineNumber] int callerLine = 0) =>
      Open(databasePath, LibraryConnectionMode.Writer, CommonPragmas + " " + WriterPragmas + " " + NoAutomaticCheckpoint, callerFile, callerLine);

  /// <summary>
  /// Runs bounded SQLite query-planner optimization (<c>PRAGMA analysis_limit = 400; PRAGMA optimize(0x10002);</c>)
  /// on a short read-write connection. Catches <see cref="SqliteException"/> and <see cref="IOException"/> so
  /// startup and clean shutdown never fail on advisory statistics updates.
  /// </summary>
  public static void Optimize(string databasePath)
  {
    try
    {
      using var writeTurn = TakeWriteTurn(databasePath, WriteTurnPriority.Pipeline);
      using var connection = Open(databasePath, LibraryConnectionMode.ReadWrite, CommonPragmas + " " + NoAutomaticCheckpoint, pooling: false);
      using var command = connection.CreateCommand();
      command.CommandText = "PRAGMA analysis_limit = 400; PRAGMA optimize(0x10002);";
      command.ExecuteNonQuery();
    }
    catch (Exception exception) when (exception is SqliteException or IOException)
    {
      // Advisory optimization must never fail startup or shutdown.
    }
  }

  /// <summary>
  /// Waits for this process's turn to write to the database and holds it until disposed. Take it
  /// before BEGIN IMMEDIATE and dispose it after COMMIT or ROLLBACK.
  /// </summary>
  /// <remarks>
  /// SQLite does not queue writers: a connection that waits for the write lock polls for it. The
  /// engine writer starts its next transaction right after each commit, so while it is busy every
  /// other writer of the process would lose the lock to it until it goes idle, and the dispatcher
  /// could not start downstream stages while discovery streams. Turns are granted in arrival
  /// order, so each pipeline write transaction runs, at the latest, after the transactions that
  /// were already waiting. An interactive turn is granted before every waiting pipeline turn, in
  /// arrival order among interactive turns.
  /// </remarks>
  public static IDisposable TakeWriteTurn(string databasePath, WriteTurnPriority priority = WriteTurnPriority.Pipeline) =>
      TurnOf(databasePath).Take(priority);

  /// <summary>
  /// True while an interactive write or a dispatch pass waits for the turn. A long pipeline write
  /// transaction checks it between requests and commits early, so they wait for one request at most.
  /// </summary>
  public static bool InteractiveWriteWaiting(string databasePath) => TurnOf(databasePath).InteractiveWaiting;

  /// <summary>How many interactive and pipeline write-turn tickets have been requested for <paramref name="databasePath"/>.</summary>
  internal static (long Interactive, long Pipeline) TicketsTaken(string databasePath) => TurnOf(databasePath).TicketsTaken();

  /// <summary>
  /// Counts the pages a connection wrote to the WAL since it was last counted. A writer calls it
  /// after each commit.
  /// </summary>
  public static void NoteCommit(SqliteConnection connection, string databasePath)
  {
    SQLitePCL.raw.sqlite3_db_status(connection.Handle, SQLitePCL.raw.SQLITE_DBSTATUS_CACHE_WRITE, out var pages, out _, 1);
    if (pages > 0)
    {
      TurnOf(databasePath).AddWrittenPages(pages);
    }
  }

  /// <summary>
  /// Counts any uncounted WAL pages written on an <see cref="OpenReadWrite"/> connection as it closes,
  /// returning true when pages were written so the caller triggers <see cref="CheckpointInBackgroundIfDue"/>
  /// outside the connection without uncoordinated auto-checkpoints inside write transactions.
  /// </summary>
  internal static bool NoteReadWriteClose(SqliteConnection connection, string databasePath)
  {
    if (connection.Handle is null || connection.Handle.IsClosed)
    {
      return false;
    }

    SQLitePCL.raw.sqlite3_db_status(connection.Handle, SQLitePCL.raw.SQLITE_DBSTATUS_CACHE_WRITE, out var pages, out _, 1);
    if (pages > 0)
    {
      TurnOf(databasePath).AddWrittenPages(pages);
      return true;
    }

    return false;
  }

  /// <summary>
  /// Checkpoints the WAL (PASSIVE: it waits for no reader or writer) once 1,000 pages were written
  /// since the last checkpoint. A writer calls it after it released the write turn, so the
  /// checkpoint's disk work never delays another writer; the engine writer calls it right after
  /// its commits, so the WAL is mostly copied back before its next write. A PASSIVE checkpoint never
  /// lets SQLite start the WAL file over while reads overlap, so after each one a large file is
  /// started over by a forced checkpoint (<see cref="ForceCheckpointInBackgroundIfLarge"/>).
  /// </summary>
  public static void CheckpointIfDue(SqliteConnection connection, string databasePath) =>
      CheckpointIfDue(connection, databasePath, ForcedCheckpointLimits.Default);

  /// <summary><see cref="CheckpointIfDue(SqliteConnection, string)"/> with other sizes and times of the forced checkpoint.</summary>
  internal static void CheckpointIfDue(SqliteConnection connection, string databasePath, ForcedCheckpointLimits limits)
  {
    var turn = TurnOf(databasePath);
    if (!turn.StartCheckpoint(CheckpointPages))
    {
      return;
    }

    try
    {
      using var command = connection.CreateCommand();
      command.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
      command.ExecuteNonQuery();
    }
    catch (SqliteException exception) when ((exception.SqliteErrorCode & 0xFF) is 5 or 6)
    {
      // Another connection checkpoints now; the next write checkpoints again.
    }
    finally
    {
      turn.FinishCheckpoint();
    }

    ForceCheckpointInBackgroundIfLarge(databasePath, turn, limits);
  }

  /// <summary>
  /// <see cref="CheckpointIfDue"/> on a connection of its own, in the background, for a writer
  /// that answers the user and must not wait for the disk work.
  /// </summary>
  public static void CheckpointInBackgroundIfDue(string databasePath)
  {
    if (!TurnOf(databasePath).CheckpointDue(CheckpointPages))
    {
      return;
    }

    ThreadPool.UnsafeQueueUserWorkItem(
        path =>
        {
          try
          {
            using var connection = OpenReadWrite(path);
            CheckpointIfDue(connection, path);
          }
          catch (Exception exception) when (exception is SqliteException or IOException)
          {
            // The next write checkpoints again.
          }
        },
        databasePath,
        preferLocal: false);
  }

  /// <summary>Blocks non-interactive callers while a Tier-2 emergency checkpoint drains pipeline readers.</summary>
  internal static void WaitIfDrainingReads(string databasePath)
  {
    if (IsInteractiveRequest)
    {
      return;
    }

    TurnOf(databasePath).WaitIfDrainingReads();
  }

  /// <summary>True while a Tier-2 emergency checkpoint is actively draining pipeline readers.</summary>
  internal static bool IsDrainingReads(string databasePath) => TurnOf(databasePath).IsDrainingReads;

  /// <summary>Number of non-interactive pipeline read snapshots currently admitted.</summary>
  internal static int ActivePipelineReaders(string databasePath) => TurnOf(databasePath).ActiveReaders;

  private static WriteTurn TurnOf(string databasePath) =>
      WriteTurns.GetOrAdd(Path.GetFullPath(databasePath), _ => new WriteTurn());

  /// <summary>
  /// Opens a connection to the library database and runs <paramref name="pragmas"/> on it. The connection is noted with
  /// its mode and the file and line of the code that opens it until it closes (<see cref="LibraryConnections"/>).
  /// </summary>
  internal static SqliteConnection Open(
      string databasePath,
      LibraryConnectionMode mode,
      string pragmas,
      [CallerFilePath] string callerFile = "",
      [CallerLineNumber] int callerLine = 0,
      bool pooling = true)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    if (mode == LibraryConnectionMode.Read)
    {
      WaitIfDrainingReads(databasePath);
    }

    var builder = new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = mode == LibraryConnectionMode.Read ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
    };
    if (!pooling)
    {
      builder.Pooling = false;
    }

    var connection = new LibraryConnection(builder.ToString(), databasePath, mode, callerFile, callerLine);
    try
    {
      connection.Open();
      if (SQLitePCL.raw.sqlite3_get_autocommit(connection.Handle) == 0)
      {
        // A pooled handle returned inside an unfinished transaction cannot change PRAGMA synchronous.
        using var rollback = connection.CreateCommand();
        rollback.CommandText = "ROLLBACK;";
        rollback.ExecuteNonQuery();
      }

      if (pragmas.Length > 0)
      {
        using var command = connection.CreateCommand();
        command.CommandText = pragmas;
        command.ExecuteNonQuery();
      }
    }
    catch
    {
      connection.Dispose();
      throw;
    }

    return connection;
  }

  /// <summary>Restores <see cref="InteractiveRequest"/> when an interactive request finishes.</summary>
  private sealed class InteractiveRequestScope(bool previous) : IDisposable
  {
    private int disposed;

    public void Dispose()
    {
      if (Interlocked.Exchange(ref disposed, 1) == 0)
      {
        InteractiveRequest.Value = previous;
      }
    }
  }

  /// <summary>The read transaction of <see cref="ReadSnapshot"/>, ended when disposed.</summary>
  private sealed class Snapshot(SqliteConnection connection, WriteTurn? readTurn) : IDisposable
  {
    private bool ended;

    public void Dispose()
    {
      if (ended)
      {
        return;
      }

      ended = true;
      try
      {
        // A transaction SQLite already ended on an error has nothing left to end.
        if (SQLitePCL.raw.sqlite3_get_autocommit(connection.Handle) == 0)
        {
          using var command = connection.CreateCommand();
          command.CommandText = "ROLLBACK;";
          command.ExecuteNonQuery();
        }
      }
      finally
      {
        readTurn?.ExitRead();
      }
    }
  }

  /// <summary>
  /// A ticket lock with two queues: turns are granted in the order they were requested, and
  /// every waiting interactive ticket goes before every waiting pipeline ticket.
  /// </summary>
  private sealed class WriteTurn
  {
    private readonly object gate = new();
    private readonly object drainLock = new();
    private readonly ManualResetEventSlim readGate = new(initialState: true);
    private int drainingReads;
    private int activePipelineReaders;
    private long readerExits;
    private long nextPipelineTicket;
    private long servingPipeline;
    private long nextInteractiveTicket;
    private long servingInteractive;
    private int interactiveWaiting;
    private bool held;
    private long pagesSinceCheckpoint;
    private bool checkpointing;
    private bool forcedRunning;
    private DateTimeOffset lastForced = DateTimeOffset.MinValue;
    private TimeSpan? forcedGap;
    private bool lastEmergencyDrainFailed;
    private long lastEmergencyFailReaderExits;
    private long lastEmergencyCheckpointedFrames = -1;
    private HashSet<LibraryConnection>? lastEmergencyPinningConnections;

    public bool InteractiveWaiting => Volatile.Read(ref interactiveWaiting) > 0;

    public (long Interactive, long Pipeline) TicketsTaken()
    {
      lock (gate)
      {
        return (nextInteractiveTicket, nextPipelineTicket);
      }
    }

    public IDisposable Take(WriteTurnPriority priority)
    {
      lock (gate)
      {
        if (priority != WriteTurnPriority.Pipeline)
        {
          var ticket = nextInteractiveTicket++;
          interactiveWaiting++;
          while (held || ticket != servingInteractive)
          {
            Monitor.Wait(gate);
          }

          interactiveWaiting--;
          servingInteractive++;
        }
        else
        {
          var ticket = nextPipelineTicket++;
          while (held || interactiveWaiting > 0 || ticket != servingPipeline)
          {
            Monitor.Wait(gate);
          }

          servingPipeline++;
        }

        held = true;
      }

      return new Held(this);
    }

    public void AddWrittenPages(int pages)
    {
      lock (gate)
      {
        pagesSinceCheckpoint += pages;
      }
    }

    /// <summary>Blocks while a Tier-2 emergency checkpoint is draining pipeline readers. Single volatile read when open.</summary>
    public void WaitIfDrainingReads()
    {
      if (Volatile.Read(ref drainingReads) != 0)
      {
        readGate.Wait();
      }
    }

    /// <summary>Admits a pipeline read snapshot, waiting if a Tier-2 drain is active.</summary>
    public void EnterRead()
    {
      while (true)
      {
        if (Volatile.Read(ref drainingReads) != 0)
        {
          readGate.Wait();
          continue;
        }

        Interlocked.Increment(ref activePipelineReaders);
        if (Volatile.Read(ref drainingReads) == 0)
        {
          return;
        }

        // Lost race with BeginReadDrain: release before waiting on the gate.
        ExitRead();
      }
    }

    /// <summary>Releases a pipeline read snapshot admission.</summary>
    public void ExitRead()
    {
      Interlocked.Increment(ref readerExits);
      var remaining = Interlocked.Decrement(ref activePipelineReaders);
      if (remaining == 0 && Volatile.Read(ref drainingReads) != 0)
      {
        lock (drainLock)
        {
          if (Volatile.Read(ref activePipelineReaders) == 0)
          {
            Monitor.PulseAll(drainLock);
          }
        }
      }
    }

    /// <summary>Closes the pipeline reader admission gate for a Tier-2 emergency checkpoint.</summary>
    public void BeginReadDrain()
    {
      lock (drainLock)
      {
        readGate.Reset();
        Interlocked.Exchange(ref drainingReads, 1);
      }
    }

    /// <summary>Reopens the pipeline reader admission gate after a Tier-2 emergency checkpoint.</summary>
    public void EndReadDrain()
    {
      lock (drainLock)
      {
        Interlocked.Exchange(ref drainingReads, 0);
        readGate.Set();
        Monitor.PulseAll(drainLock);
      }
    }

    /// <summary>True while the pipeline reader admission gate is closed for a Tier-2 drain.</summary>
    public bool IsDrainingReads => Volatile.Read(ref drainingReads) != 0;

    /// <summary>Number of pipeline read snapshots currently admitted.</summary>
    public int ActiveReaders => Volatile.Read(ref activePipelineReaders);

    /// <summary>Waits up to <paramref name="timeout"/> for admitted pipeline read snapshots to reach zero.</summary>
    public bool WaitForActiveReadersToDrain(TimeSpan timeout)
    {
      if (Volatile.Read(ref activePipelineReaders) == 0)
      {
        return true;
      }

      if (timeout <= TimeSpan.Zero)
      {
        return false;
      }

      var deadline = DateTimeOffset.UtcNow + timeout;
      lock (drainLock)
      {
        while (Volatile.Read(ref activePipelineReaders) > 0)
        {
          var remaining = deadline - DateTimeOffset.UtcNow;
          if (remaining <= TimeSpan.Zero)
          {
            return false;
          }

          Monitor.Wait(drainLock, remaining);
        }

        return true;
      }
    }

    /// <summary>
    /// Whether a forced checkpoint may start now: none runs, and the gap since the last one started has passed. The gap
    /// is <see cref="ForcedCheckpointLimits.Gap"/> at first and after a try that emptied the file, and doubles after
    /// each try that did not, up to <see cref="ForcedCheckpointLimits.LongestGap"/>. While the WAL stays at or above
    /// <see cref="ForcedCheckpointLimits.EmergencyWalBytes"/>, the gap stays capped at
    /// <see cref="ForcedCheckpointLimits.EmergencyGap"/> unless the exact same pinning reader is still open with zero
    /// forward progress; as soon as any reader turns over or releases its snapshot, the cap drops back to
    /// <see cref="ForcedCheckpointLimits.EmergencyGap"/> immediately.
    /// </summary>
    public bool StartForcedCheckpoint(ForcedCheckpointLimits limits, bool emergency, string databasePath)
    {
      lock (gate)
      {
        var now = DateTimeOffset.UtcNow;
        var gap = forcedGap ?? limits.Gap;
        if (emergency)
        {
          if (lastEmergencyDrainFailed && ReadersTurnedOverSinceEmergencyFailure(databasePath))
          {
            lastEmergencyDrainFailed = false;
            lastEmergencyPinningConnections = null;
          }

          if (!lastEmergencyDrainFailed && gap > limits.EmergencyGap)
          {
            gap = limits.EmergencyGap;
          }
        }

        if (forcedRunning || now - lastForced < gap)
        {
          return false;
        }

        lastForced = now;
        forcedRunning = true;
        return true;
      }
    }

    private bool ReadersTurnedOverSinceEmergencyFailure(string databasePath)
    {
      if (Volatile.Read(ref readerExits) != lastEmergencyFailReaderExits)
      {
        return true;
      }

      if (lastEmergencyPinningConnections is { Count: > 0 } previous)
      {
        var current = LibraryConnections.InTransaction(databasePath);
        return !current.Any(entry => previous.Contains(entry.Connection));
      }

      return false;
    }

    /// <summary>
    /// Waits until no PASSIVE checkpoint runs and marks a checkpoint as running, so none starts beside the forced one:
    /// <see cref="StartCheckpoint"/> answers false meanwhile and the written pages stay counted.
    /// </summary>
    public void TakeCheckpointing()
    {
      lock (gate)
      {
        while (checkpointing)
        {
          Monitor.Wait(gate);
        }

        checkpointing = true;
      }
    }

    /// <summary>Ends a forced checkpoint and sets the gap before the next one.</summary>
    public void FinishForcedCheckpoint(
        bool tookCheckpointing,
        bool emptied,
        bool emergency,
        bool drainProgressed,
        long checkpointedFrames,
        HashSet<LibraryConnection>? pinningConnections,
        ForcedCheckpointLimits limits)
    {
      lock (gate)
      {
        if (tookCheckpointing)
        {
          checkpointing = false;
        }

        forcedRunning = false;
        var gap = forcedGap ?? limits.Gap;
        var madeForwardProgress = emergency
            && lastEmergencyCheckpointedFrames >= 0
            && checkpointedFrames > lastEmergencyCheckpointedFrames;
        if (emptied)
        {
          forcedGap = limits.Gap;
          lastEmergencyDrainFailed = false;
          lastEmergencyPinningConnections = null;
          lastEmergencyCheckpointedFrames = -1;
        }
        else if (emergency && (drainProgressed || madeForwardProgress))
        {
          forcedGap = TimeSpan.FromTicks(Math.Min(gap.Ticks * 2, limits.EmergencyGap.Ticks));
          lastEmergencyDrainFailed = false;
          lastEmergencyPinningConnections = null;
          lastEmergencyCheckpointedFrames = checkpointedFrames >= 0 ? checkpointedFrames : lastEmergencyCheckpointedFrames;
        }
        else
        {
          forcedGap = TimeSpan.FromTicks(Math.Min(gap.Ticks * 2, limits.LongestGap.Ticks));
          lastEmergencyDrainFailed = emergency;
          lastEmergencyFailReaderExits = Volatile.Read(ref readerExits);
          lastEmergencyPinningConnections = emergency ? pinningConnections : null;
          if (emergency && checkpointedFrames >= 0)
          {
            lastEmergencyCheckpointedFrames = checkpointedFrames;
          }
        }

        Monitor.PulseAll(gate);
      }
    }

    /// <summary>The gap before the next forced checkpoint, or null before the first one ended.</summary>
    public TimeSpan? ForcedGap
    {
      get
      {
        lock (gate)
        {
          return forcedGap;
        }
      }
    }

    public bool CheckpointDue(int pages)
    {
      lock (gate)
      {
        return !checkpointing && pagesSinceCheckpoint >= pages;
      }
    }

    public bool StartCheckpoint(int pages)
    {
      lock (gate)
      {
        if (checkpointing || pagesSinceCheckpoint < pages)
        {
          return false;
        }

        checkpointing = true;
        pagesSinceCheckpoint = 0;
        return true;
      }
    }

    public void FinishCheckpoint()
    {
      lock (gate)
      {
        checkpointing = false;
        Monitor.PulseAll(gate);
      }
    }

    private void Release()
    {
      lock (gate)
      {
        held = false;
        Monitor.PulseAll(gate);
      }
    }

    private sealed class Held : IDisposable
    {
      private WriteTurn? turn;

      public Held(WriteTurn turn) => this.turn = turn;

      public void Dispose() => Interlocked.Exchange(ref turn, null)?.Release();
    }
  }
}
