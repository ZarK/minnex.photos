using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;
using Tjalve.Minnex.Storage.Folders;

namespace Minnex.Photos.Sidecar;

/// <summary>How often a watched folder is looked at. Watching is off until the user turns it on for a folder.</summary>
internal static class WatchEvery
{
  public const string Live = "live";
  public const string Hourly = "hourly";
  public const string Daily = "daily";
  public const string Weekly = "weekly";

  public static TimeSpan? Period(string every) => every switch
  {
    Live => FolderWatching.LiveCheck,
    Hourly => TimeSpan.FromHours(1),
    Daily => TimeSpan.FromDays(1),
    Weekly => TimeSpan.FromDays(7),
    _ => null,
  };
}

/// <summary>A folder being watched: where it is, how often it is looked at, and what it looked like the last time.</summary>
internal sealed record WatchedFolder(string SourceFolderId, string RootPath, string Every, DateTimeOffset? CheckedAt, string? Signature);

/// <summary>
/// Finds new, changed and missing files in the folders the user chose to watch. A local folder reports its changes, and
/// is looked at once it has been quiet for a moment, and now and then, because a sync client can change files without
/// a report. A network folder rarely reports any, so it is looked at on a timer. Looking lists names, sizes and times
/// only, which never downloads a file, and a folder that looks as it did starts nothing; otherwise it is scanned as an
/// import of its own, which shows in Activity. How it looked is kept once that import has ended well; one that was
/// cancelled or failed is tried again at the next look. Nothing starts while an import runs: the folder stays due.
/// </summary>
internal sealed class FolderWatching(string databasePath, Func<string, string> scan, TimeProvider? clock = null) : IDisposable
{
  /// <summary>How long a folder must be quiet after a change before it is looked at (folder scan contract).</summary>
  public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(10);

  /// <summary>How often a folder with live watching is looked at without a report (folder scan contract).</summary>
  public static readonly TimeSpan LiveCheck = TimeSpan.FromMinutes(30);

  private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);

  private readonly TimeProvider time = clock ?? TimeProvider.System;
  private readonly Dictionary<string, FileSystemWatcher> watchers = new(StringComparer.Ordinal);
  private readonly Dictionary<string, DateTimeOffset> changedAt = new(StringComparer.Ordinal);
  private readonly Dictionary<string, (string JobId, string Signature)> scanning = new(StringComparer.Ordinal);
  private readonly SemaphoreSlim looking = new(1, 1);
  private readonly MediaFormatCatalog formats = MediaFormatCatalog.CreateDefault();
  private Timer? timer;
  private int downloading;

  /// <summary>The schema of watching: one row per watched folder.</summary>
  public static LibrarySchemaPart SchemaPart { get; } = new("folder-watching", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS folder_watches (
            source_folder_id TEXT PRIMARY KEY REFERENCES source_folders(id),
            every TEXT NOT NULL CHECK (every IN ('live', 'hourly', 'daily', 'weekly')),
            checked_at TEXT,
            signature TEXT
    ) WITHOUT ROWID;
    """,
  });

  public void Start()
  {
    timer = new Timer(_ => _ = LookAsync(), null, TimeSpan.FromSeconds(2), Tick);
  }

  /// <summary>Stops active filesystem watchers and clears pending scan state after a library reset.</summary>
  public async Task ResetAsync()
  {
    await looking.WaitAsync().ConfigureAwait(false);
    try
    {
      foreach (var watcher in watchers.Values)
      {
        watcher.Dispose();
      }

      watchers.Clear();
      changedAt.Clear();
      scanning.Clear();
    }
    finally
    {
      looking.Release();
    }
  }

  /// <summary>Takes the folder's download, unless one runs.</summary>
  public bool BeginDownload() => Interlocked.CompareExchange(ref downloading, 1, 0) == 0;

  public void EndDownload() => Volatile.Write(ref downloading, 0);

  /// <summary>Turns watching on with how often, or off with null.</summary>
  public void Set(string sourceFolderId, string? every)
  {
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = every is null
          ? "DELETE FROM folder_watches WHERE source_folder_id = $id;"
          : "INSERT INTO folder_watches (source_folder_id, every) VALUES ($id, $every) ON CONFLICT (source_folder_id) DO UPDATE SET every = excluded.every;";
      command.Parameters.AddWithValue("$id", sourceFolderId);
      command.Parameters.AddWithValue("$every", (object?)every ?? DBNull.Value);
      command.ExecuteNonQuery();
    }

    lock (watchers)
    {
      changedAt.Remove(sourceFolderId);
    }
  }

  /// <summary>Whether a change was reported that has not been looked at.</summary>
  public bool HasChanges(string sourceFolderId)
  {
    lock (watchers)
    {
      return changedAt.ContainsKey(sourceFolderId);
    }
  }

  /// <summary>Files came in: the folder is scanned now if it can be, whether it is watched or not; a watched one stays due until it was.</summary>
  public void ScanSoon(string sourceFolderId, string root)
  {
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "UPDATE folder_watches SET checked_at = NULL, signature = NULL WHERE source_folder_id = $id;";
      command.Parameters.AddWithValue("$id", sourceFolderId);
      if (command.ExecuteNonQuery() > 0 || AnImportRuns())
      {
        return;
      }
    }

    scan(root);
  }

  /// <summary>
  /// What reading the folder would download, by provider, and the files. Listing downloads nothing; the app asks before
  /// anything is read.
  /// </summary>
  public async Task<(ImportPlan Plan, long Bytes, IReadOnlyList<string> OnlineOnly)> PlanAsync(string root)
  {
    var listing = await ListAsync(root).ConfigureAwait(false);
    var scanned = await FolderScanner.ScanAsync(listing, JournalFile.Empty(root)).ConfigureAwait(false);
    var files = listing.Files.Where(file => file.OnlineOnly && formats.Classify(Path.GetFileName(file.Path)) is not null).ToArray();
    return (ImportPlanner.Plan(scanned), files.Sum(file => file.Size), files.Select(file => Path.Combine(root, file.Path)).ToArray());
  }

  internal readonly record struct MountEntry(string MountPoint, DriveType DriveType, string? FileSystemType);

  private static readonly HashSet<string> NetworkFileSystems = new(StringComparer.OrdinalIgnoreCase)
  {
    "cifs",
    "smb",
    "smb2",
    "smb3",
    "smbfs",
    "nfs",
    "nfs4",
    "afpfs",
    "webdav",
    "davfs",
    "davfs2",
    "sshfs",
    "fuse.sshfs",
    "rclone",
    "fuse.rclone",
    "glusterfs",
    "fuse.glusterfs",
    "ceph",
    "fuse.ceph",
    "ncpfs",
    "smbnetfs",
    "fuse.smbnetfs",
    "gvfsd-fuse",
    "fuse.gvfsd-fuse",
    "autofs",
  };

  /// <summary>Whether a folder reports its changes: a folder on a network drive, share or mount does not, reliably.</summary>
  public static bool CanWatchLive(string rootPath)
  {
    if (string.IsNullOrWhiteSpace(rootPath)
        || rootPath.StartsWith(@"\\", StringComparison.Ordinal)
        || rootPath.StartsWith("//", StringComparison.Ordinal))
    {
      return false;
    }

    try
    {
      var full = Path.GetFullPath(rootPath);
      if (OperatingSystem.IsLinux())
      {
        try
        {
          if (File.Exists("/proc/self/mountinfo"))
          {
            var linuxResult = CanWatchLiveFromLinuxMountInfo(full, File.ReadAllText("/proc/self/mountinfo"));
            if (linuxResult is not null)
            {
              return linuxResult.Value;
            }
          }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
          // Fall back to DriveInfo inspection below when mountinfo cannot be read.
        }
      }

      return CanWatchLiveFromDrives(full);
    }
    catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
    {
      return false;
    }
  }

  private static bool CanWatchLiveFromDrives(string fullPath)
  {
    var mounts = new List<MountEntry>();
    foreach (var drive in DriveInfo.GetDrives())
    {
      string? format = null;
      if (!OperatingSystem.IsWindows())
      {
        try
        {
          format = drive.DriveFormat;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DriveNotFoundException)
        {
          format = null;
        }
      }

      mounts.Add(new MountEntry(drive.Name, drive.DriveType, format));
    }

    return CanWatchLiveFromMounts(fullPath, mounts, HostPaths.Comparison);
  }

  internal static bool IsNetworkFileSystem(string? fileSystemType) =>
      !string.IsNullOrWhiteSpace(fileSystemType) && NetworkFileSystems.Contains(fileSystemType.Trim());

  internal static bool? CanWatchLiveFromLinuxMountInfo(string fullPath, string mountInfoText)
  {
    var mounts = new List<MountEntry>();
    foreach (var rawLine in mountInfoText.Split('\n', StringSplitOptions.RemoveEmptyEntries))
    {
      var line = rawLine.TrimEnd('\r');
      var separator = line.IndexOf(" - ", StringComparison.Ordinal);
      if (separator < 0)
      {
        continue;
      }

      var left = line[..separator].Split(' ', StringSplitOptions.RemoveEmptyEntries);
      var right = line[(separator + 3)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
      if (left.Length < 5 || right.Length < 1)
      {
        continue;
      }

      var mountPoint = UnescapeMountInfoPath(left[4]);
      var fsType = right[0];
      mounts.Add(new MountEntry(mountPoint, IsNetworkFileSystem(fsType) ? DriveType.Network : DriveType.Fixed, fsType));
    }

    if (mounts.Count == 0)
    {
      return null;
    }

    return CanWatchLiveFromMounts(fullPath, mounts, StringComparison.Ordinal);
  }

  internal static bool CanWatchLiveFromMounts(string fullPath, IEnumerable<MountEntry> mounts, StringComparison comparison)
  {
    MountEntry? best = null;
    var bestLength = -1;
    foreach (var mount in mounts)
    {
      if (MountMatches(fullPath, mount.MountPoint, comparison) && mount.MountPoint.Length >= bestLength)
      {
        best = mount;
        bestLength = mount.MountPoint.Length;
      }
    }

    return best is { } matched
        && matched.DriveType != DriveType.Network
        && !IsNetworkFileSystem(matched.FileSystemType);
  }

  private static bool MountMatches(string fullPath, string mountPoint, StringComparison comparison)
  {
    if (string.IsNullOrEmpty(mountPoint))
    {
      return false;
    }

    if (mountPoint == "/" || mountPoint.EndsWith('/') || mountPoint.EndsWith('\\'))
    {
      return fullPath.StartsWith(mountPoint, comparison);
    }

    if (!fullPath.StartsWith(mountPoint, comparison))
    {
      return false;
    }

    return fullPath.Length == mountPoint.Length
        || fullPath[mountPoint.Length] == '/'
        || fullPath[mountPoint.Length] == '\\';
  }

  private static string UnescapeMountInfoPath(string raw)
  {
    if (!raw.Contains('\\', StringComparison.Ordinal))
    {
      return raw;
    }

    var builder = new StringBuilder(raw.Length);
    for (var i = 0; i < raw.Length; i++)
    {
      if (raw[i] == '\\' && i + 3 < raw.Length
          && raw[i + 1] is >= '0' and <= '7'
          && raw[i + 2] is >= '0' and <= '7'
          && raw[i + 3] is >= '0' and <= '7')
      {
        var code = ((raw[i + 1] - '0') << 6) | ((raw[i + 2] - '0') << 3) | (raw[i + 3] - '0');
        builder.Append((char)code);
        i += 3;
      }
      else
      {
        builder.Append(raw[i]);
      }
    }

    return builder.ToString();
  }

  /// <summary>The watch of each watched folder that is on this computer now.</summary>
  public IReadOnlyList<WatchedFolder> List()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var locations = SourceFolders.ListLocations(connection, LibraryHost.Id);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT source_folder_id, every, checked_at, signature FROM folder_watches;";
    using var reader = command.ExecuteReader();
    var watches = new List<WatchedFolder>();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      if (locations.GetValueOrDefault(id) is { } location && SourceFolders.ConnectionOf(location) == SourceFolderConnection.Connected)
      {
        watches.Add(new WatchedFolder(
            id,
            location.RootPath,
            reader.GetString(1),
            reader.IsDBNull(2) ? null : DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
            reader.IsDBNull(3) ? null : reader.GetString(3)));
      }
    }

    return watches;
  }

  /// <summary>One round: what changed or is due is looked at, one folder after another.</summary>
  public async Task LookAsync()
  {
    if (!await looking.WaitAsync(0).ConfigureAwait(false))
    {
      return;
    }

    try
    {
      KeepWhatEndedWell();
      var watches = List();
      KeepWatchers(watches);
      var now = time.GetUtcNow();
      foreach (var watch in watches.Where(watch => IsDue(watch, now)))
      {
        if (AnImportRuns())
        {
          break;
        }

        var seen = time.GetUtcNow();
        var signature = await SignatureAsync(watch.RootPath).ConfigureAwait(false);
        if (signature is null)
        {
          // Not to be listed now: it is looked at again after its time, not at every round.
          Checked(watch.SourceFolderId, seen, null);
        }
        else if (signature == watch.Signature)
        {
          Checked(watch.SourceFolderId, seen, signature);
        }
        else
        {
          scanning[watch.SourceFolderId] = (scan(watch.RootPath), signature);
          Checked(watch.SourceFolderId, seen, null);
        }
      }
    }
    catch (SqliteException ex)
    {
      Console.Error.WriteLine($"Watched folders could not be read now: {ex.Message}");
    }
    finally
    {
      looking.Release();
    }
  }

  /// <summary>Keeps how a folder looked once its scan has ended well; a scan that did not leaves the folder to be scanned again.</summary>
  private void KeepWhatEndedWell()
  {
    foreach (var (id, (jobId, signature)) in scanning.ToArray())
    {
      switch (JobState(jobId))
      {
        case "completed" or "completed_with_errors":
          scanning.Remove(id);
          SaveSignature(id, signature);
          break;
        case "failed" or "cancelled" or null:
          scanning.Remove(id);
          break;
      }
    }
  }

  private string? JobState(string jobId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT state FROM jobs WHERE id = $id;";
    command.Parameters.AddWithValue("$id", jobId);
    return command.ExecuteScalar() as string;
  }

  private bool AnImportRuns()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM jobs WHERE type = 'import' AND state IN ('creating', 'pending', 'running', 'paused', 'resuming', 'cancelling'));";
    return (long)command.ExecuteScalar()! != 0;
  }

  private bool IsDue(WatchedFolder watch, DateTimeOffset now)
  {
    lock (watchers)
    {
      // A folder that never rests, such as one with a log in it, still gets its look now and then.
      if (watch.Every == WatchEvery.Live && changedAt.TryGetValue(watch.SourceFolderId, out var changed) && now - changed >= Quiet)
      {
        return true;
      }
    }

    return watch.CheckedAt is not { } last || now - last >= WatchEvery.Period(watch.Every);
  }

  private void Checked(string sourceFolderId, DateTimeOffset seen, string? signature)
  {
    using (var connection = PipelineSqlite.OpenReadWrite(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "UPDATE folder_watches SET checked_at = $now, signature = COALESCE($signature, signature) WHERE source_folder_id = $id;";
      command.Parameters.AddWithValue("$now", seen.ToString("O", CultureInfo.InvariantCulture));
      command.Parameters.AddWithValue("$signature", (object?)signature ?? DBNull.Value);
      command.Parameters.AddWithValue("$id", sourceFolderId);
      command.ExecuteNonQuery();
    }

    lock (watchers)
    {
      // A change reported while the folder was listed is for the next look.
      if (changedAt.TryGetValue(sourceFolderId, out var changed) && changed <= seen)
      {
        changedAt.Remove(sourceFolderId);
      }
    }
  }

  private void SaveSignature(string sourceFolderId, string signature)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "UPDATE folder_watches SET signature = $signature WHERE source_folder_id = $id;";
    command.Parameters.AddWithValue("$signature", signature);
    command.Parameters.AddWithValue("$id", sourceFolderId);
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// A hash of the path, size, time and place of every photo and video a scan would look at and of every file beside one
  /// that the metadata reader takes values from (the companion files of the format catalog, plists, and the record files
  /// of catalogues), in the folders a scan walks: Picasa's originals in, previews and Minnex's own folders out (what the
  /// engine writes itself is no change). Null when the folder cannot be listed now.
  /// </summary>
  private async Task<string?> SignatureAsync(string root)
  {
    try
    {
      var listing = await ListAsync(root).ConfigureAwait(false);
      var rootName = CatalogueReaders.FolderName(root, string.Empty);
      using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
      foreach (var file in listing.Files.Where(file =>
          formats.Classify(Path.GetFileName(file.Path)) is not null
          || file.Path.EndsWith(".plist", StringComparison.OrdinalIgnoreCase)
          || CatalogueReaders.IsRecordFile(file.Path, rootName)))
      {
        hash.AppendData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{file.Path}\n{file.Size}\n{file.ModifiedMs}\n{file.OnlineOnly}\n")));
      }

      return Convert.ToHexString(hash.GetHashAndReset());
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FolderListingException)
    {
      Console.Error.WriteLine($"A watched folder could not be listed now: {ex.Message}");
      return null;
    }
  }

  /// <summary>
  /// Lists a watched folder as a scan walks it: hidden files and folders out (a leading dot, or the hidden or system
  /// attribute), previews and Minnex's own folders out, and Picasa's originals in. The lister leaves Picasa's originals
  /// out as hidden folders; each is listed by itself, by the same rules, and joined in at its place.
  /// </summary>
  private static async Task<Tjalve.Minnex.Storage.Folders.FolderListing> ListAsync(string root)
  {
    var listing = await FolderLister.ListAsync(root, ListingOf(root)).ConfigureAwait(false);
    var originals = listing.SkippedFolders
        .Where(folder => DiscoveryFolderRules.ReadAlthoughHidden(Path.GetFileName(folder))
            && !listing.Warnings.Any(warning => string.Equals(warning.Path, folder, StringComparison.Ordinal))
            && MinnexFolders.Holding(Under(root, folder)) is null)
        .ToArray();
    foreach (var folder in originals)
    {
      listing.SkippedFolders.Remove(folder);
      try
      {
        Join(listing, folder, await ListAsync(Under(root, folder)).ConfigureAwait(false));
      }
      catch (FolderListingException ex)
      {
        listing.UnlistedFolders.Add(new UnlistedFolder(folder, ex.Message, ex.Code == "missing"));
        listing.Warnings.Add(new ListingWarning("folder-not-listed", folder, "A folder could not be listed; nothing below it was checked."));
      }
    }

    return listing;
  }

  /// <summary>The previews and Minnex's own folders are not listed; the lister leaves hidden files and folders out.</summary>
  private static ListFolderOptions ListingOf(string root)
  {
    var rootName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    return new()
    {
      Ignore = (path, isFolder) =>
      {
        if (MinnexFolders.Holding(Path.Combine(root, path)) is not null)
        {
          return true;
        }

        if (!isFolder)
        {
          return false;
        }

        var normalized = path.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        var name = slash >= 0 ? normalized[(slash + 1)..] : normalized;
        if (DiscoveryFolderRules.IsPreviewStore(name))
        {
          return true;
        }

        string parentName;
        if (slash > 0)
        {
          var parentPath = normalized[..slash];
          var prevSlash = parentPath.LastIndexOf('/');
          parentName = prevSlash >= 0 ? parentPath[(prevSlash + 1)..] : parentPath;
        }
        else
        {
          parentName = rootName;
        }

        return DiscoveryFolderRules.IsPreviewStoreIn(parentName, name);
      },
    };
  }

  /// <summary>Adds the listing of a folder below the root, at its relative path, to the root's listing.</summary>
  private static void Join(Tjalve.Minnex.Storage.Folders.FolderListing listing, string folder, Tjalve.Minnex.Storage.Folders.FolderListing inner)
  {
    string At(string path) => path.Length == 0 ? folder : $"{folder}/{path}";
    listing.ListedFolders.AddRange(inner.ListedFolders.Select(At));
    listing.Files.AddRange(inner.Files.Select(file => file with { Path = At(file.Path) }));
    listing.UnlistedFolders.AddRange(inner.UnlistedFolders.Select(unlisted => unlisted with { Path = At(unlisted.Path) }));
    listing.SkippedFolders.AddRange(inner.SkippedFolders.Select(At));
    listing.SkippedFiles.AddRange(inner.SkippedFiles.Select(At));
    listing.Links.AddRange(inner.Links.Select(At));
    listing.Warnings.AddRange(inner.Warnings.Select(warning => warning with { Path = At(warning.Path) }));
  }

  private static string Under(string root, string relativePath) => Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));

  internal int ActiveWatcherCount
  {
    get
    {
      lock (watchers)
      {
        return watchers.Count;
      }
    }
  }

  internal void KeepWatchers(IReadOnlyList<WatchedFolder> watches)
  {
    var live = watches
        .Where(watch => watch.Every == WatchEvery.Live && CanWatchLive(watch.RootPath))
        .ToDictionary(watch => watch.SourceFolderId, StringComparer.Ordinal);
    lock (watchers)
    {
      foreach (var id in watchers.Keys.Where(id => !live.ContainsKey(id)).ToArray())
      {
        watchers.Remove(id, out var gone);
        gone?.Dispose();
      }

      foreach (var (id, watch) in live.Where(pair => !watchers.ContainsKey(pair.Key)))
      {
        FileSystemWatcher? watcher = null;
        try
        {
          watcher = new FileSystemWatcher(watch.RootPath) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes };
          void Changed(object? sender, EventArgs e)
          {
            if (e is FileSystemEventArgs { FullPath: { } path } && MinnexFolders.Holding(path) is not null)
            {
              return;
            }

            lock (watchers)
            {
              changedAt[id] = time.GetUtcNow();
            }
          }

          watcher.Created += Changed;
          watcher.Changed += Changed;
          watcher.Deleted += Changed;
          watcher.Renamed += Changed;
          // Too many changes at once: what they were is lost, so the folder is looked at.
          watcher.Error += Changed;
          watcher.EnableRaisingEvents = true;
          watchers[id] = watcher;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or PlatformNotSupportedException)
        {
          watcher?.Dispose();
          Console.Error.WriteLine($"A watched folder could not be watched now: {ex.Message}");
        }
      }
    }
  }

  public void Dispose()
  {
    timer?.Dispose();
    lock (watchers)
    {
      foreach (var watcher in watchers.Values)
      {
        watcher.Dispose();
      }

      watchers.Clear();
    }
  }
}
