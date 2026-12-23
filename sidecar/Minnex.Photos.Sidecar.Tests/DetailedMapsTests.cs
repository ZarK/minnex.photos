using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using static GeodataTestSupport;
using static StoryTestSupport;

/// <summary>
/// The detailed map of the areas around photos that no map pack draws at street level: the areas of a library's photos,
/// their size from the index of a map server's newest build, the download of only their tiles into one archive with the
/// areas downloaded before, the naming again of the photos in new areas, and a trip abroad whose every stop has the name
/// its day header has. The map server is a fixture archive answered by range, offline.
/// </summary>
internal static class DetailedMapsTests
{
  /// <summary>Five places of a road trip in Scotland; the map has each town's label 300 m north of where the photos were taken.</summary>
  private static readonly (string Town, double Lat, double Lon)[] Trip =
  [
    ("Edinburgh", 55.9533, -3.1883),
    ("Pitlochry", 56.7036, -3.7290),
    ("Braemar", 57.0066, -3.3970),
    ("Inverness", 57.4778, -4.2247),
    ("Fort William", 56.8198, -5.1052),
  ];

  private static readonly (string Town, double Lat, double Lon) Oban = ("Oban", 56.4152, -5.4718);
  private static readonly (string Town, double Lat, double Lon) Glasgow = ("Glasgow", 55.8642, -4.2518);

  /// <summary>Home, which the map pack of the Nordics draws at street level.</summary>
  private static readonly (double Lat, double Lon) Oslo = (59.91, 10.75);

  /// <summary>A place on the server's map where no photo was taken.</summary>
  private static readonly (double Lat, double Lon) Crete = (35.3, 25.1);

  private const string Build = "20261101";

  private static readonly MapServer Server = new(new Uri("https://maps.test/builds.json"), build => new Uri($"https://maps.test/{build}.pmtiles"));

  public static async Task RunAsync()
  {
    var root = TempDirectory("detailed-maps");
    try
    {
      var regions = Path.Combine(root, "regions");
      var streets = Path.Combine(root, "streets");
      Directory.CreateDirectory(regions);
      Directory.CreateDirectory(streets);
      File.WriteAllText(Path.Combine(regions, "ne_10m_admin_1_fixture.geojson"), RegionsGeoJson(
          ("GBR-SCT", "Scotland", "GB", "United Kingdom", 54.6, -8, 60.9, -0.7),
          ("NOR-TEST", "Testregion", "NO", "Norway", 59, 9, 61, 12)));
      WriteStreetMap(Path.Combine(streets, "nordics-z15.pmtiles"));
      var world = Path.Combine(root, "world.pmtiles");
      WriteWorld(world);
      PmTilesWriterWritesLeafDirectoriesAndRuns(Path.Combine(root, "written.pmtiles"));
      await ATripAbroadIsNamedAtEveryStopFromTheDetailedMapAsync(root, regions, streets, world);
      await AMapServerThatIgnoresRangesIsRefusedAsync(root, regions, streets, world);
      await DownloadDuringLocalCheckStillCompletesAsync(root, regions, streets, world);
      await AVersionIsNamedWhenWhatFollowsTheDownloadFailsAsync(root, regions, streets, world);
      await AMapServerIsReadOnlyAsFarAsAMapArchiveGoesAsync(world);
      await OfferFallsBackToCoordinatesWithoutOfflineRegionsAsync(root, streets, world);
      WithoutTheNetworkNothingIsOffered(root, regions, streets);
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  private static async Task ATripAbroadIsNamedAtEveryStopFromTheDetailedMapAsync(string root, string regions, string streets, string world)
  {
    DetailedMaps? maps = null;
    using var library = new PlacesTestLibrary(index => new GeodataOptions(() => new GeodataFolders(Regions: regions, Maps: [streets]), index) { DetailFolder = () => maps?.Folder });
    var photos = new List<string>();
    for (var day = 0; day < Trip.Length; day++)
    {
      var (_, lat, lon) = Trip[day];
      photos.Add(library.AddItem($"2023-06-{12 + day:00}T10:00:00", lat, lon));
      photos.Add(library.AddItem($"2023-06-{12 + day:00}T11:00:00", North(lat, lon, 100).Lat, lon));
    }

    var home = library.AddItem("2023-06-20T10:00:00", Oslo.Lat, Oslo.Lon);
    library.Name([.. photos, home]);
    AddTrip(library, photos);
    var queries = new StoryQueries(library.Path);
    Check(Towns(queries).All(town => town is null), "With the map packs alone the stops of a trip in Scotland have no town: no pack draws it at street level.");

    var server = new FixtureMapServer(world);
    using var http = new HttpClient(server);
    var versionsWhileLoading = new List<int>();
    maps = new DetailedMaps(Path.Combine(root, "maps-trip"), library.Path, library.Geodata, http, Server, _ =>
    {
      versionsWhileLoading.Add(maps!.Status().Version);
      library.Geodata.RefreshDetail();
      return Task.CompletedTask;
    });
    try
    {
      await TheTripIsNamedAfterTheDownloadAsync(library, maps, server, world, photos, home, queries);
      await MoreAreasJoinTheMapAsync(library, maps, server, world);
      Check(versionsWhileLoading.SequenceEqual([0, 1]), $"The status names a new version only once the maps read it: {string.Join(", ", versionsWhileLoading)}.");
    }
    finally
    {
      maps.Dispose();
    }

    // A version left by a download that did not end is removed at the next start.
    var left = Path.Combine(root, "maps-trip", "99");
    Directory.CreateDirectory(left);
    File.WriteAllText(Path.Combine(left, "tiles.download"), "partial");
    using (var again = new DetailedMaps(Path.Combine(root, "maps-trip"), library.Path, library.Geodata, http: null, Server))
    {
      Check(!Directory.Exists(left), "A version of the map that is not in use is removed at the start.");
      Equal(again.Status().Version, 2, "At the start the status names the version of the map in use.");
    }
  }

  private static async Task TheTripIsNamedAfterTheDownloadAsync(PlacesTestLibrary library, DetailedMaps maps, FixtureMapServer server, string world, List<string> photos, string home, StoryQueries queries)
  {
    maps.StartIfAutomatic();
    var offer = await SettleAsync(maps);
    Equal(offer.State, DetailedMaps.Offer, "The areas of the photos abroad are offered.");
    Equal(offer.Areas, Trip.Length, "One area for each place of the trip; home has a detailed map of its own.");
    Check(offer.Regions is { Count: 1 } && offer.Regions[0] == "United Kingdom", $"Offer resolves offline country name: {string.Join(", ", offer.Regions ?? [])}.");
    Equal(offer.Bytes, 0L, "No size probe runs before the user chooses to download.");
    Equal(offer.Version, 0, "Before the first download there is no version of the map.");
    Equal(server.Requests.Count, 0, "Status makes zero external HTTP requests before explicit download.");
    Equal(server.BuildLists, 0, "The build list is not requested before explicit download.");
    Equal(server.Ranges.Count, 0, "No HTTP range probes run before explicit download.");

    maps.Forget();
    var rechecked = await SettleAsync(maps);
    Equal(rechecked.State, DetailedMaps.Offer, "Rechecking local areas stays in the offer state.");
    Equal(rechecked.Areas, Trip.Length, "Rechecking reports the same local areas.");
    Equal(rechecked.Bytes, 0L, "Rechecking keeps byte count at zero without probing the server.");
    Equal(server.Requests.Count, 0, "Repeated status checks and rechecks make zero external HTTP requests.");

    var downloading = maps.Download();
    Equal(downloading.State, DetailedMaps.Downloading, "Download starts the download.");
    var done = await SettleAsync(maps);
    Equal(done.State, DetailedMaps.None, "Once downloaded, no area is offered.");
    Equal(done.Version, 1, "The status names the version of the map the download made.");
    Equal(server.BuildLists, 1, "The newest build is asked for once when downloading.");
    Check(server.Ranges.Count > 0, "Explicit download reads the archive by HTTP range.");
    Check(server.Requests.All(req => req.Uri == Server.Builds || req.Uri == Server.Archive(Build)), "Download requests only the build list and archive without dates or photo coordinates.");
    Check(maps.Folder is { } folder && DetailedAreas.Read(folder).Builds.Count == Trip.Length && DetailedAreas.Read(folder).Builds.Values.All(build => build == Build), "The map keeps its areas, each with the build it came from.");
    using (var detail = PmTilesArchive.Open(Path.Combine(maps.Folder!, DetailedAreas.ArchiveName)))
    {
      var (x, y) = PmTilesArchive.TileOf(Crete.Lat, Crete.Lon, MapLabels.LabelZoom);
      Check(!detail.HasTile(MapLabels.LabelZoom, x, y), "A tile where no photo was taken is not in the detailed map.");
      Check(detail.Header.MinZoom == MapAreas.MinZoom && detail.Header.MaxZoom == MapAreas.MaxZoom && detail.ReadMetadata().Contains("Fixture contributors", StringComparison.Ordinal), "The detailed map has the zooms of street level and the server's attribution.");
    }

    Check(library.Geodata.Archives().Count(archive => archive.Detail) == 1, "The geodata reads the downloaded map with the packs.");
    using (var connection = library.Open())
    {
      var (_, fromGeodata) = PlaceDerivation.NamedByOtherVersions(connection, library.Geodata);
      Check(fromGeodata.ToHashSet().SetEquals(photos), "Only the photos in the new areas are named again; home is not.");
    }

    library.Name([.. photos, home]);
    var towns = Towns(queries);
    Check(towns.SequenceEqual(Trip.Select(place => place.Town)), $"Every stop of the trip has its town: {string.Join(", ", towns)}.");
    Check(towns.SequenceEqual(DayHeaders(library, photos)), "The stops have the names the day headers have.");
    var stop = queries.TripLegsOf("trip_uk")!["days"]![0]!["stops"]![0]!;
    Check(stop["count"]!.GetValue<int>() == 2 && stop["place"]!["county"]!.GetValue<string>() == "Scotland", "A stop says how many photos it holds and its county.");
  }

  /// <summary>Not now keeps areas from being offered again; a new area is offered alone without contacting the server, and the next map keeps the tiles of the first.</summary>
  private static async Task MoreAreasJoinTheMapAsync(PlacesTestLibrary library, DetailedMaps maps, FixtureMapServer server, string world)
  {
    var requestsAfterFirstDownload = server.Requests.Count;
    var oban = library.AddItem("2023-06-18T10:00:00", Oban.Lat, Oban.Lon);
    library.Name(oban);
    maps.Forget();
    var offer = await SettleAsync(maps);
    Check(offer.State == DetailedMaps.Offer && offer.Areas == 1 && offer.Bytes == 0, $"A photo from a new place abroad brings an offer of its area alone without probing size: {offer}.");
    Equal(server.Requests.Count, requestsAfterFirstDownload, "Discovering a new area abroad makes zero external HTTP requests.");
    Equal(maps.Decline().State, DetailedMaps.None, "Not now: the area is not offered.");
    maps.Forget();
    Equal((await SettleAsync(maps)).State, DetailedMaps.None, "Nor when its areas are looked for again.");
    Equal(server.Requests.Count, requestsAfterFirstDownload, "Declining an area makes zero external HTTP requests.");

    var glasgow = library.AddItem("2023-06-19T10:00:00", Glasgow.Lat, Glasgow.Lon);
    library.Name(glasgow);
    maps.Forget();
    var first = maps.Folder!;
    var glasgowOffer = await SettleAsync(maps);
    Check(glasgowOffer.State == DetailedMaps.Offer && glasgowOffer.Areas == 1 && glasgowOffer.Bytes == 0, $"A newly added area is offered locally without probing the server: {glasgowOffer}.");
    Equal(server.Requests.Count, requestsAfterFirstDownload, "Offering a newly added area makes zero external HTTP requests.");
    var heldIds = MapAreas.TileIds(DetailedAreas.Read(first).Builds.Keys).ToHashSet();
    var newOnly = MapAreas.TileIds([MapCell.Of(Glasgow.Lat, Glasgow.Lon)]).Where(id => !heldIds.Contains(id)).ToArray();
    Check(newOnly.Length < MapAreas.TileIds([MapCell.Of(Glasgow.Lat, Glasgow.Lon)]).Length, "The new area shares tiles with the earlier ones, which are not downloaded again.");

    using (var held = PmTilesArchive.Open(Path.Combine(first, DetailedAreas.ArchiveName)))
    {
      maps.SetAutomatic(true);
      Equal((await SettleAsync(maps)).State, DetailedMaps.None, "With new areas downloaded without asking, the new area is downloaded.");
      Check(server.Requests.Count > requestsAfterFirstDownload, "Explicit automatic opt-in downloads the new area from the server.");
      Check(maps.Folder != first, "A new version of the map is in a folder of its own.");
      Equal(maps.Status().Version, 2, "A download the user did not start is seen by the version it made.");
      var areas = DetailedAreas.Read(maps.Folder).Builds.Keys.ToHashSet();
      Check(areas.Contains(MapCell.Of(Glasgow.Lat, Glasgow.Lon)) && !areas.Contains(MapCell.Of(Oban.Lat, Oban.Lon)) && areas.Count == Trip.Length + 1, "The new map holds the earlier areas and the new one, not the one turned down.");
      using var joined = PmTilesArchive.Open(Path.Combine(maps.Folder!, DetailedAreas.ArchiveName));
      var (x, y) = PmTilesArchive.TileOf(North(Trip[0].Lat, Trip[0].Lon, 300).Lat, Trip[0].Lon, MapLabels.LabelZoom);
      Check(joined.ReadTile(MapLabels.LabelZoom, x, y) is { } tile && tile.SequenceEqual(held.ReadTile(MapLabels.LabelZoom, x, y)!), "The tiles of the earlier areas are in the new map as they were.");
    }

    library.Name(glasgow);
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT p.town FROM item_places ip JOIN places p ON p.id = ip.place_id WHERE ip.minnex_item_id = $id;";
    command.Parameters.AddWithValue("$id", glasgow);
    Equal(command.ExecuteScalar() as string, Glasgow.Town, "A photo in the new area is named from the new map.");
  }

  private static async Task AMapServerThatIgnoresRangesIsRefusedAsync(string root, string regions, string streets, string world)
  {
    using var library = new PlacesTestLibrary(index => new GeodataOptions(() => new GeodataFolders(Regions: regions, Maps: [streets]), index));
    var photo = library.AddItem("2023-06-12T10:00:00", Trip[0].Lat, Trip[0].Lon);
    library.Name(photo);
    var server = new FixtureMapServer(world, honoursRanges: false);
    using var http = new HttpClient(server);
    using var maps = new DetailedMaps(Path.Combine(root, "maps-whole"), library.Path, library.Geodata, http, Server);
    var offer = await SettleAsync(maps);
    Equal(offer.State, DetailedMaps.Offer, "A misbehaving server is not contacted before explicit download.");
    Equal(server.Requests.Count, 0, "Zero requests hit the map server before Download is called.");
    Equal(maps.Download().State, DetailedMaps.Downloading, "Download starts once the user explicitly requests it.");
    var failed = await SettleAsync(maps);
    Check(failed.State == DetailedMaps.Failed && failed.Problem!.Contains("did not send the part", StringComparison.Ordinal), $"A server that sends its whole archive for a part of it is refused: {failed.Problem}.");
    Check(maps.Folder is null, "Nothing is kept from it.");
  }

  private static async Task DownloadDuringLocalCheckStillCompletesAsync(string root, string regions, string streets, string world)
  {
    using var library = new PlacesTestLibrary(index => new GeodataOptions(() => new GeodataFolders(Regions: regions, Maps: [streets]), index));
    library.Name(library.AddItem("2023-06-12T10:00:00", Trip[0].Lat, Trip[0].Lon));
    var server = new FixtureMapServer(world);
    using var http = new HttpClient(server);
    using var maps = new DetailedMaps(Path.Combine(root, "maps-concurrent"), library.Path, library.Geodata, http, Server);
    _ = maps.Status();
    var downloading = maps.Download();
    Equal(downloading.State, DetailedMaps.Downloading, "Calling Download during a local status check transitions straight to downloading.");
    var done = await SettleAsync(maps);
    Equal(done.State, DetailedMaps.None, "The download completes cleanly.");
    Equal(done.Version, 1, "The downloaded archive becomes active.");
    Check(server.BuildLists == 1 && maps.Folder is not null, "The archive was fetched once and cached.");
  }

  /// <summary>A download whose naming again fails still names the version it saved, so the maps read its archive.</summary>
  private static async Task AVersionIsNamedWhenWhatFollowsTheDownloadFailsAsync(string root, string regions, string streets, string world)
  {
    DetailedMaps? maps = null;
    using var library = new PlacesTestLibrary(index => new GeodataOptions(() => new GeodataFolders(Regions: regions, Maps: [streets]), index) { DetailFolder = () => maps?.Folder });
    library.Name(library.AddItem("2023-06-12T10:00:00", Trip[0].Lat, Trip[0].Lon));
    using var http = new HttpClient(new FixtureMapServer(world));
    maps = new DetailedMaps(Path.Combine(root, "maps-after"), library.Path, library.Geodata, http, Server, _ =>
    {
      library.Geodata.RefreshDetail();
      throw new IOException("The photos could not be named again.");
    });
    try
    {
      Equal((await SettleAsync(maps)).State, DetailedMaps.Offer, "The area of the photo abroad is offered.");
      maps.Download();
      await SettleAsync(maps);
      Check(maps.Folder is not null, "The download is kept.");
      Equal(maps.Status().Version, 1, "The status names the version the download saved, also when the naming again after it failed.");
    }
    finally
    {
      maps.Dispose();
    }
  }

  /// <summary>
  /// A map server is read no further than a map archive goes: a part longer than the range asked for, a directory or
  /// metadata length larger than an archive has, a directory that decompresses to more than one can hold, and a list of
  /// builds larger than such a list is are refused, without reading them whole.
  /// </summary>
  private static async Task AMapServerIsReadOnlyAsFarAsAMapArchiveGoesAsync(string world)
  {
    var url = Server.Archive(Build);
    foreach (var unsized in new[] { false, true })
    {
      var server = new FixtureMapServer(world, extra: 1_000_000, unsized: unsized);
      using var http = new HttpClient(server);
      var problem = await ProblemOfAsync(() => OnlineMapArchive.OpenAsync(http, url, default));
      Check(problem?.Contains("another part", StringComparison.Ordinal) == true, $"A part longer than the range asked for is refused ({(unsized ? "without" : "with")} its length said): {problem}.");
      Check(server.Sent.Count == 1 && server.Sent.All(body => body.ReadTo >= 0 && body.ReadTo < body.Size), "It is not read to its end.");
    }

    var hugeRoot = new FixtureMapServer(world, alter: bytes => BitConverter.TryWriteBytes(bytes.AsSpan(16, 8), 0x7FFF_0000UL));
    using (var http = new HttpClient(hugeRoot))
    {
      var problem = await ProblemOfAsync(() => OnlineMapArchive.OpenAsync(http, url, default));
      Check(problem?.Contains("cannot be read", StringComparison.Ordinal) == true, $"A root directory larger than an archive has is refused: {problem}.");
      Check(hugeRoot.Ranges.All(range => range.To - range.From < 16_384), "It is not asked for.");
    }

    using (var http = new HttpClient(new FixtureMapServer(world, alter: bytes => BitConverter.TryWriteBytes(bytes.AsSpan(32, 8), (ulong)OnlineMapArchive.LargestPart + 1))))
    {
      var online = await OnlineMapArchive.OpenAsync(http, url, default);
      var problem = await ProblemOfAsync(() => online.ReadMetadataAsync(default));
      Check(problem?.Contains("cannot be read", StringComparison.Ordinal) == true, $"Metadata larger than an archive has is refused: {problem}.");
    }

    using var packed = new MemoryStream();
    using (var gzip = new GZipStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
    {
      gzip.Write(new byte[OnlineMapArchive.LargestDecompressed + 1]);
    }

    var bomb = packed.ToArray();
    Check(bomb.Length < OnlineMapArchive.LargestPart, "The fixture is small enough to be read.");
    var refused = await ProblemOfAsync(() => Task.FromResult(PmTilesArchive.Decompress(bomb, PmTilesHeader.CompressionGzip, OnlineMapArchive.LargestDecompressed)));
    Check(refused?.Contains("decompresses to more than", StringComparison.Ordinal) == true, $"A directory that decompresses to more than one can hold is refused: {refused}.");
    Equal(PmTilesArchive.Decompress(bomb, PmTilesHeader.CompressionGzip, OnlineMapArchive.LargestDecompressed + 1).Length, OnlineMapArchive.LargestDecompressed + 1, "One within the bound is read whole.");

    using (var http = new HttpClient(new FixtureMapServer(world, longList: true)))
    {
      var problem = await ProblemOfAsync(() => Server.NewestBuildAsync(http, default));
      Check(problem?.Contains("larger than a list of builds", StringComparison.Ordinal) == true, $"A list of builds larger than such a list is is refused: {problem}.");
    }
  }

  /// <summary>The message of the InvalidDataException <paramref name="read"/> throws, or null when it throws none.</summary>
  private static async Task<string?> ProblemOfAsync<T>(Func<Task<T>> read)
  {
    try
    {
      await read();
      return null;
    }
    catch (InvalidDataException ex)
    {
      return ex.Message;
    }
  }

  private static async Task OfferFallsBackToCoordinatesWithoutOfflineRegionsAsync(string root, string streets, string world)
  {
    using var library = new PlacesTestLibrary(index => new GeodataOptions(() => new GeodataFolders(Maps: [streets]), index));
    library.Name(library.AddItem("2023-06-12T10:00:00", 41.9028, 12.4964));
    var server = new FixtureMapServer(world);
    using var http = new HttpClient(server);
    using var maps = new DetailedMaps(Path.Combine(root, "maps-coords"), library.Path, library.Geodata, http, Server);
    var offer = await SettleAsync(maps);
    Equal(offer.State, DetailedMaps.Offer, "Areas without offline country polygons are still offered.");
    Check(offer.Regions is { Count: 1 } && offer.Regions[0] == "42.0°N, 12.4°E", $"Offer falls back to rounded cell coordinates when regions are unavailable: {string.Join(", ", offer.Regions ?? [])}.");
    Equal(server.Requests.Count, 0, "Coordinate fallback makes zero external HTTP requests.");
  }

  private static void WithoutTheNetworkNothingIsOffered(string root, string regions, string streets)
  {
    using var library = new PlacesTestLibrary(index => new GeodataOptions(() => new GeodataFolders(Regions: regions, Maps: [streets]), index));
    library.Name(library.AddItem("2023-06-12T10:00:00", Trip[0].Lat, Trip[0].Lon));
    using var maps = new DetailedMaps(Path.Combine(root, "maps-off"), library.Path, library.Geodata, http: null, Server);
    Equal(maps.Status().State, DetailedMaps.Off, "A run that does not go online offers nothing.");
    Equal(maps.Download().State, DetailedMaps.Off, "And downloads nothing.");
  }

  private static void PmTilesWriterWritesLeafDirectoriesAndRuns(string path)
  {
    // Enough tiles that the root directory does not fit in the first 16 KiB; every third tile shares the bytes of the one before.
    var tiles = new List<(ulong TileId, int Content)>();
    var lengths = new List<uint>();
    for (ulong id = 1_000; id < 21_000; id++)
    {
      if (id % 3 != 0 || lengths.Count == 0)
      {
        lengths.Add((uint)(4 + (id * 2_654_435_761 % 500)));
      }

      tiles.Add((id * 2, lengths.Count - 1));
    }

    PmTilesWriter.Write(path, new PmTilesLayout(PmTilesHeader.TileTypeVector, PmTilesHeader.CompressionGzip, 9, 15, -4, 55, -3, 56), """{"attribution":"Fixture"}""", tiles, lengths, (index, stream) =>
    {
      for (var i = 0; i < lengths[index]; i++)
      {
        stream.WriteByte((byte)(index % 251));
      }
    });
    using var archive = PmTilesArchive.Open(path);
    Check(archive.Header.LeafDirectoriesLength > 0, "A root directory too large for the first read is split into leaf directories.");
    Check(tiles.All(tile => archive.Locate(tile.TileId) is { } stored && stored.Length == lengths[tile.Content]), "Every tile is found through them.");
    Check(archive.Locate(1_001UL) is null && archive.Locate(2_001UL) is null && archive.Locate(41_999UL) is null, "No tile is found where none was written.");
    var shared = tiles.First(tile => tile.TileId / 2 % 3 == 0);
    Check(archive.Locate(shared.TileId) == archive.Locate(shared.TileId - 2), "Tiles with the same bytes point at one copy.");
    Check(archive.ReadMetadata().Contains("Fixture", StringComparison.Ordinal) && archive.Header.MinZoom == 9 && archive.Header.MaxZoom == 15, "The metadata and zooms are written.");
  }

  // ---------- the library and its trip ----------

  private static void AddTrip(PlacesTestLibrary library, IReadOnlyList<string> photos)
  {
    library.Execute(
        """
        INSERT INTO trips (id, title, first_day, last_day, days, photo_days, home_latitude, home_longitude, home_from_record, path, path_m, farthest_m,
                           farthest_latitude, farthest_longitude, countries, places, people, temperature_min, temperature_max, workout_ids, event_id, item_count, updated_at)
        VALUES ('trip_uk', 'Scotland', '2023-06-12', '2023-06-16', 5, 5, 59.91, 10.75, 0, x'', 0, 0, 57.5, -4.2, '["GB"]', '[]', '[]', NULL, NULL, '[]', NULL, 10, '2026-01-01');
        """);
    for (var i = 0; i < photos.Count; i++)
    {
      library.Execute(
          "INSERT INTO trip_items (minnex_item_id, trip_id) VALUES ($id, 'trip_uk'); INSERT INTO item_days (minnex_item_id, date, rough, located, video) VALUES ($id, $date, 0, 1, 0);",
          ("$id", photos[i]),
          ("$date", $"2023-06-{12 + (i / 2):00}"));
    }
  }

  /// <summary>The town of the one stop of each day of the trip, as <c>trips.legs</c> gives it.</summary>
  private static IReadOnlyList<string?> Towns(StoryQueries queries) =>
      queries.TripLegsOf("trip_uk")!["days"]!.AsArray().Select(day =>
      {
        var stops = day!["stops"]!.AsArray();
        Check(stops.Count == 1, "Each day of the trip is one stop.");
        return stops[0]!["place"]?["town"]?.GetValue<string>();
      }).ToArray();

  /// <summary>The place word of each day's header, as the day captions read it from the photos' stored places.</summary>
  private static IReadOnlyList<string?> DayHeaders(PlacesTestLibrary library, IReadOnlyList<string> photos)
  {
    using var connection = library.Open();
    var items = StoryItems.Load(connection, photos.ToArray());
    var facts = new StoryItemFacts?[items.Count];
    new LibraryStoryFacts().Load(connection, items, facts, default);
    var context = new CaptionContext([], new Dictionary<string, StoryEvent>(), new Dictionary<string, StoryWorkout>(), new Dictionary<string, StoryPerson>(), null);
    return items.Select((item, index) => (item, fact: facts[index]))
        .GroupBy(pair => pair.item.Time.Day!.Value)
        .OrderBy(day => day.Key)
        .Select(day => DayCaptions.Bits(
                day.Select(pair => new CaptionItem(pair.item.Ordinal, day.Key, HasOwnPosition: true, OwnPlaceId: pair.fact?.PlaceIds?.FirstOrDefault(), OwnPlaceName: pair.fact?.PlaceName)).ToArray(),
                context)
            .FirstOrDefault(bit => bit.Kind == CaptionBitKind.Where)?.Text)
        .ToArray();
  }

  /// <summary>The status once the work it started is done.</summary>
  private static async Task<DetailedMapsStatus> SettleAsync(DetailedMaps maps)
  {
    var status = maps.Status();
    for (var round = 0; round < 10; round++)
    {
      var working = maps.Working;
      if (working.IsCompleted && status.State is not (DetailedMaps.Checking or DetailedMaps.Downloading))
      {
        break;
      }

      await working.WaitAsync(TimeSpan.FromSeconds(20));
      status = maps.Status();
    }

    return status;
  }

  // ---------- the maps ----------

  /// <summary>The map pack of the Nordics: street-level tiles at home and at the point of its area.</summary>
  private static void WriteStreetMap(string path)
  {
    var home = MapCell.Of(Oslo.Lat, Oslo.Lon);
    var tiles = new Dictionary<(int, int, int), byte[]>();
    foreach (var (lat, lon) in new[] { Oslo, (home.Lat, home.Lon) })
    {
      var (x, y) = PmTilesArchive.TileOf(lat, lon, MapLabels.LabelZoom);
      tiles[(MapLabels.LabelZoom, x, y)] = VectorTile(MapLabels.LabelZoom, x, y, ("places", [Point(1, Oslo.Lat, Oslo.Lon, ("name", "Oslo"), ("kind", "locality"), ("kind_detail", "city"))]));
    }

    WritePmTiles(path, tiles, 0, 15, (4, 54.4, 31.7, 71.3));
  }

  /// <summary>
  /// The server's build of the world map: at every zoom of a detailed map, a tile where the photos of each place were
  /// taken, the tile of each town's label, and a tile on Crete where no photo was taken.
  /// </summary>
  private static void WriteWorld(string path)
  {
    var tiles = new Dictionary<(int, int, int), byte[]>();
    ulong id = 1;
    foreach (var (town, lat, lon) in Trip.Append(Oban).Append(Glasgow))
    {
      for (var z = MapAreas.MinZoom; z <= MapAreas.MaxZoom; z++)
      {
        var (x, y) = PmTilesArchive.TileOf(lat, lon, z);
        tiles[(z, x, y)] = VectorTile(z, x, y, ("earth", [Point(id++, lat, lon, ("kind", "earth"))]));
      }

      var label = North(lat, lon, 300);
      var (lx, ly) = PmTilesArchive.TileOf(label.Lat, label.Lon, MapLabels.LabelZoom);
      tiles[(MapLabels.LabelZoom, lx, ly)] = VectorTile(MapLabels.LabelZoom, lx, ly, ("places", [Point(id++, label.Lat, label.Lon, ("name", town), ("kind", "locality"), ("kind_detail", "town"))]));
    }

    var (cx, cy) = PmTilesArchive.TileOf(Crete.Lat, Crete.Lon, MapLabels.LabelZoom);
    tiles[(MapLabels.LabelZoom, cx, cy)] = VectorTile(MapLabels.LabelZoom, cx, cy, ("places", [Point(id, Crete.Lat, Crete.Lon, ("name", "Heraklion"), ("kind", "locality"), ("kind_detail", "city"))]));
    WritePmTiles(path, tiles, 0, 15, (-180, -85, 180, 85), leafDirectory: true, metadata: """{"attribution":"© Fixture contributors","vector_layers":[{"id":"places"},{"id":"earth"}]}""");
  }

  /// <summary>A map server of one build: its list of builds, and the build's archive answered by range.</summary>
  /// <param name="extra">Bytes sent after each range asked for.</param>
  /// <param name="unsized">Ranges are sent without their length.</param>
  /// <param name="alter">Changes the archive's bytes, such as its header.</param>
  /// <param name="longList">The list of builds is padded past what such a list is.</param>
  private sealed class FixtureMapServer(string archive, bool honoursRanges = true, int extra = 0, bool unsized = false, Action<byte[]>? alter = null, bool longList = false) : HttpMessageHandler
  {
    private readonly byte[] bytes = Altered(File.ReadAllBytes(archive), alter);
    private readonly object gate = new();

    /// <summary>The files the list of builds names: an older build, the newest, and a file that is no build.</summary>
    private static readonly string[] Listed = ["20261031.pmtiles", $"{Build}.pmtiles", "notes.txt"];

    public List<(HttpMethod Method, Uri? Uri)> Requests { get; } = [];

    public List<(long From, long To)> Ranges { get; } = [];

    /// <summary>The bodies of the ranges sent, and how far each was read.</summary>
    public List<SentStream> Sent { get; } = [];

    public int BuildLists { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      lock (gate)
      {
        Requests.Add((request.Method, request.RequestUri));
      }

      if (request.RequestUri == Server.Builds)
      {
        BuildLists++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
          Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(Listed.Select(name => new Dictionary<string, string> { ["key"] = name, ["notes"] = longList ? new string('x', 4 * 1024 * 1024) : "" })), Encoding.UTF8, "application/json"),
        });
      }

      if (request.RequestUri != Server.Archive(Build))
      {
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
      }

      if (!honoursRanges || request.Headers.Range?.Ranges.SingleOrDefault() is not { From: { } from, To: { } to })
      {
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
      }

      var last = Math.Min(to, bytes.Length - 1);
      lock (gate)
      {
        Ranges.Add((from, last));
      }

      var body = bytes.AsSpan((int)from, (int)(last - from + 1)).ToArray().Concat(new byte[extra]).ToArray();
      var sent = new SentStream(body, sized: !unsized);
      lock (gate)
      {
        Sent.Add(sent);
      }

      var content = new StreamContent(sent);
      content.Headers.ContentRange = new ContentRangeHeaderValue(from, last, bytes.Length);
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content });
    }

    private static byte[] Altered(byte[] bytes, Action<byte[]>? alter)
    {
      alter?.Invoke(bytes);
      return bytes;
    }
  }

  /// <summary>A body sent with its length, or, not <paramref name="sized"/>, without it, as a chunked answer is.</summary>
  private sealed class SentStream(byte[] body, bool sized) : MemoryStream(body)
  {
    public long Size { get; } = body.Length;

    /// <summary>How far the body was read when the answer was done with.</summary>
    public long ReadTo { get; private set; } = -1;

    public override bool CanSeek => sized;

    protected override void Dispose(bool disposing)
    {
      if (ReadTo < 0)
      {
        ReadTo = Position;
      }

      base.Dispose(disposing);
    }
  }
}
