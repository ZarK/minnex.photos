using System.Diagnostics;
using System.Net;
using Microsoft.Data.Sqlite;
using Tjalve.Minnex.Storage;

namespace Minnex.Photos.Sidecar;

/// <summary>Live size measurement for a directory on disk.</summary>
public sealed record DirectorySizeMeasure(long Bytes, int Files, bool Truncated = false);

/// <summary>Result of deleting cached thumbnails and display renditions for the active library.</summary>
public sealed record DeleteThumbnailsResult(
    int DeletedFiles,
    long DeletedBytes,
    int FailedFiles,
    int QueuedItems,
    long RemainingBytes,
    int RemainingFiles);

/// <summary>Result of resetting the active library database and its thumbnails.</summary>
public sealed record ResetLibraryResult(
    string PreviousCacheKey,
    string CacheKey,
    int DeletedCacheFiles,
    long DeletedCacheBytes);

/// <summary>
/// Safe local storage maintenance for Settings -&gt; Library &amp; storage: live database and thumbnail cache sizes,
/// loopback-only folder opening for explicit targets, active-library thumbnail deletion with regeneration, and
/// full library reset that keeps original photos, packs, detailed maps, and weather untouched.
/// </summary>
public static class LibraryStorageMaintenance
{
  /// <summary>Upper bound on filesystem entries traversed in a single size or wipe walk.</summary>
  public const int MaxWalkEntries = 5_000_000;

  internal sealed record OpenFolderRequest(string? Target);

  /// <summary>
  /// Maps the storage maintenance routes under <c>/api/app/library-folders/*</c>.
  /// </summary>
  internal static IEndpointRouteBuilder MapLibraryStorageEndpoints(
      this IEndpointRouteBuilder app,
      LibraryHome libraryHome,
      Func<bool> isDatabaseReady,
      string databasePath,
      MissingPreviews? missingPreviews = null,
      Func<bool>? hasRunningJobs = null,
      Func<CancellationToken, Task>? beforeReset = null,
      Func<CancellationToken, Task>? afterReset = null,
      Action<string>? openFolder = null,
      Func<HttpContext, bool>? isLoopbackRequest = null)
  {
    ArgumentNullException.ThrowIfNull(app);
    ArgumentNullException.ThrowIfNull(libraryHome);
    ArgumentNullException.ThrowIfNull(isDatabaseReady);
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

    var maintenanceGate = new SemaphoreSlim(1, 1);
    var opener = openFolder ?? OpenFolderInOsFileManager;
    var loopbackCheck = isLoopbackRequest ?? IsLoopbackRequest;

    app.MapPost("/api/app/library-folders/open", (HttpContext context, OpenFolderRequest? request) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      if (!loopbackCheck(context))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status403Forbidden, "local_only", "Folders can only be opened on this computer.");
      }

      var target = request?.Target?.Trim();
      string folderPath;
      if (string.Equals(target, "library", StringComparison.Ordinal))
      {
        folderPath = libraryHome.Folders.Data;
        if (!Directory.Exists(folderPath))
        {
          return SidecarApi.ErrorResult(context, StatusCodes.Status404NotFound, "folder_not_found", "The library folder does not exist on disk.");
        }
      }
      else if (string.Equals(target, "previews", StringComparison.Ordinal))
      {
        folderPath = Path.Combine(libraryHome.FilesFolder, ThumbnailCacheRoot.FolderName);
        if (!Directory.Exists(folderPath))
        {
          try
          {
            Directory.CreateDirectory(folderPath);
          }
          catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
          {
            return SidecarApi.ErrorResult(context, StatusCodes.Status500InternalServerError, "folder_open_failed", $"The thumbnail cache folder could not be created: {ex.Message}");
          }
        }
      }
      else
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_target", "Target must be 'library' or 'previews'.");
      }

      if (IsReparsePoint(folderPath))
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "invalid_target", "Refusing to open a symlink or junction folder.");
      }

      try
      {
        opener(folderPath);
        return Results.Json(new { opened = true, target, path = folderPath });
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status500InternalServerError, "folder_open_failed", $"The folder could not be opened: {ex.Message}");
      }
    });

    app.MapPost("/api/app/library-folders/thumbnails/delete", async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      if (!isDatabaseReady())
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status503ServiceUnavailable, "library_not_ready", "The library is not ready.");
      }

      await maintenanceGate.WaitAsync(context.RequestAborted);
      try
      {
        var result = DeleteThumbnails(libraryHome, databasePath, missingPreviews);
        context.RequestServices.GetService<ThumbnailServingCache>()?.Clear();
        return Results.Json(new
        {
          deletedFiles = result.DeletedFiles,
          deletedBytes = result.DeletedBytes,
          failedFiles = result.FailedFiles,
          queuedItems = result.QueuedItems,
          folders = libraryHome.Describe(databasePath),
        });
      }
      catch (InvalidOperationException ex)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status400BadRequest, "thumbnail_delete_refused", ex.Message);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status500InternalServerError, "thumbnail_delete_failed", $"Thumbnails could not be deleted: {ex.Message}");
      }
      finally
      {
        maintenanceGate.Release();
      }
    });

    app.MapPost("/api/app/library-folders/reset", async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      if (!isDatabaseReady())
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status503ServiceUnavailable, "library_not_ready", "The library is not ready.");
      }

      if (hasRunningJobs?.Invoke() == true)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status409Conflict, "library_busy", "Wait for active import or background jobs to finish before resetting the library.");
      }

      await maintenanceGate.WaitAsync(context.RequestAborted);
      var paused = false;
      try
      {
        if (hasRunningJobs?.Invoke() == true)
        {
          return SidecarApi.ErrorResult(context, StatusCodes.Status409Conflict, "library_busy", "Wait for active import or background jobs to finish before resetting the library.");
        }

        if (beforeReset is not null)
        {
          paused = true;
          await beforeReset(CancellationToken.None);
        }

        var result = ResetLibrary(libraryHome, databasePath, missingPreviews);
        context.RequestServices.GetService<ThumbnailServingCache>()?.Clear();

        return Results.Json(new
        {
          reset = true,
          previousCacheKey = result.PreviousCacheKey,
          cacheKey = result.CacheKey,
          deletedCacheFiles = result.DeletedCacheFiles,
          deletedCacheBytes = result.DeletedCacheBytes,
          folders = libraryHome.Describe(databasePath),
        });
      }
      catch (InvalidOperationException ex)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status500InternalServerError, "library_reset_failed", ex.Message);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status500InternalServerError, "library_reset_failed", $"The library could not be reset: {ex.Message}");
      }
      finally
      {
        if (paused && afterReset is not null)
        {
          try
          {
            await afterReset(CancellationToken.None);
          }
          catch (Exception ex)
          {
            Console.Error.WriteLine($"Background services could not be resumed cleanly after library reset: {ex.Message}");
          }
        }

        maintenanceGate.Release();
      }
    });

    app.MapMethods("/api/app/library-folders/migration-backups", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      var backups = MigrationSnapshot.ListBackups(libraryHome.Folders.Data, libraryHome.Folders.Paths.State);
      return Results.Json(new
      {
        backups = backups.Select(b => new
        {
          name = b.Name,
          createdAt = b.CreatedAt,
          fromVersion = b.FromVersion,
          toVersion = b.ToVersion,
          mode = b.Mode?.ContractName(),
          totalBytes = b.TotalBytes,
          manifestValid = b.ManifestValid,
          @protected = b.Protected,
        }),
        totalBytes = backups.Sum(b => b.TotalBytes),
        deletableCount = backups.Count(b => !b.Protected),
        protectedCount = backups.Count(b => b.Protected),
      });
    });

    app.MapPost("/api/app/library-folders/migration-backups/delete", async (HttpContext context) =>
    {
      context.Response.Headers.CacheControl = "no-store";
      await maintenanceGate.WaitAsync(context.RequestAborted);
      try
      {
        var deleted = MigrationSnapshot.DeleteCommittedBackups(new DeleteCommittedBackupsOptions
        {
          DataDir = libraryHome.Folders.Data,
          StateDir = libraryHome.Folders.Paths.State,
        });
        var remaining = MigrationSnapshot.ListBackups(libraryHome.Folders.Data, libraryHome.Folders.Paths.State);
        return Results.Json(new
        {
          deleted = deleted.Deleted,
          skippedProtected = deleted.SkippedProtected,
          freedBytes = deleted.FreedBytes,
          remainingCount = remaining.Count,
          remainingBytes = remaining.Sum(b => b.TotalBytes),
        });
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        return SidecarApi.ErrorResult(context, StatusCodes.Status500InternalServerError, "migration_backup_delete_failed", $"Migration backups could not be deleted: {ex.Message}");
      }
      finally
      {
        maintenanceGate.Release();
      }
    });

    return app;
  }

  /// <summary>Measures the live byte size of the SQLite database file and its active WAL/SHM sidecar files.</summary>
  public static long MeasureDatabaseBytes(string? databasePath)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      return 0;
    }

    long total = 0;
    foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
    {
      try
      {
        var info = new FileInfo(databasePath + suffix);
        if (info.Exists && info.LinkTarget is null && (info.Attributes & FileAttributes.ReparsePoint) == 0)
        {
          total += info.Length;
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
      {
      }
    }

    return total;
  }

  /// <summary>Measures total bytes and file count inside <paramref name="directoryPath"/> without following symlinks or junctions.</summary>
  public static DirectorySizeMeasure MeasureDirectory(string directoryPath, int maxEntries = MaxWalkEntries)
  {
    if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath) || IsReparsePoint(directoryPath))
    {
      return new DirectorySizeMeasure(0, 0);
    }

    long bytes = 0;
    var files = 0;
    var visited = 0;
    var stack = new Stack<string>();
    stack.Push(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directoryPath)));

    while (stack.Count > 0)
    {
      var current = stack.Pop();
      IEnumerable<FileSystemInfo> entries;
      try
      {
        entries = new DirectoryInfo(current).EnumerateFileSystemInfos();
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        continue;
      }

      foreach (var entry in entries)
      {
        if (++visited > maxEntries)
        {
          return new DirectorySizeMeasure(bytes, files, Truncated: true);
        }

        try
        {
          if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
          {
            continue;
          }

          if (entry is DirectoryInfo dir)
          {
            stack.Push(dir.FullName);
          }
          else if (entry is FileInfo file)
          {
            bytes += file.Length;
            files++;
          }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
      }
    }

    return new DirectorySizeMeasure(bytes, files);
  }

  /// <summary>
  /// Deletes all cached thumbnail and display rendition files for the active library without touching the database,
  /// source media, derivatives, State, or Packs, then schedules missing preview regeneration.
  /// </summary>
  internal static DeleteThumbnailsResult DeleteThumbnails(LibraryHome home, string databasePath, MissingPreviews? missingPreviews = null)
  {
    ArgumentNullException.ThrowIfNull(home);
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

    var filesFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home.FilesFolder));
    var previewsDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(filesFolder, ThumbnailCacheRoot.FolderName)));
    if (!previewsDir.StartsWith(filesFolder + Path.DirectorySeparatorChar, HostPaths.Comparison))
    {
      throw new InvalidOperationException("Thumbnail cache path escaped the library files folder.");
    }

    if (Directory.Exists(previewsDir) && IsReparsePoint(previewsDir))
    {
      throw new InvalidOperationException("Refusing to delete thumbnails because the thumbnails folder is a symlink or junction.");
    }

    var (deletedFiles, deletedBytes, failedFiles) = ClearDirectoryContents(previewsDir);
    missingPreviews?.ResetAsked();
    var queued = missingPreviews?.RequestMissing() ?? 0;
    var remaining = MeasureDirectory(previewsDir);
    return new DeleteThumbnailsResult(deletedFiles, deletedBytes, failedFiles, queued, remaining.Bytes, remaining.Files);
  }

  /// <summary>
  /// Wipes the active library SQLite database, its thumbnail/facets cache folder, and its derivatives folder while
  /// keeping original source media, Packs, State (detailed maps, weather), and shared caches intact, then creates a
  /// fresh empty database with a new random <c>files.cacheKey</c>.
  /// </summary>
  internal static ResetLibraryResult ResetLibrary(LibraryHome home, string databasePath, MissingPreviews? missingPreviews = null)
  {
    ArgumentNullException.ThrowIfNull(home);
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

    var fullDbPath = Path.GetFullPath(databasePath);
    var oldFolders = home.Folders;
    var oldCacheKey = oldFolders.CacheKey;
    var oldLibraryCache = Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldFolders.LibraryCache));
    var cacheRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldFolders.Paths.Cache));
    var dataFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldFolders.Data));

    SqliteConnection.ClearAllPools();

    // Wait briefly for any transient in-process readers to release handles on Windows before unlinking.
    var deadline = Stopwatch.StartNew();
    while (LibraryConnections.Of(fullDbPath).Count > 0 && deadline.Elapsed < TimeSpan.FromMilliseconds(250))
    {
      SqliteConnection.ClearAllPools();
      Thread.Sleep(25);
    }

    // Remove the library SQLite database and its WAL/SHM sidecar files when unlinking is permitted;
    // on Windows, if a transient in-process handle or OS scanner prevents unlinking, wipe every
    // table/view/trigger in place, VACUUM, truncate WAL, and re-bootstrap cleanly.
    var unlinked = TryDeleteDatabaseFiles(fullDbPath);
    if (!unlinked)
    {
      WipeDatabaseInPlace(fullDbPath);
    }

    // Remove the active library's cache directory (<Cache>/library-<oldCacheKey>).
    var deletedFiles = 0;
    long deletedBytes = 0;
    if (oldLibraryCache.StartsWith(cacheRoot + Path.DirectorySeparatorChar, HostPaths.Comparison)
        && Directory.Exists(oldLibraryCache)
        && !IsReparsePoint(oldLibraryCache))
    {
      var (count, bytes, _) = ClearDirectoryContents(oldLibraryCache);
      deletedFiles += count;
      deletedBytes += bytes;
      try
      {
        Directory.Delete(oldLibraryCache, recursive: true);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
      }
    }

    // If previews lived inside the library folder, remove <Data>/thumbnails too.
    var inLibraryPreviews = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(dataFolder, ThumbnailCacheRoot.FolderName)));
    if (inLibraryPreviews.StartsWith(dataFolder + Path.DirectorySeparatorChar, HostPaths.Comparison)
        && Directory.Exists(inLibraryPreviews)
        && !IsReparsePoint(inLibraryPreviews))
    {
      var (count, bytes, _) = ClearDirectoryContents(inLibraryPreviews);
      deletedFiles += count;
      deletedBytes += bytes;
      try
      {
        Directory.Delete(inLibraryPreviews, recursive: true);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
      }
    }

    // Remove edited derivatives belonging to this database.
    var derivativesDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(LibraryFiles.Derivatives(fullDbPath)));
    if (derivativesDir.StartsWith(dataFolder + Path.DirectorySeparatorChar, HostPaths.Comparison)
        && Directory.Exists(derivativesDir)
        && !IsReparsePoint(derivativesDir))
    {
      ClearDirectoryContents(derivativesDir);
      try
      {
        Directory.Delete(derivativesDir, recursive: true);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
      }
    }

    // Re-bootstrap a brand-new empty library database and assign a fresh random cache key.
    var bootstrap = DatabaseBootstrap.Run(fullDbPath, null);
    if (!bootstrap.Ready)
    {
      throw new InvalidOperationException($"The library database could not be recreated after reset: {bootstrap.ErrorMessage}");
    }

    var newKey = LibraryHome.CacheKeyOf(fullDbPath, oldFolders.Data);
    if (string.Equals(newKey, oldCacheKey, StringComparison.Ordinal))
    {
      newKey = LibraryHome.NewCacheKey();
      using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = fullDbPath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = """
          INSERT INTO host_settings (host_id, key, value, updated_at) VALUES ($host, $key, $value, $now)
          ON CONFLICT (host_id, key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
          """;
      command.Parameters.AddWithValue("$host", LibraryHost.Id);
      command.Parameters.AddWithValue("$key", LibraryHome.CacheKeySetting);
      command.Parameters.AddWithValue("$value", System.Text.Json.JsonSerializer.Serialize(newKey));
      command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
      command.ExecuteNonQuery();
    }

    newKey = LibraryHome.ClaimCachePart(oldFolders, newKey, fullDbPath);
    var nextFolders = oldFolders with { CacheKey = newKey };
    LibraryFiles.Register(nextFolders.Data, nextFolders.LibraryCache, nextFolders.LibraryCache);
    home.UpdateFolders(nextFolders, previewsInLibrary: false);
    missingPreviews?.ResetAsked();

    return new ResetLibraryResult(oldCacheKey ?? string.Empty, newKey, deletedFiles, deletedBytes);
  }

  /// <summary>Deletes all files and subdirectories inside <paramref name="rootDir"/> without following symlinks or junctions.</summary>
  internal static (int DeletedFiles, long DeletedBytes, int FailedFiles) ClearDirectoryContents(string rootDir, int maxEntries = MaxWalkEntries)
  {
    if (!Directory.Exists(rootDir) || IsReparsePoint(rootDir))
    {
      return (0, 0, 0);
    }

    var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDir));
    var prefix = fullRoot + Path.DirectorySeparatorChar;
    var deletedFiles = 0;
    long deletedBytes = 0;
    var failedFiles = 0;
    var visited = 0;

    void ClearSubtree(string directory, bool removeDirectory)
    {
      IEnumerable<FileSystemInfo> entries;
      try
      {
        entries = new DirectoryInfo(directory).EnumerateFileSystemInfos().ToArray();
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        failedFiles++;
        return;
      }

      foreach (var entry in entries)
      {
        if (++visited > maxEntries)
        {
          throw new InvalidOperationException("Thumbnail cache wipe exceeded maximum entry limit.");
        }

        var fullEntry = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.FullName));
        if (!fullEntry.StartsWith(prefix, HostPaths.Comparison))
        {
          continue;
        }

        try
        {
          // Never traverse into symlinks or junctions.
          if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
          {
            continue;
          }

          if (entry is DirectoryInfo dir)
          {
            ClearSubtree(dir.FullName, removeDirectory: true);
          }
          else if (entry is FileInfo file)
          {
            var size = file.Length;
            file.Delete();
            deletedFiles++;
            deletedBytes += size;
          }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
          failedFiles++;
        }
      }

      if (removeDirectory)
      {
        try
        {
          if (!Directory.EnumerateFileSystemEntries(directory).Any())
          {
            Directory.Delete(directory, recursive: false);
          }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
      }
    }

    ClearSubtree(fullRoot, removeDirectory: false);
    return (deletedFiles, deletedBytes, failedFiles);
  }

  private static bool TryDeleteDatabaseFiles(string fullDbPath)
  {
    foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
    {
      var dbFile = fullDbPath + suffix;
      if (File.Exists(dbFile) && IsReparsePoint(dbFile))
      {
        throw new InvalidOperationException("Refusing to reset a symlinked database file.");
      }
    }

    for (var attempt = 0; attempt < 3; attempt++)
    {
      try
      {
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
          var dbFile = fullDbPath + suffix;
          if (File.Exists(dbFile))
          {
            File.Delete(dbFile);
          }
        }

        return true;
      }
      catch (IOException)
      {
        SqliteConnection.ClearAllPools();
        Thread.Sleep(25);
      }
    }

    return false;
  }

  /// <summary>
  /// Atomically drops every user table, view, and trigger inside <paramref name="fullDbPath"/>, resets autoincrement
  /// counters, and reapplies <see cref="LibraryMigrations.All"/> within a single transaction so concurrent readers
  /// never observe a half-dropped schema, then vacuums and truncates the WAL.
  /// </summary>
  private static void WipeDatabaseInPlace(string fullDbPath)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(fullDbPath, WriteTurnPriority.Interactive);
    SqliteConnection.ClearAllPools();
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
      DataSource = fullDbPath,
      Mode = SqliteOpenMode.ReadWrite,
      Pooling = false,
    }.ToString());
    connection.Open();
    using (var pragma = connection.CreateCommand())
    {
      pragma.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = OFF;";
      pragma.ExecuteNonQuery();
    }

    using (var transaction = connection.BeginTransaction(deferred: false))
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      var objects = new List<(string Type, string Name)>();
      command.CommandText = """
          SELECT type, name FROM sqlite_master
          WHERE type IN ('trigger', 'view', 'table')
            AND name NOT LIKE 'sqlite_%'
          ORDER BY CASE type WHEN 'trigger' THEN 0 WHEN 'view' THEN 1 ELSE 2 END, name;
          """;
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          objects.Add((reader.GetString(0), reader.GetString(1)));
        }
      }

      // Virtual tables (such as FTS5) drop their own shadow tables when dropped first; skip shadow tables already gone.
      foreach (var (type, name) in objects)
      {
        var escaped = name.Replace("\"", "\"\"", StringComparison.Ordinal);
        command.CommandText = $"DROP {type.ToUpperInvariant()} IF EXISTS \"{escaped}\";";
        try
        {
          command.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
          // Shadow table already dropped when its parent virtual table was dropped.
        }
      }

      command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'sqlite_sequence');";
      if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0)
      {
        command.CommandText = "DELETE FROM sqlite_sequence;";
        command.ExecuteNonQuery();
      }

      foreach (var migration in LibraryMigrations.All)
      {
        LibraryMigrations.ApplyOne(command, migration);
      }

      transaction.Commit();
    }

    using (var finish = connection.CreateCommand())
    {
      finish.CommandText = "PRAGMA foreign_keys = ON; VACUUM;";
      finish.ExecuteNonQuery();
      PipelineSqlite.TruncateWal(finish);
    }
  }

  private static bool IsReparsePoint(string path)
  {
    try
    {
      var attributes = File.GetAttributes(path);
      return (attributes & FileAttributes.ReparsePoint) != 0;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
    {
      return false;
    }
  }

  private static bool IsLoopbackRequest(HttpContext context) =>
      context.Connection.RemoteIpAddress is null || IPAddress.IsLoopback(context.Connection.RemoteIpAddress);

  private static void OpenFolderInOsFileManager(string folderPath)
  {
    ProcessStartInfo startInfo;
    if (OperatingSystem.IsWindows())
    {
      startInfo = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
      startInfo.ArgumentList.Add(folderPath);
    }
    else if (OperatingSystem.IsMacOS())
    {
      startInfo = new ProcessStartInfo("open") { UseShellExecute = false };
      startInfo.ArgumentList.Add(folderPath);
    }
    else
    {
      startInfo = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
      startInfo.ArgumentList.Add(folderPath);
    }

    Process.Start(startInfo)?.Dispose();
  }
}
