using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

internal static class WorkoutLinkTests
{
  private static readonly GeoPoint Start = new(60, 10);
  private static readonly DateTime StartUtc = Utc(2024, 6, 1, 8);

  public static void Run()
  {
    LinksItemsWithRealTimesWithinTenMinutes();
    UsesTheItemsOwnOffsetBeforeTheWorkouts();
    MarksEdgePositionsOutsideTheRecording();
    PrefersTheWorkoutWithARoute();
    CorrectsACameraClockTheGpsItemsProve();
    LeavesClocksAloneWithoutEnoughEvidence();
    LeftOutItemsAreNeitherPlacedNorEvidence();
  }

  /// <summary>A three-hour walk due north at 2 m/s, a point every 30 s.</summary>
  private static LinkWorkout Walk(string id = "walk", DateTime? start = null, int offsetMinutes = 120, bool withRoute = true)
  {
    var from = start ?? StartUtc;
    var points = new List<RoutePoint>();
    for (var seconds = 0; seconds <= 3 * 3_600; seconds += 30)
    {
      var position = North(Start, seconds * 2.0);
      points.Add(new RoutePoint(position.Latitude, position.Longitude, seconds, 100 + (seconds / 60), null, seconds * 2));
    }

    return new LinkWorkout(id, from, from.AddHours(3), offsetMinutes, withRoute ? new WorkoutRoute(points) : null);
  }

  /// <summary>The local clock time (at +02:00) a given number of minutes after the walk's start.</summary>
  private static StoryCaptureTime Minutes(double minutes, CaptureSource source = CaptureSource.Camera) =>
      StoryCaptureTime.At(Local(2024, 6, 1, 10).AddMinutes(minutes), source);

  private static void LinksItemsWithRealTimesWithinTenMinutes()
  {
    LinkItem[] items =
    [
        new(1, Minutes(30), null, "Phone"),
        new(2, Minutes(-10), null, "Phone"),
        new(3, Minutes(-10.5), null, "Phone"),
        new(4, Minutes(190), null, "Phone"),
        new(5, Minutes(191), null, "Phone"),
        new(6, StoryCaptureTime.OnDate(new DateOnly(2024, 6, 1)), null, "Phone"),
        new(7, StoryCaptureTime.At(Local(2024, 6, 1, 16)), null, "Phone"),
        new(8, Minutes(40, CaptureSource.FileDate), null, "Phone"),
    ];
    var afternoon = new LinkWorkout("afternoon", Utc(2024, 6, 1, 13, 30), Utc(2024, 6, 1, 14, 30), 120, null);
    var result = WorkoutLinker.Link(items, [Walk(), afternoon]);
    var linked = result.Links.ToDictionary(link => link.ItemId);
    Check(linked.ContainsKey(1) && linked.ContainsKey(2) && linked.ContainsKey(4), "Items within 10 minutes of the span are taken during it, both ends included.");
    Check(!linked.ContainsKey(3) && !linked.ContainsKey(5), "Items more than 10 minutes outside are not.");
    Check(!linked.ContainsKey(6), "A date-only item never links.");
    Check(!linked.ContainsKey(7), "A 16:00:00 stand-in time never links, even inside a workout.");
    Check(!linked.ContainsKey(8), "A file-system time is not a real capture time.");
    var link = linked[1];
    Equal(link.WorkoutId, "walk", "The item links to the workout it was taken during.");
    Near(link.SecondsFromStart, 1_800, 1e-9, "The local clock converts to UTC with the workout's offset.");
    Near(link.KmAlong!.Value, 3.6, 1e-9, "Distance along is the full track's metres along at that time.");
    Near(GeoMath.Metres(link.RoutePosition!.Value, North(Start, 3_600)), 0, 1.2, "The route position is interpolated at the item's time (5 decimals).");
    Equal(link.Elevation, 130, "The elevation is interpolated.");
    Check(!link.Edge && link.OffMetres is null && link.ClockShiftMinutes == 0, "Inside the route, without GPS and without correction.");
  }

  private static void UsesTheItemsOwnOffsetBeforeTheWorkouts()
  {
    // 10:30 at +01:00 is 09:30 UTC: 90 minutes into the walk, not 30.
    var item = new LinkItem(1, StoryCaptureTime.At(Local(2024, 6, 1, 10, 30), CaptureSource.Camera, 60), null, null);
    var link = WorkoutLinker.Link([item], [Walk()]).Links.Single();
    Near(link.SecondsFromStart, 5_400, 1e-9, "An item's own offset turns its clock into UTC.");
  }

  private static void MarksEdgePositionsOutsideTheRecording()
  {
    var gps = North(Start, 150);
    var items = new LinkItem[] { new(1, Minutes(-5), gps, "Phone"), new(2, Minutes(-0.5), null, "Phone") };
    var links = WorkoutLinker.Link(items, [Walk()]).Links.ToDictionary(link => link.ItemId);
    Check(links[1].Edge, "Five minutes before the first route point is outside the recording: an edge photo.");
    Check(!links[2].Edge, "Thirty seconds before is within the minute of grace.");
    Near(links[1].OffMetres!.Value, 150, 1, "An item with its own GPS records its distance to the route position.");
    Check(!links[1].PlacesItem && links[2].PlacesItem, "An edge position never places the item.");
  }

  private static void PrefersTheWorkoutWithARoute()
  {
    var bare = new LinkWorkout("bare", StartUtc.AddMinutes(-30), StartUtc.AddHours(4), 120, null);
    var link = WorkoutLinker.Link([new LinkItem(1, Minutes(30), null, null)], [bare, Walk()]).Links.Single();
    Equal(link.WorkoutId, "walk", "Of two workouts that contain the time, the one with a route wins.");

    var early = Walk("early", StartUtc.AddMinutes(-20));
    var inside = WorkoutLinker.Link([new LinkItem(2, Minutes(-5), null, null)], [Walk(), early]).Links.Single();
    Equal(inside.WorkoutId, "early", "Then the one whose span holds the time without the margin.");
    var both = WorkoutLinker.Link([new LinkItem(3, Minutes(60), null, null)], [Walk(), early]).Links.Single();
    Equal(both.WorkoutId, "early", "Then the earliest start.");
  }

  private static void CorrectsACameraClockTheGpsItemsProve()
  {
    // The camera's clock is 30 minutes slow: its GPS items were taken where the walk was 30 minutes later.
    var items = new List<LinkItem>();
    foreach (var minutes in new[] { 20.0, 50, 80, 110 })
    {
      items.Add(new LinkItem(items.Count + 1, Minutes(minutes), North(Start, (minutes + 30) * 60 * 2), "Camera X"));
    }

    items.Add(new LinkItem(10, Minutes(60), null, "Camera X"));
    items.Add(new LinkItem(11, Minutes(60), null, "Phone"));
    items.Add(new LinkItem(12, Minutes(60), null, "Camera X", HasPlacementOfItsOwn: true));
    var result = WorkoutLinker.Link(items, [Walk()]);
    var correction = result.Corrections.Single();
    Equal(correction.ShiftMinutes, 30, "The whole-minute shift that brings the GPS items onto the route is found.");
    Near(correction.MedianMetresAtZero, 3_600, 2, "Unshifted, the GPS items sit 3.6 km off the route.");
    Near(correction.MedianMetresAtShift, 0, 2, "Shifted, they sit on it.");
    Check(correction.GpsItems == 4 && correction.PlacedItems == 1, "The evidence and the placed items are counted.");
    var links = result.Links.ToDictionary(link => link.ItemId);
    Equal(links[10].ClockShiftMinutes, 30, "The camera's item without GPS takes the correction.");
    Near(links[10].SecondsFromStart, 90 * 60, 1e-9, "Its route time moves by the shift.");
    Near(GeoMath.Metres(links[10].RoutePosition!.Value, North(Start, 90 * 60 * 2)), 0, 1.2, "Its route position moves with it.");
    Equal(links[11].ClockShiftMinutes, 0, "Another camera model keeps its own clock.");
    Equal(links[12].ClockShiftMinutes, 0, "An item with a place of its own is not moved.");
    Equal(links[1].ClockShiftMinutes, 0, "The correction does not move the GPS items.");
  }

  private static void LeavesClocksAloneWithoutEnoughEvidence()
  {
    var two = new List<LinkItem>
    {
      new(1, Minutes(20), North(Start, 50 * 60 * 2), "Camera X"),
      new(2, Minutes(50), North(Start, 80 * 60 * 2), "Camera X"),
      new(3, Minutes(60), null, "Camera X"),
    };
    Check(WorkoutLinker.Link(two, [Walk()]).Corrections.Count == 0, "Two GPS items are not enough to correct a clock.");

    // 80 m off at their own time: under 100 m, the clock is trusted.
    var close = Enumerable.Range(0, 4).Select(index => new LinkItem(index + 1, Minutes(20 + (index * 30)), North(Start, ((20 + (index * 30)) * 60 * 2) + 80), "Camera X")).ToList();
    close.Add(new LinkItem(9, Minutes(60), null, "Camera X"));
    Check(WorkoutLinker.Link(close, [Walk()]).Corrections.Count == 0, "A median under 100 m at its own time keeps the clock.");

    var noRoute = Enumerable.Range(0, 4).Select(index => new LinkItem(index + 1, Minutes(20 + (index * 30)), North(Start, 9_000), "Camera X")).Append(new LinkItem(9, Minutes(60), null, "Camera X")).ToList();
    Check(WorkoutLinker.Link(noRoute, [Walk(withRoute: false)]).Corrections.Count == 0, "A workout without a route corrects nothing.");
  }

  private static void LeftOutItemsAreNeitherPlacedNorEvidence()
  {
    var items = new List<LinkItem>();
    foreach (var minutes in new[] { 20.0, 50, 80 })
    {
      items.Add(new LinkItem(items.Count + 1, Minutes(minutes), North(Start, (minutes + 30) * 60 * 2), "Camera X"));
    }

    items.Add(new LinkItem(4, Minutes(110), North(Start, 140 * 60 * 2), "Camera X", LeftOutOf: ["walk"]));
    items.Add(new LinkItem(10, Minutes(60), null, "Camera X"));
    var result = WorkoutLinker.Link(items, [Walk()]);
    Equal(result.Corrections.Single().GpsItems, 3, "A GPS item the user left out of the workout is not evidence.");
    var leftOut = result.Links.Single(link => link.ItemId == 4);
    Check(leftOut.LeftOut && !leftOut.PlacesItem, "A left-out item keeps its link, marked, and never places.");
  }
}
