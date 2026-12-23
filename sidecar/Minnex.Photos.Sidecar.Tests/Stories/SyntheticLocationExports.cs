using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;

/// <summary>A made-up position for a location export: UTC time, position, accuracy and height.</summary>
internal readonly record struct Fix(DateTime Utc, double Latitude, double Longitude, int Accuracy = 10, double? Altitude = null);

/// <summary>
/// Location histories for tests and measurements, written in each exporter's own shape (from the published field
/// lists of each format) with made-up places and times.
/// </summary>
internal static class SyntheticLocationExports
{
  public static string Iso(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

  public static string Iso(DateTime utc, int offsetMinutes) =>
      new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified).AddMinutes(offsetMinutes), TimeSpan.FromMinutes(offsetMinutes))
          .ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

  public static long Unix(DateTime utc) => (long)(DateTime.SpecifyKind(utc, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalSeconds;

  /// <summary>A track of fixes going north from a start, one every <paramref name="step"/> seconds, <paramref name="metresPerStep"/> apart.</summary>
  public static IEnumerable<Fix> Track(DateTime startUtc, double latitude, double longitude, int count, int step, double metresPerStep, int accuracy = 10)
  {
    for (var index = 0; index < count; index++)
    {
      yield return new Fix(startUtc.AddSeconds(index * step), latitude + (index * metresPerStep / StoryTestSupport.MetresPerDegree), longitude, accuracy, 50 + (index % 10));
    }
  }

  /// <summary>Takeout's raw records, written as a stream (a large file never has to fit in memory).</summary>
  public static void Records(Stream stream, IEnumerable<Fix> fixes, int? deviceTag = 1234, string source = "GPS")
  {
    using var writer = new StreamWriter(stream, new UTF8Encoding(false), 1 << 16, leaveOpen: true);
    writer.Write("{\n  \"locations\": [");
    var first = true;
    foreach (var fix in fixes)
    {
      writer.Write(first ? "{\n" : ", {\n");
      first = false;
      writer.Write(string.Create(CultureInfo.InvariantCulture, $"    \"latitudeE7\": {(long)Math.Round(fix.Latitude * 1e7)},\n    \"longitudeE7\": {(long)Math.Round(fix.Longitude * 1e7)},\n    \"accuracy\": {fix.Accuracy},\n"));
      if (fix.Altitude is { } altitude)
      {
        writer.Write(string.Create(CultureInfo.InvariantCulture, $"    \"altitude\": {(int)Math.Round(altitude)},\n"));
      }

      writer.Write(string.Create(CultureInfo.InvariantCulture, $"    \"source\": \"{source}\",\n"));
      if (deviceTag is { } tag)
      {
        writer.Write(string.Create(CultureInfo.InvariantCulture, $"    \"deviceTag\": {tag},\n"));
      }

      writer.Write(string.Create(CultureInfo.InvariantCulture, $"    \"timestamp\": \"{fix.Utc:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}\"\n  }}"));
    }

    writer.Write("]\n}\n");
  }

  public static string Records(IEnumerable<Fix> fixes, int? deviceTag = 1234, string source = "GPS")
  {
    using var stream = new MemoryStream();
    Records(stream, fixes, deviceTag, source);
    return Encoding.UTF8.GetString(stream.ToArray());
  }

  /// <summary>A Semantic Location History month with place visits (name, place id, accuracy) in UTC.</summary>
  public static string SemanticVisits(IEnumerable<(string Name, DateTime ArrivalUtc, DateTime DepartureUtc, double Latitude, double Longitude, int Accuracy)> visits)
  {
    var text = new StringBuilder("{\n  \"timelineObjects\": [");
    var first = true;
    foreach (var (name, arrival, departure, latitude, longitude, accuracy) in visits)
    {
      text.Append(first ? "\n" : ",\n");
      first = false;
      text.Append(CultureInfo.InvariantCulture, $"    {{\"placeVisit\": {{\"location\": {{\"latitudeE7\": {(long)Math.Round(latitude * 1e7)}, \"longitudeE7\": {(long)Math.Round(longitude * 1e7)}, \"placeId\": \"ChIJ{PlaceId(name)}\", \"name\": \"{name}\", \"accuracyMetres\": {accuracy}}}, ");
      text.Append(CultureInfo.InvariantCulture, $"\"duration\": {{\"startTimestamp\": \"{arrival:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}\", \"endTimestamp\": \"{departure:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}\"}}, \"placeConfidence\": \"HIGH_CONFIDENCE\", \"visitConfidence\": 90}}}}");
    }

    return text.Append("\n  ]\n}\n").ToString();
  }

  /// <summary>A made-up place id that stays the same for a name from run to run.</summary>
  private static string PlaceId(string name) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..12];

  /// <summary>An OwnTracks Recorder month file: an ISO time, a tab, the topic padded to 18 characters, a tab, the payload.</summary>
  public static string OwnTracksRec(IEnumerable<Fix> fixes)
  {
    var text = new StringBuilder();
    foreach (var fix in fixes)
    {
      text.Append(CultureInfo.InvariantCulture, $"{fix.Utc:yyyy-MM-dd'T'HH:mm:ss'Z'}\t{"*",-18}\t{{\"_type\":\"location\",\"tid\":\"ph\",\"tst\":{Unix(fix.Utc)},\"lat\":{fix.Latitude:0.000000},\"lon\":{fix.Longitude:0.000000},\"acc\":{fix.Accuracy},\"alt\":{fix.Altitude ?? 0:0},\"vel\":4,\"batt\":80,\"conn\":\"w\",\"t\":\"u\"}}\n");
    }

    text.Append(CultureInfo.InvariantCulture, $"{fixes.Last().Utc:yyyy-MM-dd'T'HH:mm:ss'Z'}\t{"lwt",-18}\t{{\"_type\":\"lwt\",\"tst\":{Unix(fixes.Last().Utc)}}}\n");
    return text.ToString();
  }

  /// <summary>The Recorder's JSON export: a count and the location payloads.</summary>
  public static string OwnTracksJson(IEnumerable<Fix> fixes)
  {
    var list = fixes.ToArray();
    var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"{{\"count\": {list.Length}, \"locations\": ["));
    for (var index = 0; index < list.Length; index++)
    {
      var fix = list[index];
      text.Append(index == 0 ? string.Empty : ", ");
      text.Append(CultureInfo.InvariantCulture, $"{{\"_type\": \"location\", \"tst\": {Unix(fix.Utc)}, \"lat\": {fix.Latitude:0.000000}, \"lon\": {fix.Longitude:0.000000}, \"acc\": {fix.Accuracy}, \"alt\": {fix.Altitude ?? 0:0}, \"tid\": \"ph\", \"isotst\": \"{fix.Utc:yyyy-MM-dd'T'HH:mm:ss'Z'}\"}}");
    }

    return text.Append("]}").ToString();
  }

  /// <summary>GPSLogger's CSV with its full header, in the delimiter given; with a semicolon the decimals are written with commas.</summary>
  public static string GpsLoggerCsv(IEnumerable<Fix> fixes, char delimiter = ',', int offsetMinutes = 60)
  {
    var decimals = delimiter == ';' ? "," : ".";
    string Number(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture).Replace(".", decimals, StringComparison.Ordinal);
    var columns = new[] { "time", "lat", "lon", "elevation", "accuracy", "bearing", "speed", "satellites", "provider", "hdop", "vdop", "pdop", "geoidheight", "ageofdgpsdata", "dgpsid", "activity", "battery", "annotation", "timestamp_ms", "time_offset", "distance", "starttimestamp_ms", "profile_name", "battery_charging" };
    var text = new StringBuilder(string.Join(delimiter, columns)).Append('\n');
    foreach (var fix in fixes)
    {
      string[] values =
      [
          fix.Utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
          Number(fix.Latitude, "0.0000000"),
          Number(fix.Longitude, "0.0000000"),
          Number(fix.Altitude ?? 0, "0.0"),
          Number(fix.Accuracy, "0.0"),
          string.Empty,
          "0",
          "9",
          fix.Accuracy > 100 ? "network" : "gps",
          string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty,
          "81",
          "\"a note\"",
          Unix(fix.Utc).ToString(CultureInfo.InvariantCulture) + "000",
          Iso(fix.Utc, offsetMinutes),
          "0",
          "0",
          "Default Profile",
          "false",
      ];
      text.Append(string.Join(delimiter, values)).Append('\n');
    }

    return text.ToString();
  }

  /// <summary>GPSLogger's GeoJSON: a FeatureCollection of points with a time, provider and accuracy.</summary>
  public static string GeoJson(IEnumerable<Fix> fixes)
  {
    var text = new StringBuilder("{\"type\": \"FeatureCollection\", \"features\": [");
    var first = true;
    foreach (var fix in fixes)
    {
      text.Append(first ? string.Empty : ",");
      first = false;
      text.Append(CultureInfo.InvariantCulture, $"{{\"type\": \"Feature\", \"properties\": {{\"time\": \"{fix.Utc:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}\", \"provider\": \"gps\", \"accuracy\": {fix.Accuracy}, \"altitude\": {fix.Altitude ?? 0:0.0}}}, \"geometry\": {{\"type\": \"Point\", \"coordinates\": [{fix.Longitude:0.0000000}, {fix.Latitude:0.0000000}]}}}}");
    }

    return text.Append("]}").ToString();
  }

  /// <summary>An Overland batch: location features with motion and accuracy, and a visit feature.</summary>
  public static string Overland(IEnumerable<Fix> fixes, (DateTime Arrival, DateTime Departure, double Latitude, double Longitude)? visit = null)
  {
    var text = new StringBuilder("{\"locations\": [");
    var first = true;
    foreach (var fix in fixes)
    {
      text.Append(first ? string.Empty : ",");
      first = false;
      text.Append(CultureInfo.InvariantCulture, $"{{\"type\": \"Feature\", \"geometry\": {{\"type\": \"Point\", \"coordinates\": [{fix.Longitude:0.0000000}, {fix.Latitude:0.0000000}]}}, \"properties\": {{\"timestamp\": \"{fix.Utc:yyyy-MM-dd'T'HH:mm:ss'Z'}\", \"altitude\": {fix.Altitude ?? 0:0}, \"speed\": 1, \"horizontal_accuracy\": {fix.Accuracy}, \"vertical_accuracy\": 5, \"motion\": [\"walking\"], \"battery_state\": \"unplugged\", \"battery_level\": 0.8, \"device_id\": \"\", \"wifi\": \"\"}}}}");
    }

    if (visit is { } stay)
    {
      text.Append(CultureInfo.InvariantCulture, $",{{\"type\": \"Feature\", \"geometry\": {{\"type\": \"Point\", \"coordinates\": [{stay.Longitude:0.0000000}, {stay.Latitude:0.0000000}]}}, \"properties\": {{\"timestamp\": \"{stay.Departure:yyyy-MM-dd'T'HH:mm:ss'Z'}\", \"action\": \"visit\", \"arrival_date\": \"{stay.Arrival:yyyy-MM-dd'T'HH:mm:ss'Z'}\", \"departure_date\": \"{stay.Departure:yyyy-MM-dd'T'HH:mm:ss'Z'}\", \"horizontal_accuracy\": 20}}}}");
    }

    return text.Append("], \"current\": null}").ToString();
  }

  /// <summary>Google's location history KML: a gx:Track of when and gx:coord pairs, and day-timeline placemarks of a visit and a move.</summary>
  public static string Kml(IEnumerable<Fix> fixes, (string Name, DateTime Begin, DateTime End, double Latitude, double Longitude)? visit = null)
  {
    var text = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<kml xmlns=\"http://www.opengis.net/kml/2.2\" xmlns:gx=\"http://www.google.com/kml/ext/2.2\">\n<Document>\n<Placemark>\n<name>Location history</name>\n<gx:Track>\n<altitudeMode>clampToGround</altitudeMode>\n");
    var list = fixes.ToArray();
    foreach (var fix in list)
    {
      text.Append(CultureInfo.InvariantCulture, $"<when>{fix.Utc:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}</when>\n");
    }

    foreach (var fix in list)
    {
      text.Append(CultureInfo.InvariantCulture, $"<gx:coord>{fix.Longitude:0.0000000} {fix.Latitude:0.0000000} {fix.Altitude ?? 0:0}</gx:coord>\n");
    }

    text.Append("</gx:Track>\n</Placemark>\n");
    if (visit is { } stay)
    {
      text.Append(CultureInfo.InvariantCulture, $"<Placemark><name>{stay.Name}</name><address>Somewhere 1</address><TimeSpan><begin>{stay.Begin:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}</begin><end>{stay.End:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}</end></TimeSpan><Point><coordinates>{stay.Longitude:0.0000000},{stay.Latitude:0.0000000},0</coordinates></Point></Placemark>\n");
      text.Append(CultureInfo.InvariantCulture, $"<Placemark><name>Walking</name><TimeSpan><begin>{stay.End:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}</begin><end>{stay.End.AddMinutes(20):yyyy-MM-dd'T'HH:mm:ss.fff'Z'}</end></TimeSpan><LineString><coordinates>{stay.Longitude:0.0000000},{stay.Latitude:0.0000000},0 {stay.Longitude + 0.01:0.0000000},{stay.Latitude:0.0000000},0</coordinates></LineString></Placemark>\n");
    }

    return text.Append("</Document>\n</kml>\n").ToString();
  }

  /// <summary>
  /// An Arc Editor (LocoKit 2) export folder: metadata, one place bucket, one month of items (a visit and a trip) and
  /// one week of samples, the items and samples gzip-compressed. Returns the metadata file's path.
  /// </summary>
  public static string ArcExport(string folder, IReadOnlyList<Fix> samples, DateTime visitStart, DateTime visitEnd, double latitude, double longitude, int secondsFromGmt)
  {
    var root = Path.Combine(folder, "export-2024-05-02-120000");
    Directory.CreateDirectory(Path.Combine(root, "places"));
    Directory.CreateDirectory(Path.Combine(root, "items"));
    Directory.CreateDirectory(Path.Combine(root, "samples"));
    var metadata = Path.Combine(root, "metadata.json");
    File.WriteAllText(metadata, """
        {"exportId": "A1B2C3D4-0000-4000-8000-000000000001", "schemaVersion": "2.4.0", "exportMode": "bucketed", "exportType": "full",
         "sessionStartDate": "2024-05-02T12:00:00Z", "sessionFinishDate": "2024-05-02T12:05:00Z", "stats": {"placeCount": 1, "itemCount": 2, "sampleCount": 3}}
        """);
    File.WriteAllText(Path.Combine(root, "places", "B.json"), string.Create(CultureInfo.InvariantCulture,
        $"[{{\"id\": \"B0000000-0000-4000-8000-000000000001\", \"name\": \"Café Test\", \"latitude\": {latitude:0.000000}, \"longitude\": {longitude:0.000000}, \"secondsFromGMT\": {secondsFromGmt}, \"radiusMean\": 30, \"radiusSD\": 10, \"visitCount\": 1, \"visitDays\": 1}}]"));
    var items = string.Create(CultureInfo.InvariantCulture, $$$"""
        [{"base": {"id": "C0000000-0000-4000-8000-000000000001", "isVisit": true, "startDate": "{{{Iso(visitStart)}}}", "endDate": "{{{Iso(visitEnd)}}}", "disabled": false, "deleted": false, "source": "LocoKit2"},
          "visit": {"itemId": "C0000000-0000-4000-8000-000000000001", "latitude": {{{latitude:0.000000}}}, "longitude": {{{longitude:0.000000}}}, "radiusMean": 25, "radiusSD": 8, "placeId": "B0000000-0000-4000-8000-000000000001", "confirmedPlace": true}},
         {"base": {"id": "C0000000-0000-4000-8000-000000000002", "isVisit": false, "startDate": "{{{Iso(visitEnd)}}}", "endDate": "{{{Iso(visitEnd.AddMinutes(30))}}}", "disabled": false, "deleted": false},
          "trip": {"itemId": "C0000000-0000-4000-8000-000000000002", "distance": 4200.6, "speed": 2.3, "classifiedActivityType": 4, "confirmedActivityType": null}},
         {"base": {"id": "C0000000-0000-4000-8000-000000000003", "isVisit": true, "startDate": "{{{Iso(visitEnd.AddHours(3))}}}", "endDate": "{{{Iso(visitEnd.AddHours(4))}}}", "disabled": false, "deleted": true},
          "visit": {"itemId": "C0000000-0000-4000-8000-000000000003", "latitude": 1.5, "longitude": 1.5, "radiusMean": 25}}]
        """);
    WriteGzip(Path.Combine(root, "items", "2024-05.json.gz"), items);
    var text = new StringBuilder("[");
    for (var index = 0; index < samples.Count; index++)
    {
      var sample = samples[index];
      text.Append(index == 0 ? string.Empty : ",");
      text.Append(CultureInfo.InvariantCulture, $"{{\"id\": \"D{index:0000000}-0000-4000-8000-000000000000\", \"date\": \"{Iso(sample.Utc)}\", \"secondsFromGMT\": {secondsFromGmt}, \"source\": \"LocoKit2\", \"movingState\": 1, \"recordingState\": 1, \"disabled\": {(index == 1 ? "true" : "false")}, \"latitude\": {sample.Latitude:0.0000000}, \"longitude\": {sample.Longitude:0.0000000}, \"altitude\": {sample.Altitude ?? 0:0.0}, \"horizontalAccuracy\": {sample.Accuracy}, \"verticalAccuracy\": 4, \"speed\": 1.2, \"course\": 90, \"timelineItemId\": \"C0000000-0000-4000-8000-000000000001\"}}");
    }

    text.Append(",{\"id\": \"E0000000-0000-4000-8000-000000000000\", \"date\": \"2024-05-01T10:00:00Z\", \"secondsFromGMT\": 7200, \"latitude\": null, \"longitude\": null, \"disabled\": false}]");
    WriteGzip(Path.Combine(root, "samples", "2024-W18.json.gz"), text.ToString());
    return metadata;
  }

  /// <summary>An Arc Timeline (LocoKit 1) day export: a visit with its samples and place, and a path.</summary>
  public static string ArcTimeline(IReadOnlyList<Fix> samples, DateTime visitStart, DateTime visitEnd, double latitude, double longitude, int secondsFromGmt)
  {
    var sampleText = string.Join(",", samples.Select((sample, index) => string.Create(CultureInfo.InvariantCulture,
        $"{{\"sampleId\": \"S{index}\", \"date\": \"{Iso(sample.Utc)}\", \"secondsFromGMT\": {secondsFromGmt}, \"movingState\": \"stationary\", \"recordingState\": \"recording\", \"location\": {{\"latitude\": {sample.Latitude:0.0000000}, \"longitude\": {sample.Longitude:0.0000000}, \"altitude\": {sample.Altitude ?? 0:0.0}, \"horizontalAccuracy\": {sample.Accuracy}, \"verticalAccuracy\": 5, \"speed\": 0, \"course\": -1, \"timestamp\": \"{Iso(sample.Utc)}\"}}}}")));
    return string.Create(CultureInfo.InvariantCulture, $$$"""
        {"timelineItems": [
          {"itemId": "V1", "isVisit": true, "startDate": "{{{Iso(visitStart)}}}", "endDate": "{{{Iso(visitEnd)}}}", "center": {"latitude": {{{latitude:0.000000}}}, "longitude": {{{longitude:0.000000}}}}, "radius": {"mean": 35, "sd": 12},
           "place": {"placeId": "P1", "name": "Hytta", "center": {"latitude": {{{latitude:0.000000}}}, "longitude": {{{longitude:0.000000}}}}}, "samples": [{{{sampleText}}}]},
          {"itemId": "T1", "isVisit": false, "startDate": "{{{Iso(visitEnd)}}}", "endDate": "{{{Iso(visitEnd.AddMinutes(45))}}}", "activityType": "car", "distance": 30500.0, "samples": []}
        ]}
        """);
  }

  public static void WriteGzip(string path, string text)
  {
    using var file = File.Create(path);
    using var gzip = new GZipStream(file, CompressionLevel.Fastest);
    gzip.Write(Encoding.UTF8.GetBytes(text));
  }

  /// <summary>Seconds since 2001-01-01 UTC, as Core Data stores times.</summary>
  public static double Apple(DateTime utc) => (DateTime.SpecifyKind(utc, DateTimeKind.Utc) - new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

  /// <summary>A visit of a Rond store: a place (with the store's id), a raw visit, a category and the times.</summary>
  public sealed record RondVisit(int Key, string? Place, double Latitude, double Longitude, DateTime ArrivalUtc, DateTime DepartureUtc, string Zone, int Accuracy = 20, int Radius = 75, string? Activity = null, bool Home = false, int? MergedTo = null);

  public sealed record RondMovement(int Key, DateTime StartUtc, DateTime EndUtc, int Type, int? FromVisit, int? ToVisit);

  /// <summary>
  /// A Rond backup: a zip of a Core Data store in write-ahead-log mode (the tables and columns of the app's store
  /// that the reader uses) whose rows exist only in the write-ahead log, as a backup taken while the app runs. Returns
  /// the number of visit rows the main file alone holds (0: every row is in the log).
  /// </summary>
  public static int RondBackup(string path, string storeId, IReadOnlyList<RondVisit> visits, IReadOnlyList<RondMovement> movements)
  {
    var folder = Path.Combine(Path.GetDirectoryName(path)!, "rond-store-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var store = Path.Combine(folder, "LifeEasy.sqlite");
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
    {
      connection.Open();
      Execute(connection, "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;");
      Execute(connection, """
          CREATE TABLE Z_METADATA (Z_VERSION INTEGER PRIMARY KEY, Z_UUID VARCHAR(255), Z_PLIST BLOB);
          CREATE TABLE Z_PRIMARYKEY (Z_ENT INTEGER PRIMARY KEY, Z_NAME VARCHAR, Z_SUPER INTEGER, Z_MAX INTEGER);
          CREATE TABLE ZACTIVITY (Z_PK INTEGER PRIMARY KEY, Z_ENT INTEGER, Z_OPT INTEGER, ZISHOME INTEGER, ZISWORK INTEGER, ZNAME_ VARCHAR, ZICON_ VARCHAR);
          CREATE TABLE ZLOCATION (Z_PK INTEGER PRIMARY KEY, Z_ENT INTEGER, Z_OPT INTEGER, ZLATITUDE FLOAT, ZLONGITUDE FLOAT, ZRADIUS FLOAT, ZRAWLATITUDE FLOAT,
              ZRAWLONGITUDE FLOAT, ZNAME_ VARCHAR, ZPLACEID VARCHAR, ZTIMEZONE VARCHAR, ZUSERIGNORED INTEGER);
          CREATE TABLE ZRAWVISIT (Z_PK INTEGER PRIMARY KEY, Z_ENT INTEGER, Z_OPT INTEGER, ZACCURACY FLOAT, ZARRIVALDATE_ TIMESTAMP, ZDEPARTUREDATE_ TIMESTAMP,
              ZLATITUDE FLOAT, ZLONGITUDE FLOAT, ZRAWLATITUDE FLOAT, ZRAWLONGITUDE FLOAT, ZTIMEZONE VARCHAR, ZVISIT INTEGER, ZLOCATION INTEGER);
          CREATE TABLE ZVISIT (Z_PK INTEGER PRIMARY KEY, Z_ENT INTEGER, Z_OPT INTEGER, ZUSERIGNORED INTEGER, ZACTIVITY_ INTEGER, ZLOCATION INTEGER, ZMERGEDTO INTEGER,
              ZPARENT INTEGER, ZRAW INTEGER, ZARRIVALDATE_ TIMESTAMP, ZDEPARTUREDATE_ TIMESTAMP, ZTIMEZONEIDENTIFIER VARCHAR);
          CREATE TABLE ZTRANSPORT (Z_PK INTEGER PRIMARY KEY, Z_ENT INTEGER, Z_OPT INTEGER, ZISDEFAULT INTEGER, ZCOLOR_ VARCHAR, ZICON_ VARCHAR, ZNAME_ VARCHAR);
          CREATE TABLE ZMOVEMENT (Z_PK INTEGER PRIMARY KEY, Z_ENT INTEGER, Z_OPT INTEGER, ZISMODIFIED INTEGER, ZTYPE_ INTEGER, ZTRANSPORT_ INTEGER, ZVISITFROM_ INTEGER,
              ZVISITTO_ INTEGER, ZEND_ TIMESTAMP, ZSTART_ TIMESTAMP, ZNOTE_ VARCHAR);
          """);

      // The schema goes into the main file; every row after this stays in the write-ahead log.
      Execute(connection, "PRAGMA wal_checkpoint(TRUNCATE);");
      using (var transaction = connection.BeginTransaction())
      {
        Execute(connection, $"INSERT INTO Z_METADATA (Z_VERSION, Z_UUID) VALUES (1, '{storeId}');", transaction);
        Execute(connection, "INSERT INTO ZTRANSPORT (Z_PK, Z_ENT, Z_OPT, ZISDEFAULT, ZICON_, ZNAME_) VALUES (1, 13, 1, 0, 'tram.fill', 'Trikk');", transaction);
        var activities = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var visit in visits)
        {
          int? activity = null;
          if (visit.Activity is { } name)
          {
            if (!activities.TryGetValue(name, out var key))
            {
              key = activities.Count + 1;
              activities[name] = key;
              Execute(connection, "INSERT INTO ZACTIVITY (Z_PK, Z_ENT, Z_OPT, ZISHOME, ZISWORK, ZNAME_) VALUES ($pk, 1, 1, $home, 0, $name);", transaction,
                  ("$pk", key), ("$home", visit.Home ? 1 : 0), ("$name", name));
            }

            activity = key;
          }

          Execute(connection, "INSERT INTO ZLOCATION (Z_PK, Z_ENT, Z_OPT, ZLATITUDE, ZLONGITUDE, ZRADIUS, ZNAME_, ZTIMEZONE, ZUSERIGNORED) VALUES ($pk, 6, 1, $lat, $lon, $radius, $name, $zone, 0);", transaction,
              ("$pk", visit.Key), ("$lat", visit.Latitude), ("$lon", visit.Longitude), ("$radius", visit.Radius), ("$name", visit.Place), ("$zone", visit.Zone));
          Execute(connection, "INSERT INTO ZRAWVISIT (Z_PK, Z_ENT, Z_OPT, ZACCURACY, ZARRIVALDATE_, ZDEPARTUREDATE_, ZLATITUDE, ZLONGITUDE, ZTIMEZONE, ZVISIT, ZLOCATION) VALUES ($pk, 9, 1, $accuracy, $arrival, $departure, $lat, $lon, $zone, $pk, $pk);", transaction,
              ("$pk", visit.Key), ("$accuracy", visit.Accuracy), ("$arrival", Apple(visit.ArrivalUtc)), ("$departure", Apple(visit.DepartureUtc)), ("$lat", visit.Latitude + 0.0001), ("$lon", visit.Longitude), ("$zone", visit.Zone));
          Execute(connection, "INSERT INTO ZVISIT (Z_PK, Z_ENT, Z_OPT, ZUSERIGNORED, ZACTIVITY_, ZLOCATION, ZMERGEDTO, ZRAW, ZARRIVALDATE_, ZDEPARTUREDATE_) VALUES ($pk, 18, 1, 0, $activity, $pk, $merged, $pk, $arrival, $departure);", transaction,
              ("$pk", visit.Key), ("$activity", activity), ("$merged", visit.MergedTo), ("$arrival", Apple(visit.ArrivalUtc)), ("$departure", Apple(visit.DepartureUtc)));
        }

        foreach (var movement in movements)
        {
          Execute(connection, "INSERT INTO ZMOVEMENT (Z_PK, Z_ENT, Z_OPT, ZISMODIFIED, ZTYPE_, ZVISITFROM_, ZVISITTO_, ZSTART_, ZEND_) VALUES ($pk, 7, 1, 0, $type, $from, $to, $start, $end);", transaction,
              ("$pk", movement.Key), ("$type", movement.Type), ("$from", movement.FromVisit), ("$to", movement.ToVisit), ("$start", Apple(movement.StartUtc)), ("$end", Apple(movement.EndUtc)));
        }

        transaction.Commit();
      }

      // The backup is taken while the store is open, so the log is copied as it is, not checkpointed.
      using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
      foreach (var name in new[] { "LifeEasy.sqlite", "LifeEasy.sqlite-wal", "LifeEasy.sqlite-shm" })
      {
        using var source = new FileStream(Path.Combine(folder, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = zip.CreateEntry(name).Open();
        source.CopyTo(target);
      }
    }

    // The main file alone, without its log: the rows the backup would give without the log.
    var mainOnly = Path.Combine(folder, "main-only.sqlite");
    using (var archive = ZipFile.OpenRead(path))
    {
      archive.GetEntry("LifeEasy.sqlite")!.ExtractToFile(mainOnly);
    }

    int rows;
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = mainOnly, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
    {
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT COUNT(*) FROM ZVISIT;";
      rows = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    SqliteConnection.ClearAllPools();
    Directory.Delete(folder, recursive: true);
    return rows;
  }

  private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null, params (string Name, object? Value)[] parameters)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    command.ExecuteNonQuery();
  }
}
