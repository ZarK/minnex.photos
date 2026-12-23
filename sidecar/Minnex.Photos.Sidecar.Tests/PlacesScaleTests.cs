using System.Diagnostics;
using System.Globalization;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The place queries and the inference sweep at library scale, through the real tables: a library
/// of 1,000,000 located minnex items (MINNEX_PLACES_SCALE_ITEMS to change it), 90% with GPS around
/// 2,000 places and 10% placed only by inference. It measures building the
/// map index, <c>map.clusters</c> for random views at every zoom step (whole library and a filtered
/// view), and passes of the <c>place_in_time</c> sweep. It fails when a 95th percentile misses the
/// engine contract's target.
/// </summary>
internal static class PlacesScaleTests
{
  private const double ClusterTargetMilliseconds = 100;
  private const double FirstViewTargetMilliseconds = 1_000;

  private static readonly Dictionary<string, string> CountryNames = new(StringComparer.Ordinal)
  {
    ["NO"] = "Norway",
    ["SE"] = "Sweden",
    ["DK"] = "Denmark",
    ["IT"] = "Italy",
    ["GR"] = "Greece",
  };

  public static void Run()
  {
    var count = int.TryParse(Environment.GetEnvironmentVariable("MINNEX_PLACES_SCALE_ITEMS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var configured) ? configured : 1_000_000;
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "places-scale", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "library.sqlite");
    try
    {
      var watch = Stopwatch.StartNew();
      var located = Seed(databasePath, count);
      Console.WriteLine($"Places scale: seeded {count:N0} minnex items ({located:N0} located) in {watch.Elapsed.TotalSeconds:F1} s.");
      MeasureClusters(databasePath, count);
      MeasureSweep(databasePath, count);
      MeasureNaming(databasePath, count);
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  private static void MeasureClusters(string databasePath, int count)
  {
    var index = new MapPointIndex(databasePath);
    var watch = Stopwatch.StartNew();
    var snapshot = index.Current();
    var loadSeconds = watch.Elapsed.TotalSeconds;
    var all = Enumerable.Range(1, count).ToArray();
    watch.Restart();
    var first = MapClusterer.Cluster(snapshot, all, -85, -180, 85, 180, 3, 38, 1);
    var firstView = watch.Elapsed.TotalMilliseconds;
    Console.WriteLine($"Places scale: map index of {snapshot.Count:N0} positions built from the tables in {loadSeconds:F2} s; first world view {firstView:F1} ms ({first.Own.Count} clusters, {first.Inferred.Count} inferred).");

    var random = new Random(11);
    var filtered = all.Where(_ => random.NextDouble() < 0.3).ToArray();
    var timings = new List<double>();
    var perView = new List<string>();
    foreach (var (name, result) in new[] { ("whole library", all), ("a filtered view (30%)", filtered) })
    {
      timings.Clear();
      for (var run = 0; run < 240; run++)
      {
        var zoom = random.Next(0, 33) / 2.0;
        var centre = snapshot.Count == 0 ? (60.0, 10.0) : PointAt(snapshot, random.Next(snapshot.Count));

        // A 1,280 × 800 px window at that zoom.
        var degreesWide = Math.Min(360, 1_280 / (256 * Math.Pow(2, zoom)) * 360);
        var degreesHigh = Math.Min(160, degreesWide * 800 / 1_280 * Math.Cos(centre.Item1 * Math.PI / 180));
        var south = Math.Max(-85, centre.Item1 - (degreesHigh / 2));
        var north = Math.Min(85, centre.Item1 + (degreesHigh / 2));
        var west = Math.Max(-180, centre.Item2 - (degreesWide / 2));
        var east = Math.Min(180, centre.Item2 + (degreesWide / 2));
        watch.Restart();
        var clusters = MapClusterer.Cluster(snapshot, result, south, west, north, east, zoom, 38, 1);
        var elapsed = watch.Elapsed.TotalMilliseconds;
        if (run >= 20)
        {
          timings.Add(elapsed);
        }

        if (clusters.Own.Sum(cluster => cluster.Count) > clusters.Located)
        {
          throw new InvalidOperationException("A view cannot hold more photos than the result has on the map.");
        }
      }

      timings.Sort();
      var p50 = timings[timings.Count / 2];
      var p95 = timings[(int)(timings.Count * 0.95)];
      perView.Add($"{name}: p50 {p50:F1} ms, p95 {p95:F1} ms, max {timings[^1]:F1} ms");
      if (p95 > ClusterTargetMilliseconds)
      {
        throw new InvalidOperationException($"map.clusters p95 for {name} is {p95:F1} ms; the target is {ClusterTargetMilliseconds} ms.");
      }
    }

    Console.WriteLine($"Places scale: map.clusters over {snapshot.Count:N0} positions, 220 random views per result: {string.Join("; ", perView)}.");

    // What the first view after a batch of the place stages' changes waits for.
    string[] changed;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT minnex_item_id FROM item_places ORDER BY minnex_item_id LIMIT 2000;";
      using var reader = command.ExecuteReader();
      var ids = new List<string>();
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }

      changed = [.. ids];
    }

    index.Changed(changed);
    watch.Restart();
    var patched = index.Current();
    Console.WriteLine($"Places scale: patching the map index with {changed.Length:N0} changed items took {watch.Elapsed.TotalMilliseconds:F0} ms.");
    var keys = patched.Keys.ToArray();
    if (patched.Count != snapshot.Count || !keys.Zip(keys.Skip(1)).All(pair => pair.First <= pair.Second))
    {
      throw new InvalidOperationException("A patch with unchanged rows keeps every position in curve order.");
    }
    if (firstView > FirstViewTargetMilliseconds)
    {
      throw new InvalidOperationException($"The first map view took {firstView:F0} ms; the target is {FirstViewTargetMilliseconds} ms.");
    }
  }

  private static (double, double) PointAt(MapPointIndex.Snapshot snapshot, int point) =>
      (WebMercator.Latitude(snapshot.Ys[point]), WebMercator.Longitude(snapshot.Xs[point]));

  private static void MeasureSweep(string databasePath, int count)
  {
    var executor = new PlaceInTimeStageExecutor(databasePath);
    var random = new Random(5);
    var passes = new List<double>();
    var inferred = 0;
    for (var pass = 0; pass < 10; pass++)
    {
      var start = random.Next(1, Math.Max(2, count - 2_000));
      var items = Enumerable.Range(start, 2_000).Select(ordinal => new PipelineWorkItem($"work_{ordinal}", ordinal, null, null, $"minnex_item_{ordinal:D8}")).ToArray();
      var watch = Stopwatch.StartNew();
      var results = PipelineEngineTestSupport.RunLaneBatch(executor, databasePath, "job_scale", "subtask_scale", PipelineReferenceStages.PlaceInTimeStageId, items, default);
      passes.Add(watch.Elapsed.TotalMilliseconds);
      inferred += results.Count(result => result.Result.OutputFields!["inferred_location"] != "none");
    }

    passes.Sort();
    Console.WriteLine($"Places scale: place_in_time passes of 2,000 claimed items in a library of {count:N0}: median {passes[passes.Count / 2]:F0} ms, slowest {passes[^1]:F0} ms ({inferred:N0} of 20,000 inferred); the whole library in such passes takes about {passes[passes.Count / 2] * count / 2_000 / 1_000:F0} s.");
  }

  /// <summary>
  /// With the real geodata (MINNEX_GEODATA_TEST_ROOT), names 200,000 of the library's located items
  /// through the stage's lanes the way the engine runs them: lanes execute batches in parallel and
  /// one writer commits them in turn.
  /// </summary>
  private static void MeasureNaming(string databasePath, int count)
  {
    var geodataRoot = Environment.GetEnvironmentVariable("MINNEX_GEODATA_TEST_ROOT");
    if (string.IsNullOrWhiteSpace(geodataRoot))
    {
      TestGroups.Skip("PlacesScaleTests: naming throughput", "a geodata folder (MINNEX_GEODATA_TEST_ROOT)");
      return;
    }

    var indexRoot = Environment.GetEnvironmentVariable(GeodataRealDataTests.IndexRootEnvironmentName) is { Length: > 0 } configured
        ? configured
        : Path.Combine(Path.GetDirectoryName(databasePath)!, "geodata-index");
    using var geodata = new GeodataService(new GeodataOptions(() => TestGeodata.AllIn(geodataRoot), indexRoot));
    var watch = Stopwatch.StartNew();
    geodata.Namer.GetAwaiter().GetResult();
    var loadSeconds = watch.Elapsed.TotalSeconds;
    var executor = new NamePlacesStageExecutor(databasePath, geodata);
    var total = Math.Min(count, 200_000);
    var batches = new System.Collections.Concurrent.ConcurrentQueue<PipelineWorkItem[]>(
        Enumerable.Range(1, total).Chunk(executor.LaneProfile.BatchSize)
            .Select(chunk => chunk.Select(ordinal => new PipelineWorkItem($"work_{ordinal}", ordinal, null, null, $"minnex_item_{ordinal:D8}")).ToArray()));
    var lanes = Math.Max(2, Environment.ProcessorCount / 4);
    var writerGate = new object();
    var commitTicks = 0L;
    var named = 0;
    using var writer = PipelineSqlite.OpenReadWrite(databasePath);
    watch.Restart();
    Parallel.For(0, lanes, new ParallelOptions { MaxDegreeOfParallelism = lanes }, laneIndex =>
    {
      using var lane = executor.OpenLane(new StageLaneContext(databasePath, "job_scale", "subtask_scale", PipelineReferenceStages.NamePlacesStageId, PipelineExecutionClass.ProviderBound, default, laneIndex, (_, _) => { }));
      while (batches.TryDequeue(out var batch))
      {
        var commit = lane.ExecuteBatch(batch, CancellationToken.None);
        lock (writerGate)
        {
          var started = Stopwatch.GetTimestamp();
          using var transaction = writer.BeginTransaction(deferred: false);
          using var command = writer.CreateCommand();
          command.Transaction = transaction;
          named += commit(command).Count(result => result.Result.OutputFields!.ContainsKey("place_id"));
          transaction.Commit();
          commitTicks += Stopwatch.GetTimestamp() - started;
        }
      }
    });
    var seconds = watch.Elapsed.TotalSeconds;
    using var read = PipelineSqlite.OpenRead(databasePath);
    using var query = read.CreateCommand();
    query.CommandText = "SELECT COUNT(*) FROM places;";
    var places = Convert.ToInt64(query.ExecuteScalar(), CultureInfo.InvariantCulture);
    Console.WriteLine($"Places scale: name_places named {named:N0} of {total:N0} items with {lanes} lanes in {seconds:F1} s ({total / seconds:N0} items per second; the single writer's commits took {Stopwatch.GetElapsedTime(0, commitTicks).TotalSeconds:F1} s); {places:N0} place records; geodata ready in {loadSeconds:F1} s.");
  }

  /// <summary>Writes the synthetic library in one transaction and returns how many items are located.</summary>
  private static int Seed(string databasePath, int count)
  {
    using (var bootstrap = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
    {
      bootstrap.Open();
      using var command = bootstrap.CreateCommand();
      command.CommandText = "PRAGMA journal_mode = WAL; CREATE TABLE IF NOT EXISTS schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')), description TEXT NOT NULL);";
      command.ExecuteNonQuery();
      using var transaction = bootstrap.BeginTransaction();
      command.Transaction = transaction;
      TestLibrarySchema.Apply(command);
      command.CommandText = """
          INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
          VALUES ('job_scale', 'import', 'Scale', 'running', '["place_in_time"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', '2026-01-01T00:00:00.000Z');
          INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_scale', 'job_scale', 'place_in_time', 'Place in Time', '2026-01-01T00:00:00.000Z');
          """;
      command.ExecuteNonQuery();
      transaction.Commit();
    }

    var random = new Random(3);
    const int placeCount = 2_000;
    var centres = new (double Lat, double Lon, string Place)[placeCount];
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = """
          INSERT INTO places (id, level, kind, label, name, parent_id, local, town, county, country, country_code, latitude, longitude, updated_at)
          VALUES ($id, $level, 'named', $label, $name, $parent, $local, $town, $county, $country, $code, $lat, $lon, '2026-01-01T00:00:00.000Z');
          """;
      var id = command.Parameters.Add("$id", SqliteType.Text);
      var level = command.Parameters.Add("$level", SqliteType.Text);
      var label = command.Parameters.Add("$label", SqliteType.Text);
      var name = command.Parameters.Add("$name", SqliteType.Text);
      var parent = command.Parameters.Add("$parent", SqliteType.Text);
      var local = command.Parameters.Add("$local", SqliteType.Text);
      var town = command.Parameters.Add("$town", SqliteType.Text);
      var county = command.Parameters.Add("$county", SqliteType.Text);
      var country = command.Parameters.Add("$country", SqliteType.Text);
      var code = command.Parameters.Add("$code", SqliteType.Text);
      var lat = command.Parameters.Add("$lat", SqliteType.Real);
      var lon = command.Parameters.Add("$lon", SqliteType.Real);
      void Place(string placeId, string placeLevel, string placeName, string? parentId, string? placeLocal, string? placeTown, string? placeCounty, string placeCountry, string placeCode)
      {
        id.Value = placeId;
        level.Value = placeLevel;
        label.Value = placeLocal ?? placeTown ?? placeCounty ?? placeCountry;
        name.Value = placeName;
        parent.Value = (object?)parentId ?? DBNull.Value;
        local.Value = (object?)placeLocal ?? DBNull.Value;
        town.Value = (object?)placeTown ?? DBNull.Value;
        county.Value = (object?)placeCounty ?? DBNull.Value;
        country.Value = placeCountry;
        code.Value = placeCode;
        lat.Value = DBNull.Value;
        lon.Value = DBNull.Value;
        command.ExecuteNonQuery();
      }

      foreach (var (countryCode, countryName) in CountryNames)
      {
        Place($"country:{countryCode}", "country", countryName, null, null, null, null, countryName, countryCode);
        for (var c = 0; c < 10; c++)
        {
          Place($"{countryCode}:county:{c}", "county", $"County {c}", $"country:{countryCode}", null, null, $"County {c}", countryName, countryCode);
          for (var t = 0; t < 8; t++)
          {
            Place($"{countryCode}:county:{c}/town:{t}", "town", $"Town {c}.{t}", $"{countryCode}:county:{c}", null, $"Town {c}.{t}", $"County {c}", countryName, countryCode);
          }
        }
      }

      string[] codes = ["NO", "NO", "NO", "SE", "DK", "IT", "GR"];
      for (var p = 0; p < placeCount; p++)
      {
        var countryCode = codes[random.Next(codes.Length)];
        var (baseLat, baseLon) = countryCode switch
        {
          "NO" => (58.5 + (random.NextDouble() * 12), 5 + (random.NextDouble() * 20)),
          "SE" => (56 + (random.NextDouble() * 10), 12 + (random.NextDouble() * 10)),
          "DK" => (54.8 + (random.NextDouble() * 2.5), 8.5 + (random.NextDouble() * 4)),
          "IT" => (38 + (random.NextDouble() * 8), 8 + (random.NextDouble() * 10)),
          _ => (35.5 + (random.NextDouble() * 5), 20.5 + (random.NextDouble() * 5)),
        };
        var countyNumber = random.Next(10);
        var townNumber = random.Next(8);
        var townId = $"{countryCode}:county:{countyNumber}/town:{townNumber}";
        var placeId = $"{townId}/local:{p}";
        Place(placeId, "local", $"Local {p}, Town {countyNumber}.{townNumber}", townId, $"Local {p}", $"Town {countyNumber}.{townNumber}", $"County {countyNumber}", CountryNames[countryCode], countryCode);
        centres[p] = (baseLat, baseLon, placeId);
      }

      transaction.Commit();
    }

    var locatedCount = 0;
    using (var transaction = connection.BeginTransaction())
    using (var items = connection.CreateCommand())
    using (var places = connection.CreateCommand())
    {
      items.Transaction = transaction;
      places.Transaction = transaction;
      items.CommandText = """
          INSERT INTO minnex_items (ordinal, id, canonical_file_copy_id, display_name, captured_at, captured_at_precision, latitude, longitude, created_at, updated_at)
          VALUES ($ordinal, $id, $copy, 'photo.jpg', $at, 'datetime', $lat, $lon, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
          """;
      var ordinal = items.Parameters.Add("$ordinal", SqliteType.Integer);
      var id = items.Parameters.Add("$id", SqliteType.Text);
      var copy = items.Parameters.Add("$copy", SqliteType.Text);
      var at = items.Parameters.Add("$at", SqliteType.Text);
      var itemLat = items.Parameters.Add("$lat", SqliteType.Real);
      var itemLon = items.Parameters.Add("$lon", SqliteType.Real);
      places.CommandText = """
          INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, inputs, stage_version, derived_by, derived_at)
          VALUES ($id, $lat, $lon, $source, $own, 0, $place, 'seeded', 1, $by, '2026-01-01T00:00:00.000Z');
          """;
      var placeItem = places.Parameters.Add("$id", SqliteType.Text);
      var placeLat = places.Parameters.Add("$lat", SqliteType.Real);
      var placeLon = places.Parameters.Add("$lon", SqliteType.Real);
      var source = places.Parameters.Add("$source", SqliteType.Text);
      var own = places.Parameters.Add("$own", SqliteType.Integer);
      var place = places.Parameters.Add("$place", SqliteType.Text);
      var by = places.Parameters.Add("$by", SqliteType.Text);

      // Twenty years of photos, in bursts of a day: consecutive ordinals are minutes apart.
      var clock = new DateTime(2006, 1, 1, 9, 0, 0);
      var centre = centres[0];
      for (var n = 1; n <= count; n++)
      {
        if (n % 200 == 1)
        {
          clock = clock.AddDays(random.Next(1, 3)).Date.AddHours(8 + random.Next(4));
          centre = centres[(int)Math.Min(placeCount - 1, Math.Floor(Math.Pow(random.NextDouble(), 2.2) * placeCount))];
        }

        clock = clock.AddSeconds(random.Next(20, 200));
        var hasGps = random.NextDouble() < 0.9;
        var pointLat = centre.Lat + ((random.NextDouble() - 0.5) * 0.02);
        var pointLon = centre.Lon + ((random.NextDouble() - 0.5) * 0.04);
        ordinal.Value = n;
        id.Value = $"minnex_item_{n:D8}";
        copy.Value = $"file_copy_{n:D8}";
        at.Value = clock.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        itemLat.Value = hasGps ? pointLat : DBNull.Value;
        itemLon.Value = hasGps ? pointLon : DBNull.Value;
        items.ExecuteNonQuery();
        placeItem.Value = id.Value;
        placeLat.Value = pointLat;
        placeLon.Value = pointLon;
        source.Value = hasGps ? "gps" : "nearby";
        own.Value = hasGps ? 1 : 0;
        place.Value = centre.Place;
        by.Value = hasGps ? "name_places" : "place_in_time";
        places.ExecuteNonQuery();
        locatedCount++;
      }

      transaction.Commit();
    }

    return locatedCount;
  }
}
