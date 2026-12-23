using System.Security.Cryptography;
using System.Text;
using Tjalve.Minnex.Storage;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Where Minnex Photos keeps its files, by the storage contract of minnex.core (Tjalve.Minnex.Storage). The library folder
/// is the data folder of the app id <c>photos</c>: <c>~/Minnex/Photos</c>, unless <c>--data</c>, MINNEX_PHOTOS_HOME,
/// MINNEX_HOME or the folder the user chose in locations.json names another. It holds what cannot be made again: the
/// library database with the user's answers, settings and connections, and the files the user made. Files the engine
/// can make again (previews, the facets the filters read, the text vectors and the map indexes) are in the OS cache
/// folder, unless the user keeps the previews in the library folder (<see cref="IntentSettings.PreviewsInLibrary"/>).
/// The weather the service gave is in the state folder, apart from every library (<see cref="LibraryFolders.WeatherDays"/>).
/// </summary>
public static class LibraryLocation
{
  /// <summary>The app id of Minnex Photos in the storage contract.</summary>
  public const string AppId = "photos";

  /// <summary>The variable that names the library folder.</summary>
  public const string HomeVariable = "MINNEX_PHOTOS_HOME";

  /// <summary>The engine's option that names the library folder; it comes before every variable.</summary>
  public const string DataOption = "--data";

  /// <summary>The library database in the library folder.</summary>
  public const string DatabaseFileName = "minnex.photos.sqlite";

  private static readonly Lazy<string> CurrentCache = new(() =>
  {
    try
    {
      return MinnexStorage.CurrentPaths(AppId).Cache;
    }
    catch (MinnexPathsException)
    {
      // The engine refuses to start with such values; a tool still gets a cache folder of its own.
      return Path.Combine(AppDataFolder.Path, "cache");
    }
  });

  /// <summary>The cache folder of Minnex Photos for this process (the storage contract's <c>cache</c> folder).</summary>
  public static string CacheFolder => CurrentCache.Value;

  /// <summary>What the library folder says about itself to someone who finds it.</summary>
  public const string Readme =
      "This is your Minnex Photos library.\n"
      + "\n"
      + "Your photos are not in here. They stay in your own folders, and the library points at them where they are.\n"
      + "\n"
      + "The library holds everything you and the app have done with your photos: the names of people, places, trips,\n"
      + "albums, your answers and their history, what the app read in your photos, and your settings. Back up this folder\n"
      + "to keep them. Backing up your photos does not back up this folder, and backing up this folder does not back up\n"
      + "your photos. The previews are in this computer's cache folder, and the app makes them again when they are gone.\n"
      + "The weather the app looked up is kept apart from the library. A new library uses it again.\n";

  /// <summary>
  /// The folders of Minnex Photos for this process: the storage contract's folders for <paramref name="dataOption"/>,
  /// the environment, the home folder and locations.json; or why the engine must not start.
  /// </summary>
  public static LibraryLocationResult Resolve(string? dataOption = null)
  {
    var env = MinnexStorage.CurrentEnvironment();
    var home = MinnexStorage.CurrentHome();
    LocationsFile? locations;
    try
    {
      locations = string.IsNullOrEmpty(env.GetValueOrDefault("MINNEX_HOME"))
          ? LocationsFile.Read(MinnexStorage.LocationsFilePath(MinnexStorage.CurrentPlatform, env, home))
          : null;
    }
    catch (MinnexPathsException ex)
    {
      return LibraryLocationResult.Refused(ex.Message);
    }

    return Resolve(new MinnexPathsInput
    {
      App = AppId,
      Platform = MinnexStorage.CurrentPlatform,
      Env = env,
      Home = home,
      Flag = dataOption,
      Locations = locations,
    });
  }

  /// <summary>
  /// The folders of Minnex Photos for <paramref name="input"/>.
  /// </summary>
  public static LibraryLocationResult Resolve(MinnexPathsInput input)
  {
    ArgumentNullException.ThrowIfNull(input);
    MinnexPaths paths;
    DataSource source;
    try
    {
      paths = MinnexStorage.Paths(input);
      source = MinnexStorage.DataSourceOf(input);
      if (source == DataSource.Locations && input.Locations is not null)
      {
        // locations.json that names the default ~/Minnex/Photos folder is the default folder: deleting it starts a
        // clean fresh library. Missing-folder protection stays for custom and external-drive folders.
        var defaultPaths = MinnexStorage.Paths(new MinnexPathsInput
        {
          App = input.App,
          Platform = input.Platform,
          Env = input.Env,
          Home = input.Home,
        });
        if (SameFolder(defaultPaths.Data, paths.Data, input.Platform))
        {
          source = DataSource.Default;
        }
      }
    }
    catch (MinnexPathsException ex)
    {
      return LibraryLocationResult.Refused(ex.Message);
    }

    return new LibraryLocationResult(new LibraryFolders(paths, source), null, Array.Empty<string>());
  }

  /// <summary>
  /// Makes the library folder when the contract allows it (the default folder or one under MINNEX_HOME), gives a new
  /// library folder its README.txt, and gives the Minnex folder its README.txt. A library folder that the user chose and
  /// that is missing stops the engine: the drive may be disconnected.
  /// </summary>
  public static void Prepare(LibraryFolders library)
  {
    ArgumentNullException.ThrowIfNull(library);
    var made = MinnexStorage.OpenDataFolder(AppId, library.Data, library.Source, library.Paths.State);
    if (made || !HasLibraryDatabase(library.Data))
    {
      var readme = Path.Combine(library.Data, "README.txt");
      try
      {
        using var file = new FileStream(readme, FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(file);
        writer.Write(Readme.ReplaceLineEndings());
      }
      catch (IOException) when (File.Exists(readme))
      {
        // The folder has its README already, or one of the user's own.
      }
    }

    if (library.Source is DataSource.Default or DataSource.MinnexHome)
    {
      var root = Path.GetDirectoryName(library.Data);
      if (!string.IsNullOrEmpty(root))
      {
        MinnexStorage.WriteMinnexReadme(root);
      }
    }
  }

  /// <summary>Whether a folder holds a library database of any schema generation.</summary>
  public static bool HasLibraryDatabase(string folder)
  {
    try
    {
      return Directory.Exists(folder)
          && Directory.EnumerateFiles(folder, "minnex.photos*.sqlite").Any(file => !Path.GetFileName(file).Contains(".facets", StringComparison.OrdinalIgnoreCase));
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      return false;
    }
  }

  private static bool SameFolder(string left, string right, string platform) =>
      string.Equals(
          Path.TrimEndingDirectorySeparator(left),
          Path.TrimEndingDirectorySeparator(right),
          platform == "win32" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

/// <summary>The folders of Minnex Photos, or why the engine must not start, and the notices to print once.</summary>
public sealed record LibraryLocationResult(LibraryFolders? Folders, string? Problem, IReadOnlyList<string> Notices)
{
  public static LibraryLocationResult Refused(string problem) => new(null, problem, Array.Empty<string>());
}

/// <summary>
/// The folders of one library: the storage contract's folders of Minnex Photos and the library's own part of the cache
/// folder. The cache of a library is <c>&lt;cache&gt;/library-&lt;16 hex&gt;</c>, so that two libraries on one computer
/// never share previews; the 16 hex come from the library folder where the library first started on this computer, and
/// the library keeps them (<see cref="CacheKey"/>), so a moved library finds its previews. The text vectors and map
/// indexes serve every library.
/// </summary>
public sealed record LibraryFolders(MinnexPaths Paths, DataSource Source)
{
  /// <summary>The 16 hex of this library's part of the cache folder; those of the library folder when not set.</summary>
  public string? CacheKey { get; init; }

  /// <summary>The library folder (the data folder of Minnex Photos).</summary>
  public string Data => Paths.Data;

  /// <summary>The library database in the library folder, before the schema generation picks its file.</summary>
  public string DatabasePath => Path.Combine(Paths.Data, LibraryLocation.DatabaseFileName);

  /// <summary>This library's part of the cache folder.</summary>
  public string LibraryCache => Path.Combine(Paths.Cache, $"library-{CacheKey ?? LibraryKey(Paths.Data)}");

  /// <summary>The text vectors of the image and text model, the same for every library on this computer.</summary>
  public string TextVectors => Path.Combine(Paths.Cache, "text-vectors");

  /// <summary>The binary indexes of the map data, the same for every library on this computer.</summary>
  public string GeodataIndex => Path.Combine(Paths.Cache, "geodata-index");

  /// <summary>
  /// The folder of the weather the service gave, the same for every library on this computer: the state folder, so a
  /// library made again finds it, and nothing that clears caches takes it.
  /// </summary>
  public string WeatherDays => Paths.State;

  /// <summary>
  /// The detailed map of the areas around photos that no map pack draws at street level (<see cref="DetailedMaps"/>), the
  /// same for every library on this computer: in the state folder, so a library made again finds it.
  /// </summary>
  public string DetailedMaps => Path.Combine(Paths.State, "detailed-maps");

  /// <summary>The 16 hex of a library folder that name its part of the cache folder.</summary>
  public static string LibraryKey(string dataFolder)
  {
    var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataFolder));
    var key = OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
    return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
  }
}
