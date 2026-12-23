using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>What a synthetic FIT file says besides its route; every value is made up for the test.</summary>
internal sealed record SyntheticFitOptions(
    byte Sport = 1,
    byte SubSport = 0,
    byte FileType = 4,
    ushort Manufacturer = 1,
    uint? Serial = 3_900_123_456,
    DateTime? TimeCreated = null,
    int? LocalOffsetMinutes = null,
    double? TotalDistanceMetres = null,
    ushort? TotalAscentMetres = null,
    ushort? Calories = null,
    byte? AverageHeartRate = null,
    byte? MaximumHeartRate = null,
    bool Positions = true);

/// <summary>
/// Workout exports for tests, written from the published layouts of each app: FIT files with their file id, activity
/// and session messages; TCX files with laps and the recording device; GPX 1.0 files with paused segments; archives;
/// Suunto move logs; Gyroscope's summary CSVs. Every value is made up for
/// the test, and a route's position at each moment is known from <see cref="SyntheticRoute"/>.
/// </summary>
internal static class SyntheticWorkoutExports
{
  private static readonly DateTime FitEpoch = new(1989, 12, 31, 0, 0, 0, DateTimeKind.Utc);

  private static uint FitTime(DateTime utc) => (uint)(utc - FitEpoch).TotalSeconds;

  /// <summary>
  /// A FIT file: a file_id (type, maker, product, serial number, creation time), one record per route sample (time,
  /// position unless indoor, altitude, heart rate, distance), a session (start, elapsed time, sport, sub-sport,
  /// distance, energy, heart rate, ascent) and an activity (UTC and local timestamp).
  /// </summary>
  public static byte[] Fit(SyntheticRoute route, SyntheticFitOptions? options = null)
  {
    var o = options ?? new SyntheticFitOptions();
    var records = new List<byte>();

    // file_id (global 0): type, manufacturer, product, serial_number, time_created.
    records.AddRange(new byte[] { 0x40, 0, 0, 0, 0, 5, 0, 1, 0x00, 1, 2, 0x84, 2, 2, 0x84, 3, 4, 0x8C, 4, 4, 0x86 });
    var fileId = new byte[1 + 1 + 2 + 2 + 4 + 4];
    fileId[0] = 0x00;
    fileId[1] = o.FileType;
    BinaryPrimitives.WriteUInt16LittleEndian(fileId.AsSpan(2), o.Manufacturer);
    BinaryPrimitives.WriteUInt16LittleEndian(fileId.AsSpan(4), 0xFFFF);
    BinaryPrimitives.WriteUInt32LittleEndian(fileId.AsSpan(6), o.Serial ?? 0);
    BinaryPrimitives.WriteUInt32LittleEndian(fileId.AsSpan(10), FitTime(o.TimeCreated ?? route.StartUtc));
    records.AddRange(fileId);

    // record (global 20): timestamp, lat, lon, altitude, heart rate, distance.
    records.AddRange(new byte[] { 0x41, 0, 0, 20, 0, 6, 253, 4, 0x86, 0, 4, 0x85, 1, 4, 0x85, 2, 2, 0x84, 3, 1, 0x02, 5, 4, 0x86 });
    var metres = 0.0;
    (double Lat, double Lon)? previous = null;
    foreach (var (utc, lat, lon, elevation, heartRate) in route.Samples())
    {
      if (previous is { } last)
      {
        metres += Haversine(last.Lat, last.Lon, lat, lon);
      }

      previous = (lat, lon);
      var bytes = new byte[1 + 4 + 4 + 4 + 2 + 1 + 4];
      bytes[0] = 0x01;
      BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1), FitTime(utc));
      BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(5), o.Positions ? (int)Math.Round(lat * 2_147_483_648.0 / 180.0) : int.MaxValue);
      BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(9), o.Positions ? (int)Math.Round(lon * 2_147_483_648.0 / 180.0) : int.MaxValue);
      BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(13), (ushort)Math.Round((elevation + 500) * 5));
      bytes[15] = heartRate is { } hr ? (byte)hr : (byte)0xFF;
      BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), (uint)Math.Round(metres * 100));
      records.AddRange(bytes);
    }

    // session (global 18): start_time, total_elapsed_time, sport, sub_sport, total_distance, total_calories,
    // avg_heart_rate, max_heart_rate, total_ascent.
    records.AddRange(new byte[] { 0x42, 0, 0, 18, 0, 9, 2, 4, 0x86, 7, 4, 0x86, 5, 1, 0x00, 6, 1, 0x00, 9, 4, 0x86, 11, 2, 0x84, 16, 1, 0x02, 17, 1, 0x02, 22, 2, 0x84 });
    var session = new byte[1 + 4 + 4 + 1 + 1 + 4 + 2 + 1 + 1 + 2];
    session[0] = 0x02;
    BinaryPrimitives.WriteUInt32LittleEndian(session.AsSpan(1), FitTime(route.StartUtc));
    BinaryPrimitives.WriteUInt32LittleEndian(session.AsSpan(5), (uint)((route.EndUtc - route.StartUtc).TotalSeconds * 1000));
    session[9] = o.Sport;
    session[10] = o.SubSport;
    BinaryPrimitives.WriteUInt32LittleEndian(session.AsSpan(11), o.TotalDistanceMetres is { } total ? (uint)Math.Round(total * 100) : uint.MaxValue);
    BinaryPrimitives.WriteUInt16LittleEndian(session.AsSpan(15), o.Calories ?? ushort.MaxValue);
    session[17] = o.AverageHeartRate ?? 0xFF;
    session[18] = o.MaximumHeartRate ?? 0xFF;
    BinaryPrimitives.WriteUInt16LittleEndian(session.AsSpan(19), o.TotalAscentMetres ?? ushort.MaxValue);
    records.AddRange(session);

    // activity (global 34): timestamp, local_timestamp.
    records.AddRange(new byte[] { 0x43, 0, 0, 34, 0, 2, 253, 4, 0x86, 5, 4, 0x86 });
    var activity = new byte[1 + 4 + 4];
    activity[0] = 0x03;
    BinaryPrimitives.WriteUInt32LittleEndian(activity.AsSpan(1), FitTime(route.EndUtc));
    BinaryPrimitives.WriteUInt32LittleEndian(activity.AsSpan(5), o.LocalOffsetMinutes is { } offset ? FitTime(route.EndUtc.AddMinutes(offset)) : uint.MaxValue);
    records.AddRange(activity);

    var file = new byte[14 + records.Count + 2];
    file[0] = 14;
    file[1] = 0x20;
    BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(2), 2132);
    BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)records.Count);
    ".FIT"u8.CopyTo(file.AsSpan(8));
    records.CopyTo(file, 14);
    return file;
  }

  /// <summary>
  /// A TCX file as tapiriik writes it: one Activity with its sport, the route's points in laps of
  /// <paramref name="lapPoints"/> points, each lap with its time, distance, energy and heart rate, and optionally the
  /// recording device and blank space before the XML declaration.
  /// </summary>
  public static string Tcx(SyntheticRoute route, string sport = "Running", int lapPoints = 60, string? device = null, string? unitId = null, string leading = "")
  {
    var samples = route.Samples().ToArray();
    var text = new StringBuilder(leading);
    text.Append(CultureInfo.InvariantCulture, $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><TrainingCenterDatabase xmlns=\"http://www.garmin.com/xmlschemas/TrainingCenterDatabase/v2\"><Activities><Activity Sport=\"{sport}\"><Id>{route.StartUtc:yyyy-MM-dd'T'HH:mm:ss'Z'}</Id>");
    for (var first = 0; first < samples.Length; first += lapPoints)
    {
      var lap = samples.Skip(first).Take(lapPoints).ToArray();
      var seconds = (lap[^1].Utc - lap[0].Utc).TotalSeconds + route.StepSeconds;
      var beats = lap.Where(sample => sample.HeartRate is not null).Select(sample => sample.HeartRate!.Value).ToArray();
      text.Append(CultureInfo.InvariantCulture, $"<Lap StartTime=\"{lap[0].Utc:yyyy-MM-dd'T'HH:mm:ss'Z'}\"><TotalTimeSeconds>{seconds}</TotalTimeSeconds><DistanceMeters>{lap.Length * 111.0:0.0}</DistanceMeters><Calories>{lap.Length}</Calories>");
      if (beats.Length > 0)
      {
        text.Append(CultureInfo.InvariantCulture, $"<AverageHeartRateBpm><Value>{Math.Round(beats.Average())}</Value></AverageHeartRateBpm><MaximumHeartRateBpm><Value>{beats.Max()}</Value></MaximumHeartRateBpm>");
      }

      text.Append("<Track>");
      foreach (var (utc, lat, lon, elevation, heartRate) in lap)
      {
        text.Append(CultureInfo.InvariantCulture, $"<Trackpoint><Time>{utc:yyyy-MM-dd'T'HH:mm:ss'Z'}</Time><Position><LatitudeDegrees>{lat:0.0000000}</LatitudeDegrees><LongitudeDegrees>{lon:0.0000000}</LongitudeDegrees></Position><AltitudeMeters>{elevation:0.0}</AltitudeMeters>");
        if (heartRate is { } hr)
        {
          text.Append(CultureInfo.InvariantCulture, $"<HeartRateBpm><Value>{hr}</Value></HeartRateBpm>");
        }

        text.Append("</Trackpoint>");
      }

      text.Append("</Track></Lap>");
    }

    if (device is not null)
    {
      text.Append(CultureInfo.InvariantCulture, $"<Creator><Name>{device}</Name><UnitId>{unitId ?? "0"}</UnitId><ProductID>1</ProductID></Creator>");
    }

    return text.Append("</Activity></Activities></TrainingCenterDatabase>").ToString();
  }

  /// <summary>
  /// A GPX 1.0 file as CardioTrainer writes it: waypoints, and the route in <paramref name="segments"/> track
  /// segments with a pause between them (the points of the pause are left out), plus placeholder points at 0, 0.
  /// </summary>
  public static string Gpx10(SyntheticRoute route, int segments, int pausePoints, string? type = null)
  {
    var samples = route.Samples().ToArray();
    var perSegment = samples.Length / segments;
    var text = new StringBuilder();
    text.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?><gpx version=\"1.0\" creator=\"Test Tracker\" xmlns=\"http://www.topografix.com/GPX/1/0\">");
    text.Append(CultureInfo.InvariantCulture, $"<wpt lat=\"{route.StartLatitude + 1:0.000000}\" lon=\"{route.StartLongitude + 1:0.000000}\"><name>Start</name></wpt><trk><name>Session</name>");
    if (type is not null)
    {
      text.Append(CultureInfo.InvariantCulture, $"<type>{type}</type>");
    }

    for (var segment = 0; segment < segments; segment++)
    {
      text.Append("<trkseg>");
      var from = segment * perSegment;
      var to = segment == segments - 1 ? samples.Length : from + perSegment - pausePoints;
      for (var index = from; index < to; index++)
      {
        var (utc, lat, lon, elevation, _) = samples[index];
        text.Append(CultureInfo.InvariantCulture, $"<trkpt lat=\"{lat:0.0000000}\" lon=\"{lon:0.0000000}\"><ele>{elevation:0.0}</ele><time>{utc:yyyy-MM-dd'T'HH:mm:ss'Z'}</time></trkpt>");
        if (index == from + 1)
        {
          text.Append(CultureInfo.InvariantCulture, $"<trkpt lat=\"0\" lon=\"0\"><time>{utc.AddSeconds(1):yyyy-MM-dd'T'HH:mm:ss'Z'}</time></trkpt>");
        }
      }

      text.Append("</trkseg>");
    }

    return text.Append("</trk></gpx>").ToString();
  }

  /// <summary>A ZIP archive of the given entries (name to bytes).</summary>
  public static byte[] Zip(IEnumerable<(string Name, byte[] Bytes)> entries)
  {
    using var buffer = new MemoryStream();
    using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
    {
      foreach (var (name, bytes) in entries)
      {
        using var stream = archive.CreateEntry(name, CompressionLevel.Fastest).Open();
        stream.Write(bytes);
      }
    }

    return buffer.ToArray();
  }

  public static byte[] Gzip(byte[] bytes)
  {
    using var buffer = new MemoryStream();
    using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
    {
      gzip.Write(bytes);
    }

    return buffer.ToArray();
  }

  /// <summary>
  /// A Suunto move log (.sml): the header with the local start, the activity, totals and heart rate in beats per
  /// second, the device, and one sample per route sample with seconds from the start, UTC time (on every
  /// <paramref name="utcEvery"/>th sample; on none without <paramref name="withUtc"/>), position in radians and heart
  /// rate in beats per second.
  /// </summary>
  public static string SuuntoLog(SyntheticRoute route, int offsetMinutes, bool withUtc = true, int utcEvery = 1)
  {
    var index = 0;
    var text = new StringBuilder();
    text.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?><sml xmlns=\"http://www.suunto.com/schemas/sml\"><DeviceLog><Header>");
    text.Append(CultureInfo.InvariantCulture, $"<Duration>{(route.EndUtc - route.StartUtc).TotalSeconds}</Duration><Ascent>77</Ascent><Descent>70</Descent><Distance>9876</Distance><Energy>2092000</Energy>");
    text.Append(CultureInfo.InvariantCulture, $"<HR><Avg>2.4</Avg><Max>3</Max><Min>1.5</Min></HR><DateTime>{route.StartUtc.AddMinutes(offsetMinutes):yyyy-MM-dd'T'HH:mm:ss}</DateTime><Activity>Trail running</Activity><ActivityType>82</ActivityType>");
    text.Append("</Header><Device><Name>Ambit3 Peak</Name><SerialNumber>SN-1234</SerialNumber></Device><Samples>");
    foreach (var (utc, lat, lon, elevation, heartRate) in route.Samples())
    {
      var seconds = (utc - route.StartUtc).TotalSeconds;
      text.Append(CultureInfo.InvariantCulture, $"<Sample><Time>{seconds}</Time>");
      if (withUtc && index++ % utcEvery == 0)
      {
        text.Append(CultureInfo.InvariantCulture, $"<UTC>{utc:yyyy-MM-dd'T'HH:mm:ss'.000Z'}</UTC>");
      }

      text.Append(CultureInfo.InvariantCulture, $"<Latitude>{lat * Math.PI / 180:R}</Latitude><Longitude>{lon * Math.PI / 180:R}</Longitude><Altitude>{elevation}</Altitude>");
      if (heartRate is { } hr)
      {
        text.Append(CultureInfo.InvariantCulture, $"<HR>{hr / 60.0:R}</HR>");
      }

      text.Append("<SampleType>periodic</SampleType></Sample>");
    }

    return text.Append("</Samples></DeviceLog></sml>").ToString();
  }

  /// <summary>One row of a Gyroscope summary CSV: its id, UTC times, service and, for the workouts file, its type.</summary>
  public sealed record GyroscopeRow(string Id, DateTime StartUtc, DateTime EndUtc, string Service, double? Metres = null, string? Type = null);

  /// <summary>A Gyroscope summary CSV: running and cycling files have metres and climb; the workouts file a type and name.</summary>
  public static string GyroscopeCsv(string kind, IEnumerable<GyroscopeRow> rows)
  {
    var workouts = kind == "workouts";
    var text = new StringBuilder(workouts ? "id,start_time,end_time,type,name,service,calories\n" : "id,start_time,end_time,meters,service,calories,climb\n");
    foreach (var row in rows)
    {
      var start = row.StartUtc.ToString("yyyy-MM-dd-HH:mm:ss", CultureInfo.InvariantCulture);
      var end = row.EndUtc.ToString("yyyy-MM-dd-HH:mm:ss", CultureInfo.InvariantCulture);
      text.Append(workouts
          ? string.Create(CultureInfo.InvariantCulture, $"{row.Id},{start},{end},{row.Type},,{row.Service},321\n")
          : string.Create(CultureInfo.InvariantCulture, $"{row.Id},{start},{end},{row.Metres},{row.Service},321,12\n"));
    }

    return text.ToString();
  }

  private static double Haversine(double latA, double lonA, double latB, double lonB)
  {
    const double radians = Math.PI / 180;
    var sinLat = Math.Sin((latB - latA) * radians / 2);
    var sinLon = Math.Sin((lonB - lonA) * radians / 2);
    var h = (sinLat * sinLat) + (Math.Cos(latA * radians) * Math.Cos(latB * radians) * sinLon * sinLon);
    return 2 * 6_371_000 * Math.Asin(Math.Sqrt(Math.Min(1, h)));
  }
}
