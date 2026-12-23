using System.Diagnostics;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Numbered migrations of a library database: what runs, what each transaction keeps, and what is refused. The later
/// migrations here stand for the ones a release adds after 0001.
/// </summary>
internal static class LibraryMigrationTests
{
  private const int ScaleItems = 120_000;
  private static readonly LibraryMigration Baseline = LibraryMigrations.All[0];

  public static void Run()
  {
    ANewLibraryGetsEveryMigration();
    TheBaselineIsAppliedAgainWhileItIsTheOnlyMigration();
    ALibraryRunsOnlyTheMigrationsItLacks();
    TheBaselineIsLeftAloneOnceAMigrationFollows();
    AFailedMigrationKeepsTheOnesBeforeIt();
    ANewerLibraryIsRefusedAndUnchanged();
    ALibraryFromBeforeTheBaselineIsRefusedAndUnchanged();
    TooLittleSpaceIsRefusedOnlyWhenAMigrationIsDue();
    MigratesASyntheticLibraryOfTheFullSize();
  }

  private static void ANewLibraryGetsEveryMigration()
  {
    using var folder = new Folder();
    using var connection = folder.Open();
    Migrate(connection, folder.Database, LibraryMigrations.All);
    Require(Ids(connection).SequenceEqual(new[] { "0001" }), "A new library records migration 0001.");
    Require(Count(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'minnex_items';") == 1, "A new library has the schema.");
  }

  private static void TheBaselineIsAppliedAgainWhileItIsTheOnlyMigration()
  {
    using var folder = new Folder();
    using var connection = folder.Open();
    Migrate(connection, folder.Database, LibraryMigrations.All);
    Execute(connection, "DROP TABLE job_warnings;");

    var pending = LibraryMigrations.Pending(folder.Database, LibraryMigrations.All, _ => 0);
    LibraryMigrations.Apply(connection, pending);

    Require(Count(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'job_warnings';") == 1, "A table added to the baseline reaches a library already made.");
    Require(Ids(connection).SequenceEqual(new[] { "0001" }), "Applying the baseline again adds no row.");
  }

  private static void ALibraryRunsOnlyTheMigrationsItLacks()
  {
    using var folder = new Folder();
    using var connection = folder.Open();
    Migrate(connection, folder.Database, new[] { Baseline, AddTable(2, "second") });
    var ran = new List<int>();
    var list = new[]
    {
      Baseline,
      new LibraryMigration(2, "Second", _ => ran.Add(2)),
      new LibraryMigration(3, "Third", command =>
      {
        ran.Add(3);
        AddTable(3, "third").Apply(command);
      }),
    };

    Migrate(connection, folder.Database, list);
    Require(ran.SequenceEqual(new[] { 3 }), $"Only the migration the library lacks should run; ran {string.Join(", ", ran)}.");
    Require(Ids(connection).SequenceEqual(new[] { "0001", "0002", "0003" }), "Each migration has its row.");
    Migrate(connection, folder.Database, list);
    Require(ran.Count == 1, "A library that is up to date runs nothing.");
  }

  private static void TheBaselineIsLeftAloneOnceAMigrationFollows()
  {
    using var folder = new Folder();
    using var connection = folder.Open();
    var list = new[] { Baseline, new LibraryMigration(2, "Drops a table", command => Run(command, "DROP TABLE job_warnings;")) };
    Migrate(connection, folder.Database, list);
    Migrate(connection, folder.Database, list);
    Require(Count(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'job_warnings';") == 0, "The baseline must not bring back what a later migration removed.");
  }

  private static void AFailedMigrationKeepsTheOnesBeforeIt()
  {
    using var folder = new Folder();
    using var connection = folder.Open();
    Migrate(connection, folder.Database, new[] { Baseline });
    var failing = new LibraryMigration(3, "Fails after a write", command =>
    {
      Run(command, "CREATE TABLE half_done (id INTEGER);");
      throw new InvalidOperationException("Failed on purpose.");
    });
    var list = new[] { Baseline, AddTable(2, "second"), failing };

    RequireRefused(() => Migrate(connection, folder.Database, list), "Failed on purpose.");
    Require(Ids(connection).SequenceEqual(new[] { "0001", "0002" }), "The migration before the failure stays.");
    Require(Count(connection, "SELECT COUNT(*) FROM sqlite_schema WHERE name = 'half_done';") == 0, "A failed migration leaves nothing.");

    Migrate(connection, folder.Database, new[] { Baseline, AddTable(2, "second"), AddTable(3, "third") });
    Require(Ids(connection).SequenceEqual(new[] { "0001", "0002", "0003" }), "The next start goes on from the failure.");
  }

  /// <summary>A library left with its last writes still in the write-ahead log, as after a crash.</summary>
  private static void ANewerLibraryIsRefusedAndUnchanged()
  {
    using var source = new Folder();
    using var folder = new Folder();
    using (var connection = source.Open())
    {
      Execute(connection, "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;");
      Migrate(connection, source.Database, new[] { Baseline, AddTable(2, "second") });
      File.Copy(source.Database, folder.Database);
      File.Copy(source.Database + "-wal", folder.Database + "-wal");
    }

    var before = File.ReadAllBytes(folder.Database);
    var logBefore = File.ReadAllBytes(folder.Database + "-wal");
    Require(logBefore.Length > 0, "The test library has writes in its log.");
    RequireRefused(() => LibraryMigrations.Pending(folder.Database), "newer version");

    Require(File.ReadAllBytes(folder.Database).SequenceEqual(before), "A refused library stays byte for byte as it was.");
    Require(File.ReadAllBytes(folder.Database + "-wal").SequenceEqual(logBefore), "The log of a refused library stays as it was.");
  }

  private static void ALibraryFromBeforeTheBaselineIsRefusedAndUnchanged()
  {
    using var folder = new Folder();
    using (var connection = folder.Open())
    {
      Execute(connection, """
          CREATE TABLE schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL, description TEXT NOT NULL);
          INSERT INTO schema_migrations VALUES ('library_schema_g2', '2026-10-01T00:00:00.000Z', 'Library identity records');
          CREATE TABLE minnex_items (id TEXT PRIMARY KEY);
          PRAGMA user_version = 6;
          """);
    }

    var before = File.ReadAllBytes(folder.Database);
    RequireRefused(() => LibraryMigrations.Pending(folder.Database), "new library");

    Require(File.ReadAllBytes(folder.Database).SequenceEqual(before), "A refused library stays byte for byte as it was.");
  }

  private static void TooLittleSpaceIsRefusedOnlyWhenAMigrationIsDue()
  {
    using var folder = new Folder();
    using var connection = folder.Open();
    var list = new[] { Baseline, AddTable(2, "second") };
    LibraryMigrations.Apply(connection, LibraryMigrations.Pending(folder.Database, list, _ => 0));
    Require(Ids(connection).SequenceEqual(new[] { "0001", "0002" }), "A new library has nothing at risk and needs no check.");

    using var older = new Folder();
    using var olderConnection = older.Open();
    Execute(olderConnection, "PRAGMA journal_mode = WAL;");
    Migrate(olderConnection, older.Database, new[] { Baseline });
    var needed = new FileInfo(older.Database).Length + new FileInfo(older.Database + "-wal").Length + LibraryMigrations.SpareBytes;

    RequireRefused(() => LibraryMigrations.Pending(older.Database, list, _ => needed - 1), "GB free");
    Require(Ids(olderConnection).SequenceEqual(new[] { "0001" }), "A library without room stays at its migration.");
    Require(LibraryMigrations.Pending(older.Database, list, _ => needed).Count == 1, "Exactly the room needed is enough.");
    Require(LibraryMigrations.Pending(older.Database, list, _ => null).Count == 1, "A disk that does not say how much is free is not refused.");
  }

  /// <summary>A migration of every row of a library of the size of the owner's export, then one that fails on the last row.</summary>
  private static void MigratesASyntheticLibraryOfTheFullSize()
  {
    using var folder = new Folder();
    using var connection = folder.Open();
    Execute(connection, "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON;");
    Migrate(connection, folder.Database, new[] { Baseline });
    Execute(connection, $"""
        PRAGMA foreign_keys = OFF;
        WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM numbers WHERE n < {ScaleItems})
        INSERT INTO minnex_items (id, canonical_file_copy_id, captured_at, display_name, created_at, updated_at)
        SELECT printf('minnex_item_%032d', n), printf('copy_%032d', n), printf('2026-%02d-%02dT12:00:00Z', n % 12 + 1, n % 28 + 1), printf('photo_%d.jpg', n), '2026-10-31T12:00:00Z', '2026-10-31T12:00:00Z' FROM numbers;
        PRAGMA foreign_keys = ON;
        PRAGMA wal_checkpoint(TRUNCATE);
        """);

    var rowsBefore = Rows(connection);
    var failing = new LibraryMigration(2, "Fails on the last row", command =>
    {
      Run(command, "ALTER TABLE minnex_items ADD COLUMN migrated_year TEXT;");
      Run(command, "UPDATE minnex_items SET migrated_year = substr(captured_at, 1, 4);");
      throw new InvalidOperationException("Failed on purpose.");
    });
    RequireRefused(() => Migrate(connection, folder.Database, new[] { Baseline, failing }), "Failed on purpose.");
    Require(Count(connection, "SELECT COUNT(*) FROM pragma_table_info('minnex_items') WHERE name = 'migrated_year';") == 0, "The failed migration of every row leaves no column.");
    Require(Rows(connection) == rowsBefore, "The failed migration leaves every row.");

    var clock = Stopwatch.StartNew();
    Migrate(connection, folder.Database, new[]
    {
      Baseline,
      new LibraryMigration(2, "Reads the year", command =>
      {
        Run(command, "ALTER TABLE minnex_items ADD COLUMN migrated_year TEXT;");
        Run(command, "UPDATE minnex_items SET migrated_year = substr(captured_at, 1, 4);");
        Run(command, "CREATE INDEX idx_minnex_items_migrated_year ON minnex_items(migrated_year);");
      }),
    });
    clock.Stop();
    Console.WriteLine($"[migrations] {ScaleItems} items, {new FileInfo(folder.Database).Length / (1024 * 1024)} MB: a migration of every row took {clock.ElapsedMilliseconds} ms.");

    Require(Count(connection, "SELECT COUNT(*) FROM minnex_items WHERE migrated_year = '2026';") == ScaleItems, "The migration reaches every row.");
    Require(Rows(connection) == rowsBefore, "The migration keeps every row.");
    Require(Ids(connection).SequenceEqual(new[] { "0001", "0002" }), "The migration is recorded.");
    Require(clock.Elapsed < TimeSpan.FromSeconds(60), $"A migration of every row should not hold the start for long; it took {clock.Elapsed}.");
  }

  private static void Migrate(SqliteConnection connection, string databasePath, IReadOnlyList<LibraryMigration> migrations)
    => LibraryMigrations.Apply(connection, LibraryMigrations.Pending(databasePath, migrations, _ => long.MaxValue));

  private static LibraryMigration AddTable(int number, string table)
    => new(number, $"Adds {table}", command => Run(command, $"CREATE TABLE {table} (id INTEGER PRIMARY KEY);"));

  private static void Run(SqliteCommand command, string sql)
  {
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  private static void Execute(SqliteConnection connection, string sql)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.ExecuteNonQuery();
  }

  private static long Count(SqliteConnection connection, string sql)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return (long)command.ExecuteScalar()!;
  }

  private static long Rows(SqliteConnection connection) => Count(connection, "SELECT COUNT(*) FROM minnex_items;");

  private static string[] Ids(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT migration_id FROM schema_migrations ORDER BY migration_id;";
    using var reader = command.ExecuteReader();
    var ids = new List<string>();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids.ToArray();
  }

  private static void RequireRefused(Action action, string expected)
  {
    try
    {
      action();
    }
    catch (InvalidOperationException ex)
    {
      Require(ex.Message.Contains(expected, StringComparison.Ordinal), $"Expected a refusal with '{expected}'; got: {ex.Message}");
      return;
    }

    throw new InvalidOperationException($"Expected a refusal with '{expected}'.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class Folder : IDisposable
  {
    private readonly string _root = Path.Combine(Path.GetTempPath(), "minnex.photos", "library-migrations", Guid.NewGuid().ToString("N"));

    public Folder()
    {
      Directory.CreateDirectory(_root);
      Database = Path.Combine(_root, "library.sqlite");
    }

    public string Database { get; }

    /// <summary>Not pooled, so closing the connection closes the file.</summary>
    public SqliteConnection Open()
    {
      var connection = new SqliteConnection(new SqliteConnectionStringBuilder
      {
        DataSource = Database,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Pooling = false,
      }.ToString());
      connection.Open();
      return connection;
    }

    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(_root);
  }
}
