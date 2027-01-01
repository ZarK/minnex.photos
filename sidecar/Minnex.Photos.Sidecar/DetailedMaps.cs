using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Where the detailed map of the photos' areas stands, as the Library and Settings show it. <see cref="State"/> is
/// <c>off</c> (this run does not go online), <c>none</c> (every area with photos has a detailed map, or the user said not
/// now), <c>checking</c> (finding the areas locally), <c>offer</c> (<see cref="Areas"/> areas can be downloaded;
/// <see cref="Bytes"/> is 0 until a download starts), <c>downloading</c> (<see cref="Done"/> of <see cref="Bytes"/>) or
/// <c>failed</c> (<see cref="Problem"/> says why). <see cref="Automatic"/>: new areas are downloaded without asking.
/// <see cref="Version"/>: the version of the detailed map the maps read, 0 when there is none; it changes once a
/// download is in the map archives. <see cref="Regions"/>: offline country names (or rounded coordinates when country
/// outlines are unavailable) for the offered or downloading areas.
/// </summary>
public sealed record DetailedMapsStatus(string State, int Areas, long Bytes, long Done, bool Automatic, string? Problem, int Version, IReadOnlyList<string>? Regions = null);

/// <summary>
/// The detailed map of the areas around photos that no map pack draws at street level (abroad, for the Nordic map). The
/// engine finds those areas locally from the photos' own positions without contacting the network, and only after the
/// user's yes (or when automatic downloads are turned on) reads the index of the map server's newest build and downloads
/// only those tiles into one archive with the areas downloaded before. The user can let new areas be downloaded without
/// asking, or say not now to the areas offered. It is kept in the state folder of this computer, apart from every
/// library, in a folder of its own for each version, and the photos in new areas are named again from it.
/// </summary>
public sealed class DetailedMaps : IDisposable
{
  public const string Off = "off";
  public const string None = "none";
  public const string Checking = "checking";
  public const string Offer = "offer";
  public const string Downloading = "downloading";
  public const string Failed = "failed";

  /// <summary>The choices of this computer: the version of the map in use, the areas not wanted and whether new areas come by themselves.</summary>
  public const string ChoicesFile = "choices.json";

  /// <summary>How long the areas of the photos found are trusted before they are looked for again.</summary>
  public TimeSpan AreasFor { get; init; } = TimeSpan.FromSeconds(30);

  private readonly string databasePath;
  private readonly GeodataService geodata;
  private readonly HttpClient? http;
  private readonly MapServer server;
  private readonly Func<CancellationToken, Task> downloaded;
  private readonly CountryGazetteerSync? gazetteers;
  private readonly CancellationTokenSource stopping = new();
  private readonly object gate = new();

  private Choices choices;
  private IReadOnlySet<MapCell>? wanted;
  private IReadOnlyList<string>? wantedRegions;
  private long wantedAt;
  private MapExtractPlan? plan;
  private (IReadOnlySet<MapCell> Cells, string Problem)? failure;
  private Task? work;
  private string working = Checking;
  private bool checking;
  private bool downloadRequested;
  private bool rechecking;
  private long done;
  private int inUse;

  /// <param name="root">The folder of the detailed maps in the state folder.</param>
  /// <param name="http">The client the map server is reached with; null when this run does not go online.</param>
  /// <param name="downloaded">Told after a new version of the map is in use: loads the geodata again and names the photos in new areas again.</param>
  /// <param name="gazetteers">Optional automatic country gazetteer sync run whenever automatic downloads are enabled.</param>
  public DetailedMaps(string root, string databasePath, GeodataService geodata, HttpClient? http, MapServer? server = null, Func<CancellationToken, Task>? downloaded = null, CountryGazetteerSync? gazetteers = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(root);
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    Root = root;
    this.databasePath = databasePath;
    this.geodata = geodata ?? throw new ArgumentNullException(nameof(geodata));
    this.http = http;
    this.server = server ?? MapServer.Protomaps;
    this.downloaded = downloaded ?? (_ => Task.CompletedTask);
    this.gazetteers = gazetteers;
    choices = Choices.Read(Path.Combine(root, ChoicesFile));
    RemoveOtherVersions();
    inUse = Folder is null ? 0 : choices.Version;
  }

  public string Root { get; }

  /// <summary>The folder of the version of the map in use; null before the first download.</summary>
  public string? Folder
  {
    get
    {
      var version = Volatile.Read(ref choices).Version;
      var folder = version > 0 ? Path.Combine(Root, version.ToString(CultureInfo.InvariantCulture)) : null;
      return folder is not null && File.Exists(Path.Combine(folder, DetailedAreas.ArchiveName)) ? folder : null;
    }
  }

  /// <summary>Where the map stands now. When the areas were found a while ago they are looked for again locally in the background without contacting the map server.</summary>
  public DetailedMapsStatus Status()
  {
    lock (gate)
    {
      if (http is null)
      {
        return Said(Off);
      }

      if (work is { IsCompleted: false })
      {
        // A look again at areas already known says what was known until it is done.
        return rechecking && wanted is not null ? Settled(start: false) : Said(working);
      }

      if (wanted is null || Environment.TickCount64 - wantedAt >= AreasFor.TotalMilliseconds)
      {
        var known = wanted is not null;
        Start(Checking, CheckAsync, isCheck: true);
        rechecking = known;
        return known ? Settled(start: false) : Said(Checking);
      }

      return Settled();
    }
  }

  /// <summary>At the start, when new areas are downloaded without asking: looks for them.</summary>
  public void StartIfAutomatic()
  {
    if (choices.Automatic)
    {
      _ = Status();
    }
  }

  /// <summary>The areas of the photos are looked for again at the next status, for a change the next reader must see.</summary>
  public void Forget()
  {
    lock (gate)
    {
      wantedAt = long.MinValue / 2;
    }
  }

  /// <summary>Downloads the areas offered; plans their tile ranges on the map server once the user asks to download.</summary>
  public DetailedMapsStatus Download()
  {
    lock (gate)
    {
      if (http is null)
      {
        return Said(Off);
      }

      if (work is { IsCompleted: false })
      {
        if (working == Downloading)
        {
          return Said(Downloading);
        }

        if (checking)
        {
          failure = null;
          downloadRequested = true;
          working = Downloading;
          rechecking = false;
          return Said(Downloading);
        }
      }

      failure = null;
      if (plan is { } offered && wanted is { Count: > 0 } cells && cells.SetEquals(offered.Cells))
      {
        Start(Downloading, cancellationToken => DownloadAsync(offered, cancellationToken));
        return Said(Downloading);
      }

      plan = null;
      Start(Downloading, cancellationToken => CheckAsync(cancellationToken, downloadAfter: true));
      return Said(Downloading);
    }
  }

  /// <summary>Not now: the areas offered are not offered again; areas with new photos are.</summary>
  public DetailedMapsStatus Decline()
  {
    lock (gate)
    {
      if (wanted is { Count: > 0 } cells && work is not { IsCompleted: false })
      {
        Save(choices with { Declined = [.. choices.Declined.Union(cells)] });
        wanted = new HashSet<MapCell>();
        wantedRegions = null;
        plan = null;
        failure = null;
      }

      return Status();
    }
  }

  /// <summary>Whether new areas are downloaded without asking.</summary>
  public DetailedMapsStatus SetAutomatic(bool automatic)
  {
    lock (gate)
    {
      Save(choices with { Automatic = automatic });
      if (automatic)
      {
        wanted = null;
        wantedRegions = null;
        wantedAt = long.MinValue / 2;
        plan = null;
        if (work is { IsCompleted: false } && working == Checking && !checking)
        {
          Start(Checking, CheckAsync, isCheck: true);
          return Said(Checking);
        }
      }

      return Status();
    }
  }

  /// <summary>The work running now (finding the areas or downloading them); done when none runs.</summary>
  internal Task Working
  {
    get
    {
      lock (gate)
      {
        return work ?? Task.CompletedTask;
      }
    }
  }

  public void Dispose()
  {
    stopping.Cancel();
    stopping.Dispose();
  }

  private DetailedMapsStatus Said(string state) => new(
      state,
      state == Downloading ? plan?.Cells.Count ?? wanted?.Count ?? 0 : wanted?.Count ?? 0,
      plan is { } sized && (state == Downloading || (wanted is { } cells && cells.SetEquals(sized.Cells))) ? sized.Bytes : 0,
      state == Downloading ? Interlocked.Read(ref done) : 0,
      choices.Automatic,
      null,
      Volatile.Read(ref inUse),
      state is Offer or Downloading or Failed && wantedRegions is { Count: > 0 } ? wantedRegions : null);

  /// <summary>What the areas known say; with <paramref name="start"/>, automatic downloads start when enabled.</summary>
  private DetailedMapsStatus Settled(bool start = true)
  {
    if (wanted is not { Count: > 0 } cells)
    {
      return Said(None);
    }

    if (failure is { } failed && failed.Cells.SetEquals(cells))
    {
      return Said(Failed) with { Problem = failed.Problem };
    }

    if (!choices.Automatic)
    {
      return Said(Offer);
    }

    if (!start)
    {
      return Said(Checking);
    }

    if (plan is { } offered && cells.SetEquals(offered.Cells))
    {
      Start(Downloading, cancellationToken => DownloadAsync(offered, cancellationToken));
      return Said(Downloading);
    }

    Start(Checking, CheckAsync, isCheck: true);
    return Said(Checking);
  }

  private void Start(string state, Func<CancellationToken, Task> run, bool isCheck = false)
  {
    working = state;
    checking = isCheck;
    downloadRequested = false;
    rechecking = false;
    Interlocked.Exchange(ref done, 0);
    var token = stopping.Token;
    work = Task.Run(async () =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      try
      {
        await run(token).ConfigureAwait(false);
      }
      catch (OperationCanceledException) when (token.IsCancellationRequested)
      {
        lock (gate)
        {
          if (isCheck)
          {
            checking = false;
            downloadRequested = false;
          }
        }
      }
      catch (Exception ex)
      {
        string action;
        lock (gate)
        {
          if (isCheck)
          {
            checking = false;
            downloadRequested = false;
          }

          action = working == Downloading ? "downloaded" : "checked";
          failure = (wanted ?? new HashSet<MapCell>(), ex is TaskCanceledException ? "The map server did not answer in time." : ex.Message);
        }

        Console.Error.WriteLine($"The detailed map could not be {action}: {ex.Message}");
      }
    });
  }

  /// <summary>Finds the areas of the photos that no map draws at street level and that were not declined; contacts the map server only when downloading.</summary>
  private async Task CheckAsync(CancellationToken cancellationToken) => await CheckAsync(cancellationToken, downloadAfter: false).ConfigureAwait(false);

  private async Task CheckAsync(CancellationToken cancellationToken, bool downloadAfter)
  {
    var found = await Task.Run(() =>
    {
      using var _ = PipelineSqlite.BeginBackgroundScope();
      return FindWanted();
    }, cancellationToken).ConfigureAwait(false);
    var resolvedRegions = found is { Count: > 0 }
        ? await ResolveRegionsAsync(found, cancellationToken).ConfigureAwait(false)
        : null;
    MapExtractPlan? known;
    bool shouldDownload;
    bool automatic;
    lock (gate)
    {
      wanted = found;
      wantedRegions = resolvedRegions;
      wantedAt = Environment.TickCount64;
      if (plan is not null && (found is null || !found.SetEquals(plan.Cells)))
      {
        plan = null;
      }

      automatic = choices.Automatic;
      shouldDownload = downloadAfter || downloadRequested || automatic;
      downloadRequested = false;
      checking = false;
      known = plan;
      if (shouldDownload && found is { Count: > 0 })
      {
        working = Downloading;
        rechecking = false;
      }
    }

    if (automatic && found is not null && gazetteers is not null)
    {
      try
      {
        await gazetteers.CheckAsync(cancellationToken).ConfigureAwait(false);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        Console.Error.WriteLine($"Automatic country gazetteer check failed: {ex.Message}");
      }
    }

    if (found is null || found.Count == 0 || !shouldDownload)
    {
      return;
    }

    OnlineMapArchive? online = null;
    if (known is null || !found.SetEquals(known.Cells))
    {
      var build = await server.NewestBuildAsync(http!, cancellationToken).ConfigureAwait(false);
      online = await OnlineMapArchive.OpenAsync(http!, server.Archive(build), cancellationToken).ConfigureAwait(false);
      known = await MapExtract.PlanAsync(online, build, found.ToArray(), DetailedAreas.Read(Folder), cancellationToken).ConfigureAwait(false);
      lock (gate)
      {
        plan = known;
        failure = null;
      }
    }

    await DownloadAsync(known, cancellationToken, online).ConfigureAwait(false);
  }

  /// <summary>
  /// Resolves distinct offline country names for the offered map cells, ordered by cell count descending.
  /// Falls back to rounded coordinates when offline country polygons are unavailable or match no cell.
  /// </summary>
  private async Task<IReadOnlyList<string>> ResolveRegionsAsync(IReadOnlySet<MapCell> cells, CancellationToken cancellationToken)
  {
    AdminRegions? adminRegions = null;
    CountryList? countries = null;
    try
    {
      adminRegions = await geodata.Regions.WaitAsync(cancellationToken).ConfigureAwait(false);
      if (adminRegions is not null)
      {
        countries = await geodata.Countries.WaitAsync(cancellationToken).ConfigureAwait(false);
      }
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch
    {
      adminRegions = null;
    }

    if (adminRegions is not null)
    {
      var counts = new Dictionary<string, int>(StringComparer.Ordinal);
      foreach (var cell in cells)
      {
        if (adminRegions.Nearby(cell.Lat, cell.Lon) is not { } region)
        {
          continue;
        }

        var name = countries?.Name(region.CountryCode) ?? region.CountryName;
        if (!string.IsNullOrWhiteSpace(name))
        {
          counts[name] = counts.GetValueOrDefault(name) + 1;
        }
      }

      if (counts.Count > 0)
      {
        return counts
            .OrderByDescending(entry => entry.Value)
            .ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => entry.Key)
            .ToArray();
      }
    }

    return cells
        .OrderBy(cell => cell.Lat5)
        .ThenBy(cell => cell.Lon5)
        .Select(FormatCoordinate)
        .Distinct(StringComparer.Ordinal)
        .ToArray();
  }

  private static string FormatCoordinate(MapCell cell) =>
      string.Create(
          CultureInfo.InvariantCulture,
          $"{Math.Abs(cell.Lat):0.0}°{(cell.Lat >= 0 ? "N" : "S")}, {Math.Abs(cell.Lon):0.0}°{(cell.Lon >= 0 ? "E" : "W")}");

  /// <summary>The areas of the photos to offer; null while the geodata does not know its map packs.</summary>
  private IReadOnlySet<MapCell>? FindWanted()
  {
    if (!geodata.KnowsItsData)
    {
      return null;
    }

    IReadOnlySet<MapCell> cells;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      cells = MapAreas.OfPhotos(connection);
    }

    var held = DetailedAreas.Read(Folder).Builds;
    var declined = choices.Declined.ToHashSet();
    var detailed = new List<PmTilesArchive>();
    try
    {
      foreach (var file in geodata.StreetMapFiles())
      {
        detailed.Add(PmTilesArchive.Open(file));
      }

      return cells.Where(cell => !held.ContainsKey(cell) && !declined.Contains(cell) && !MapAreas.Covered(cell, detailed)).ToHashSet();
    }
    finally
    {
      foreach (var archive in detailed)
      {
        archive.Dispose();
      }
    }
  }

  private async Task DownloadAsync(MapExtractPlan offered, CancellationToken cancellationToken, OnlineMapArchive? opened = null)
  {
    var online = opened ?? await OnlineMapArchive.OpenAsync(http!, server.Archive(offered.Build), cancellationToken).ConfigureAwait(false);
    var held = Folder;
    var version = Math.Max(choices.Version, Directory.Exists(Root) ? Versions().DefaultIfEmpty(0).Max() : 0) + 1;
    var folder = Path.Combine(Root, version.ToString(CultureInfo.InvariantCulture));
    try
    {
      await MapExtract.WriteAsync(online, offered, held, DetailedAreas.Read(held), folder, bytes => Interlocked.Exchange(ref done, bytes), cancellationToken).ConfigureAwait(false);
    }
    catch
    {
      TryRemove(folder);
      throw;
    }

    lock (gate)
    {
      Save(choices with { Version = version });
      wanted = null;
      wantedRegions = null;
      plan = null;
    }

    try
    {
      await downloaded(cancellationToken).ConfigureAwait(false);
    }
    finally
    {
      // The version saved is the one the geodata reads from now on, also when what follows the download failed; the
      // version it replaced stays until the next start, as the geodata may still read it.
      Volatile.Write(ref inUse, version);
    }

    // The geodata reads the version it replaced for a while after it loaded the new one.
    RemoveOtherVersions();
    _ = Task.Delay(RemoveAfter, cancellationToken).ContinueWith(waited =>
    {
      if (waited.IsCompletedSuccessfully)
      {
        RemoveOtherVersions();
      }
    }, TaskScheduler.Default);
  }

  /// <summary>How long after a download the version it replaced is removed, when the geodata still read it at once.</summary>
  private static readonly TimeSpan RemoveAfter = TimeSpan.FromMinutes(3);

  private IEnumerable<int> Versions() => Directory.EnumerateDirectories(Root)
      .Select(path => int.TryParse(Path.GetFileName(path), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0)
      .Where(number => number > 0);

  /// <summary>The folders of other versions than the one in use: made by a download that did not end, or replaced by a newer one.</summary>
  private void RemoveOtherVersions()
  {
    if (!Directory.Exists(Root))
    {
      return;
    }

    foreach (var version in Versions().Where(version => version != choices.Version).ToArray())
    {
      TryRemove(Path.Combine(Root, version.ToString(CultureInfo.InvariantCulture)));
    }
  }

  // A version another engine of this computer still reads stays until the next time.
  private static void TryRemove(string folder)
  {
    try
    {
      if (Directory.Exists(folder))
      {
        Directory.Delete(folder, recursive: true);
      }
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
    }
  }

  private void Save(Choices next)
  {
    Directory.CreateDirectory(Root);
    var path = Path.Combine(Root, ChoicesFile);
    var writing = path + ".part";
    File.WriteAllText(writing, next.ToJson());
    File.Move(writing, path, overwrite: true);
    Volatile.Write(ref choices, next);
  }

  /// <summary>The choices of this computer about its detailed map.</summary>
  private sealed record Choices(int Version, IReadOnlyList<MapCell> Declined, bool Automatic)
  {
    public static Choices Read(string path)
    {
      try
      {
        if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject node)
        {
          return new Choices(
              node["version"]?.GetValue<int>() ?? 0,
              (node["declined"]?.AsArray() ?? []).Select(cell => new MapCell(cell![0]!.GetValue<int>(), cell[1]!.GetValue<int>())).ToArray(),
              node["automatic"]?.GetValue<bool>() ?? false);
        }
      }
      catch (Exception ex) when (ex is JsonException or InvalidOperationException or NullReferenceException or FormatException or IOException or IndexOutOfRangeException)
      {
        Console.Error.WriteLine($"The choices about the detailed map could not be read, so none are kept: {ex.Message}");
      }

      return new Choices(0, [], false);
    }

    public string ToJson() => new JsonObject
    {
      ["version"] = Version,
      ["declined"] = new JsonArray(Declined.Select(cell => (JsonNode)new JsonArray(cell.Lat5, cell.Lon5)).ToArray()),
      ["automatic"] = Automatic,
    }.ToJsonString();
  }
}
