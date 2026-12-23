using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>Result of a zero-surgery pre-migration backup snapshot.</summary>
public sealed record PreMigrationBackupResult(
    bool Created,
    string? SnapshotDirectory,
    string DatabaseMethod,
    IReadOnlyList<string> BackedUpFiles,
    string? Note = null);

/// <summary>
/// Creates fast Copy-on-Write pre-migration snapshots of the library database and companion JSON state files
/// inside a bounded <c>backups/</c> directory next to the database (retaining the newest <see cref="MaxRetainedSnapshots"/>).
/// Uses <c>clonefile</c> on macOS APFS and <c>ioctl(FICLONE)</c> on Linux Btrfs/XFS, falling back gracefully
/// on NTFS or non-CoW filesystems without ever stalling or failing engine startup.
/// </summary>
public static partial class PreMigrationBackup
{
  /// <summary>Directory name created beside the SQLite database file.</summary>
  public const string BackupsFolderName = "backups";

  /// <summary>Maximum number of pre-migration snapshot directories kept on disk.</summary>
  public const int MaxRetainedSnapshots = 3;

  /// <summary>Maximum DB size eligible for a plain non-CoW file copy fallback (256 MiB).</summary>
  public const long MaxFallbackCopyBytes = 256L * 1024 * 1024;

  /// <summary>Minimum spare disk space required before attempting a non-CoW fallback copy (256 MiB).</summary>
  public const long FallbackSpareBytes = 256L * 1024 * 1024;

  /// <summary>Linux <c>FICLONE</c> ioctl request number (<c>_IOW(0x94, 9, int)</c>).</summary>
  private const uint LinuxFiclone = 0x40049409u;

  /// <summary>Companion JSON state/config filenames backed up alongside the database when present.</summary>
  public static IReadOnlyList<string> CompanionJsonFiles { get; } = new[]
  {
    "setup-state.json",
    "settings.json",
    "network-devices.json",
  };

  /// <summary>
  /// Creates a pre-migration snapshot for <paramref name="databasePath"/> transitioning from
  /// <paramref name="fromMigrationId"/> to <paramref name="toMigrationId"/>, then prunes old snapshots.
  /// Never throws on unsupported filesystems or I/O failures.
  /// </summary>
  public static PreMigrationBackupResult TryCreate(
      string databasePath,
      string fromMigrationId,
      string toMigrationId,
      IReadOnlyList<string>? extraJsonDirectories = null,
      int maxRetained = MaxRetainedSnapshots,
      long maxFallbackCopyBytes = MaxFallbackCopyBytes)
  {
    try
    {
      if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
      {
        return new PreMigrationBackupResult(false, null, "none", Array.Empty<string>(), "Database file does not exist.");
      }

      var fullDbPath = Path.GetFullPath(databasePath);
      var dbDir = Path.GetDirectoryName(fullDbPath);
      if (string.IsNullOrWhiteSpace(dbDir))
      {
        return new PreMigrationBackupResult(false, null, "none", Array.Empty<string>(), "Database directory could not be determined.");
      }

      var backupsRoot = Path.Combine(dbDir, BackupsFolderName);
      Directory.CreateDirectory(backupsRoot);

      var timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
      var safeFrom = SanitizeSegment(fromMigrationId);
      var safeTo = SanitizeSegment(toMigrationId);
      var snapshotDir = Path.Combine(backupsRoot, $"{timestamp}-{safeFrom}-to-{safeTo}");
      Directory.CreateDirectory(snapshotDir);

      var backedUpFiles = new List<string>();
      var dbMethod = BackupDatabaseFiles(fullDbPath, snapshotDir, maxFallbackCopyBytes, backedUpFiles, out var note);

      var jsonDirs = new List<string> { dbDir };
      if (extraJsonDirectories is not null)
      {
        foreach (var dir in extraJsonDirectories)
        {
          if (!string.IsNullOrWhiteSpace(dir) && !jsonDirs.Contains(dir, HostPaths.Comparer))
          {
            jsonDirs.Add(dir);
          }
        }
      }

      foreach (var fileName in CompanionJsonFiles)
      {
        foreach (var dir in jsonDirs)
        {
          var src = Path.Combine(dir, fileName);
          if (!File.Exists(src))
          {
            continue;
          }

          var dst = Path.Combine(snapshotDir, fileName);
          if (File.Exists(dst))
          {
            continue;
          }

          File.Copy(src, dst, overwrite: false);
          backedUpFiles.Add(fileName);
          break;
        }
      }

      var manifest = new
      {
        createdAtUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
        fromMigration = fromMigrationId,
        toMigration = toMigrationId,
        databaseMethod = dbMethod,
        files = backedUpFiles,
        note,
      };
      File.WriteAllText(
          Path.Combine(snapshotDir, "backup-manifest.json"),
          JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

      PruneOldSnapshots(backupsRoot, Math.Max(1, maxRetained));

      var result = new PreMigrationBackupResult(true, snapshotDir, dbMethod, backedUpFiles, note);
      Console.WriteLine(JsonSerializer.Serialize(new
      {
        @event = "migration.backup",
        fromMigration = fromMigrationId,
        toMigration = toMigrationId,
        databaseMethod = dbMethod,
        fileCount = backedUpFiles.Count,
        snapshot = Path.GetFileName(snapshotDir),
        note,
      }));
      return result;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
    {
      Console.Error.WriteLine($"Pre-migration backup skipped: {ex.Message}");
      return new PreMigrationBackupResult(false, null, "failed", Array.Empty<string>(), ex.Message);
    }
  }

  /// <summary>Deletes the oldest snapshot directories inside <paramref name="backupsRoot"/> so at most <paramref name="keepCount"/> remain.</summary>
  internal static int PruneOldSnapshots(string backupsRoot, int keepCount)
  {
    if (!Directory.Exists(backupsRoot) || keepCount < 1)
    {
      return 0;
    }

    var directories = new DirectoryInfo(backupsRoot)
        .EnumerateDirectories()
        .OrderByDescending(d => d.Name, StringComparer.Ordinal)
        .ToArray();

    var deleted = 0;
    for (var i = keepCount; i < directories.Length; i++)
    {
      try
      {
        directories[i].Delete(recursive: true);
        deleted++;
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
      }
    }

    return deleted;
  }

  private static string BackupDatabaseFiles(
      string fullDbPath,
      string snapshotDir,
      long maxFallbackCopyBytes,
      List<string> backedUpFiles,
      out string? note)
  {
    note = null;
    var dbFileName = Path.GetFileName(fullDbPath);
    var dstDbPath = Path.Combine(snapshotDir, dbFileName);

    // Try OS-native Copy-on-Write clone first (0 extra bytes, <5 ms on APFS / Btrfs / XFS).
    if (TryCowClone(fullDbPath, dstDbPath, out var cowMethod))
    {
      backedUpFiles.Add(dbFileName);
      foreach (var suffix in new[] { "-wal", "-shm" })
      {
        var sidecar = fullDbPath + suffix;
        if (File.Exists(sidecar) && new FileInfo(sidecar).Length > 0)
        {
          var dstSidecar = Path.Combine(snapshotDir, dbFileName + suffix);
          if (TryCowClone(sidecar, dstSidecar, out _))
          {
            backedUpFiles.Add(dbFileName + suffix);
          }
        }
      }

      return cowMethod;
    }

    // Non-CoW filesystem (e.g. NTFS / ext4): copy small DBs when disk space is comfortably available,
    // otherwise skip the raw multi-GB copy gracefully while still backing up companion JSON configs.
    var dbBytes = new FileInfo(fullDbPath).Length;
    var walPath = fullDbPath + "-wal";
    var walBytes = File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
    var totalBytes = dbBytes + walBytes;
    if (totalBytes > maxFallbackCopyBytes)
    {
      note = $"CoW clone unavailable and database ({totalBytes} bytes) exceeds fallback copy limit ({maxFallbackCopyBytes} bytes).";
      return "skipped_non_cow";
    }

    var freeBytes = GetFreeBytes(snapshotDir);
    if (freeBytes is { } free && free < totalBytes * 2 + FallbackSpareBytes)
    {
      note = $"CoW clone unavailable and free disk space ({free} bytes) is tight for fallback copy ({totalBytes} bytes).";
      return "skipped_low_space";
    }

    File.Copy(fullDbPath, dstDbPath, overwrite: false);
    backedUpFiles.Add(dbFileName);
    if (walBytes > 0)
    {
      File.Copy(walPath, Path.Combine(snapshotDir, dbFileName + "-wal"), overwrite: false);
      backedUpFiles.Add(dbFileName + "-wal");
    }

    return "file_copy";
  }

  /// <summary>Attempts a Copy-on-Write clone on macOS APFS (<c>clonefile</c>) or Linux Btrfs/XFS (<c>ioctl(FICLONE)</c>).</summary>
  internal static bool TryCowClone(string sourcePath, string destinationPath, out string method)
  {
    method = string.Empty;
    try
    {
      if (OperatingSystem.IsMacOS())
      {
        if (NativeMethods.clonefile(sourcePath, destinationPath, 0) == 0)
        {
          method = "cow_clonefile";
          return true;
        }

        TryDeleteQuietly(destinationPath);
        return false;
      }

      if (OperatingSystem.IsLinux())
      {
        using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var dst = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var srcFd = src.SafeFileHandle.DangerousGetHandle().ToInt32();
        var dstFd = dst.SafeFileHandle.DangerousGetHandle().ToInt32();
        if (NativeMethods.ioctl(dstFd, LinuxFiclone, srcFd) == 0)
        {
          method = "cow_ficlone";
          return true;
        }

        dst.Dispose();
        TryDeleteQuietly(destinationPath);
        return false;
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
    {
      TryDeleteQuietly(destinationPath);
    }

    return false;
  }

  private static void TryDeleteQuietly(string path)
  {
    try
    {
      if (File.Exists(path))
      {
        File.Delete(path);
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
    }
  }

  private static long? GetFreeBytes(string directory)
  {
    try
    {
      return new DriveInfo(directory).AvailableFreeSpace;
    }
    catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  private static string SanitizeSegment(string value)
  {
    if (string.IsNullOrWhiteSpace(value))
    {
      return "unknown";
    }

    var chars = value.Trim().Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_').ToArray();
    return new string(chars);
  }

  private static class NativeMethods
  {
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "clonefile", CharSet = CharSet.Ansi, SetLastError = true)]
    public static extern int clonefile(string src, string dst, uint flags);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    public static extern int ioctl(int fd, uint request, int srcFd);
  }
}
