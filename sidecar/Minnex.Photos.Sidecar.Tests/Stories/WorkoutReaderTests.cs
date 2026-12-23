using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// The workout recordings of many apps, each written for the test from its published layout: what each reader takes
/// from a file (times, offset, sport, stated totals, ids, device) and the quirks of real recordings.
/// </summary>
internal static class WorkoutReaderTests
{
  private static readonly SyntheticRoute Route = new(Utc(2024, 6, 1, 8), 59.9, 10.7, 361);

  public static void Run()
  {
    NamesSportsFromEveryExport();
    ReadsFitIdentityOffsetAndTotals();
    LeavesOutFitFilesThatRecordNoActivity();
    ReadsTcxLapsDeviceAndLeadingSpace();
    ReadsGpx10SegmentsAndDropsPlaceholderPoints();
    TakesTheSportAnAppWroteIntoTheFileName();
    ReadsSuuntoLogsInTheirOwnUnits();
    ReadsGyroscopeRowsWithIdsAndTypes();
    WorksOutHeartRateFromReadings();
  }

  private static TrackFileContext Context(string path, int offset = 120) => new("key-" + Path.GetFileName(path), path, (_, _) => offset);

  private static TrackFileReading Read(TrackFormat format, byte[] bytes, string path, int offset = 120) =>
      TrackFiles.For(format).Read(new MemoryStream(bytes), Context(path, offset));

  private static void NamesSportsFromEveryExport()
  {
    Equal(WorkoutSports.FromName("HKWorkoutActivityTypeHighIntensityIntervalTraining"), "interval training", "HealthKit's type names map with or without the prefix.");
    Equal(WorkoutSports.FromName("cross_country_skiing"), "cross-country skiing", "Snake case names map.");
    Equal(WorkoutSports.FromName("Functional Strength Training"), "strength", "Worded names map.");
    Equal(WorkoutSports.FromName("XCSkiing"), "cross-country skiing", "tapiriik's names map.");
    Equal(WorkoutSports.FromName("Nordic Ski"), "cross-country skiing", "Strava's names map.");
    Equal(WorkoutSports.FromName("lap_swimming"), "swimming", "Garmin's type keys map.");
    Check(WorkoutSports.FromName("Other") is null && WorkoutSports.FromName("Workout") is null && WorkoutSports.FromName("7") is null, "Other, Workout and numbers name no sport.");
    Equal(WorkoutSports.FromFit(1, 45), "treadmill", "A FIT sub-sport refines its sport: indoor running is the treadmill.");
    Equal(WorkoutSports.FromFit(4, 15), "elliptical", "Fitness equipment takes its sub-sport.");
    Equal(WorkoutSports.FromFit(10, 20), "strength", "Training with strength training is strength.");
    Equal(WorkoutSports.FromFit(5, 18), "open water swimming", "Swimming in open water is its own kind.");
    Equal(WorkoutSports.FromFit(2, 0), "cycling", "A generic sub-sport leaves the sport.");
    Equal(WorkoutSports.FromFit(14, 38), "snowboarding", "Snowboarding at a resort is snowboarding, not downhill skiing.");
    Equal(WorkoutSports.FromFit(14, 37), "snowboarding", "Snowboarding in the backcountry is snowboarding, not ski touring.");
    Equal(WorkoutSports.FromFit(13, 37), "ski touring", "Alpine skiing in the backcountry is ski touring.");
    Equal(WorkoutSports.WithPlace("running", indoor: true), "treadmill", "Running indoors is the treadmill.");
    Equal(WorkoutSports.WithPlace("swimming", indoor: false, openWater: true), "open water swimming", "Swimming in open water is open water swimming.");
    Check(WorkoutSports.Compatible("running", "hiking") && WorkoutSports.Compatible("other", "cycling") && !WorkoutSports.Compatible("walking", "interval training"), "Sports of one family, or an unknown sport, can be one session; walking and interval training cannot.");
    Check(WorkoutSports.SpecificityOf("trail running") > WorkoutSports.SpecificityOf("running") && WorkoutSports.SpecificityOf("running") > WorkoutSports.SpecificityOf("other"), "A kind of a sport says more than the sport, and a sport more than other.");
    Equal(WorkoutSports.FromText("Arrow brown grow"), "other", "Short patterns match at word starts: row is not found in arrow.");
    Equal(WorkoutSports.FromText("Supermarket walk"), "walking", "sup is not found in super.");
    Equal(WorkoutSports.FromText("HIIT class"), "interval training", "Interval training is its own sport.");
    Equal(WorkoutSports.FromText("Morning row"), "rowing", "Rowing is its own sport.");
  }

  private static void ReadsFitIdentityOffsetAndTotals()
  {
    var created = Utc(2024, 6, 1, 7, 59, 30);
    var bytes = SyntheticWorkoutExports.Fit(Route, new SyntheticFitOptions(Sport: 1, SubSport: 3, Manufacturer: 1, Serial: 3_900_000_001, TimeCreated: created, LocalOffsetMinutes: 120,
        TotalDistanceMetres: 39_900, TotalAscentMetres: 180, Calories: 900, AverageHeartRate: 139, MaximumHeartRate: 149));
    var parsed = FitReader.Read(bytes);
    Equal(parsed.Sport, "trail running", "The session's sport and sub-sport give the structured sport.");
    Equal(parsed.Identity.Device, "fit:1:3900000001", "The file id's maker and serial number name the device.");
    Equal(parsed.Identity.Recording, "2024-06-01T07:59:30Z", "The file's creation time is the device's id of the recording.");
    Check(parsed.Identity.ExternalIds.SequenceEqual(["fit:1:3900000001:2024-06-01T07:59:30Z"]), "Serial number and creation time together are the recording's external id.");
    Equal(parsed.Identity.RecordedOffsetMinutes, 120, "The activity's local timestamp beside its UTC timestamp gives the offset.");
    Equal(parsed.Origin, SourceOrigin.Device, "A watch maker's FIT file is the device's own file.");
    Check(parsed.Session!.EnergyKcal == 900 && parsed.Session.TotalAscent == 180 && parsed.Session.TotalDistance == 39_900, "Energy, ascent and distance of the session are read.");

    var source = Read(TrackFormat.Fit, bytes, "2024-06-01-080000-Running.fit").Sources.Single();
    Check(source.OffsetMinutes == 120 && source.Traits.OffsetSource == OffsetSource.Recorded, "The recorded offset wins over the import's zone.");
    Check(source.Numbers.DistanceMetres == 39_900 && source.Numbers.AscentMetres == 180 && source.EnergyKcal == 900, "The recorder's totals are the source's.");
    Check(source.Numbers.HeartRateAverage == 139 && source.Numbers.HeartRateMaximum == 149, "The session's stated heart rate is the source's.");
    Check(source.Numbers.RouteDistanceMetres is > 39_000 and < 41_000, "The route's own distance is kept beside the stated one.");
    Check(source.Traits.Stated.DistanceMetres == 39_900 && source.Traits.Stated.HeartRateMaximum == 149, "The stated totals are kept for the merge.");

    var converted = FitReader.Read(SyntheticWorkoutExports.Fit(Route, new SyntheticFitOptions(Manufacturer: 255, LocalOffsetMinutes: -300)));
    Check(converted.Origin == SourceOrigin.Converted && converted.Identity.RecordedOffsetMinutes == -300, "A converter's FIT file (maker 255) is a converted file; a negative offset is read.");
    var serialless = FitReader.Read(SyntheticWorkoutExports.Fit(Route, new SyntheticFitOptions(Serial: null)));
    Check(serialless.Identity.Device is null && serialless.Identity.ExternalIds.Count == 0, "Without a serial number the device and the recording are unknown.");
    var unstated = FitReader.Read(SyntheticWorkoutExports.Fit(Route));
    Check(unstated.Identity.RecordedOffsetMinutes is null, "Without a local timestamp the offset is not recorded.");
  }

  private static void LeavesOutFitFilesThatRecordNoActivity()
  {
    var monitoring = SyntheticWorkoutExports.Fit(Route, new SyntheticFitOptions(FileType: 32));
    Check(!FitReader.Read(monitoring).RecordsActivity, "A FIT file of another type (monitoring) records no activity.");
    var reading = Read(TrackFormat.Fit, monitoring, "garmin_monitoring.fit");
    Check(reading.Sources.Count == 0 && reading.NoWorkoutReason is not null, "It gives no workout, and says why.");
  }

  private static void ReadsTcxLapsDeviceAndLeadingSpace()
  {
    var text = SyntheticWorkoutExports.Tcx(Route, sport: "Biking", lapPoints: 100, device: "Forerunner 935", unitId: "3912345678", leading: "\r\n  \n");
    var parsed = TrackXmlReaders.ReadTcx(new MemoryStream(Encoding.UTF8.GetBytes(text)));
    Equal(parsed.Points.Count, 361, "Blank space before the XML declaration is passed over.");
    Equal(parsed.Sport, "cycling", "The TCX sport names the structured sport.");
    var session = parsed.Session!;
    Check(session.ElapsedSeconds == 3_610 && session.EnergyKcal == 361, "The laps' times and energy are summed.");
    // Laps of 100, 100, 100 and 61 points: heart rates 130..149 repeating, each lap weighted by its time.
    var samples = Route.Samples().Select(sample => sample.HeartRate!.Value).ToArray();
    var laps = samples.Chunk(100).Select(lap => (Seconds: lap.Length * 10.0, Average: Math.Round(lap.Average()))).ToArray();
    var expected = (int)Math.Round(laps.Sum(lap => lap.Seconds * lap.Average) / laps.Sum(lap => lap.Seconds));
    Check(session.AverageHeartRate == expected && session.MaximumHeartRate == 149, $"The laps' heart rate is the time-weighted average ({expected}) and the highest maximum.");
    Check(parsed.Creator == "Forerunner 935" && parsed.Identity.Device == "tcx:Forerunner 935:3912345678", "The recording device's name and unit id are read.");
    Equal(parsed.Identity.Recording, "2024-06-01T08:00:00Z", "The Activity's id is the device's id of the recording.");

    var gzipped = SyntheticWorkoutExports.Gzip(Encoding.UTF8.GetBytes(text));
    var source = Read(TrackFormat.Tcx, gzipped, Path.Combine("export", "activities", "1234.tcx.gz")).Sources.Single();
    Equal(source.Numbers.PointCount, 361, "A compressed TCX with blank space before its declaration reads the same.");
  }

  private static void ReadsGpx10SegmentsAndDropsPlaceholderPoints()
  {
    var text = SyntheticWorkoutExports.Gpx10(Route, segments: 3, pausePoints: 30);
    var parsed = TrackXmlReaders.ReadGpx(new MemoryStream(Encoding.UTF8.GetBytes(text)));
    Check(parsed.Points.Select(point => point.Segment).Distinct().SequenceEqual([0, 1, 2]), "Each track segment is numbered.");
    Check(parsed.Points.All(point => point.Latitude != Route.StartLatitude + 1), "Waypoints are not route points.");
    Equal(parsed.Name, "Session", "The track's name is the workout's; a waypoint's name listed before it is not.");
    var numbers = WorkoutSummarizer.Summarize(parsed, "cardio")!;
    Check(numbers.FullRoute.All(point => point.Latitude != 0), "Placeholder points at 0, 0 are no route points.");
    Equal(numbers.PointCount, 361 - 60 + 3, "Every timed point counts, placeholders included.");
    // 301 positioned points in three segments; the two steps across a pause add nothing.
    var within = (301 - 3) * 111.2;
    Check(Math.Abs(numbers.RouteDistanceMetres!.Value - within) < 200, $"Steps between segments add no distance: {numbers.RouteDistanceMetres} m, about {within:0} m.");
    Check(numbers.MovingSeconds <= (301 - 3) * 10, "The pauses between segments are not moving time.");

    // A point a few seconds before the one listed before it is taken where its time says.
    var jumbled = "<gpx><trk><trkseg>"
        + "<trkpt lat=\"60.000\" lon=\"10\"><time>2024-06-01T08:00:00Z</time></trkpt>"
        + "<trkpt lat=\"60.002\" lon=\"10\"><time>2024-06-01T08:00:20Z</time></trkpt>"
        + "<trkpt lat=\"60.001\" lon=\"10\"><time>2024-06-01T08:00:10Z</time></trkpt>"
        + "<trkpt lat=\"60.003\" lon=\"10\"><time>2024-06-01T08:00:30Z</time></trkpt></trkseg></trk></gpx>";
    var ordered = WorkoutSummarizer.Summarize(TrackXmlReaders.ReadGpx(new MemoryStream(Encoding.UTF8.GetBytes(jumbled))), "jumbled")!;
    Check(ordered.FullRoute.Select(point => point.Seconds).SequenceEqual([0, 10, 20, 30]) && Math.Abs(ordered.RouteDistanceMetres!.Value - 334) <= 1, "Points out of time order are put in order before distances are summed.");
  }

  private static void TakesTheSportAnAppWroteIntoTheFileName()
  {
    Equal(WorkoutSports.FromFileName("2014-03-01_18-30-00_Evening run with friends_StrengthTraining"), "strength", "tapiriik's type at the end of the name wins over words in the activity's name.");
    Equal(WorkoutSports.FromFileName("track2012-05-06-Crosscountry-Holmenkollen-123456"), "cross-country skiing", "SportsTrackLive's sport follows the date.");
    Equal(WorkoutSports.FromFileName("2021-07-01-081500-Indoor Running-Someone’s Apple Watch"), "treadmill", "HealthFit's activity follows the time.");
    Check(WorkoutSports.FromFileName("2014-03-01_18-30-00_Some name_Other") is null && WorkoutSports.FromFileName("activity_12345") is null, "A name type Other, or a name of no known shape, names no sport.");

    var tcx = SyntheticWorkoutExports.Tcx(Route, sport: "Other");
    var reading = Read(TrackFormat.Tcx, Encoding.UTF8.GetBytes(tcx), "2014-03-01_18-30-00_Evening run with friends_Hiking.tcx");
    var source = reading.Sources.Single();
    Check(source.Numbers.Sport == "hiking" && source.Traits.SportStructured, "A TCX file that says Other takes the type in its file name, not the run in the activity's name.");

    var runGap = "<gpx creator=\"RunGap 3.9 with Barometer\"><trk><name>Pool Swim</name><type>Other</type><trkseg><trkpt><time>2019-07-01T08:00:00Z</time></trkpt><trkpt><time>2019-07-01T08:30:00Z</time></trkpt></trkseg></trk></gpx>";
    var swim = Read(TrackFormat.Gpx, Encoding.UTF8.GetBytes(runGap), Path.Combine("RunGap", "export", "2019-07-01_08-00-00_hk_1234567890.gpx")).Sources.Single();
    Check(swim.Numbers.Sport == "swimming" && !swim.Traits.SportStructured, "A GPX type Other leaves the sport to the name's words.");
    Check(swim.Traits.ExternalIds.SequenceEqual(["rungap_hk:1234567890"]), "RunGap's HealthKit number in the file name is an external id.");

    var garmin = Read(TrackFormat.Gpx, Encoding.UTF8.GetBytes(SyntheticTracks.Gpx(Route, creator: "Garmin Connect")), Path.Combine("Garmin Connect", "activity_12345678.gpx")).Sources.Single();
    Check(garmin.Traits.ExternalIds.SequenceEqual(["garmin:12345678"]), "Garmin Connect's activity number in the file name is an external id.");
  }

  private static void ReadsSuuntoLogsInTheirOwnUnits()
  {
    var sml = SyntheticWorkoutExports.SuuntoLog(Route, offsetMinutes: 120);
    var source = Read(TrackFormat.SuuntoLog, Encoding.UTF8.GetBytes(sml), "log-1234.sml", offset: 60).Sources.Single();
    Equal(source.Numbers.StartUtc, Route.StartUtc, "Sample times are UTC.");
    Check(source.OffsetMinutes == 120 && source.Traits.OffsetSource == OffsetSource.Recorded, "The header's local start beside the samples' UTC gives the offset.");
    Check(Math.Abs(source.Numbers.FullRoute[100].Latitude - Route.At(1_000).Latitude) < 1e-7, "Positions in radians are read as degrees.");
    Check(source.Numbers.HeartRateAverage == 144 && source.Numbers.HeartRateMaximum == 180, "Heart rate in beats per second is read per minute.");
    Check(source.EnergyKcal == 500 && source.Numbers.DistanceMetres == 9_876 && source.Numbers.AscentMetres == 77, "Energy in joules becomes kcal; the device's totals are read.");
    Check(source.Numbers.Sport == "trail running" && source.Traits.Device == "suunto:SN-1234" && source.AppLabel == "Suunto Ambit3 Peak", "The activity, device and serial number are read.");
    Check(source.Numbers.FullRoute[0].HeartRate == 130, "Each sample's heart rate is on its route point.");

    // A log whose UTC times are on some samples only: the others are placed by their seconds from the UTC start.
    var sparse = SyntheticWorkoutExports.SuuntoLog(Route, offsetMinutes: 120, utcEvery: 2);
    var mixed = Read(TrackFormat.SuuntoLog, Encoding.UTF8.GetBytes(sparse), "log-4321.sml", offset: 60).Sources.Single();
    Check(mixed.Numbers.StartUtc == Route.StartUtc && mixed.Numbers.EndUtc == Route.EndUtc && mixed.OffsetMinutes == 120, "Samples without a UTC time take the UTC start of the log, not its local start.");

    var local = SyntheticWorkoutExports.SuuntoLog(Route, offsetMinutes: 120, withUtc: false);
    var estimated = Read(TrackFormat.SuuntoLog, Encoding.UTF8.GetBytes(local), "log-5678.sml", offset: 120).Sources.Single();
    Check(estimated.Numbers.StartUtc == Route.StartUtc && estimated.OffsetMinutes == 120 && estimated.Traits.OffsetSource == OffsetSource.Estimated, "A log without UTC times is converted with the import's zone.");
  }

  private static void ReadsGyroscopeRowsWithIdsAndTypes()
  {
    var csv = SyntheticWorkoutExports.GyroscopeCsv("workouts",
    [
        new("7f3c9a10-0000-4000-8000-000000000001", Utc(2021, 3, 1, 17), Utc(2021, 3, 1, 17, 45), "healthkit", Type: "Functional Strength Training"),
        new("7f3c9a10-0000-4000-8000-000000000002", Utc(2021, 3, 2, 17), Utc(2021, 3, 2, 17, 45), "healthkit", Type: "Other"),
    ]);
    var reading = Read(TrackFormat.SummaryCsv, Encoding.UTF8.GetBytes(csv), "gyroscope-someone-workouts-export.csv");
    var strength = reading.Sources[0];
    Check(strength.Numbers.Sport == "strength" && strength.Traits.SportStructured, "A HealthKit type names a structured sport.");
    Check(strength.Traits.ExternalIds.SequenceEqual(["gyroscope:7f3c9a10-0000-4000-8000-000000000001"]) && strength.IsSummary, "The row id is an external id of a summary.");
    Check(reading.Sources[1].Numbers.Sport == "other" && !reading.Sources[1].Traits.SportStructured, "Other names no sport.");
  }

  private static void WorksOutHeartRateFromReadings()
  {
    TrackPoint At(int seconds, int? beats) => new(Utc(2024, 6, 1, 8).AddSeconds(seconds), null, null, null, beats, null);
    var steady = WorkoutSummarizer.Samples([At(0, 100), At(10, 110), At(20, 120), At(30, 250), At(40, 130), At(100, 140)])!;
    Equal(steady.CoveredSeconds, 40, "Steps of up to 30 s between readings count; the 60 s step does not.");
    Equal(steady.Maximum, 140, "A single spike is not the maximum: each reading's median with its neighbours counts.");
    // Weights: half the capped steps around each reading: 5, 10, 10, 10, 20, 15.
    var weighted = ((100 * 5) + (110 * 10) + (120 * 10) + (250 * 10) + (130 * 20) + (140 * 15)) / 70.0;
    Equal(steady.Average, (int)Math.Round(weighted), "The mean is weighted by the time around each reading.");
    Check(WorkoutSummarizer.Samples([At(0, null)]) is null, "Points without heart rate give no readings.");
    Check(WorkoutSummarizer.HeartRate(steady, 150, 180) == (150, 180) && WorkoutSummarizer.HeartRate(steady, null, null) == (steady.Average, steady.Maximum), "A source's stated values come before its readings'.");
    Check(WorkoutSummarizer.CoversSpan(steady, 50) && !WorkoutSummarizer.CoversSpan(steady, 51), "Readings cover a span when they cover 80% of it.");
  }
}
