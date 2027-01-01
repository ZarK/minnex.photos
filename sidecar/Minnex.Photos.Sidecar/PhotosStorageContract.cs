using Tjalve.Minnex.Storage;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Loads and validates the committed <c>storage-contract.json</c> (<c>minnex.storage-contract/1</c>) for Minnex Photos.
/// Strictly excludes original photo media folders and regenerable thumbnail/ML caches from pre-migration snapshots.
/// </summary>
public static class PhotosStorageContract
{
  /// <summary>Built-in fallback contract identical to the repository root <c>storage-contract.json</c>.</summary>
  public static StorageContract Default { get; } = new StorageContract
  {
    Format = StorageContract.FormatName,
    App = LibraryLocation.AppId,
    DataSchemaVersion = 1,
    SqliteDatabases =
    [
      new StorageContractSqliteDatabase(LibraryLocation.DatabaseFileName, LibraryMigrations.LatestNumber),
    ],
    NoteFormatVersion = 0,
    BackupGlobs =
    [
      LibraryLocation.DatabaseFileName,
      "setup-state.json",
      "settings.json",
      "network-devices.json",
      "collections/**",
    ],
    ExcludeGlobs =
    [
      ".backups/**",
      "backups/**",
      "thumbnails/**",
      "Thumbnails/**",
      "cache/**",
      "*.tmp",
      "*-wal",
      "*-shm",
    ],
  }.Validate();

  /// <summary>
  /// Resolves the bundled or repository <c>storage-contract.json</c> file path when present on disk.
  /// </summary>
  public static string? FindContractFile(string? baseDirectory = null)
  {
    var explicitPath = Environment.GetEnvironmentVariable("MINNEX_STORAGE_CONTRACT_PATH")?.Trim();
    if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
    {
      return Path.GetFullPath(explicitPath);
    }

    var roots = new List<string>();
    if (!string.IsNullOrWhiteSpace(baseDirectory))
    {
      roots.Add(baseDirectory);
    }

    if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
    {
      roots.Add(AppContext.BaseDirectory);
    }

    var cwd = Directory.GetCurrentDirectory();
    if (!string.IsNullOrWhiteSpace(cwd))
    {
      roots.Add(cwd);
    }

    foreach (var root in roots)
    {
      var current = Path.GetFullPath(root);
      for (var depth = 0; depth < 6 && !string.IsNullOrEmpty(current); depth++)
      {
        var candidate = Path.Combine(current, StorageContract.FileName);
        if (File.Exists(candidate))
        {
          return candidate;
        }

        var parent = Path.GetDirectoryName(current);
        if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
        {
          break;
        }

        current = parent;
      }
    }

    return null;
  }

  /// <summary>
  /// Loads and strictly validates <c>storage-contract.json</c>, falling back to <see cref="Default"/>
  /// only when no contract file exists on disk (for example in isolated unit tests).
  /// </summary>
  public static StorageContract Load(string? baseDirectory = null)
  {
    var file = FindContractFile(baseDirectory);
    if (file is null)
    {
      return Default;
    }

    var parsed = StorageContract.Read(file);
    if (!string.Equals(parsed.App, LibraryLocation.AppId, StringComparison.Ordinal))
    {
      throw new StorageContractException(
          "invalid-storage-contract",
          $"{file} declares app '{parsed.App}', expected '{LibraryLocation.AppId}'.");
    }

    return parsed;
  }

  /// <summary>
  /// Returns a validated contract adapted to <paramref name="databasePath"/> inside <paramref name="dataDir"/>
  /// and targeting <paramref name="targetUserVersion"/>.
  /// </summary>
  internal static StorageContract ForDatabase(StorageContract baseContract, string dataDir, string databasePath, int targetUserVersion)
  {
    ArgumentNullException.ThrowIfNull(baseContract);
    var relDb = Path.GetRelativePath(Path.GetFullPath(dataDir), Path.GetFullPath(databasePath)).Replace('\\', '/');
    if (relDb.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relDb))
    {
      return baseContract;
    }

    var dbs = baseContract.SqliteDatabases
        .Where(db => !string.Equals(db.Path, relDb, StringComparison.Ordinal))
        .Append(new StorageContractSqliteDatabase(relDb, targetUserVersion))
        .ToArray();
    var globs = baseContract.BackupGlobs.Contains(relDb, StringComparer.Ordinal)
        ? baseContract.BackupGlobs
        : baseContract.BackupGlobs.Append(relDb).ToArray();

    return (baseContract with
    {
      SqliteDatabases = dbs,
      BackupGlobs = globs,
    }).Validate();
  }
}
