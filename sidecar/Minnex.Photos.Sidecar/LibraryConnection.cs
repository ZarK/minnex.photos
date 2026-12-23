using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>What a connection to the library database is for.</summary>
internal enum LibraryConnectionMode
{
  Read,
  ReadWrite,
  InteractiveWriter,
  Writer,

  /// <summary>A connection of its own for a checkpoint that waits for readers.</summary>
  Checkpoint,
}

/// <summary>A connection to the library database that is open now, and the code that opened it.</summary>
internal sealed record LibraryConnectionNote(string File, int Line, LibraryConnectionMode Mode, DateTimeOffset Opened)
{
  /// <summary>The mode as the engine log writes it.</summary>
  public string ModeName => Mode switch
  {
    LibraryConnectionMode.Read => "read",
    LibraryConnectionMode.ReadWrite => "read-write",
    LibraryConnectionMode.InteractiveWriter => "interactive-writer",
    LibraryConnectionMode.Writer => "writer",
    _ => "checkpoint",
  };
}

/// <summary>
/// A connection to the library database that is noted while it is open (<see cref="LibraryConnections"/>). When it is
/// closed with a transaction still open, it says so in the engine log and rolls the transaction back, so a pooled
/// connection never keeps a read after the code that opened it closed it. It knows the statement that was started on
/// it last and when (<see cref="LastStatement"/>).
/// </summary>
internal sealed class LibraryConnection : SqliteConnection
{
  private StartedStatement? lastStatement;

  private readonly string databasePath;
  private readonly LibraryConnectionMode mode;
  private readonly string callerFile;
  private readonly int callerLine;

  public LibraryConnection(string connectionString, string databasePath, LibraryConnectionMode mode, string callerFile, int callerLine)
      : base(connectionString)
  {
    this.databasePath = Path.GetFullPath(databasePath);
    this.mode = mode;
    this.callerFile = Path.GetFileName(callerFile.Replace('\\', '/'));
    this.callerLine = callerLine;
  }

  /// <summary>The full path to the library database file.</summary>
  public string DatabasePath => databasePath;

  /// <summary>The mode this connection was opened with.</summary>
  public LibraryConnectionMode Mode => mode;

  /// <summary>The statement that was started on the connection last, or null before the first.</summary>
  public StartedStatement? LastStatement => Volatile.Read(ref lastStatement);

  /// <summary>A command that tells the connection each time it starts a statement.</summary>
  public override SqliteCommand CreateCommand() => new LibraryCommand(this) { CommandTimeout = DefaultTimeout, Transaction = Transaction };

  public override void Open()
  {
    base.Open();
    if (mode == LibraryConnectionMode.ReadWrite)
    {
      SQLitePCL.raw.sqlite3_db_status(Handle, SQLitePCL.raw.SQLITE_DBSTATUS_CACHE_WRITE, out _, out _, 1);
    }

    LibraryConnections.Note(this, databasePath, new LibraryConnectionNote(callerFile, callerLine, mode, DateTimeOffset.UtcNow));
  }

  public override void Close()
  {
    var wrotePages = false;
    if (State == System.Data.ConnectionState.Open)
    {
      try
      {
        EndLeftTransaction();
        if (mode == LibraryConnectionMode.ReadWrite)
        {
          wrotePages = PipelineSqlite.NoteReadWriteClose(this, databasePath);
        }
      }
      finally
      {
        LibraryConnections.Forget(this);
      }
    }

    base.Close();
    if (wrotePages)
    {
      PipelineSqlite.CheckpointInBackgroundIfDue(databasePath);
    }
  }

  private void NoteStatement(string text) => Volatile.Write(ref lastStatement, new StartedStatement(text, Stopwatch.GetTimestamp()));

  private void EndLeftTransaction()
  {
    if (SQLitePCL.raw.sqlite3_get_autocommit(Handle) != 0)
    {
      return;
    }

    Console.WriteLine(JsonSerializer.Serialize(new { @event = "database.connection.left_in_transaction", file = callerFile, line = callerLine }));
    try
    {
      using var command = CreateCommand();
      command.CommandText = "ROLLBACK;";
      command.ExecuteNonQuery();
    }
    catch (SqliteException)
    {
      // The transaction could not be ended here: the connection leaves the pool instead of keeping its read there.
      ClearPool(this);
    }
  }

  /// <summary>Every way a command runs its statement goes through <see cref="ExecuteReader(CommandBehavior)"/>.</summary>
  private sealed class LibraryCommand : SqliteCommand
  {
    private readonly LibraryConnection owner;

    public LibraryCommand(LibraryConnection owner)
    {
      this.owner = owner;
      Connection = owner;
    }

    public override SqliteDataReader ExecuteReader(CommandBehavior behavior)
    {
      owner.NoteStatement(CommandText);
      return base.ExecuteReader(behavior);
    }
  }
}

/// <summary>A statement and the moment it was started (<see cref="Stopwatch.GetTimestamp"/>).</summary>
internal sealed record StartedStatement(string Text, long Started)
{
  /// <summary>The seconds since the statement was started.</summary>
  public double Seconds => Stopwatch.GetElapsedTime(Started).TotalSeconds;
}

/// <summary>The connections to the library database that the engine has open now, with the code that opened each.</summary>
internal static class LibraryConnections
{
  private static readonly ConcurrentDictionary<LibraryConnection, (string DatabasePath, LibraryConnectionNote Note)> Open = new(ReferenceEqualityComparer.Instance);

  /// <summary>The connections to the database at <paramref name="databasePath"/> that are open now.</summary>
  public static IReadOnlyList<LibraryConnectionNote> Of(string databasePath)
  {
    var path = Path.GetFullPath(databasePath);
    return Open.Values
        .Where(entry => string.Equals(entry.DatabasePath, path, StringComparison.OrdinalIgnoreCase))
        .Select(entry => entry.Note)
        .OrderBy(note => note.Opened)
        .ToArray();
  }

  /// <summary>
  /// The connections to the database that hold a transaction or run a statement now, asked of each connection without
  /// waiting for it (<see cref="SqliteNative.TransactionOf"/>).
  /// </summary>
  public static IReadOnlyList<(LibraryConnection Connection, LibraryConnectionNote Note, LibraryTransaction State)> InTransaction(string databasePath)
  {
    var path = Path.GetFullPath(databasePath);
    return Open
        .Where(entry => string.Equals(entry.Value.DatabasePath, path, StringComparison.OrdinalIgnoreCase))
        .Select(entry => (Connection: entry.Key, entry.Value.Note, State: SqliteNative.TransactionOf(entry.Key)))
        .Where(entry => entry.State != LibraryTransaction.None)
        .ToArray();
  }

  public static void Note(LibraryConnection connection, string databasePath, LibraryConnectionNote note) =>
      Open[connection] = (databasePath, note);

  public static void Forget(LibraryConnection connection) => Open.TryRemove(connection, out _);
}

/// <summary>
/// What the connections to the library database held at chosen moments: each sample notes the connections that were
/// inside a transaction or ran a statement, so a connection that holds one read through several samples is told from
/// connections that are only open.
/// </summary>
internal sealed class LibraryConnectionSamples(string databasePath)
{
  private const int StatementCharacters = 200;

  private readonly Dictionary<LibraryConnection, (LibraryConnectionNote Note, int Seen, LibraryTransaction State, StartedStatement? Statement, double StatementSeconds)> held = new(ReferenceEqualityComparer.Instance);

  /// <summary>How many samples were taken.</summary>
  public int Count { get; private set; }

  public void Take()
  {
    Count++;
    foreach (var (connection, note, state) in LibraryConnections.InTransaction(databasePath))
    {
      // The statement is read after the state: a connection found inside a transaction started that statement, or one
      // after it, before now.
      var statement = connection.LastStatement;
      var seconds = statement?.Seconds ?? 0;
      var seen = held.TryGetValue(connection, out var before) ? before.Seen + 1 : 1;
      held[connection] = seen > 1 && before.StatementSeconds > seconds
          ? (note, seen, state, before.Statement, before.StatementSeconds)
          : (note, seen, state, statement, seconds);
    }
  }

  /// <summary>
  /// Every connection that a sample found inside a transaction, oldest first: where it was opened, its mode, the seconds
  /// it is open, in how many samples it was inside a transaction, what it held at the last of them, and the statement it
  /// had started last with the longest time since that start that a sample saw. A connection inside a transaction that
  /// started no statement for that long has held one read or write for that long.
  /// </summary>
  public object[] Held(DateTimeOffset now) => held.Values
      .OrderBy(entry => entry.Note.Opened)
      .Select(entry => (object)new
      {
        file = entry.Note.File,
        line = entry.Note.Line,
        mode = entry.Note.ModeName,
        seconds = Math.Round((now - entry.Note.Opened).TotalSeconds, 1),
        inTransaction = entry.Seen,
        state = entry.State switch
        {
          LibraryTransaction.Read => "read",
          LibraryTransaction.Write => "write",
          _ => "statement",
        },
        statementSeconds = Math.Round(entry.StatementSeconds, 1),
        statement = entry.Statement is null ? null : Start(entry.Statement.Text),
      })
      .ToArray();

  /// <summary>The start of a statement, on one line.</summary>
  private static string Start(string text)
  {
    var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    return line.Length <= StatementCharacters ? line : line[..StatementCharacters];
  }
}
