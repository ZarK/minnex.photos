using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Parameterized forward-migration checks over every frozen fixture in <c>tests/fixtures/migrations/*.sql</c>,
/// plus zero-surgery pre-migration backup and retention tests (#323).
/// </summary>
internal static class MigrationFixturesTests
{
  private static readonly JsonSerializerOptions CamelJson = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
  };

  public static void Run(string repoRoot)
  {
    AllFrozenMigrationFixturesUpgradeCleanlyAndIdempotently(repoRoot);
    PreMigrationBackupCreatesManifestCopiesJsonsAndPrunesToThree();
    Console.WriteLine("Migration fixtures and pre-migration backup tests passed.");
  }

  private static void AllFrozenMigrationFixturesUpgradeCleanlyAndIdempotently(string repoRoot)
  {
    var fixturesDir = Path.Combine(repoRoot, "tests", "fixtures", "migrations");
    Require(Directory.Exists(fixturesDir), $"Missing fixtures directory: {fixturesDir}");

    var sqlFiles = Directory.GetFiles(fixturesDir, "*.sql").OrderBy(p => p, StringComparer.Ordinal).ToArray();
    Require(sqlFiles.Length > 0, "Expected at least one frozen migration SQL fixture.");

    foreach (var sqlFile in sqlFiles)
    {
      var version = Path.GetFileNameWithoutExtension(sqlFile);
      using var temp = new TempDir();
      var dbPath = Path.Combine(temp.Path, "minnex.photos.sqlite");

      // Create the frozen baseline schema and load the plain-SQL fixture.
      using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
      {
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA auto_vacuum = INCREMENTAL; PRAGMA foreign_keys = ON;";
        pragma.ExecuteNonQuery();

        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        LibrarySchema.Apply(cmd);
        cmd.CommandText = File.ReadAllText(sqlFile);
        cmd.ExecuteNonQuery();
        tx.Commit();
      }

      // Copy and validate companion JSON & thumbnail layout fixtures when present.
      var companionDir = Path.Combine(fixturesDir, version);
      if (Directory.Exists(companionDir))
      {
        ValidateCompanionFixtures(companionDir, temp.Path);
      }

      // Forward-migrate to HEAD via DatabaseBootstrap.
      var first = DatabaseBootstrap.Run(dbPath, null);
      Require(first.Ready, $"Fixture {version}: first DatabaseBootstrap failed: {first.ErrorMessage}");
      VerifyIntegrityAndForeignKeys(dbPath, version);
      VerifyCoreUserDataSurvived(dbPath, version);

      // Run startup cleanup and verify historical completed items are pruned while diagnostics survive.
      var prune = JobSubtaskItemPruning.PruneHistoricalAndVacuum(dbPath);
      Require(prune.DeletedRows >= 1, $"Fixture {version}: expected historical completed items pruned.");
      using (var conn = OpenReadOnly(dbPath))
      {
        Require(Count(conn, "SELECT COUNT(*) FROM job_subtask_items WHERE state = 'failed';") >= 1, $"Fixture {version}: failed diagnostics must survive pruning.");
        Require(Count(conn, "SELECT completed_items FROM jobs WHERE id = 'job_v09_completed';") == 2, $"Fixture {version}: job summary count must survive pruning.");
      }

      // Second open must be strictly idempotent.
      var second = DatabaseBootstrap.Run(dbPath, null);
      Require(second.Ready, $"Fixture {version}: second DatabaseBootstrap failed: {second.ErrorMessage}");
      Require(second.MigrationRows == first.MigrationRows, $"Fixture {version}: migration row count changed on reopen ({first.MigrationRows} -> {second.MigrationRows}).");
      VerifyIntegrityAndForeignKeys(dbPath, version);
      VerifyCoreUserDataSurvived(dbPath, version);
    }
  }

  private static void ValidateCompanionFixtures(string companionDir, string tempLibraryDir)
  {
    var setupPath = Path.Combine(companionDir, "setup-state.json");
    if (File.Exists(setupPath))
    {
      var json = File.ReadAllText(setupPath);
      File.Copy(setupPath, Path.Combine(tempLibraryDir, "setup-state.json"));
      var state = JsonSerializer.Deserialize<SetupPersistedState>(json, CamelJson);
      Require(state is not null && state.Completed, "setup-state.json fixture should deserialize cleanly.");
    }

    var netPath = Path.Combine(companionDir, "network-devices.json");
    if (File.Exists(netPath))
    {
      var json = File.ReadAllText(netPath);
      File.Copy(netPath, Path.Combine(tempLibraryDir, "network-devices.json"));
      var state = JsonSerializer.Deserialize<NetworkDevicesState>(json, CamelJson);
      Require(state is not null && state.Version >= 1, "network-devices.json fixture should deserialize cleanly.");
    }

    var settingsPath = Path.Combine(companionDir, "settings.json");
    if (File.Exists(settingsPath))
    {
      File.Copy(settingsPath, Path.Combine(tempLibraryDir, "settings.json"));
      using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
      Require(doc.RootElement.TryGetProperty("version", out _), "settings.json fixture must include version.");
    }

    var thumbManifestPath = Path.Combine(companionDir, "thumbnails", "manifest.json");
    if (File.Exists(thumbManifestPath))
    {
      using var doc = JsonDocument.Parse(File.ReadAllText(thumbManifestPath));
      Require(doc.RootElement.TryGetProperty("schemaVersion", out _), "thumbnails/manifest.json must include schemaVersion.");
      Require(doc.RootElement.TryGetProperty("tiers", out var tiers) && tiers.GetArrayLength() > 0, "thumbnails/manifest.json must declare tiers.");
    }
  }

  private static void VerifyIntegrityAndForeignKeys(string dbPath, string version)
  {
    using var conn = OpenReadOnly(dbPath);
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "PRAGMA integrity_check;";
    var integrity = Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    Require(string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase), $"Fixture {version}: integrity_check failed: {integrity}");

    cmd.CommandText = "PRAGMA foreign_key_check;";
    using var reader = cmd.ExecuteReader();
    Require(!reader.Read(), $"Fixture {version}: foreign_key_check reported violations.");
  }

  private static void VerifyCoreUserDataSurvived(string dbPath, string version)
  {
    using var conn = OpenReadOnly(dbPath);
    Require(Count(conn, "SELECT COUNT(*) FROM source_folders;") >= 1, $"Fixture {version}: source_folders lost.");
    Require(Count(conn, "SELECT COUNT(*) FROM folder_watches;") >= 1, $"Fixture {version}: folder_watches lost.");
    Require(Count(conn, "SELECT COUNT(*) FROM minnex_items;") >= 2, $"Fixture {version}: minnex_items lost.");
    Require(Count(conn, "SELECT COUNT(*) FROM albums;") >= 1, $"Fixture {version}: albums lost.");
    Require(Count(conn, "SELECT COUNT(*) FROM album_items;") >= 1, $"Fixture {version}: album_items lost.");
    Require(Count(conn, "SELECT COUNT(*) FROM persons;") >= 3, $"Fixture {version}: persons/pets lost.");
    Require(Count(conn, "SELECT COUNT(*) FROM person_links;") >= 1, $"Fixture {version}: person_links lost.");
    Require(Count(conn, "SELECT COUNT(*) FROM photo_derivatives;") >= 1, $"Fixture {version}: photo_derivatives lost.");
    Require(Count(conn, "SELECT COUNT(*) FROM thumbnail_artifacts;") >= 1, $"Fixture {version}: thumbnail_artifacts lost.");
    Require(Count(conn, "SELECT COUNT(*) FROM intent_change_sets;") >= 1, $"Fixture {version}: intent_change_sets lost.");
    Require(Count(conn, "SELECT COUNT(*) FROM intent_changes;") >= 1, $"Fixture {version}: intent_changes lost.");
    Require(Count(conn, "SELECT COUNT(*) FROM library_settings;") >= 1, $"Fixture {version}: library_settings lost.");
    Require(Count(conn, "SELECT COUNT(*) FROM host_settings;") >= 1, $"Fixture {version}: host_settings lost.");
  }

  private static void PreMigrationBackupCreatesManifestCopiesJsonsAndPrunesToThree()
  {
    using var temp = new TempDir();
    var dbPath = Path.Combine(temp.Path, "minnex.photos.sqlite");
    Require(DatabaseBootstrap.Run(dbPath, null).Ready, "Bootstrap failed.");

    File.WriteAllText(Path.Combine(temp.Path, "setup-state.json"), "{\"completed\":true}");
    File.WriteAllText(Path.Combine(temp.Path, "settings.json"), "{\"version\":1}");
    File.WriteAllText(Path.Combine(temp.Path, "network-devices.json"), "{\"version\":1}");

    // Take 4 snapshots and verify retention keeps only the newest 3.
    for (var i = 1; i <= 4; i++)
    {
      var result = PreMigrationBackup.TryCreate(dbPath, $"000{i}", $"000{i + 1}");
      Require(result.Created && result.SnapshotDirectory is not null, $"Snapshot {i} failed: {result.Note}");
      Require(result.BackedUpFiles.Contains("setup-state.json"), "Expected setup-state.json backed up.");
      Require(result.BackedUpFiles.Contains("settings.json"), "Expected settings.json backed up.");
      Require(result.BackedUpFiles.Contains("network-devices.json"), "Expected network-devices.json backed up.");
      Require(File.Exists(Path.Combine(result.SnapshotDirectory!, "backup-manifest.json")), "Expected backup-manifest.json.");
      Thread.Sleep(5);
    }

    var backupsRoot = Path.Combine(temp.Path, PreMigrationBackup.BackupsFolderName);
    var remaining = Directory.GetDirectories(backupsRoot);
    Require(remaining.Length == PreMigrationBackup.MaxRetainedSnapshots, $"Expected {PreMigrationBackup.MaxRetainedSnapshots} retained snapshots, got {remaining.Length}.");

    // Verify graceful skip when non-CoW fallback copy exceeds limit.
    var skipResult = PreMigrationBackup.TryCreate(dbPath, "0005", "0006", maxFallbackCopyBytes: 1);
    Require(skipResult.Created, "Backup with tight fallback copy limit should still succeed (with manifest + JSONs).");
    Require(skipResult.BackedUpFiles.Contains("setup-state.json"), "JSON configs should still be backed up even when raw DB copy is skipped.");
  }

  private static SqliteConnection OpenReadOnly(string path)
  {
    var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    conn.Open();
    return conn;
  }

  private static long Count(SqliteConnection conn, string sql)
  {
    using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class TempDir : IDisposable
  {
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "minnex-mig-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public void Dispose()
    {
      SqliteConnection.ClearAllPools();
      try { Directory.Delete(Path, recursive: true); } catch { }
    }
  }
}
