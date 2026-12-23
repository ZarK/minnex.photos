using System.Buffers.Binary;
using System.Globalization;
using System.Text;

/// <summary>
/// Track files for tests and measurements: a straight route north from a start point, one point every
/// <c>step</c> seconds, written as GPX, TCX or FIT. The route's position at a time is known exactly, so
/// linking and clock corrections can be checked against it.
/// </summary>
internal sealed record SyntheticRoute(DateTime StartUtc, double StartLatitude, double StartLongitude, int Points, int StepSeconds = 10, double DegreesPerStep = 0.001, int? HeartRate = 130)
{
  public DateTime EndUtc => StartUtc.AddSeconds((Points - 1) * StepSeconds);

  /// <summary>
  /// The same session as another app recorded it from <paramref name="seconds"/> later, with
  /// <paramref name="points"/> points: every moment has the same position as in this route.
  /// </summary>
  public SyntheticRoute From(int seconds, int points) =>
      this with { StartUtc = StartUtc.AddSeconds(seconds), StartLatitude = StartLatitude + ((double)seconds / StepSeconds * DegreesPerStep), Points = points };

  /// <summary>The position at seconds from the start, between points as the route interpolates.</summary>
  public (double Latitude, double Longitude) At(double seconds) =>
      (StartLatitude + (Math.Clamp(seconds, 0, (Points - 1) * StepSeconds) / StepSeconds * DegreesPerStep), StartLongitude);

  public IEnumerable<(DateTime Utc, double Latitude, double Longitude, double Elevation, int? HeartRate)> Samples()
  {
    for (var index = 0; index < Points; index++)
    {
      yield return (StartUtc.AddSeconds(index * StepSeconds), StartLatitude + (index * DegreesPerStep), StartLongitude, 100 + (index % 50), HeartRate is { } hr ? hr + (index % 20) : null);
    }
  }
}

internal static class SyntheticTracks
{
  private static readonly DateTime FitEpoch = new(1989, 12, 31, 0, 0, 0, DateTimeKind.Utc);

  public static string Gpx(SyntheticRoute route, string name = "Morning run", string sport = "running", string creator = "Test Watch")
  {
    var text = new StringBuilder();
    text.Append(CultureInfo.InvariantCulture, $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><gpx version=\"1.1\" creator=\"{creator}\" xmlns=\"http://www.topografix.com/GPX/1/1\"><trk><name>{name}</name><type>{sport}</type><trkseg>");
    foreach (var (utc, lat, lon, elevation, heartRate) in route.Samples())
    {
      text.Append(CultureInfo.InvariantCulture, $"<trkpt lat=\"{lat:0.0000000}\" lon=\"{lon:0.0000000}\"><ele>{elevation:0.0}</ele><time>{utc:yyyy-MM-dd'T'HH:mm:ss'Z'}</time>");
      if (heartRate is { } hr)
      {
        text.Append(CultureInfo.InvariantCulture, $"<extensions><hr>{hr}</hr></extensions>");
      }

      text.Append("</trkpt>");
    }

    return text.Append("</trkseg></trk></gpx>").ToString();
  }

  public static string Tcx(SyntheticRoute route, string sport = "Running")
  {
    var text = new StringBuilder();
    text.Append(CultureInfo.InvariantCulture, $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><TrainingCenterDatabase xmlns=\"http://www.garmin.com/xmlschemas/TrainingCenterDatabase/v2\"><Activities><Activity Sport=\"{sport}\"><Id>{route.StartUtc:yyyy-MM-dd'T'HH:mm:ss'Z'}</Id><Lap StartTime=\"{route.StartUtc:yyyy-MM-dd'T'HH:mm:ss'Z'}\"><Track>");
    foreach (var (utc, lat, lon, elevation, heartRate) in route.Samples())
    {
      text.Append(CultureInfo.InvariantCulture, $"<Trackpoint><Time>{utc:yyyy-MM-dd'T'HH:mm:ss'Z'}</Time><Position><LatitudeDegrees>{lat:0.0000000}</LatitudeDegrees><LongitudeDegrees>{lon:0.0000000}</LongitudeDegrees></Position><AltitudeMeters>{elevation:0.0}</AltitudeMeters>");
      if (heartRate is { } hr)
      {
        text.Append(CultureInfo.InvariantCulture, $"<HeartRateBpm><Value>{hr}</Value></HeartRateBpm>");
      }

      text.Append("</Trackpoint>");
    }

    return text.Append("</Track></Lap></Activity></Activities></TrainingCenterDatabase>").ToString();
  }

  /// <summary>
  /// A FIT activity: a file_id message, record messages (timestamp, position in semicircles,
  /// altitude, heart rate, distance) and a session with its sport, start and elapsed time.
  /// </summary>
  public static byte[] Fit(SyntheticRoute route, byte sport = 1)
  {
    var records = new List<byte>();
    // file_id (global 0): type = activity.
    records.AddRange(new byte[] { 0x40, 0, 0, 0, 0, 1, 0, 1, 0x00 });
    records.AddRange(new byte[] { 0x00, 4 });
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
      BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(1), (uint)(utc - FitEpoch).TotalSeconds);
      BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(5), (int)Math.Round(lat * 2_147_483_648.0 / 180.0));
      BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(9), (int)Math.Round(lon * 2_147_483_648.0 / 180.0));
      BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(13), (ushort)Math.Round((elevation + 500) * 5));
      bytes[15] = heartRate is { } hr ? (byte)hr : (byte)0xFF;
      BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), (uint)Math.Round(metres * 100));
      records.AddRange(bytes);
    }

    // session (global 18): start_time, total_elapsed_time (ms), sport.
    records.AddRange(new byte[] { 0x42, 0, 0, 18, 0, 3, 2, 4, 0x86, 7, 4, 0x86, 5, 1, 0x00 });
    var session = new byte[1 + 4 + 4 + 1];
    session[0] = 0x02;
    BinaryPrimitives.WriteUInt32LittleEndian(session.AsSpan(1), (uint)(route.StartUtc - FitEpoch).TotalSeconds);
    BinaryPrimitives.WriteUInt32LittleEndian(session.AsSpan(5), (uint)((route.EndUtc - route.StartUtc).TotalSeconds * 1000));
    session[9] = sport;
    records.AddRange(session);

    var file = new byte[14 + records.Count + 2];
    file[0] = 14;
    file[1] = 0x20;
    BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(2), 2132);
    BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), (uint)records.Count);
    ".FIT"u8.CopyTo(file.AsSpan(8));
    records.CopyTo(file, 14);
    return file;
  }

  /// <summary>A visit timeline export: the column set with arrival and departure times and coordinates.</summary>
  public static string VisitsCsv(IEnumerable<(string Name, DateTime ArrivalUtc, DateTime DepartureUtc, double Latitude, double Longitude)> visits)
  {
    var text = new StringBuilder("Place,Arrival Time,Departure Time,Latitude,Longitude\n");
    foreach (var (name, arrival, departure, lat, lon) in visits)
    {
      text.Append(CultureInfo.InvariantCulture, $"{name},{arrival:yyyy-MM-dd'T'HH:mm:ss'Z'},{departure:yyyy-MM-dd'T'HH:mm:ss'Z'},{lat:0.00000},{lon:0.00000}\n");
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
