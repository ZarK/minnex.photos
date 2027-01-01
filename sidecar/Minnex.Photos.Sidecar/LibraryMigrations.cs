using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>One numbered change of the library schema. Its row in <c>schema_migrations</c> is written in its transaction.</summary>
public sealed record LibraryMigration(int Number, string Description, Action<SqliteCommand> Apply)
{
  /// <summary>The value of <c>migration_id</c>: the number with four digits.</summary>
  public string Id => Number.ToString("D4", CultureInfo.InvariantCulture);
}

/// <summary>
/// Brings a library database to the schema of this build. <c>schema_migrations</c> holds one row per migration
/// applied, and each runs in one transaction, so a failure leaves the library at the migration before it, to go on
/// from at the next start. A library this build cannot bring up to date is refused and left as it was: one of a newer
/// build, one from before migration 0001, and one with too little disk space for the migrations it needs.
/// </summary>
/// <remarks>
/// A release's schema is never edited again: a change to it is a new entry at the end of <see cref="All"/>, with its
/// own number. Migration 0001 is <see cref="LibrarySchema"/> as it stands at the v1 release. While it is the only
/// migration it is applied at every start, so tables and indexes added to the schema reach a test library. Any other
/// change to the schema until then needs a library imported fresh.
/// </remarks>
public static class LibraryMigrations
{
  /// <summary>Room left on the disk after the largest change a migration can make: a copy of the whole library.</summary>
  internal const long SpareBytes = 256L * 1024 * 1024;

  /// <summary>The migrations in the order they run, numbered from 1 without gaps.</summary>
  public static IReadOnlyList<LibraryMigration> All { get; } = new[]
  {
    new LibraryMigration(1, "The library schema", LibrarySchema.Apply),
  };

  /// <summary>The id of the last migration: the schema of this build.</summary>
  public static string LatestId => All[^1].Id;

  /// <summary>The integer number of the last migration (matches SQLite <c>PRAGMA user_version</c>).</summary>
  public static int LatestNumber => All[^1].Number;

  /// <summary>
  /// Returns the highest applied migration number for an existing non-empty database, or 0 if the file is missing/empty
  /// or has no <c>schema_migrations</c> table yet. Read-only, never modifies the file.
  /// </summary>
  internal static int AppliedNumber(string databasePath)
  {
    if (string.IsNullOrWhiteSpace(databasePath) || FileBytes(databasePath) == 0)
    {
      return 0;
    }

    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadOnly,
      Pooling = false,
    }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    return LastApplied(command);
  }

  /// <summary>
  /// The migrations the library at <paramref name="databasePath"/> needs, in order. It is read on a connection of its
  /// own that cannot write, which also keeps SQLite from folding a write-ahead log into the file when it closes: a
  /// library that is refused throws <see cref="InvalidOperationException"/> and is unchanged.
  /// </summary>
  public static IReadOnlyList<LibraryMigration> Pending(string databasePath)
    => Pending(databasePath, All, FreeBytes);

  internal static IReadOnlyList<LibraryMigration> Pending(
      string databasePath,
      IReadOnlyList<LibraryMigration> migrations,
      Func<string, long?> freeBytes)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    if (FileBytes(databasePath) == 0)
    {
      return migrations;
    }

    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadOnly,
      Pooling = false,
    }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    var applied = LastApplied(command);
    if (applied == 0 && HasTables(command))
    {
      throw new InvalidOperationException(
          "This library was made by a build from before the v1 schema and cannot be opened. Import the photos into a new library. This library has not been changed.");
    }

    var latest = migrations[^1];
    if (applied > latest.Number)
    {
      throw new InvalidOperationException(
          $"This library was last used by a newer version of Minnex Photos (schema {applied:D4}; this version knows {latest.Id}). Update the app to open it. This library has not been changed.");
    }

    if (applied > 0 && applied < latest.Number)
    {
      RequireRoom(databasePath, freeBytes);
    }

    return migrations.Count == 1 ? migrations : migrations.Where(migration => migration.Number > applied).ToArray();
  }

  /// <summary>Runs the migrations in order, each in a transaction of its own.</summary>
  public static void Apply(SqliteConnection connection, IReadOnlyList<LibraryMigration> pending)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(pending);
    foreach (var migration in pending)
    {
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      ApplyOne(command, migration);
      transaction.Commit();
    }
  }

  /// <summary>Runs one migration on the caller's command and transaction and records it.</summary>
  public static void ApplyOne(SqliteCommand command, LibraryMigration migration)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(migration);
    migration.Apply(command);
    command.Parameters.Clear();
    command.CommandText = "INSERT OR IGNORE INTO schema_migrations (migration_id, description) VALUES ($id, $description);";
    command.Parameters.AddWithValue("$id", migration.Id);
    command.Parameters.AddWithValue("$description", migration.Description);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    if (ReadUserVersion(command) < migration.Number)
    {
      command.CommandText = $"PRAGMA user_version = {migration.Number};";
      command.ExecuteNonQuery();
    }
  }

  /// <summary>Reads SQLite <c>PRAGMA user_version</c> on the given open command.</summary>
  internal static int ReadUserVersion(SqliteCommand command)
  {
    command.CommandText = "PRAGMA user_version;";
    return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  /// <summary>The number of the last migration applied; 0 for a database without one.</summary>
  private static int LastApplied(SqliteCommand command)
  {
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'schema_migrations');";
    if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
    {
      return 0;
    }

    command.CommandText = "SELECT migration_id FROM schema_migrations;";
    using var reader = command.ExecuteReader();
    var last = 0;
    while (reader.Read())
    {
      if (int.TryParse(reader.GetString(0), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
      {
        last = Math.Max(last, number);
      }
    }

    return last;
  }

  private static bool HasTables(SqliteCommand command)
  {
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite_%');";
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
  }

  private static void RequireRoom(string databasePath, Func<string, long?> freeBytes)
  {
    var needed = FileBytes(databasePath) + FileBytes(databasePath + "-wal") + SpareBytes;
    if (freeBytes(Path.GetDirectoryName(Path.GetFullPath(databasePath))!) is { } free && free < needed)
    {
      throw new InvalidOperationException(
          string.Create(CultureInfo.InvariantCulture, $"Updating this library needs {Gigabytes(needed)} GB free on its disk, and {Gigabytes(free)} GB is free. Free up some space and start again. This library has not been changed."));
    }
  }

  private static long FileBytes(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

  private static string Gigabytes(long bytes) => (bytes / (1024.0 * 1024 * 1024)).ToString("0.0", CultureInfo.InvariantCulture);

  /// <summary>The space free for the folder; null on a disk that does not say, where SQLite reports a full disk itself.</summary>
  private static long? FreeBytes(string folder)
  {
    try
    {
      return new DriveInfo(folder).AvailableFreeSpace;
    }
    catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }
}
