using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

internal static class PlaceInTimeTests
{
  private static readonly GeoPoint Home = new(59.9, 10.7);
  private static readonly GeoPoint Beach = new(59.95, 10.6);

  public static void Run()
  {
    RouteComesFirstForRealTimes();
    CopyWithGpsWorksWithoutATime();
    VisitsNeedPrecisePositionsAndTheirOwnOffset();
    NearbyPhotoWithinFifteenMinutes();
    SavedContentIsContextOnly();
    SkipsItemsWithAPositionOrNotHere();
    NamesVisitPositionsFromGpsPhotoCells();
  }

  private static StoryCaptureTime At(int hour, int minute = 0) => StoryTestSupport.At(2024, 7, 1, hour, minute, 7);

  private static IReadOnlyList<LookAlike> NoLookAlikes(long id) => [];

  private static WorkoutLink Route(long itemId, bool edge = false, bool leftOut = false) =>
      new(itemId, "walk", 600, Beach, 5, 1.2, edge, 0, null, leftOut);

  private static InferredPlace? For(IReadOnlyList<InferredPlace> places, long itemId) => places.SingleOrDefault(place => place.ItemId == itemId);

  private static void RouteComesFirstForRealTimes()
  {
    PlaceInTimeItem[] items =
    [
        new(1, At(12)),
        new(2, At(12)),
        new(3, At(12)),
        new(4, StoryCaptureTime.At(Local(2024, 7, 1, 16))),
        new(5, At(12, 5), Gps: Home, PlaceId: "home"),
    ];
    var places = PlaceInTime.Infer(items, [Route(1), Route(2, edge: true), Route(3, leftOut: true), Route(4)], NoLookAlikes, []);
    var route = For(places, 1)!;
    Check(route.How == InferredPlaceSource.Route && route.Position == Beach && route.FromWorkoutId == "walk", "A route position inside the recording places the item first.");
    Check(route.NamePlaceId is null, "A route position takes no place name.");
    Equal(For(places, 2)?.How, InferredPlaceSource.Nearby, "An edge position does not place; the next source (a GPS photo 5 minutes apart) does.");
    Equal(For(places, 3)?.How, InferredPlaceSource.Nearby, "A position from a workout the item was left out of does not place.");
    Check(For(places, 4) is null, "A stand-in time takes no place from a route or a nearby photo.");
    Check(For(places, 5) is null, "An item with GPS of its own is skipped.");

    var copy = PlaceInTime.Infer([new(1, At(12)), new(9, At(3), Gps: Home, PlaceId: "home")], [Route(1)], id => id == 1 ? [new LookAlike(9, 0.99f)] : [], []);
    Equal(For(copy, 1)!.How, InferredPlaceSource.Route, "The route is tried before a copy with GPS.");
  }

  private static void CopyWithGpsWorksWithoutATime()
  {
    PlaceInTimeItem[] items =
    [
        new(1, StoryCaptureTime.At(Local(2024, 7, 1, 16))),
        new(2, StoryCaptureTime.None),
        new(3, StoryCaptureTime.None),
        new(7, At(9), HasPositionOfItsOwn: true),
        new(8, At(9), Gps: Beach, PlaceId: "beach"),
        new(9, At(9), Gps: Home, PlaceId: "home"),
    ];
    IReadOnlyList<LookAlike> Alikes(long id) => id switch
    {
      1 => [new LookAlike(7, 0.99f), new LookAlike(8, 0.97f), new LookAlike(9, 0.96f)],
      2 => [new LookAlike(9, 0.95f)],
      3 => [new LookAlike(9, 0.9499f)],
      _ => [],
    };
    var places = PlaceInTime.Infer(items, [], Alikes, []);
    var first = For(places, 1)!;
    Check(first.How == InferredPlaceSource.Copy && first.FromItemId == 8 && first.NamePlaceId == "beach", "The most similar look-alike with GPS of its own gives the place and its name, whatever the clock says.");
    Equal(For(places, 2)?.Position, Home, "A copy at exactly 0.95 counts, even without any date.");
    Check(For(places, 3) is null, "A look-alike under 0.95 is not a copy.");
  }

  private static void VisitsNeedPrecisePositionsAndTheirOwnOffset()
  {
    Stay VisitStay(string id, int? accuracy, int? offset, int fromHourUtc, int toHourUtc) =>
        new("stay_" + id, id, $"Visit {id}", Utc(2024, 7, 1, fromHourUtc), Utc(2024, 7, 1, toHourUtc), offset, Beach, accuracy);
    PlaceInTimeItem[] items = [new(1, At(12)), new(2, At(20)), new(3, At(23))];
    Stay[] visits =
    [
        VisitStay("rough", 300, 120, 9, 11),
        VisitStay("precise", 40, 120, 9, 11),
        VisitStay("unknown-accuracy", null, null, 18, 20),
        VisitStay("late", 20, 120, 22, 23),
    ];
    var places = PlaceInTime.Infer(items, [], NoLookAlikes, visits);
    var visit = For(places, 1)!;
    Check(visit.How == InferredPlaceSource.Visit && visit.FromVisitId == "precise" && visit.VisitName == "Visit precise", "A visit precise to 250 m whose span holds the item's UTC time places it; a rougher one is skipped.");
    Equal(visit.FromStayId, "stay_precise", "The place names the stay it came from.");
    Equal(For(places, 2)?.FromVisitId, "unknown-accuracy", "A visit without an accuracy counts as precise; without an offset it reads the clock at +01:00.");
    Check(For(places, 3) is null, "23:00 at +02:00 is 21:00 UTC, before the late visit.");
  }

  private static void NearbyPhotoWithinFifteenMinutes()
  {
    PlaceInTimeItem[] items =
    [
        new(1, At(12)),
        new(2, At(15)),
        new(3, At(18, 30)),
        new(10, At(11, 46), Gps: Home, PlaceId: "home"),
        new(11, At(12, 10), Gps: Beach, PlaceId: "beach"),
        new(12, At(15, 16), Gps: Beach),
        new(13, StoryCaptureTime.At(Local(2024, 7, 1, 18, 30), CaptureSource.FileDate), Gps: Beach),
    ];
    var places = PlaceInTime.Infer(items, [], NoLookAlikes, []);
    var nearby = For(places, 1)!;
    Check(nearby.How == InferredPlaceSource.Nearby && nearby.FromItemId == 11 && nearby.MinutesApart == 10, "The GPS photo nearest in local clock time wins, before or after.");
    Equal(nearby.NamePlaceId, "beach", "The place of the GPS photo names the spot.");
    Check(For(places, 2) is null, "A GPS photo 16 minutes apart is too far.");
    Check(For(places, 3) is null, "A GPS photo whose time comes from the file system is not a real time.");
  }

  private static void SavedContentIsContextOnly()
  {
    PlaceInTimeItem[] items = [new(1, At(12), ContentType: "screenshot"), new(2, At(12), ContentType: "landscape"), new(10, At(12, 1), Gps: Home)];
    var places = PlaceInTime.Infer(items, [], NoLookAlikes, []);
    Check(For(places, 1)!.ContextOnly, "A screenshot gets its place as context only.");
    Check(!For(places, 2)!.ContextOnly, "A photo is placed by it.");
  }

  private static void SkipsItemsWithAPositionOrNotHere()
  {
    PlaceInTimeItem[] items = [new(1, At(12), NotHere: true), new(2, At(12), HasPositionOfItsOwn: true), new(3, At(12), Gps: new GeoPoint(0, 0)), new(10, At(12, 1), Gps: Home)];
    var places = PlaceInTime.Infer(items, [], NoLookAlikes, []);
    Check(For(places, 1) is null, "Not here removes the inferred place for good; no other source is tried.");
    Check(For(places, 2) is null, "A place the user gave is a position of its own.");
    Check(For(places, 3)?.How == InferredPlaceSource.Nearby, "GPS at exactly 0, 0 is no position.");
  }

  private static void NamesVisitPositionsFromGpsPhotoCells()
  {
    var gpsItems = new[]
    {
      new PlaceInTimeItem(10, At(3), Gps: new GeoPoint(60.0, 10.0), PlaceId: "centre"),
      new PlaceInTimeItem(11, At(3), Gps: new GeoPoint(60.0 + (2.0 / 300), 10.0), PlaceId: "north"),
    };
    var cells = PlaceInTime.NamingCells.From(gpsItems);
    Equal(cells.PlaceNear(new GeoPoint(60.001, 10.002)), "centre", "A position in a GPS photo's cell of 1/300° × 1/150° takes its place.");
    Equal(cells.PlaceNear(new GeoPoint(60.0 + (1.0 / 300), 10.0)), "centre", "A neighbouring cell counts when the position's own cell has no GPS photo.");
    Check(cells.PlaceNear(new GeoPoint(60.0, 10.0 + (2.0 / 150))) is null, "Two cells away gives no name.");
    Equal(cells.PlaceNear(new GeoPoint(60.0 + (2.0 / 300), 10.0)), "north", "The position's own cell wins over its neighbours.");
  }
}
