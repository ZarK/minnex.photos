using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// KML location history: tracks of <c>&lt;when&gt;</c> and <c>&lt;gx:coord&gt;</c> pairs (Google's location history
/// KML, loggers' KML), and the placemarks of a day's timeline export: a time span with a point is a visit, a time
/// span with a line is a move, a time stamp with a point is a position. A <c>.kmz</c> is read from its first KML.
/// </summary>
internal sealed class KmlReader : ILocationSourceReader
{
  public LocationFormat Format => LocationFormat.Kml;

  public string App => "KML";

  public string? ItemOf(LocationFileCandidate file)
  {
    if (file.Extension == ".kmz")
    {
      return file.Path;
    }

    return file.Extension == ".kml" && file.HeadContains("<kml")
        && (file.HeadContains("Track") || file.HeadContains("<when>") || file.HeadContains("<TimeSpan") || file.HeadContains("<TimeStamp"))
            ? file.Path
            : null;
  }

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    using var stream = context.OpenFile();
    if (context.Path.EndsWith(".kmz", StringComparison.OrdinalIgnoreCase))
    {
      using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
      var entry = archive.Entries.FirstOrDefault(candidate => candidate.FullName.EndsWith(".kml", StringComparison.OrdinalIgnoreCase))
          ?? throw new InvalidDataException("The KMZ holds no KML.");
      using var kml = entry.Open();
      ReadKml(kml, records, context.Cancellation);
      return;
    }

    ReadKml(stream, records, context.Cancellation);
  }

  /// <summary>
  /// Reads the KML as a stream of nodes, with the text of each element taken from the element it is in (the
  /// reader passes white space by, so an element's end is never read past).
  /// </summary>
  private static void ReadKml(Stream stream, ILocationRecords records, CancellationToken cancellation)
  {
    using var xml = XmlReader.Create(stream, TrackXmlReaders.Settings());
    var stack = new Stack<string>();
    var placemark = 0;
    var inPlacemark = false;
    var inTrack = false;
    string? name = null;
    long? begin = null;
    long? end = null;
    long? stamp = null;
    GeoPoint? point = null;
    List<GeoPoint>? line = null;
    var times = new Queue<long?>();
    var coordinates = new Queue<(GeoPoint Position, double? Altitude)>();
    var paired = 0;
    while (xml.Read())
    {
      switch (xml.NodeType)
      {
        case XmlNodeType.Element:
          if (xml.LocalName == "Placemark")
          {
            inPlacemark = true;
            (name, begin, end, stamp, point, line) = (null, null, null, null, null, null);
          }
          else if (xml.LocalName == "Track")
          {
            inTrack = true;
            times.Clear();
            coordinates.Clear();
          }

          if (!xml.IsEmptyElement)
          {
            stack.Push(xml.LocalName);
          }

          break;

        case XmlNodeType.Text or XmlNodeType.CDATA:
          if (stack.Count == 0)
          {
            break;
          }

          var text = xml.Value.Trim();
          var parent = stack.Count > 1 ? stack.ElementAt(1) : string.Empty;
          switch (stack.Peek())
          {
            case "when" when inTrack:
              times.Enqueue(Time(text));
              break;
            case "when" when parent == "TimeStamp":
              stamp = Time(text);
              break;
            case "coord" when inTrack:
              var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
              coordinates.Enqueue(parts.Length >= 2 && TrackXmlReaders.ParseDouble(parts[0]) is { } longitude && TrackXmlReaders.ParseDouble(parts[1]) is { } latitude
                  ? (new GeoPoint(latitude, longitude), parts.Length > 2 ? TrackXmlReaders.ParseDouble(parts[2]) : null)
                  : (new GeoPoint(double.NaN, double.NaN), null));
              break;
            case "name" when inPlacemark && parent == "Placemark":
              name = text;
              break;
            case "begin":
              begin = Time(text);
              break;
            case "end":
              end = Time(text);
              break;
            case "coordinates" when parent == "Point":
              point = Coordinates(text).FirstOrDefault() is { } first && !double.IsNaN(first.Position.Latitude) ? first.Position : point;
              break;
            case "coordinates" when parent == "LineString":
              line = Coordinates(text).Select(value => value.Position).ToList();
              break;
          }

          // A track's times and positions pair in order; an export may give more of one than the other.
          while (inTrack && times.Count > 0 && coordinates.Count > 0)
          {
            var time = times.Dequeue();
            var (position, altitude) = coordinates.Dequeue();
            if ((++paired & 0xFFF) == 0)
            {
              cancellation.ThrowIfCancellationRequested();
            }

            if (time is { } utc && !double.IsNaN(position.Latitude) && !(position.Latitude == 0 && position.Longitude == 0)
                && LocationPoint.From(utc, position.Latitude, position.Longitude, null, altitude, LocationPointKind.Unknown) is { } located)
            {
              records.Point(string.Empty, located);
            }
          }

          break;

        case XmlNodeType.EndElement:
          if (stack.Count > 0)
          {
            stack.Pop();
          }

          if (xml.LocalName == "Track")
          {
            inTrack = false;
          }
          else if (xml.LocalName == "Placemark" && inPlacemark)
          {
            Placemark(++placemark, name, begin, end, stamp, point, line, records);
            inPlacemark = false;
          }

          break;
      }
    }
  }

  private static void Placemark(int number, string? name, long? begin, long? end, long? stamp, GeoPoint? point, List<GeoPoint>? line, ILocationRecords records)
  {
    var key = "p" + number.ToString(CultureInfo.InvariantCulture);
    if (begin is { } from && end is { } to && to >= from)
    {
      if (point is { } place)
      {
        records.Visit(new LocationVisit(string.Empty, key, LocationFiles.FromUnixSeconds(from), LocationFiles.FromUnixSeconds(to), place, null, Name: string.IsNullOrEmpty(name) ? null : name));
      }
      else if (line is { Count: > 0 } path)
      {
        records.Move(new LocationMove(string.Empty, key, LocationFiles.FromUnixSeconds(from), LocationFiles.FromUnixSeconds(to), null, null, null,
            Start: path[0], End: path[^1], Path: GoogleLocationHistory.SpreadInTime(path, from, to)));
      }
    }
    else if (stamp is { } at && point is { } position && LocationPoint.From(at, position.Latitude, position.Longitude, null, null, LocationPointKind.Unknown) is { } located)
    {
      records.Point(string.Empty, located);
    }
  }

  private static long? Time(string text) => LocationJson.TryParseTime(text, out var utc, out _) ? utc : null;

  /// <summary>KML coordinates: "lon,lat[,alt]" tuples separated by white space.</summary>
  private static IEnumerable<(GeoPoint Position, double? Altitude)> Coordinates(string text)
  {
    foreach (var tuple in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
    {
      var parts = tuple.Split(',');
      if (parts.Length >= 2 && TrackXmlReaders.ParseDouble(parts[0]) is { } longitude && TrackXmlReaders.ParseDouble(parts[1]) is { } latitude
          && Math.Abs(latitude) <= 90 && Math.Abs(longitude) <= 180)
      {
        yield return (new GeoPoint(latitude, longitude), parts.Length > 2 ? TrackXmlReaders.ParseDouble(parts[2]) : null);
      }
    }
  }
}

/// <summary>
/// A GPX file that is a location log rather than a workout: it spans more than 12 hours (a day of logging, a
/// trip of several days) or was written by an app whose purpose is continuous logging. Read as a stream of
/// track, route and waypoint points with a time.
/// </summary>
internal sealed partial class GpxLogReader : ILocationSourceReader
{
  /// <summary>A recording longer than this is a location log.</summary>
  public static readonly TimeSpan LogSpan = TimeSpan.FromHours(12);

  /// <summary>Apps whose GPX files are continuous logs, never workouts.</summary>
  private static readonly string[] LoggerApps = ["GPSLogger", "GPS Logger", "OwnTracks", "Arc App", "Arc Timeline", "Overland", "Backitude"];

  public LocationFormat Format => LocationFormat.GpxLog;

  public string App => "GPX";

  public string? ItemOf(LocationFileCandidate file)
  {
    if (file.Extension != ".gpx" || file.LongHead is not { } head)
    {
      return null;
    }

    if (Creator().Match(head) is { Success: true } creator && LoggerApps.Any(app => creator.Groups[1].Value.Contains(app, StringComparison.OrdinalIgnoreCase)))
    {
      return file.Path;
    }

    var firstPoint = head.IndexOf("<trkpt", StringComparison.Ordinal);
    if (firstPoint < 0 || file.Tail is not { } tail)
    {
      return null;
    }

    var first = TimeAfter(head, firstPoint);
    var lastTime = tail.LastIndexOf("<time>", StringComparison.Ordinal);
    var last = lastTime >= 0 ? TimeAfter(tail, lastTime) : null;
    return first is { } start && last is { } end && end - start > LogSpan.TotalSeconds ? file.Path : null;
  }

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    using var stream = context.OpenFile();
    using var xml = XmlReader.Create(stream, TrackXmlReaders.Settings());
    var stack = new Stack<string>();
    var inPoint = false;
    double? latitude = null;
    double? longitude = null;
    long? utc = null;
    double? elevation = null;
    double? accuracy = null;
    var kind = LocationPointKind.Gps;
    var count = 0;
    while (xml.Read())
    {
      switch (xml.NodeType)
      {
        case XmlNodeType.Element:
          if (xml.LocalName is "trkpt" or "rtept" or "wpt")
          {
            (inPoint, utc, elevation, accuracy, kind) = (true, null, null, null, LocationPointKind.Gps);
            latitude = TrackXmlReaders.ParseDouble(xml.GetAttribute("lat"));
            longitude = TrackXmlReaders.ParseDouble(xml.GetAttribute("lon"));
            if (xml.IsEmptyElement)
            {
              inPoint = false;
              continue;
            }
          }

          if (!xml.IsEmptyElement)
          {
            stack.Push(xml.LocalName);
          }

          break;

        case XmlNodeType.Text or XmlNodeType.CDATA when inPoint && stack.Count > 0:
          var text = xml.Value.Trim();
          switch (stack.Peek())
          {
            case "time":
              utc ??= LocationJson.TryParseTime(text, out var seconds, out _) ? seconds : null;
              break;
            case "ele":
              elevation ??= TrackXmlReaders.ParseDouble(text);
              break;
            case "src":
              kind = LocationFiles.KindOf(text) is var source and not LocationPointKind.Unknown ? source : kind;
              break;
            case "hAcc" or "accuracy" or "horizontalAccuracy":
              accuracy ??= TrackXmlReaders.ParseDouble(text);
              break;
          }

          break;

        case XmlNodeType.EndElement:
          if (stack.Count > 0)
          {
            stack.Pop();
          }

          if (inPoint && xml.LocalName is "trkpt" or "rtept" or "wpt")
          {
            inPoint = false;
            if ((++count & 0xFFF) == 0)
            {
              context.Cancellation.ThrowIfCancellationRequested();
            }

            if (utc is { } time && latitude is { } lat && longitude is { } lon && !(lat == 0 && lon == 0)
                && LocationPoint.From(time, lat, lon, accuracy, elevation, kind) is { } located)
            {
              records.Point(string.Empty, located);
            }
          }

          break;
      }
    }
  }

  /// <summary>The time in the first <c>&lt;time&gt;</c> element at or after a position of the text.</summary>
  private static long? TimeAfter(string text, int from)
  {
    var open = text.IndexOf("<time>", from, StringComparison.Ordinal);
    if (open < 0)
    {
      return null;
    }

    var close = text.IndexOf("</time>", open, StringComparison.Ordinal);
    return close > open && LocationJson.TryParseTime(text[(open + 6)..close], out var utc, out _) ? utc : null;
  }

  [GeneratedRegex("<gpx[^>]*\\screator\\s*=\\s*\"([^\"]*)\"", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
  private static partial Regex Creator();
}

/// <summary>
/// A FIT recording that is a location log: longer than 12 hours. Only files of more than a megabyte can be (a
/// second-by-second recording of 12 hours is larger), so smaller FIT files are never opened to decide.
/// </summary>
internal sealed class FitLogReader : ILocationSourceReader
{
  /// <summary>The size under which a FIT file is taken to be a workout without opening it.</summary>
  public const long SmallestLog = 1_000_000;

  public LocationFormat Format => LocationFormat.FitLog;

  public string App => "FIT";

  public string? ItemOf(LocationFileCandidate file)
  {
    if (file.Extension != ".fit" || file.Size < SmallestLog)
    {
      return null;
    }

    try
    {
      using var stream = LocationFiles.OpenRead(file.Path);
      if (stream is null)
      {
        return null;
      }

      var points = FitReader.Read(stream).Points.Where(point => point.Utc is not null).Select(point => point.Utc!.Value).ToArray();
      return points.Length > 1 && points.Max() - points.Min() > GpxLogReader.LogSpan ? file.Path : null;
    }
    catch (Exception ex) when (ex is IOException or FormatException or InvalidDataException or EndOfStreamException or ArgumentException or OverflowException)
    {
      return null;
    }
  }

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    using var stream = context.OpenFile();
    foreach (var point in FitReader.Read(stream).Points)
    {
      if (point.Utc is { } utc && point.HasPosition
          && LocationPoint.From(LocationFiles.UnixSeconds(utc), point.Latitude!.Value, point.Longitude!.Value, null, point.Elevation, LocationPointKind.Gps) is { } located)
      {
        records.Point(string.Empty, located);
      }
    }
  }
}
