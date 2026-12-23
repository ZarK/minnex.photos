using System.Globalization;
using System.Text;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// The logger and app formats of the location history, each written in its own shape (from the published field
/// lists) with made-up positions: OwnTracks, GPSLogger's CSV and GeoJSON, Overland, KML, Arc's two export kinds,
/// and GPX and FIT recordings long enough to be logs rather than workouts. Each is known by its content.
/// </summary>
internal static class LocationReaderTests
{
  private static readonly DateTime Start = Utc(2024, 5, 1, 8);

  public static void Run()
  {
    ReadsOwnTracks();
    ReadsGpsLoggerCsvInAnyDelimiter();
    ReadsGeoJsonAndOverland();
    ReadsKml();
    TellsGpxAndFitLogsFromWorkouts();
    ReadsArcExports();
  }

  private static Fix[] Fixes(int count, int step = 60) => SyntheticLocationExports.Track(Start, 59.9, 10.7, count, step, 30).ToArray();

  private static string WriteFile(string folder, string name, string text)
  {
    var path = Path.Combine(folder, name);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, text);
    return path;
  }

  private static (LocationFileMatch Match, RecordedLocations Read) ReadFile(string path)
  {
    var match = LocationFiles.Match(new LocationFileCandidate(path)) ?? throw new InvalidOperationException($"{Path.GetFileName(path)} is not known as a location history.");
    var records = new RecordedLocations();
    match.Reader.Read(new LocationReadContext(match.ItemPath, LocationFiles.OpenRead, CancellationToken.None), records);
    return (match, records);
  }

  private static long Unix(DateTime utc) => LocationFiles.UnixSeconds(utc);

  private static void ReadsOwnTracks()
  {
    using var library = new StoryTestLibrary();
    var fixes = Fixes(20);
    var rec = WriteFile(library.TrackFolder, Path.Combine("rec", "user", "phone", "2024-05.rec"), SyntheticLocationExports.OwnTracksRec(fixes));
    var (match, read) = ReadFile(rec);
    Equal(match.Reader.Format, LocationFormat.OwnTracks, "A Recorder month file is known by its line format.");
    Equal(read.Points.Count, 20, "Every location payload is a position; the last-will line is passed over.");
    Check(read.Points[0].Point.Utc == Unix(Start) && read.Points[0].Point is { AccuracyMetres: 10, Kind: LocationPointKind.Fused } && read.Points[0].Point.Latitude == 59.9,
        "tst gives the time, acc the accuracy; the fix is the platform's.");
    var json = WriteFile(library.TrackFolder, "owntracks-export.json", SyntheticLocationExports.OwnTracksJson(fixes));
    var fromJson = ReadFile(json).Read;
    Check(fromJson.Points.Select(point => point.Point).SequenceEqual(read.Points.Select(point => point.Point)), "The Recorder's JSON export gives the same positions.");
    Check(LocationFiles.Match(new LocationFileCandidate(WriteFile(library.TrackFolder, "notes.rec", "not a recorder file\n"))) is null, "Another .rec file is not OwnTracks.");
  }

  private static void ReadsGpsLoggerCsvInAnyDelimiter()
  {
    using var library = new StoryTestLibrary();
    var fixes = Fixes(10).Select((fix, index) => index == 3 ? fix with { Accuracy = 900 } : fix).ToArray();
    var comma = WriteFile(library.TrackFolder, "20240501.csv", SyntheticLocationExports.GpsLoggerCsv(fixes, ',', 120));
    var (match, read) = ReadFile(comma);
    Equal(match.Reader.Format, LocationFormat.GpsLoggerCsv, "GPSLogger's CSV is known by its header.");
    Equal(read.Points.Count, 10, "Every row is a position.");
    Check(read.Points[0].Point is { AccuracyMetres: 10, Kind: LocationPointKind.Gps, AltitudeDecimetres: 500 } && read.Points[0].Point.Utc == Unix(Start), "Time in UTC, accuracy, height and the GPS provider are read.");
    Check(read.Points[3].Point.Kind == LocationPointKind.Wifi, "A network fix is Wi-Fi or cell, not GPS.");
    Check(read.Offsets.Count == 10 && read.Offsets[0] == new UtcOffsetChange(Unix(Start), 120) && read.Offsets.All(offset => offset.Minutes == 120), "time_offset gives the phone's offset at each position.");
    var semicolon = WriteFile(library.TrackFolder, "20240501-b.csv", SyntheticLocationExports.GpsLoggerCsv(fixes, ';', 120));
    var fromSemicolon = ReadFile(semicolon).Read;
    Check(fromSemicolon.Points.Select(point => point.Point).SequenceEqual(read.Points.Select(point => point.Point)), "A semicolon file with decimal commas gives the same positions.");
    var rond = WriteFile(library.TrackFolder, "Visit Records.csv", "Activity,Place,Arrival Time,Departure Time,Time Zone,Latitude,Longitude,Tags,Note\n");
    Check(LocationFiles.Match(new LocationFileCandidate(rond)) is null, "A visit CSV stays with the track import.");
  }

  private static void ReadsGeoJsonAndOverland()
  {
    using var library = new StoryTestLibrary();
    var fixes = Fixes(5);
    var geojson = WriteFile(library.TrackFolder, "20240501.geojson", SyntheticLocationExports.GeoJson(fixes));
    var (match, read) = ReadFile(geojson);
    Equal(match.Reader.Format, LocationFormat.GeoJson, "A GeoJSON point log is known by its features.");
    Check(read.Points.Count == 5 && read.Points[4].Point.Utc == Unix(Start.AddMinutes(4)) && read.Points[4].Point.Longitude == 10.7, "Longitude comes first in GeoJSON; the time is a property.");
    var overland = WriteFile(library.TrackFolder, "overland-batch.json", SyntheticLocationExports.Overland(fixes, (Start.AddHours(1), Start.AddHours(2), 59.95, 10.75)));
    var fromOverland = ReadFile(overland).Read;
    Check(fromOverland.Points.Count == 5 && fromOverland.Points[0].Point is { AccuracyMetres: 10, Kind: LocationPointKind.Fused }, "Overland's locations are positions with their accuracy.");
    var visit = fromOverland.Visits.Single();
    Check(visit.ArrivalUtc == Start.AddHours(1) && visit.DepartureUtc == Start.AddHours(2) && visit.Position == new GeoPoint(59.95, 10.75) && visit.AccuracyMetres == 20, "A visit feature is a visit.");
  }

  private static void ReadsKml()
  {
    using var library = new StoryTestLibrary();
    var fixes = Fixes(6);
    var text = SyntheticLocationExports.Kml(fixes, ("Hytta", Start.AddHours(2), Start.AddHours(3), 59.95, 10.75));

    // An export may give more coordinates than times; they pair in order.
    text = text.Replace("</gx:Track>", "<gx:coord>10.8 59.99 0</gx:coord>\n</gx:Track>", StringComparison.Ordinal);
    var kml = WriteFile(library.TrackFolder, "history-2024-05-01.kml", text);
    var (match, read) = ReadFile(kml);
    Equal(match.Reader.Format, LocationFormat.Kml, "A KML location history is known by its track.");
    Check(read.Points.Count == 6 && read.Points[5].Point.Utc == Unix(Start.AddMinutes(5)) && Math.Abs(read.Points[5].Point.Latitude - fixes[5].Latitude) < 1e-7,
        "Each time pairs with the coordinate of its place in the track; the extra coordinate has no time.");
    Check(read.Visits.Single() is { Name: "Hytta" } visit && visit.ArrivalUtc == Start.AddHours(2) && visit.Position == new GeoPoint(59.95, 10.75), "A placemark with a time span and a point is a visit.");
    var move = read.Moves.Single();
    Check(move.StartUtc == Start.AddHours(3) && move.Path is { Count: 2 } && move.End == new GeoPoint(59.95, 10.76), "A placemark with a time span and a line is a move with its path.");
  }

  private static void TellsGpxAndFitLogsFromWorkouts()
  {
    using var library = new StoryTestLibrary();
    var workout = WriteFile(library.TrackFolder, "run.gpx", SyntheticTracks.Gpx(new SyntheticRoute(Start, 59.9, 10.7, 360)));
    Check(LocationFiles.Match(new LocationFileCandidate(workout)) is null && TrackFiles.Match(new TrackFileCandidate(workout)) is not null, "An hour's GPX is a workout for the track import.");
    var log = WriteFile(library.TrackFolder, "trip.gpx", SyntheticTracks.Gpx(new SyntheticRoute(Start, 59.9, 10.7, 13 * 60, StepSeconds: 60, DegreesPerStep: 0.0001, HeartRate: null), creator: "Some Navigation App"));
    var (match, read) = ReadFile(log);
    Check(match.Reader.Format == LocationFormat.GpxLog && read.Points.Count == 13 * 60, "A GPX of 13 hours is a location log, read point by point.");
    Check(read.Points[0].Point is { Kind: LocationPointKind.Gps, AltitudeDecimetres: 1000 } && read.Points[0].Point.Utc == Unix(Start), "Its time, position and height are read.");
    var logger = WriteFile(library.TrackFolder, "20240501.gpx", SyntheticTracks.Gpx(new SyntheticRoute(Start, 59.9, 10.7, 60, HeartRate: null), creator: "GPSLogger 131 - http://gpslogger.mendhak.com/"));
    Equal(LocationFiles.Match(new LocationFileCandidate(logger))?.Reader.Format, LocationFormat.GpxLog, "A logger app's GPX is a location log however short.");

    var smallFit = Path.Combine(library.TrackFolder, "ride.fit");
    File.WriteAllBytes(smallFit, SyntheticTracks.Fit(new SyntheticRoute(Start, 59.9, 10.7, 3_600, StepSeconds: 1)));
    Check(LocationFiles.Match(new LocationFileCandidate(smallFit)) is null, "A FIT file under a megabyte is a workout, never opened to decide.");
    var longFit = Path.Combine(library.TrackFolder, "expedition.fit");
    File.WriteAllBytes(longFit, SyntheticTracks.Fit(new SyntheticRoute(Start, 59.9, 10.7, 15 * 3_600, StepSeconds: 1, DegreesPerStep: 0.00001)));
    var (fitMatch, fitRead) = ReadFile(longFit);
    Check(fitMatch.Reader.Format == LocationFormat.FitLog && fitRead.Points.Count == 15 * 3_600, "A FIT recording of 15 hours is a location log.");
    Check(TrackImports.Find([library.TrackFolder]).Order(StringComparer.Ordinal).SequenceEqual([smallFit, workout], StringComparer.OrdinalIgnoreCase),
        "The track import takes only the workouts; the logs go to the location import.");
    Check(LocationImports.Find([library.TrackFolder]).Order(StringComparer.Ordinal).SequenceEqual(new[] { logger, longFit, log }.Order(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase),
        "The location import takes the logs.");
  }

  private static void ReadsArcExports()
  {
    using var library = new StoryTestLibrary();
    var samples = SyntheticLocationExports.Track(Start, 59.9, 10.7, 3, 60, 5).ToArray();
    var metadata = SyntheticLocationExports.ArcExport(library.TrackFolder, samples, Start, Start.AddHours(1), 59.9001, 10.7001, 7_200);
    var root = Path.GetDirectoryName(metadata)!;
    foreach (var part in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
    {
      Equal(LocationFiles.Match(new LocationFileCandidate(part))?.ItemPath, metadata, $"{Path.GetFileName(part)} is read with the export's metadata.");
    }

    var (match, read) = ReadFile(metadata);
    Equal(match.Reader.Format, LocationFormat.ArcExport, "An Arc Editor export is known by its metadata.");
    Check(read.Points.Count == 2 && read.Points.All(point => point.Point.Kind == LocationPointKind.Fused), "Samples are positions; a disabled sample and one without a position are not.");
    Check(read.Offsets.Contains(new UtcOffsetChange(Unix(Start), 120)), "A sample's seconds from GMT give the offset.");
    var visit = read.Visits.Single();
    Check(visit is { Name: "Café Test", RadiusMetres: 25, AccuracyMetres: 25, PlaceKey: "arc:B0000000-0000-4000-8000-000000000001", UserConfirmed: true, OffsetMinutes: 120 }
          && visit.ArrivalUtc == Start && visit.Position == new GeoPoint(59.9001, 10.7001), "A visit item takes its place's name and zone; a deleted one is left out.");
    Check(read.Moves.Single() is { Mode: "cycling", SourceMode: "4", DistanceMetres: 4201 }, "A trip is a move with the mode of its classified activity type.");

    var day = WriteFile(library.TrackFolder, Path.Combine("Arc", "2024-05-01.json"), SyntheticLocationExports.ArcTimeline(samples, Start, Start.AddHours(1), 59.9001, 10.7001, 3_600));
    var (dayMatch, dayRead) = ReadFile(day);
    Equal(dayMatch.Reader.Format, LocationFormat.ArcTimeline, "An Arc Timeline day export is known by its timeline items.");
    Check(dayRead.Points.Count == 3 && dayRead.Offsets.Contains(new UtcOffsetChange(Unix(Start), 60)), "Its samples are positions with the phone's offset.");
    Check(dayRead.Visits.Single() is { Name: "Hytta", RadiusMetres: 35 } && dayRead.Moves.Single() is { Mode: "driving", DistanceMetres: 30500 }, "A visit takes its place's name; a path is a move.");
    var gzipped = Path.Combine(library.TrackFolder, "Arc", "2024-05-02.json.gz");
    SyntheticLocationExports.WriteGzip(gzipped, SyntheticLocationExports.ArcTimeline(samples, Start, Start.AddHours(1), 59.9001, 10.7001, 3_600));
    Check(ReadFile(gzipped).Read.Points.Count == 3, "A gzip-compressed export is known by the text it holds and read the same.");
  }
}
