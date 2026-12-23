using System.Diagnostics;
using System.Globalization;
using System.Net;
using Minnex.Photos.Sidecar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Naming and geodata queries on the real geodata (Kartverket's registers, Natural Earth, the map
/// archives), when MINNEX_GEODATA_TEST_ROOT names a geodata folder: well-known places in Norway and
/// abroad, and the throughput and response-time targets (1,000,000 names in about 10 minutes;
/// reverse 30 ms, search 100 ms, routes 150 ms and a map byte range 10 ms at the 95th percentile).
/// Indexes are kept in MINNEX_GEODATA_TEST_INDEX_ROOT (default: a folder in the temporary directory)
/// so later runs start from them.
/// </summary>
internal static class GeodataRealDataTests
{
  public const string RootEnvironmentName = "MINNEX_GEODATA_TEST_ROOT";
  public const string IndexRootEnvironmentName = "MINNEX_GEODATA_TEST_INDEX_ROOT";

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  public static async Task RunAsync()
  {
    var root = Environment.GetEnvironmentVariable(RootEnvironmentName);
    if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
    {
      TestGroups.Skip("GeodataRealDataTests", $"a geodata folder ({RootEnvironmentName})");
      return;
    }

    var indexRoot = Environment.GetEnvironmentVariable(IndexRootEnvironmentName) is { Length: > 0 } configured
            ? configured
            : Path.Combine(Path.GetTempPath(), "minnex.photos", "geodata-test-index");
    var before = GC.GetTotalMemory(forceFullCollection: true);
    var watch = Stopwatch.StartNew();
    using var geodata = new GeodataService(new GeodataOptions(() => TestGeodata.AllIn(root), indexRoot));
    var namer = await geodata.Namer;
    var addresses = (await geodata.Addresses)!;
    var names = (await geodata.PlaceNames)!;
    var trails = (await geodata.Trails)!;
    addresses.PrepareSearch();
    names.PrepareSearch();
    Console.WriteLine($"Geodata loaded in {watch.Elapsed.TotalSeconds:F1} s, {(GC.GetTotalMemory(forceFullCollection: true) - before) / 1e6:F0} MB managed memory:");
    foreach (var report in geodata.Reports())
    {
      Console.WriteLine($"  {report.Dataset}: {report.State} in {report.Seconds:F2} s{(report.FromIndex ? " from its index" : string.Empty)}");
    }

    NamesWellKnownPlaces(namer);
    FindsWellKnownAddresses(addresses);
    MeasuresNamingThroughput(namer, addresses);
    MeasuresQueryTimes(addresses, names, trails);
    await MeasuresByteRangesAsync(geodata);
  }

  private static void NamesWellKnownPlaces(PlaceNamer namer)
  {
    PlaceNaming At(double lat, double lon) => namer.Name(lat, lon) ?? throw new InvalidOperationException("Not a position.");

    var parliament = At(59.9130, 10.7400);
    Require(parliament.CountryCode == "NO" && parliament.Town == "Oslo" && parliament.Address?.StartsWith("Karl Johans gate", StringComparison.Ordinal) == true, $"The Storting is in Oslo on Karl Johans gate: {parliament.Name} / {parliament.Address}.");
    Require(At(63.4269, 10.3969).Town == "Trondheim", "Nidaros Cathedral is in Trondheim.");
    Require(At(60.3975, 5.3245) is { Town: "Bergen", County: "Vestland" }, "Bryggen is in Bergen, Vestland.");
    Require(At(61.6364, 8.3125).Town == "Lom", "Galdhøpiggen is in Lom.");
    var pulpit = At(58.9864, 6.1904);
    Require(pulpit.Town == "Strand" && pulpit.Feature?.Name == "Preikestolen", $"Preikestolen is a named feature in Strand: {pulpit.Name}.");
    Require(At(59.3293, 18.0686) is { CountryCode: "SE", Town: "Stockholm" }, "Central Stockholm is in Stockholm, Sweden.");
    Require(At(55.6761, 12.5683) is { CountryCode: "DK", Town: "København" }, "Central Copenhagen is in København, Denmark.");
    Require(At(60.1699, 24.9384) is { CountryCode: "FI", Town: "Helsinki" }, "Central Helsinki is in Helsinki, Finland.");
    Require(At(41.8902, 12.4922) is { CountryCode: "IT", County: "Rome" }, "The Colosseum is in the region of Rome, Italy.");
    Require(At(36.1126, -115.1767).Town == "Las Vegas", $"The Bellagio on the Strip is in Las Vegas, not the unincorporated town around it: {At(36.1126, -115.1767).Town}.");
    Require(At(36.0395, -114.9817).Town == "Henderson", $"Henderson, a city of its own beside Las Vegas, keeps its name: {At(36.0395, -114.9817).Town}.");
    Require(At(66.0, 2.0) is { Unnamed: true, Name: "Photo area near 66.0, 2.0" }, "The open Norwegian Sea is an unnamed area.");
  }

  private static void FindsWellKnownAddresses(AddressRegister addresses)
  {
    var hit = addresses.Search("karl johans gate 22 oslo").FirstOrDefault();
    Require(hit is { Text: "Karl Johans gate 22", PostTown: "Oslo" }, $"Karl Johans gate 22 is found first: {hit?.Text}.");
    Require(addresses.Search("bispegata 11 trondheim").FirstOrDefault()?.Text == "Bispegata 11", "Bispegata 11 in Trondheim is found first.");
    Require(addresses.Reverse(hit!.Lat, hit.Lon, 150, 1).Single().Text == "Karl Johans gate 22", "Reverse lookup at an address gives that address.");
  }

  private static void MeasuresNamingThroughput(PlaceNamer namer, AddressRegister addresses)
  {
    var random = new Random(20260929);
    (double, double) Around(double lat, double lon, double metres)
    {
      var r = metres * Math.Sqrt(random.NextDouble());
      var a = random.NextDouble() * 2 * Math.PI;
      return (lat + (r * Math.Sin(a) / 111_000), lon + (r * Math.Cos(a) / (111_000 * Math.Cos(lat * Math.PI / 180))));
    }

    // Norway: around random addresses, half within 500 m (towns), half within 10 km (nature and sea).
    var norway = new (double Lat, double Lon)[100_000];
    for (var i = 0; i < norway.Length; i++)
    {
      var row = random.Next(addresses.Count);
      norway[i] = Around(addresses.Lat(row), addresses.Lon(row), i % 2 == 0 ? 500 : 10_000);
    }

    // Abroad: uniform over the Nordic and Baltic countries and over Europe, every position on its own.
    var abroad = new (double Lat, double Lon)[100_000];
    for (var i = 0; i < abroad.Length; i++)
    {
      abroad[i] = i % 2 == 0 ? (55 + (random.NextDouble() * 14), 12 + (random.NextDouble() * 18)) : (36 + (random.NextDouble() * 24), -10 + (random.NextDouble() * 40));
    }

    foreach (var (label, points) in new[] { ("Norway", norway), ("abroad", abroad) })
    {
      var watch = Stopwatch.StartNew();
      var named = new PlaceNaming?[points.Length];
      Parallel.For(0, points.Length, i => named[i] = namer.Name(points[i].Lat, points[i].Lon));
      var perSecond = points.Length / watch.Elapsed.TotalSeconds;
      Console.WriteLine($"  Naming {label}: {perSecond:N0} positions per second over {points.Length:N0} ({Environment.ProcessorCount} threads); "
              + $"{named.Count(n => n is { Unnamed: false }):N0} named, {named.Count(n => n?.Address is not null):N0} with a street address, {named.Count(n => n?.Feature is not null):N0} at a named feature.");
      Require(perSecond >= 1_000_000 / 600.0, $"Naming {label} must reach 1,000,000 positions in 10 minutes ({perSecond:N0} per second).");
    }
  }

  private static void MeasuresQueryTimes(AddressRegister addresses, PlaceNameRegister names, TrailRegister trails)
  {
    var random = new Random(7);
    var reverse = new List<double>();
    var inView = new List<double>();
    var search = new List<double>();
    var routes = new List<double>();
    for (var i = 0; i < 2_000; i++)
    {
      var row = random.Next(addresses.Count);
      var (lat, lon) = (addresses.Lat(row) + ((random.NextDouble() - 0.5) * 0.01), addresses.Lon(row) + ((random.NextDouble() - 0.5) * 0.02));
      reverse.Add(Time(() => addresses.Reverse(lat, lon)));
      inView.Add(Time(() => addresses.InBox(lat - 0.004, lon - 0.008, lat + 0.004, lon + 0.008)));
    }

    for (var i = 0; i < 600; i++)
    {
      var address = addresses.Record(random.Next(addresses.Count));
      var text = (i % 4) switch
      {
        0 => $"{address.Text} {address.PostTown}",
        1 => address.Text.Split(' ')[0],
        2 => address.Text[..Math.Min(3, address.Text.Length)],
        _ => $"{address.Text.Split(' ')[0]} {address.Postcode}",
      };

      // The search route asks both registers.
      search.Add(Time(() =>
      {
        names.Search(text, AddressRegister.DefaultSearchLimit);
        addresses.Search(text);
      }));
    }

    foreach (var size in new[] { 0.05, 0.2, 0.5, 1.0, 1.7 })
    {
      for (var i = 0; i < 100; i++)
      {
        var row = random.Next(addresses.Count);
        var (lat, lon) = (addresses.Lat(row), addresses.Lon(row));
        routes.Add(Time(() => trails.InViewGeoJson(lat - (size / 2), lon - size, lat + (size / 2), lon + size)));
      }
    }

    Report("geodata.reverse", reverse, 30);
    Report("geodata.addresses in view", inView, 150);
    Report("geodata.search", search, 100);
    Report("geodata.trails", routes, 150);
  }

  private static async Task MeasuresByteRangesAsync(GeodataService geodata)
  {
    var archive = geodata.Archives().OrderByDescending(a => a.Bytes).FirstOrDefault();
    if (archive is null)
    {
      Console.WriteLine("  No map archive: byte ranges not measured.");
      return;
    }

    var builder = WebApplication.CreateSlimBuilder();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    builder.Logging.ClearProviders();
    await using var app = builder.Build();
    app.MapGeodataEndpoints(geodata);
    await app.StartAsync();
    using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
    var random = new Random(11);
    var times = new List<double>();
    for (var i = 0; i < 520; i++)
    {
      var offset = (long)(random.NextDouble() * (archive.Bytes - 65_536));
      using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/app/maps/files/{Uri.EscapeDataString(archive.Name)}");
      request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, offset + 16_383);
      var watch = Stopwatch.StartNew();
      using var response = await client.SendAsync(request);
      var body = await response.Content.ReadAsByteArrayAsync();
      Require(response.StatusCode == HttpStatusCode.PartialContent && body.Length == 16_384, "A byte range answers with exactly those bytes.");
      if (i >= 20)
      {
        times.Add(watch.Elapsed.TotalMilliseconds);
      }
    }

    Report($"map byte range ({archive.Name}, 16 KiB)", times, 10);
    await app.StopAsync();
  }

  private static double Time(Action action)
  {
    var watch = Stopwatch.StartNew();
    action();
    return watch.Elapsed.TotalMilliseconds;
  }

  private static void Report(string query, List<double> milliseconds, double target)
  {
    milliseconds.Sort();
    var p50 = milliseconds[milliseconds.Count / 2];
    var p95 = milliseconds[(int)(milliseconds.Count * 0.95)];
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  {query}: p50 {p50:F2} ms, p95 {p95:F2} ms, max {milliseconds[^1]:F2} ms over {milliseconds.Count} (target p95 {target} ms)"));
    Require(p95 <= target, $"{query} must answer within {target} ms at the 95th percentile (got {p95:F1} ms).");
  }
}
