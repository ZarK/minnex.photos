using System.Globalization;
using System.IO.Compression;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// A backup of the Rond (Life Easy) app: a zip of its Core Data store, <c>LifeEasy.sqlite</c> with its
/// <c>-wal</c> and <c>-shm</c> files. The store is written to a private temporary folder and opened with SQLite,
/// so the rows that exist only in the write-ahead log are read too, and the folder is deleted afterwards.
/// Visits are the app's visible visits (not merged away into another), at their place's position, with the raw
/// visit's accuracy and the place's radius; moves are its movements between visits. Times are seconds since
/// 2001-01-01 UTC. The device of the source is the store's own id, so a newer backup of the same store
/// replaces an older one. A backup holds everything the app's visit CSV holds, and more.
/// </summary>
internal sealed class RondBackupReader : ILocationSourceReader
{
  public const string Extension = ".rondbackup";
  public const string StoreName = "LifeEasy.sqlite";

  /// <summary>Core Data's "distant future", written for a departure that has not happened: any time after year 3000.</summary>
  private const double DistantFuture = 32_503_680_000 - ArcValues.AppleEpoch;

  public LocationFormat Format => LocationFormat.RondBackup;

  public string App => "Rond";

  public string? ItemOf(LocationFileCandidate file) => file.Extension == Extension ? file.Path : null;

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    var folder = Directory.CreateTempSubdirectory("minnex-rond-");
    try
    {
      string? store = null;
      using (var stream = context.OpenFile())
      using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
      {
        foreach (var entry in archive.Entries)
        {
          var name = Path.GetFileName(entry.FullName);
          if (!name.StartsWith(StoreName, StringComparison.Ordinal) || name.Length > StoreName.Length + 4)
          {
            continue;
          }

          var target = Path.Combine(folder.FullName, name);
          entry.ExtractToFile(target, overwrite: true);
          if (name == StoreName)
          {
            store = target;
          }
        }
      }

      if (store is null)
      {
        throw new InvalidDataException("The backup holds no Rond store.");
      }

      ReadStore(store, records, context.Cancellation);
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      try
      {
        folder.Delete(recursive: true);
      }
      catch (IOException)
      {
      }
      catch (UnauthorizedAccessException)
      {
      }
    }
  }

  private static void ReadStore(string store, ILocationRecords records, CancellationToken cancellation)
  {
    // Read-write on the private copy: SQLite applies the write-ahead log for every read.
    using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
    connection.Open();
    var device = Scalar(connection, "SELECT Z_UUID FROM Z_METADATA LIMIT 1;") ?? string.Empty;
    var places = Places(connection);
    var activities = Activities(connection);
    var raws = RawVisits(connection);
    var mergedTo = new Dictionary<long, long>();
    ForEach(connection, "SELECT Z_PK, ZMERGEDTO FROM ZVISIT WHERE ZMERGEDTO IS NOT NULL;", reader => mergedTo[reader.GetInt64(0)] = reader.GetInt64(1));

    var visits = 0;
    ForEach(connection, """
        SELECT Z_PK, ZARRIVALDATE_, ZDEPARTUREDATE_, ZLOCATION, ZRAW, ZACTIVITY_, ZTIMEZONEIDENTIFIER
        FROM ZVISIT
        WHERE ZMERGEDTO IS NULL AND COALESCE(ZUSERIGNORED, 0) = 0 AND ZARRIVALDATE_ IS NOT NULL AND ZDEPARTUREDATE_ IS NOT NULL
        ORDER BY ZARRIVALDATE_, Z_PK;
        """, reader =>
    {
      if ((++visits & 0x3FF) == 0)
      {
        cancellation.ThrowIfCancellationRequested();
      }

      var arrival = reader.GetDouble(1);
      var departure = reader.GetDouble(2);
      if (departure >= DistantFuture || departure < arrival)
      {
        return;
      }

      Place? place = !reader.IsDBNull(3) && places.TryGetValue(reader.GetInt64(3), out var known) ? known : null;
      RawVisit? raw = !reader.IsDBNull(4) && raws.TryGetValue(reader.GetInt64(4), out var sensed) ? sensed : null;
      var position = place?.Position ?? raw?.Position;
      if (position is not { } at)
      {
        return;
      }

      var activity = !reader.IsDBNull(5) && activities.TryGetValue(reader.GetInt64(5), out var category) ? category : null;
      var zone = (reader.IsDBNull(6) ? null : reader.GetString(6)) ?? raw?.Zone ?? place?.Zone;
      var arrivalUtc = Utc(arrival);
      var offset = StoryTimeZones.OffsetMinutes(zone, arrivalUtc);
      if (offset is { } minutes)
      {
        records.Offset(device, LocationFiles.UnixSeconds(arrivalUtc), minutes);
      }

      records.Visit(new LocationVisit(
          device,
          "visit:" + reader.GetInt64(0).ToString(CultureInfo.InvariantCulture),
          arrivalUtc,
          Utc(departure),
          new GeoPoint(Math.Round(at.Latitude, 7), Math.Round(at.Longitude, 7)),
          TrackCsvReaders.AccuracyFromDecimals(Text(at.Latitude), Text(at.Longitude), at.Latitude),
          Name: place?.Name,
          Kind: activity?.Name,
          OffsetMinutes: offset,
          ZoneName: StoryTimeZones.Find(zone) is null ? null : zone,
          SourceAccuracyMetres: raw?.Accuracy,
          RadiusMetres: place?.Radius,
          PlaceKey: place is null ? null : "rond:" + place.Key.ToString(CultureInfo.InvariantCulture),
          SemanticType: activity?.SemanticType,
          UserConfirmed: place?.Name is not null));
    });

    var transports = new Dictionary<long, string?>();
    ForEach(connection, "SELECT Z_PK, ZICON_, ZNAME_ FROM ZTRANSPORT;", reader =>
        transports[reader.GetInt64(0)] = LocationFiles.ModeOf(Icon(reader.IsDBNull(1) ? null : reader.GetString(1))) ?? LocationFiles.ModeOf(reader.IsDBNull(2) ? null : reader.GetString(2)));
    ForEach(connection, """
        SELECT Z_PK, ZSTART_, ZEND_, ZTYPE_, ZTRANSPORT_, ZVISITFROM_, ZVISITTO_
        FROM ZMOVEMENT
        WHERE ZSTART_ IS NOT NULL AND ZEND_ IS NOT NULL
        ORDER BY ZSTART_, Z_PK;
        """, reader =>
    {
      var start = reader.GetDouble(1);
      var end = reader.GetDouble(2);
      if (end < start || end >= DistantFuture)
      {
        return;
      }

      var type = reader.IsDBNull(3) ? (long?)null : reader.GetInt64(3);
      var transport = reader.IsDBNull(4) ? (long?)null : reader.GetInt64(4);
      var mode = transport is { } chosen && transports.TryGetValue(chosen, out var transportMode) && transportMode is not null ? transportMode : MovementMode(type);
      records.Move(new LocationMove(
          device,
          "move:" + reader.GetInt64(0).ToString(CultureInfo.InvariantCulture),
          Utc(start),
          Utc(end),
          mode,
          type is { } code ? "type " + code.ToString(CultureInfo.InvariantCulture) : null,
          null,
          FromVisitKey: VisitKey(reader, 5, mergedTo),
          ToVisitKey: VisitKey(reader, 6, mergedTo)));
    });
  }

  /// <summary>
  /// The mode of a Rond movement type. Measured on straight-line speeds between the places a type joins: 3 is
  /// walking pace, 4 cycling, 5 town driving, 6 airliner speed; 2 mixes all speeds and is left unknown.
  /// </summary>
  public static string? MovementMode(long? type) => type switch
  {
    3 => "walking",
    4 => "cycling",
    5 => "driving",
    6 => "flying",
    _ => null,
  };

  /// <summary>The mode word of an SF Symbols icon name a transport uses (<c>tram.fill</c>, <c>sailboat.fill</c>).</summary>
  private static string? Icon(string? icon) => icon?.Split('.')[0] switch
  {
    "figure" => "walking",
    "car" => "car",
    "bus" => "bus",
    "tram" => "tram",
    "lightrail" => "train",
    "train" => "train",
    "sailboat" or "ferry" => "boat",
    "airplane" => "airplane",
    "bicycle" => "bicycle",
    "scooter" => "scooter",
    "cablecar" => "cable_car",
    _ => null,
  };

  private static string? VisitKey(SqliteDataReader reader, int ordinal, Dictionary<long, long> mergedTo)
  {
    if (reader.IsDBNull(ordinal))
    {
      return null;
    }

    // A movement may name a visit that was merged into another since: it joins the visit that kept it.
    var key = reader.GetInt64(ordinal);
    for (var hop = 0; hop < 16 && mergedTo.TryGetValue(key, out var into); hop++)
    {
      key = into;
    }

    return "visit:" + key.ToString(CultureInfo.InvariantCulture);
  }

  private sealed record Place(long Key, GeoPoint? Position, int? Radius, string? Name, string? Zone);

  private sealed record RawVisit(GeoPoint? Position, int? Accuracy, string? Zone);

  private sealed record Activity(string? Name, string? SemanticType);

  private static Dictionary<long, Place> Places(SqliteConnection connection)
  {
    var places = new Dictionary<long, Place>();
    ForEach(connection, "SELECT Z_PK, ZLATITUDE, ZLONGITUDE, ZRADIUS, ZNAME_, ZTIMEZONE FROM ZLOCATION;", reader =>
    {
      var key = reader.GetInt64(0);
      places[key] = new Place(
          key,
          Position(reader, 1, 2),
          reader.IsDBNull(3) ? null : (int)Math.Round(reader.GetDouble(3)),
          reader.IsDBNull(4) ? null : NonEmpty(reader.GetString(4)),
          reader.IsDBNull(5) ? null : reader.GetString(5));
    });
    return places;
  }

  private static Dictionary<long, RawVisit> RawVisits(SqliteConnection connection)
  {
    var raws = new Dictionary<long, RawVisit>();
    ForEach(connection, "SELECT Z_PK, ZLATITUDE, ZLONGITUDE, ZACCURACY, ZTIMEZONE FROM ZRAWVISIT;", reader =>
        raws[reader.GetInt64(0)] = new RawVisit(
            Position(reader, 1, 2),
            reader.IsDBNull(3) || reader.GetDouble(3) < 0 ? null : (int)Math.Round(reader.GetDouble(3)),
            reader.IsDBNull(4) ? null : reader.GetString(4)));
    return raws;
  }

  private static Dictionary<long, Activity> Activities(SqliteConnection connection)
  {
    var activities = new Dictionary<long, Activity>();
    ForEach(connection, "SELECT Z_PK, ZNAME_, ZISHOME, ZISWORK FROM ZACTIVITY;", reader =>
        activities[reader.GetInt64(0)] = new Activity(
            reader.IsDBNull(1) ? null : NonEmpty(reader.GetString(1)),
            !reader.IsDBNull(2) && reader.GetInt64(2) == 1 ? "home" : !reader.IsDBNull(3) && reader.GetInt64(3) == 1 ? "work" : null));
    return activities;
  }

  private static GeoPoint? Position(SqliteDataReader reader, int latitude, int longitude)
  {
    if (reader.IsDBNull(latitude) || reader.IsDBNull(longitude))
    {
      return null;
    }

    var lat = reader.GetDouble(latitude);
    var lon = reader.GetDouble(longitude);
    return double.IsFinite(lat) && double.IsFinite(lon) && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180 && !(lat == 0 && lon == 0) ? new GeoPoint(lat, lon) : null;
  }

  private static DateTime Utc(double appleSeconds) => DateTime.UnixEpoch.AddSeconds(Math.Floor(appleSeconds + ArcValues.AppleEpoch));

  private static string Text(double value) => value.ToString("R", CultureInfo.InvariantCulture);

  private static string? NonEmpty(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

  private static string? Scalar(SqliteConnection connection, string sql)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return command.ExecuteScalar() is string text ? text : null;
  }

  private static void ForEach(SqliteConnection connection, string sql, Action<SqliteDataReader> row)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      row(reader);
    }
  }
}
