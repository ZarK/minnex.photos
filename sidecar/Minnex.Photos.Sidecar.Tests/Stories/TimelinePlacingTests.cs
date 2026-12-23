using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

/// <summary>
/// Placing photos from the location history: the bracketing rule (10 minutes, 2 km, an error of accuracy plus
/// speed times the time to the nearer position of 250 m at most), the coarse rule (30 minutes, 1 km), the order of
/// the sources, and reading a wall-clock time without an offset at the one offset of the day that agrees with itself.
/// </summary>
internal static class TimelinePlacingTests
{
  private static readonly GeoPoint Home = new(59.91, 10.75);
  private static readonly DateTime Noon = Utc(2024, 6, 3, 12);

  public static void Run()
  {
    BracketsTheMomentWithinTenMinutesAndTwoKilometres();
    FallsBackToTheNearestStillPosition();
    ReadsAWallClockAtTheOffsetThatAgreesWithItself();
    TriesTheSourcesInTheDesignsOrder();
  }

  private static long Seconds(DateTime utc) => LocationFiles.UnixSeconds(utc);

  private static LocationPoint At(DateTime utc, GeoPoint position, int accuracy = 10) =>
      LocationPoint.From(Seconds(utc), position.Latitude, position.Longitude, accuracy, null, LocationPointKind.Gps)!.Value;

  private static void BracketsTheMomentWithinTenMinutesAndTwoKilometres()
  {
    // Walking north at 1 m/s with a fix every 4 minutes, then a gap of 12 minutes, then a 3 km jump in 8 minutes.
    var window = new TimelineWindow(
        [
            At(Noon, Home),
            At(Noon.AddMinutes(4), North(Home, 240)),
            At(Noon.AddMinutes(16), North(Home, 300)),
            At(Noon.AddMinutes(24), North(Home, 3_300)),
            At(Noon.AddMinutes(40), North(Home, 3_300), accuracy: 400),
        ],
        []);
    var middle = window.Place(Seconds(Noon.AddMinutes(1)))!.Value;
    Near(GeoMath.Metres(middle.Position, North(Home, 60)), 0, 0.5, "The position between the bracketing fixes is where the time puts it.");
    Check(middle.ErrorMetres == 70 && middle.MinutesApart == 1, "The error is the larger accuracy plus the speed (1 m/s) times the minute to the nearer fix.");
    Check(window.Place(Seconds(Noon.AddMinutes(10))) is null, "Fixes 12 minutes apart bracket nothing.");
    Check(window.Place(Seconds(Noon.AddMinutes(20))) is null, "Fixes 3 km apart bracket nothing.");
    Check(window.Place(Seconds(Noon.AddMinutes(4)))!.Value is { ErrorMetres: 10, MinutesApart: 0 }, "A fix at the moment itself gives its own position and accuracy.");
    Check(window.Place(Seconds(Noon.AddMinutes(40))) is null, "A fix rougher than 250 m at the moment does not place.");

    // Riding at about 4 m/s with fixes 8 minutes apart: 4 minutes from either fix the error is far past 250 m.
    var driving = new TimelineWindow([At(Noon, Home), At(Noon.AddMinutes(8), North(Home, 1_990))], []);
    Check(driving.Place(Seconds(Noon.AddMinutes(4))) is null && driving.Place(Seconds(Noon.AddSeconds(5))) is { ErrorMetres: <= 250 },
        "Fast between sparse fixes the moment is only placed close to a fix.");
    Check(window.Place(Seconds(Noon.AddMinutes(-1))) is null && TimelineWindow.Empty.Place(Seconds(Noon)) is null, "Before the first fix, or without any, nothing is placed.");
  }

  private static void FallsBackToTheNearestStillPosition()
  {
    var window = new TimelineWindow(
        [
            At(Noon, Home, accuracy: 50),
            At(Noon.AddMinutes(45), North(Home, 100), accuracy: 50),
            At(Noon.AddHours(2), North(Home, 10_000)),
            At(Noon.AddHours(2).AddMinutes(40), North(Home, 40_000)),
        ],
        []);
    var still = window.PlaceCoarse(Seconds(Noon.AddMinutes(20)))!.Value;
    Check(still.Position == At(Noon, Home).Position && still.MinutesApart == 20 && still.ErrorMetres < 100, "Staying (100 m in 45 minutes), the nearest fix within 30 minutes places the moment roughly.");
    Check(window.PlaceCoarse(Seconds(Noon.AddMinutes(-31))) is null, "More than 30 minutes from any fix is too far.");
    Check(window.PlaceCoarse(Seconds(Noon.AddHours(2).AddMinutes(20))) is null, "Moving fast (30 km in 40 minutes), 20 minutes from a fix is far past 1 km.");
  }

  private static void ReadsAWallClockAtTheOffsetThatAgreesWithItself()
  {
    // At home in Oslo (+02:00) until 14:00 UTC, then a flight to Helsinki (+03:00) from 15:00 UTC.
    var dayStart = Seconds(Utc(2024, 6, 3));
    var window = new TimelineWindow([], [new UtcOffsetChange(dayStart, 120), new UtcOffsetChange(Seconds(Utc(2024, 6, 3, 15)), 180)]);
    long Local(int hour, int minute = 0) => Seconds(Utc(2024, 6, 3, hour, minute));
    Equal(window.SolveOffset(Local(10)), 120, "10:00 on the clock is 08:00 UTC at +02:00, when +02:00 held.");
    Equal(window.SolveOffset(Local(20)), 180, "20:00 is 17:00 UTC at +03:00, when +03:00 held; 18:00 UTC at +02:00 would not agree.");
    Check(window.SolveOffset(Local(17, 30)) is null, "17:30 agrees with neither: the clock skipped it when the zone changed.");
    Check(new TimelineWindow([], [new UtcOffsetChange(dayStart, 180), new UtcOffsetChange(Seconds(Utc(2024, 6, 3, 15)), 120)]).SolveOffset(Local(17, 30)) is null,
        "Where the clock repeats an hour, both offsets agree and the time is not read.");
    Check(TimelineWindow.Empty.SolveOffset(Local(10)) is null, "Without the day's offsets no time is read.");
  }

  private static void TriesTheSourcesInTheDesignsOrder()
  {
    // Fixes every 2 minutes all day around noon, staying at a friend's from 14:00 to 16:00 (with no fixes then).
    var friend = North(Home, 3_000);
    var fixes = new List<LocationPoint>();
    for (var minute = -60; minute <= 60; minute += 2)
    {
      fixes.Add(At(Noon.AddMinutes(minute), North(Home, (minute + 60) * 10)));
    }

    fixes.Add(At(Noon.AddHours(2), friend));
    fixes.Add(At(Noon.AddHours(4), friend));
    fixes.Add(At(Noon.AddHours(6), North(friend, 50)));
    var dayStart = Seconds(Utc(2024, 6, 3));
    var timeline = new TimelineWindow(fixes, [new UtcOffsetChange(dayStart, 120)]);
    Stay[] stays = [new("stay_friend", "google#e1", "Venn", Noon.AddHours(2), Noon.AddHours(4), 120, friend, 20)];
    StoryCaptureTime Clock(DateTime utc, int? offset = null) => StoryCaptureTime.At(DateTime.SpecifyKind(utc.AddHours(2), DateTimeKind.Unspecified).AddSeconds(3), CaptureSource.Camera, offset);
    PlaceInTimeItem[] items =
    [
        new(1, Clock(Noon)),
        new(2, Clock(Noon.AddHours(3))),
        new(3, Clock(Noon.AddHours(5).AddMinutes(45))),
        new(4, Clock(Noon, offset: 120)),
        new(5, Clock(Noon), ContentType: "screenshot"),
        new(6, StoryCaptureTime.At(Local(2024, 6, 3, 16))),
        new(7, Clock(Noon.AddMinutes(30))),
        new(8, Clock(Noon.AddMinutes(20)), Gps: new GeoPoint(60.5, 11.5), PlaceId: "gps-place"),
        new(9, Clock(Noon.AddMinutes(3))),
    ];
    var places = PlaceInTime.Infer(items, [new WorkoutLink(7, "activity_run", 60, new GeoPoint(59.0, 10.0), null, null, false, 0, null, false)], id => id == 9 ? [new LookAlike(8, 0.97f)] : [], stays, timeline);
    InferredPlace For(long id) => places.Single(place => place.ItemId == id);
    var timed = For(1);
    Check(timed.How == InferredPlaceSource.Timeline && timed.OffsetMinutes == 120 && timed.ErrorMetres <= 250 && GeoMath.Metres(timed.Position, North(Home, 600)) < 5,
        "A photo whose clock has no offset is read at the day's +02:00 and placed between the fixes around it.");
    Check(For(2) is { How: InferredPlaceSource.Visit, FromStayId: "stay_friend", FromVisitId: "google#e1", VisitName: "Venn" }, "Between sparse fixes, the stay places it.");
    Check(For(3) is { How: InferredPlaceSource.CoarseTimeline, MinutesApart: 15 }, "With no stay and no photo near, the nearest still fix places it roughly.");
    Check(For(4) is { How: InferredPlaceSource.Timeline, OffsetMinutes: 120 }, "A clock with its own offset is read at it.");
    Check(For(5) is { ContextOnly: true, How: InferredPlaceSource.Timeline }, "A screenshot takes its place as context only.");
    Check(places.All(place => place.ItemId != 6), "A stand-in time (16:00) is never placed by time.");
    Equal(For(7).How, InferredPlaceSource.Route, "A workout route comes before the location history.");
    Equal(For(9).How, InferredPlaceSource.Copy, "A copy with GPS comes before the location history.");
  }
}
