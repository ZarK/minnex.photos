using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Minnex.Photos.Sidecar;

/// <summary>
/// The time-zone lookup on timezone-boundary-builder's real outlines, when MINNEX_GEODATA_TEST_ROOT names a geodata
/// folder holding timezones.geojson.zip. Independent references: the location of every zone in tzdb's zone1970.tab,
/// the border points of node-geo-tz's issue fixtures, the points GeoTimeZone answers wrongly, positions at sea, and
/// a direct point-in-polygon test of every outline at random and near-border positions. Reports the index build
/// time and size, the lookup time and the memory.
/// </summary>
internal static class TimeZoneRealDataTests
{
  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  public static void Run(string repoRoot)
  {
    var root = Environment.GetEnvironmentVariable(GeodataRealDataTests.RootEnvironmentName);
    var source = string.IsNullOrWhiteSpace(root) ? null : TimeZoneAreas.FindSource(root);
    if (source is null)
    {
      TestGroups.Skip("TimeZoneRealDataTests", $"a geodata folder with timezones.geojson.zip ({GeodataRealDataTests.RootEnvironmentName})");
      return;
    }

    var indexRoot = Environment.GetEnvironmentVariable(GeodataRealDataTests.IndexRootEnvironmentName) is { Length: > 0 } configured
        ? configured
        : Path.Combine(Path.GetTempPath(), "minnex.photos", "geodata-test-index");
    var indexPath = Path.Combine(indexRoot, "time-zones.bin");
    var existed = File.Exists(indexPath);
    var before = GC.GetTotalMemory(forceFullCollection: true);
    var watch = Stopwatch.StartNew();
    using var zones = TimeZoneAreas.Load(source, indexPath);
    var loadSeconds = watch.Elapsed.TotalSeconds;
    var peak = Process.GetCurrentProcess().PeakWorkingSet64;
    Console.WriteLine(
        $"Time zones {(existed ? "read from the index" : "built")} in {loadSeconds:F2} s: {zones.Zones.Count} zones, {zones.MixedCells:N0} mixed cells, "
        + $"index {new FileInfo(indexPath).Length / 1e6:F1} MB ({zones.OutlineBytes / 1e6:F1} MB of clipped outlines), "
        + $"{(GC.GetTotalMemory(forceFullCollection: true) - before) / 1e6:F1} MB managed after load, peak working set {peak / 1e6:F0} MB.");

    var fixtures = Path.Combine(repoRoot, "testdata", "fixtures", "timezones");
    FindsEveryZone1970Location(zones, Path.Combine(fixtures, "zone1970.tab"));
    FindsTheGeoTzIssuePoints(zones, Path.Combine(fixtures, "geo-tz-issues.json"));
    FindsWhatGeoTimeZoneGetsWrong(zones);
    FindsTheSea(zones);
    MeasuresLookups(zones);
    AgreesWithTheOutlines(zones, source);
  }

  private static void FindsEveryZone1970Location(TimeZoneAreas zones, string path)
  {
    var checkedZones = 0;
    var misses = new List<string>();
    foreach (var line in File.ReadLines(path))
    {
      if (line.StartsWith('#') || line.Length == 0)
      {
        continue;
      }

      var fields = line.Split('\t');
      var (lat, lon) = Iso6709(fields[1]);
      var zone = fields[2];
      checkedZones++;
      var found = zones.LandZonesAt(lat, lon);
      if (!found.Contains(zone))
      {
        misses.Add($"{zone} at ({lat:F4}, {lon:F4}) gives [{string.Join(", ", found)}]");
      }
    }

    Console.WriteLine($"zone1970.tab: {checkedZones - misses.Count} of {checkedZones} zone locations lie in their own zone.");
    foreach (var miss in misses)
    {
      Console.WriteLine($"  {miss}");
    }

    Require(checkedZones > 300 && misses.Count == 0, $"Every zone1970.tab location lies in its zone; {misses.Count} do not.");
  }

  private static (double Lat, double Lon) Iso6709(string text)
  {
    // ±DDMM±DDDMM or ±DDMMSS±DDDMMSS.
    var split = text.IndexOfAny(['+', '-'], 1);
    static double Part(string value, int degreeDigits)
    {
      var sign = value[0] == '-' ? -1 : 1;
      var digits = value[1..];
      var degrees = int.Parse(digits[..degreeDigits], CultureInfo.InvariantCulture);
      var minutes = int.Parse(digits.Substring(degreeDigits, 2), CultureInfo.InvariantCulture);
      var seconds = digits.Length > degreeDigits + 2 ? int.Parse(digits[(degreeDigits + 2)..], CultureInfo.InvariantCulture) : 0;
      return sign * (degrees + (minutes / 60.0) + (seconds / 3600.0));
    }

    return (Part(text[..split], 2), Part(text[split..], 3));
  }

  private static void FindsTheGeoTzIssuePoints(TimeZoneAreas zones, string path)
  {
    using var document = JsonDocument.Parse(File.ReadAllBytes(path));
    var checkedPoints = 0;
    var misses = new List<string>();
    foreach (var entry in document.RootElement.EnumerateArray())
    {
      // Entries for another product of the builder (the zones as they are now) test that product.
      if (entry.TryGetProperty("product", out _))
      {
        continue;
      }

      var lat = entry.GetProperty("lat").GetDouble();
      var lon = entry.GetProperty("lon").GetDouble();
      var description = entry.GetProperty("description").GetString()!;
      var found = zones.LandZonesAt(lat, lon);
      var zids = entry.TryGetProperty("zids", out var all) ? all : entry.GetProperty("zid");
      // geo-tz asks for exactly these zones; its ocean zones are the sea bands here, which no land lookup gives.
      var expected = (zids.ValueKind == JsonValueKind.Array ? zids.EnumerateArray().Select(value => value.GetString()!) : [zids.GetString()!])
          .Where(zone => !TimeZoneAreas.IsSeaZone(zone))
          .Order(StringComparer.Ordinal)
          .ToArray();
      if (description.StartsWith("#90", StringComparison.Ordinal))
      {
        // These test corners of geo-tz's own Antarctic cells. The builder's 2026d outlines, tested directly, put
        // (-86, 0) in Antarctica/Troll and (-86, -5.5) in Africa/Johannesburg; this lookup must give the outlines' answer.
        expected = lon == 0 ? ["Antarctica/Troll"] : ["Africa/Johannesburg"];
      }

      var ok = found.Order(StringComparer.Ordinal).SequenceEqual(expected);
      checkedPoints++;
      if (!ok)
      {
        misses.Add($"({lat}, {lon}) should be [{string.Join(", ", expected)}], gives [{string.Join(", ", found)}]: {description}");
      }
    }

    Console.WriteLine($"geo-tz issue points: {checkedPoints - misses.Count} of {checkedPoints} as expected.");
    foreach (var miss in misses)
    {
      Console.WriteLine($"  {miss}");
    }

    Require(checkedPoints > 50 && misses.Count == 0, $"Every geo-tz issue point gives its zone; {misses.Count} do not.");
  }

  /// <summary>Points that GeoTimeZone 6.1.0 answers wrongly (its issues 66, 60, 58 and 54), with the zones the outlines give.</summary>
  private static void FindsWhatGeoTimeZoneGetsWrong(TimeZoneAreas zones)
  {
    var points = new (double Lat, double Lon, string Zone, string What)[]
    {
      (69.147532, 29.2426967, "Europe/Oslo", "Norway 200 m from the Russian border (GeoTimeZone gives Europe/Moscow)"),
      (24.100513, 98.312637, "Asia/Yangon", "Myanmar at the Chinese border"),
      (25.846584, -97.507195, "America/Matamoros", "Matamoros"),
      (29.328777, -100.966927, "America/Matamoros", "Coahuila at the Rio Grande"),
      (-40.824215, -62.982861, "America/Argentina/Salta", "Río Negro"),
      (19.550138, -71.703903, "America/Santo_Domingo", "Dominican Republic at the Haitian border"),
      (3.380263, -59.796837, "America/Guyana", "Guyana at the Brazilian border"),
      (-7.333665, -47.462345, "America/Fortaleza", "Maranhão"),
      (-6.392829, -48.562874, "America/Belem", "Pará"),
      (-11.184197, -38.000431, "America/Maceio", "Sergipe"),
      (54.43792, 66.071091, "Asia/Qostanay", "Qostanay region"),
      (45.454208, 28.277309, "Europe/Kyiv", "Ukraine at the Danube (GeoTimeZone gives Europe/Bucharest)"),
      (48.016441, 23.570456, "Europe/Kyiv", "Ukraine at the Romanian border"),
      (-28.362768, 17.412973, "Africa/Windhoek", "Namibia at the Orange river (GeoTimeZone gives Africa/Johannesburg)"),
      (-15.616667, 30.416668, "Africa/Maputo", "Mozambique at the Zambezi"),
      (3.166003, -52.334019, "America/Cayenne", "French Guiana"),
      (3.890881, -51.801823, "America/Cayenne", "French Guiana at the Oyapock"),
      (-6.558501, -47.441559, "America/Fortaleza", "Maranhão at the Tocantins"),
      (-4.455852, -47.529423, "America/Fortaleza", "Maranhão"),
      (-10.713698, -38.17741, "America/Maceio", "Sergipe"),
      (-6.344639, -47.397381, "America/Fortaleza", "Maranhão"),
      (48.448013, 27.796194, "Europe/Kyiv", "Ukraine at the Dniester"),
      (53.7281, 52.253399, "Europe/Samara", "Samara region"),
      (50.543941, 45.568398, "Europe/Volgograd", "Volgograd region"),
      (53.904999, 49.7775, "Europe/Ulyanovsk", "Ulyanovsk region"),
      (63.837921, 145.603546, "Asia/Ust-Nera", "Oymyakon district"),
      (50.483898, 47.6278, "Europe/Saratov", "Saratov region"),
      (35.109183, -114.598155, "America/Phoenix", "Arizona, 86442"),
      (35.103325, -114.597998, "America/Phoenix", "Arizona, 86442"),
      (35.108012, -114.610273, "America/Phoenix", "Arizona, 86442"),
      (32.698297, -114.581565, "America/Phoenix", "Arizona, 85365"),
      (35.082686, -114.596978, "America/Phoenix", "Arizona, 86442"),
      (35.088242, -114.598138, "America/Phoenix", "Arizona, 86442"),
      (34.503053, -114.350817, "America/Phoenix", "Arizona, 86403"),
      (32.698399, -114.623759, "America/Phoenix", "Arizona, 85364"),
      (23.88, 91.25, "Asia/Kolkata", "Agartala (GeoTimeZone gives Asia/Dhaka)"),
    };
    var misses = points.Where(point => !zones.LandZonesAt(point.Lat, point.Lon).Contains(point.Zone))
        .Select(point => $"{point.What} ({point.Lat}, {point.Lon}) should be {point.Zone}, gives [{string.Join(", ", zones.LandZonesAt(point.Lat, point.Lon))}]")
        .ToList();
    Console.WriteLine($"GeoTimeZone issue points: {points.Length - misses.Count} of {points.Length} as expected.");
    foreach (var miss in misses)
    {
      Console.WriteLine($"  {miss}");
    }

    Require(misses.Count == 0, $"Every point GeoTimeZone gets wrong gives its zone here; {misses.Count} do not.");
  }

  private static void FindsTheSea(TimeZoneAreas zones)
  {
    Require(zones.ZoneAt(41.7325, -49.9469) == "Etc/GMT+3", "The North Atlantic at 50° W is Etc/GMT+3.");
    Require(zones.ZoneAt(0, 0) == "Etc/GMT", "The Gulf of Guinea at 0, 0 is Etc/GMT.");
    Require(zones.ZoneAt(-40, 100) == "Etc/GMT-7", "The Indian Ocean at 100° E is Etc/GMT-7.");
    Require(zones.ZoneAt(30, -140) == "Etc/GMT+9", "The Pacific at 140° W is Etc/GMT+9.");
    Require(zones.ZoneAt(59.9, 10.75) == "Europe/Oslo", "The Oslofjord, inside territorial waters, is Europe/Oslo.");
    Require(zones.ZoneAt(59.9139, 10.7522) == "Europe/Oslo" && zones.ZoneAt(55.6761, 12.5683) == "Europe/Copenhagen" && zones.ZoneAt(40.7128, -74.006) == "America/New_York", "Capitals give their zones.");
  }

  private static void MeasuresLookups(TimeZoneAreas zones)
  {
    var random = new Random(11);
    var positions = Enumerable.Range(0, 1_000_000).Select(_ => (Lat: 35 + (random.NextDouble() * 35), Lon: -10 + (random.NextDouble() * 40))).ToArray();
    var memory = GC.GetTotalMemory(forceFullCollection: true);
    var watch = Stopwatch.StartNew();
    var land = 0;
    foreach (var (lat, lon) in positions)
    {
      land += zones.LandZonesAt(lat, lon).Count > 0 ? 1 : 0;
    }

    var cold = watch.Elapsed.TotalSeconds;
    var read = zones.CellsRead;
    var cached = (GC.GetTotalMemory(forceFullCollection: true) - memory) / 1e6;
    watch.Restart();
    foreach (var (lat, lon) in positions)
    {
      land -= zones.LandZonesAt(lat, lon).Count > 0 ? 1 : 0;
    }

    var warm = watch.Elapsed.TotalSeconds;
    Console.WriteLine(
        $"Lookups over Europe (35–70° N, 10° W–30° E): 1,000,000 random positions in {cold:F2} s the first time ({read:N0} border cells read, {cached:F1} MB held), "
        + $"{warm * 1000:F0} ms again ({warm * 1e9 / positions.Length:F0} ns each).");
    Require(land == 0, "A lookup gives the same answer twice.");
  }

  /// <summary>
  /// Random positions over the whole world, and positions just off each side of outline vertices, give the zones a
  /// direct point-in-polygon test of every outline gives.
  /// </summary>
  private static void AgreesWithTheOutlines(TimeZoneAreas zones, string source)
  {
    var watch = Stopwatch.StartNew();
    TimeZoneTests.ReferenceOutlines reference;
    using (var zip = ZipFile.OpenRead(source))
    {
      using var stream = zip.Entries.First(entry => entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).Open();
      reference = TimeZoneTests.ReferenceOutlines.Load(stream);
    }

    var loaded = watch.Elapsed.TotalSeconds;
    var random = new Random(3);
    var compared = 0;
    var differences = new List<string>();
    void Compare(double lat, double lon)
    {
      compared++;
      var expected = reference.ZonesAt(lat, lon);
      var found = zones.LandZonesAt(lat, lon);
      if (!expected.SequenceEqual(found) && differences.Count < 20)
      {
        differences.Add($"({lat:R}, {lon:R}): outlines [{string.Join(", ", expected)}], grid [{string.Join(", ", found)}]");
      }
    }

    for (var i = 0; i < 300_000; i++)
    {
      Compare((random.NextDouble() * 180) - 90, (random.NextDouble() * 360) - 180);
    }

    // Europe, with many borders in a small area.
    for (var i = 0; i < 300_000; i++)
    {
      Compare(45 + (random.NextDouble() * 25), 5 + (random.NextDouble() * 35));
    }

    // On the borders: positions within about a metre of outline vertices, on every side.
    foreach (var (lat, lon) in reference.Vertices)
    {
      Compare(lat + ((random.NextDouble() - 0.5) * 2e-5), lon + ((random.NextDouble() - 0.5) * 2e-5));
    }

    Console.WriteLine($"Direct outline tests: {compared - differences.Count:N0} of {compared:N0} positions agree (outlines loaded in {loaded:F1} s, compared in {watch.Elapsed.TotalSeconds - loaded:F1} s).");
    foreach (var difference in differences)
    {
      Console.WriteLine($"  {difference}");
    }

    Require(differences.Count == 0, "The grid gives the zones of a direct test of the outlines.");
  }
}
