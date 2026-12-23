using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;
using RondVisit = SyntheticLocationExports.RondVisit;
using RondMovement = SyntheticLocationExports.RondMovement;

/// <summary>
/// A Rond backup: a zip of the app's Core Data store in write-ahead-log mode, whose rows exist only in the log (as
/// a backup taken while the app runs). The reader must apply the log, keep the private copy of the store to
/// itself, and remove it afterwards.
/// </summary>
internal static class RondBackupTests
{
  public const string StoreId = "4F3C2A10-9B7E-4C55-8D2A-6E1F0B9C7A31";

  public static void Run()
  {
    ReadsRowsThatExistOnlyInTheLog();
  }

  /// <summary>Four visits (one merged into another), two movements (one naming the merged visit) at made-up places.</summary>
  public static (IReadOnlyList<RondVisit> Visits, IReadOnlyList<RondMovement> Movements) Store(DateTime day) =>
  (
      [
          new RondVisit(1, "Hjemme", 59.9123456, 10.7654321, day.AddHours(-8), day.AddHours(7), "Europe/Oslo", Accuracy: 18, Activity: "Hjem", Home: true),
          new RondVisit(2, "Kafé", 59.9200000, 10.7500000, day.AddHours(8), day.AddHours(9).AddMinutes(30), "Europe/Oslo", Accuracy: 35, Activity: "Mat"),
          new RondVisit(3, "Kafé", 59.9200100, 10.7500100, day.AddHours(9).AddMinutes(30), day.AddHours(9).AddMinutes(40), "Europe/Oslo", MergedTo: 2),
          new RondVisit(4, null, 59.9500000, 10.8000000, day.AddHours(12), day.AddHours(13), "Europe/London", Accuracy: 60),
      ],
      [
          new RondMovement(1, day.AddHours(7), day.AddHours(8), 3, 1, 3),
          new RondMovement(2, day.AddHours(9).AddMinutes(40), day.AddHours(12), 6, 2, 4),
      ]);

  private static void ReadsRowsThatExistOnlyInTheLog()
  {
    using var library = new StoryTestLibrary();
    var day = Utc(2024, 6, 3);
    var (visits, movements) = Store(day);
    var backup = Path.Combine(library.TrackFolder, "Auto Backups", "20240604_101500.rondbackup");
    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
    var inMainFile = SyntheticLocationExports.RondBackup(backup, StoreId, visits, movements);
    Equal(inMainFile, 0, "The backup's main file alone holds no visit: every row is in the write-ahead log.");

    var match = LocationFiles.Match(new LocationFileCandidate(backup))!;
    Equal(match.Reader.Format, LocationFormat.RondBackup, "A Rond backup is known by its extension.");
    var temporary = Path.GetTempPath();
    var before = Directory.GetDirectories(temporary, "minnex-rond-*").ToHashSet(StringComparer.Ordinal);
    var read = new RecordedLocations();
    match.Reader.Read(new LocationReadContext(backup, LocationFiles.OpenRead, CancellationToken.None), read);
    Check(Directory.GetDirectories(temporary, "minnex-rond-*").All(before.Contains), "The private copy of the store is deleted after reading.");

    Equal(read.Visits.Count, 3, "The visible visits are read from the log; the one merged into another is not.");
    var home = read.Visits[0];
    Check(home is { Device: StoreId, RecordKey: "visit:1", Name: "Hjemme", Kind: "Hjem", SemanticType: "home", RadiusMetres: 75, SourceAccuracyMetres: 18, ZoneName: "Europe/Oslo", UserConfirmed: true },
        "A visit takes its place's name and radius, its category and whether that is home, the raw visit's accuracy and its zone, under the store's id.");
    Check(home.ArrivalUtc == day.AddHours(-8) && home.DepartureUtc == day.AddHours(7) && home.OffsetMinutes == 120 && home.PlaceKey == "rond:1",
        "Times are seconds since 2001 in UTC; the zone gives the offset at arrival.");
    Check(home.Position == new GeoPoint(59.9123456, 10.7654321) && home.AccuracyMetres == 0, "The place's position (not the raw visit's) with the precision of its decimals.");
    Check(read.Visits[2] is { Name: null, OffsetMinutes: 60, ZoneName: "Europe/London", UserConfirmed: false }, "A visit at a place without a name keeps its own zone.");

    Equal(read.Moves.Count, 2, "Both movements are read.");
    var walk = read.Moves[0];
    Check(walk is { Mode: "walking", SourceMode: "type 3", FromVisitKey: "visit:1", ToVisitKey: "visit:2" } && walk.StartUtc == day.AddHours(7),
        "A movement keeps its type and the visits it joins; one naming a merged visit joins the visit it was merged into.");
    Check(read.Moves[1] is { Mode: "flying", FromVisitKey: "visit:2", ToVisitKey: "visit:4" }, "Movement type 6 is flying.");
    Check(read.Offsets.Any(offset => offset.Minutes == 60), "The zones of the visits give offsets.");
  }
}
