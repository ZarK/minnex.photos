using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar;
using static GeodataTestSupport;

/// <summary>
/// The offline time zone of a position (<see cref="TimeZoneAreas"/>) on a fixture world of zone outlines: solid and
/// clipped cells, borders on and off the cell grid, holes, islands, overlaps, positions on cell edges, the sea bands,
/// the index file and its rebuild, each answer checked against a direct point-in-polygon test of the outlines.
/// </summary>
internal static class TimeZoneTests
{
  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  public static void Run()
  {
    NamesTheSeaBands();
    var geojson = FixtureOutlines();
    var zones = TimeZoneAreas.Load(Encoding.UTF8.GetBytes(geojson));
    AnswersInsideAndAcrossBorders(zones);
    AgreesWithDirectPolygonTests(zones, geojson);
    RoundTripsThroughTheIndexAndZip(geojson);
    ReadsFeaturesFromAStreamInSmallBlocks();
    Console.WriteLine("Time-zone lookup tests passed.");
  }

  private static void NamesTheSeaBands()
  {
    Require(TimeZoneAreas.SeaZone(0) == "Etc/GMT" && TimeZoneAreas.SeaZone(7.4) == "Etc/GMT" && TimeZoneAreas.SeaZone(-7.4) == "Etc/GMT", "Within 7.5° of Greenwich the sea is Etc/GMT.");
    Require(TimeZoneAreas.SeaZone(-49.9469) == "Etc/GMT+3", "The North Atlantic at 50° W is Etc/GMT+3 (UTC−3).");
    Require(TimeZoneAreas.SeaZone(100) == "Etc/GMT-7", "100° E is Etc/GMT-7 (UTC+7).");
    Require(TimeZoneAreas.SeaZone(179.9) == "Etc/GMT-12" && TimeZoneAreas.SeaZone(-179.9) == "Etc/GMT+12", "The bands at the date line are ±12.");
    Require(TimeZoneAreas.IsSeaZone("Etc/GMT+3") && !TimeZoneAreas.IsSeaZone("Europe/Oslo") && !TimeZoneAreas.IsSeaZone(null), "Only nautical zones are sea zones.");
  }

  /// <summary>
  /// North: Oslo 58–62° N, 5–12° E with a hole (60.1–60.2° N, 10.1–10.2° E) that an enclave fills; Stockholm east of it
  /// to 18.1° E (a border on the grid at 12°, one off it at 18.1°); Helsinki from 18.1° E; an Oslo island far west.
  /// South: a diagonal border between two zones, and two zones that overlap in 30–31° N.
  /// </summary>
  internal static string FixtureOutlines()
  {
    static string N(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    static string Ring(params (double Lon, double Lat)[] points) => "[" + string.Join(',', points.Append(points[0]).Select(p => $"[{N(p.Lon)},{N(p.Lat)}]")) + "]";
    static string Feature(string zone, string geometry) => $"{{\"type\":\"Feature\",\"properties\":{{\"tzid\":\"{zone}\"}},\"geometry\":{geometry}}}";
    static string Polygon(params string[] rings) => $"{{\"type\":\"Polygon\",\"coordinates\":[{string.Join(',', rings)}]}}";
    static string Multi(params string[] polygons) => $"{{\"type\":\"MultiPolygon\",\"coordinates\":[{string.Join(',', polygons.Select(p => "[" + p + "]"))}]}}";
    var features = new[]
    {
      Feature("Europe/Oslo", Multi(
          Ring((5, 58), (12, 58), (12, 62), (5, 62)) + "," + Ring((10.1, 60.1), (10.1, 60.2), (10.2, 60.2), (10.2, 60.1)),
          Ring((-3.3, 59.33), (-2.9, 59.31), (-2.95, 59.6), (-3.2, 59.55)))),
      Feature("Europe/Enclave", Polygon(Ring((10.1, 60.1), (10.2, 60.1), (10.2, 60.2), (10.1, 60.2)))),
      Feature("Europe/Stockholm", Polygon(Ring((12, 58), (18.1, 58), (18.1, 62), (12, 62)))),
      Feature("Europe/Helsinki", Polygon(Ring((18.1, 58), (20.3, 58), (20.3, 62), (18.1, 62)))),
      Feature("America/Phoenix", Polygon(Ring((-114, 31), (-110, 31), (-114, 35.03)))),
      Feature("America/Denver", Polygon(Ring((-110, 31), (-108, 31), (-108, 35.03), (-114, 35.03)))),
      Feature("Asia/Left", Polygon(Ring((80, 29), (81.1, 29), (81.1, 31), (80, 31)))),
      Feature("Asia/Right", Polygon(Ring((80.9, 30), (82, 30), (82, 32), (80.9, 32)))),
    };
    return "{\"type\":\"FeatureCollection\",\"bbox\":[-180,-90,180,90],\"features\":[" + string.Join(',', features) + "]}";
  }

  private static void AnswersInsideAndAcrossBorders(TimeZoneAreas zones)
  {
    void Is(double lat, double lon, string expected, string what)
    {
      var found = zones.ZoneAt(lat, lon);
      Require(found == expected, $"{what}: ({lat}, {lon}) is in {expected}, not {found}.");
    }

    Is(60, 8, "Europe/Oslo", "Inside a zone");
    Is(60.15, 10.15, "Europe/Enclave", "A hole of one zone filled by another");
    Is(60.15, 10.05, "Europe/Oslo", "Just outside the hole");
    Is(60.0, 11.999, "Europe/Oslo", "West of a border on the grid");
    Is(60.0, 12.0, "Europe/Stockholm", "On a border on the grid: a cell holds its west edge");
    Is(60.0, 18.0999, "Europe/Stockholm", "West of a border between grid lines");
    Is(60.0, 18.1001, "Europe/Helsinki", "East of a border between grid lines");
    Is(59.45, -3.0, "Europe/Oslo", "An island part of a zone");
    Is(59.45, -3.4, "Etc/GMT", "The sea beside the island");
    Is(33.0, -112.1, "America/Phoenix", "West of a diagonal border");
    Is(33.0, -111.9, "America/Denver", "East of a diagonal border");
    Is(60.25, 10.25, "Europe/Oslo", "On a cell corner inside a zone");
    Is(58.0, 8.0, "Europe/Oslo", "On a zone's own south edge");
    Is(57.9999, 8.0, "Etc/GMT-1", "South of the zone at sea");
    Is(41.7325, -49.9469, "Etc/GMT+3", "The open North Atlantic");
    Require(zones.LandZonesAt(30.5, 81.0) is ["Asia/Left", "Asia/Right"], "Where outlines overlap, both zones answer in source order.");
    Require(zones.LandZonesAt(29.5, 81.0) is ["Asia/Left"] && zones.LandZonesAt(31.5, 81.0) is ["Asia/Right"], "Beside the overlap, one zone answers.");
    Require(zones.LandZonesAt(0, 0).Count == 0 && zones.ZoneAt(double.NaN, 0) is null && zones.ZoneAt(91, 0) is null, "The sea has no land zone; a non-position has no zone.");
    Require(zones.MixedCells > 0 && zones.CellsRead > 0, "Border cells are read on demand.");
  }

  /// <summary>Every answer on a fine lattice and at random positions equals a direct even-odd test of the outlines.</summary>
  private static void AgreesWithDirectPolygonTests(TimeZoneAreas zones, string geojson)
  {
    var reference = ReferenceOutlines.Load(Encoding.UTF8.GetBytes(geojson));
    var random = new Random(7);
    var checkedCount = 0;
    foreach (var (south, west, north, east) in new[] { (57.5, -4.0, 62.5, 21.0), (30.5, -114.5, 35.5, -107.5), (28.5, 79.5, 32.5, 82.5) })
    {
      for (var lat = south; lat <= north; lat += 0.0125)
      {
        for (var lon = west; lon <= east; lon += 0.0125)
        {
          Compare(lat, lon);
        }
      }

      for (var i = 0; i < 20_000; i++)
      {
        Compare(south + (random.NextDouble() * (north - south)), west + (random.NextDouble() * (east - west)));
      }
    }

    Require(checkedCount > 100_000, "The lattice and random checks ran.");

    void Compare(double lat, double lon)
    {
      checkedCount++;
      var expected = reference.ZonesAt(lat, lon);
      var found = zones.LandZonesAt(lat, lon);
      Require(expected.SequenceEqual(found), $"({lat:R}, {lon:R}): the outlines say [{string.Join(", ", expected)}], the grid [{string.Join(", ", found)}].");
    }
  }

  private static void RoundTripsThroughTheIndexAndZip(string geojson)
  {
    var root = TempDirectory("time-zones");
    try
    {
      var zip = Path.Combine(root, "timezones.geojson.zip");
      using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
      {
        using var entry = new StreamWriter(archive.CreateEntry("combined.json").Open());
        entry.Write(geojson);
      }

      Require(TimeZoneAreas.FindSource(root) == zip, "The comprehensive outlines are found by name.");
      var index = Path.Combine(root, "index", "time-zones.bin");
      using (var built = TimeZoneAreas.Load(zip, index))
      {
        Require(File.Exists(index) && built.ZoneAt(60.0, 18.1001) == "Europe/Helsinki", "Loading the zip builds and writes the index.");
      }

      var written = File.GetLastWriteTimeUtc(index);
      using (var read = TimeZoneAreas.Load(zip, index))
      {
        Require(File.GetLastWriteTimeUtc(index) == written, "A current index is read, not built again.");
        Require(read.ZoneAt(60.15, 10.15) == "Europe/Enclave" && read.ZoneAt(33.0, -112.1) == "America/Phoenix", "The index answers as the outlines do.");
        Require(read.LandZonesAt(30.5, 81.0) is ["Asia/Left", "Asia/Right"], "Overlaps survive the index.");
      }

      File.SetLastWriteTimeUtc(zip, DateTime.UtcNow.AddMinutes(5));
      using (var rebuilt = TimeZoneAreas.Load(zip, index))
      {
        Require(File.GetLastWriteTimeUtc(index) != written && rebuilt.ZoneAt(60, 8) == "Europe/Oslo", "A changed source builds the index again.");
      }
    }
    finally
    {
      Directory.Delete(root, recursive: true);
    }
  }

  private static void ReadsFeaturesFromAStreamInSmallBlocks()
  {
    // A feature larger than the first read block, after other members of the collection, grows the buffer.
    var big = string.Join(',', Enumerable.Range(0, 60_000).Select(i => $"[{(i * 0.0001).ToString(CultureInfo.InvariantCulture)},1]"));
    var text = "{\"name\":{\"nested\":[1,2,{\"a\":\"}\"}]},\"features\":[{\"type\":\"Feature\",\"properties\":{\"tzid\":\"A\"},\"geometry\":null},"
        + $"{{\"type\":\"Feature\",\"properties\":{{\"tzid\":\"B\",\"points\":[{big}]}},\"geometry\":null}},null,"
        + "{\"type\":\"Feature\",\"properties\":{\"tzid\":\"C\"},\"geometry\":null}],\"type\":\"FeatureCollection\"}";
    var names = new List<string>();
    using var stream = new TrickleStream(Encoding.UTF8.GetBytes(text), 777);
    GeoJson.ForEachFeature(stream, feature => names.Add(feature.GetProperty("properties").GetProperty("tzid").GetString()!));
    Require(names.SequenceEqual(["A", "B", "C"]), $"Streamed features come whole and in order, got {string.Join(",", names)}.");
    var failed = false;
    try
    {
      using var cut = new MemoryStream(Encoding.UTF8.GetBytes(text[..(text.Length / 2)]));
      GeoJson.ForEachFeature(cut, _ => { });
    }
    catch (JsonException)
    {
      failed = true;
    }

    Require(failed, "A file cut inside its features is an error.");
  }

  /// <summary>A stream that returns at most a few bytes per read, as a slow archive entry does.</summary>
  private sealed class TrickleStream(byte[] bytes, int most) : MemoryStream(bytes)
  {
    public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, most));
  }

  /// <summary>
  /// The zones of each position by a direct even-odd test of every ring of every zone polygon: the independent answer
  /// the grid must give.
  /// </summary>
  internal sealed class ReferenceOutlines
  {
    private readonly List<(string Zone, PolygonSet Polygons, List<int> Indexes)> zones = [];
    private readonly Dictionary<(int, int), List<(int Zone, int Polygon)>> grid = [];

    /// <summary>Every 97th vertex of the outlines: positions on the borders.</summary>
    public List<(double Lat, double Lon)> Vertices { get; } = [];

    public static ReferenceOutlines Load(byte[] geojson)
    {
      using var stream = new MemoryStream(geojson);
      return Load(stream);
    }

    public static ReferenceOutlines Load(Stream stream)
    {
      var outlines = new ReferenceOutlines();
      var byName = new Dictionary<string, int>(StringComparer.Ordinal);
      GeoJson.ForEachFeature(stream, feature =>
      {
        var name = feature.GetProperty("properties").GetProperty("tzid").GetString()!;
        if (!byName.TryGetValue(name, out var zone))
        {
          zone = outlines.zones.Count;
          byName[name] = zone;
          outlines.zones.Add((name, new PolygonSet(), []));
        }

        var set = outlines.zones[zone].Polygons;
        foreach (var polygon in GeoJson.Polygons(feature.GetProperty("geometry")))
        {
          foreach (var ring in polygon)
          {
            for (var i = 0; i + 1 < ring.Length; i += 2 * 97)
            {
              outlines.Vertices.Add((ring[i + 1], ring[i]));
            }
          }

          var index = set.Add(polygon);
          var (minLon, minLat, maxLon, maxLat) = set.Bounds(index);
          for (var y = (int)Math.Floor(minLat); y <= (int)Math.Floor(maxLat); y++)
          {
            for (var x = (int)Math.Floor(minLon); x <= (int)Math.Floor(maxLon); x++)
            {
              if (!outlines.grid.TryGetValue((y, x), out var list))
              {
                outlines.grid[(y, x)] = list = [];
              }

              list.Add((zone, index));
            }
          }
        }
      });
      return outlines;
    }

    public IReadOnlyList<string> ZonesAt(double lat, double lon)
    {
      if (!grid.TryGetValue(((int)Math.Floor(lat), (int)Math.Floor(lon)), out var candidates))
      {
        return [];
      }

      return candidates
          .Where(candidate => zones[candidate.Zone].Polygons.Contains(candidate.Polygon, lat, lon))
          .Select(candidate => candidate.Zone)
          .Distinct()
          .Order()
          .Select(zone => zones[zone].Zone)
          .ToList();
    }
  }
}
