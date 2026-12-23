using System.Runtime.CompilerServices;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The engine knows which connection to the library database is open and where it was opened, and a connection closed
/// inside a transaction lets its read go instead of keeping it in the pool.
/// </summary>
internal static class LibraryConnectionTests
{
  public static void Run()
  {
    EveryLibraryConnectionIsNotedUntilItCloses();
    AConnectionClosedInsideATransactionIsToldAndLetsGo();
    AConnectionSaysWhatItHoldsWithoutBeingWaitedFor();
    TheDatabaseFileIsFlushedThroughAConnection();
    Console.WriteLine("Library connection tests passed.");
  }

  private static void EveryLibraryConnectionIsNotedUntilItCloses()
  {
    using var library = new WalCheckpointTests.TestLibrary();
    var path = library.Path;
    var registry = PipelineReferenceStages.CreateRegistry();
    var expected = new List<(string File, int Line, string Mode)>();
    var opened = new List<SqliteConnection>();
    void Opened(SqliteConnection connection, string file, int line, string mode)
    {
      opened.Add(connection);
      expected.Add((file, line, mode));
    }

    Opened(PipelineSqlite.OpenRead(path), "LibraryConnectionTests.cs", LineHere(), "read");
    Opened(PipelineSqlite.OpenReadWrite(path), "LibraryConnectionTests.cs", LineHere(), "read-write");
    Opened(PipelineSqlite.OpenInteractiveWriter(path), "LibraryConnectionTests.cs", LineHere(), "interactive-writer");
    Opened(PipelineSqlite.OpenWriter(path), "LibraryConnectionTests.cs", LineHere(), "writer");
    var services = new (Func<SqliteConnection> Open, string File, string Mode)[]
    {
      (() => new ResolutionRulesetRepository(path).OpenConnection(), "MetadataResolutionEngine.cs", "read"),
      (() => new PipelineJobCreationService(path, registry).OpenConnection(), "PipelineJobCreationService.cs", "read-write"),
      (() => new PipelineJobStateService(path).OpenConnection(), "PipelineJobStateService.cs", "read"),
      (() => new PipelineRerunService(path, registry).OpenConnection(), "PipelineRerunService.cs", "read"),
      (() => new PipelineRestQueryService(path).OpenConnection(), "PipelineRestQueryService.cs", "read"),
      (() => new ResolutionQueryService(path).OpenConnection(), "ResolutionQueryService.cs", "read"),
    };
    foreach (var service in services)
    {
      var connection = service.Open();
      opened.Add(connection);
      expected.Add((service.File, -1, service.Mode));
    }

    try
    {
      var notes = LibraryConnections.Of(path);
      Require(notes.Count == expected.Count, $"Each of the {expected.Count} open connections is noted; got {notes.Count}.");
      foreach (var (file, line, mode) in expected)
      {
        Require(
            notes.Any(note => note.File == file && note.ModeName == mode && (line < 0 || note.Line == line) && note.Line > 0),
            $"The connection opened in {file}{(line < 0 ? string.Empty : $" at line {line}")} is noted as {mode}; got {string.Join(", ", notes.Select(note => $"{note.File}:{note.Line} {note.ModeName}"))}.");
      }
    }
    finally
    {
      opened.ForEach(connection => connection.Dispose());
    }

    Require(LibraryConnections.Of(path).Count == 0, "No connection is noted after its dispose.");
  }

  private static void AConnectionClosedInsideATransactionIsToldAndLetsGo()
  {
    using var library = new WalCheckpointTests.TestLibrary();
    using var log = WalCheckpointTests.ForcedLines.Capture("database.connection.left_in_transaction");
    var path = library.Path;
    var openLine = LineHere() + 1;
    using (var reader = PipelineSqlite.OpenRead(path))
    {
      Execute(reader, "BEGIN;");
      Require(Scalar(reader, "SELECT count(*) FROM probe;") == 1, "The read sees the one row.");
    }

    Require(log.Lines.Count == 1, $"One line says that a connection was closed inside a transaction; got {log}.");
    Require(log.Lines[0]["file"]!.GetValue<string>() == "LibraryConnectionTests.cs" && log.Lines[0]["line"]!.GetValue<int>() == openLine, $"The line names where the connection was opened; got {log}.");

    using (var writer = PipelineSqlite.OpenReadWrite(path))
    {
      Execute(writer, "INSERT INTO probe (bytes) VALUES (randomblob(4000));");
      using var command = writer.CreateCommand();
      command.CommandText = "PRAGMA wal_checkpoint(PASSIVE);";
      using var answer = command.ExecuteReader();
      answer.Read();
      Require(answer.GetInt64(0) == 0 && answer.GetInt64(1) == answer.GetInt64(2), $"A PASSIVE checkpoint after a later commit copies every frame; it copied {answer.GetInt64(2)} of {answer.GetInt64(1)}.");
    }

    using (var next = PipelineSqlite.OpenRead(path))
    {
      Require(Scalar(next, "SELECT count(*) FROM probe;") == 2, "The next code that takes the connection from the pool reads the new rows.");
    }
  }

  private static void AConnectionSaysWhatItHoldsWithoutBeingWaitedFor()
  {
    using var library = new WalCheckpointTests.TestLibrary();
    var path = library.Path;
    using var idle = PipelineSqlite.OpenRead(path);
    using var reading = PipelineSqlite.OpenRead(path);
    using var writing = PipelineSqlite.OpenReadWrite(path);
    using var partly = PipelineSqlite.OpenRead(path);
    using var working = PipelineSqlite.OpenRead(path);
    Require(LibraryConnections.InTransaction(path).Count == 0, "Open connections that read nothing hold nothing.");

    Execute(reading, "BEGIN;");
    Scalar(reading, "SELECT count(*) FROM probe;");
    Execute(writing, "BEGIN IMMEDIATE;");
    using var command = partly.CreateCommand();
    command.CommandText = "SELECT id FROM probe;";
    var rows = command.ExecuteReader();
    Require(rows.Read(), "The statement gave its first row.");
    // One statement that works for a long time: its connection is locked by the thread that runs it.
    var work = new Thread(() =>
    {
      try
      {
        Scalar(working, "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < 2000000000) SELECT count(*) FROM n;");
      }
      catch (SqliteException)
      {
        // Interrupted below.
      }
    });
    work.Start();
    Thread.Sleep(200);
    try
    {
      var clock = System.Diagnostics.Stopwatch.StartNew();
      var states = LibraryConnections.InTransaction(path).ToDictionary(entry => entry.Connection, entry => entry.State);
      Require(clock.ElapsedMilliseconds < 100, $"The connections are asked without waiting for the statement that runs; it took {clock.ElapsedMilliseconds} ms.");
      Require(!states.ContainsKey((LibraryConnection)idle), "A connection that is only open holds nothing.");
      Require(states.GetValueOrDefault((LibraryConnection)reading) == LibraryTransaction.Read, "A connection after BEGIN and a read holds a read.");
      Require(states.GetValueOrDefault((LibraryConnection)writing) == LibraryTransaction.Write, "A connection after BEGIN IMMEDIATE holds a write.");
      Require(states.GetValueOrDefault((LibraryConnection)partly) == LibraryTransaction.Read, "A connection with a statement that was not read to its end holds a read.");
      Require(states.GetValueOrDefault((LibraryConnection)working) == LibraryTransaction.Statement, "A connection whose statement runs now is told as that.");
      Require(states.Count == 4, $"Four connections hold something; got {states.Count}.");
    }
    finally
    {
      SQLitePCL.raw.sqlite3_interrupt(working.Handle);
      work.Join();
    }

    rows.Dispose();
    Execute(reading, "ROLLBACK;");
    Execute(writing, "ROLLBACK;");
    Require(LibraryConnections.InTransaction(path).Count == 0, "After their transactions and statements ended the connections hold nothing.");
    var closed = PipelineSqlite.OpenRead(path);
    closed.Dispose();
    Require(SqliteNative.TransactionOf(closed) == LibraryTransaction.None, "A closed connection holds nothing.");
  }

  private static void TheDatabaseFileIsFlushedThroughAConnection()
  {
    using var library = new WalCheckpointTests.TestLibrary();
    using var connection = PipelineSqlite.OpenReadWrite(library.Path);
    Execute(connection, "INSERT INTO probe (bytes) VALUES (randomblob(4000));");
    Execute(connection, "PRAGMA wal_checkpoint(PASSIVE);");
    Require(SqliteNative.FlushDatabaseFile(connection), "The flush of the database file through an open connection succeeds.");
    Require(Scalar(connection, "SELECT count(*) FROM probe;") == 2, "The connection reads on after the flush.");
    var closed = PipelineSqlite.OpenRead(library.Path);
    closed.Dispose();
    Require(!SqliteNative.FlushDatabaseFile(closed), "A closed connection flushes nothing.");
  }

  private static int LineHere([CallerLineNumber] int line = 0) => line;

  private static void Execute(SqliteConnection connection, string sql)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  private static long Scalar(SqliteConnection connection, string sql)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
