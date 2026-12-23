using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using Minnex.Photos.Sidecar.Stories;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Where the offline geodata lies: the folders of the packs of Minnex Node, each null without its pack. Addresses,
/// names and trails are the Kartverket downloads (Matrikkelen – Adresse in EPSG:4258, Stedsnavn and Tur- og
/// friluftsruter as GML, extracted or zipped); regions the Natural Earth admin-1 regions (ne_*admin_1*.geojson),
/// countries (*countries*.geojson) and optionally land and lakes (ne_*_land, ne_*_lakes); time zones the outlines
/// (timezones.geojson.zip); maps the archives (*.pmtiles), one folder for each map; the assets the map fonts and sprites
/// of the publisher's repository, as an archive; detail the detailed map the engine downloaded for the areas around
/// photos that no map pack draws at street level, with the list of its areas (<see cref="DetailedMaps"/>).
/// </summary>
public sealed record GeodataFolders(
    string? Addresses = null,
    string? Names = null,
    string? Trails = null,
    string? Regions = null,
    string? TimeZones = null,
    IReadOnlyList<string>? Maps = null,
    string? Assets = null,
    string? Detail = null)
{
  /// <summary>The map packs in the order their archives are read: the more detailed last.</summary>
  public static readonly IReadOnlyList<string> MapPacks = ["map-world-z8", "map-nordics-z15", "map-terrain-nordics-z12"];

  /// <summary>The folders of the installed packs, by pack id.</summary>
  public static GeodataFolders OfPacks(IReadOnlyDictionary<string, string> packs) => new(
      packs.GetValueOrDefault("places-no-addresses"),
      packs.GetValueOrDefault("places-no-names"),
      packs.GetValueOrDefault("places-no-trails"),
      packs.GetValueOrDefault("places-regions"),
      packs.GetValueOrDefault("places-time-zones"),
      MapPacks.Where(packs.ContainsKey).Select(id => packs[id]).ToArray(),
      packs.GetValueOrDefault("map-assets"));
}

/// <summary>
/// The offline geodata: its folders, asked for the first time geodata is needed, null while they cannot be told, and
/// the indexes built from them in <see cref="IndexRoot"/>.
/// </summary>
public sealed record GeodataOptions(Func<GeodataFolders?> Folders, string IndexRoot)
{
  /// <summary>How long the folders are asked for before the run goes on without geodata.</summary>
  public TimeSpan WaitForFolders { get; init; } = TimeSpan.FromMinutes(2);

  /// <summary>The folder of the detailed map the engine downloaded, told with the folders of the packs; null without one.</summary>
  public Func<string?>? DetailFolder { get; init; }

  /// <summary>
  /// The indexes are made again when gone, so they are in the cache folder of Minnex Photos
  /// (<see cref="LibraryLocation.CacheFolder"/>), or in <paramref name="cacheFolder"/>, the same for every library on
  /// this computer.
  /// </summary>
  public static GeodataOptions Of(Func<GeodataFolders?> folders, string? cacheFolder = null)
    => new(folders, Path.Combine(cacheFolder ?? LibraryLocation.CacheFolder, "geodata-index"));
}

/// <summary>
/// The engine's own folder: ".minnex-photos" in the user's home folder on
/// Windows, not in AppData (Windows gives a program started from a Store app its own copy of AppData), else
/// "Minnex.Photos" in the per-user application data folder.
/// </summary>
public static class AppDataFolder
{
  public static string Path { get; } = Resolve();

  private static string Resolve()
  {
    if (OperatingSystem.IsWindows())
    {
      var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify);
      if (!string.IsNullOrWhiteSpace(home))
      {
        return System.IO.Path.Combine(home, ".minnex-photos");
      }
    }

    var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
    return System.IO.Path.Combine(string.IsNullOrWhiteSpace(appData) ? System.IO.Path.GetTempPath() : appData, "Minnex.Photos");
  }
}

/// <summary>
/// The map fonts and sprites: the map-assets pack holds the publisher's repository as one archive, whose files are
/// unpacked once into the cache folder, without the archive's top folder.
/// </summary>
internal static class MapAssets
{
  public static string? Unpack(string packFolder, string cacheFolder)
  {
    var archive = Directory.Exists(packFolder) ? Directory.EnumerateFiles(packFolder, "*.zip").Order(StringComparer.Ordinal).FirstOrDefault() : null;
    if (archive is null)
    {
      return null;
    }

    var stamp = new FileInfo(archive);
    var target = Path.Combine(cacheFolder, $"{stamp.Length}-{stamp.LastWriteTimeUtc.Ticks}");
    if (Directory.Exists(target))
    {
      return target;
    }

    // A folder of its own: another engine of this computer may unpack the same archive now.
    var unpacking = $"{target}.{Guid.NewGuid():N}";
    Directory.CreateDirectory(unpacking);
    using (var zip = ZipFile.OpenRead(archive))
    {
      foreach (var entry in zip.Entries.Where(entry => entry.Name.Length > 0))
      {
        var inside = entry.FullName[(entry.FullName.IndexOf('/') + 1)..];
        var file = Path.GetFullPath(Path.Combine(unpacking, inside));
        if (!file.StartsWith(Path.GetFullPath(unpacking) + Path.DirectorySeparatorChar, HostPaths.Comparison))
        {
          continue;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        entry.ExtractToFile(file);
      }
    }

    try
    {
      Directory.Move(unpacking, target);
    }
    catch (IOException) when (Directory.Exists(target))
    {
      Directory.Delete(unpacking, recursive: true);
    }

    return target;
  }
}

/// <summary>One offline map archive with what its header says.</summary>
public sealed record MapArchive(
        string Name,
        long Bytes,
        int MinZoom,
        int MaxZoom,
        string TileType,
        double[] Bounds,
        string? Attribution,
        bool Detail = false);

/// <summary>How one dataset of the geodata service loaded.</summary>
public sealed record GeodataLoadReport(string Dataset, string State, string? Source, double Seconds, bool FromIndex, string? Error);

/// <summary>
/// The offline geodata of the sidecar: the address register, the place-name register, the admin-1
/// regions and countries, the time zones, the map archives and their labels, the marked routes and the basemap.
/// Each dataset loads once, on first use or when <see cref="StartLoading"/> warms them, from its
/// binary index when one matches its source, else from the source (and the index is written).
/// A dataset whose files are missing is absent; the rest keep working. Nothing here uses the network.
/// </summary>
public sealed class GeodataService : IDisposable
{
  /// <summary>How long the datasets of folders that were replaced stay open for the requests that still read them.</summary>
  private static readonly TimeSpan RetiredFor = TimeSpan.FromMinutes(2);

  private readonly Dictionary<string, GeodataLoadReport> reports = new(StringComparer.Ordinal);
  private readonly object refreshing = new();

  /// <summary>The datasets of folders that were replaced, still open for the requests that read them.</summary>
  private readonly HashSet<Loaded> retired = [];

  /// <summary>The datasets of one set of folders. A refresh puts a new one in its place in one step.</summary>
  private volatile Loaded current;

  public GeodataService(GeodataOptions options)
  {
    Options = options;
    current = new Loaded(this, () => Task.Run(AskForFoldersAsync));
  }

  /// <summary>
  /// The datasets loaded from one set of folders, each on first use, and what the folders held when they were told
  /// (<see cref="Stamp"/>), so the same folders with other files load again.
  /// </summary>
  private sealed class Loaded : IDisposable
  {
    public Loaded(GeodataService service, Func<Task<GeodataFolders?>> folders)
    {
      var options = service.Options;
      Asked = new(async () =>
      {
        var found = await folders().ConfigureAwait(false);
        Stamp = found is null ? null : Stamped(found);
        return found;
      });
      GeodataFolders Folders() => Asked.Value.GetAwaiter().GetResult() ?? new GeodataFolders();
      Assets = new(() => Folders().Assets is { } folder ? MapAssets.Unpack(folder, Path.Combine(options.IndexRoot, "map-assets")) : null);
      Addresses = new(() => Task.Run(() => service.LoadIndexed("addresses", Find(Folders().Addresses, AddressRegister.FindSource), "addresses.bin", AddressRegister.Load)));
      Names = new(() => Task.Run(() => service.LoadIndexed("names", Find(Folders().Names, PlaceNameRegister.FindSource), "place-names.bin", PlaceNameRegister.Load)));
      Trails = new(() => Task.Run(() => service.LoadIndexed("trails", Find(Folders().Trails, TrailRegister.FindSource), "trails.bin", TrailRegister.Load)));
      Regions = new(() => Task.Run(() => service.LoadIndexed("regions", Find(Folders().Regions, AdminRegions.FindSource), "regions.bin", AdminRegions.Load)));
      Countries = new(() => Task.Run(async () =>
      {
        var loaded = await Regions.Value.ConfigureAwait(false);
        return service.LoadFile("countries", Find(Folders().Regions, CountryList.FindSource), path => CountryList.Load(path, loaded)) ?? CountryList.Load(null, loaded);
      }));
      Labels = new(() => new MapLabels(service.OpenArchives(Folders())));
      Areas = new(() => DetailedAreas.Read(Folders().Detail));
      Namer = new(() => Task.Run(async () => new PlaceNamer(
              await Addresses.Value.ConfigureAwait(false),
              await Names.Value.ConfigureAwait(false),
              await Regions.Value.ConfigureAwait(false),
              await Countries.Value.ConfigureAwait(false),
              Labels.Value)));
      Basemap = new(() => Task.Run(() => service.LoadFile("basemap", Folders().Regions, global::Minnex.Photos.Sidecar.Basemap.Build)));
      TimeZones = new(() => Task.Run(() =>
      {
        StoryTimeZones.NameGroups = TimeZoneNameGroups.Shipped;
        return service.LoadIndexed("time_zones", Find(Folders().TimeZones, TimeZoneAreas.FindSource), "time-zones.bin", TimeZoneAreas.Load);
      }));
    }

    public Lazy<Task<GeodataFolders?>> Asked { get; }

    /// <summary>The names, sizes and times of the files the folders held when they were told; null before.</summary>
    public string? Stamp { get; private set; }

    public Lazy<string?> Assets { get; }
    public Lazy<Task<AddressRegister?>> Addresses { get; }
    public Lazy<Task<PlaceNameRegister?>> Names { get; }
    public Lazy<Task<TrailRegister?>> Trails { get; }
    public Lazy<Task<AdminRegions?>> Regions { get; }
    public Lazy<Task<CountryList>> Countries { get; }
    public Lazy<MapLabels> Labels { get; }
    public Lazy<DetailedAreas> Areas { get; }
    public Lazy<Task<PlaceNamer>> Namer { get; }
    public Lazy<Task<byte[]?>> Basemap { get; }
    public Lazy<Task<TimeZoneAreas?>> TimeZones { get; }

    public void Dispose()
    {
      if (Labels.IsValueCreated)
      {
        Labels.Value.Dispose();
      }

      if (TimeZones.IsValueCreated && TimeZones.Value.IsCompletedSuccessfully)
      {
        TimeZones.Value.Result?.Dispose();
      }
    }
  }

  /// <summary>
  /// What a set of folders holds: each folder's path with the names, sizes and write times of its files and folders,
  /// one level deep. A pack installed again in the same folder holds other files, or the same ones written anew.
  /// </summary>
  private static string Stamped(GeodataFolders folders)
  {
    var text = new System.Text.StringBuilder();
    foreach (var folder in new[] { folders.Addresses, folders.Names, folders.Trails, folders.Regions, folders.TimeZones, folders.Assets, folders.Detail }.Concat(folders.Maps ?? []))
    {
      text.Append(folder).Append('|');
      if (folder is null || !Directory.Exists(folder))
      {
        text.Append('\n');
        continue;
      }

      foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos().OrderBy(entry => entry.Name, StringComparer.Ordinal))
      {
        text.Append(entry.Name).Append(':').Append(entry is FileInfo file ? file.Length : -1).Append(':').Append(entry.LastWriteTimeUtc.Ticks).Append(';');
      }

      text.Append('\n');
    }

    return text.ToString();
  }

  public GeodataOptions Options { get; }

  /// <summary>
  /// Whether this run knows its geodata. Without it nothing here says that places were named from other data, and they
  /// are not named again; the next start asks anew.
  /// </summary>
  public bool KnowsItsData => current.Asked.Value is { IsCompletedSuccessfully: true, Result: not null };

  /// <summary>The folders as far as they are known now: requests never wait for them.</summary>
  private GeodataFolders FoldersNow => current.Asked.Value is { IsCompletedSuccessfully: true, Result: { } folders } ? folders : new GeodataFolders();

  /// <summary>How often the geodata was loaded again from other folders or other files (<see cref="Refresh(GeodataFolders?)"/>).</summary>
  public int Generation => Volatile.Read(ref generation);

  private int generation;

  /// <summary>The areas of the detailed map the engine downloaded, with the build each came from; none while the folders are not known.</summary>
  public DetailedAreas DetailAreas
  {
    get
    {
      var loaded = current;
      return loaded.Asked.Value is { IsCompletedSuccessfully: true, Result: not null } ? loaded.Areas.Value : DetailedAreas.Empty;
    }
  }

  /// <summary>The folders with the folder of the detailed map the engine downloaded.</summary>
  private GeodataFolders? WithDetail(GeodataFolders? found) => found is null ? null : found with { Detail = Options.DetailFolder?.Invoke() };

  private async Task<GeodataFolders?> AskForFoldersAsync()
  {
    var deadline = DateTime.UtcNow + Options.WaitForFolders;
    while (true)
    {
      if (WithDetail(Options.Folders()) is { } found)
      {
        return found;
      }

      if (DateTime.UtcNow >= deadline)
      {
        Console.Error.WriteLine("The maps and place data could not be found: Minnex Node did not answer. The next start asks again.");
        return null;
      }

      await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }
  }

  public Task<AddressRegister?> Addresses => current.Addresses.Value;
  public Task<PlaceNameRegister?> PlaceNames => current.Names.Value;
  public Task<AdminRegions?> Regions => current.Regions.Value;
  public Task<CountryList> Countries => current.Countries.Value;
  public Task<TrailRegister?> Trails => current.Trails.Value;
  public Task<PlaceNamer> Namer => current.Namer.Value;
  public Task<byte[]?> BasemapDocument => current.Basemap.Value;

  /// <summary>
  /// The time zones of positions. The first load after the outlines arrive builds their index in the background
  /// (seconds); only what needs a zone waits for it.
  /// </summary>
  public Task<TimeZoneAreas?> TimeZones => current.TimeZones.Value;

  /// <summary>
  /// Starts loading, in the background, what naming and address lookups need, and the time zones.
  /// Marked routes load on their first use: only detailed maps of Norway ask for them.
  /// </summary>
  public void StartLoading()
  {
    _ = TimeZones;
    _ = Task.Run(async () =>
    {
      try
      {
        await Namer.ConfigureAwait(false);
        (await Addresses.ConfigureAwait(false))?.PrepareSearch();
        (await PlaceNames.ConfigureAwait(false))?.PrepareSearch();
      }
      catch (Exception ex)
      {
        Console.Error.WriteLine($"Geodata failed to load: {ex.Message}");
      }
    });
  }

  /// <summary>How each dataset loaded so far.</summary>
  public IReadOnlyList<GeodataLoadReport> Reports()
  {
    lock (reports)
    {
      return reports.Values.OrderBy(report => report.Dataset, StringComparer.Ordinal).ToList();
    }
  }

  /// <summary>
  /// The map archives of the map packs and the detailed map the engine downloaded: every .pmtiles file whose header says
  /// PMTiles version 3. <see cref="MapArchive.Detail"/> marks the downloaded one.
  /// </summary>
  public IReadOnlyList<MapArchive> Archives()
  {
    var archives = new List<MapArchive>();
    var folders = FoldersNow;
    foreach (var file in ArchiveFiles(folders))
    {
      if (PmTilesArchive.TryReadHeader(file) is not { } header)
      {
        continue;
      }

      string? attribution = null;
      try
      {
        using var archive = PmTilesArchive.Open(file);
        using var metadata = JsonDocument.Parse(archive.ReadMetadata());
        attribution = metadata.RootElement.ValueKind == JsonValueKind.Object && metadata.RootElement.TryGetProperty("attribution", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
      }
      catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or NotSupportedException)
      {
      }

      archives.Add(new MapArchive(
              Path.GetFileName(file),
              new FileInfo(file).Length,
              header.MinZoom,
              header.MaxZoom,
              TileTypeName(header.TileType),
              [header.MinLon, header.MinLat, header.MaxLon, header.MaxLat],
              attribution,
              folders.Detail is { } detail && string.Equals(Path.GetDirectoryName(file), detail, HostPaths.Comparison)));
    }

    return archives;
  }

  /// <summary>
  /// The archives of the map packs that draw streets: vector tiles at the label zoom (<see cref="MapLabels.LabelZoom"/>).
  /// The detailed map the engine downloaded is not among them.
  /// </summary>
  public IReadOnlyList<string> StreetMapFiles() => (FoldersNow.Maps ?? []).Where(Directory.Exists)
      .SelectMany(folder => Directory.EnumerateFiles(folder, "*.pmtiles").Order(StringComparer.Ordinal))
      .Where(file => PmTilesArchive.TryReadHeader(file) is { TileType: PmTilesHeader.TileTypeVector, MinZoom: <= MapLabels.LabelZoom, MaxZoom: >= MapLabels.LabelZoom })
      .ToArray();

  /// <summary>
  /// The file a map file name stands for: a listed archive (a .pmtiles file in the geodata folder),
  /// or a file of the map style assets (assets/…, fonts and sprites). Null for anything else,
  /// including any path that leaves those places.
  /// </summary>
  public string? ResolveMapFile(string name)
  {
    if (string.IsNullOrWhiteSpace(name) || name.Contains('\\') || name.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(name))
    {
      return null;
    }

    const string AssetsPrefix = "assets/";
    if (!name.StartsWith(AssetsPrefix, StringComparison.OrdinalIgnoreCase))
    {
      return name.Contains('/') || !name.EndsWith(".pmtiles", StringComparison.OrdinalIgnoreCase)
          ? null
          : ArchiveFiles(FoldersNow).FirstOrDefault(file => string.Equals(Path.GetFileName(file), name, HostPaths.Comparison) && PmTilesArchive.TryReadHeader(file) is not null);
    }

    var loaded = current;
    if (loaded.Asked.Value is not { IsCompletedSuccessfully: true, Result: not null } || loaded.Assets.Value is not { } root)
    {
      return null;
    }

    var full = Path.GetFullPath(Path.Combine(root, name[AssetsPrefix.Length..]));
    return full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, HostPaths.Comparison) && File.Exists(full) ? full : null;
  }

  /// <summary>
  /// Asks for the folders again, for packs installed or removed since they were asked for. When they are not the same,
  /// everything loads again from the new ones; the datasets already loaded from folders still in place stay as they are.
  /// A run that could not be told the folders before, because Minnex Node did not answer, asks again here too.
  /// </summary>
  /// <returns>Whether the geodata changed.</returns>
  public bool Refresh() => Refresh(Options.Folders());

  /// <summary>
  /// Loads the geodata again when <paramref name="found"/>, the folders as they are now, are not the ones it has, or the
  /// same folders hold other files (a pack installed again where it was); null when they cannot be told. The datasets
  /// of the folders it had are put away whole, in one step, and closed once the requests that still read them are done.
  /// </summary>
  public bool Refresh(GeodataFolders? found)
  {
    found = WithDetail(found);
    lock (refreshing)
    {
      var had = current;
      if (found is null || (had.Asked.Value is { IsCompletedSuccessfully: true, Result: { } known } && SameFolders(known, found) && had.Stamp == Stamped(found)))
      {
        return false;
      }

      var next = new Loaded(this, () => Task.FromResult<GeodataFolders?>(found));
      _ = next.Asked.Value;
      current = next;
      Interlocked.Increment(ref generation);
      retired.Add(had);
      _ = Task.Delay(RetiredFor).ContinueWith(_ => Retire(had), TaskScheduler.Default);
      return true;
    }
  }

  /// <summary>Loads the geodata again with the detailed map in its folder as it is now, the packs as they were known; false when they are not known.</summary>
  public bool RefreshDetail() => KnowsItsData && Refresh(FoldersNow);

  private static bool SameFolders(GeodataFolders a, GeodataFolders b) =>
      a.Addresses == b.Addresses && a.Names == b.Names && a.Trails == b.Trails && a.Regions == b.Regions
      && a.TimeZones == b.TimeZones && a.Assets == b.Assets && a.Detail == b.Detail && (a.Maps ?? []).SequenceEqual(b.Maps ?? []);

  /// <summary>
  /// What is wrong with the files of an installed pack, null when they are fine: a map pack holds a readable
  /// archive, the assets pack the archive of the fonts and sprites, any other a file.
  /// </summary>
  public static string? PackProblem(string packId, string folder)
  {
    if (!Directory.Exists(folder))
    {
      return "Its folder is gone.";
    }

    if (packId == SetupNeeds.MapAssets)
    {
      return Directory.EnumerateFiles(folder, "*.zip").Any() ? null : "It holds no archive of fonts and sprites.";
    }

    return packId.StartsWith("map-", StringComparison.Ordinal)
        ? Directory.EnumerateFiles(folder, "*.pmtiles").Any(file => PmTilesArchive.TryReadHeader(file) is not null) ? null : "It holds no map archive that can be read."
        : Directory.EnumerateFileSystemEntries(folder).Any() ? null : "It holds no files.";
  }

  private static IEnumerable<string> ArchiveFiles(GeodataFolders folders)
    => (folders.Maps ?? []).Where(Directory.Exists).SelectMany(folder => Directory.EnumerateFiles(folder, "*.pmtiles").Order(StringComparer.Ordinal))
        .Concat(folders.Detail is { } detail && File.Exists(Path.Combine(detail, DetailedAreas.ArchiveName)) ? [Path.Combine(detail, DetailedAreas.ArchiveName)] : Array.Empty<string>());

  private static string? Find(string? folder, Func<string, string?> find) => folder is null ? null : find(folder);

  /// <summary>Closes the datasets of the folders it had, and those of folders replaced before that are still open.</summary>
  public void Dispose()
  {
    Loaded[] open;
    lock (refreshing)
    {
      open = [current, .. retired];
      retired.Clear();
    }

    foreach (var loaded in open)
    {
      loaded.Dispose();
    }
  }

  /// <summary>Disposes all retired datasets immediately (used by tests to verify live lanes drop stale handles).</summary>
  internal void FlushRetired()
  {
    Loaded[] stale;
    lock (refreshing)
    {
      stale = [.. retired];
      retired.Clear();
    }

    foreach (var loaded in stale)
    {
      loaded.Dispose();
    }
  }

  private void Retire(Loaded loaded)
  {
    lock (refreshing)
    {
      if (!retired.Remove(loaded))
      {
        return;
      }
    }

    loaded.Dispose();
  }

  private IEnumerable<PmTilesArchive> OpenArchives(GeodataFolders folders)
  {
    foreach (var file in ArchiveFiles(folders))
    {
      PmTilesArchive? archive = null;
      try
      {
        archive = PmTilesArchive.Open(file);
      }
      catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
      {
        Report(new GeodataLoadReport($"map:{Path.GetFileName(file)}", "failed", file, 0, false, ex.Message));
      }

      if (archive is not null)
      {
        yield return archive;
      }
    }
  }

  private T? LoadIndexed<T>(string dataset, string? source, string indexName, Func<string, string, T> load)
          where T : class
  {
    if (source is null)
    {
      Report(new GeodataLoadReport(dataset, "missing", null, 0, false, null));
      return null;
    }

    var indexPath = Path.Combine(Options.IndexRoot, indexName);
    var fresh = File.Exists(indexPath) ? File.GetLastWriteTimeUtc(indexPath) : (DateTime?)null;
    var watch = Stopwatch.StartNew();
    try
    {
      var loaded = load(source, indexPath);
      var fromIndex = fresh is not null && File.GetLastWriteTimeUtc(indexPath) == fresh;
      Report(new GeodataLoadReport(dataset, "loaded", source, watch.Elapsed.TotalSeconds, fromIndex, null));
      return loaded;
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException or FormatException or JsonException or KeyNotFoundException)
    {
      Report(new GeodataLoadReport(dataset, "failed", source, watch.Elapsed.TotalSeconds, false, ex.Message));
      return null;
    }
  }

  private T? LoadFile<T>(string dataset, string? source, Func<string, T?> load)
          where T : class
  {
    if (source is null)
    {
      Report(new GeodataLoadReport(dataset, "missing", null, 0, false, null));
      return null;
    }

    var watch = Stopwatch.StartNew();
    try
    {
      var loaded = load(source);
      Report(new GeodataLoadReport(dataset, loaded is null ? "missing" : "loaded", source, watch.Elapsed.TotalSeconds, false, null));
      return loaded;
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or KeyNotFoundException)
    {
      Report(new GeodataLoadReport(dataset, "failed", source, watch.Elapsed.TotalSeconds, false, ex.Message));
      return null;
    }
  }

  private void Report(GeodataLoadReport report)
  {
    lock (reports)
    {
      reports[report.Dataset] = report;
    }
  }

  private static string TileTypeName(byte type) => type switch
  {
    1 => "mvt",
    2 => "png",
    3 => "jpeg",
    4 => "webp",
    5 => "avif",
    _ => "unknown",
  };
}
