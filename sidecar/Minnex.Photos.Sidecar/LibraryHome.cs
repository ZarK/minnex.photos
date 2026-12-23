using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Tjalve.Minnex.Storage;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The engine's start in its folders: where the previews of the library are (its part of the cache folder, or the
/// library folder when the user keeps them there), moving them and the facets view to that place once, the folders the
/// photo scans leave out, and the warnings about folders that a sync client copies or that are on a network share.
/// </summary>
public sealed class LibraryHome
{
  private readonly object gate = new();
  private LibraryFolders folders;
  private bool previewsInLibrary;
  private IReadOnlyList<LocationWarning>? warnings;

  private LibraryHome(LibraryFolders folders, bool previewsInLibrary, IReadOnlyList<string> moves)
  {
    this.folders = folders;
    this.previewsInLibrary = previewsInLibrary;
    Moves = moves;
  }

  public LibraryFolders Folders
  {
    get
    {
      lock (gate)
      {
        return folders;
      }
    }
  }

  /// <summary>Whether the previews are in the library folder in this run (the setting as it was when the engine started).</summary>
  public bool PreviewsInLibrary
  {
    get
    {
      lock (gate)
      {
        return previewsInLibrary;
      }
    }
  }

  /// <summary>The folder the previews and display images are stored relative to.</summary>
  public string FilesFolder
  {
    get
    {
      lock (gate)
      {
        return previewsInLibrary ? folders.Data : folders.LibraryCache;
      }
    }
  }

  /// <summary>Updates the active folders and preview location after an in-process library reset.</summary>
  public void UpdateFolders(LibraryFolders next, bool previewsInLibrary)
  {
    ArgumentNullException.ThrowIfNull(next);
    lock (gate)
    {
      folders = next;
      this.previewsInLibrary = previewsInLibrary;
    }
  }

  /// <summary>What the start moved to its place, as lines for the output.</summary>
  public IReadOnlyList<string> Moves { get; }

  /// <summary>
  /// Settles the library's files at the start: reads whether the user keeps the previews in the library folder, moves
  /// the previews and the facets view from where an earlier run kept them, registers the files and cache folders for
  /// the library database, marks the cache folder, and names the folders the scans leave out.
  /// </summary>
  public static LibraryHome Start(LibraryFolders folders, string? databasePath)
  {
    ArgumentNullException.ThrowIfNull(folders);
    var moves = new List<string>();
    var key = CacheKeyOf(databasePath, folders.Data);
    if (databasePath is not null)
    {
      key = ClaimCachePart(folders, key, databasePath, moves);
    }

    folders = folders with { CacheKey = key };
    var inLibrary = databasePath is not null && ReadPreviewsInLibrary(databasePath);
    var files = inLibrary ? folders.Data : folders.LibraryCache;
    var other = inLibrary ? folders.LibraryCache : folders.Data;
    if (databasePath is not null)
    {
      // Without a database the setting is not known, so the previews stay where they are.
      MoveFolder(Path.Combine(other, ThumbnailCacheRoot.FolderName), Path.Combine(files, ThumbnailCacheRoot.FolderName), "previews", moves);
      // The facets view was beside the database before it was in the cache folder.
      var name = Path.GetFileName(ViewName(databasePath));
      foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
      {
        MoveFile(Path.Combine(folders.Data, name + suffix), Path.Combine(folders.LibraryCache, name + suffix), "facets view", moves);
      }
    }

    LibraryFiles.Register(folders.Data, files, folders.LibraryCache);
    try
    {
      MinnexStorage.MarkCacheFolder(folders.Paths.Cache);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      moves.Add($"The cache folder {folders.Paths.Cache} could not be marked as a cache: {ex.Message}");
    }

    MinnexFolders.Skip(SkippedFolders(folders));
    return new LibraryHome(folders, inLibrary, moves);
  }

  /// <summary>
  /// The folders that a photo scan leaves out: the Minnex folder (~/Minnex, and MINNEX_HOME in a test run) with every app's
  /// data, and the cache, log, state, pack, app record and archive folders, and the engine's own models and maps.
  /// </summary>
  public static IReadOnlyList<string> SkippedFolders(LibraryFolders folders)
  {
    var env = MinnexStorage.CurrentEnvironment();
    var home = MinnexStorage.CurrentHome();
    var skipped = new List<string>
    {
      Path.Combine(home, "Minnex"),
      folders.Data,
      folders.Paths.Cache,
      folders.Paths.Logs,
      folders.Paths.State,
      folders.Paths.Packs,
      folders.Paths.Apps,
      folders.Paths.Archive,
      AppDataFolder.Path,
    };
    try
    {
      skipped.Add(MinnexStorage.MinnexRoot(MinnexStorage.CurrentPlatform, env, home));
    }
    catch (MinnexPathsException)
    {
      // MINNEX_HOME that is not a full path stops the engine before this.
    }

    return skipped;
  }

  /// <summary>
  /// The warnings about the folders of Minnex Photos that are not plain local folders: a sync client copies them, or they
  /// are on a network share, a removable drive or in an app package. Counted once, in the background; null until then.
  /// </summary>
  public IReadOnlyList<LocationWarning>? Warnings
  {
    get
    {
      lock (gate)
      {
        return warnings;
      }
    }
  }

  /// <summary>Finds the location warnings and prints each one.</summary>
  public Task CheckLocationsAsync() => Task.Run(() =>
  {
    IReadOnlyList<LocationWarning> found;
    try
    {
      var paths = new Dictionary<string, string>(MinnexStorage.CheckedFolders(Folders.Paths), StringComparer.Ordinal);
      found = MinnexStorage.LocationWarnings(paths, new DescribeLocationOptions
      {
        Platform = MinnexStorage.CurrentPlatform,
        Env = MinnexStorage.CurrentEnvironment(),
        Home = MinnexStorage.CurrentHome(),
      });
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MinnexPathsException)
    {
      Console.Error.WriteLine($"Where the folders of Minnex Photos are could not be checked: {ex.Message}");
      found = Array.Empty<LocationWarning>();
    }

    foreach (var warning in found)
    {
      Console.Error.WriteLine(warning.Text);
    }

    lock (gate)
    {
      warnings = found;
    }
  });

  /// <summary>The folders of the library, live database and thumbnail cache sizes, and where its previews are, for Settings.</summary>
  public object Describe(string? databasePath)
  {
    var currentFolders = Folders;
    var currentFilesFolder = FilesFolder;
    var currentInLibrary = PreviewsInLibrary;
    var previewsPath = Path.Combine(currentFilesFolder, ThumbnailCacheRoot.FolderName);
    var setting = databasePath is not null && ReadPreviewsInLibrary(databasePath);
    var databaseBytes = LibraryStorageMaintenance.MeasureDatabaseBytes(databasePath);
    var cacheMeasure = LibraryStorageMaintenance.MeasureDirectory(previewsPath);
    return new
    {
      library = currentFolders.Data,
      source = currentFolders.Source.ContractName(),
      cache = currentFolders.LibraryCache,
      cacheKey = currentFolders.CacheKey,
      previews = previewsPath,
      previewsInLibrary = currentInLibrary,
      previewsInLibraryNextStart = setting,
      databaseBytes,
      thumbnailCacheBytes = cacheMeasure.Bytes,
      thumbnailCacheFiles = cacheMeasure.Files,
      canOpenFolder = true,
      logs = currentFolders.Paths.Logs,
      mcpCommand = EngineLaunch.PreferredMcpCommand(),
      warningsChecked = Warnings is not null,
      warnings = (Warnings ?? Array.Empty<LocationWarning>()).Select(warning => new
      {
        key = warning.Key,
        path = warning.Path,
        kind = warning.Location.Kind.ToString().ToLowerInvariant(),
        provider = warning.Location.Provider,
        text = warning.Text,
      }),
    };
  }

  /// <summary>Whether this computer keeps the previews of the library in the library folder (a setting of this host).</summary>
  public static bool ReadPreviewsInLibrary(string databasePath)
  {
    try
    {
      using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
      {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadOnly,
        Pooling = false,
      }.ToString());
      connection.Open();
      return IntentSettings.HostValue(connection, LibraryHost.Id, IntentSettings.PreviewsInLibrary) is { } value
          && value.GetValueKind() == JsonValueKind.True;
    }
    catch (SqliteException)
    {
      // A new library has no settings yet.
      return false;
    }
  }

  /// <summary>The setting of this host that keeps the 16 hex of the library's part of the cache folder.</summary>
  public const string CacheKeySetting = "files.cacheKey";

  /// <summary>Generates a fresh random 16-hex identifier for a library cache directory.</summary>
  public static string NewCacheKey() =>
      Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));

  /// <summary>Whether <paramref name="value"/> is a valid 16-character lowercase hexadecimal cache key.</summary>
  public static bool IsValidCacheKey(string? value) =>
      value is { Length: 16 } && value.All(char.IsAsciiHexDigitLower);

  /// <summary>
  /// The 16 hex of the library's part of the cache folder on this computer: the ones the library keeps in
  /// <c>host_settings</c>, or a fresh random 16-hex identifier generated and stored once for a new database so a
  /// recreated library at the same path never inherits an old cache folder. A library without a database yet, or one
  /// whose <c>host_settings</c> table cannot be opened, falls back to the folder path hash.
  /// </summary>
  public static string CacheKeyOf(string? databasePath, string dataFolder)
  {
    var fromFolder = LibraryFolders.LibraryKey(dataFolder);
    if (databasePath is null)
    {
      return fromFolder;
    }

    try
    {
      using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT value FROM host_settings WHERE host_id = $host AND key = $key;";
      command.Parameters.AddWithValue("$host", LibraryHost.Id);
      command.Parameters.AddWithValue("$key", CacheKeySetting);
      if (command.ExecuteScalar() is string stored
          && JsonSerializer.Deserialize<string>(stored) is { } kept
          && IsValidCacheKey(kept))
      {
        return kept;
      }

      var fresh = NewCacheKey();
      command.CommandText = """
          INSERT INTO host_settings (host_id, key, value, updated_at) VALUES ($host, $key, $value, $now)
          ON CONFLICT (host_id, key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
          """;
      command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(fresh));
      command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
      command.ExecuteNonQuery();
      return fresh;
    }
    catch (Exception ex) when (ex is SqliteException or JsonException)
    {
      return fromFolder;
    }
  }

  /// <summary>The file in a library's part of the cache folder that names the library folder and cache key it belongs to.</summary>
  public const string OwnerFileName = "library-folder.txt";

  /// <summary>The owning library folder and optional 16-hex cache key recorded in <see cref="OwnerFileName"/>.</summary>
  public sealed record CacheOwnerRecord(string Folder, string? CacheKey);

  /// <summary>
  /// The part of the cache folder this library uses: the one its key names, unless another library folder that still
  /// holds a library uses it. That is a copy of this library (or this one is the copy): the two must not share
  /// previews, since an undo or a clean-up in one would delete the other's, and must not share a facets view. The copy
  /// then takes a part of its own, keeps its key, and makes its previews again. A part whose library folder holds no
  /// library any more belongs to the library that was moved from there, so a moved library keeps its previews.
  /// </summary>
  public static string ClaimCachePart(LibraryFolders folders, string key, string databasePath, List<string>? moves = null)
  {
    ArgumentNullException.ThrowIfNull(folders);
    var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folders.Data));
    var candidates = new List<string> { key };
    for (var i = 0; i < 8; i++)
    {
      candidates.Add(NewCacheKey());
    }

    string? other = null;
    foreach (var candidate in candidates)
    {
      var part = Path.Combine(folders.Paths.Cache, $"library-{candidate}");
      var ownerRecord = ReadOwnerRecord(part);
      var owner = ownerRecord?.Folder;
      var mine = owner is not null && string.Equals(owner, data, HostPaths.Comparison);
      if (owner is not null && !mine && HoldsLibrary(owner, databasePath))
      {
        other ??= owner;
        continue;
      }

      try
      {
        if (!mine || !string.Equals(ownerRecord?.CacheKey, candidate, StringComparison.Ordinal))
        {
          Directory.CreateDirectory(part);
          File.WriteAllText(Path.Combine(part, OwnerFileName), data + Environment.NewLine + candidate + Environment.NewLine);
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        moves?.Add($"The cache folder {part} could not record its library folder: {ex.Message}");
      }

      if (candidate != key)
      {
        StoreCacheKey(databasePath, candidate);
        moves?.Add($"The library in {other} uses the cache folder of this library, which is a copy of it; this library makes its previews again in {part}.");
      }

      return candidate;
    }

    return key;
  }

  /// <summary>Reads the owning library folder and cache key recorded in <c>library-folder.txt</c>, or null if missing or invalid.</summary>
  public static CacheOwnerRecord? ReadOwnerRecord(string part)
  {
    try
    {
      var file = Path.Combine(part, OwnerFileName);
      var info = new FileInfo(file);
      if (!info.Exists || info.LinkTarget is not null)
      {
        return null;
      }

      var lines = File.ReadAllLines(file)
          .Select(line => line.Trim())
          .Where(line => line.Length > 0)
          .ToArray();
      if (lines.Length == 0)
      {
        return null;
      }

      var rawOwner = lines[0];
      if (rawOwner.Contains('\0')
          || !Path.IsPathFullyQualified(rawOwner)
          || rawOwner.Split(['/', '\\']).Contains("..", StringComparer.Ordinal))
      {
        return null;
      }

      var normalizedOwner = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawOwner));
      var recordedKey = lines.Length >= 2 && IsValidCacheKey(lines[1]) ? lines[1] : null;
      return new CacheOwnerRecord(normalizedOwner, recordedKey);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
    {
      return null;
    }
  }

  /// <summary>Runs the orphaned thumbnail cache sweep in the background without delaying startup.</summary>
  public Task<IReadOnlyList<string>> SweepOrphanedCachesAsync(CancellationToken cancellationToken = default) =>
      Task.Run(() => SweepOrphanedCaches(Folders, cancellationToken), cancellationToken);

  /// <summary>
  /// Deletes any sibling <c>&lt;Cache&gt;/library-&lt;16hex&gt;</c> directory whose <c>library-folder.txt</c> points to
  /// a library folder that either no longer holds a library database or holds a library database with a different
  /// stored <c>files.cacheKey</c>. Never touches the active library's cache, locked live libraries, symlinks/junctions,
  /// missing drive roots, <c>text-vectors</c>, <c>geodata-index</c>, <c>State</c>, or <c>Packs</c>.
  /// </summary>
  public static IReadOnlyList<string> SweepOrphanedCaches(LibraryFolders folders, CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(folders);
    var deleted = new List<string>();
    var cacheRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folders.Paths.Cache));
    if (!Directory.Exists(cacheRoot))
    {
      return deleted;
    }

    var currentCache = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folders.LibraryCache));
    IEnumerable<string> candidates;
    try
    {
      candidates = Directory.EnumerateDirectories(cacheRoot, "library-*");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return deleted;
    }

    foreach (var candidate in candidates)
    {
      if (cancellationToken.IsCancellationRequested)
      {
        break;
      }

      string fullPart;
      try
      {
        fullPart = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
      }
      catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
      {
        continue;
      }

      if (!fullPart.StartsWith(cacheRoot + Path.DirectorySeparatorChar, HostPaths.Comparison))
      {
        continue;
      }

      if (string.Equals(fullPart, currentCache, HostPaths.Comparison))
      {
        continue;
      }

      var folderName = Path.GetFileName(fullPart);
      if (!folderName.StartsWith("library-", StringComparison.Ordinal))
      {
        continue;
      }

      var folderKey = folderName["library-".Length..];
      if (!IsValidCacheKey(folderKey))
      {
        continue;
      }

      try
      {
        var dirInfo = new DirectoryInfo(fullPart);
        if (!dirInfo.Exists || dirInfo.LinkTarget is not null || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
          continue;
        }
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        continue;
      }

      var owner = ReadOwnerRecord(fullPart);
      if (owner is null)
      {
        continue;
      }

      if (owner.CacheKey is not null && !string.Equals(owner.CacheKey, folderKey, StringComparison.Ordinal))
      {
        continue;
      }

      var volumeRoot = Path.GetPathRoot(owner.Folder);
      if (string.IsNullOrEmpty(volumeRoot) || !Directory.Exists(volumeRoot))
      {
        continue;
      }

      if (IsOwnerLocked(owner.Folder, folders.Paths.State))
      {
        continue;
      }

      if (!IsOrphanedCacheOwner(owner.Folder, folderKey))
      {
        continue;
      }

      if (IsOwnerLocked(owner.Folder, folders.Paths.State))
      {
        continue;
      }

      try
      {
        Directory.Delete(fullPart, recursive: true);
        deleted.Add(fullPart);
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
      {
        // A file held open by another process is left for the next start.
      }
    }

    return deleted;
  }

  private static bool IsOwnerLocked(string ownerFolder, string stateFolder)
  {
    var file = MinnexStorage.AppLockPath(LibraryLocation.AppId, ownerFolder, stateFolder);
    if (!File.Exists(file))
    {
      return false;
    }

    try
    {
      var node = JsonNode.Parse(File.ReadAllText(file));
      if (node?["pid"] is not JsonValue pidVal || pidVal.GetValueKind() != JsonValueKind.Number)
      {
        return DateTime.UtcNow - File.GetLastWriteTimeUtc(file) <= TimeSpan.FromMinutes(1);
      }

      var pid = pidVal.GetValue<int>();
      var hostname = node["hostname"]?.GetValue<string>() ?? string.Empty;
      var startedAt = node["startedAt"]?.GetValue<string>();
      if (!string.IsNullOrEmpty(hostname) && !string.Equals(hostname, System.Net.Dns.GetHostName(), StringComparison.Ordinal))
      {
        return true;
      }

      if (DateTimeOffset.TryParse(startedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var started))
      {
        var boot = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        if (started < boot - TimeSpan.FromSeconds(10))
        {
          return false;
        }
      }

      return MinnexStorage.ProcessCanHaveWritten(pid, startedAt);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
    {
      try
      {
        return DateTime.UtcNow - File.GetLastWriteTimeUtc(file) <= TimeSpan.FromMinutes(1);
      }
      catch
      {
        return false;
      }
    }
  }

  private static bool IsOrphanedCacheOwner(string ownerFolder, string folderKey)
  {
    if (!LibraryLocation.HasLibraryDatabase(ownerFolder))
    {
      return true;
    }

    var databaseFiles = FindLibraryDatabases(ownerFolder);
    if (databaseFiles.Length == 0)
    {
      return true;
    }

    var sawDifferentKey = false;
    foreach (var dbFile in databaseFiles)
    {
      var (status, storedKey) = ReadStoredCacheKey(dbFile);
      if (status == StoredKeyStatus.MatchesUnknownOrUnreadable)
      {
        // Fail safe when the database cannot be inspected or has no stored key yet.
        return false;
      }

      if (string.Equals(storedKey, folderKey, StringComparison.Ordinal))
      {
        return false;
      }

      sawDifferentKey = true;
    }

    return sawDifferentKey;
  }

  private static string[] FindLibraryDatabases(string folder)
  {
    try
    {
      return Directory.Exists(folder)
          ? Directory.EnumerateFiles(folder, "minnex.photos*.sqlite")
              .Where(file => !Path.GetFileName(file).Contains(".facets", StringComparison.OrdinalIgnoreCase))
              .ToArray()
          : Array.Empty<string>();
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return Array.Empty<string>();
    }
  }

  private enum StoredKeyStatus
  {
    Found,
    MatchesUnknownOrUnreadable,
  }

  private static (StoredKeyStatus Status, string? Key) ReadStoredCacheKey(string databasePath)
  {
    try
    {
      using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
      {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadOnly,
        Pooling = false,
      }.ToString());
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT value FROM host_settings WHERE host_id = $host AND key = $key;";
      command.Parameters.AddWithValue("$host", LibraryHost.Id);
      command.Parameters.AddWithValue("$key", CacheKeySetting);
      if (command.ExecuteScalar() is string stored
          && JsonSerializer.Deserialize<string>(stored) is { } kept
          && IsValidCacheKey(kept))
      {
        return (StoredKeyStatus.Found, kept);
      }

      return (StoredKeyStatus.MatchesUnknownOrUnreadable, null);
    }
    catch (Exception ex) when (ex is SqliteException or JsonException or IOException or UnauthorizedAccessException)
    {
      return (StoredKeyStatus.MatchesUnknownOrUnreadable, null);
    }
  }

  private static bool HoldsLibrary(string folder, string databasePath) =>
      File.Exists(Path.Combine(folder, Path.GetFileName(databasePath))) || File.Exists(Path.Combine(folder, LibraryLocation.DatabaseFileName));

  private static void StoreCacheKey(string databasePath, string key)
  {
    try
    {
      using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = """
          INSERT INTO host_settings (host_id, key, value, updated_at) VALUES ($host, $key, $value, $now)
          ON CONFLICT (host_id, key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
          """;
      command.Parameters.AddWithValue("$host", LibraryHost.Id);
      command.Parameters.AddWithValue("$key", CacheKeySetting);
      command.Parameters.AddWithValue("$value", JsonSerializer.Serialize(key));
      command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture));
      command.ExecuteNonQuery();
    }
    catch (SqliteException ex)
    {
      Console.Error.WriteLine($"The library could not keep the name of its part of the cache folder: {ex.Message}");
    }
  }

  private static string ViewName(string databasePath)
  {
    var full = Path.GetFullPath(databasePath);
    var extension = Path.GetExtension(full);
    return $"{Path.GetFileNameWithoutExtension(full)}.facets{(extension.Length == 0 ? ".sqlite" : extension)}";
  }

  /// <summary>
  /// Moves a folder to its new place when the new place has none: a rename on the same drive, else a copy of every file
  /// into a folder beside the new place (the name with <see cref="CopyingSuffix"/>), renamed to the new place only once
  /// every file is there, and then the old folder removed. A copy that stops part-way (the engine was stopped, a file
  /// could not be read) leaves the old folder whole and is taken up again at the next start, which copies the files
  /// still missing; it never counts as the new place.
  /// </summary>
  private static void MoveFolder(string from, string to, string what, List<string> moves)
  {
    var copying = to + CopyingSuffix;
    if (!Directory.Exists(from) || (Directory.Exists(to) && Directory.EnumerateFileSystemEntries(to).Any()))
    {
      return;
    }

    try
    {
      Directory.CreateDirectory(Path.GetDirectoryName(to)!);
      if (Directory.Exists(to))
      {
        Directory.Delete(to);
      }

      if (!Directory.Exists(copying) && string.Equals(Path.GetPathRoot(Path.GetFullPath(from)), Path.GetPathRoot(Path.GetFullPath(to)), HostPaths.Comparison))
      {
        try
        {
          Directory.Move(from, to);
          moves.Add($"Moved the {what} from {from} to {to}.");
          return;
        }
        catch (IOException)
        {
          // Another volume under the same root, such as a mount point: copy instead.
        }
      }

      var resumed = Directory.Exists(copying);
      Console.WriteLine(JsonSerializer.Serialize(new { @event = "library.files", message = $"Copying the {what} from {from} to {to}{(resumed ? ", where an earlier start stopped" : string.Empty)}." }));
      var copied = CopyFolder(from, copying);
      Directory.Move(copying, to);
      moves.Add($"Moved the {what} from {from} to {to} ({copied} files copied).");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      moves.Add($"The {what} could not be moved from {from} to {to}: {ex.Message} They stay in {from}, and the move is taken up again at the next start.");
      return;
    }

    try
    {
      Directory.Delete(from, recursive: true);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      moves.Add($"The {what} are in {to}, but the old folder {from} could not be removed: {ex.Message} What is left of it can be removed.");
    }
  }

  /// <summary>The end of the name of a folder that a move copies into before it takes the new folder's name.</summary>
  public const string CopyingSuffix = ".copying";

  /// <summary>Copies every file that is not in <paramref name="to"/> yet, or not whole; returns how many it copied.</summary>
  private static long CopyFolder(string from, string to)
  {
    long count = 0;
    Directory.CreateDirectory(to);
    foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
    {
      var target = Path.Combine(to, Path.GetRelativePath(from, file));
      var source = new FileInfo(file);
      var there = new FileInfo(target);
      if (there.Exists && there.Length == source.Length)
      {
        continue;
      }

      Directory.CreateDirectory(Path.GetDirectoryName(target)!);
      File.Copy(file, target, overwrite: true);
      count++;
    }

    return count;
  }

  private static void MoveFile(string from, string to, string what, List<string> moves)
  {
    if (!File.Exists(from) || File.Exists(to))
    {
      return;
    }

    try
    {
      Directory.CreateDirectory(Path.GetDirectoryName(to)!);
      File.Move(from, to);
      moves.Add($"Moved the {what} {Path.GetFileName(from)} to {Path.GetDirectoryName(to)}.");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      moves.Add($"The {what} {from} could not be moved to {to}: {ex.Message}");
    }
  }
}

/// <summary>
/// The folders that a scan for photos leaves out, so that a scan of a home folder or a drive never reads Minnex's own
/// files: other apps' data, previews, models and logs. The engine names them at the start (<see cref="LibraryHome"/>).
/// </summary>
public static class MinnexFolders
{
  private static IReadOnlyList<string> skipped = Array.Empty<string>();

  /// <summary>The folders the scans leave out now.</summary>
  public static IReadOnlyList<string> Skipped => Volatile.Read(ref skipped);

  /// <summary>Sets the folders the scans leave out.</summary>
  public static void Skip(IEnumerable<string> folders)
  {
    var full = new List<string>();
    foreach (var folder in folders)
    {
      if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
      {
        continue;
      }

      var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
      if (!full.Contains(normalized, HostPaths.Comparer))
      {
        full.Add(normalized);
      }
    }

    Volatile.Write(ref skipped, full);
  }

  /// <summary>The skipped folder that holds <paramref name="path"/> or is it; null when none does.</summary>
  public static string? Holding(string path, IReadOnlyList<string>? folders = null)
  {
    string full;
    try
    {
      full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
    {
      return null;
    }

    foreach (var folder in folders ?? Skipped)
    {
      if (full.Equals(folder, HostPaths.Comparison)
          || full.StartsWith(folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar, HostPaths.Comparison))
      {
        return folder;
      }
    }

    return null;
  }
}
