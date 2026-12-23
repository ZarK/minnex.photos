using System.Globalization;
using System.Xml;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// Reads Suunto's <c>.sml</c> move logs (Moveslink): the header (local start, activity, duration, distance, ascent,
/// descent, energy, heart-rate average and maximum), the device (name and serial number) and the samples (seconds
/// from the start, the UTC time, position, height, heart rate, distance). The log keeps its own units: positions in
/// radians, heart rate in beats per second, energy in joules. A sample's UTC time beside the header's local start
/// gives the workout's UTC offset; a log without UTC times keeps local times, converted with the import's zone.
/// </summary>
public static class SuuntoLogReader
{
  private const double JoulesPerKilocalorie = 4_184;

  public static ParsedTrack Read(Stream stream)
  {
    ArgumentNullException.ThrowIfNull(stream);
    using var reader = XmlReader.Create(TrackXmlReaders.WithoutLeadingSpace(stream), TrackXmlReaders.Settings());
    var samples = new List<Sample>();
    var header = new Dictionary<string, string>(StringComparer.Ordinal);
    string? deviceName = null;
    string? serial = null;
    Sample? sample = null;
    var stack = new List<string>();
    while (reader.Read())
    {
      switch (reader.NodeType)
      {
        case XmlNodeType.Element:
          if (reader.LocalName == "Sample")
          {
            sample = new Sample();
          }

          if (!reader.IsEmptyElement)
          {
            stack.Add(reader.LocalName);
          }

          break;
        case XmlNodeType.Text:
        {
          if (stack.Count < 2)
          {
            break;
          }

          var text = reader.Value.Trim();
          var current = stack[^1];
          var parent = stack[^2];
          if (sample is not null && parent == "Sample")
          {
            sample.Set(current, text);
          }
          else if (stack.Contains("Header"))
          {
            // Header fields by their path below the header: DateTime, Activity, HR/Avg.
            var at = stack.IndexOf("Header");
            header.TryAdd(string.Join('/', stack.Skip(at + 1)), text);
          }
          else if (parent == "Device" && current == "Name")
          {
            deviceName ??= text;
          }
          else if (parent == "Device" && current == "SerialNumber")
          {
            serial ??= text;
          }

          break;
        }
        case XmlNodeType.EndElement:
          if (stack.Count > 0)
          {
            stack.RemoveAt(stack.Count - 1);
          }

          if (reader.LocalName == "Sample" && sample is not null)
          {
            samples.Add(sample);
            sample = null;
          }

          break;
      }
    }

    double? HeaderNumber(string path) => header.TryGetValue(path, out var text) ? TrackXmlReaders.ParseDouble(text) : null;
    var localStart = header.TryGetValue("DateTime", out var dateText)
        && DateTime.TryParse(dateText, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsedStart)
        ? DateTime.SpecifyKind(parsedStart, DateTimeKind.Unspecified)
        : (DateTime?)null;

    // The first sample with both its seconds from the start and a UTC time ties the log's clock to UTC.
    int? offset = null;
    DateTime? utcStart = null;
    if (localStart is { } local && samples.FirstOrDefault(item => item.Utc is not null && item.Time is not null) is { } anchor)
    {
      utcStart = anchor.Utc!.Value.AddSeconds(-anchor.Time!.Value);
      var minutes = (local - DateTime.SpecifyKind(utcStart.Value, DateTimeKind.Unspecified)).TotalMinutes;
      if (Math.Abs(minutes) <= 14 * 60)
      {
        offset = (int)(Math.Round(minutes / 15) * 15);
      }
      else
      {
        utcStart = null;
      }
    }

    // A sample without a UTC time counts its seconds from the start: the UTC start the samples give when they tie
    // the clock to UTC, else the local start, which the import converts with its zone.
    var localClock = offset is null;
    var clockStart = offset is not null ? utcStart : localStart;
    var points = new List<TrackPoint>(samples.Count);
    foreach (var item in samples)
    {
      var time = item.Utc ?? (clockStart is { } start && item.Time is { } seconds
          ? DateTime.SpecifyKind(start.AddSeconds(seconds), DateTimeKind.Utc)
          : null);
      if (time is null && item.Latitude is null && item.HeartRate is null)
      {
        continue;
      }

      points.Add(new TrackPoint(time, item.Latitude, item.Longitude, item.Altitude, item.HeartRate, item.Distance));
    }

    var energy = HeaderNumber("Energy") is { } joules && joules > 0 ? joules / JoulesPerKilocalorie : (double?)null;
    var average = HeaderNumber("HR/Avg") is { } averageHertz && averageHertz > 0 ? (int?)Math.Round(averageHertz * 60) : null;
    var maximum = HeaderNumber("HR/Max") is { } maximumHertz && maximumHertz > 0 ? (int?)Math.Round(maximumHertz * 60) : null;
    var activity = header.GetValueOrDefault("Activity");
    DateTime? statedStart = localStart is { } begin ? DateTime.SpecifyKind(offset is { } minutesAhead ? begin.AddMinutes(-minutesAhead) : begin, DateTimeKind.Utc) : null;
    var device = serial is not null ? $"suunto:{serial}" : null;
    var recording = localStart?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
    return new ParsedTrack(
        TrackFormat.SuuntoLog,
        null,
        activity,
        points,
        StatedStartUtc: statedStart,
        Session: new TrackSessionTotals(
            statedStart,
            HeaderNumber("Distance"),
            HeaderNumber("Duration"),
            HeaderNumber("Ascent"),
            average is > 20 and < 260 ? average : null,
            maximum is > 20 and < 260 ? maximum : null,
            energy is > 0 and < 50_000 ? energy : null,
            HeaderNumber("Descent")),
        Creator: deviceName is null ? "Suunto" : $"Suunto {deviceName}")
    {
      Sport = WorkoutSports.FromName(activity),
      LocalClock = localClock,
      Identity = new TrackIdentity(device is not null && recording is not null ? [$"{device}:{recording}"] : [], device, recording, offset),
    };
  }

  /// <summary>One sample of the log, in its own units converted to degrees, beats per minute and metres.</summary>
  private sealed class Sample
  {
    public double? Time { get; private set; }

    public DateTime? Utc { get; private set; }

    public double? Latitude { get; private set; }

    public double? Longitude { get; private set; }

    public double? Altitude { get; private set; }

    public int? HeartRate { get; private set; }

    public double? Distance { get; private set; }

    public void Set(string name, string text)
    {
      switch (name)
      {
        case "Time":
          Time = TrackXmlReaders.ParseDouble(text);
          break;
        case "UTC":
          Utc = TrackXmlReaders.ParseTime(text);
          break;
        case "Latitude" when TrackXmlReaders.ParseDouble(text) is { } radians:
          Latitude = radians * 180 / Math.PI;
          break;
        case "Longitude" when TrackXmlReaders.ParseDouble(text) is { } radians:
          Longitude = radians * 180 / Math.PI;
          break;
        case "Altitude":
          Altitude = TrackXmlReaders.ParseDouble(text);
          break;
        case "GPSAltitude":
          Altitude ??= TrackXmlReaders.ParseDouble(text);
          break;
        case "HR" when TrackXmlReaders.ParseDouble(text) is { } hertz && hertz > 0:
          HeartRate = (int)Math.Round(hertz * 60);
          break;
        case "Distance":
          Distance = TrackXmlReaders.ParseDouble(text);
          break;
      }
    }
  }
}
