using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// Looks up again the weather of photos whose lookup brought none: no network, a service that asked for a rest, or an
/// answer without weather. Every few minutes, while weather is on and the service is not resting, a round asks the
/// weather stage for the photos whose cell day is due again (<see cref="WeatherRetryRows"/>), as one job. A round with
/// nothing due makes no job, no round asks while the job of an earlier one has not ended, and while lookups find no
/// service the rounds wait longer each time (<see cref="WeatherServiceReach"/>).
/// </summary>
internal sealed class WeatherRetry : IDisposable
{
  /// <summary>The photos one round asks for: the rest follow in the next rounds.</summary>
  public const int ItemsPerRound = 2_000;

  public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

  /// <summary>The derivation that runs the weather stage for minnex items (see <see cref="IntentDerivationRoutes"/>).</summary>
  public const string Derivation = "weather";

  private readonly string databasePath;
  private readonly WeatherClient client;
  private readonly EngineDerivationRequests requests;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly Timer timer;

  public WeatherRetry(string databasePath, WeatherClient client, EngineDerivationRequests requests, Func<DateTimeOffset>? utcNow = null)
  {
    this.databasePath = databasePath;
    this.client = client;
    this.requests = requests;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    timer = new Timer(_ => Round(), null, Interval, Interval);
  }

  /// <summary>Asks for the photos whose cell day is due again; returns how many it asked for.</summary>
  public int Round()
  {
    if (client.Resting)
    {
      return 0;
    }

    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      var now = utcNow();
      if (!Asks(connection, now))
      {
        return 0;
      }

      var ids = Due(connection, now, ItemsPerRound);
      if (ids.Count > 0)
      {
        requests.Request(Derivation, ids, EngineReason.ForLibrary(Derivation));
      }

      return ids.Count;
    }
    catch (SqliteException)
    {
      // The next round reads again.
      return 0;
    }
  }

  /// <summary>
  /// Whether a round may ask: weather is on, no request of an earlier round waits for its job or has a job that has not
  /// ended (the engine keeps a request's row until its job ended), and the rounds do not wait after lookups that found
  /// no service.
  /// </summary>
  private static bool Asks(SqliteConnection connection, DateTimeOffset now)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT EXISTS (SELECT 1 FROM library_settings WHERE key = $setting AND value = 'true')
           AND NOT EXISTS (SELECT 1 FROM engine_requests WHERE derivation = $derivation)
           AND NOT EXISTS (SELECT 1 FROM weather_service_reach WHERE due_at > $now AND due_at <= $latest);
        """;
    command.Parameters.AddWithValue("$setting", IntentSettings.Weather);
    command.Parameters.AddWithValue("$derivation", Derivation);
    command.Parameters.AddWithValue("$now", WeatherRetryRows.Text(now));
    // A wait longer than the longest one was set by a clock that ran ahead: it holds no round back.
    command.Parameters.AddWithValue("$latest", WeatherRetryRows.Text(now + WeatherRetryRows.Waits[^1]));
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
  }

  /// <summary>
  /// The photos whose cell day is due, the longest due first, of minnex items the library shows whose weather still says
  /// the service was not reached: a read of the due index from its start, and key lookups per photo.
  /// </summary>
  internal const string DueQuery = """
      SELECT w.minnex_item_id FROM item_weather_waits AS w
      JOIN minnex_items AS m ON m.id = w.minnex_item_id AND m.state = 'active'
      WHERE w.due_at <= $now
        AND EXISTS (SELECT 1 FROM item_weather AS i WHERE i.minnex_item_id = w.minnex_item_id AND i.state = 'unreachable')
      ORDER BY w.due_at
      LIMIT $limit;
      """;

  /// <summary>The photos a round asks for (<see cref="DueQuery"/>).</summary>
  internal static IReadOnlyList<string> Due(SqliteConnection connection, DateTimeOffset now, int limit)
  {
    using var command = connection.CreateCommand();
    command.CommandText = DueQuery;
    command.Parameters.AddWithValue("$now", WeatherRetryRows.Text(now));
    command.Parameters.AddWithValue("$limit", limit);
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  public void Dispose() => timer.Dispose();
}

/// <summary>
/// What the latest weather lookup that sent a request knew of the service, kept in the library so the retry rounds wait
/// while the service is not reached, also after a restart. A lookup that finds no service when the rounds are due
/// counts one more try in a row, and the rounds wait the next wait of the cell days' ladder
/// (<see cref="WeatherRetryRows.Waits"/>); one that finds no service inside that wait changes neither. A lookup the
/// service answered, whichever job sent it, ends the wait, and the cell days whose lookup found no service are due at
/// once. A lookup sent before the latest one known changes nothing, and a lookup not sent tells nothing.
/// </summary>
internal static class WeatherServiceReach
{
  /// <summary>
  /// The service answered a lookup at <paramref name="at"/>, inside the caller's transaction: the rounds no longer wait.
  /// When lookups had found no service, the cell days whose lookup found none before then count no try and are due at
  /// once (<see cref="WeatherRetryRows.Reached"/>).
  /// </summary>
  public static void Answered(SqliteCommand command, DateTimeOffset at)
  {
    ArgumentNullException.ThrowIfNull(command);
    var text = WeatherRetryRows.Text(at);
    var known = Read(command, at);
    if (known is { } later && string.CompareOrdinal(later.KnownAt, text) > 0)
    {
      return;
    }

    Write(command, 0, text, text);
    if (known is { Tries: > 0 })
    {
      WeatherRetryRows.Reached(command, at);
    }
  }

  /// <summary>
  /// A lookup at <paramref name="at"/> found no service, inside the caller's transaction: when the rounds were due they
  /// wait the next wait, and inside their wait it changes neither the tries nor the due time.
  /// </summary>
  public static void NotReached(SqliteCommand command, DateTimeOffset at)
  {
    ArgumentNullException.ThrowIfNull(command);
    var known = Read(command, at);
    var text = WeatherRetryRows.Text(at);
    if (known is { } later && string.CompareOrdinal(later.KnownAt, text) > 0)
    {
      return;
    }

    if (known is { } waiting && string.CompareOrdinal(waiting.Due, text) > 0)
    {
      Write(command, waiting.Tries, text, waiting.Due);
      return;
    }

    var tries = (known?.Tries ?? 0) + 1;
    Write(command, tries, text, WeatherRetryRows.Text(at + WeatherRetryRows.Waits[Math.Min(tries, WeatherRetryRows.Waits.Count) - 1]));
  }

  /// <summary>
  /// What the library knows of the service at <paramref name="at"/>; nothing when it was known more than the longest wait
  /// after <paramref name="at"/>, which only a clock that ran ahead writes, so such a state never outlasts the clock's fix.
  /// </summary>
  private static (int Tries, string KnownAt, string Due)? Read(SqliteCommand command, DateTimeOffset at)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT tries, known_at, due_at FROM weather_service_reach WHERE id = 1;";
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    var known = (reader.GetInt32(0), reader.GetString(1), reader.GetString(2));
    return string.CompareOrdinal(known.Item2, WeatherRetryRows.Text(at + WeatherRetryRows.Waits[^1])) > 0 ? null : known;
  }

  private static void Write(SqliteCommand command, int tries, string knownAt, string due)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO weather_service_reach (id, tries, known_at, due_at) VALUES (1, $tries, $known, $due)
        ON CONFLICT (id) DO UPDATE SET tries = excluded.tries, known_at = excluded.known_at, due_at = excluded.due_at;
        """;
    command.Parameters.AddWithValue("$tries", tries);
    command.Parameters.AddWithValue("$known", knownAt);
    command.Parameters.AddWithValue("$due", due);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }
}

/// <summary>When a cell day whose lookup brought no weather is due to be asked for again.</summary>
internal readonly record struct WeatherCellDayFailure(DateTimeOffset Due)
{
  /// <summary>Whether the cell day still waits at this moment: no lookup asks for it until it is due.</summary>
  public bool WaitsAt(DateTimeOffset now) => now < Due;
}

/// <summary>
/// The cell days whose lookup brought no weather, and the photos that wait for them. A failed try that came when its
/// cell day was due makes the cell day wait longer before a round asks for it again (<see cref="Waits"/>); no lookup
/// asks for a cell day before it is due, and a failure of a try sent before an earlier failure was known changes
/// neither its tries nor its due time. A failure that waiting does not change (the service refused the request, or
/// answered without weather) waits <see cref="AnsweredWait"/>. A lookup not sent is no try: while the client rested, or
/// after a lookup of its job found no service. A cell day the service answers leaves the retries, and the photos that
/// still wait for it are due at once, to take its weather from the cache. Once the service answers again after lookups
/// found no service, a cell day whose lookup found none counts no try and is due at once (<see cref="Reached"/>). A
/// photo waits only while it is in the library and its stored weather says the service was not reached.
/// </summary>
internal static class WeatherRetryRows
{
  /// <summary>The failure of a cell day whose lookup was not sent: the client rested.</summary>
  public const string NotSent = "not_sent";

  /// <summary>The condition under which the minnex item <paramref name="id"/> names waits: it is in the library and its weather says the service was not reached.</summary>
  private static string Waiting(string id) => $"""
      EXISTS (SELECT 1 FROM item_weather WHERE minnex_item_id = {id} AND state = 'unreachable')
      AND EXISTS (SELECT 1 FROM minnex_items WHERE id = {id} AND state = 'active')
      """;

  /// <summary>The wait after the first, second, third, fourth and every later failed try in a row.</summary>
  public static readonly IReadOnlyList<TimeSpan> Waits =
  [
    TimeSpan.FromMinutes(5),
    TimeSpan.FromMinutes(30),
    TimeSpan.FromHours(2),
    TimeSpan.FromHours(12),
    TimeSpan.FromDays(1),
  ];

  /// <summary>The wait after the service refused a request or answered without weather.</summary>
  public static readonly TimeSpan AnsweredWait = TimeSpan.FromDays(30);

  /// <summary>The wait after the given failure of the given failed try in a row (1 for the first).</summary>
  public static TimeSpan Wait(string failure, int tries) =>
      failure is "bad_request" or "no_data" ? AnsweredWait : Waits[Math.Clamp(tries, 1, Waits.Count) - 1];

  /// <summary>A UTC moment as the retry rows store it: the round-trip format, so text order is time order.</summary>
  public static string Text(DateTimeOffset moment) => moment.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

  /// <summary>A UTC moment the retry rows stored (<see cref="Text"/>).</summary>
  public static DateTimeOffset Moment(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

  /// <summary>When each of these cell days whose lookup brought no weather is due.</summary>
  public static Dictionary<(WeatherCell Cell, DateOnly Date), WeatherCellDayFailure> Failures(SqliteConnection connection, IReadOnlyCollection<(WeatherCell Cell, DateOnly Date)> keys)
  {
    var failures = new Dictionary<(WeatherCell, DateOnly), WeatherCellDayFailure>();
    if (keys.Count == 0)
    {
      return failures;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT r.latitude_steps, r.longitude_steps, r.date, r.due_at
        FROM json_each($keys) k
        JOIN weather_cell_day_retries r ON r.latitude_steps = json_extract(k.value, '$[0]') AND r.longitude_steps = json_extract(k.value, '$[1]') AND r.date = json_extract(k.value, '$[2]');
        """;
    command.Parameters.AddWithValue("$keys", WeatherCellDayStore.KeysJson(keys));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      failures[(new WeatherCell(reader.GetInt32(0), reader.GetInt32(1)), StoryTimes.ParseDay(reader.GetString(2)))] =
          new WeatherCellDayFailure(Moment(reader.GetString(3)));
    }

    return failures;
  }

  /// <summary>
  /// Records a sent lookup of a cell day that brought no weather inside the caller's transaction, and moves the photos
  /// that wait for it to its next due time. A cell day another lookup brought into the cache meanwhile
  /// (<paramref name="cached"/>) is left alone, and so is one that still waits after a failure another lookup recorded
  /// since this one was sent.
  /// </summary>
  public static void StoreMiss(SqliteCommand command, WeatherCell cell, DateOnly date, string failure, int? status, DateTimeOffset now, bool cached)
  {
    ArgumentNullException.ThrowIfNull(command);
    var (tried, due) = Recorded(command, cell, date);
    if (cached || (tried is not null && string.CompareOrdinal(due, Text(now)) > 0))
    {
      return;
    }

    var tries = (tried ?? 0) + 1;
    Write(command, cell, date, failure, status, tries, now, now + Wait(failure, tries));
  }

  /// <summary>
  /// Records a lookup of a cell day that was not sent inside the caller's transaction: no try. A cell day the cache has
  /// (<paramref name="cached"/>) or that has a failure recorded keeps its tries and due time; one without waits with no try until
  /// <paramref name="due"/>, and the photos that wait for it with it. The client rested (<see cref="NotSent"/>): due at
  /// once, which a round asks for once the client no longer rests. A lookup of the job found no service (unreachable):
  /// due when the lane sends again.
  /// </summary>
  public static void StoreNotSent(SqliteCommand command, WeatherCell cell, DateOnly date, string failure, DateTimeOffset due, DateTimeOffset now, bool cached)
  {
    ArgumentNullException.ThrowIfNull(command);
    var (tried, _) = Recorded(command, cell, date);
    if (cached || tried is not null)
    {
      return;
    }

    Write(command, cell, date, failure, null, 0, now, due);
  }

  /// <summary>The tries and due time of a cell day's failure when it has one.</summary>
  private static (int? Tries, string? Due) Recorded(SqliteCommand command, WeatherCell cell, DateOnly date)
  {
    command.Parameters.Clear();
    command.CommandText = """
        SELECT r.tries, r.due_at
        FROM (SELECT 1) LEFT JOIN weather_cell_day_retries AS r ON r.latitude_steps = $lat AND r.longitude_steps = $lon AND r.date = $date;
        """;
    AddKey(command, cell, date);
    (int?, string?) recorded;
    using (var reader = command.ExecuteReader())
    {
      reader.Read();
      recorded = (reader.IsDBNull(0) ? null : reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    command.Parameters.Clear();
    return recorded;
  }

  /// <summary>Writes the failure of a cell day, and moves the photos that wait for it to its due time.</summary>
  private static void Write(SqliteCommand command, WeatherCell cell, DateOnly date, string failure, int? status, int tries, DateTimeOffset now, DateTimeOffset due)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO weather_cell_day_retries (latitude_steps, longitude_steps, date, failure, status_code, tries, tried_at, due_at)
        VALUES ($lat, $lon, $date, $failure, $status, $tries, $now, $due)
        ON CONFLICT (latitude_steps, longitude_steps, date) DO UPDATE SET failure = excluded.failure, status_code = excluded.status_code,
            tries = excluded.tries, tried_at = excluded.tried_at, due_at = excluded.due_at;
        UPDATE item_weather_waits SET due_at = $due WHERE latitude_steps = $lat AND longitude_steps = $lon AND date = $date AND due_at <> $due;
        """;
    AddKey(command, cell, date);
    command.Parameters.AddWithValue("$failure", failure);
    command.Parameters.AddWithValue("$status", (object?)status ?? DBNull.Value);
    command.Parameters.AddWithValue("$tries", tries);
    command.Parameters.AddWithValue("$now", Text(now));
    command.Parameters.AddWithValue("$due", Text(due));
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>
  /// A cell day the service answered leaves the retries inside the caller's transaction; the photos that wait for it
  /// outside the pass that brought it are due at once.
  /// </summary>
  public static void Answered(SqliteCommand command, WeatherCell cell, DateOnly date, DateTimeOffset now)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = """
        DELETE FROM weather_cell_day_retries WHERE latitude_steps = $lat AND longitude_steps = $lon AND date = $date;
        UPDATE item_weather_waits SET due_at = $now WHERE latitude_steps = $lat AND longitude_steps = $lon AND date = $date AND due_at > $now;
        """;
    AddKey(command, cell, date);
    command.Parameters.AddWithValue("$now", Text(now));
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>
  /// The service answered at <paramref name="now"/> after lookups found no service, inside the caller's transaction: a
  /// cell day whose lookup found no service before then counts no try, and it and the photos that wait for it are due at
  /// once. It keeps its failure, so its photos say why they have no weather until a lookup asks for it.
  /// </summary>
  public static void Reached(SqliteCommand command, DateTimeOffset now)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE item_weather_waits SET due_at = $now
        WHERE due_at > $now AND EXISTS (
            SELECT 1 FROM weather_cell_day_retries AS r
            WHERE r.latitude_steps = item_weather_waits.latitude_steps AND r.longitude_steps = item_weather_waits.longitude_steps
              AND r.date = item_weather_waits.date AND r.failure = 'unreachable' AND r.tried_at < $now);
        UPDATE weather_cell_day_retries SET tries = 0, due_at = CASE WHEN due_at > $now THEN $now ELSE due_at END
        WHERE failure = 'unreachable' AND tried_at < $now AND (tries > 0 OR due_at > $now);
        """;
    command.Parameters.AddWithValue("$now", Text(now));
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  /// <summary>
  /// The waits of these minnex items follow their stored weather, inside the caller's transaction, whichever pass wrote
  /// it: an item that waits (see <see cref="Waiting"/>) waits for the cell day given for it, due when the cell day is or
  /// at once when the cell day has no failure left, or without one keeps the wait it has; any other item waits for
  /// nothing. One delete for all the items, and one insert for each given cell day.
  /// </summary>
  public static void UpdateWaits(SqliteCommand command, IReadOnlyCollection<string> minnexItemIds, IReadOnlyDictionary<string, (WeatherCell Cell, DateOnly Date)> cellDays, DateTimeOffset now)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    ArgumentNullException.ThrowIfNull(cellDays);
    command.Parameters.Clear();
    command.CommandText = $"""
        DELETE FROM item_weather_waits
        WHERE minnex_item_id IN (SELECT value FROM json_each($ids)) AND NOT ({Waiting("item_weather_waits.minnex_item_id")});
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    command.CommandText = $"""
        INSERT INTO item_weather_waits (minnex_item_id, latitude_steps, longitude_steps, date, due_at)
        SELECT $id, $lat, $lon, $date, COALESCE(
            (SELECT due_at FROM weather_cell_day_retries WHERE latitude_steps = $lat AND longitude_steps = $lon AND date = $date), $now)
        WHERE {Waiting("$id")}
        ON CONFLICT (minnex_item_id) DO UPDATE SET latitude_steps = excluded.latitude_steps, longitude_steps = excluded.longitude_steps,
            date = excluded.date, due_at = excluded.due_at;
        """;
    var id = command.Parameters.Add("$id", SqliteType.Text);
    var latitude = command.Parameters.Add("$lat", SqliteType.Integer);
    var longitude = command.Parameters.Add("$lon", SqliteType.Integer);
    var day = command.Parameters.Add("$date", SqliteType.Text);
    command.Parameters.AddWithValue("$now", Text(now));
    foreach (var (minnexItemId, (cell, date)) in cellDays)
    {
      id.Value = minnexItemId;
      latitude.Value = cell.LatitudeSteps;
      longitude.Value = cell.LongitudeSteps;
      day.Value = StoryTimes.Day(date);
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  /// <summary>
  /// The minnex items in the library whose stored weather says the service was not reached wait for its cell day, inside
  /// the caller's transaction: every such item, or only the given one. The cell day is read from the stored row.
  /// </summary>
  public static void WaitAsStored(SqliteCommand command, string? minnexItemId, DateTimeOffset now)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = $"""
        SELECT w.minnex_item_id, w.latitude, w.longitude, w.weather_key FROM item_weather AS w
        WHERE w.state = 'unreachable' AND w.latitude IS NOT NULL AND w.longitude IS NOT NULL AND w.weather_key IS NOT NULL
          {(minnexItemId is null ? string.Empty : "AND w.minnex_item_id = $id")}
          AND EXISTS (SELECT 1 FROM minnex_items AS m WHERE m.id = w.minnex_item_id AND m.state = 'active');
        """;
    if (minnexItemId is not null)
    {
      command.Parameters.AddWithValue("$id", minnexItemId);
    }

    var waiting = new Dictionary<string, (WeatherCell Cell, DateOnly Date)>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        // The key starts with the local date of the item's first cell day.
        waiting[reader.GetString(0)] = (WeatherCell.Of(new GeoPoint(reader.GetDouble(1), reader.GetDouble(2))), StoryTimes.ParseDay(reader.GetString(3)[..10]));
      }
    }

    UpdateWaits(command, waiting.Keys, waiting, now);
  }

  /// <summary>A minnex item whose weather no longer waits, inside the caller's transaction.</summary>
  public static void ForgetWait(SqliteCommand command, string minnexItemId)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM item_weather_waits WHERE minnex_item_id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  private static void AddKey(SqliteCommand command, WeatherCell cell, DateOnly date)
  {
    command.Parameters.AddWithValue("$lat", cell.LatitudeSteps);
    command.Parameters.AddWithValue("$lon", cell.LongitudeSteps);
    command.Parameters.AddWithValue("$date", StoryTimes.Day(date));
  }
}
