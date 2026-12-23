using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

/// <summary>
/// The location history at scale (opt-in): 5,000,000 positions over 10 years (MINNEX_TIMELINE_SCALE_POINTS to change
/// it) written as Takeout's raw records, read through read_locations into a real library, every day merged by
/// merge_timeline, and place_in_time run over a library of 1,000,000 photos (MINNEX_TIMELINE_SCALE_ITEMS) in the
/// engine's passes of 2,000. It prints read throughput, the stored bytes per position, the merge time per day and
/// the pass times.
/// </summary>
internal static class LocationScaleTests
{
  private static readonly DateTime First = new(2014, 1, 1, 0, 0, 0, DateTimeKind.Utc);
  private static readonly (double Lat, double Lon) Home = (59.91, 10.75);
  private static readonly (double Lat, double Lon) Work = (59.955, 10.75);
  private const int Days = 3_652;

  public static void Run()
  {
    var points = Setting("MINNEX_TIMELINE_SCALE_POINTS", 5_000_000);
    var itemCount = Setting("MINNEX_TIMELINE_SCALE_ITEMS", 1_000_000);
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "timeline-scale", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
      var records = Path.Combine(root, "Records.json");
      var watch = Stopwatch.StartNew();
      long written;
      using (var stream = new FileStream(records, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
      {
        SyntheticLocationExports.Records(stream, Fixes(points));
        written = stream.Length;
      }

      Console.WriteLine($"timeline scale: wrote {points:N0} positions over {Days:N0} days as raw records: {written / 1e6:N0} MB in {watch.Elapsed.TotalSeconds:F1} s");
      var databasePath = Path.Combine(root, "library.sqlite");
      Bootstrap(databasePath);

      watch.Restart();
      var run = PipelineEngineTestSupport.RunGenerator(new ReadLocationsStageExecutor(), databasePath, "job_scale", "subtask_read_locations", LocationStageContracts.ReadLocationsStageId,
          JsonSerializer.SerializeToElement(new { files = new[] { records }, timeZone = "Europe/Oslo" }));
      var readSeconds = watch.Elapsed.TotalSeconds;
      var (chunks, stored, positions) = Chunks(databasePath);
      Console.WriteLine($"timeline scale: read_locations read {positions:N0} positions in {readSeconds:F1} s ({positions / readSeconds:N0} positions/s, {written / 1e6 / readSeconds:F0} MB/s) in {run.Items.Count:N0} commits; " +
          $"{chunks:N0} chunks, {stored / (double)positions:F2} stored bytes per position ({stored / 1e6:F1} MB)");
      Require(positions == points, "Every position is stored.");

      MeasureMerge(databasePath);
      MeasurePlacing(databasePath, itemCount);
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }

  private static int Setting(string name, int fallback) =>
      int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : fallback;

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>
  /// A working life: nights and afternoons at home, commutes to work 5 km north and back, days at work, an evening
  /// walk; every 60th day on a five-day trip 500 km south. Sampling dense while moving, sparse while still, so each
  /// day holds its share of the positions; one fix in twenty is a rougher Wi-Fi fix.
  /// </summary>
  private static IEnumerable<Fix> Fixes(int total)
  {
    var perDay = total / Days;
    var random = new Random(17);
    var emitted = 0;
    for (var day = 0; day < Days && emitted < total; day++)
    {
      var date = First.AddDays(day);
      var away = day % 60 is >= 30 and < 35;
      var home = away ? (Home.Lat - 4.5, Home.Lon) : Home;
      var work = away ? (home.Item1 + 0.02, home.Item2 + 0.05) : Work;
      var count = day == Days - 1 ? total - emitted : perDay;
      (double Share, TimeSpan From, TimeSpan To, (double, double) A, (double, double) B, bool Loop)[] segments =
      [
          (0.08, TimeSpan.Zero, TimeSpan.FromHours(7.5), home, home, false),
          (0.12, TimeSpan.FromHours(7.5), TimeSpan.FromHours(8), home, work, false),
          (0.12, TimeSpan.FromHours(8), TimeSpan.FromHours(16), work, work, false),
          (0.12, TimeSpan.FromHours(16), TimeSpan.FromHours(16.5), work, home, false),
          (0.48, TimeSpan.FromHours(18), TimeSpan.FromHours(19.5), home, home, true),
          (0.08, TimeSpan.FromHours(19.5), TimeSpan.FromHours(24), home, home, false),
      ];
      var left = count;
      for (var index = 0; index < segments.Length; index++)
      {
        var (share, from, to, a, b, loop) = segments[index];
        var n = index == segments.Length - 1 ? left : (int)Math.Round(count * share);
        left -= n;
        var step = (to - from).TotalSeconds / Math.Max(1, n);
        for (var k = 0; k < n; k++)
        {
          var t = date.Add(from).AddSeconds((int)(k * step));
          var fraction = n <= 1 ? 0 : k / (double)(n - 1);
          double lat;
          double lon;
          if (loop)
          {
            var angle = fraction * 2 * Math.PI;
            lat = a.Item1 + (0.006 * Math.Sin(angle));
            lon = a.Item2 + (0.012 * (1 - Math.Cos(angle)));
          }
          else
          {
            lat = a.Item1 + ((b.Item1 - a.Item1) * fraction) + ((random.NextDouble() - 0.5) * 0.0002);
            lon = a.Item2 + ((b.Item2 - a.Item2) * fraction) + ((random.NextDouble() - 0.5) * 0.0004);
          }

          var wifi = random.Next(20) == 0;
          yield return new Fix(t, lat, lon, wifi ? 30 + random.Next(40) : 4 + random.Next(12), 60 + random.Next(20));
          emitted++;
        }
      }
    }
  }

  private static void Bootstrap(string databasePath)
  {
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA journal_mode = WAL; CREATE TABLE IF NOT EXISTS schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')), description TEXT NOT NULL);";
    command.ExecuteNonQuery();
    using var transaction = connection.BeginTransaction();
    command.Transaction = transaction;
    TestLibrarySchema.Apply(command);
    command.CommandText = """
        INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, parallelism_config, job_params, created_at)
        VALUES ('job_scale', 'import', 'Scale', 'running', '["place_in_time"]', '[]', '{"nodes":[]}', '{"subtaskSlots":1,"stageOverrides":{}}', '{}', '2026-01-01T00:00:00.000Z');
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ('subtask_place_in_time', 'job_scale', 'place_in_time', 'Place in Time', '2026-01-01T00:00:00.000Z');
        """;
    command.ExecuteNonQuery();
    transaction.Commit();
  }

  private static (long Chunks, long Bytes, long Positions) Chunks(string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*), SUM(length(data)), SUM(point_count) FROM location_chunks;";
    using var reader = command.ExecuteReader();
    reader.Read();
    return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
  }

  /// <summary>merge_timeline over every dirty day in its passes, and single days merged alone for their spread.</summary>
  private static void MeasureMerge(string databasePath)
  {
    var executor = new MergeTimelineStageExecutor();
    var items = new[] { new PipelineWorkItem("work_merge", 0, null, null, null) };
    var jobParams = JsonSerializer.SerializeToElement(new { timeZone = "Europe/Oslo" });
    var watch = Stopwatch.StartNew();
    var passes = 0;
    while (Count(databasePath, "SELECT COUNT(*) FROM timeline_dirty_days;") > 0)
    {
      PipelineEngineTestSupport.RunLaneBatch(executor, databasePath, "job_scale", "subtask_merge_timeline", LocationStageContracts.MergeTimelineStageId, items, jobParams);
      passes++;
    }

    var seconds = watch.Elapsed.TotalSeconds;
    var days = Count(databasePath, "SELECT COUNT(*) FROM timeline_days;");
    var stays = Count(databasePath, "SELECT COUNT(*) FROM stays;");
    var merged = Count(databasePath, "SELECT SUM(point_count) FROM timeline_days;");
    var bytes = Count(databasePath, "SELECT SUM(length(data)) FROM timeline_days;");

    var single = new List<double>();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      var random = new Random(5);
      for (var sample = 0; sample < 200; sample++)
      {
        var day = DateOnly.FromDateTime(First.AddDays(random.Next(Days)));
        var started = Stopwatch.GetTimestamp();
        TimelineMerge.Merge(TimelineReads.DayInputs(connection, day, TimelineReads.LongestVisitDays(connection)), (_, _) => 60);
        single.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
      }
    }

    single.Sort();
    Console.WriteLine($"timeline scale: merge_timeline merged {days:N0} days in {passes:N0} passes in {seconds:F1} s ({seconds * 1_000 / Math.Max(1, days):F1} ms per day with the writes); " +
        $"a day merged alone: median {single[single.Count / 2]:F1} ms, p95 {single[(int)(single.Count * 0.95)]:F1} ms; {merged:N0} merged positions ({bytes / (double)Math.Max(1, merged):F2} bytes each), {stays:N0} stays");
  }

  private static long Count(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return command.ExecuteScalar() is long value ? value : 0;
  }

  /// <summary>
  /// A million photos over the ten years, 60% with GPS (the others' moments covered by the timeline or not), and
  /// place_in_time in passes of 2,000 claimed items over the photos without GPS.
  /// </summary>
  private static void MeasurePlacing(string databasePath, int count)
  {
    var watch = Stopwatch.StartNew();
    var withoutGps = SeedPhotos(databasePath, count);
    Console.WriteLine($"timeline scale: seeded {count:N0} photos ({withoutGps.Count:N0} without GPS) in {watch.Elapsed.TotalSeconds:F1} s");
    var executor = new PlaceInTimeStageExecutor(databasePath, () => new LibraryPlaceSources());
    var passes = new List<double>();
    var how = new Dictionary<string, long>(StringComparer.Ordinal);
    watch.Restart();
    foreach (var chunk in withoutGps.Chunk(2_000))
    {
      var items = chunk.Select((id, index) => new PipelineWorkItem($"work_{id}", index, null, null, id)).ToArray();
      var started = Stopwatch.GetTimestamp();
      var results = PipelineEngineTestSupport.RunLaneBatch(executor, databasePath, "job_scale", "subtask_place_in_time", PipelineReferenceStages.PlaceInTimeStageId, items, default);
      passes.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
      foreach (var result in results)
      {
        var value = result.Result.OutputFields![PipelineReferenceStages.InferredLocationField.Value];
        how[value] = how.GetValueOrDefault(value) + 1;
      }
    }

    var total = watch.Elapsed.TotalSeconds;
    passes.Sort();
    Console.WriteLine($"timeline scale: place_in_time placed {withoutGps.Count:N0} photos without GPS in {passes.Count:N0} passes of 2,000 in {total:F1} s: median pass {passes[passes.Count / 2]:F0} ms, p95 {passes[(int)(passes.Count * 0.95)]:F0} ms, slowest {passes[^1]:F0} ms; " +
        string.Join(", ", how.OrderByDescending(entry => entry.Value).Select(entry => $"{entry.Key} {entry.Value:N0}")));
    Require(how.GetValueOrDefault("timeline") > withoutGps.Count / 4, "Many photos without GPS are placed from the timeline.");
  }

  private static List<string> SeedPhotos(string databasePath, int count)
  {
    var random = new Random(23);
    var withoutGps = new List<string>();
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        INSERT INTO minnex_items (ordinal, id, canonical_file_copy_id, display_name, captured_at, captured_at_precision, latitude, longitude, created_at, updated_at)
        VALUES ($ordinal, $id, $copy, 'photo.jpg', $at, 'datetime', $lat, $lon, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        """;
    var ordinal = command.Parameters.Add("$ordinal", SqliteType.Integer);
    var id = command.Parameters.Add("$id", SqliteType.Text);
    var copy = command.Parameters.Add("$copy", SqliteType.Text);
    var at = command.Parameters.Add("$at", SqliteType.Text);
    var lat = command.Parameters.Add("$lat", SqliteType.Real);
    var lon = command.Parameters.Add("$lon", SqliteType.Real);
    var perDay = count / (double)Days;
    for (var n = 1; n <= count; n++)
    {
      var day = (int)((n - 1) / perDay);
      var local = First.AddDays(day).AddHours(1).AddSeconds(random.Next(0, 23 * 3_600)).AddMilliseconds(random.Next(1, 999));
      ordinal.Value = n;
      var minnexItemId = string.Create(CultureInfo.InvariantCulture, $"minnex_item_{n:D8}");
      id.Value = minnexItemId;
      copy.Value = "copy_" + minnexItemId;
      at.Value = local.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture);
      if (random.NextDouble() < 0.6)
      {
        lat.Value = Home.Lat + ((random.NextDouble() - 0.5) * 0.05);
        lon.Value = Home.Lon + ((random.NextDouble() - 0.5) * 0.1);
      }
      else
      {
        lat.Value = DBNull.Value;
        lon.Value = DBNull.Value;
        withoutGps.Add(minnexItemId);
      }

      command.ExecuteNonQuery();
    }

    transaction.Commit();
    return withoutGps;
  }
}
