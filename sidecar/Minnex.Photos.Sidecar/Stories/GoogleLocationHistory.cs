using System.Globalization;
using System.Text.Json;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// Google's location history in its three generations, told apart by what the file holds (the folder and file
/// names are translated and often renamed): Takeout's raw records (<c>{"locations": [...]}</c> with
/// <c>latitudeE7</c>), its Semantic Location History months (<c>timelineObjects</c>), the timeline a phone
/// exports (Android: <c>semanticSegments</c> and <c>rawSignals</c>; iOS: a top-level array of entries with
/// <c>startTime</c>), and Takeout's timeline edits (<c>timelineEdits</c>). Every file is read as a stream.
/// </summary>
internal static class GoogleLocationHistory
{
  public const string App = "Google Maps Timeline";

  public static bool IsJson(LocationFileCandidate file) => file.Extension is ".json" or ".json.gz";

  /// <summary>A place's kind as the timeline names it: TYPE_HOME, HOME and Home all read as "home"; unknown is none.</summary>
  public static string? SemanticType(string? semanticType)
  {
    if (string.IsNullOrWhiteSpace(semanticType))
    {
      return null;
    }

    var kind = semanticType.Trim();
    kind = kind.StartsWith("TYPE_", StringComparison.OrdinalIgnoreCase) ? kind[5..] : kind;
    kind = kind.ToLowerInvariant();
    return kind is "unknown" or "" ? null : kind;
  }

  /// <summary>Labels the user gave the place in Google Maps: home, work, a named (aliased) place.</summary>
  public static bool UserLabel(string? semanticType) => SemanticType(semanticType) is "home" or "work" or "aliased_location";

  /// <summary>A position in 1e-7 degrees of an element (<c>latitudeE7</c>/<c>longitudeE7</c> or <c>latE7</c>/<c>lngE7</c>).</summary>
  public static GeoPoint? PositionE7(JsonElement element, string latitude = "latitudeE7", string longitude = "longitudeE7")
  {
    if (LocationJson.E7(Whole(element, latitude), latitude: true) is not { } lat || LocationJson.E7(Whole(element, longitude), latitude: false) is not { } lon
        || (lat == 0 && lon == 0))
    {
      return null;
    }

    return new GeoPoint(lat, lon);
  }

  public static long? Whole(JsonElement element, string name) =>
      LocationJson.Number(element, name) is { } value && Math.Abs(value) < 9e15 ? (long)Math.Round(value) : null;

  /// <summary>A time of a timeline element: an ISO text in <c>name</c>, or milliseconds since 1970 in <c>nameMs</c>.</summary>
  public static bool TryTime(JsonElement element, string name, out long utc, out int? offset)
  {
    if (LocationJson.TryTime(element, name, out utc, out offset))
    {
      return true;
    }

    offset = null;
    if (LocationJson.Milliseconds(element, name + "Ms") is { } seconds)
    {
      utc = seconds;
      return true;
    }

    return false;
  }

  /// <summary>
  /// Path points without times (a waypoint path) placed in time along the move by their distance from its start,
  /// so the move's path can be drawn; they never join the timeline itself.
  /// </summary>
  public static IReadOnlyList<LocationPoint> SpreadInTime(IReadOnlyList<GeoPoint> positions, long startUtc, long endUtc)
  {
    if (positions.Count == 0)
    {
      return [];
    }

    var along = new double[positions.Count];
    for (var index = 1; index < positions.Count; index++)
    {
      along[index] = along[index - 1] + GeoMath.Metres(positions[index - 1], positions[index]);
    }

    var total = along[^1];
    var span = Math.Max(0, endUtc - startUtc);
    var points = new List<LocationPoint>(positions.Count);
    for (var index = 0; index < positions.Count; index++)
    {
      var fraction = total > 0 ? along[index] / total : positions.Count == 1 ? 0 : index / (double)(positions.Count - 1);
      var utc = startUtc + (long)Math.Round(span * fraction);
      if (LocationPoint.From(utc, positions[index].Latitude, positions[index].Longitude, null, null, LocationPointKind.Path) is { } point)
      {
        points.Add(point);
      }
    }

    return points;
  }

  /// <summary>The whole metres of a distance written as a number or a text.</summary>
  public static int? Metres(JsonElement element, string name) =>
      LocationJson.Number(element, name) is { } metres && metres >= 0 && metres < 1e9 ? (int)Math.Round(metres) : null;

  /// <summary>Accuracy in whole metres from the decimals of a position written as text, as visit timelines are measured.</summary>
  public static int AccuracyOfText(string latLng, GeoPoint position)
  {
    var parts = latLng.Replace("geo:", string.Empty, StringComparison.OrdinalIgnoreCase).Replace("°", string.Empty, StringComparison.Ordinal)
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    return parts.Length == 2 ? TrackCsvReaders.AccuracyFromDecimals(parts[0], parts[1], position.Latitude) : 0;
  }
}

/// <summary>Takeout's raw location records: <c>Records.json</c>, or the older <c>Location History.json</c>, of every device of the account.</summary>
internal sealed class GoogleRecordsReader : ILocationSourceReader
{
  private static readonly IReadOnlySet<string> Arrays = new HashSet<string>(StringComparer.Ordinal) { "locations" };

  public LocationFormat Format => LocationFormat.GoogleRecords;

  public string App => GoogleLocationHistory.App;

  public string? ItemOf(LocationFileCandidate file) =>
      GoogleLocationHistory.IsJson(file) && file.TrimmedHead.StartsWith('{') && file.HeadContains("\"locations\"")
      && (file.HeadContains("\"latitudeE7\"") || file.HeadContains("\"timestampMs\"")) && !file.HeadContains("\"Feature\"")
          ? file.Path
          : null;

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    using var stream = context.OpenFile();
    JsonArrayScanner.Scan(stream, Arrays, (string? arrayName, ref Utf8JsonReader reader) => Record(ref reader, records), context.Cancellation);
  }

  /// <summary>
  /// One record, token by token: its position (a value past the E7 range is the 32-bit wrap), its time
  /// (<c>timestamp</c>, or <c>timestampMs</c> before 2022), accuracy, altitude, source and device; nested values
  /// (activities, Wi-Fi scans) are passed over unread.
  /// </summary>
  private static void Record(ref Utf8JsonReader reader, ILocationRecords records)
  {
    var depth = reader.CurrentDepth;
    long? latitude = null;
    long? longitude = null;
    long? utc = null;
    long? accuracy = null;
    long? altitude = null;
    var kind = LocationPointKind.Unknown;
    var device = string.Empty;
    while (reader.Read())
    {
      if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == depth)
      {
        break;
      }

      if (reader.TokenType != JsonTokenType.PropertyName)
      {
        continue;
      }

      if (reader.ValueTextEquals("latitudeE7"u8))
      {
        reader.Read();
        latitude = LocationJson.Integer(ref reader);
      }
      else if (reader.ValueTextEquals("longitudeE7"u8))
      {
        reader.Read();
        longitude = LocationJson.Integer(ref reader);
      }
      else if (reader.ValueTextEquals("timestamp"u8))
      {
        reader.Read();
        if (reader.TokenType == JsonTokenType.String && LocationJson.TryParseTime(reader.ValueSpan, out var seconds, out _))
        {
          utc = seconds;
        }
      }
      else if (reader.ValueTextEquals("timestampMs"u8))
      {
        reader.Read();
        if (utc is null && LocationJson.Integer(ref reader) is { } milliseconds)
        {
          utc = (long)Math.Floor(milliseconds / 1000.0);
        }
      }
      else if (reader.ValueTextEquals("accuracy"u8))
      {
        reader.Read();
        accuracy = LocationJson.Integer(ref reader);
      }
      else if (reader.ValueTextEquals("altitude"u8))
      {
        reader.Read();
        altitude = LocationJson.Integer(ref reader);
      }
      else if (reader.ValueTextEquals("source"u8))
      {
        reader.Read();
        kind = reader.TokenType == JsonTokenType.String ? LocationFiles.KindOf(reader.GetString()) : LocationPointKind.Unknown;
      }
      else if (reader.ValueTextEquals("deviceTag"u8))
      {
        reader.Read();
        device = LocationJson.Integer(ref reader) is { } tag ? tag.ToString(CultureInfo.InvariantCulture) : string.Empty;
      }
      else
      {
        reader.Read();
        reader.TrySkip();
      }
    }

    if (utc is { } time && LocationJson.E7(latitude, latitude: true) is { } lat && LocationJson.E7(longitude, latitude: false) is { } lon && !(lat == 0 && lon == 0)
        && LocationPoint.From(time, lat, lon, accuracy, altitude, kind) is { } point)
    {
      records.Point(device, point);
    }
  }
}

/// <summary>
/// A month of Takeout's Semantic Location History (<c>2019_JANUARY.json</c>): place visits (with the visits inside
/// them) and activity segments, whose timed raw path points join the timeline and whose waypoints draw the move.
/// </summary>
internal sealed class GoogleSemanticReader : ILocationSourceReader
{
  private static readonly IReadOnlySet<string> Arrays = new HashSet<string>(StringComparer.Ordinal) { "timelineObjects" };

  public LocationFormat Format => LocationFormat.GoogleSemantic;

  public string App => GoogleLocationHistory.App;

  public string? ItemOf(LocationFileCandidate file) =>
      GoogleLocationHistory.IsJson(file) && file.TrimmedHead.StartsWith('{') && file.HeadContains("\"timelineObjects\"") ? file.Path : null;

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    using var stream = context.OpenFile();
    var number = 0;
    JsonArrayScanner.Scan(stream, Arrays, (string? arrayName, ref Utf8JsonReader reader) =>
    {
      number++;
      using var entry = JsonDocument.ParseValue(ref reader);
      var key = "e" + number.ToString(CultureInfo.InvariantCulture);
      if (entry.RootElement.TryGetProperty("placeVisit", out var visit) && visit.ValueKind == JsonValueKind.Object)
      {
        PlaceVisit(visit, key, records);
      }
      else if (entry.RootElement.TryGetProperty("activitySegment", out var segment) && segment.ValueKind == JsonValueKind.Object)
      {
        ActivitySegment(segment, key, records);
      }
    }, context.Cancellation);
  }

  private static void PlaceVisit(JsonElement visit, string key, ILocationRecords records)
  {
    var duration = LocationJson.Child(visit, "duration");
    if (!GoogleLocationHistory.TryTime(duration, "startTimestamp", out var arrival, out _) || !GoogleLocationHistory.TryTime(duration, "endTimestamp", out var departure, out _)
        || departure < arrival)
    {
      return;
    }

    var location = LocationJson.Child(visit, "location");
    var position = GoogleLocationHistory.PositionE7(location)
        ?? GoogleLocationHistory.PositionE7(visit, "centerLatE7", "centerLngE7")
        ?? (LocationJson.Child(visit, "otherCandidateLocations") is { ValueKind: JsonValueKind.Array } candidates && candidates.GetArrayLength() > 0
            ? GoogleLocationHistory.PositionE7(candidates[0])
            : null);
    if (position is { } place)
    {
      var semanticType = LocationJson.Text(location, "semanticType");
      var confirmed = LocationJson.Text(visit, "placeConfidence") == "USER_CONFIRMED" || LocationJson.Text(visit, "editConfirmationStatus") == "CONFIRMED"
          || GoogleLocationHistory.UserLabel(semanticType);
      int? accuracy = LocationJson.Number(location, "accuracyMetres") is { } metres && metres >= 0 ? (int)Math.Round(metres) : null;
      records.Visit(new LocationVisit(
          string.Empty,
          key,
          LocationFiles.FromUnixSeconds(arrival),
          LocationFiles.FromUnixSeconds(departure),
          new GeoPoint(Math.Round(place.Latitude, 7), Math.Round(place.Longitude, 7)),
          accuracy,
          Name: LocationJson.Text(location, "name"),
          SemanticType: GoogleLocationHistory.SemanticType(semanticType),
          PlaceKey: LocationJson.Text(location, "placeId") is { } placeId ? "google:" + placeId : null,
          UserConfirmed: confirmed));
    }

    foreach (var point in RawPath(visit))
    {
      records.Point(string.Empty, point);
    }

    if (LocationJson.Child(visit, "childVisits") is { ValueKind: JsonValueKind.Array } children)
    {
      var child = 0;
      foreach (var inner in children.EnumerateArray())
      {
        child++;
        PlaceVisit(inner, key + ".c" + child.ToString(CultureInfo.InvariantCulture), records);
      }
    }
  }

  private static void ActivitySegment(JsonElement segment, string key, ILocationRecords records)
  {
    var duration = LocationJson.Child(segment, "duration");
    if (!GoogleLocationHistory.TryTime(duration, "startTimestamp", out var start, out _) || !GoogleLocationHistory.TryTime(duration, "endTimestamp", out var end, out _)
        || end < start)
    {
      return;
    }

    var raw = RawPath(segment);
    foreach (var point in raw)
    {
      records.Point(string.Empty, point);
    }

    var from = GoogleLocationHistory.PositionE7(LocationJson.Child(segment, "startLocation"));
    var to = GoogleLocationHistory.PositionE7(LocationJson.Child(segment, "endLocation"));
    var waypoints = new List<GeoPoint>();
    if (LocationJson.Child(LocationJson.Child(segment, "waypointPath"), "waypoints") is { ValueKind: JsonValueKind.Array } list)
    {
      foreach (var waypoint in list.EnumerateArray())
      {
        if (GoogleLocationHistory.PositionE7(waypoint, "latE7", "lngE7") is { } position)
        {
          waypoints.Add(position);
        }
      }
    }

    var activityType = LocationJson.Text(segment, "activityType");
    var distance = GoogleLocationHistory.Metres(segment, "distance")
        ?? GoogleLocationHistory.Metres(LocationJson.Child(segment, "waypointPath"), "distanceMeters")
        ?? GoogleLocationHistory.Metres(LocationJson.Child(segment, "simplifiedRawPath"), "distanceMeters");
    records.Move(new LocationMove(
        string.Empty,
        key,
        LocationFiles.FromUnixSeconds(start),
        LocationFiles.FromUnixSeconds(end),
        LocationFiles.ModeOf(activityType),
        activityType,
        distance,
        Start: from ?? (waypoints.Count > 0 ? waypoints[0] : null),
        End: to ?? (waypoints.Count > 0 ? waypoints[^1] : null),
        Path: raw.Count > 0 ? raw : GoogleLocationHistory.SpreadInTime(waypoints, start, end)));
  }

  /// <summary>The points of a simplified raw path that carry their own time.</summary>
  private static IReadOnlyList<LocationPoint> RawPath(JsonElement parent)
  {
    var points = new List<LocationPoint>();
    if (LocationJson.Child(LocationJson.Child(parent, "simplifiedRawPath"), "points") is not { ValueKind: JsonValueKind.Array } list)
    {
      return points;
    }

    foreach (var element in list.EnumerateArray())
    {
      if (GoogleLocationHistory.PositionE7(element, "latE7", "lngE7") is { } position
          && GoogleLocationHistory.TryTime(element, "timestamp", out var utc, out _)
          && LocationPoint.From(utc, position.Latitude, position.Longitude, LocationJson.Number(element, "accuracyMeters"), null, LocationPointKind.Path) is { } point)
      {
        points.Add(point);
      }
    }

    points.Sort((a, b) => a.Utc.CompareTo(b.Utc));
    return points;
  }
}

/// <summary>
/// The timeline an Android phone exports (<c>Timeline.json</c>): visit and activity segments with their UTC offsets,
/// timeline paths with a time per point, and the raw position signals of about the last month.
/// </summary>
internal sealed class GoogleAndroidTimelineReader : ILocationSourceReader
{
  private static readonly IReadOnlySet<string> Arrays = new HashSet<string>(StringComparer.Ordinal) { "semanticSegments", "rawSignals" };

  public LocationFormat Format => LocationFormat.GoogleAndroidTimeline;

  public string App => GoogleLocationHistory.App;

  public string? ItemOf(LocationFileCandidate file) =>
      GoogleLocationHistory.IsJson(file) && file.TrimmedHead.StartsWith('{') && (file.HeadContains("\"semanticSegments\"") || file.HeadContains("\"rawSignals\""))
          ? file.Path
          : null;

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    using var stream = context.OpenFile();
    var number = 0;
    JsonArrayScanner.Scan(stream, Arrays, (string? array, ref Utf8JsonReader reader) =>
    {
      number++;
      using var entry = JsonDocument.ParseValue(ref reader);
      if (array == "rawSignals")
      {
        RawSignal(entry.RootElement, records);
      }
      else
      {
        Segment(entry.RootElement, "s" + number.ToString(CultureInfo.InvariantCulture), records);
      }
    }, context.Cancellation);
  }

  private static void Segment(JsonElement segment, string key, ILocationRecords records)
  {
    if (!LocationJson.TryTime(segment, "startTime", out var start, out var startOffset) || !LocationJson.TryTime(segment, "endTime", out var end, out _) || end < start)
    {
      return;
    }

    var offset = LocationJson.Number(segment, "startTimeTimezoneUtcOffsetMinutes") is { } minutes ? (int)Math.Round(minutes) : startOffset;
    if (offset is { } stated)
    {
      records.Offset(string.Empty, start, stated);
    }

    if (LocationJson.Child(segment, "visit") is { ValueKind: JsonValueKind.Object } visit)
    {
      var candidate = LocationJson.Child(visit, "topCandidate");
      var latLng = LocationJson.Text(LocationJson.Child(candidate, "placeLocation"), "latLng") ?? LocationJson.Text(candidate, "placeLocation");
      if (LocationJson.Position(latLng) is { } position)
      {
        var semanticType = LocationJson.Text(candidate, "semanticType");
        records.Visit(new LocationVisit(
            string.Empty,
            key,
            LocationFiles.FromUnixSeconds(start),
            LocationFiles.FromUnixSeconds(end),
            position,
            GoogleLocationHistory.AccuracyOfText(latLng!, position),
            OffsetMinutes: offset,
            SemanticType: GoogleLocationHistory.SemanticType(semanticType),
            PlaceKey: LocationJson.Text(candidate, "placeId") is { } placeId ? "google:" + placeId : null,
            UserConfirmed: GoogleLocationHistory.UserLabel(semanticType)));
      }
    }
    else if (LocationJson.Child(segment, "activity") is { ValueKind: JsonValueKind.Object } activity)
    {
      var type = LocationJson.Text(LocationJson.Child(activity, "topCandidate"), "type");
      records.Move(new LocationMove(
          string.Empty,
          key,
          LocationFiles.FromUnixSeconds(start),
          LocationFiles.FromUnixSeconds(end),
          LocationFiles.ModeOf(type),
          type,
          GoogleLocationHistory.Metres(activity, "distanceMeters"),
          Start: LocationJson.Position(LocationJson.Text(LocationJson.Child(activity, "start"), "latLng")),
          End: LocationJson.Position(LocationJson.Text(LocationJson.Child(activity, "end"), "latLng"))));
    }
    else if (LocationJson.Child(segment, "timelinePath") is { ValueKind: JsonValueKind.Array } path)
    {
      foreach (var element in path.EnumerateArray())
      {
        if (LocationJson.Position(LocationJson.Text(element, "point")) is { } position
            && LocationJson.TryTime(element, "time", out var utc, out var pointOffset)
            && LocationPoint.From(utc, position.Latitude, position.Longitude, null, null, LocationPointKind.Path) is { } point)
        {
          if (pointOffset is { } minutesFromUtc)
          {
            records.Offset(string.Empty, utc, minutesFromUtc);
          }

          records.Point(string.Empty, point);
        }
      }
    }
  }

  private static void RawSignal(JsonElement signal, ILocationRecords records)
  {
    var position = LocationJson.Child(signal, "position");
    if (position.ValueKind != JsonValueKind.Object
        || LocationJson.Position(LocationJson.Text(position, "LatLng") ?? LocationJson.Text(position, "latLng")) is not { } place
        || !LocationJson.TryTime(position, "timestamp", out var utc, out var offset)
        || LocationPoint.From(utc, place.Latitude, place.Longitude, LocationJson.Number(position, "accuracyMeters"), LocationJson.Number(position, "altitudeMeters"),
            LocationFiles.KindOf(LocationJson.Text(position, "source"))) is not { } point)
    {
      return;
    }

    if (offset is { } minutes)
    {
      records.Offset(string.Empty, utc, minutes);
    }

    records.Point(string.Empty, point);
  }
}

/// <summary>
/// The timeline an iPhone exports (<c>location-history.json</c>): a top-level array of visits and activities with
/// local times and offsets, and timeline paths in UTC windows whose points count minutes from the window's start.
/// Every number is written as text.
/// </summary>
internal sealed class GoogleIosTimelineReader : ILocationSourceReader
{
  private static readonly IReadOnlySet<string> NoArrays = new HashSet<string>(StringComparer.Ordinal);

  public LocationFormat Format => LocationFormat.GoogleIosTimeline;

  public string App => GoogleLocationHistory.App;

  public string? ItemOf(LocationFileCandidate file) =>
      GoogleLocationHistory.IsJson(file) && file.TrimmedHead.StartsWith('[') && file.HeadContains("\"startTime\"")
      && (file.HeadContains("\"visit\"") || file.HeadContains("\"activity\"") || file.HeadContains("\"timelinePath\"") || file.HeadContains("\"timelineMemory\""))
          ? file.Path
          : null;

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    using var stream = context.OpenFile();
    var number = 0;
    JsonArrayScanner.Scan(stream, NoArrays, (string? arrayName, ref Utf8JsonReader reader) =>
    {
      number++;
      using var entry = JsonDocument.ParseValue(ref reader);
      Entry(entry.RootElement, "i" + number.ToString(CultureInfo.InvariantCulture), records);
    }, context.Cancellation);
  }

  private static void Entry(JsonElement entry, string key, ILocationRecords records)
  {
    if (!LocationJson.TryTime(entry, "startTime", out var start, out var offset) || !LocationJson.TryTime(entry, "endTime", out var end, out _) || end < start)
    {
      return;
    }

    if (LocationJson.Child(entry, "visit") is { ValueKind: JsonValueKind.Object } visit)
    {
      var candidate = LocationJson.Child(visit, "topCandidate");
      var latLng = LocationJson.Text(candidate, "placeLocation");
      if (LocationJson.Position(latLng) is { } position)
      {
        if (offset is { } minutes)
        {
          records.Offset(string.Empty, start, minutes);
        }

        var semanticType = LocationJson.Text(candidate, "semanticType");
        records.Visit(new LocationVisit(
            string.Empty,
            key,
            LocationFiles.FromUnixSeconds(start),
            LocationFiles.FromUnixSeconds(end),
            position,
            GoogleLocationHistory.AccuracyOfText(latLng!, position),
            OffsetMinutes: offset,
            SemanticType: GoogleLocationHistory.SemanticType(semanticType),
            PlaceKey: (LocationJson.Text(candidate, "placeID") ?? LocationJson.Text(candidate, "placeId")) is { } placeId ? "google:" + placeId : null,
            UserConfirmed: GoogleLocationHistory.UserLabel(semanticType)));
      }
    }
    else if (LocationJson.Child(entry, "activity") is { ValueKind: JsonValueKind.Object } activity)
    {
      if (offset is { } minutes)
      {
        records.Offset(string.Empty, start, minutes);
      }

      var type = LocationJson.Text(LocationJson.Child(activity, "topCandidate"), "type");
      records.Move(new LocationMove(
          string.Empty,
          key,
          LocationFiles.FromUnixSeconds(start),
          LocationFiles.FromUnixSeconds(end),
          LocationFiles.ModeOf(type),
          type,
          GoogleLocationHistory.Metres(activity, "distanceMeters"),
          Start: LocationJson.Position(LocationJson.Text(activity, "start")),
          End: LocationJson.Position(LocationJson.Text(activity, "end"))));
    }
    else if (LocationJson.Child(entry, "timelinePath") is { ValueKind: JsonValueKind.Array } path)
    {
      foreach (var element in path.EnumerateArray())
      {
        if (LocationJson.Position(LocationJson.Text(element, "point")) is { } position
            && LocationJson.Number(element, "durationMinutesOffsetFromStartTime") is { } minutes
            && LocationPoint.From(start + (long)Math.Round(minutes * 60), position.Latitude, position.Longitude, null, null, LocationPointKind.Path) is { } point)
        {
          records.Point(string.Empty, point);
        }
      }
    }
  }
}

/// <summary>
/// Takeout's <c>Timeline Edits.json</c>: the raw position signals kept with the user's timeline edits, a small
/// amount of real positions (accuracy in millimetres) by device.
/// </summary>
internal sealed class GoogleTimelineEditsReader : ILocationSourceReader
{
  private static readonly IReadOnlySet<string> Arrays = new HashSet<string>(StringComparer.Ordinal) { "timelineEdits" };

  public LocationFormat Format => LocationFormat.GoogleTimelineEdits;

  public string App => GoogleLocationHistory.App;

  public string? ItemOf(LocationFileCandidate file) =>
      GoogleLocationHistory.IsJson(file) && file.TrimmedHead.StartsWith('{') && file.HeadContains("\"timelineEdits\"") ? file.Path : null;

  public void Read(LocationReadContext context, ILocationRecords records)
  {
    using var stream = context.OpenFile();
    JsonArrayScanner.Scan(stream, Arrays, (string? arrayName, ref Utf8JsonReader reader) =>
    {
      using var entry = JsonDocument.ParseValue(ref reader);
      var device = GoogleLocationHistory.Whole(entry.RootElement, "deviceId") is { } id ? id.ToString(CultureInfo.InvariantCulture) : LocationJson.Text(entry.RootElement, "deviceId") ?? string.Empty;
      var position = LocationJson.Child(LocationJson.Child(LocationJson.Child(entry.RootElement, "rawSignal"), "signal"), "position");
      if (position.ValueKind == JsonValueKind.Object
          && GoogleLocationHistory.PositionE7(LocationJson.Child(position, "point"), "latE7", "lngE7") is { } place
          && LocationJson.TryTime(position, "timestamp", out var utc, out _)
          && LocationPoint.From(
              utc,
              place.Latitude,
              place.Longitude,
              LocationJson.Number(position, "accuracyMm") is { } millimetres ? millimetres / 1000 : null,
              LocationJson.Number(position, "altitudeMeters"),
              LocationFiles.KindOf(LocationJson.Text(position, "source"))) is { } point)
      {
        records.Point(device, point);
      }
    }, context.Cancellation);
  }
}
