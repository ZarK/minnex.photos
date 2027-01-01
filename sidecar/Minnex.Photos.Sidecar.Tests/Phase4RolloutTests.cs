using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Minnex.Photos.Sidecar;
using Tjalve.Minnex.Storage;

internal static class Phase4RolloutTests
{
  public static async Task RunAsync()
  {
    StorageContractValidatesCommittedFile();
    GuardedMigrationCommitsAndSetsUserVersion();
    GuardedMigrationRollbackRestoresDataAndRecordsRolledBackVersion();
    BootTimeRecoveryRestoresInterruptedMigration();
    MigrationBackupsDeleteSkipsProtectedSnapshots();
    HealthEndpointExposesWireProtocolVersionAsync().GetAwaiter().GetResult();
    AboutCatalogMigratesV1ToV2AndPreservesExtendedFields();
    MetadataToolLocatorUnpacksVerifiedWindowsExiftoolArchiveAndRejectsTampering();
    await Task.CompletedTask;
  }

  private static void StorageContractValidatesCommittedFile()
  {
    var contract = PhotosStorageContract.Load();
    Assert(contract.Format == StorageContract.FormatName, "Storage contract format must be minnex.storage-contract/1.");
    Assert(contract.App == LibraryLocation.AppId, "Storage contract app must be photos.");
    Assert(contract.SqliteDatabases.Count == 1
        && contract.SqliteDatabases[0].Path == LibraryLocation.DatabaseFileName
        && contract.SqliteDatabases[0].UserVersion == LibraryMigrations.LatestNumber,
        "Storage contract must declare minnex.photos.sqlite at the latest userVersion.");
    Assert(contract.ExcludeGlobs.Contains(".backups/**", StringComparer.Ordinal), "Storage contract must exclude .backups/**.");
    Assert(contract.ExcludeGlobs.Contains("thumbnails/**", StringComparer.Ordinal), "Storage contract must exclude thumbnails/**.");
    Assert(contract.ExcludeGlobs.Contains("cache/**", StringComparer.Ordinal), "Storage contract must exclude cache/**.");
    Assert(contract.ExcludeGlobs.Contains("*-wal", StringComparer.Ordinal), "Storage contract must exclude *-wal.");
  }

  private static void GuardedMigrationCommitsAndSetsUserVersion()
  {
    var root = CreateTempDir("minnex-p4-mig-ok-");
    try
    {
      var dataDir = Path.Combine(root, "data");
      var stateDir = Path.Combine(root, "state");
      var logsDir = Path.Combine(root, "logs");
      Directory.CreateDirectory(dataDir);
      Directory.CreateDirectory(stateDir);
      Directory.CreateDirectory(logsDir);
      var dbPath = Path.Combine(dataDir, LibraryLocation.DatabaseFileName);
      var paths = new MigrationPaths(dataDir, stateDir, logsDir);

      var boot1 = DatabaseBootstrap.Run(dbPath, null, migrationPaths: paths, currentAppVersion: "0.9.8");
      Assert(boot1.Ready, $"Initial bootstrap failed: {boot1.ErrorMessage}");
      Assert(ReadUserVersion(dbPath) == 1, $"Expected PRAGMA user_version == 1 after initial bootstrap, got {ReadUserVersion(dbPath)}.");

      // Upgrade 0001 -> 0002 via guarded MigrationSnapshot path.
      var v2Migrations = new[]
      {
        LibraryMigrations.All[0],
        new LibraryMigration(2, "Add phase4_test_marker table", cmd =>
        {
          cmd.CommandText = "CREATE TABLE IF NOT EXISTS phase4_test_marker (id INTEGER PRIMARY KEY, label TEXT NOT NULL); INSERT INTO phase4_test_marker (label) VALUES ('upgraded');";
          cmd.ExecuteNonQuery();
        }),
      };

      var steps = new List<(string Phase, string Label)>();
      var boot2 = DatabaseBootstrap.Run(
          dbPath,
          null,
          emitStartupStep: (p, l) => steps.Add((p, l)),
          migrationPaths: paths,
          currentAppVersion: "0.9.9",
          migrationsOverride: v2Migrations);

      Assert(boot2.Ready, $"Guarded migration 1->2 failed: {boot2.ErrorMessage}");
      Assert(ReadUserVersion(dbPath) == 2, $"Expected PRAGMA user_version == 2 after upgrade, got {ReadUserVersion(dbPath)}.");
      Assert(steps.Any(s => s.Phase == "migration-backup"), "Guarded migration must emit migration-backup startup step.");

      var journal = MigrationJournal.Read(MigrationSnapshot.JournalPath(stateDir));
      Assert(journal is not null && journal.Phase == MigrationPhase.Committed, "Migration journal must record phase=committed.");
      var backups = MigrationSnapshot.ListBackups(dataDir, stateDir);
      Assert(backups.Count >= 1 && backups.All(b => b.ManifestValid), "At least one valid pre-migration snapshot must exist in .backups/.");
    }
    finally
    {
      CleanupTempDir(root);
    }
  }

  private static void GuardedMigrationRollbackRestoresDataAndRecordsRolledBackVersion()
  {
    var root = CreateTempDir("minnex-p4-mig-rb-");
    try
    {
      var dataDir = Path.Combine(root, "data");
      var stateDir = Path.Combine(root, "state");
      var logsDir = Path.Combine(root, "logs");
      Directory.CreateDirectory(dataDir);
      Directory.CreateDirectory(stateDir);
      Directory.CreateDirectory(logsDir);
      var dbPath = Path.Combine(dataDir, LibraryLocation.DatabaseFileName);
      var paths = new MigrationPaths(dataDir, stateDir, logsDir);

      var boot1 = DatabaseBootstrap.Run(dbPath, null, migrationPaths: paths, currentAppVersion: "0.9.8");
      Assert(boot1.Ready, $"Initial bootstrap failed: {boot1.ErrorMessage}");

      // Seed a user setting row to verify exact rollback preservation.
      using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
      {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO host_settings (host_id, key, value, updated_at) VALUES ('local', 'phase4.sentinel', '\"keep-me\"', '2027-01-01T00:00:00Z');";
        cmd.ExecuteNonQuery();
      }

      var failingMigrations = new[]
      {
        LibraryMigrations.All[0],
        new LibraryMigration(2, "Mutate then fail", cmd =>
        {
          cmd.CommandText = "DELETE FROM host_settings WHERE key = 'phase4.sentinel';";
          cmd.ExecuteNonQuery();
          throw new InvalidOperationException("Simulated migration failure after mutation.");
        }),
      };

      var boot2 = DatabaseBootstrap.Run(
          dbPath,
          null,
          migrationPaths: paths,
          currentAppVersion: "0.9.9-bad",
          migrationsOverride: failingMigrations);

      Assert(!boot2.Ready, "Failing guarded migration must not report Ready.");
      Assert(boot2.MigrationRecovery is not null && boot2.MigrationRecovery.Outcome == "rolled_back",
          $"Expected rolled_back recovery summary, got '{boot2.MigrationRecovery?.Outcome}'.");
      Assert(ReadUserVersion(dbPath) == 1, "Rolled back database must remain at PRAGMA user_version == 1.");

      // Verify sentinel row survived rollback intact!
      using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
      {
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM host_settings WHERE key = 'phase4.sentinel';";
        var val = Convert.ToString(cmd.ExecuteScalar());
        Assert(val == "\"keep-me\"", $"Expected sentinel row restored intact, got '{val}'.");
      }

      // Verify updates.json recorded rolledBackVersions["0.9.9-bad"].
      var updatesFile = Path.Combine(stateDir, AboutCatalog.UpdateSettingsFileName);
      Assert(File.Exists(updatesFile), "updates.json must be written when a migration rolls back.");
      using var doc = JsonDocument.Parse(File.ReadAllText(updatesFile));
      Assert(doc.RootElement.GetProperty("schema").GetString() == AboutCatalog.UpdateSettingsSchema,
          "updates.json must use minnex.updates/2.");
      Assert(doc.RootElement.GetProperty("rolledBackVersions").TryGetProperty("0.9.9-bad", out _),
          "rolledBackVersions must record 0.9.9-bad so auto-updater does not re-apply it.");
    }
    finally
    {
      CleanupTempDir(root);
    }
  }

  private static void BootTimeRecoveryRestoresInterruptedMigration()
  {
    var root = CreateTempDir("minnex-p4-boot-rec-");
    try
    {
      var dataDir = Path.Combine(root, "data");
      var stateDir = Path.Combine(root, "state");
      var logsDir = Path.Combine(root, "logs");
      Directory.CreateDirectory(dataDir);
      Directory.CreateDirectory(stateDir);
      Directory.CreateDirectory(logsDir);
      var dbPath = Path.Combine(dataDir, LibraryLocation.DatabaseFileName);
      var paths = new MigrationPaths(dataDir, stateDir, logsDir);

      Assert(DatabaseBootstrap.Run(dbPath, null, migrationPaths: paths, currentAppVersion: "0.9.8").Ready, "Initial bootstrap failed.");
      SqliteConnection.ClearAllPools();

      // Create an immutable snapshot and simulate an abrupt crash during Migrating with a corrupted live DB.
      var contract = PhotosStorageContract.Load();
      var snap = MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
      {
        App = LibraryLocation.AppId,
        DataDir = dataDir,
        Contract = contract,
        FromVersion = "0.9.8",
        ToVersion = "0.9.9-crash",
        CheckpointDatabase = DatabaseBootstrap.CheckpointSqliteWalTruncateAsync,
      }).GetAwaiter().GetResult();

      MigrationJournal.Write(MigrationSnapshot.JournalPath(stateDir), new MigrationJournal
      {
        Format = MigrationJournal.FormatName,
        App = LibraryLocation.AppId,
        Phase = MigrationPhase.Migrating,
        FromVersion = "0.9.8",
        ToVersion = "0.9.9-crash",
        FromSchemaVersions = new Dictionary<string, int> { [LibraryLocation.DatabaseFileName] = 1 },
        ToSchemaVersions = new Dictionary<string, int> { [LibraryLocation.DatabaseFileName] = 2 },
        SnapshotDir = snap.SnapshotName,
        StartedAt = DateTimeOffset.UtcNow.ToString("O"),
        UpdatedAt = DateTimeOffset.UtcNow.ToString("O"),
        BootFailureCount = 0,
        SnapshotMode = snap.Mode,
      });

      File.WriteAllText(dbPath, "corrupted-mid-migration-bytes");

      // Next boot recovers the DB before opening SQLite and opens cleanly!
      var recovered = DatabaseBootstrap.Run(dbPath, null, migrationPaths: paths, currentAppVersion: "0.9.8");
      Assert(recovered.Ready, $"Boot after interrupted migration should recover and open cleanly: {recovered.ErrorMessage}");
      Assert(recovered.MigrationRecovery is not null && recovered.MigrationRecovery.Outcome == "rolled_back",
          $"Expected rolled_back recovery summary on boot, got '{recovered.MigrationRecovery?.Outcome}'.");
      Assert(ReadUserVersion(dbPath) == 1, "Recovered database must be valid SQLite at user_version 1.");
    }
    finally
    {
      CleanupTempDir(root);
    }
  }

  private static void MigrationBackupsDeleteSkipsProtectedSnapshots()
  {
    var root = CreateTempDir("minnex-p4-del-bak-");
    try
    {
      var dataDir = Path.Combine(root, "data");
      var stateDir = Path.Combine(root, "state");
      var logsDir = Path.Combine(root, "logs");
      Directory.CreateDirectory(dataDir);
      Directory.CreateDirectory(stateDir);
      Directory.CreateDirectory(logsDir);
      var dbPath = Path.Combine(dataDir, LibraryLocation.DatabaseFileName);
      var paths = new MigrationPaths(dataDir, stateDir, logsDir);

      Assert(DatabaseBootstrap.Run(dbPath, null, migrationPaths: paths, currentAppVersion: "0.9.8").Ready, "Initial bootstrap failed.");
      SqliteConnection.ClearAllPools();

      var contract = PhotosStorageContract.Load();
      var snapCommitted = MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
      {
        App = LibraryLocation.AppId,
        DataDir = dataDir,
        Contract = contract,
        FromVersion = "0.9.7",
        ToVersion = "0.9.8",
        SnapshotName = "0.9.7-to-0.9.8-20270101T000000Z",
        CheckpointDatabase = DatabaseBootstrap.CheckpointSqliteWalTruncateAsync,
      }).GetAwaiter().GetResult();

      var snapProtected = MigrationSnapshot.CreateAsync(new CreateMigrationSnapshotOptions
      {
        App = LibraryLocation.AppId,
        DataDir = dataDir,
        Contract = contract,
        FromVersion = "0.9.8",
        ToVersion = "0.9.9",
        SnapshotName = "0.9.8-to-0.9.9-20270102T000000Z",
        CheckpointDatabase = DatabaseBootstrap.CheckpointSqliteWalTruncateAsync,
      }).GetAwaiter().GetResult();

      MigrationJournal.Write(MigrationSnapshot.JournalPath(stateDir), new MigrationJournal
      {
        Format = MigrationJournal.FormatName,
        App = LibraryLocation.AppId,
        Phase = MigrationPhase.Migrating,
        FromVersion = "0.9.8",
        ToVersion = "0.9.9",
        FromSchemaVersions = new Dictionary<string, int> { [LibraryLocation.DatabaseFileName] = 1 },
        ToSchemaVersions = new Dictionary<string, int> { [LibraryLocation.DatabaseFileName] = 2 },
        SnapshotDir = snapProtected.SnapshotName,
        StartedAt = DateTimeOffset.UtcNow.ToString("O"),
        UpdatedAt = DateTimeOffset.UtcNow.ToString("O"),
        BootFailureCount = 0,
        SnapshotMode = snapProtected.Mode,
      });

      var res = MigrationSnapshot.DeleteCommittedBackups(new DeleteCommittedBackupsOptions
      {
        DataDir = dataDir,
        StateDir = stateDir,
      });
      Assert(res.Deleted.Contains(snapCommitted.SnapshotName), "Unprotected committed backup must be deleted.");
      Assert(res.SkippedProtected.Contains(snapProtected.SnapshotName), "Active uncommitted snapshot must be protected from deletion.");
    }
    finally
    {
      CleanupTempDir(root);
    }
  }

  private static async Task HealthEndpointExposesWireProtocolVersionAsync()
  {
    var builder = WebApplication.CreateBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var app = builder.Build();
    var launch = EngineLaunch.Unpublished();
    app.MapEngineSurfaces(launch, new PhotoCapabilities(launch.RouteClient()), null);
    await app.StartAsync();
    try
    {
      using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
      using var resp = await http.GetAsync("/health");
      Assert(resp.StatusCode == HttpStatusCode.OK, "/health must return 200 OK.");
      using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
      Assert(doc.RootElement.GetProperty("status").GetString() == "ok", "/health status must be ok.");
      Assert(doc.RootElement.GetProperty("app").GetString() == "photos", "/health app must be photos.");
      Assert(doc.RootElement.GetProperty("wireProtocolVersion").GetInt32() == 2, "/health must report wireProtocolVersion == 2.");
      Assert(doc.RootElement.GetProperty("minClientVersion").GetString() == "0.9.7", "/health must report minClientVersion == 0.9.7.");
    }
    finally
    {
      await app.StopAsync();
      await app.DisposeAsync();
    }
  }

  private static void AboutCatalogMigratesV1ToV2AndPreservesExtendedFields()
  {
    var stateDir = CreateTempDir("minnex-p4-about-v2-");
    try
    {
      var updatesFile = Path.Combine(stateDir, AboutCatalog.UpdateSettingsFileName);
      // Seed a legacy v1 updates.json and verify seamless migration to v2.
      File.WriteAllText(updatesFile, """{"schema":"minnex.updates/1","enabled":true,"channel":"beta"}""", Encoding.UTF8);
      var catalog = new AboutCatalog(
          dataFolderProvider: () => stateDir,
          appsDirProvider: () => stateDir,
          stateDirProvider: () => stateDir,
          stageOneUpdatesProvider: () => true);

      var snap1 = catalog.BuildSnapshot();
      Assert(snap1.Updates is not null && snap1.Updates.Channel == "beta", "Legacy minnex.updates/1 must be read cleanly.");

      // Seed v2 extended fields written by desktop UpdateManager and confirm toggling channel preserves them.
      File.WriteAllText(updatesFile, """
      {
        "schema": "minnex.updates/2",
        "enabled": true,
        "channel": "latest",
        "lastFeedSequence": 42,
        "availableVersion": "0.9.9",
        "category": "recommended",
        "canRestorePrevious": true,
        "previousVersion": "0.9.7"
      }
      """, Encoding.UTF8);

      var (ok, _, _) = catalog.UpdateAutoUpdatePreferences(null, "beta");
      Assert(ok, "Updating channel on minnex.updates/2 must succeed.");
      var snap2 = catalog.BuildSnapshot();
      Assert(snap2.Updates is not null
          && snap2.Updates.Channel == "beta"
          && snap2.Updates.AvailableVersion == "0.9.9"
          && snap2.Updates.Category == "recommended"
          && snap2.Updates.CanRestorePrevious
          && snap2.Updates.PreviousVersion == "0.9.7",
          "AboutCatalog must preserve all minnex.updates/2 fields across preference updates.");
      using var doc = JsonDocument.Parse(File.ReadAllText(updatesFile));
      Assert(doc.RootElement.GetProperty("lastFeedSequence").GetInt32() == 42,
          "lastFeedSequence must be preserved when sidecar updates preferences.");
    }
    finally
    {
      CleanupTempDir(stateDir);
    }
  }

  private static void MetadataToolLocatorUnpacksVerifiedWindowsExiftoolArchiveAndRejectsTampering()
  {
    var root = CreateTempDir("minnex-p4-exif-");
    try
    {
      var toolsDir = Path.Combine(root, "tools");
      var cacheDir = Path.Combine(root, "cache");
      Directory.CreateDirectory(toolsDir);
      var exePath = Path.Combine(toolsDir, "exiftool.exe");
      File.WriteAllText(exePath, "stub-exiftool-exe");

      var zipPath = Path.Combine(toolsDir, MetadataToolLocator.ExiftoolArchiveName);
      using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
      {
        var entry = archive.CreateEntry("lib/Image/ExifTool.pm");
        using var writer = new StreamWriter(entry.Open());
        writer.Write("package Image::ExifTool;\n1;\n");
      }

      var sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(zipPath)));
      var digestPath = Path.Combine(toolsDir, MetadataToolLocator.ExiftoolArchiveDigestName);
      File.WriteAllText(digestPath, $"{sha256}  exiftool_files.zip\n");

      var locator = new MetadataToolLocator(
          new StubLauncher(),
          isWindows: true,
          bundledToolsRoot: toolsDir,
          cacheRootProvider: () => cacheDir);

      // 1. Valid archive unpacks safely into <cache>/tools/exiftool-<sha[..16]>/ and reuses cache.
      var prep1 = locator.PrepareBundledWindowsExiftool(exePath);
      Assert(prep1.Ok && prep1.ExecutablePath is not null && File.Exists(prep1.ExecutablePath),
          $"Expected valid Windows exiftool archive extraction: {prep1.Error}");
      var extractedDir = Path.GetDirectoryName(prep1.ExecutablePath)!;
      Assert(File.Exists(Path.Combine(extractedDir, "exiftool_files", "lib", "Image", "ExifTool.pm")),
          "Extracted exiftool_files/lib/Image/ExifTool.pm must exist beside exiftool.exe.");
      var prep2 = locator.PrepareBundledWindowsExiftool(exePath);
      Assert(prep2.Ok && prep2.ExecutablePath == prep1.ExecutablePath, "Second call must reuse cached extracted exiftool path.");

      // 2. Tampered digest must be rejected!
      File.WriteAllText(digestPath, new string('0', 64) + "  exiftool_files.zip\n");
      var tampered = locator.PrepareBundledWindowsExiftool(exePath);
      Assert(!tampered.Ok && (tampered.Error?.Contains("SHA-256", StringComparison.OrdinalIgnoreCase) ?? false),
          $"Tampered exiftool_files.zip must fail SHA-256 verification, got ok={tampered.Ok} err='{tampered.Error}'.");

      // 3. Zip-slip entry must be rejected!
      File.Delete(zipPath);
      using (var badArchive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
      {
        var badEntry = badArchive.CreateEntry("../escape.txt");
        using var writer = new StreamWriter(badEntry.Open());
        writer.Write("evil");
      }

      var badSha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(zipPath)));
      File.WriteAllText(digestPath, $"{badSha}  exiftool_files.zip\n");
      var traversal = locator.PrepareBundledWindowsExiftool(exePath);
      Assert(!traversal.Ok, "Zip-slip traversal entry in exiftool_files.zip must be rejected.");
    }
    finally
    {
      CleanupTempDir(root);
    }
  }

  private sealed class StubLauncher : IExternalProcessLauncher
  {
    public IExternalToolProcess Launch(ExternalToolProcessStartInfo startInfo) =>
        throw new NotSupportedException("Not invoked in archive preparation unit tests.");
  }

  private static int ReadUserVersion(string dbPath)
  {
    using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    conn.Open();
    using var cmd = conn.CreateCommand();
    return LibraryMigrations.ReadUserVersion(cmd);
  }

  private static string CreateTempDir(string prefix)
  {
    var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(dir);
    return dir;
  }

  private static void CleanupTempDir(string dir)
  {
    SqliteConnection.ClearAllPools();
    try { Directory.Delete(dir, recursive: true); } catch { }
  }

  private static void Assert(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException($"Phase4RolloutTests assertion failed: {message}");
    }
  }
}
