using System.Diagnostics;
using System.Globalization;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;
using static StoryTestSupport;

/// <summary>
/// The weather retry on a library of 1,000,000 minnex items, each with its weather row: 100,000 photos say the service was
/// not reached, 20 on each of 5,000 cell days, whose failed lookups the retries keep. Measures giving those photos their
/// waits, deleting photos that wait, a round with nothing due, a round with more due than it asks for, and the writes of
/// a failed try and of an answer, and checks that a round reads no table whole.
/// </summary>
internal static class WeatherRetryScaleTests
{
  private const int ItemCount = 1_000_000;
  private const int WaitingCount = 100_000;
  private const int CellDays = 5_000;
  private static readonly DateTimeOffset Now = new(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);

  public static void Run()
  {
    using var library = new StoryTestLibrary();
    var watch = Stopwatch.StartNew();
    Build(library);
    Console.WriteLine($"weather retry scale: built {ItemCount:N0} minnex items and weather rows, {WaitingCount:N0} not reached, in {watch.Elapsed.TotalSeconds:0.0} s");

    watch.Restart();
    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      WeatherRetryRows.WaitAsStored(command, null, Now);
      transaction.Commit();
    }

    Console.WriteLine($"weather retry scale: gave {WaitingCount:N0} photos the waits of {CellDays:N0} failed lookups in {watch.Elapsed.TotalSeconds:0.00} s");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), (long)WaitingCount, "Every photo not reached waits.");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM weather_cell_day_retries;"), (long)CellDays, "Every failed lookup is kept.");

    // 200 cell days are due (4,000 photos); the others are due in an hour. 1,000 of the due photos go to recently
    // deleted, which ends their waits.
    library.Execute("UPDATE item_weather_waits SET due_at = $later;", ("$later", WeatherRetryRows.Text(Now + TimeSpan.FromHours(1))));
    library.Execute("UPDATE item_weather_waits SET due_at = $due WHERE latitude_steps = 1000 AND longitude_steps < 200;", ("$due", WeatherRetryRows.Text(Now - TimeSpan.FromMinutes(1))));
    var (_, minnexItems) = LibraryIdentityIntent.Create(library.Path, "host_test");
    var deleting = library.Column("SELECT minnex_item_id FROM item_weather_waits WHERE latitude_steps = 1000 AND longitude_steps < 50;");
    watch.Restart();
    foreach (var id in deleting)
    {
      minnexItems.Delete(id);
    }

    Console.WriteLine($"weather retry scale: deleted {deleting.Count:N0} waiting photos in {watch.Elapsed.TotalSeconds:0.00} s");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits;"), (long)(WaitingCount - deleting.Count), "Deleted photos no longer wait.");
    library.SetSetting(IntentSettings.Weather, true);

    foreach (var analyzed in new[] { false, true })
    {
      if (analyzed)
      {
        library.Execute("ANALYZE;");
      }

      var plan = WeatherRetryTests.Plan(library.Path);
      Console.WriteLine($"weather retry scale: plan{(analyzed ? " after ANALYZE" : string.Empty)}: {string.Join(" / ", plan)}");
      Check(plan.Any(line => line.Contains("idx_item_weather_waits_due", StringComparison.Ordinal)), "The round reads the due index.");
      Check(plan.All(line => !line.StartsWith("SCAN", StringComparison.Ordinal) || line.Contains("USING", StringComparison.Ordinal)), "No table is read whole.");
    }

    var clock = Now - TimeSpan.FromHours(2);
    var client = new WeatherClient(new HttpClient(new NoService()));
    using var retry = new WeatherRetry(library.Path, client, new EngineDerivationRequests(), () => clock);
    var idle = Rounds(retry, 0, "a round with nothing due");
    clock = Now;
    var busy = Rounds(retry, WeatherRetry.ItemsPerRound, "a round with 3,000 photos due");
    Check(idle < TimeSpan.FromMilliseconds(250) && busy < TimeSpan.FromMilliseconds(250), "A round takes milliseconds at a million photos.");

    var cell = new WeatherCell(1000, 300);
    var date = new DateOnly(2019, 6, 1);
    var miss = Writes(library, command => WeatherRetryRows.StoreMiss(command, cell, date, "unreachable", null, Now, cached: false), "a failed try of a cell day 20 photos wait for");
    var answer = Writes(library, command => WeatherRetryRows.Answered(command, cell, date, Now), "an answer for a cell day 20 photos wait for");
    Check(miss < TimeSpan.FromMilliseconds(50) && answer < TimeSpan.FromMilliseconds(50), "The writes of a try take a key lookup each.");

    // The service answers again after lookups found none: every cell day whose lookup found no service and the photos
    // that wait for it are due at once, the most that answer ever writes.
    var later = library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits WHERE due_at > $now;", ("$now", WeatherRetryRows.Text(Now)));
    Writes(library, command => WeatherServiceReach.NotReached(command, Now - TimeSpan.FromMinutes(1)), "a lookup that found no service");
    var reached = Writes(library, command => WeatherServiceReach.Answered(command, Now), $"an answer after lookups found no service, with {later:N0} photos waiting for later");
    Equal(library.Scalar<long>("SELECT COUNT(*) FROM item_weather_waits WHERE due_at > $now;", ("$now", WeatherRetryRows.Text(Now))), 0L, "Every photo is due.");
    Check(reached < TimeSpan.FromSeconds(2), "Making every photo due once the service answers again takes a moment at a million photos.");
  }

  /// <summary>Twenty rounds; returns the slowest and checks how many photos each asked for.</summary>
  private static TimeSpan Rounds(WeatherRetry retry, int expected, string what)
  {
    var times = new List<TimeSpan>();
    for (var round = 0; round < 20; round++)
    {
      var watch = Stopwatch.StartNew();
      var asked = retry.Round();
      times.Add(watch.Elapsed);
      Equal(asked, expected, $"{what} asks for its photos.");
    }

    times.Sort();
    Console.WriteLine($"weather retry scale: {what}: median {times[times.Count / 2].TotalMilliseconds:0.00} ms, slowest {times[^1].TotalMilliseconds:0.00} ms");
    return times[^1];
  }

  /// <summary>Twenty writes of one kind, each in its own transaction; returns the slowest.</summary>
  private static TimeSpan Writes(StoryTestLibrary library, Action<SqliteCommand> write, string what)
  {
    var times = new List<TimeSpan>();
    for (var round = 0; round < 20; round++)
    {
      using var connection = PipelineSqlite.OpenReadWrite(library.Path);
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      var watch = Stopwatch.StartNew();
      write(command);
      times.Add(watch.Elapsed);
      transaction.Commit();
    }

    times.Sort();
    Console.WriteLine($"weather retry scale: {what}: median {times[times.Count / 2].TotalMilliseconds:0.00} ms, slowest {times[^1].TotalMilliseconds:0.00} ms");
    return times[^1];
  }

  /// <summary>
  /// The minnex items and their weather rows; every tenth photo says the service was not reached, on one of the cell days
  /// whose failed lookup the retries keep.
  /// </summary>
  private static void Build(StoryTestLibrary library)
  {
    using var connection = PipelineSqlite.OpenReadWrite(library.Path);
    using var transaction = connection.BeginTransaction();
    using var items = connection.CreateCommand();
    items.Transaction = transaction;
    items.CommandText = """
        INSERT INTO minnex_items (id, canonical_file_copy_id, display_name, created_at, updated_at)
        VALUES ($id, $id, $id, '2026-09-29T10:00:00.000Z', '2026-09-29T10:00:00.000Z');
        """;
    var itemId = items.Parameters.Add("$id", SqliteType.Text);
    using var weather = connection.CreateCommand();
    weather.Transaction = transaction;
    weather.CommandText = """
        INSERT INTO item_weather (minnex_item_id, state, weather_key, location_source, latitude, longitude, temperature, sky, stage_version, updated_at)
        VALUES ($id, $state, $key, 'gps', $lat, $lon, $temperature, $sky, 1, '2026-10-02T02:47:15.4625379Z');
        """;
    var weatherId = weather.Parameters.Add("$id", SqliteType.Text);
    var state = weather.Parameters.Add("$state", SqliteType.Text);
    var key = weather.Parameters.Add("$key", SqliteType.Text);
    var latitude = weather.Parameters.Add("$lat", SqliteType.Real);
    var longitude = weather.Parameters.Add("$lon", SqliteType.Real);
    var temperature = weather.Parameters.Add("$temperature", SqliteType.Real);
    var sky = weather.Parameters.Add("$sky", SqliteType.Text);
    for (var index = 0; index < ItemCount; index++)
    {
      var id = string.Create(CultureInfo.InvariantCulture, $"minnex_item_{index:x32}");
      itemId.Value = id;
      items.ExecuteNonQuery();
      // Cell day k of the photos not reached is the cell (1000 + k ÷ 500, k mod 500) on 1 June 2019.
      var waiting = index % (ItemCount / WaitingCount) == 0;
      var cellDay = index / (ItemCount / WaitingCount) % CellDays;
      var (lat, lon) = waiting ? ((1000 + (cellDay / 500)) / 20.0, cellDay % 500 / 20.0) : (59.91, 10.75);
      weatherId.Value = id;
      state.Value = waiting ? "unreachable" : "hour";
      key.Value = string.Create(CultureInfo.InvariantCulture, $"2019-06-01T12:00:00|{lat:0.000},{lon:0.000}");
      latitude.Value = lat;
      longitude.Value = lon;
      temperature.Value = waiting ? DBNull.Value : 12.5;
      sky.Value = waiting ? DBNull.Value : "clear";
      weather.ExecuteNonQuery();
    }

    using var misses = connection.CreateCommand();
    misses.Transaction = transaction;
    misses.CommandText = """
        INSERT INTO weather_cell_day_retries (latitude_steps, longitude_steps, date, failure, status_code, tries, tried_at, due_at)
        SELECT DISTINCT CAST(round(latitude * 20) AS INTEGER), CAST(round(longitude * 20) AS INTEGER), '2019-06-01', 'unreachable', NULL, 1,
            '2026-10-04T11:50:00.0000000Z', '2026-10-04T11:55:00.0000000Z'
        FROM item_weather WHERE state = 'unreachable';
        """;
    misses.ExecuteNonQuery();
    transaction.Commit();
  }

  private sealed class NoService : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new HttpRequestException("A round sends nothing.");
  }
}
