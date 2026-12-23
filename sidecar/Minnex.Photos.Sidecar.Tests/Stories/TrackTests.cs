using System.Text;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

internal static class TrackTests
{
  public static void Run()
  {
    ReadsGpxPointsNamesAndHeartRate();
    ReadsTcxPointsLapsAndSport();
    ReadsTimesWithoutZoneAsUtc();
    SportFollowsThePatternOrder();
    DistanceSkipsGpsJumpsAndStatedTotalsWin();
    AscentAndDescentUseFiveMetreHysteresis();
    MovingTimeSkipsPausesAndSlowSteps();
    BestSpeedUsesThirtySecondWindows();
    GroundUsesSecondAndNinetyEighthPercentiles();
    HeartRateAndTimesFollowTheReadings();
    SimplifiesAtTwelveMetres();
    ThinsToSixHundredPointsPlusTheLast();
    SimplifiedPointsCarryHeartRateSinceThePointBefore();
    RouteBlobRoundTripsWithNoneMarkers();
    RoutePositionInterpolatesAndMarksTheEdge();
    MergesOneWorkoutPerSession();
    ReadsSummaryCsvRows();
    ReadsVisitTimelinesWithPrecisionFromDecimals();
    RecognisesCsvKinds();
    OffsetsComeFromTheTimeZoneDatabase();
    LabelsTheRecordingApp();
    ReadsTrackFilesIntoWorkoutSources();
  }

  private static void ReadsTrackFilesIntoWorkoutSources()
  {
    var firstLines = 0;
    string? Line(string text)
    {
      firstLines++;
      return text;
    }

    Equal(TrackFiles.Recognise("Morning.GPX", () => Line("x")), TrackFormat.Gpx, "GPX files are recognised by extension.");
    Equal(TrackFiles.Recognise("ride.fit", () => Line("x")), TrackFormat.Fit, "FIT files are recognised by extension.");
    Check(TrackFiles.Recognise("IMG_0001.jpg", () => Line("x")) is null && firstLines == 0, "Other files are not track files, and only a CSV has its first line read.");
    Equal(TrackFiles.Recognise("rond.csv", () => Line("Activity,Place,Arrival Time")), TrackFormat.VisitsCsv, "A CSV is recognised by its first line.");

    const string gpx = """
        <gpx creator="StravaGPX"><trk><name>Lunch ride</name><trkseg>
          <trkpt lat="60.0" lon="10.0"><time>2024-06-01T10:00:00Z</time></trkpt>
          <trkpt lat="60.001" lon="10.0"><time>2024-06-01T10:01:00Z</time></trkpt>
        </trkseg></trk></gpx>
        """;
    var asked = new List<(GeoPoint?, DateTime)>();
    int OffsetAt(GeoPoint? position, DateTime utc)
    {
      asked.Add((position, utc));
      return 120;
    }

    var reading = TrackFiles.Read(new MemoryStream(Encoding.UTF8.GetBytes(gpx)), TrackFormat.Gpx, "copy-1", "2024-06-01 ride.gpx", "HealthFit", OffsetAt);
    var source = reading.Sources.Single();
    Check(source.SourceKey == "copy-1" && source.Name == "Lunch ride" && source.AppLabel == "StravaGPX" && source.OffsetMinutes == 120, "A GPX file becomes one source with its own name, its creator and the offset where it started.");
    Check(asked.Single() == (new GeoPoint(60, 10), Utc(2024, 6, 1, 10)), "The offset is asked for the route's first position at the start.");
    Equal(source.Numbers.Sport, "cycling", "The file name is one of the sport texts.");

    var untimed = TrackFiles.Read(new MemoryStream(Encoding.UTF8.GetBytes("<gpx><trk><trkseg><trkpt lat=\"60\" lon=\"10\"/></trkseg></trk></gpx>")), TrackFormat.Gpx, "copy-2", "empty.gpx", null, OffsetAt);
    Check(untimed.Sources.Count == 0 && untimed.NoWorkoutReason is not null, "A file without any time gives no workout and says why.");

    asked.Clear();
    var summary = TrackFiles.Read(new MemoryStream(Encoding.UTF8.GetBytes("start_time,end_time,meters\n2021-06-03-17:42:10,2021-06-03-18:12:10,5000\n")), TrackFormat.SummaryCsv, "copy-3", "me-running-export.csv", null, OffsetAt);
    Check(summary.Sources.Single().SourceKey == "copy-3#1" && asked.Single().Item1 is null, "A summary row has no position; its offset comes from the zone the user was in.");
  }

  private static void LabelsTheRecordingApp()
  {
    Equal(WorkoutAppLabels.For("StravaGPX", "exports"), "StravaGPX", "The file's own creator field wins.");
    Equal(WorkoutAppLabels.For(null, "RunGap (healthkit)"), "RunGap", "Known spellings in folder names map to one label.");
    Equal(WorkoutAppLabels.For(" ", "Garmin export 2019"), "Garmin Connect", "A Garmin export folder is Garmin Connect.");
    Equal(WorkoutAppLabels.For(null, "Workouts (HealthKit)"), "Workouts (Apple Health)", "(healthkit) in a folder name becomes (Apple Health).");
    Equal(WorkoutAppLabels.For(null, "Gyroscope (Gyroscope)"), "Gyroscope", "The app's own service is the app alone.");
  }

  private static void ReadsGpxPointsNamesAndHeartRate()
  {
    const string gpx = """
        <?xml version="1.0" encoding="UTF-8"?>
        <gpx version="1.1" creator="Garmin Connect" xmlns="http://www.topografix.com/GPX/1/1"
             xmlns:gpxtpx="http://www.garmin.com/xmlschemas/TrackPointExtension/v1">
          <metadata><time>2024-05-01T08:00:00Z</time></metadata>
          <trk>
            <name>Morning run</name>
            <type>running</type>
            <trkseg>
              <trkpt lat="59.91000" lon="10.75000"><ele>12.5</ele><time>2024-05-01T08:00:00Z</time>
                <extensions><gpxtpx:TrackPointExtension><gpxtpx:hr>121</gpxtpx:hr></gpxtpx:TrackPointExtension></extensions></trkpt>
              <trkpt lat="59.91100" lon="10.75000"><ele>13.0</ele><time>2024-05-01T08:00:30+02:00</time></trkpt>
              <trkpt><time>2024-05-01T08:01:00Z</time></trkpt>
              <trkpt lat="59.91200" lon="10.75000"/>
            </trkseg>
          </trk>
        </gpx>
        """;
    var parsed = TrackXmlReaders.ReadGpx(new MemoryStream(Encoding.UTF8.GetBytes(gpx)));
    Equal(parsed.Name, "Morning run", "The first GPX name is the workout's name.");
    Equal(parsed.SportText, "running", "The first GPX type is its sport text.");
    Equal(parsed.Creator, "Garmin Connect", "The GPX creator attribute names the app.");
    Equal(parsed.Points.Count, 4, "Every trkpt is read, indoor points and points without time included.");
    Equal(parsed.Points[0].HeartRate, 121, "A heart rate is any element named hr.");
    Equal(parsed.Points[0].Elevation, 12.5, "Elevation is read from ele.");
    Equal(parsed.Points[1].Utc, Utc(2024, 5, 1, 6, 0, 30), "A time with an offset is converted to UTC.");
    Check(parsed.Points[2].Latitude is null && parsed.Points[2].Utc is not null, "An indoor point keeps its time without a position.");
    Check(parsed.Points[3].Utc is null && parsed.Points[3].HasPosition, "A point without a time keeps its position.");
  }

  private static void ReadsTcxPointsLapsAndSport()
  {
    const string tcx = """
        <?xml version="1.0" encoding="UTF-8"?>
        <TrainingCenterDatabase xmlns="http://www.garmin.com/xmlschemas/TrainingCenterDatabase/v2">
          <Activities>
            <Activity Sport="Biking">
              <Id>2024-05-01T06:00:00Z</Id>
              <Lap StartTime="2024-05-01T06:00:05Z">
                <DistanceMeters>1500.5</DistanceMeters>
                <Track>
                  <Trackpoint><Time>2024-05-01T06:00:05Z</Time><Position><LatitudeDegrees>60.0</LatitudeDegrees><LongitudeDegrees>10.0</LongitudeDegrees></Position>
                    <AltitudeMeters>100</AltitudeMeters><DistanceMeters>0</DistanceMeters><HeartRateBpm><Value>130</Value></HeartRateBpm></Trackpoint>
                  <Trackpoint><Time>2024-05-01T06:01:05Z</Time><Position><LatitudeDegrees>60.001</LatitudeDegrees><LongitudeDegrees>10.0</LongitudeDegrees></Position>
                    <AltitudeMeters>101</AltitudeMeters><DistanceMeters>111.2</DistanceMeters><HeartRateBpm><Value>140</Value></HeartRateBpm></Trackpoint>
                </Track>
              </Lap>
              <Lap StartTime="2024-05-01T06:10:00Z"><DistanceMeters>499.5</DistanceMeters></Lap>
            </Activity>
          </Activities>
        </TrainingCenterDatabase>
        """;
    var parsed = TrackXmlReaders.ReadTcx(new MemoryStream(Encoding.UTF8.GetBytes(tcx)));
    Equal(parsed.SportText, "Biking", "The first Activity's Sport attribute is the sport text.");
    Equal(parsed.StatedStartUtc, Utc(2024, 5, 1, 6, 0, 5), "The first lap's StartTime is the stated start.");
    Equal(parsed.LapDistance, 2000.0, "The laps' own distances are summed, not the trackpoints'.");
    Equal(parsed.Points.Count, 2, "Both trackpoints are read.");
    Equal(parsed.Points[1].RecordedDistance, 111.2, "A trackpoint's own DistanceMeters is its recorded distance.");
    Equal(parsed.Points[1].HeartRate, 140, "The heart-rate Value of the point is read.");
    Check(parsed.Name is null, "A TCX file has no name of its own; it takes the file name.");
  }

  private static void ReadsTimesWithoutZoneAsUtc()
  {
    Equal(TrackXmlReaders.ParseTime("2024-05-01T08:00:00"), Utc(2024, 5, 1, 8), "A time without a zone designator is UTC.");
    Equal(TrackXmlReaders.ParseTime("2024-05-01T08:00:00.500Z"), Utc(2024, 5, 1, 8).AddMilliseconds(500), "Fractions of a second are kept.");
    Check(TrackXmlReaders.ParseTime("not a time") is null, "A time that cannot be read is none.");
  }

  private static void SportFollowsThePatternOrder()
  {
    Equal(WorkoutSummarizer.SportOf("biking", "run to work", "track"), "running", "run comes before bik in the list, whichever text it is in.");
    Equal(WorkoutSummarizer.SportOf(null, "Mountain-Bike ride", null), "mountain biking", "mountain.?bik matches with a hyphen.");
    Equal(WorkoutSummarizer.SportOf("cross country ski"), "cross-country skiing", "Cross-country skiing comes before skiing.");
    Equal(WorkoutSummarizer.SportOf("Treadmill run"), "treadmill", "Treadmill is tried first.");
    Equal(WorkoutSummarizer.SportOf("Evening swim"), "swimming", "Swimming is matched.");
    Equal(WorkoutSummarizer.SportOf("activity_123", null, "export"), "other", "No match is other.");
  }

  private static ParsedTrack Line(int count, double metresPerStep, double secondsPerStep, Func<int, double?>? elevation = null, Func<int, int?>? heartRate = null)
  {
    var start = new GeoPoint(60, 10);
    var points = new List<TrackPoint>();
    for (var index = 0; index < count; index++)
    {
      var position = North(start, index * metresPerStep);
      points.Add(new TrackPoint(Utc(2024, 6, 1, 8).AddSeconds(index * secondsPerStep), position.Latitude, position.Longitude, elevation?.Invoke(index), heartRate?.Invoke(index), null));
    }

    return new ParsedTrack(TrackFormat.Gpx, "Line", "run", points);
  }

  private static void DistanceSkipsGpsJumpsAndStatedTotalsWin()
  {
    var start = new GeoPoint(60, 10);
    var points = new List<TrackPoint>();
    var metres = new[] { 0.0, 100, 200, 3_200, 3_300 };
    for (var index = 0; index < metres.Length; index++)
    {
      var position = North(start, metres[index]);
      points.Add(new TrackPoint(Utc(2024, 6, 1, 8).AddSeconds(index * 60), position.Latitude, position.Longitude, null, null, null));
    }

    points.Insert(2, new TrackPoint(Utc(2024, 6, 1, 8, 1, 30), 0, 0, null, null, null));
    var parsed = new ParsedTrack(TrackFormat.Gpx, null, null, points);
    var numbers = WorkoutSummarizer.Summarize(parsed, "jump")!;
    Equal(numbers.DistanceMetres, 300, "Steps of 2 km or more are GPS jumps; a position at exactly 0, 0 is ignored.");
    Equal(numbers.PointCount, 6, "Points counts every timed point before simplification.");
    Equal(numbers.FullRoute.Count, 5, "The full tier holds every point with a position.");
    Equal(numbers.FullRoute[^1].MetresAlong, 300, "Metres along count a jump as 0.");

    var stated = WorkoutSummarizer.Summarize(parsed with { Format = TrackFormat.Fit, Session = new TrackSessionTotals(TotalDistance: 5_000) }, "jump")!;
    Equal(stated.DistanceMetres, 5_000, "A total the recorder states (a FIT session) wins over the route.");
    Equal(stated.RouteDistanceMetres, 300, "The route's own distance is kept beside it.");
    var converted = WorkoutSummarizer.Summarize(parsed with { Session = new TrackSessionTotals(TotalDistance: 5_000) }, "jump")!;
    Equal(converted.DistanceMetres, 300, "A total a converting app states comes after the route.");
    var withLaps = WorkoutSummarizer.Summarize(parsed with { LapDistance = 450 }, "jump")!;
    Equal(withLaps.DistanceMetres, 300, "Lap distances come after the route.");
    var indoor = new ParsedTrack(TrackFormat.Tcx, null, null, points.Select(point => point with { Latitude = null, Longitude = null }).ToArray(), LapDistance: 450);
    Equal(WorkoutSummarizer.Summarize(indoor, "laps")!.DistanceMetres, 450, "Without a route the laps' distance counts.");
  }

  private static void AscentAndDescentUseFiveMetreHysteresis()
  {
    Equal(WorkoutSummarizer.Climb([100, 103, 101, 106, 104, 110, 108], up: true), 12.0, "A rise counts once it is 5 m above the last low.");
    Equal(WorkoutSummarizer.Climb([100, 103, 101, 106, 104, 110, 108], up: false), 0.0, "Drops under 5 m do not count.");
    Equal(WorkoutSummarizer.Climb([200, 196, 190, 192, 185, 181], up: false), 17.0, "The way down counts the same way: 10 from 200 to 190, 7 from 192 to 185.");
    Check(WorkoutSummarizer.Climb([100], up: true) is null, "One height gives no climb.");

    var heights = new double[] { 100, 103, 101, 106, 104, 110, 108 };
    var numbers = WorkoutSummarizer.Summarize(Line(heights.Length, 50, 30, index => heights[index]), "hill")!;
    Equal(numbers.AscentMetres, 12, "The workout's ascent uses the same rule.");
    var stated = WorkoutSummarizer.Summarize(Line(heights.Length, 50, 30, index => heights[index]) with { Format = TrackFormat.Fit, Session = new TrackSessionTotals(TotalAscent: 40) }, "hill")!;
    Equal(stated.AscentMetres, 40, "A total ascent the recorder states (barometric) wins.");
    Equal(stated.RouteAscentMetres, 12, "The route's own ascent is kept beside it.");
    var converted = WorkoutSummarizer.Summarize(Line(heights.Length, 50, 30, index => heights[index]) with { Session = new TrackSessionTotals(TotalAscent: 40) }, "hill")!;
    Equal(converted.AscentMetres, 12, "An ascent a converting app states comes after the route's.");
  }

  private static void MovingTimeSkipsPausesAndSlowSteps()
  {
    var start = new GeoPoint(60, 10);
    var steps = new (double Seconds, double Metres)[] { (0, 0), (60, 120), (120, 240), (300, 360), (360, 380), (420, 500) };
    var points = steps.Select(step =>
    {
      var position = North(start, step.Metres);
      return new TrackPoint(Utc(2024, 6, 1, 8).AddSeconds(step.Seconds), position.Latitude, position.Longitude, null, null, null);
    }).ToArray();
    var numbers = WorkoutSummarizer.Summarize(new ParsedTrack(TrackFormat.Gpx, null, null, points), "moving")!;
    // 0–60 and 60–120 move at 2 m/s; 120–300 is a pause over 2 minutes; 300–360 is 0.33 m/s; 360–420 moves.
    Equal(numbers.MovingSeconds, 180, "Moving time sums steps of at most 120 s at 0.5 m/s or more.");
  }

  private static void BestSpeedUsesThirtySecondWindows()
  {
    var start = new GeoPoint(60, 10);
    var speeds = new[] { 3.0, 3, 3, 3, 3, 3, 8, 8, 8, 8, 8, 8, 3, 3, 3, 3 };
    var points = new List<TrackPoint>();
    var metres = 0.0;
    for (var index = 0; index <= speeds.Length; index++)
    {
      var position = North(start, metres);
      points.Add(new TrackPoint(Utc(2024, 6, 1, 8).AddSeconds(index * 5), position.Latitude, position.Longitude, null, null, null));
      if (index < speeds.Length)
      {
        metres += speeds[index] * 5;
      }
    }

    var numbers = WorkoutSummarizer.Summarize(new ParsedTrack(TrackFormat.Gpx, null, null, points), "sprint")!;
    Near(numbers.BestSpeedMetresPerSecond!.Value, 8.0, 0.05, "The best 30-second window is the 8 m/s stretch.");

    var jumped = points.ToList();
    var far = North(start, metres + 5_000);
    jumped.Add(new TrackPoint(points[^1].Utc!.Value.AddSeconds(5), far.Latitude, far.Longitude, null, null, null));
    var withJump = WorkoutSummarizer.Summarize(new ParsedTrack(TrackFormat.Gpx, null, null, jumped), "sprint")!;
    Near(withJump.BestSpeedMetresPerSecond!.Value, 8.0, 0.05, "A GPS jump counts as 0 m and never becomes a best speed.");
  }

  private static void GroundUsesSecondAndNinetyEighthPercentiles()
  {
    var numbers = WorkoutSummarizer.Summarize(Line(100, 10, 10, index => 100 - index), "ground")!;
    Equal(numbers.GroundLowMetres, 3, "The lowest ground is the sorted height at index ⌊n × 0.02⌋.");
    Equal(numbers.GroundHighMetres, 98, "The highest ground is the sorted height at index ⌊n × 0.98⌋ − 1.");
    var single = WorkoutSummarizer.Summarize(Line(1, 10, 10, _ => 55), "ground")!;
    Check(single.GroundLowMetres == 55 && single.GroundHighMetres == 55, "A single height is both the lowest and the highest.");
  }

  private static void HeartRateAndTimesFollowTheReadings()
  {
    var numbers = WorkoutSummarizer.Summarize(Line(4, 10, 60, heartRate: index => 120 + (index * 10)), "hr")!;
    Equal(numbers.HeartRateAverage, 135, "The average heart rate is over the timed readings.");
    Equal(numbers.HeartRateMaximum, 150, "The maximum heart rate is the highest reading.");
    Equal(numbers.StartUtc, Utc(2024, 6, 1, 8), "The start is the first timed point.");
    Equal(numbers.DurationSeconds, 180, "The duration is end minus start.");
    var stated = WorkoutSummarizer.Summarize(Line(4, 10, 60) with { Session = new TrackSessionTotals(AverageHeartRate: 111, MaximumHeartRate: 160) }, "hr")!;
    Check(stated.HeartRateAverage == 111 && stated.HeartRateMaximum == 160, "Without readings the session's values are used.");

    var untimed = new ParsedTrack(TrackFormat.Tcx, null, null, [], StatedStartUtc: Utc(2024, 6, 1, 9));
    var tcx = WorkoutSummarizer.Summarize(untimed, "laps")!;
    Check(tcx.EndUtc == tcx.StartUtc && tcx.DurationSeconds == 0, "A TCX file without timed points ends at its start.");
    var fit = WorkoutSummarizer.Summarize(new ParsedTrack(TrackFormat.Fit, null, null, [], Session: new TrackSessionTotals(Utc(2024, 6, 1, 9), ElapsedSeconds: 600)), "session")!;
    Equal(fit.DurationSeconds, 600, "Without timed points the end is the start plus the stated elapsed time.");
    Check(WorkoutSummarizer.Summarize(new ParsedTrack(TrackFormat.Gpx, null, null, []), "none") is null, "A file with no time gives no workout.");
  }

  private static void SimplifiesAtTwelveMetres()
  {
    // Along the equator, 13 m and 11 m off a straight line.
    var metresPerDegreeLongitude = GeoMath.MetresPerDegreeLongitude;
    GeoPoint At(double east, double north) => new(north / GeoMath.MetresPerDegreeLatitude, east / metresPerDegreeLongitude);
    var kept = WorkoutSummarizer.Simplify([At(0, 0), At(100, 13), At(200, 0)], 12);
    Check(kept.SequenceEqual([0, 1, 2]), "A point 13 m off the line is kept.");
    var dropped = WorkoutSummarizer.Simplify([At(0, 0), At(100, 11), At(200, 0)], 12);
    Check(dropped.SequenceEqual([0, 2]), "A point 11 m off the line is dropped.");
    var nested = WorkoutSummarizer.Simplify([At(0, 0), At(100, 5), At(200, 30), At(300, 0), At(400, 0), At(500, -40), At(600, 0)], 12);
    Check(nested.SequenceEqual([0, 2, 3, 4, 5, 6]), $"Each kept point splits its segment again; kept {string.Join(",", nested)}.");
    Check(WorkoutSummarizer.Simplify([At(0, 0), At(1, 50)], 12).Count == 2, "A route with fewer than 3 points is kept as it is.");
  }

  private static void ThinsToSixHundredPointsPlusTheLast()
  {
    var thinned = WorkoutSummarizer.Thin([.. Enumerable.Range(0, 1_500)]);
    Equal(thinned.Count, 501, "1,500 points thin to every third (k = ⌈1500 ÷ 600⌉) plus the last.");
    Check(thinned[1] == 3 && thinned[^1] == 1_499, "Every k-th point and the last are kept.");
    Equal(WorkoutSummarizer.Thin([.. Enumerable.Range(0, 600)]).Count, 600, "600 points are kept as they are.");
    Equal(WorkoutSummarizer.Thin([.. Enumerable.Range(0, 1_201)]).Count, 401, "When the last point is already a k-th point it is not added twice.");
  }

  private static void SimplifiedPointsCarryHeartRateSinceThePointBefore()
  {
    // A straight line simplifies to its two ends; the end carries the average of every reading after the start.
    var numbers = WorkoutSummarizer.Summarize(Line(5, 20, 10, heartRate: index => 100 + (index * 10)), "hr")!;
    Equal(numbers.SimplifiedRoute.Count, 2, "A straight line keeps its first and last point.");
    Equal(numbers.SimplifiedRoute[0].HeartRate, 100, "The first kept point has the readings up to it.");
    Equal(numbers.SimplifiedRoute[1].HeartRate, 125, "The last kept point averages the readings since the point before.");
    Equal(numbers.SimplifiedRoute[1].Seconds, 40, "Seconds count from the start.");
    Equal(numbers.SimplifiedRoute[1].MetresAlong, 80, "Metres along come from the full track.");
  }

  private static void RouteBlobRoundTripsWithNoneMarkers()
  {
    RoutePoint[] points =
    [
        new(59.9123456, 10.7654321, 0, 12, 120, 0),
        new(-33.8567844, 151.2152967, 3_600, null, null, 12_345),
        new(0.0000001, -179.9999999, 7_200, -5, 255, null),
    ];
    var blob = WorkoutRouteBlob.Encode(points);
    Equal(blob.Length, 5 + (3 * 21), "Each point takes 21 bytes after a 5-byte header.");
    var decoded = WorkoutRouteBlob.Decode(blob);
    for (var index = 0; index < points.Length; index++)
    {
      Near(decoded[index].Latitude, points[index].Latitude, 1e-7, "Latitude keeps 7 decimals.");
      Near(decoded[index].Longitude, points[index].Longitude, 1e-7, "Longitude keeps 7 decimals.");
      Check(decoded[index] with { Latitude = 0, Longitude = 0 } == points[index] with { Latitude = 0, Longitude = 0 }, "Seconds, elevation, heart rate and metres along round-trip, none included.");
    }

    Throws<FormatException>(() => WorkoutRouteBlob.Decode(blob.AsSpan(0, blob.Length - 1)), "A truncated BLOB is refused.");
    var stored = WorkoutRouteBlob.Stored(blob);
    Check(stored.Count == 3 && ReferenceEquals(WorkoutRouteBlob.Encode(stored), blob), "A stored route counts its points from its header and is stored again as its own bytes.");
    Check(stored[1].Seconds == 3_600 && stored.Select(point => point.Seconds).SequenceEqual([0, 3_600, 7_200]), "Its points decode on first use.");
    Throws<FormatException>(() => WorkoutRouteBlob.Stored(blob[..^1]), "A truncated stored route is refused.");
  }

  private static void RoutePositionInterpolatesAndMarksTheEdge()
  {
    var route = new WorkoutRoute([new(60, 10, 0, 100, null, 0), new(60.001, 10, 100, 110, null, 111), new(60.002, 10, 200, null, null, 222)]);
    var middle = route.At(50);
    Near(middle.Position.Latitude, 60.0005, 1e-9, "The position is interpolated linearly in time.");
    Equal(middle.Elevation, 105, "Elevation is interpolated when both points have one.");
    Near(middle.KmAlong, 0.0555, 1e-9, "Distance along is interpolated from metres along.");
    Check(middle.Inside, "A time inside the recording is inside.");
    Check(route.At(150).Elevation is null, "Elevation is none when either point lacks it.");
    Check(route.At(-60).Inside && !route.At(-61).Inside, "A minute of grace applies before the first point.");
    Check(route.At(260).Inside && !route.At(261).Inside, "A minute of grace applies after the last point.");
    Equal(route.At(-500).Position, new GeoPoint(60, 10), "Before the first point the position is the first point.");
    Equal(route.At(900).Position, new GeoPoint(60.002, 10), "After the last point the position is the last point.");
  }

  private static WorkoutSource Source(string key, TrackFormat format, DateTime start, int routePoints, bool heartRate, int? energy = null)
  {
    // Where the route is depends on the moment, not on the source: two copies of a session lie on each other.
    var since = (start - Utc(2024, 6, 1, 8)).TotalSeconds;
    var route = Enumerable.Range(0, routePoints).Select(index => new RoutePoint(60 + ((since + (index * 10)) * 0.0001), 10, index * 10, null, heartRate ? 120 : null, index * 11)).ToArray();
    var numbers = new WorkoutNumbers("running", start, start.AddHours(1), 3_600, 5_000, null, null, null, null, null, null, heartRate ? 120 : null, heartRate ? 150 : null, routePoints, route, route);
    return new WorkoutSource(key, format, key, "app", numbers, 120, energy);
  }

  private static void MergesOneWorkoutPerSession()
  {
    var start = Utc(2024, 6, 1, 8);
    var gpx = Source("a.gpx", TrackFormat.Gpx, start, 10, heartRate: false);
    var tcx = Source("b.tcx", TrackFormat.Tcx, start.AddSeconds(60), 20, heartRate: false);
    var summary = Source("s.csv#1", TrackFormat.SummaryCsv, start.AddSeconds(100), 0, heartRate: false, energy: 420);
    var lone = Source("s.csv#2", TrackFormat.SummaryCsv, start.AddMinutes(20), 0, heartRate: false);
    var nextDay = Source("c.gpx", TrackFormat.Gpx, start.AddDays(1), 5, heartRate: true);
    var ids = 0;
    var workouts = WorkoutSessions.Merge([summary, nextDay, tcx, lone, gpx], new Dictionary<string, string> { ["a.gpx"] = "w-old" }, () => $"w-new-{++ids}");
    Equal(workouts.Count, 3, "Exports within 120 s are one workout; one that starts 20 minutes later stands alone.");
    var first = workouts[0];
    Equal(first.Id, "w-old", "A workout keeps its permanent id when a new source joins it.");
    Equal(first.Richest.SourceKey, "b.tcx", "The source with more route points supplies the numbers.");
    Equal(first.Sources.Count, 3, "The summary joins the tracked session as a source.");
    Equal(first.EnergyKcal, 420, "Energy comes from any source that has it.");
    Equal(workouts[1].Richest.SourceKey, "s.csv#2", "A summary that matches no session becomes a workout of its own.");
    Equal(workouts[2].Id, "w-new-2", "New sessions take new ids.");
    Equal(first.LocalDate, new DateOnly(2024, 6, 1), "The local date is the UTC start plus the offset.");

    var withHeart = Source("d.gpx", TrackFormat.Gpx, start.AddSeconds(30), 10, heartRate: true);
    var merged = WorkoutSessions.Merge([gpx, withHeart], new Dictionary<string, string>(), () => "w").Single();
    Check(merged.Numbers.HeartRateAverage == 120 && merged.Provenance["heartRate"].SourceKey == "d.gpx", "The heart rate comes from the source that has it, whichever source gives the route.");
  }

  private static void ReadsSummaryCsvRows()
  {
    const string csv = "start_time,end_time,meters,climb,calories,type,name,service\n"
        + "2021-06-03-17:42:10,2021-06-03-18:12:10,5012.4,40,350,,Evening,Strava\n"
        + "bad,2021-06-03-18:12:10,1,,,,,\n"
        + "2021-06-04-06:00:00,2021-06-04-06:30:00,,,,,,Gyroscope\n";
    var rows = TrackCsvReaders.ReadSummaries(new StringReader(csv), "me-running-export.csv");
    Equal(rows.Count, 2, "A row whose time cannot be read is skipped.");
    Equal(rows[0].StartUtc, Utc(2021, 6, 3, 17, 42, 10), "Times are read in UTC.");
    Equal(rows[0].Sport, "running", "A running file gives running without the patterns.");
    Equal(rows[0].AppLabel, "Gyroscope (Strava)", "The app label names the service.");
    Equal(rows[1].AppLabel, "Gyroscope", "The exporting app alone when the service is the app itself.");
    Equal(rows[1].Name, "running", "Without name and type the file kind names the row.");
    Equal(rows[0].DistanceMetres, 5_012, "Metres are rounded to whole metres.");
    var source = rows[0].ToSource("file-7", 120);
    Check(source.IsSummary && source.SourceKey == "file-7#1" && !source.Numbers.HasRoute, "A row becomes a summary source without a route.");

    var workouts = TrackCsvReaders.ReadSummaries(new StringReader("start_time,end_time,type,name\n2021-01-01-10:00:00,2021-01-01-11:00:00,Hike,Up the hill\n"), "me-workouts-export.csv");
    Equal(workouts[0].Sport, "hiking", "A workouts file takes the sport from the type and name columns.");
  }

  private static void ReadsVisitTimelinesWithPrecisionFromDecimals()
  {
    const string rond = "Activity,Place,Arrival Time,Departure Time,Time Zone,Latitude,Longitude\n"
        + "Visit,\"Cafe, Oslo\",2024-07-01T10:00:00+02:00,2024-07-01T11:30:00+02:00,Europe/Oslo,59.91234,10.75123\n"
        + "Visit,Beach,2024-07-01 14:00:00,2024-07-01 15:00:00,Europe/Oslo,59.9,10.75\n"
        + "Visit,Nowhere,2024-07-01 16:00:00,2024-07-01 17:00:00,Europe/Oslo,,\n";
    var visits = TrackCsvReaders.ReadVisits(new StringReader(rond), "visits-1");
    Equal(visits.Count, 2, "Rows without a position are skipped.");
    Equal(visits[0].Name, "Cafe, Oslo", "A quoted field may hold a comma.");
    Equal(visits[0].ArrivalUtc, Utc(2024, 7, 1, 8), "A time with an offset is converted to UTC.");
    Equal(visits[0].OffsetMinutes, 120, "The offset in minutes is kept.");
    Equal(visits[0].AccuracyMetres, 1, "Five decimals are precise to about half a metre.");
    Equal(visits[1].ArrivalUtc, Utc(2024, 7, 1, 12), "A time without an offset is read in the file's time zone.");
    Equal(visits[1].OffsetMinutes, 120, "The zone's summer offset is found in the time-zone database.");
    Equal(visits[1].AccuracyMetres, 5_527, "One decimal of latitude is half of 0.1° × 110,540 m.");
    Equal(visits[0].SourceApp, "Rond", "The visit keeps its app.");

    const string camel = "activity,place,arrivalTime,departureTime,timeZone,latitude,longitude\nWalk,,2024-01-02T09:00:00Z,2024-01-02T09:30:00Z,,60.12,11.1234\n";
    var second = TrackCsvReaders.ReadVisits(new StringReader(camel), "visits-2").Single();
    Check(second.Name == "Walk" && second.ArrivalUtc == Utc(2024, 1, 2, 9), "The camel-case columns are read; a missing place falls back to the activity.");
    Check(second.OffsetMinutes is null, "A time in UTC notation without a zone gives no local offset: the zone at the place gives it when read.");
    Equal(second.AccuracyMetres, 553, "Two decimals of latitude give about 553 m.");

    const string export = "Start Time,End Time,Name,Service,Latitude,Longitude\n2024-01-02-09:00:00,2024-01-02-10:00:00,Office,Swarm,59.91,10.75\n";
    var third = TrackCsvReaders.ReadVisits(new StringReader(export), "visits-3").Single();
    Check(third.ArrivalUtc == Utc(2024, 1, 2, 9) && third.OffsetMinutes is null && third.SourceApp == "Gyroscope (Swarm)", "Export visits are in UTC without an offset.");
    var marked = TrackCsvReaders.ReadVisits(new StringReader((char)0xFEFF + export), "visits-3");
    Equal(marked.Single().ArrivalUtc, third.ArrivalUtc, "A byte order mark before the header does not hide its first column.");
  }

  private static void RecognisesCsvKinds()
  {
    Equal(TrackCsvReaders.Recognise("me-cycling-export.csv", "arrivalTime"), TrackFormat.SummaryCsv, "A summary file name wins over the first line.");
    Equal(TrackCsvReaders.Recognise("rond.csv", "Activity,Place,Arrival Time"), TrackFormat.VisitsCsv, "A first line with Arrival Time is a visit timeline.");
    Equal(TrackCsvReaders.Recognise("me-visits-export.csv", "x"), TrackFormat.VisitsCsv, "A visits export is recognised by its name.");
    Check(TrackCsvReaders.Recognise("budget.csv", "date,amount") is null, "Other CSV files are not track files.");
  }

  private static void OffsetsComeFromTheTimeZoneDatabase()
  {
    Equal(StoryTimeZones.OffsetMinutes("Europe/Oslo", Utc(2024, 1, 15, 12)), 60, "Oslo is UTC+1 in winter.");
    Equal(StoryTimeZones.OffsetMinutes("Europe/Oslo", Utc(2024, 7, 15, 12)), 120, "Oslo is UTC+2 in summer.");
    Equal(StoryTimeZones.OffsetMinutes("Europe/Oslo", Utc(2024, 3, 31, 0, 59)), 60, "Summer time starts at 01:00 UTC on the last Sunday of March.");
    Equal(StoryTimeZones.OffsetMinutes("Europe/Oslo", Utc(2024, 3, 31, 1, 0)), 120, "Summer time has started at 01:00 UTC.");
    Equal(StoryTimeZones.OffsetMinutes("America/New_York", Utc(2006, 3, 20, 12)), -300, "US summer time started in April before 2007.");
    Equal(StoryTimeZones.OffsetMinutes("America/New_York", Utc(2007, 3, 20, 12)), -240, "US summer time starts in March from 2007.");
    Equal(StoryTimeZones.OffsetMinutes("Europe/Istanbul", Utc(2017, 1, 15, 12)), 180, "Türkiye has kept UTC+3 all year since 2016.");
    Check(StoryTimeZones.OffsetMinutes("Nowhere/Invented", Utc(2024, 1, 1)) is null, "An unknown zone gives no offset.");
    Equal(StoryTimeZones.ToUtc("Europe/Oslo", Local(2024, 7, 1, 14)), Utc(2024, 7, 1, 12), "A wall-clock time converts to UTC with the zone's rules.");
  }
}
