using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>Values the Arc apps write: dates, positions and activity types.</summary>
internal static class ArcValues
{
  /// <summary>Seconds from 1970 to 2001-01-01, Apple's reference date.</summary>
  public const long AppleEpoch = 978_307_200;

  /// <summary>
  /// A date as the Arc apps write it: an ISO text, or a number of seconds, since 2001-01-01 when it is below
  /// 978,307,200 (Apple's reference date), else since 1970.
  /// </summary>
  public static bool TryDate(JsonElement element, string name, out long utc, out int? offset)
  {
    offset = null;
    if (LocationJson.TryTime(element, name, out utc, out offset))
    {
      return true;
    }

    if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var seconds)
        && double.IsFinite(seconds))
    {
      utc = (long)Math.Floor(seconds < AppleEpoch ? seconds + AppleEpoch : seconds);
      return true;
    }

    return false;
  }

  /// <summary>The mode of an Arc activity type: LocoKit 2's numbers, or LocoKit 1's names.</summary>
  public static string? Mode(JsonElement element, string name)
  {
    if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
    {
      return null;
    }

    if (value.ValueKind == JsonValueKind.String)
    {
      return LocationFiles.ModeOf(value.GetString());
    }

    return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var code) ? code switch
    {
      1 => "still",
      2 => "walking",
      3 => "running",
      4 => "cycling",
      5 or 25 or 26 or 34 => "driving",
      6 or 35 => "flying",
      20 => "train",
      21 or 27 => "bus",
      22 or 28 => "motorcycle",
      23 => "boat",
      24 => "tram",
      29 => "subway",
      30 or 31 or 32 or 33 => "cable_car",
      61 => "walking",
      _ => null,
    } : null;
  }

  public static string? SourceMode(JsonElement element, string name) =>
      element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
          ? value.ValueKind switch
          {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
          }
          : null;

  public static bool Flag(JsonElement element, string name) =>
      element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

  /// <summary>One sample: position, time, accuracy and height, and the offset from UTC the phone had.</summary>
  public static void Sample(JsonElement sample, JsonElement location, string device, ILocationRecords records)
  {
    if (Flag(sample, "disabled")
        || !TryDate(sample, "date", out var utc, out _)
        || LocationJson.Number(location, "latitude") is not { } latitude
        || LocationJson.Number(location, "longitude") is not { } longitude
        || (latitude == 0 && longitude == 0))
    {
      return;
    }

    var accuracy = LocationJson.Number(location, "horizontalAccuracy");
    if (LocationPoint.From(utc, latitude, longitude, accuracy is < 0 ? null : accuracy, LocationJson.Number(location, "altitude"), LocationPointKind.Fused) is not { } point)
    {
      return;
    }

    if (LocationJson.Number(sample, "secondsFromGMT") is { } seconds)
    {
      records.Offset(device, utc, (int)Math.Round(seconds / 60));
    }

    records.Point(device, point);
  }
}

/// <summary>
/// An Arc Editor (LocoKit 2) export folder: <c>metadata.json</c> (schema version, export mode), places bucketed in
/// <c>places/*.json</c>, timeline items by month in <c>items/YYYY-MM.json[.gz]</c> (visits and trips) and samples by
/// ISO week in <c>samples/YYYY-Www.json[.gz]</c>. The export is read as one source from its metadata file; its other
/// files are read with it and are no items of their own.
/// </summary>
internal sealed class ArcExportReader : ILocationSourceReader
{
  private const string Metadata = "metadata.json";
  private static readonly string[] Parts = ["items", "samples", "places"];
  private static readonly IReadOnlySet<string> NoArrays = new HashSet<string>(StringComparer.Ordinal);
  private static readonly ConcurrentDictionary<string, bool> Exports = new(StringComparer.Ordinal);

  public LocationFormat Format => LocationFormat.ArcExport;

  public string App => "Arc";

  public string? ItemOf(LocationFileCandidate file)
  {
    if (string.Equals(file.Name, Metadata, StringComparison.OrdinalIgnoreCase))
    {
      return IsExport(file.Path) ? file.Path : null;
    }

    if (file.Extension is not (".json" or ".json.gz") || !Parts.Contains(file.FolderName, StringComparer.OrdinalIgnoreCase))
    {
      return null;
    }

    var metadata = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(file.Path))!, Metadata);
    return IsExport(metadata) ? metadata : null;
  }

  private static bool IsExport(string metadataPath) => Exports.GetOrAdd(metadataPath, static path =>
      LocationFiles.ReadHead(path, 4_096) is { } head && head.Contains("\"schemaVersion\"", StringComparison.Ordinal)
      && (head.Contains("\"exportMode\"", StringComparison.Ordinal) || head.Contains("\"exportType\"", StringComparison.Ordinal)));

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    // The metadata file's bytes are the export's identity (it names the export and its session).
    using (var metadata = context.OpenFile())
    {
      metadata.CopyTo(Stream.Null);
    }

    var root = Path.GetDirectoryName(context.Path)!;
    var places = new Dictionary<string, (string? Name, int? SecondsFromGmt)>(StringComparer.OrdinalIgnoreCase);
    foreach (var file in Files(root, "places"))
    {
      Each(context, file, place =>
      {
        if (LocationJson.Text(place, "id") is { } id)
        {
          places[id] = (LocationJson.Text(place, "name"), LocationJson.Number(place, "secondsFromGMT") is { } seconds ? (int)seconds : null);
        }
      });
    }

    foreach (var file in Files(root, "items"))
    {
      Each(context, file, item => Item(item, places, records));
    }

    foreach (var file in Files(root, "samples"))
    {
      Each(context, file, sample => ArcValues.Sample(sample, sample, string.Empty, records));
    }
  }

  private static IEnumerable<string> Files(string root, string part)
  {
    var folder = Path.Combine(root, part);
    return Directory.Exists(folder)
        ? Directory.EnumerateFiles(folder).Where(path => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".json.gz", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal)
        : [];
  }

  /// <summary>Each object of a file's top-level array.</summary>
  private static void Each(LocationReadContext context, string path, Action<JsonElement> handle)
  {
    using var stream = context.Open(path);
    if (stream is null)
    {
      return;
    }

    JsonArrayScanner.Scan(stream, NoArrays, (string? arrayName, ref Utf8JsonReader reader) =>
    {
      using var document = JsonDocument.ParseValue(ref reader);
      handle(document.RootElement);
    }, context.Cancellation);
  }

  private static void Item(JsonElement item, Dictionary<string, (string? Name, int? SecondsFromGmt)> places, ILocationRecords records)
  {
    var itemBase = LocationJson.Child(item, "base");
    if (ArcValues.Flag(itemBase, "deleted") || ArcValues.Flag(itemBase, "disabled") || LocationJson.Text(itemBase, "id") is not { } id
        || !ArcValues.TryDate(itemBase, "startDate", out var start, out _) || !ArcValues.TryDate(itemBase, "endDate", out var end, out _) || end < start)
    {
      return;
    }

    if (LocationJson.Child(item, "visit") is { ValueKind: JsonValueKind.Object } visit)
    {
      if (LocationJson.Number(visit, "latitude") is not { } latitude || LocationJson.Number(visit, "longitude") is not { } longitude || (latitude == 0 && longitude == 0))
      {
        return;
      }

      var placeId = LocationJson.Text(visit, "placeId");
      var place = placeId is not null && places.TryGetValue(placeId, out var known) ? known : (null, null);
      var title = LocationJson.Text(visit, "customTitle");
      var radius = LocationJson.Number(visit, "radiusMean") is { } mean && mean >= 0 ? (int)Math.Round(mean) : (int?)null;
      records.Visit(new LocationVisit(
          string.Empty,
          "item:" + id,
          LocationFiles.FromUnixSeconds(start),
          LocationFiles.FromUnixSeconds(end),
          new GeoPoint(latitude, longitude),
          radius,
          Name: title ?? place.Name,
          OffsetMinutes: place.SecondsFromGmt is { } seconds ? seconds / 60 : null,
          RadiusMetres: radius,
          PlaceKey: placeId is null ? null : "arc:" + placeId,
          UserConfirmed: title is not null || ArcValues.Flag(visit, "confirmedPlace")));
      return;
    }

    if (LocationJson.Child(item, "trip") is { ValueKind: JsonValueKind.Object } trip)
    {
      var mode = ArcValues.Mode(trip, "confirmedActivityType") ?? ArcValues.Mode(trip, "classifiedActivityType");
      records.Move(new LocationMove(
          string.Empty,
          "item:" + id,
          LocationFiles.FromUnixSeconds(start),
          LocationFiles.FromUnixSeconds(end),
          mode,
          ArcValues.SourceMode(trip, "confirmedActivityType") ?? ArcValues.SourceMode(trip, "classifiedActivityType"),
          LocationJson.Number(trip, "distance") is { } metres && metres >= 0 ? (int)Math.Round(metres) : null));
    }
  }
}

/// <summary>
/// The daily and monthly JSON exports of Arc Timeline (LocoKit 1): <c>{"timelineItems": [...]}</c>, each item a
/// visit (a centre and radius, the place's name) or a path (an activity type and distance) with its samples.
/// </summary>
internal sealed class ArcTimelineReader : ILocationSourceReader
{
  private static readonly IReadOnlySet<string> Arrays = new HashSet<string>(StringComparer.Ordinal) { "timelineItems" };

  public LocationFormat Format => LocationFormat.ArcTimeline;

  public string App => "Arc";

  public string? ItemOf(LocationFileCandidate file) =>
      file.Extension is ".json" or ".json.gz" && file.TrimmedHead.StartsWith('{') && file.HeadContains("\"timelineItems\"") ? file.Path : null;

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    using var stream = context.OpenFile();
    JsonArrayScanner.Scan(stream, Arrays, (string? arrayName, ref Utf8JsonReader reader) =>
    {
      using var document = JsonDocument.ParseValue(ref reader);
      Item(document.RootElement, records);
    }, context.Cancellation);
  }

  private static void Item(JsonElement item, ILocationRecords records)
  {
    if (LocationJson.Child(item, "samples") is { ValueKind: JsonValueKind.Array } samples)
    {
      foreach (var sample in samples.EnumerateArray())
      {
        ArcValues.Sample(sample, LocationJson.Child(sample, "location"), string.Empty, records);
      }
    }

    if (ArcValues.Flag(item, "deleted") || (LocationJson.Text(item, "itemId") ?? LocationJson.Text(item, "id")) is not { } id
        || !ArcValues.TryDate(item, "startDate", out var start, out var offset) || !ArcValues.TryDate(item, "endDate", out var end, out _) || end < start)
    {
      return;
    }

    var visit = item.TryGetProperty("isVisit", out var isVisit) ? isVisit.ValueKind == JsonValueKind.True : LocationJson.Child(item, "center").ValueKind == JsonValueKind.Object;
    if (visit)
    {
      var place = LocationJson.Child(item, "place");
      var center = LocationJson.Child(item, "center");
      if (center.ValueKind != JsonValueKind.Object)
      {
        center = LocationJson.Child(place, "center");
      }

      if (LocationJson.Number(center, "latitude") is not { } latitude || LocationJson.Number(center, "longitude") is not { } longitude || (latitude == 0 && longitude == 0))
      {
        return;
      }

      var radius = LocationJson.Number(LocationJson.Child(item, "radius"), "mean") is { } mean && mean >= 0 ? (int)Math.Round(mean) : (int?)null;
      var manual = LocationJson.Text(item, "manualPlace") is not null || ArcValues.Flag(item, "manualPlace");
      records.Visit(new LocationVisit(
          string.Empty,
          "item:" + id,
          LocationFiles.FromUnixSeconds(start),
          LocationFiles.FromUnixSeconds(end),
          new GeoPoint(latitude, longitude),
          radius,
          Name: LocationJson.Text(place, "name"),
          OffsetMinutes: offset,
          RadiusMetres: radius,
          PlaceKey: (LocationJson.Text(place, "placeId") ?? LocationJson.Text(place, "id")) is { } placeId ? "arc:" + placeId : null,
          UserConfirmed: manual));
      return;
    }

    var mode = ArcValues.Mode(item, "manualActivityType") ?? ArcValues.Mode(item, "activityType");
    records.Move(new LocationMove(
        string.Empty,
        "item:" + id,
        LocationFiles.FromUnixSeconds(start),
        LocationFiles.FromUnixSeconds(end),
        mode,
        ArcValues.SourceMode(item, "manualActivityType") ?? ArcValues.SourceMode(item, "activityType"),
        LocationJson.Number(item, "distance") is { } metres && metres >= 0 ? (int)Math.Round(metres) : null));
  }
}
