using System.Globalization;
using System.Xml;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// Reads GPX and TCX exports as a stream, so a long recording never has to fit in memory as a document.
/// Element names are matched without their namespace: apps write GPX 1.0, 1.1 and their own extension
/// namespaces (a heart rate is any element named <c>hr</c>). Blank space before the XML declaration, which some
/// services write, is passed over.
/// </summary>
public static class TrackXmlReaders
{
  /// <summary>
  /// A GPX file: every <c>trkpt</c> and <c>rtept</c> with its time, position, height and heart rate, numbered by
  /// its track segment (waypoints are not route points); the first <c>name</c> and <c>type</c> of a track, a route or
  /// the file's metadata; the writing app.
  /// A type that names a sport (<see cref="WorkoutSports.FromName"/>) is the file's structured sport.
  /// </summary>
  public static ParsedTrack ReadGpx(Stream stream)
  {
    ArgumentNullException.ThrowIfNull(stream);
    using var reader = XmlReader.Create(WithoutLeadingSpace(stream), Settings());
    var points = new List<TrackPoint>();
    string? name = null;
    string? type = null;
    string? creator = null;
    var inPoint = false;
    var segment = 0;
    var segments = 0;
    DateTime? when = null;
    double? latitude = null;
    double? longitude = null;
    double? elevation = null;
    int? heartRate = null;
    var stack = new Stack<string>();

    while (reader.Read())
    {
      switch (reader.NodeType)
      {
        case XmlNodeType.Element:
        {
          var local = reader.LocalName;
          if (local == "gpx" && creator is null)
          {
            creator = NonEmpty(reader.GetAttribute("creator"));
          }

          if (local is "trkseg" or "rte")
          {
            segment = segments++;
          }

          if (local is "trkpt" or "rtept")
          {
            inPoint = true;
            when = null;
            elevation = null;
            heartRate = null;
            latitude = ParseDouble(reader.GetAttribute("lat"));
            longitude = ParseDouble(reader.GetAttribute("lon"));
            if (reader.IsEmptyElement)
            {
              points.Add(new TrackPoint(null, latitude, longitude, null, null, null, segment));
              inPoint = false;
              continue;
            }
          }

          if (!reader.IsEmptyElement)
          {
            stack.Push(local);
          }

          break;
        }
        case XmlNodeType.Text:
        case XmlNodeType.CDATA:
        {
          if (stack.Count == 0)
          {
            break;
          }

          var text = reader.Value.Trim();
          if (text.Length == 0)
          {
            break;
          }

          switch (stack.Peek())
          {
            // The track's (or route's, or the file's) own name and type; a waypoint's name ("Start") is no name of the workout.
            case "name" when OfTrack(stack):
              name ??= text;
              break;
            case "type" when OfTrack(stack):
              type ??= text;
              break;
            case "time" when inPoint:
              when ??= ParseTime(text);
              break;
            case "ele" when inPoint:
              elevation ??= ParseDouble(text);
              break;
            case "hr" when inPoint:
              heartRate ??= ParseDouble(text) is { } beats ? (int)beats : null;
              break;
          }

          break;
        }
        case XmlNodeType.EndElement:
        {
          if (stack.Count > 0)
          {
            stack.Pop();
          }

          if (reader.LocalName is "trkpt" or "rtept" && inPoint)
          {
            points.Add(new TrackPoint(when, latitude, longitude, elevation, heartRate, null, segment));
            inPoint = false;
          }

          break;
        }
      }
    }

    return new ParsedTrack(TrackFormat.Gpx, name, type, points, Creator: creator) { Sport = WorkoutSports.FromName(type) };
  }

  /// <summary>
  /// A TCX file: the first Activity's sport, id and laps (start, time, distance, energy, heart-rate average and
  /// maximum), its points (time, position, height, heart rate, recorded distance) and the device that recorded it
  /// (its name and unit id). The laps' heart-rate average is weighted by each lap's time; the maximum is the
  /// highest lap maximum.
  /// </summary>
  public static ParsedTrack ReadTcx(Stream stream)
  {
    ArgumentNullException.ThrowIfNull(stream);
    using var reader = XmlReader.Create(WithoutLeadingSpace(stream), Settings());
    var points = new List<TrackPoint>();
    string? sport = null;
    string? activityId = null;
    string? deviceName = null;
    string? unitId = null;
    DateTime? lapStart = null;
    var lapDistance = 0.0;
    var lapSeconds = 0.0;
    var lapCalories = 0.0;
    var weightedBeats = 0.0;
    var weightedSeconds = 0.0;
    int? lapMaximum = null;
    double? thisLapSeconds = null;
    double? thisLapAverage = null;
    var activities = 0;
    var inPoint = false;
    DateTime? when = null;
    double? latitude = null;
    double? longitude = null;
    double? elevation = null;
    int? heartRate = null;
    double? distance = null;
    var stack = new List<string>();

    while (reader.Read())
    {
      switch (reader.NodeType)
      {
        case XmlNodeType.Element:
        {
          var local = reader.LocalName;
          if (local == "Activity")
          {
            activities++;
            sport ??= NonEmpty(reader.GetAttribute("Sport"));
          }
          else if (local == "Lap" && activities == 1)
          {
            thisLapSeconds = null;
            thisLapAverage = null;
            if (lapStart is null && reader.GetAttribute("StartTime") is { } startText)
            {
              lapStart = ParseTime(startText);
            }
          }
          else if (local == "Trackpoint")
          {
            inPoint = true;
            when = null;
            latitude = null;
            longitude = null;
            elevation = null;
            heartRate = null;
            distance = null;
          }

          if (!reader.IsEmptyElement)
          {
            stack.Add(local);
          }

          break;
        }
        case XmlNodeType.Text:
        {
          if (stack.Count < 2 || activities > 1)
          {
            break;
          }

          var text = reader.Value.Trim();
          var current = stack[^1];
          var parent = stack[^2];
          if (inPoint)
          {
            switch (current)
            {
              case "Time" when parent == "Trackpoint":
                when = ParseTime(text);
                break;
              case "LatitudeDegrees":
                latitude = ParseDouble(text);
                break;
              case "LongitudeDegrees":
                longitude = ParseDouble(text);
                break;
              case "AltitudeMeters":
                elevation = ParseDouble(text);
                break;
              case "Value" when parent == "HeartRateBpm":
                heartRate ??= ParseDouble(text) is { } beats ? (int)beats : null;
                break;
              case "DistanceMeters" when parent == "Trackpoint":
                distance = ParseDouble(text);
                break;
            }
          }
          else if (parent == "Lap")
          {
            switch (current)
            {
              case "DistanceMeters" when ParseDouble(text) is { } lapMetres:
                lapDistance += lapMetres;
                break;
              case "TotalTimeSeconds" when ParseDouble(text) is { } seconds && seconds >= 0:
                lapSeconds += seconds;
                thisLapSeconds = seconds;
                break;
              case "Calories" when ParseDouble(text) is { } calories && calories >= 0:
                lapCalories += calories;
                break;
            }
          }
          else if (current == "Value" && stack.Count >= 3 && stack[^3] == "Lap")
          {
            if (parent == "AverageHeartRateBpm" && ParseDouble(text) is { } average && average > 0)
            {
              thisLapAverage = average;
            }
            else if (parent == "MaximumHeartRateBpm" && ParseDouble(text) is { } maximum && maximum > 0)
            {
              lapMaximum = Math.Max(lapMaximum ?? 0, (int)Math.Round(maximum));
            }
          }
          else if (current == "Id" && parent == "Activity")
          {
            activityId ??= NonEmpty(text);
          }
          else if (parent == "Creator" && stack.Count >= 3 && stack[^3] == "Activity")
          {
            if (current == "Name")
            {
              deviceName ??= NonEmpty(text);
            }
            else if (current == "UnitId")
            {
              unitId ??= NonEmpty(text);
            }
          }

          break;
        }
        case XmlNodeType.EndElement:
        {
          if (stack.Count > 0)
          {
            stack.RemoveAt(stack.Count - 1);
          }

          if (reader.LocalName == "Trackpoint" && inPoint)
          {
            if (activities == 1)
            {
              points.Add(new TrackPoint(when, latitude, longitude, elevation, heartRate, distance));
            }

            inPoint = false;
          }
          else if (reader.LocalName == "Lap" && activities == 1 && thisLapAverage is { } lapAverage && thisLapSeconds is > 0 and { } weight)
          {
            weightedBeats += lapAverage * weight;
            weightedSeconds += weight;
          }

          break;
        }
      }
    }

    int? heartRateAverage = weightedSeconds > 0 ? (int)Math.Round(weightedBeats / weightedSeconds) : null;
    var session = new TrackSessionTotals(
        lapStart,
        ElapsedSeconds: lapSeconds > 0 ? lapSeconds : null,
        AverageHeartRate: heartRateAverage,
        MaximumHeartRate: lapMaximum,
        EnergyKcal: lapCalories > 0 ? lapCalories : null);
    var device = unitId is not null && unitId != "0" ? $"tcx:{deviceName}:{unitId}" : null;

    // The activity's id is its start time: written in one form, so copies that write it differently are one recording.
    var recording = ParseTime(activityId) is { } idTime ? idTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) : activityId;
    return new ParsedTrack(TrackFormat.Tcx, null, sport, points, StatedStartUtc: lapStart, LapDistance: lapDistance, Session: session, Creator: deviceName)
    {
      Sport = WorkoutSports.FromName(sport),
      Identity = new TrackIdentity([], device, device is not null ? recording : null),
    };
  }

  /// <summary>Whether the element on top of the stack belongs to a track, a route or the file's metadata.</summary>
  private static bool OfTrack(Stack<string> stack)
  {
    using var elements = stack.GetEnumerator();
    return elements.MoveNext() && elements.MoveNext() && elements.Current is "trk" or "rte" or "metadata";
  }

  /// <summary>An ISO 8601 time; a time without a zone designator is UTC.</summary>
  public static DateTime? ParseTime(string? text)
  {
    if (string.IsNullOrWhiteSpace(text))
    {
      return null;
    }

    var trimmed = text.Trim();
    if (DateTimeOffset.TryParse(
            trimmed,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed))
    {
      return parsed.UtcDateTime;
    }

    return trimmed.Length >= 19
        && DateTime.TryParseExact(trimmed[..19], "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var head)
        ? head
        : null;
  }

  internal static double? ParseDouble(string? text) =>
      double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? value : null;

  private static string? NonEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

  internal static XmlReaderSettings Settings() => new()
  {
    DtdProcessing = DtdProcessing.Ignore,
    XmlResolver = null,
    IgnoreComments = true,
    IgnoreProcessingInstructions = true,
    IgnoreWhitespace = true,
  };

  /// <summary>
  /// The stream from its first byte that is not blank space: an XML declaration must open a document, but some
  /// exports write line breaks or spaces before it. A byte order mark before the blank space is passed over too.
  /// </summary>
  internal static Stream WithoutLeadingSpace(Stream stream)
  {
    Span<byte> bom = [0xEF, 0xBB, 0xBF];
    var matched = 0;
    int next;
    while ((next = stream.ReadByte()) >= 0)
    {
      if (matched < bom.Length && next == bom[matched])
      {
        matched++;
        continue;
      }

      if (next is ' ' or '\t' or '\r' or '\n')
      {
        matched = bom.Length;
        continue;
      }

      break;
    }

    return next < 0 ? Stream.Null : new PrefixedStream((byte)next, stream);
  }

  /// <summary>A stream that gives one byte already read before the rest of another stream.</summary>
  private sealed class PrefixedStream(byte first, Stream rest) : Stream
  {
    private bool firstGiven;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
      get => throw new NotSupportedException();
      set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
      if (buffer.Length == 0)
      {
        return 0;
      }

      if (!firstGiven)
      {
        firstGiven = true;
        buffer[0] = first;
        return 1;
      }

      return rest.Read(buffer);
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
  }
}
