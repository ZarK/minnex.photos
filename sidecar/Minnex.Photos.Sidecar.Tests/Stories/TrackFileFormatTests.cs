using System.Text;
using System.Text.Json;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// The track file formats behind <see cref="ITrackFileFormat"/>: which files of a folder each one takes, that the
/// exports Minnex Health replaced (Health Auto Export, Apple Health, Strava, Garmin Connect, Polar Flow and archives of
/// them) are no track files, and recordings that services compress.
/// </summary>
internal static class TrackFileFormatTests
{
  private static readonly SyntheticRoute RunRoute = new(Utc(2024, 6, 1, 7, 59, 55), 60.0, 10.0, 361, HeartRate: null);

  private static readonly SyntheticRoute WalkRoute = new(Utc(2024, 6, 3, 15), 59.9, 10.7, 181, HeartRate: null);

  public static void Run()
  {
    TakesRecordingsAndSummariesAndNothingMinnexHealthReplaced();
    ReadsGzipCompressedRecordings();
  }

  private static void TakesRecordingsAndSummariesAndNothingMinnexHealthReplaced()
  {
    using var library = new StoryTestLibrary();
    var folder = library.TrackFolder;
    var recordings = new[] { "run.gpx", "run.tcx", "run.fit", "run.sml", "run.gpx.gz" }.Select(name => Path.Combine(folder, name)).ToArray();
    foreach (var recording in recordings)
    {
      File.WriteAllText(recording, "x");
    }

    Check(TrackImports.Find([folder]).Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(recordings.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase), "The recordings of a folder are track files.");

    // What the Health app, Strava, Garmin Connect and Polar Flow export is no track file now: Minnex Health holds those workouts.
    var autoSync = Path.Combine(folder, "Health", "AutoSync", "Workouts");
    Directory.CreateDirectory(autoSync);
    var elsewhere = new[]
    {
      Path.Combine(autoSync, "running_20240601_ABC.hae"),
      Path.Combine(folder, "Health", "export.xml"),
      Path.Combine(folder, "Strava", "activities.csv"),
      Path.Combine(folder, "Garmin", "summarizedActivities.json"),
      Path.Combine(folder, "Polar", "training-session-2024-06-01.json"),
    };
    foreach (var file in elsewhere)
    {
      Directory.CreateDirectory(Path.GetDirectoryName(file)!);
      File.WriteAllText(file, "<HealthData></HealthData>");
      Check(TrackFiles.Match(new TrackFileCandidate(file)) is null, $"{Path.GetFileName(file)} is no track file.");
    }

    var archive = Path.Combine(folder, "export.zip");
    using (var stream = File.Create(archive))
    {
      stream.Write(SyntheticWorkoutExports.Zip([("activities/1.gpx", Encoding.UTF8.GetBytes(SyntheticTracks.Gpx(WalkRoute)))]));
    }

    Check(TrackFiles.Match(new TrackFileCandidate(archive)) is null, "An archive of recordings is no track file: its recordings are taken out of it first.");
    Equal(TrackImports.Find([folder]).Count, recordings.Length, "A scan finds the recordings and none of these.");
  }

  /// <summary>Services compress their FIT and GPX files: a .fit.gz or .gpx.gz reads like its plain file.</summary>
  private static void ReadsGzipCompressedRecordings()
  {
    using var library = new StoryTestLibrary();
    var activities = Path.Combine(library.TrackFolder, "export_1234", "activities");
    Directory.CreateDirectory(activities);
    var fit = Path.Combine(activities, "9876543210.fit.gz");
    File.WriteAllBytes(fit, Gzip(SyntheticTracks.Fit(WalkRoute, sport: 2)));
    var gpx = Path.Combine(activities, "1234567890.gpx.gz");
    File.WriteAllBytes(gpx, Gzip(Encoding.UTF8.GetBytes(SyntheticTracks.Gpx(RunRoute, name: "Morning Run", creator: "StravaGPX"))));
    File.WriteAllText(Path.Combine(activities, "notes.txt.gz"), "not a recording");
    Check(TrackImports.Find(new[] { library.TrackFolder }).Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(new[] { gpx, fit }.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase), "Compressed GPX and FIT files are found; other compressed files are not.");
    var read = library.RunOnFiles(new ReadTracksStageExecutor(), new[] { fit, gpx }, OsloJob());
    Check(read.All(result => result.Result.Success), $"Both compressed files are read: {string.Join("; ", read.Select(result => result.Result.ErrorMessage))}");
    Equal(library.Scalar<string>("SELECT sport FROM activity_sources WHERE format = 'fit';"), "cycling", "The FIT session inside the gzip is read.");
    Equal(library.Scalar<string>("SELECT name FROM activity_sources WHERE format = 'fit';"), "9876543210", "A FIT file takes its name without both extensions.");
    Equal(library.Scalar<long>("SELECT point_count FROM activity_sources WHERE format = 'gpx';"), 361L, "The GPX inside the gzip keeps all its points.");
    Equal(library.Scalar<string>("SELECT name FROM activity_sources WHERE format = 'gpx';"), "Morning Run", "A GPX file keeps its own name.");
  }

  private static byte[] Gzip(byte[] bytes)
  {
    using var buffer = new MemoryStream();
    using (var gzip = new System.IO.Compression.GZipStream(buffer, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
    {
      gzip.Write(bytes);
    }

    return buffer.ToArray();
  }

  private static JsonElement OsloJob() => JsonSerializer.SerializeToElement(new { timeZone = "Europe/Oslo" });
}
