using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The files the engine makes for a library and can make again: the previews of every size, the display images and the
/// turned previews. They live in the library's files folder: its part of the OS cache folder, or the library folder
/// itself when the user keeps the previews there (<see cref="IntentSettings.PreviewsInLibrary"/>). The library stores
/// their paths relative to the files folder, with '/' between the names, so the previews are found wherever the files
/// folder is now. A library that the engine did not register (a tool or test that opens a database file) keeps its files
/// beside the database, as before. A file outside the files folder is stored by its full path.
/// </summary>
public static class LibraryFiles
{
  private static readonly ConcurrentDictionary<string, LibraryFileFolders> Registered = new(HostPaths.Comparer);
  private static readonly ConcurrentDictionary<string, string> DatabaseFolderCache = new(HostPaths.Comparer);

  /// <summary>
  /// Says where the files and the cache of the library in <paramref name="libraryFolder"/> are, for every part of the
  /// engine that finds them by the library database's path.
  /// </summary>
  public static void Register(string libraryFolder, string filesFolder, string cacheFolder)
  {
    Registered[Key(libraryFolder)] = new LibraryFileFolders(
        Path.TrimEndingDirectorySeparator(HostPaths.CanonicalFullPath(filesFolder)),
        Path.TrimEndingDirectorySeparator(HostPaths.CanonicalFullPath(cacheFolder)));
    DatabaseFolderCache.Clear();
  }

  /// <summary>The files folder of a library database: the folder its previews are stored relative to.</summary>
  public static string Folder(string databasePath) =>
      DatabaseFolderCache.GetOrAdd(databasePath, static path =>
      {
        var directory = Path.TrimEndingDirectorySeparator(DatabaseFolder(path));
        return Registered.TryGetValue(directory, out var folders) ? folders.Files : directory;
      });

  /// <summary>The library's part of the cache folder: the facets view and other files that are made again when gone.</summary>
  public static string CacheFolder(string databasePath)
  {
    var directory = Path.TrimEndingDirectorySeparator(DatabaseFolder(databasePath));
    return Registered.TryGetValue(directory, out var folders) ? folders.Cache : directory;
  }

  /// <summary>
  /// The library's own pictures: the edited versions of photos and Studio's results. They are made by the user, so
  /// they live in the library folder and not in the cache, never beside the originals. The folder belongs to one library
  /// database: <c>derivatives</c> beside the library's own database, <c>&lt;name&gt;.derivatives</c> beside a database of
  /// another name, so that two databases in one folder never share (or sweep) each other's files.
  /// </summary>
  public static string Derivatives(string databasePath)
  {
    var name = Path.GetFileName(Path.GetFullPath(databasePath));
    return Path.Combine(
        DatabaseFolder(databasePath),
        string.Equals(name, LibraryLocation.DatabaseFileName, HostPaths.Comparison) ? "derivatives" : $"{Path.GetFileNameWithoutExtension(name)}.derivatives");
  }

  private static string DatabaseFolder(string databasePath)
  {
    var directory = Path.GetDirectoryName(HostPaths.CanonicalFullPath(databasePath));
    return string.IsNullOrWhiteSpace(directory)
        ? throw new ArgumentException($"The library database '{databasePath}' is not in a folder.", nameof(databasePath))
        : directory;
  }

  private static string Key(string folder) => Path.TrimEndingDirectorySeparator(HostPaths.CanonicalFullPath(folder));

  private sealed record LibraryFileFolders(string Files, string Cache);

  /// <summary>The files folder of the database a connection has open.</summary>
  public static string Folder(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    return Folder(connection.DataSource);
  }

  /// <summary>The path the library stores for a file: relative to the library folder when the file is in it, else its full path.</summary>
  public static string Stored(string libraryFolder, string path)
  {
    var full = HostPaths.CanonicalFullPath(path);
    var folder = Path.TrimEndingDirectorySeparator(HostPaths.CanonicalFullPath(libraryFolder));
    var prefix = folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar;
    return full.Length > prefix.Length && full.StartsWith(prefix, HostPaths.Comparison)
        ? PathKeys.ToRelative(full[prefix.Length..])
        : full;
  }

  /// <summary>The full path on this computer of a path the library stores.</summary>
  public static string FullPath(string libraryFolder, string storedPath) =>
      IsFullPath(storedPath) ? storedPath : PathKeys.ToAbsolute(libraryFolder, storedPath);

  /// <summary>
  /// Whether a stored path is a full path, of this computer or another: a path relative to the library folder never
  /// starts with a separator or a drive.
  /// </summary>
  public static bool IsFullPath(string storedPath) =>
      storedPath.StartsWith('/')
      || storedPath.StartsWith('\\')
      || (storedPath.Length >= 2 && char.IsAsciiLetter(storedPath[0]) && storedPath[1] == ':');
}
