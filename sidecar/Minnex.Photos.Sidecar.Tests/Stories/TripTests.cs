using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

internal static class TripTests
{
  private static readonly GeoPoint Home = new(59.91, 10.75);

  public static void Run()
  {
    FindsARunOfItemsAwayFromHome();
    NeedsThreeLocatedItems();
    QuietGapsContinueOnlyNearTheLastItem();
    HomeFallsBackToTheCellWithTheMostPhotoDays();
    LaterTripTakesASharedDay();
    TitlesFollowTheRuleOrder();
    KeepsIdsByItemOverlap();
    KeepsIdsOfTripsThatShareADay();
    CollectsFactsForTheTripPage();
    LegsFoldEachDayIntoStopsInOrder();
  }

  private static void LegsFoldEachDayIntoStopsInOrder()
  {
    var day1 = new DateOnly(2023, 6, 12);
    var day2 = new DateOnly(2023, 6, 13);
    var edinburgh = new GeoPoint(55.95, -3.19);
    var nearEdinburgh = new GeoPoint(55.955, -3.2);
    var pitlochry = new GeoPoint(56.70, -3.73);
    var inverness = new GeoPoint(57.48, -4.22);
    var days = TripLegs.Days(
    [
      ("e", day2, new DateTime(2023, 6, 13, 17, 0, 0), inverness),
      ("a", day1, new DateTime(2023, 6, 12, 10, 0, 0), edinburgh),
      ("c", day2, new DateTime(2023, 6, 13, 9, 0, 0), nearEdinburgh),
      ("d", day2, new DateTime(2023, 6, 13, 12, 0, 0), pitlochry),
      ("b", day1, new DateTime(2023, 6, 12, 15, 0, 0), nearEdinburgh),
    ]);
    Check(days.Count == 2 && days[0].Date == day1 && days[1].Date == day2, "One leg day per day, in date order.");
    Check(days[0].Stops.Count == 1 && days[0].Stops[0].Photos.SequenceEqual(["a", "b"]) && days[0].Metres < 1_000 * 2, "Photos within 15 km of a stop join it, and the stop keeps them.");
    Check(days[1].Stops.Count == 3
            && GeoMath.Metres(days[1].Stops[1].Position, pitlochry) < 1
            && GeoMath.Metres(days[1].Stops[2].Position, inverness) < 1, "A day's stops follow the capture times: Edinburgh, Pitlochry, Inverness.");
    Check(days[1].Metres > 150_000, "A day's metres add up the steps between its photos.");
  }

  private static TripContext Context(
      IReadOnlyList<HomePeriod>? homes = null,
      string? homeCountry = "NO",
      IReadOnlyList<TripEvent>? events = null,
      IReadOnlyList<TripWorkout>? workouts = null,
      IReadOnlyList<PriorTrip>? prior = null,
      Dictionary<string, TripPlace>? places = null) =>
      new(
          homes ?? [new HomePeriod(Home)],
          homeCountry,
          "me",
          id => places is not null && places.TryGetValue(id, out var place) ? place : null,
          code => code switch { "IT" => "Italy", "US" => "the United States", "FR" => "France", "NO" => "Norway", _ => null },
          events,
          workouts,
          prior);

  private static TripItem Item(long id, int day, int hour, GeoPoint? position, string? country = null, string[]? places = null, string[]? people = null, double? temperature = null) =>
      new(id, StoryTestSupport.At(2024, 7, day, hour, 0, 7), position, country, places, people, temperature);

  private static Func<string> Ids()
  {
    var next = 0;
    return () => $"trip-{++next}";
  }

  private static void FindsARunOfItemsAwayFromHome()
  {
    var away = North(Home, 300_000);
    TripItem[] items =
    [
        Item(1, 1, 12, Home),
        Item(2, 2, 9, away),
        Item(3, 2, 15, North(away, 1_000)),
        Item(4, 3, 10, North(away, 5_000)),
        Item(5, 3, 12, null),
        new(6, StoryCaptureTime.OnDate(new DateOnly(2024, 7, 3))),
        new(9, StoryCaptureTime.At(Local(2024, 7, 5, 16)), away),
        new(10, StoryCaptureTime.At(Local(2024, 7, 5, 17, 30, 1)), away),
        new(11, StoryCaptureTime.At(Local(2024, 7, 5, 18, 0, 5)), away),
        new(7, new StoryCaptureTime(Local(2024, 7, 15, 12), CapturePrecision.Month, CaptureSource.User)),
        Item(8, 4, 9, Home),
    ];
    var result = TripFinder.Find(items, Context(), Ids());
    var trip = result.Trips.Single();
    Check(trip.FirstDay == new DateOnly(2024, 7, 2) && trip.LastDay == new DateOnly(2024, 7, 3), "The trip runs from the first to the last away item's day.");
    Equal(trip.Days, 2, "Days count calendar days, both ends included.");
    Equal(trip.PhotoDays, 2, "Photo days count the days with away items.");
    Check(trip.ItemIds.OrderBy(id => id).SequenceEqual([2L, 3, 4, 5, 6]), "A trip holds every dated item of its days, with or without a position, date-only included, rough dates not.");
    Check(!result.TripOfItem.ContainsKey(9) && !result.TripOfItem.ContainsKey(11), "A stand-in time does not take part in finding runs: two real away items after home are no trip.");
    Check(result.TripOfItem.ContainsKey(6) && !result.TripOfItem.ContainsKey(7) && !result.TripOfItem.ContainsKey(1), "Per-item trip ids cover exactly the trip's items.");
    Check(trip.HomeFromRecord && trip.Home == Home, "Home comes from the user's home record.");
  }

  private static void NeedsThreeLocatedItems()
  {
    var away = North(Home, 300_000);
    var result = TripFinder.Find([Item(1, 2, 9, away), Item(2, 2, 12, away), Item(3, 2, 14, North(Home, 40_000))], Context(), Ids());
    Check(result.Trips.Count == 0, "Two away items are not a trip, and an item within 50 km of home is not away.");
  }

  private static void QuietGapsContinueOnlyNearTheLastItem()
  {
    var away = North(Home, 300_000);
    TripItem[] nearby =
    [
        Item(1, 1, 12, away), Item(2, 1, 13, away), Item(3, 1, 14, away),
        Item(4, 5, 12, North(away, 400_000)),
    ];
    Equal(TripFinder.Find(nearby, Context(), Ids()).Trips.Single().LastDay, new DateOnly(2024, 7, 5), "Up to 7 days quiet, within 500 km of the last item, the trip goes on.");

    TripItem[] far =
    [
        Item(1, 1, 12, away), Item(2, 1, 13, away), Item(3, 1, 14, away),
        Item(4, 3, 15, North(away, 600_000)), Item(5, 3, 16, North(away, 600_000)), Item(6, 3, 17, North(away, 600_000)),
    ];
    Equal(TripFinder.Find(far, Context(), Ids()).Trips.Count, 2, "A gap over 48 hours to a place 500 km or more away starts a new trip.");

    TripItem[] quick =
    [
        Item(1, 1, 12, away), Item(2, 1, 13, away), Item(3, 1, 14, away),
        Item(4, 3, 13, North(away, 600_000)),
    ];
    Equal(TripFinder.Find(quick, Context(), Ids()).Trips.Single().LastDay, new DateOnly(2024, 7, 3), "Within 48 hours the trip goes on wherever the next item is.");

    TripItem[] backHome =
    [
        Item(1, 1, 12, away), Item(2, 1, 13, away), Item(3, 1, 14, Home), Item(4, 1, 15, away), Item(5, 1, 16, away), Item(6, 1, 17, away),
    ];
    var split = TripFinder.Find(backHome, Context(), Ids());
    Check(split.Trips.Count == 1 && split.Trips[0].PhotoDays == 1 && split.TripOfItem.Count == 6, "An item back home ends the run; the short run before it is no trip.");
  }

  private static void HomeFallsBackToTheCellWithTheMostPhotoDays()
  {
    var usual = new GeoPoint(63.43, 10.39);
    var items = new List<TripItem>();
    for (var day = 1; day <= 10; day++)
    {
      items.Add(Item(day, day, 12, usual));
    }

    var away = North(usual, 200_000);
    items.Add(Item(100, 20, 10, away));
    items.Add(Item(101, 20, 11, away));
    items.Add(Item(102, 20, 12, away));
    var trip = TripFinder.Find(items, Context(homes: []), Ids()).Trips.Single();
    Check(!trip.HomeFromRecord && trip.Home == usual, "Without a home record, home is the median point of the cell with the most photo days.");
    Check(TripFinder.Find([Item(1, 1, 1, null)], Context(homes: []), Ids()).Trips.Count == 0, "Without any home there are no trips.");
  }

  private static void LaterTripTakesASharedDay()
  {
    var south = North(Home, -400_000);
    var north = North(Home, 400_000);
    TripItem[] items =
    [
        Item(1, 1, 9, south), Item(2, 1, 12, south), Item(3, 2, 8, south),
        Item(4, 2, 20, Home),
        Item(5, 2, 21, north), Item(6, 3, 12, north), Item(7, 3, 13, north),
    ];
    var result = TripFinder.Find(items, Context(), Ids());
    Equal(result.Trips.Count, 2, "Two trips around one evening at home.");
    Equal(result.TripOfItem[3], result.Trips.Single(trip => trip.FirstDay.Day == 2).Id, "A day two trips share belongs to the later one.");
    Equal(result.TripOfItem[4], result.Trips.Single(trip => trip.FirstDay.Day == 2).Id, "Every item of the shared day, the one at home included.");
    Equal(result.TripOfItem[1], result.Trips.Single(trip => trip.FirstDay.Day == 1).Id, "The earlier trip keeps its other days.");
  }

  private static void TitlesFollowTheRuleOrder()
  {
    var far = North(Home, 340_000);
    var context = Context(places: new Dictionary<string, TripPlace> { ["p1"] = new("Sentrum, Trondheim", false) });
    Equal(TripFinder.Title("Summer in Rome", ["IT"], [], Home, far, 340_000, context), "Summer in Rome", "An overlapping trip event names the trip.");
    Equal(TripFinder.Title(null, ["NO", "US", "IT", "FR"], [], Home, far, 340_000, context), "United States and Italy", "Up to two countries abroad, most photographed first, without a leading \"the\".");
    Equal(TripFinder.Title(null, ["NO"], ["p1"], Home, far, 340_000, context), "Trondheim", "Else the last part of the most photographed place's name.");
    Equal(TripFinder.Title(null, [], [], Home, far, 344_999, context), "340 km north of home", "Else the distance rounded to 10 km and the direction from home.");
    Equal(TripFinder.Title(null, [], [], Home, new GeoPoint(Home.Latitude - 1, Home.Longitude - 2), 1_234_000, context), "1,230 km south-west of home", "Eight compass words by the initial bearing; thousands separators.");
    Equal(TripFinder.Title(null, ["NO", "IT"], [], Home, far, 1, Context(homeCountry: null)), "Norway and Italy", "Without a home country, no country is left out.");
    Equal(TripFinder.Title(null, ["FR", "NO"], [], Home, far, 340_000, context, [new TripTown("Chamonix-Mont-Blanc", "FR"), new TripTown("Oslo", "NO")]), "Chamonix-Mont-Blanc, France", "A trip to one country abroad is named by its main town there, with the country.");
    Equal(TripFinder.Title(null, ["IT", "FR"], [], Home, far, 340_000, context, [new TripTown("Rome", "IT")]), "Italy and France", "A trip through several countries is named by the countries.");
    Equal(TripFinder.Title(null, ["NO"], ["p1"], Home, far, 340_000, context, [new TripTown("Østfjord", "NO"), new TripTown("Vestfjord", "NO"), new TripTown("Ålesund", "NO")]), "Østfjord and Vestfjord", "A trip at home is named by its main towns, at most two.");

    var towns = Context(places: new Dictionary<string, TripPlace>
    {
      ["a"] = new("Saga, Østfjord", false, "Østfjord", "NO"),
      ["b"] = new("Vestfjord", false, "Vestfjord", "NO"),
      ["area"] = new("Photo area near 61.1, 7.1", true),
    });
    var there = North(Home, 340_000);
    TripItem[] stay =
    [
      Item(1, 1, 10, there, "NO", ["a"]),
      Item(2, 1, 11, there, "NO", ["a"]),
      Item(3, 1, 12, there, "NO", ["a"]),
      Item(4, 1, 13, there, "NO", ["a"]),
      Item(5, 1, 14, there, "NO", ["b"]),
      Item(6, 1, 15, there, null, ["area"]),
    ];
    Equal(TripFinder.Find(stay, towns, Ids()).Trips.Single().Title, "Østfjord", "A town with under a quarter of the trip's placed photos is not one of its main towns, and unnamed areas do not count.");
  }

  private static void KeepsIdsByItemOverlap()
  {
    var away = North(Home, 300_000);
    TripItem[] items = [Item(1, 2, 9, away), Item(2, 2, 12, away), Item(3, 3, 9, away), Item(4, 3, 12, away)];
    var kept = TripFinder.Find(items, Context(prior: [new PriorTrip("trip-kept", [1, 2, 99])]), Ids()).Trips.Single();
    Equal(kept.Id, "trip-kept", "A trip that shares at least half its items with an earlier trip keeps its id.");
    var renewed = TripFinder.Find(items, Context(prior: [new PriorTrip("trip-old", [1])]), Ids()).Trips.Single();
    Equal(renewed.Id, "trip-1", "A trip that shares less than half its items gets a new id.");
  }

  /// <summary>
  /// Trips that share a day keep their ids when they are found again from what they held: the earlier trip holds only
  /// the items of its own days, and a trip whose every item a later trip of the same first day takes holds none.
  /// </summary>
  private static void KeepsIdsOfTripsThatShareADay()
  {
    var away = North(Home, 300_000);
    var far = North(Home, 900_000);
    TripItem[] items =
    [
      // A long trip, then on its last day home for the evening and away again: a day two trips share.
      Item(1, 2, 9, away), Item(2, 3, 9, away), Item(3, 4, 9, away), Item(4, 5, 8, away), Item(5, 5, 9, away), Item(6, 5, 10, away),
      Item(7, 5, 11, away), Item(8, 5, 12, away), Item(9, 5, 13, away), Item(10, 5, 15, Home),
      Item(11, 5, 18, far), Item(12, 6, 9, far), Item(13, 6, 12, far),
      // Two trips of one morning and one afternoon, the afternoon one going on the next day.
      Item(21, 10, 8, away), Item(22, 10, 9, away), Item(23, 10, 10, away), Item(24, 10, 12, Home),
      Item(25, 10, 14, far), Item(26, 10, 16, far), Item(27, 11, 9, far),
    ];
    var first = TripFinder.Find(items, Context(), Ids());
    Equal(first.Trips.Count, 4, "Each run away from home is a trip.");
    Check(first.TripOfItem.Values.Distinct().Count() == 3, "The morning trip holds no item: the afternoon trip of the same day takes them all.");
    var prior = first.Trips.Select(trip => new PriorTrip(trip.Id, first.TripOfItem.Where(entry => entry.Value == trip.Id).Select(entry => entry.Key).ToArray(), trip.FirstDay, trip.LastDay)).ToArray();
    var again = TripFinder.Find(items, Context(prior: prior), () => "trip-new");
    Check(again.Trips.Select(trip => trip.Id).SequenceEqual(first.Trips.Select(trip => trip.Id)), $"Found again, every trip keeps its id; got {string.Join(", ", again.Trips.Select(trip => trip.Id))}.");
    Check(again.TripOfItem.OrderBy(entry => entry.Key).SequenceEqual(first.TripOfItem.OrderBy(entry => entry.Key)), "And every item stays in its trip.");
  }

  private static void CollectsFactsForTheTripPage()
  {
    var away = North(Home, 300_000);
    var places = new Dictionary<string, TripPlace> { ["area"] = new("Photo area near 62.6° N", true), ["town"] = new("Røros", false) };
    TripItem[] items =
    [
        Item(1, 2, 9, away, "NO", ["area", "town"], ["me", "anna"], 12.4),
        Item(2, 2, 9, North(away, 500), "NO", ["town"], ["anna", "ben"], 18.9),
        Item(3, 2, 12, North(away, 3_000), "NO", ["town"], ["ben"], null),
        Item(4, 3, 10, North(away, 50_000), "SE", null, ["ben"], 7.5),
    ];
    var trip = TripFinder.Find(
        items,
        Context(
            places: places,
            events: [new TripEvent("ev-late", "Later trip", new DateOnly(2024, 7, 10), null), new TripEvent("ev", "Mountain days", new DateOnly(2024, 6, 30), new DateOnly(2024, 7, 2))],
            workouts: [new TripWorkout("w2", new DateOnly(2024, 7, 3), Utc(2024, 7, 3, 6)), new TripWorkout("w1", new DateOnly(2024, 7, 2), Utc(2024, 7, 2, 6)), new TripWorkout("w0", new DateOnly(2024, 7, 1), Utc(2024, 7, 1, 6))]),
        Ids()).Trips.Single();
    Check(trip.Path.Count == 3, "Path points closer than 1 km to the last kept point are dropped.");
    Near(trip.PathMetres, 50_000, 1, "The path length sums the kept points.");
    Near(trip.FarthestMetres, 350_000, 1, "The farthest distance is measured from home.");
    Check(trip.Countries.SequenceEqual(["NO", "SE"]), "Countries are ordered by items, most first.");
    Check(trip.Places.SequenceEqual(["town"]), "Generated areas are not places.");
    Check(trip.People.SequenceEqual(["ben", "anna"]), "People by items, most first, the user's own person left out.");
    Check(trip.TemperatureMin == 7.5 && trip.TemperatureMax == 18.9, "The temperature range covers the trip's items.");
    Check(trip.WorkoutIds.SequenceEqual(["w1", "w2"]), "Workouts whose local start day lies within the trip, in start order.");
    Equal(trip.EventId, "ev", "The first trip event that overlaps the days.");
    Equal(trip.Title, "Mountain days", "The event's title names the trip.");
  }
}
