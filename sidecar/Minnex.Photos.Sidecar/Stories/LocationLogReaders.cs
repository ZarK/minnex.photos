using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// OwnTracks: the Recorder's month files (<c>YYYY-MM.rec</c>: a UTC time, a tab, the topic, a tab and the JSON
/// payload per line) and its JSON exports (<c>{"count": N, "locations": [...]}</c>, or an array of payloads).
/// Location payloads give a position (<c>lat</c>, <c>lon</c>), a time in seconds (<c>tst</c>), accuracy and
/// height in metres; <c>vel</c> is in km/h and is not kept.
/// </summary>
internal sealed partial class OwnTracksReader : ILocationSourceReader
{
  private static readonly IReadOnlySet<string> Arrays = new HashSet<string>(StringComparer.Ordinal) { "locations", "data" };

  public LocationFormat Format => LocationFormat.OwnTracks;

  public string App => "OwnTracks";

  public string? ItemOf(LocationFileCandidate file)
  {
    if (file.Extension == ".rec")
    {
      var first = file.Head?.Split('\n', 2)[0];
      return first is not null && RecLine().IsMatch(first) ? file.Path : null;
    }

    return file.Extension is ".json" or ".json.gz" && file.HeadContains("\"_type\"") && file.HeadContains("\"tst\"") ? file.Path : null;
  }

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    using var stream = context.OpenFile();
    if (context.Path.EndsWith(".rec", StringComparison.OrdinalIgnoreCase))
    {
      using var text = new StreamReader(stream, Encoding.UTF8);
      var number = 0;
      while (text.ReadLine() is { } line)
      {
        if ((++number & 0xFFF) == 0)
        {
          context.Cancellation.ThrowIfCancellationRequested();
        }

        var payload = line.LastIndexOf('\t');
        if (payload < 0 || !line.AsSpan(payload + 1).TrimStart().StartsWith("{"))
        {
          continue;
        }

        try
        {
          using var document = JsonDocument.Parse(line.AsMemory(payload + 1));
          Payload(document.RootElement, records);
        }
        catch (JsonException)
        {
          // A line cut short by a crash of the recorder: the others are read.
        }
      }

      return;
    }

    JsonArrayScanner.Scan(stream, Arrays, (string? arrayName, ref Utf8JsonReader reader) =>
    {
      using var document = JsonDocument.ParseValue(ref reader);
      Payload(document.RootElement, records);
    }, context.Cancellation);
  }

  private static void Payload(JsonElement payload, ILocationRecords records)
  {
    if (LocationJson.Text(payload, "_type") is { } type && type != "location")
    {
      return;
    }

    long utc;
    if (LocationJson.Number(payload, "tst") is { } seconds && seconds > 0)
    {
      utc = (long)Math.Floor(seconds);
    }
    else if (!LocationJson.TryTime(payload, "isotst", out utc, out _))
    {
      return;
    }

    if (LocationJson.Number(payload, "lat") is { } latitude && LocationJson.Number(payload, "lon") is { } longitude
        && !(latitude == 0 && longitude == 0)
        && LocationPoint.From(utc, latitude, longitude, LocationJson.Number(payload, "acc"), LocationJson.Number(payload, "alt"), LocationPointKind.Fused) is { } point)
    {
      records.Point(string.Empty, point);
    }
  }

  [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z\t", RegexOptions.CultureInvariant)]
  private static partial Regex RecLine();
}

/// <summary>
/// GPSLogger for Android's CSV log: a header of <c>time,lat,lon,elevation,accuracy,...,provider,...,time_offset,...</c>
/// with the delimiter the user chose (comma, semicolon or tab; decimals may use commas), <c>time</c> in UTC,
/// <c>time_offset</c> the same time with the phone's offset, units in metres.
/// </summary>
internal sealed class GpsLoggerCsvReader : ILocationSourceReader
{
  public LocationFormat Format => LocationFormat.GpsLoggerCsv;

  public string App => "GPSLogger";

  public string? ItemOf(LocationFileCandidate file)
  {
    if (file.Extension is not (".csv" or ".txt" or ".csv.gz"))
    {
      return null;
    }

    var header = file.Head?.Split('\n', 2)[0].TrimEnd('\r').TrimStart('﻿');
    if (header is null)
    {
      return null;
    }

    var columns = Split(header, Delimiter(header)).Select(column => column.Trim().ToLowerInvariant()).ToArray();
    return columns.Contains("time") && columns.Contains("lat") && columns.Contains("lon")
        && (columns.Contains("accuracy") || columns.Contains("provider") || columns.Contains("elevation") || columns.Contains("timestamp_ms"))
            ? file.Path
            : null;
  }

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    using var stream = context.OpenFile();
    using var text = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
    var header = text.ReadLine();
    if (header is null)
    {
      return;
    }

    var delimiter = Delimiter(header);
    var columns = Split(header.TrimStart('﻿'), delimiter).Select(column => column.Trim().ToLowerInvariant()).ToArray();
    int Column(string name) => Array.IndexOf(columns, name);
    var time = Column("time");
    var milliseconds = Column("timestamp_ms");
    var latitudeColumn = Column("lat");
    var longitudeColumn = Column("lon");
    var elevation = Column("elevation");
    var accuracy = Column("accuracy");
    var provider = Column("provider");
    var local = Column("time_offset");
    var decimalComma = delimiter != ',';
    var number = 0;
    while (text.ReadLine() is { } line)
    {
      if ((++number & 0xFFF) == 0)
      {
        context.Cancellation.ThrowIfCancellationRequested();
      }

      if (line.Length == 0)
      {
        continue;
      }

      var fields = Split(line, delimiter);
      string? Field(int index) => index >= 0 && index < fields.Count && fields[index].Length > 0 ? fields[index] : null;
      double? Real(int index) => Field(index) is { } value
          && double.TryParse(decimalComma ? value.Replace(',', '.') : value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
              ? parsed
              : null;
      long utc;
      if (LocationJson.TryParseTime(Field(time), out var parsedTime, out _))
      {
        utc = parsedTime;
      }
      else if (Real(milliseconds) is { } ms)
      {
        utc = (long)Math.Floor(ms / 1000);
      }
      else
      {
        continue;
      }

      if (Real(latitudeColumn) is not { } latitude || Real(longitudeColumn) is not { } longitude || (latitude == 0 && longitude == 0)
          || LocationPoint.From(utc, latitude, longitude, Real(accuracy), Real(elevation), Kind(Field(provider))) is not { } point)
      {
        continue;
      }

      if (LocationJson.TryParseTime(Field(local), out _, out var offset) && offset is { } minutes)
      {
        records.Offset(string.Empty, utc, minutes);
      }

      records.Point(string.Empty, point);
    }
  }

  private static LocationPointKind Kind(string? provider) => provider?.Trim().ToLowerInvariant() switch
  {
    null or "" => LocationPointKind.Unknown,
    "gps" => LocationPointKind.Gps,
    "network" => LocationPointKind.Wifi,
    _ => LocationPointKind.Fused,
  };

  /// <summary>The delimiter of a header: the most frequent of comma, semicolon and tab.</summary>
  private static char Delimiter(string header)
  {
    var candidates = new[] { ',', ';', '\t' };
    return candidates.OrderByDescending(candidate => header.Count(character => character == candidate)).First();
  }

  /// <summary>Splits a line on the delimiter, keeping quoted fields (which may hold the delimiter and doubled quotes) whole.</summary>
  private static List<string> Split(string line, char delimiter)
  {
    var fields = new List<string>();
    var field = new StringBuilder();
    var quoted = false;
    for (var index = 0; index < line.Length; index++)
    {
      var character = line[index];
      if (quoted)
      {
        if (character == '"')
        {
          if (index + 1 < line.Length && line[index + 1] == '"')
          {
            field.Append('"');
            index++;
          }
          else
          {
            quoted = false;
          }
        }
        else
        {
          field.Append(character);
        }
      }
      else if (character == '"')
      {
        quoted = true;
      }
      else if (character == delimiter)
      {
        fields.Add(field.ToString());
        field.Clear();
      }
      else if (character != '\r')
      {
        field.Append(character);
      }
    }

    fields.Add(field.ToString());
    return fields;
  }
}

/// <summary>
/// Point logs in GeoJSON: a FeatureCollection of Point features with a time in their properties (GPSLogger's
/// GeoJSON, other loggers), and Overland's batches (<c>{"locations": [Feature, ...]}</c>) whose visit features
/// (<c>action: visit</c>) become visits. Coordinates are longitude, latitude and height.
/// </summary>
internal sealed class GeoJsonLogReader : ILocationSourceReader
{
  private static readonly IReadOnlySet<string> Arrays = new HashSet<string>(StringComparer.Ordinal) { "features", "locations" };

  public LocationFormat Format => LocationFormat.GeoJson;

  public string App => "GeoJSON";

  public string? ItemOf(LocationFileCandidate file) =>
      file.Extension is ".geojson" or ".json" or ".geojson.gz" or ".json.gz"
      && file.HeadContains("\"Feature\"") && file.HeadContains("\"Point\"")
      && (file.HeadContains("\"timestamp\"") || file.HeadContains("\"time\"") || file.HeadContains("\"time_long\""))
          ? file.Path
          : null;

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    using var stream = context.OpenFile();
    var number = 0;
    JsonArrayScanner.Scan(stream, Arrays, (string? arrayName, ref Utf8JsonReader reader) =>
    {
      number++;
      using var document = JsonDocument.ParseValue(ref reader);
      Feature(document.RootElement, "f" + number.ToString(CultureInfo.InvariantCulture), records);
    }, context.Cancellation);
  }

  private static void Feature(JsonElement feature, string key, ILocationRecords records)
  {
    var geometry = LocationJson.Child(feature, "geometry");
    var properties = LocationJson.Child(feature, "properties");
    if (LocationJson.Text(geometry, "type") != "Point" || LocationJson.Child(geometry, "coordinates") is not { ValueKind: JsonValueKind.Array } coordinates
        || coordinates.GetArrayLength() < 2 || !coordinates[0].TryGetDouble(out var longitude) || !coordinates[1].TryGetDouble(out var latitude)
        || (latitude == 0 && longitude == 0))
    {
      return;
    }

    var device = LocationJson.Text(properties, "device_id") ?? string.Empty;
    var accuracy = LocationJson.Number(properties, "horizontal_accuracy") ?? LocationJson.Number(properties, "accuracy") ?? LocationJson.Number(properties, "acc");
    if (accuracy is < 0)
    {
      accuracy = null;
    }

    if (LocationJson.Text(properties, "action") == "visit")
    {
      if (LocationJson.TryTime(properties, "arrival_date", out var arrival, out var offset) && LocationJson.TryTime(properties, "departure_date", out var departure, out _)
          && departure >= arrival)
      {
        records.Visit(new LocationVisit(
            device,
            key,
            LocationFiles.FromUnixSeconds(arrival),
            LocationFiles.FromUnixSeconds(departure),
            new GeoPoint(latitude, longitude),
            accuracy is { } metres ? (int)Math.Round(metres) : null,
            OffsetMinutes: offset));
      }

      return;
    }

    long utc;
    int? stated = null;
    if (LocationJson.TryTime(properties, "timestamp", out var parsed, out var offsetOfTimestamp))
    {
      utc = parsed;
      stated = offsetOfTimestamp;
    }
    else if (LocationJson.TryTime(properties, "time", out parsed, out var offsetOfTime))
    {
      utc = parsed;
      stated = offsetOfTime;
    }
    else if (LocationJson.Milliseconds(properties, "time_long") is { } seconds)
    {
      utc = seconds;
    }
    else
    {
      return;
    }

    var altitude = LocationJson.Number(properties, "altitude") ?? (coordinates.GetArrayLength() > 2 && coordinates[2].TryGetDouble(out var height) ? height : null);
    var kind = LocationJson.Text(properties, "provider") is { } provider ? LocationFiles.KindOf(provider) : LocationPointKind.Fused;
    if (LocationPoint.From(utc, latitude, longitude, accuracy, altitude, kind) is { } point)
    {
      if (stated is { } minutes)
      {
        records.Offset(device, utc, minutes);
      }

      records.Point(device, point);
    }
  }
}
