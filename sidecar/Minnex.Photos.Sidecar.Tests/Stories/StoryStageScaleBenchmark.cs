using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;
using static StoryTestSupport;

/// <summary>
/// The story stages on 1,000,000 synthetic minnex items written into the real tables: 20 years of
/// photos, most at home with GPS, a trip away every few weeks, date-only, rough and undated items,
/// and 5,000 workouts of which 1,000 have a route of 1,000 points. Each stage runs its real pass
/// and commit; the chapters query runs on the whole library and on narrowed views. Opt-in: it
/// writes a database of about a gigabyte in the temporary folder and removes it afterwards.
/// </summary>
internal static class StoryStageScaleBenchmark
{
  private const int ItemCount = 1_000_000;
  private const int PassItems = 5_000;
  private static readonly DateTime First = new(2006, 1, 1);

  public static void Run()
  {
    using var library = new StoryTestLibrary();
    var random = new Random(20260929);
    var watch = Stopwatch.StartNew();
    var ids = Seed(library, random);
    Console.WriteLine($"story stages scale: seeded {ids.Count:N0} minnex items and {library.Scalar<long>("SELECT COUNT(*) FROM activities;"):N0} workouts in {watch.Elapsed.TotalSeconds:0.0} s");

    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      var load = Stopwatch.StartNew();
      var all = StoryItems.LoadAll(connection);
      Console.WriteLine($"story stages scale: StoryItems.LoadAll read {all.Count:N0} items in {load.Elapsed.TotalSeconds:0.00} s");
    }

    // A track import's merge pass links the whole library.
    Time("merge_workouts (library-wide link)", () => library.RunOnFiles(new MergeWorkoutsStageExecutor(), new[] { "pass" }));
    Console.WriteLine($"story stages scale: {library.Scalar<long>("SELECT COUNT(*) FROM activity_links;"):N0} links, {library.Scalar<long>("SELECT COUNT(*) FROM activity_links WHERE places_item = 1;"):N0} placing, {library.Scalar<long>("SELECT COUNT(*) FROM clock_corrections;"):N0} clock corrections");

    // An import pass of 5,000 new items.
    var pass = ids.Skip(ItemCount / 2).Take(PassItems).ToArray();
    Time("link_workouts (pass of 5,000)", () => library.RunOnItems(new LinkWorkoutsStageExecutor(), pass));
    Time("find_trips (library-wide)", () => library.RunOnItems(new FindTripsStageExecutor(), pass));
    Console.WriteLine($"story stages scale: {library.Scalar<long>("SELECT COUNT(*) FROM trips;"):N0} trips holding {library.Scalar<long>("SELECT COUNT(*) FROM trip_items;"):N0} items");
    Time("find_trips (again, nothing changed)", () => library.RunOnItems(new FindTripsStageExecutor(), pass));

    // The first summaries of the whole library, then incremental passes.
    var summarize = new SummarizeDaysStageExecutor();
    Time("summarize_days (whole library in one pass)", () => library.RunOnItems(summarize, ids));
    Console.WriteLine($"story stages scale: {library.Scalar<long>("SELECT COUNT(*) FROM day_summaries;"):N0} day summaries in {library.Scalar<long>("SELECT COUNT(DISTINCT chapter_id) FROM day_summaries;"):N0} chapters");
    Time("summarize_days (pass of 5,000)", () => library.RunOnItems(summarize, pass));

    // Weather: a batch of 100 while weather is off, then with every cell day cached.
    var weatherBatch = ids.Skip(1_000).Take(FetchWeatherStageExecutor.ItemsPerBatch).ToArray();
    Time("fetch_weather (batch of 100, weather off)", () => library.RunOnItems(new FetchWeatherStageExecutor(library.Weather, null), weatherBatch));

    // Facets over the whole library.
    FacetFill(library, ids);

    // Chapters of the whole library and of narrowed views, as the query layer asks.
    Chapters(library, ids, random);
  }

  private static void Time(string name, Action action)
  {
    var watch = Stopwatch.StartNew();
    action();
    Console.WriteLine($"story stages scale: {name} in {watch.Elapsed.TotalSeconds:0.00} s");
  }

  private static void FacetFill(StoryTestLibrary library, IReadOnlyList<string> ids)
  {
    using var connection = PipelineSqlite.OpenRead(library.Path);
    var ordinals = new Dictionary<string, int>(ids.Count, StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT id, ordinal FROM minnex_items;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        ordinals[reader.GetString(0)] = reader.GetInt32(1);
      }
    }

    var items = ids.Select(id => new FacetItem(id, ordinals[id])).ToArray();
    foreach (var source in StoryFacets.Sources(new ShownTrips(library.Path)))
    {
      var batch = new FacetIndexBatch();
      foreach (var definition in source.Dimensions)
      {
        batch.DefineDimension(definition);
      }

      var watch = Stopwatch.StartNew();
      source.Fill(batch, connection, items, CancellationToken.None);
      Console.WriteLine($"story stages scale: facet source {source.Dimensions[0].Key} filled {items.Length:N0} items in {watch.Elapsed.TotalSeconds:0.00} s");
    }
  }

  private static void Chapters(StoryTestLibrary library, IReadOnlyList<string> ids, Random random)
  {
    var chapters = new TimelineChapters(library.Path);
    int[] ordinals;
    using (var connection = PipelineSqlite.OpenRead(library.Path))
    using (var command = connection.CreateCommand())
    {
      // Newest first, as the grid shows the library.
      command.CommandText = "SELECT ordinal FROM minnex_items ORDER BY captured_at DESC, ordinal;";
      var list = new List<int>(ids.Count);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        list.Add(reader.GetInt32(0));
      }

      ordinals = list.ToArray();
    }

    var load = Stopwatch.StartNew();
    var first = chapters.Query(ordinals);
    Console.WriteLine($"story stages scale: timeline.chapters first read (loads the timeline index) {load.Elapsed.TotalMilliseconds:0} ms, {first["chapters"]!.AsArray().Count:N0} chapters");
    Report("timeline.chapters whole library", Enumerable.Range(0, 40).Select(_ => Measure(() => chapters.Query(ordinals))).ToArray());
    var half = ordinals.Where(ordinal => ordinal % 2 == 0).ToArray();
    Report("timeline.chapters half the library", Enumerable.Range(0, 40).Select(_ => Measure(() => chapters.Query(half))).ToArray());
    var tiny = ordinals.Where(_ => random.Next(100) == 0).ToArray();
    var openIds = first["chapters"]!.AsArray().Take(5).Select(chapter => chapter!["id"]!.GetValue<string>()).ToArray();
    Report("timeline.chapters 1% view with 5 open chapters", Enumerable.Range(0, 40).Select(_ => Measure(() => chapters.Query(tiny, options: new TimelineChapterOptions(openIds)))).ToArray());
  }

  private static double Measure(Action action)
  {
    var watch = Stopwatch.StartNew();
    action();
    return watch.Elapsed.TotalMilliseconds;
  }

  private static void Report(string name, double[] samples)
  {
    Array.Sort(samples);
    var p50 = samples[samples.Length / 2];
    var p95 = samples[(int)Math.Ceiling(samples.Length * 0.95) - 1];
    Console.WriteLine($"story stages scale: {name}: p50 {p50:0.0} ms, p95 {p95:0.0} ms, max {samples[^1]:0.0} ms (n={samples.Length})");
    Check(p95 < 300, $"{name} must answer within 300 ms at the 95th percentile.");
  }

  /// <summary>Writes the synthetic library straight into the real tables and returns the minnex item ids.</summary>
  private static IReadOnlyList<string> Seed(StoryTestLibrary library, Random random)
  {
    var ids = new List<string>(ItemCount);
    var models = new[] { "iPhone 12", "iPhone 15 Pro", "EOS R6", "Pixel 7", "X100V" };
    var trips = new List<(DateTime From, DateTime To, double Lat, double Lon)>();
    for (var day = First.AddDays(10); day < First.AddYears(20); day = day.AddDays(20 + random.Next(20)))
    {
      trips.Add((day, day.AddDays(2 + random.Next(9)), 35 + (random.NextDouble() * 20), -5 + (random.NextDouble() * 30)));
    }

    using var connection = PipelineSqlite.OpenReadWrite(library.Path);
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = """
          INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at, captured_at, captured_at_precision, latitude, longitude, camera_model, mime_type)
          VALUES ($id, $copy, $name, '2026-01-01', '2026-01-01', $at, $precision, $lat, $lon, $camera, $mime);
          """;
      var id = command.Parameters.Add("$id", SqliteType.Text);
      var copy = command.Parameters.Add("$copy", SqliteType.Text);
      var name = command.Parameters.Add("$name", SqliteType.Text);
      var at = command.Parameters.Add("$at", SqliteType.Text);
      var precision = command.Parameters.Add("$precision", SqliteType.Text);
      var lat = command.Parameters.Add("$lat", SqliteType.Real);
      var lon = command.Parameters.Add("$lon", SqliteType.Real);
      var camera = command.Parameters.Add("$camera", SqliteType.Text);
      var mime = command.Parameters.Add("$mime", SqliteType.Text);
      command.Prepare();
      var span = (First.AddYears(20) - First).TotalSeconds;
      var trip = 0;
      var times = Enumerable.Range(0, ItemCount).Select(_ => First.AddSeconds(Math.Floor(random.NextDouble() * span))).Order().ToArray();
      for (var index = 0; index < ItemCount; index++)
      {
        var time = times[index];
        while (trip < trips.Count - 1 && trips[trip].To < time)
        {
          trip++;
        }

        var away = time >= trips[trip].From && time <= trips[trip].To;
        var roll = random.Next(100);
        var minnexId = $"minnex_item_{index:D8}";
        ids.Add(minnexId);
        id.Value = minnexId;
        copy.Value = $"file_copy_{index:D8}";
        name.Value = $"IMG_{index:D8}";
        if (roll < 1)
        {
          at.Value = DBNull.Value;
          precision.Value = "unknown";
        }
        else if (roll < 3)
        {
          at.Value = time.ToString("yyyy-MM-01", CultureInfo.InvariantCulture);
          precision.Value = "month";
        }
        else if (roll < 10)
        {
          at.Value = time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
          precision.Value = "date";
        }
        else
        {
          at.Value = time.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
          precision.Value = "datetime";
        }

        var located = random.Next(100) < 60;
        lat.Value = located ? (away ? trips[trip].Lat : 59.91) + ((random.NextDouble() - 0.5) * 0.05) : DBNull.Value;
        lon.Value = located ? (away ? trips[trip].Lon : 10.75) + ((random.NextDouble() - 0.5) * 0.05) : DBNull.Value;
        camera.Value = models[random.Next(models.Length)];
        mime.Value = random.Next(20) == 0 ? "video/mp4" : "image/jpeg";
        command.ExecuteNonQuery();
      }

      transaction.Commit();
    }

    SeedWorkouts(connection, random);
    return ids;
  }

  /// <summary>5,000 workouts through 20 years near home; every fifth has a route of 1,000 points.</summary>
  private static void SeedWorkouts(SqliteConnection connection, Random random)
  {
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var spacing = (First.AddYears(20) - First).TotalSeconds / 5_000;
    for (var index = 0; index < 5_000; index++)
    {
      var start = DateTime.SpecifyKind(First.AddSeconds((index * spacing) + random.Next(3_600)), DateTimeKind.Utc);
      WorkoutSource source;
      var key = $"track_file_scale_{index:D5}";
      if (index % 5 == 0)
      {
        var route = new SyntheticRoute(start, 59.85 + (random.NextDouble() * 0.1), 10.7 + (random.NextDouble() * 0.1), 1_000, StepSeconds: 5, DegreesPerStep: 0.0001);
        var parsed = TrackXmlReaders.ReadGpx(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(SyntheticTracks.Gpx(route))));
        source = new WorkoutSource(key, TrackFormat.Gpx, "Run", "Test Watch", WorkoutSummarizer.Summarize(parsed, "run")!, 60);
      }
      else
      {
        source = new WorkoutSummaryRow(1, "Walk", "walking", "Gyroscope", start, start.AddMinutes(30 + random.Next(60)), 2_000 + random.Next(5_000), null, null).ToSource(key, 60);
      }

      var workout = new Workout($"activity_scale_{index:D5}", source, new[] { source }, null);
      WorkoutSourceRows.Upsert(command, source);
      command.Parameters.Clear();
      command.CommandText = "UPDATE activity_sources SET activity_id = $activity WHERE source_key = $key;";
      command.Parameters.AddWithValue("$activity", workout.Id);
      command.Parameters.AddWithValue("$key", key);
      command.ExecuteNonQuery();
      ActivityRows.Upsert(command, workout, "2026-01-01T00:00:00Z");
    }

    transaction.Commit();
  }
}
