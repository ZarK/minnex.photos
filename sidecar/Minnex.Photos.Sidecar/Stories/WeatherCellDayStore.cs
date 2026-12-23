using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The weather the service gave, by 0.05° cell and local date, in its own file in the app's state folder of this
/// computer (<see cref="FileName"/>), apart from every library: a library made again, or another library, reads the
/// cell days already looked up and sends nothing for them. It holds only cell centres, dates and the service's values.
/// Deleting the file costs only new lookups.
/// </summary>
internal sealed class WeatherCellDayStore
{
  /// <summary>The file of the store in the state folder.</summary>
  public const string FileName = "weather.sqlite";

  /// <summary>
  /// The days after a day's date within which the weather service may still revise it: what was read before then
  /// came from recent observations and forecasts, not the settled record.
  /// </summary>
  public const int RevisionDays = 5;

  private const string Schema = """
      -- The weather service's raw values of one 0.05° cell and local date, in the compact binary form.
      CREATE TABLE IF NOT EXISTS weather_cell_days (
          latitude_steps INTEGER NOT NULL,
          longitude_steps INTEGER NOT NULL,
          date TEXT NOT NULL,
          api TEXT NOT NULL,
          model TEXT NOT NULL,
          data BLOB NOT NULL,
          fetched_at TEXT NOT NULL,
          PRIMARY KEY (latitude_steps, longitude_steps, date)
      ) WITHOUT ROWID;
      """;

  private readonly object ready = new();
  private bool created;

  /// <param name="folder">The folder of the file: the app's state folder.</param>
  public WeatherCellDayStore(string folder)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(folder);
    Path = System.IO.Path.Combine(folder, FileName);
  }

  /// <summary>The store's file.</summary>
  public string Path { get; }

  /// <summary>The cached cell days among these keys, decoded.</summary>
  public Dictionary<(WeatherCell Cell, DateOnly Date), WeatherCellDay> Load(IReadOnlyCollection<(WeatherCell Cell, DateOnly Date)> keys)
  {
    var cache = new Dictionary<(WeatherCell, DateOnly), WeatherCellDay>();
    if (keys.Count == 0)
    {
      return cache;
    }

    using var connection = Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.latitude_steps, c.longitude_steps, c.date, c.data
        FROM json_each($keys) k
        JOIN weather_cell_days c ON c.latitude_steps = json_extract(k.value, '$[0]') AND c.longitude_steps = json_extract(k.value, '$[1]') AND c.date = json_extract(k.value, '$[2]');
        """;
    command.Parameters.AddWithValue("$keys", KeysJson(keys));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var cell = new WeatherCell(reader.GetInt32(0), reader.GetInt32(1));
      cache[(cell, StoryTimes.ParseDay(reader.GetString(2)))] = WeatherCellDayCodec.Decode((byte[])reader[3]);
    }

    return cache;
  }

  /// <summary>
  /// The cached cell days among these keys that were read before they were <see cref="RevisionDays"/> days old and
  /// over a day ago, so the settled record may differ: few, since only recent days are ever read that early.
  /// </summary>
  public HashSet<(WeatherCell Cell, DateOnly Date)> Provisional(IReadOnlyCollection<(WeatherCell Cell, DateOnly Date)> keys, DateTimeOffset now)
  {
    var provisional = new HashSet<(WeatherCell, DateOnly)>();
    if (keys.Count == 0)
    {
      return provisional;
    }

    using var connection = Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT c.latitude_steps, c.longitude_steps, c.date, c.fetched_at
        FROM json_each($keys) k
        JOIN weather_cell_days c ON c.latitude_steps = json_extract(k.value, '$[0]') AND c.longitude_steps = json_extract(k.value, '$[1]') AND c.date = json_extract(k.value, '$[2]');
        """;
    command.Parameters.AddWithValue("$keys", KeysJson(keys));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var date = StoryTimes.ParseDay(reader.GetString(2));
      if (!DateTimeOffset.TryParse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var fetchedAt))
      {
        continue;
      }

      var settledFrom = new DateTimeOffset(date.AddDays(RevisionDays).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
      if (fetchedAt < settledFrom && now - fetchedAt > TimeSpan.FromDays(1))
      {
        provisional.Add((new WeatherCell(reader.GetInt32(0), reader.GetInt32(1)), date));
      }
    }

    return provisional;
  }

  /// <summary>The keys among these that the store has.</summary>
  public HashSet<(WeatherCell Cell, DateOnly Date)> Has(IReadOnlyCollection<(WeatherCell Cell, DateOnly Date)> keys) => Load(keys).Keys.ToHashSet();

  /// <summary>Keeps the cell days the service answered, in one short write of the store's own.</summary>
  public void Store(IReadOnlyCollection<(WeatherCell Cell, DateOnly Date, WeatherCellDay Day)> days, DateTimeOffset now)
  {
    if (days.Count == 0)
    {
      return;
    }

    using var connection = Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        INSERT INTO weather_cell_days (latitude_steps, longitude_steps, date, api, model, data, fetched_at) VALUES ($lat, $lon, $date, $api, $model, $data, $now)
        ON CONFLICT (latitude_steps, longitude_steps, date) DO UPDATE SET api = excluded.api, model = excluded.model, data = excluded.data, fetched_at = excluded.fetched_at;
        """;
    var lat = command.Parameters.Add("$lat", SqliteType.Integer);
    var lon = command.Parameters.Add("$lon", SqliteType.Integer);
    var date = command.Parameters.Add("$date", SqliteType.Text);
    var api = command.Parameters.Add("$api", SqliteType.Text);
    var model = command.Parameters.Add("$model", SqliteType.Text);
    var data = command.Parameters.Add("$data", SqliteType.Blob);
    command.Parameters.AddWithValue("$now", WeatherRetryRows.Text(now));
    foreach (var (cell, day, values) in days)
    {
      lat.Value = cell.LatitudeSteps;
      lon.Value = cell.LongitudeSteps;
      date.Value = StoryTimes.Day(day);
      api.Value = values.Api.ToString();
      model.Value = values.Model;
      data.Value = WeatherCellDayCodec.Encode(values);
      command.ExecuteNonQuery();
    }

    transaction.Commit();
  }

  internal static string KeysJson(IEnumerable<(WeatherCell Cell, DateOnly Date)> keys) =>
      new JsonArray(keys.Select(key => (JsonNode)new JsonArray(key.Cell.LatitudeSteps, key.Cell.LongitudeSteps, StoryTimes.Day(key.Date))).ToArray()).ToJsonString();

  /// <summary>
  /// A connection of its own to the file, made with its table when it is not there. Another engine on this computer
  /// may write the file at the same time, so a write waits for it.
  /// </summary>
  private SqliteConnection Open()
  {
    var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 30 }.ToString());
    lock (ready)
    {
      if (!created || !File.Exists(Path))
      {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        connection.Open();
        using var setup = connection.CreateCommand();
        setup.CommandText = "PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 5000;" + Schema;
        setup.ExecuteNonQuery();
        created = true;
        return connection;
      }
    }

    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL;";
    command.ExecuteNonQuery();
    return connection;
  }
}
