using System.Globalization;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// Google's location history in its three generations, each written in the shape the exporter uses (checked
/// against the field lists of the LocationHistoryFormat schemas) with made-up places and times: Takeout's raw
/// records and Semantic Location History months, and the timelines Android and iOS phones export. Files are known
/// by what they hold, and read as streams.
/// </summary>
internal static class TimelineExportTests
{
  public static void Run()
  {
    ReadsObjectsOfArraysFromAStreamInPieces();
    RecognisesTimelineExportsByContent();
    ReadsRawRecords();
    ReadsSemanticLocationHistory();
    ReadsPhoneTimelines();
    ReadsTimelineEdits();
  }

  /// <summary>A Semantic Location History month; its last visit gives its times in milliseconds, as older exports did (the schemas list only the ISO times).</summary>
  internal const string SemanticMonth = """
      {
        "timelineObjects": [
          {"activitySegment": {"startLocation": {"latitudeE7": 599100000, "longitudeE7": 107500000, "sourceInfo": {"deviceTag": -123456}},
            "endLocation": {"latitudeE7": 599123456, "longitudeE7": 107654321, "sourceInfo": {"deviceTag": -123456}},
            "duration": {"startTimestamp": "2019-01-05T09:00:00.000Z", "endTimestamp": "2019-01-05T09:15:00.000Z"},
            "distance": 2345, "activityType": "WALKING", "confidence": "HIGH",
            "activities": [{"activityType": "WALKING", "probability": 91.2}, {"activityType": "IN_BUS", "probability": 4.1}],
            "waypointPath": {"waypoints": [{"latE7": 599100000, "lngE7": 107500000}, {"latE7": 599123456, "lngE7": 107654321}], "source": "INFERRED", "distanceMeters": 2300.1, "travelMode": "WALK", "confidence": 0.9},
            "simplifiedRawPath": {"points": [{"latE7": 599110000, "lngE7": 107550000, "accuracyMeters": 10, "timestamp": "2019-01-05T09:05:00Z"}]}}},
          {"placeVisit": {"location": {"latitudeE7": 599123456, "longitudeE7": 107654321, "placeId": "ChIJtest1", "address": "Testveien 1\n0150 Oslo\nNorge",
              "name": "Kafé Test", "semanticType": "TYPE_SEARCHED_ADDRESS", "sourceInfo": {"deviceTag": -123456}, "locationConfidence": 95.1, "calibratedProbability": 80.2,
              "accuracyMetres": 40},
            "duration": {"startTimestamp": "2019-01-05T09:15:00.000Z", "endTimestamp": "2019-01-05T10:30:00.000Z"},
            "placeConfidence": "HIGH_CONFIDENCE", "centerLatE7": 599123400, "centerLngE7": 107654300, "visitConfidence": 93,
            "otherCandidateLocations": [{"latitudeE7": 599100000, "longitudeE7": 107600000, "placeId": "ChIJtest2", "semanticType": "TYPE_ALIASED_LOCATION", "locationConfidence": 2.1}],
            "editConfirmationStatus": "NOT_CONFIRMED", "locationConfidence": 95, "placeVisitType": "SINGLE_PLACE", "placeVisitImportance": "MAIN",
            "childVisits": [{"location": {"latitudeE7": 599123500, "longitudeE7": 107654400, "placeId": "ChIJtest3", "name": "Bakeri Test"},
              "duration": {"startTimestamp": "2019-01-05T09:40:00.000Z", "endTimestamp": "2019-01-05T09:50:00.000Z"}}]}},
          {"activitySegment": {"startLocation": {"latitudeE7": 599123456, "longitudeE7": 107654321},
            "duration": {"startTimestamp": "2019-01-05T10:30:00.000Z", "endTimestamp": "2019-01-05T11:00:00.000Z"},
            "activityType": "IN_PASSENGER_VEHICLE", "confidence": "MEDIUM",
            "waypointPath": {"waypoints": [{"latE7": 599123456, "lngE7": 107654321}, {"latE7": 599200000, "lngE7": 107654321}, {"latE7": 599300000, "lngE7": 107700000}], "distanceMeters": 2000.0, "travelMode": "DRIVE"}}},
          {"placeVisit": {"location": {"latitudeE7": 599300000, "longitudeE7": 107700000, "placeId": "ChIJhome", "address": "Hjemveien 2", "semanticType": "TYPE_HOME",
              "sourceInfo": {"deviceTag": -123456}, "locationConfidence": 99.9},
            "duration": {"startTimestampMs": "1546714800000", "endTimestampMs": "1546758000000"},
            "placeConfidence": "USER_CONFIRMED", "centerLatE7": 599300000, "centerLngE7": 107700000}}
        ]
      }
      """;

  internal const string IosExport = """
      [
        {"endTime": "2024-03-01T09:00:00.000+01:00", "startTime": "2024-03-01T08:00:00.000+01:00",
         "visit": {"hierarchyLevel": "0", "topCandidate": {"probability": "0.87", "semanticType": "Home", "placeID": "ChIJa", "placeLocation": "geo:59.912346,10.765432"}, "probability": "0.87"}},
        {"endTime": "2024-03-01T09:20:00.000+01:00", "startTime": "2024-03-01T09:00:00.000+01:00",
         "activity": {"probability": "0.9", "end": "geo:59.93,10.72", "topCandidate": {"type": "walking", "probability": "0.8"}, "distanceMeters": "2345.6", "start": "geo:59.912346,10.765432"}},
        {"endTime": "2024-03-01T10:00:00.000Z", "startTime": "2024-03-01T08:00:00.000Z",
         "timelinePath": [{"point": "geo:59.92,10.73", "durationMinutesOffsetFromStartTime": "5"}, {"point": "geo:59.925,10.725", "durationMinutesOffsetFromStartTime": "12"}]},
        {"endTime": "2024-03-01T12:00:00.000+01:00", "startTime": "2024-03-01T11:00:00.000+01:00",
         "timelineMemory": {"destinations": [{"identifier": "ChIJb"}], "distanceFromOriginKms": "25"}}
      ]
      """;

  /// <summary>
  /// An Android export: visits between moves, a timeline path, raw signals and a user location profile, in the
  /// shape of the phone's export with made-up values.
  /// </summary>
  internal static string AndroidExport(int visits, int pathPoints)
  {
    var text = new StringBuilder("{\n  \"semanticSegments\": [\n");
    var start = new DateTimeOffset(2024, 3, 1, 8, 0, 0, TimeSpan.FromHours(1));
    string Time(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);
    for (var index = 0; index < visits; index++)
    {
      var at = start.AddHours(index * 3);
      var latitude = 59.9123456 + (index * 0.0001);
      var kind = index == 0 ? "HOME" : "UNKNOWN";
      var latLng = latitude.ToString("0.0000000", CultureInfo.InvariantCulture) + "°, 10.7654321°";
      text.Append("    {\"startTime\": \"" + Time(at) + "\", \"endTime\": \"" + Time(at.AddHours(1)) + "\", \"startTimeTimezoneUtcOffsetMinutes\": 60, \"endTimeTimezoneUtcOffsetMinutes\": 60,\n");
      text.Append("     \"visit\": {\"hierarchyLevel\": 0, \"probability\": 0.87, \"topCandidate\": {\"placeId\": \"ChIJa" + index.ToString(CultureInfo.InvariantCulture) + "\", \"semanticType\": \"" + kind + "\", \"probability\": 0.9, \"placeLocation\": {\"latLng\": \"" + latLng + "\"}}}},\n");
      text.Append("    {\"startTime\": \"" + Time(at.AddHours(1)) + "\", \"endTime\": \"" + Time(at.AddHours(2)) + "\", \"startTimeTimezoneUtcOffsetMinutes\": 60, \"endTimeTimezoneUtcOffsetMinutes\": 60,\n");
      text.Append("     \"activity\": {\"start\": {\"latLng\": \"59.9123456°, 10.7654321°\"}, \"end\": {\"latLng\": \"59.93°, 10.72°\"}, \"distanceMeters\": 2345.6, \"probability\": 0.95, \"topCandidate\": {\"type\": \"WALKING\", \"probability\": 0.8}}},\n");
    }

    text.Append("    {\"startTime\": \"2024-03-01T09:00:00.000+01:00\", \"endTime\": \"2024-03-01T11:00:00.000+01:00\", \"timelinePath\": [");
    for (var index = 0; index < pathPoints; index++)
    {
      var at = new DateTimeOffset(2024, 3, 1, 9, 0, 0, TimeSpan.FromHours(1)).AddSeconds(index);
      text.Append(CultureInfo.InvariantCulture, $"{(index > 0 ? "," : string.Empty)}{{\"point\": \"59.{index:0000000}°, 10.7000000°\", \"time\": \"{Time(at)}\"}}");
    }

    text.Append("]},\n");
    text.Append("""
            {"startTime": "2024-07-01T12:00:00.000+02:00", "endTime": "2024-07-01T13:30:00.000+02:00", "startTimeTimezoneUtcOffsetMinutes": 120, "endTimeTimezoneUtcOffsetMinutes": 120,
             "visit": {"hierarchyLevel": 0, "probability": 0.7, "topCandidate": {"placeId": "ChIJb", "semanticType": "UNKNOWN", "probability": 0.6, "placeLocation": {"latLng": "60.39°, 5.32°"}}}}
          ],
          "rawSignals": [
            {"position": {"LatLng": "59.9000000°, 10.7000000°", "accuracyMeters": 10, "altitudeMeters": 50.0, "source": "WIFI", "timestamp": "2024-07-01T12:00:00.000+02:00", "speedMetersPerSecond": 0.0}},
            {"wifiScan": {"deliveryTime": "2024-07-01T12:00:05.000+02:00", "devicesRecords": [{"mac": 123456789, "rawRssi": -60}]}},
            {"activityRecord": {"probableActivities": [{"type": "STILL", "confidence": 0.9}], "timestamp": "2024-07-01T12:00:05.000+02:00"}},
            {"position": {"LatLng": "59.9001000°, 10.7001000°", "accuracyMeters": 5, "altitudeMeters": 51.0, "source": "GPS", "timestamp": "2024-07-01T12:01:00.000+02:00", "speedMetersPerSecond": 1.2}}
          ],
          "userLocationProfile": {"frequentPlaces": [{"placeId": "ChIJa0", "placeLocation": "59.9123456°, 10.7654321°", "label": "HOME"}], "persona": {}}
        }
        """);
    return text.ToString();
  }

  /// <summary>
  /// Takeout's raw records: two devices interleaved, a latitude past the E7 range (the 32-bit wrap of a negative
  /// value), a record with the older millisecond time, nested activities and Wi-Fi scans, and (0, 0).
  /// </summary>
  internal const string Records = """
      {
        "locations": [{
          "latitudeE7": 599123456,
          "longitudeE7": 107654321,
          "accuracy": 12,
          "altitude": 30,
          "verticalAccuracy": 4,
          "source": "GPS",
          "deviceTag": 1234,
          "platformType": "ANDROID",
          "activity": [{"activity": [{"type": "STILL", "confidence": 90}, {"type": "ON_FOOT", "confidence": 5}], "timestamp": "2022-03-01T08:00:01.000Z"}],
          "activeWifiScan": {"accessPoints": [{"mac": "123456789012", "strength": -60, "frequencyMhz": 2412, "isConnected": true}]},
          "timestamp": "2022-03-01T08:00:00.123Z"
        }, {
          "latitudeE7": 4217235296,
          "longitudeE7": 107654321,
          "accuracy": 1500,
          "source": "cell",
          "deviceTag": -98765,
          "timestamp": "2022-03-01T08:00:30Z"
        }, {
          "latitudeE7": 599123999,
          "longitudeE7": 107654999,
          "accuracy": 20,
          "source": "WIFI",
          "deviceTag": 1234,
          "timestampMs": "1646121660000"
        }, {
          "latitudeE7": 0,
          "longitudeE7": 0,
          "timestamp": "2022-03-01T08:02:00Z",
          "deviceTag": 1234
        }]
      }
      """;

  internal const string TimelineEdits = """
      {
        "timelineEdits": [{
          "deviceId": "7",
          "rawSignal": {"signal": {"position": {"point": {"latE7": 599123456, "lngE7": 107654321}, "accuracyMm": 7500, "altitudeMeters": 31.0, "source": "WIFI",
            "timestamp": "2023-05-01T10:00:00Z"}, "activityRecord": {}}, "additionalTimestamp": "2023-05-01T10:00:02Z"}
        }, {
          "deviceId": "7",
          "placeAggregates": {"placeAggregateInfo": [{"score": 1.0, "placeId": "ChIJx"}]}
        }]
      }
      """;

  private static void ReadsObjectsOfArraysFromAStreamInPieces()
  {
    const string json = "﻿{\"version\": 2, \"skipped\": {\"a\": [1, {\"b\": \"}]\"}]}, \"items\": [{\"n\": 1}, 7, [8], {\"n\": 2, \"deep\": {\"x\": [\"]\"]}}, {\"n\": 3}], \"notAnArray\": {\"items\": 1}, \"more\": [{\"n\": 4}], \"after\": [{\"n\": 99}]}";
    foreach (var chunk in new[] { 1, 3, 7, 4_096 })
    {
      var seen = new List<string>();
      JsonArrayScanner.Scan(new TrickleStream(Encoding.UTF8.GetBytes(json), chunk), new HashSet<string> { "items", "more", "notAnArray" }, (string? arrayName, ref Utf8JsonReader reader) =>
      {
        using var document = JsonDocument.ParseValue(ref reader);
        seen.Add(arrayName + ":" + document.RootElement.GetProperty("n").GetInt32().ToString(CultureInfo.InvariantCulture));
      });
      Check(seen.SequenceEqual(["items:1", "items:2", "items:3", "more:4"]), $"Read {chunk} bytes at a time, the named arrays give their objects in order and every other value is passed over: {string.Join(", ", seen)}.");
    }

    var top = new List<int>();
    JsonArrayScanner.Scan(new MemoryStream(Encoding.UTF8.GetBytes("[{\"n\": 1}, {\"n\": 2}]")), new HashSet<string>(), (string? arrayName, ref Utf8JsonReader reader) =>
    {
      using var document = JsonDocument.ParseValue(ref reader);
      top.Add(document.RootElement.GetProperty("n").GetInt32());
    });
    Check(top.SequenceEqual([1, 2]), "An array at the top level is read the same way.");
    var none = 0;
    JsonArrayScanner.Scan(new MemoryStream(Encoding.UTF8.GetBytes("{\"other\": []}")), new HashSet<string> { "items" }, (string? arrayName, ref Utf8JsonReader reader) =>
    {
      none++;
      reader.TrySkip();
    });
    Equal(none, 0, "A file without the array gives nothing.");
    var cut = 0;
    Throws<JsonException>(
        () => JsonArrayScanner.Scan(new MemoryStream(Encoding.UTF8.GetBytes("{\"items\": [{\"n\": 1}, {\"n\"")), new HashSet<string> { "items" }, (string? arrayName, ref Utf8JsonReader reader) =>
        {
          cut++;
          reader.TrySkip();
        }),
        "A file cut inside an object is refused when that object is reached.");
    Equal(cut, 1, "The whole objects before the cut are read.");
  }

  private static void RecognisesTimelineExportsByContent()
  {
    using var library = new StoryTestLibrary();
    var folder = library.TrackFolder;
    string Write(string name, string text)
    {
      var path = Path.Combine(folder, name);
      Directory.CreateDirectory(Path.GetDirectoryName(path)!);
      File.WriteAllText(path, text);
      return path;
    }

    // Takeout folders are translated, and people rename files: only what a file holds decides.
    var month = Write(Path.Combine("Takeout", "Historique des positions", "2019", "janvier.json"), SemanticMonth);
    var records = Write(Path.Combine("Takeout", "Historique des positions", "Enregistrements.json"), Records);
    var android = Write("Zeitleiste.json", AndroidExport(2, 3));
    var ios = Write("my-history.json", IosExport);
    var edits = Write("Timeline Edits.json", TimelineEdits);
    LocationFormat? FormatOf(string path) => LocationFiles.Match(new LocationFileCandidate(path))?.Reader.Format;
    Equal(FormatOf(month), LocationFormat.GoogleSemantic, "A month of Semantic Location History is known by its timeline objects, in any folder.");
    Equal(FormatOf(records), LocationFormat.GoogleRecords, "Raw records are known by their locations with E7 positions.");
    Equal(FormatOf(android), LocationFormat.GoogleAndroidTimeline, "Android's export is known by its semantic segments, whatever its name.");
    Equal(FormatOf(ios), LocationFormat.GoogleIosTimeline, "iOS's export is known by its entries with start times.");
    Equal(FormatOf(edits), LocationFormat.GoogleTimelineEdits, "Timeline edits are known by their array.");
    Check(FormatOf(Write("Settings.json", "{\"deviceSettings\": [{\"deviceTag\": 1234, \"devicePrettyName\": \"Phone\"}]}")) is null, "Takeout's settings hold no positions.");
    Check(FormatOf(Write("Timeline.json", "{\"events\": []}")) is null, "A Timeline.json of another app is not a timeline export.");
    Check(FormatOf(Write("HealthAutoExport-2024-01-01.json", "{\"data\": {\"metrics\": []}}")) is null, "Any other JSON file is no location history.");
    Check(TrackFiles.Match(new TrackFileCandidate(month)) is null && TrackFiles.Match(new TrackFileCandidate(android)) is null, "The track import leaves Google's timelines to the location import.");
  }

  private static RecordedLocations Read(ILocationSourceReader reader, string path, string text, int? trickle = null)
  {
    var bytes = Encoding.UTF8.GetBytes(text);
    var records = new RecordedLocations();
    reader.Read(new LocationReadContext(path, _ => trickle is { } chunk ? new TrickleStream(bytes, chunk) : new MemoryStream(bytes), CancellationToken.None), records);
    return records;
  }

  private static void ReadsRawRecords()
  {
    var read = Read(new GoogleRecordsReader(), "Records.json", Records);
    Equal(read.Points.Count, 3, "Three records have a position; (0, 0) is none.");
    var first = read.Points[0];
    Check(first.Device == "1234" && first.Point.Utc == Seconds(Utc(2022, 3, 1, 8)) && first.Point.LatitudeE7 == 599123456 && first.Point.LongitudeE7 == 107654321,
        "A record gives its device tag, its time (the fraction dropped) and its position in 1e-7 degrees.");
    Check(first.Point is { AccuracyMetres: 12, AltitudeDecimetres: 300, Kind: LocationPointKind.Gps }, "Accuracy, height (as decimetres) and GPS are kept.");
    var wrapped = read.Points[1];
    Check(wrapped.Device == "-98765" && wrapped.Point.LatitudeE7 == 4217235296 - 4294967296 && wrapped.Point.Kind == LocationPointKind.Cell,
        "A latitude past 90° × 1e7 is the 32-bit wrap of a negative one; a lower-case source is read.");
    Equal(read.Points[2].Point.Utc, Seconds(Utc(2022, 3, 1, 8, 1)), "The older millisecond times are read.");
    var trickled = Read(new GoogleRecordsReader(), "Records.json", Records, trickle: 3);
    Check(trickled.Points.SequenceEqual(read.Points), "A stream that gives a few bytes at a time reads the same records.");
  }

  private static void ReadsSemanticLocationHistory()
  {
    var read = Read(new GoogleSemanticReader(), "2019_JANUARY.json", SemanticMonth);
    Equal(read.Visits.Count, 3, "The two place visits and the visit inside the first are read.");
    var cafe = read.Visits[0];
    Check(cafe.Name == "Kafé Test" && cafe.SemanticType == "searched_address" && cafe.PlaceKey == "google:ChIJtest1" && !cafe.UserConfirmed,
        "A visit keeps the place's name, kind and id; Google's own guess is not the user's.");
    Check(cafe.ArrivalUtc == Utc(2019, 1, 5, 9, 15) && cafe.DepartureUtc == Utc(2019, 1, 5, 10, 30) && cafe.OffsetMinutes is null, "Times are UTC; the export states no local offset.");
    Check(cafe.Position == new GeoPoint(59.9123456, 10.7654321) && cafe.AccuracyMetres == 40, "The place's position and the accuracy the export gives it are kept.");
    Check(read.Visits[1] is { Name: "Bakeri Test", RecordKey: "e2.c1" } && read.Visits[1].ArrivalUtc == Utc(2019, 1, 5, 9, 40), "A visit inside another is a visit of its own.");
    var home = read.Visits[2];
    Check(home.Name is null && home.SemanticType == "home" && home.UserConfirmed && home.ArrivalUtc == Utc(2019, 1, 5, 19) && home.DepartureUtc == Utc(2019, 1, 6, 7),
        "Older entries give their times in milliseconds; a home is the user's own label and has no name.");

    Equal(read.Moves.Count, 2, "Both activity segments are moves.");
    var walk = read.Moves[0];
    Check(walk.Mode == "walking" && walk.SourceMode == "WALKING" && walk.DistanceMetres == 2345 && walk.Start == new GeoPoint(59.91, 10.75) && walk.End == new GeoPoint(59.9123456, 10.7654321),
        "A move keeps its mode, distance and ends.");
    Check(walk.Path is { Count: 1 } && walk.Path[0].Utc == Seconds(Utc(2019, 1, 5, 9, 5)), "A timed raw path is the move's path.");
    var drive = read.Moves[1];
    Check(drive.Mode == "driving" && drive.DistanceMetres == 2000 && drive.Path is { Count: 3 } path
          && path[0].Utc == Seconds(Utc(2019, 1, 5, 10, 30)) && path[^1].Utc == Seconds(Utc(2019, 1, 5, 11)) && path[1].Utc > path[0].Utc && path[1].Utc < path[^1].Utc,
        "Waypoints without times are spread over the move by distance, to draw it.");
    Check(read.Points.Count == 1 && read.Points[0].Point is { Kind: LocationPointKind.Path, AccuracyMetres: 10 }, "Only the timed raw path point joins the timeline.");
  }

  private static void ReadsPhoneTimelines()
  {
    var android = Read(new GoogleAndroidTimelineReader(), "Timeline.json", AndroidExport(400, 8_000));
    Equal(android.Visits.Count, 401, "Every visit segment is read.");
    Equal(android.Moves.Count, 400, "Every activity segment is a move.");
    var first = android.Visits[0];
    Check(first.SemanticType == "home" && first.ArrivalUtc == Utc(2024, 3, 1, 7) && first.OffsetMinutes == 60 && first.Name is null, "A visit keeps its kind, UTC times and the offset the export states.");
    Check(first.Position == new GeoPoint(59.9123456, 10.7654321) && first.AccuracyMetres == 0, "The latLng text gives the position and its precision.");
    var last = android.Visits[^1];
    Check(last.SemanticType is null && last.OffsetMinutes == 120 && last.AccuracyMetres == 553, "An unknown kind is none; two decimals are precise to about 553 m.");
    Check(android.Moves[0] is { Mode: "walking", DistanceMetres: 2346 } && android.Moves[0].End == new GeoPoint(59.93, 10.72), "An activity gives its mode, distance and ends.");
    var path = android.Points.Where(point => point.Point.Kind == LocationPointKind.Path).ToArray();
    Check(path.Length == 8_000 && path[1].Point.Utc - path[0].Point.Utc == 1, "Every timeline path point joins the timeline at its own time.");
    var raw = android.Points.Where(point => point.Point.Kind != LocationPointKind.Path).ToArray();
    Check(raw.Length == 2 && raw[0].Point is { Kind: LocationPointKind.Wifi, AccuracyMetres: 10, AltitudeDecimetres: 500 } && raw[1].Point.Kind == LocationPointKind.Gps,
        "Raw position signals are positions of their own kind; Wi-Fi scans and activity records are passed over.");
    Check(android.Offsets.Any(offset => offset.Minutes == 120 && offset.Utc == Seconds(Utc(2024, 7, 1, 10))), "The offsets the export states are handed on.");
    var trickled = Read(new GoogleAndroidTimelineReader(), "Timeline.json", AndroidExport(40, 500), trickle: 5);
    Check(trickled.Visits.Count == 41 && trickled.Points.Count == 502, "A stream that gives a few bytes at a time reads the same records.");

    var ios = Read(new GoogleIosTimelineReader(), "location-history.json", IosExport);
    var visit = ios.Visits.Single();
    Check(visit.SemanticType == "home" && visit.UserConfirmed && visit.ArrivalUtc == Utc(2024, 3, 1, 7) && visit.OffsetMinutes == 60
          && visit.Position == new GeoPoint(59.912346, 10.765432) && visit.PlaceKey == "google:ChIJa", "The iOS export's geo: place and times with offsets are read.");
    Check(ios.Moves.Single() is { Mode: "walking", DistanceMetres: 2346 }, "An activity with its numbers as text is a move.");
    Check(ios.Points.Select(point => point.Point.Utc).SequenceEqual([Seconds(Utc(2024, 3, 1, 8, 5)), Seconds(Utc(2024, 3, 1, 8, 12))]),
        "A timeline path point is at its window's UTC start plus its minutes; a memory gives nothing.");
  }

  private static void ReadsTimelineEdits()
  {
    var read = Read(new GoogleTimelineEditsReader(), "Timeline Edits.json", TimelineEdits);
    var point = read.Points.Single();
    Check(point.Device == "7" && point.Point is { AccuracyMetres: 8, Kind: LocationPointKind.Wifi, AltitudeDecimetres: 310 } && point.Point.Utc == Seconds(Utc(2023, 5, 1, 10)),
        "A raw signal of an edit is a position: accuracy in millimetres read as metres.");
  }

  private static long Seconds(DateTime utc) => LocationFiles.UnixSeconds(utc);
}

/// <summary>What a location reader hands over, kept in order.</summary>
internal sealed class RecordedLocations : ILocationRecords
{
  public List<(string Device, LocationPoint Point)> Points { get; } = [];

  public List<UtcOffsetChange> Offsets { get; } = [];

  public List<LocationVisit> Visits { get; } = [];

  public List<LocationMove> Moves { get; } = [];

  public void Point(string device, LocationPoint point) => Points.Add((device, point));

  public void Offset(string device, long utc, int minutes) => Offsets.Add(new UtcOffsetChange(utc, minutes));

  public void Visit(LocationVisit visit) => Visits.Add(visit);

  public void Move(LocationMove move) => Moves.Add(move);
}

/// <summary>A stream that gives at most a few bytes per read, as a slow disk or a network share may.</summary>
internal sealed class TrickleStream(byte[] bytes, int chunk) : Stream
{
  private int position;

  public override bool CanRead => true;

  public override bool CanSeek => false;

  public override bool CanWrite => false;

  public override long Length => bytes.Length;

  public override long Position
  {
    get => position;
    set => throw new NotSupportedException();
  }

  public override int Read(byte[] buffer, int offset, int count)
  {
    var take = Math.Min(Math.Min(chunk, count), bytes.Length - position);
    Array.Copy(bytes, position, buffer, offset, take);
    position += take;
    return take;
  }

  public override void Flush()
  {
  }

  public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

  public override void SetLength(long value) => throw new NotSupportedException();

  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
