using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>Opens the library database at the start of the engine: WAL mode, the migrations this build needs, and an empty WAL file.</summary>
internal static class DatabaseBootstrap
{
  /// <summary>Emit a WAL recovery startup step when a leftover write-ahead file is at least this large.</summary>
  internal const long LargeWalStepThresholdBytes = 16L * 1024 * 1024;

  /// <summary>
  /// Opens the library database for the engine. A write-ahead file that an earlier engine left is read once: one
  /// read-only connection stays open from before the first read until the read-write connection has run its first
  /// statement, so no later open reads the file again. A library this build refuses throws before anything is opened
  /// for writing and is not changed. Once the migrations ran, a TRUNCATE checkpoint empties the write-ahead file; it
  /// writes one line <c>wal.checkpoint.start</c> and never makes the library not ready.
  /// </summary>
  public static DatabaseBootstrapResult Run(
      string libraryDatabasePath,
      string? libraryProblem,
      Action<string, string>? emitStartupStep = null)
  {
    SqliteConnection? walReader = null;
    try
    {
      if (libraryProblem is not null)
      {
        throw new InvalidOperationException(libraryProblem);
      }

      var databasePath = Path.GetFullPath(libraryDatabasePath);
      var isNewDatabase = !File.Exists(databasePath) || new FileInfo(databasePath).Length == 0;
      var startupWalBytes = isNewDatabase ? 0 : PipelineSqlite.WalBytes(databasePath);
      if (startupWalBytes >= LargeWalStepThresholdBytes)
      {
        emitStartupStep?.Invoke("wal", $"Finishing database recovery ({FormatWalSize(startupWalBytes)})...");
      }

      walReader = OpenWalReader(databasePath);
      // Before anything is opened for writing: a library this build refuses stays as it was.
      var pendingMigrations = LibraryMigrations.Pending(databasePath);
      if (!isNewDatabase && pendingMigrations.Count > 0)
      {
        var appliedNumber = LibraryMigrations.AppliedNumber(databasePath);
        var targetNumber = pendingMigrations[^1].Number;
        if (appliedNumber > 0 && appliedNumber < targetNumber)
        {
          PreMigrationBackup.TryCreate(
              databasePath,
              appliedNumber.ToString("D4", CultureInfo.InvariantCulture),
              pendingMigrations[^1].Id);
        }
      }

      var databaseDirectory = Path.GetDirectoryName(databasePath);
      if (!string.IsNullOrWhiteSpace(databaseDirectory))
      {
        Directory.CreateDirectory(databaseDirectory);
      }

      var connectionString = new SqliteConnectionStringBuilder
      {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
      }.ToString();

      using var connection = new SqliteConnection(connectionString);
      connection.Open();
      using var command = connection.CreateCommand();

      if (isNewDatabase)
      {
        // Enable incremental auto-vacuum before any tables are created so pruned queue pages can be returned to disk.
        command.CommandText = "PRAGMA auto_vacuum = INCREMENTAL;";
        command.ExecuteNonQuery();
      }

      command.CommandText = "PRAGMA journal_mode = WAL;";
      var journalMode = Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
      walReader?.Dispose();
      walReader = null;
      if (!string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase))
      {
        throw new InvalidOperationException($"Expected SQLite WAL journal mode but got '{journalMode}'.");
      }

      command.CommandText = "PRAGMA synchronous = NORMAL;";
      command.ExecuteNonQuery();
      command.CommandText = "PRAGMA foreign_keys = ON;";
      command.ExecuteNonQuery();

      var initialWalBytes = PipelineSqlite.WalBytes(databasePath);
      // Empty any leftover WAL before pending migrations run so schema changes never scan through a multi-GB WAL.
      if (!isNewDatabase && pendingMigrations.Count > 0 && initialWalBytes > 0)
      {
        if (initialWalBytes >= LargeWalStepThresholdBytes)
        {
          emitStartupStep?.Invoke("wal", $"Finishing database recovery ({FormatWalSize(initialWalBytes)})...");
        }

        try
        {
          PipelineSqlite.TruncateWal(command);
        }
        catch (SqliteException)
        {
          // The final EmptyWal call below logs the authoritative startup checkpoint outcome.
        }
      }

      LibraryMigrations.Apply(connection, pendingMigrations);

      command.CommandText = "SELECT COUNT(*) FROM schema_migrations;";
      var migrationRows = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
      EmptyWal(command, databasePath, initialWalBytes, emitStartupStep);

      return new DatabaseBootstrapResult(databasePath, true, journalMode.ToLowerInvariant(), LibraryMigrations.LatestId, migrationRows, null);
    }
    catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException or SqliteException or InvalidOperationException)
    {
      return new DatabaseBootstrapResult(libraryDatabasePath, false, null, LibraryMigrations.LatestId, 0, ex.Message);
    }
    finally
    {
      walReader?.Dispose();
    }
  }

  /// <summary>
  /// A read-only connection that has read the database once, for a database file that exists and is not empty. The
  /// first open with no other connection open reads the whole write-ahead file; while this one is open, no other open
  /// reads it again. A file that is not a database throws here.
  /// </summary>
  private static SqliteConnection? OpenWalReader(string databasePath)
  {
    var database = new FileInfo(databasePath);
    if (!database.Exists || database.Length == 0)
    {
      return null;
    }

    var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadOnly,
      Pooling = false,
    }.ToString());
    try
    {
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT count(*) FROM sqlite_master;";
      command.ExecuteScalar();
      return connection;
    }
    catch
    {
      connection.Dispose();
      throw;
    }
  }

  private static void EmptyWal(SqliteCommand command, string databasePath, long initialWalBytes, Action<string, string>? emitStartupStep)
  {
    var currentWalBytes = PipelineSqlite.WalBytes(databasePath);
    var walBytesBefore = Math.Max(initialWalBytes, currentWalBytes);
    if (currentWalBytes >= LargeWalStepThresholdBytes)
    {
      emitStartupStep?.Invoke("wal", $"Finishing database recovery ({FormatWalSize(currentWalBytes)})...");
    }

    var clock = Stopwatch.StartNew();
    try
    {
      var answer = PipelineSqlite.TruncateWal(command);
      Console.WriteLine(JsonSerializer.Serialize(new { @event = "wal.checkpoint.start", walBytesBefore, busy = answer[0] != 0, answer, milliseconds = clock.ElapsedMilliseconds }));
    }
    catch (SqliteException exception)
    {
      Console.WriteLine(JsonSerializer.Serialize(new { @event = "wal.checkpoint.start", walBytesBefore, error = exception.Message, milliseconds = clock.ElapsedMilliseconds }));
    }
  }

  private static string FormatWalSize(long bytes)
  {
    const double MiB = 1024.0 * 1024.0;
    const double GiB = 1024.0 * MiB;
    return bytes >= GiB
        ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} GB", bytes / GiB)
        : string.Format(CultureInfo.InvariantCulture, "{0:0} MB", Math.Max(1, Math.Round(bytes / MiB)));
  }
}
