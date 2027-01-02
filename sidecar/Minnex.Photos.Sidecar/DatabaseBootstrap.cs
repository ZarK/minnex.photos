using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tjalve.Minnex.Storage;

namespace Minnex.Photos.Sidecar;

/// <summary>Structured summary of any boot-time or guarded migration recovery outcome.</summary>
public sealed record MigrationRecoverySummary(
    string Outcome,
    string? FromVersion,
    string? ToVersion,
    int BootFailureCount,
    string? RollbackLogPath,
    bool AutoFallbackPrev,
    string? FailureReason = null);

/// <summary>Opens the library database at the start of the engine: boot-time crash recovery, WAL mode, guarded schema migrations, and an empty WAL file.</summary>
internal static class DatabaseBootstrap
{
  /// <summary>Emit a WAL recovery startup step when a leftover write-ahead file is at least this large.</summary>
  internal const long LargeWalStepThresholdBytes = 16L * 1024 * 1024;

  /// <summary>
  /// Opens the library database for the engine. When <paramref name="migrationPaths"/> is supplied, runs
  /// <see cref="MigrationSnapshot.RecoverPendingMigrationOnBootAsync"/> before touching SQLite and wraps any
  /// existing-database schema upgrade in <see cref="MigrationSnapshot.RunGuardedMigrationAsync"/>.
  /// A library this build refuses throws before anything is opened for writing and is not changed.
  /// </summary>
  public static DatabaseBootstrapResult Run(
      string libraryDatabasePath,
      string? libraryProblem,
      Action<string, string>? emitStartupStep = null,
      MigrationPaths? migrationPaths = null,
      StorageContract? storageContract = null,
      string? currentAppVersion = null,
      IReadOnlyList<LibraryMigration>? migrationsOverride = null)
  {
    SqliteConnection? walReader = null;
    MigrationRecoverySummary? migrationRecovery = null;
    var migrations = migrationsOverride ?? LibraryMigrations.All;
    var latestId = migrations[^1].Id;
    var latestNumber = migrations[^1].Number;

    try
    {
      if (libraryProblem is not null)
      {
        throw new InvalidOperationException(libraryProblem);
      }

      var databasePath = Path.GetFullPath(libraryDatabasePath);

      // Step 1: Boot-time crash recovery before opening SQLite for writing.
      if (migrationPaths is not null)
      {
        var recovery = MigrationSnapshot.RecoverPendingMigrationOnBootAsync(new RecoverPendingMigrationOptions
        {
          App = LibraryLocation.AppId,
          Paths = migrationPaths,
          // Leave VerifySqliteDatabase null so MigrationSnapshot applies its built-in NativeSqlite
          // threshold logic: full PRAGMA quick_check for <= 256 MiB, and verified SqliteMeta + fast
          // sqlite_schema / user_version check (< 5 ms) for > 256 MiB databases.
          SkipAppLock = true,
          AutoPruneOnCommit = true,
        }).GetAwaiter().GetResult();

        if (recovery.Outcome != MigrationRecoveryOutcome.None)
        {
          migrationRecovery = new MigrationRecoverySummary(
              Outcome: FormatRecoveryOutcome(recovery.Outcome),
              FromVersion: recovery.Journal?.FromVersion,
              ToVersion: recovery.Journal?.ToVersion,
              BootFailureCount: recovery.Journal?.BootFailureCount ?? 0,
              RollbackLogPath: recovery.RollbackLogPath ?? recovery.Journal?.RollbackLogPath,
              AutoFallbackPrev: recovery.Outcome == MigrationRecoveryOutcome.AutoFallbackPrev,
              FailureReason: recovery.Journal?.FailureReason);

          if (recovery.Outcome is MigrationRecoveryOutcome.RolledBack or MigrationRecoveryOutcome.AutoFallbackPrev)
          {
            AboutCatalog.RecordRolledBackVersion(
                migrationPaths.State,
                recovery.Journal?.ToVersion,
                recovery.Journal?.FailureReason,
                migrationRecovery.RollbackLogPath,
                fromVersion: recovery.Journal?.FromVersion);
            EmitMigrationRecovery(migrationRecovery);
          }
        }
      }

      var isNewDatabase = !File.Exists(databasePath) || new FileInfo(databasePath).Length == 0;
      var startupWalBytes = isNewDatabase ? 0 : PipelineSqlite.WalBytes(databasePath);
      if (startupWalBytes >= LargeWalStepThresholdBytes)
      {
        emitStartupStep?.Invoke("wal", $"Finishing database recovery ({FormatWalSize(startupWalBytes)})...");
      }

      walReader = OpenWalReader(databasePath);
      // Before anything is opened for writing: a library this build refuses stays as it was.
      var pendingMigrations = migrationsOverride is null
          ? LibraryMigrations.Pending(databasePath)
          : LibraryMigrations.Pending(databasePath, migrationsOverride, _ => null);

      var migrationsAppliedInGuard = false;
      if (!isNewDatabase && pendingMigrations.Count > 0)
      {
        var appliedNumber = LibraryMigrations.AppliedNumber(databasePath);
        var targetNumber = pendingMigrations[^1].Number;
        if (appliedNumber > 0 && appliedNumber < targetNumber)
        {
          if (migrationPaths is not null)
          {
            // Release read handle before Phase A exclusive WAL fold and CoW/streaming snapshot.
            walReader?.Dispose();
            walReader = null;
            SqliteConnection.ClearAllPools();

            emitStartupStep?.Invoke("migration-backup", "Creating pre-migration backup...");
            var baseContract = storageContract ?? PhotosStorageContract.Load();
            var effectiveContract = PhotosStorageContract.ForDatabase(baseContract, migrationPaths.Data, databasePath, targetNumber);
            var relDb = ResolveRelativeDbKey(migrationPaths.Data, databasePath);

            var guarded = MigrationSnapshot.RunGuardedMigrationAsync(new RunGuardedMigrationOptions
            {
              App = LibraryLocation.AppId,
              Paths = migrationPaths,
              Contract = effectiveContract,
              FromVersion = $"schema-{appliedNumber:D4}",
              ToVersion = string.IsNullOrWhiteSpace(currentAppVersion) ? EngineLaunch.Version : currentAppVersion,
              FromSchemaVersions = new Dictionary<string, int>(StringComparer.Ordinal) { [relDb] = appliedNumber },
              ToSchemaVersions = new Dictionary<string, int>(StringComparer.Ordinal) { [relDb] = targetNumber },
              CloseConnectionsAsync = _ =>
              {
                SqliteConnection.ClearAllPools();
                return Task.CompletedTask;
              },
              CheckpointDatabase = CheckpointSqliteWalTruncateAsync,
              // Leave VerifySqliteDatabase null so MigrationSnapshot applies its built-in NativeSqlite
              // threshold logic (full PRAGMA quick_check for <= 256 MiB, fast sqlite_schema check above).
              OnProgress = progress => emitStartupStep?.Invoke(
                  "migration-backup",
                  $"Backing up library before update ({progress.Percent}%)..."),
              MigrateAsync = (_, _) =>
              {
                ApplyMigrationsGuarded(databasePath, pendingMigrations);
                return Task.CompletedTask;
              },
              VerifyAsync = (_, _) =>
              {
                VerifySchemaApplied(databasePath, targetNumber);
                return Task.CompletedTask;
              },
              SkipAppLock = true,
              AutoPruneOnCommit = true,
            }).GetAwaiter().GetResult();

            if (guarded.Outcome != GuardedMigrationOutcome.Committed)
            {
              migrationRecovery = new MigrationRecoverySummary(
                  Outcome: guarded.Outcome == GuardedMigrationOutcome.AutoFallbackPrev ? "auto_fallback_prev" : "rolled_back",
                  FromVersion: guarded.Journal.FromVersion,
                  ToVersion: guarded.Journal.ToVersion,
                  BootFailureCount: guarded.Journal.BootFailureCount,
                  RollbackLogPath: guarded.RollbackLogPath ?? guarded.Journal.RollbackLogPath,
                  AutoFallbackPrev: guarded.Outcome == GuardedMigrationOutcome.AutoFallbackPrev,
                  FailureReason: guarded.Error?.Message ?? guarded.Journal.FailureReason);
              AboutCatalog.RecordRolledBackVersion(
                  migrationPaths.State,
                  guarded.Journal.ToVersion,
                  migrationRecovery.FailureReason,
                  migrationRecovery.RollbackLogPath,
                  fromVersion: guarded.Journal.FromVersion);
              EmitMigrationRecovery(migrationRecovery);
              return new DatabaseBootstrapResult(
                  databasePath,
                  false,
                  null,
                  latestId,
                  0,
                  $"Library migration failed and was restored to its pre-migration backup: {migrationRecovery.FailureReason}",
                  migrationRecovery);
            }

            migrationsAppliedInGuard = true;
          }
          else
          {
            PreMigrationBackup.TryCreate(
                databasePath,
                appliedNumber.ToString("D4", CultureInfo.InvariantCulture),
                pendingMigrations[^1].Id);
          }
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
      if (!isNewDatabase && !migrationsAppliedInGuard && pendingMigrations.Count > 0 && initialWalBytes > 0)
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

      if (!migrationsAppliedInGuard)
      {
        LibraryMigrations.Apply(connection, pendingMigrations);
      }

      // Align PRAGMA user_version with the storage contract for existing libraries created before Phase 4.
      if (LibraryMigrations.ReadUserVersion(command) < latestNumber)
      {
        command.CommandText = $"PRAGMA user_version = {latestNumber};";
        command.ExecuteNonQuery();
      }

      command.CommandText = "SELECT COUNT(*) FROM schema_migrations;";
      var migrationRows = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
      EmptyWal(command, databasePath, initialWalBytes, emitStartupStep);

      return new DatabaseBootstrapResult(databasePath, true, journalMode.ToLowerInvariant(), latestId, migrationRows, null, migrationRecovery);
    }
    catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException or SqliteException or InvalidOperationException or MigrationLockBusyException or MigrationInsufficientDiskSpaceException or MigrationSnapshotCorruptException or MigrationVerificationException or StorageContractException)
    {
      return new DatabaseBootstrapResult(libraryDatabasePath, false, null, latestId, 0, ex.Message, migrationRecovery);
    }
    finally
    {
      walReader?.Dispose();
    }
  }

  private static void ApplyMigrationsGuarded(string databasePath, IReadOnlyList<LibraryMigration> pendingMigrations)
  {
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWrite,
      Pooling = false,
    }.ToString());
    connection.Open();
    using (var pragma = connection.CreateCommand())
    {
      pragma.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON;";
      pragma.ExecuteNonQuery();
    }

    LibraryMigrations.Apply(connection, pendingMigrations);

    using (var finish = connection.CreateCommand())
    {
      PipelineSqlite.TruncateWal(finish);
    }

    connection.Close();
    SqliteConnection.ClearAllPools();
  }

  private static void VerifySchemaApplied(string databasePath, int expectedUserVersion)
  {
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadOnly,
      Pooling = false,
    }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    var applied = LibraryMigrations.ReadUserVersion(command);
    if (applied < expectedUserVersion)
    {
      throw new MigrationVerificationException(
          $"Expected SQLite user_version >= {expectedUserVersion} after migration, got {applied}.",
          databasePath);
    }

    command.CommandText = "SELECT COUNT(*) FROM schema_migrations;";
    var rows = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    if (rows <= 0)
    {
      throw new MigrationVerificationException("schema_migrations table is empty after migration.", databasePath);
    }
  }

  internal static Task<SqliteCheckpointResult> CheckpointSqliteWalTruncateAsync(
      string dbPath,
      int busyTimeoutMs,
      CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
      DataSource = dbPath,
      Mode = SqliteOpenMode.ReadWrite,
      Pooling = false,
    }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = $"PRAGMA busy_timeout = {Math.Max(0, busyTimeoutMs)};";
    command.ExecuteNonQuery();
    command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
    using var reader = command.ExecuteReader();
    if (reader.Read())
    {
      return Task.FromResult(new SqliteCheckpointResult(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)));
    }

    return Task.FromResult(new SqliteCheckpointResult(0, 0, 0));
  }

  internal static Task VerifySqliteIntegrityAsync(string dbPath, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    var fileInfo = new FileInfo(dbPath);
    var useFastSchemaCheck = fileInfo.Exists && fileInfo.Length > MigrationSnapshot.DefaultCowFullHashThresholdBytes;

    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
      DataSource = dbPath,
      Mode = SqliteOpenMode.ReadOnly,
      Pooling = false,
    }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    if (useFastSchemaCheck)
    {
      command.CommandText = "SELECT COUNT(*) FROM sqlite_schema;";
      _ = command.ExecuteScalar();
      return Task.CompletedTask;
    }

    command.CommandText = "PRAGMA quick_check;";
    var rows = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        rows.Add(reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
      }
    }

    if (rows.Count != 1 || !string.Equals(rows[0], "ok", StringComparison.OrdinalIgnoreCase))
    {
      throw new MigrationVerificationException(
          $"SQLite PRAGMA quick_check failed: {string.Join("; ", rows)}",
          dbPath);
    }

    return Task.CompletedTask;
  }

  private static string ResolveRelativeDbKey(string dataDir, string databasePath)
  {
    var rel = Path.GetRelativePath(Path.GetFullPath(dataDir), Path.GetFullPath(databasePath)).Replace('\\', '/');
    return rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel)
        ? Path.GetFileName(databasePath)
        : rel;
  }

  private static string FormatRecoveryOutcome(MigrationRecoveryOutcome outcome) => outcome switch
  {
    MigrationRecoveryOutcome.None => "none",
    MigrationRecoveryOutcome.AbortedPreMigration => "aborted_pre_migration",
    MigrationRecoveryOutcome.Committed => "committed",
    MigrationRecoveryOutcome.RolledBack => "rolled_back",
    MigrationRecoveryOutcome.AutoFallbackPrev => "auto_fallback_prev",
    _ => outcome.ToString().ToLowerInvariant(),
  };

  private static void EmitMigrationRecovery(MigrationRecoverySummary summary)
  {
    var json = JsonSerializer.Serialize(new
    {
      outcome = summary.Outcome,
      fromVersion = summary.FromVersion,
      toVersion = summary.ToVersion,
      bootFailureCount = summary.BootFailureCount,
      rollbackLogPath = summary.RollbackLogPath,
      autoFallbackPrev = summary.AutoFallbackPrev,
      failureReason = summary.FailureReason,
    });
    Console.Error.WriteLine("MINNEX_MIGRATION_RECOVERY " + json);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
      @event = "migration.recovery",
      outcome = summary.Outcome,
      fromVersion = summary.FromVersion,
      toVersion = summary.ToVersion,
      bootFailureCount = summary.BootFailureCount,
      rollbackLogPath = summary.RollbackLogPath,
      autoFallbackPrev = summary.AutoFallbackPrev,
    }));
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
