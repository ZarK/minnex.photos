using System.Text.Json;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using static StoryTestSupport;

internal static class ChapterTests
{
  private static readonly DateOnly Day = new(2024, 8, 3);

  public static void Run()
  {
    PlaceWordWeighsByPhotosWithHomeAsBaseline();
    InferredWordsSayWhereTheyCameFrom();
    PlaceWordRulesPerItem();
    TripDayEventWorkoutsWeatherAndPeople();
    ChildrensAges();
    ShortEventsNeedThirtyPercent();
    StaysNeedHalfTheLabelledItemsAndAMinimum();
    TripsTakeTheirDaysAndLaterTripsWin();
    ChapterIdsAndRuns();
    TitlesSpansAndFolding();
    SummarizesEveryDay();
    SummaryAndTripMetadataChangesPublishTimelineDimensions();
  }

  private static void SummarizesEveryDay()
  {
    var trips = new[] { new StoryTrip("t", "Italy", new DateOnly(2024, 8, 2), new DateOnly(2024, 8, 4)) };
    DayItems[] days =
    [
        new(Day, [new CaptionItem(1, Day, Temperature: 21, Sky: "clear"), new CaptionItem(2, Day, Temperature: 23)], 1),
        new(new DateOnly(2024, 8, 7), [new CaptionItem(3, new DateOnly(2024, 8, 7), WhosePlace: "At home", WhosePlaceBaseline: true)]),
    ];
    var (summaries, chapters) = DaySummaries.Build(days, Context(trips));
    var first = summaries[0];
    Check(first.TripId == "t" && first.TripDay == 2 && first.ChapterKey == "trip:t" && first.ChapterId == "trip:t/2024-08-03", "A trip day knows its trip, its day number and its chapter.");
    Check(first.ExactCount == 2 && first.RoughCount == 1, "Exact and rough counts are kept apart.");
    Check(first.Caption.Any(bit => bit.Kind == CaptionBitKind.TripDay && bit.Text == "Day 2 of Italy"), "The stored caption is the Days layout's, trip day included.");
    Check(first.Caption.Single(bit => bit.Kind == CaptionBitKind.Weather).Temperature == 23, "The day's median temperature is the upper middle of two.");
    Check(summaries[1].ChapterKind == ChapterKind.Everyday && summaries[1].TripId is null, "A day outside trips is everyday.");
    Check(chapters.Select(chapter => chapter.Id).SequenceEqual(summaries.Select(summary => summary.ChapterId)), "Every chapter comes from the day summaries.");
  }

  private static CaptionContext Context(
      IReadOnlyList<StoryTrip>? trips = null,
      Dictionary<string, StoryEvent>? events = null,
      Dictionary<string, StoryWorkout>? workouts = null,
      Dictionary<string, StoryPerson>? people = null) =>
      new(trips ?? [], events ?? [], workouts ?? [], people ?? [], "me");

  private static CaptionItem Whose(int id, string label, bool baseline = false) => new(id, Day, WhosePlace: label, WhosePlaceBaseline: baseline);

  private static CaptionBit? Bit(IReadOnlyList<CaptionBit> bits, CaptionBitKind kind) => bits.SingleOrDefault(bit => bit.Kind == kind);

  private static void PlaceWordWeighsByPhotosWithHomeAsBaseline()
  {
    var beach = Enumerable.Range(0, 12).Select(index => Whose(index, "At home", baseline: true))
        .Concat(Enumerable.Range(100, 4).Select(index => new CaptionItem(index, Day, HasOwnPosition: true, OwnPlaceId: "p-beach", OwnPlaceName: "Huk, Oslo")))
        .ToArray();
    var bit = Bit(DayCaptions.Bits(beach, Context()), CaptionBitKind.Where)!;
    Check(bit.Text == "Huk" && bit.Target == new CaptionTarget(CaptionTargetKind.Place, "p-beach") && bit.InferredSource is null, "4 of 16 at a named beach (25%) names the beach, cut at the comma, as a button to the place.");

    var home = Enumerable.Range(0, 12).Select(index => Whose(index, "At home", baseline: true))
        .Concat(Enumerable.Range(100, 3).Select(index => new CaptionItem(index, Day, HasOwnPosition: true, OwnPlaceId: "p-beach", OwnPlaceName: "Huk, Oslo")))
        .ToArray();
    var homeBit = Bit(DayCaptions.Bits(home, Context()), CaptionBitKind.Where)!;
    Check(homeBit.Text == "At home" && homeBit.Target is null, "3 of 15 (20%) leaves the baseline, which is plain text.");

    var stay = DayCaptions.Bits([Whose(1, "At Anna's place")], Context(), new CaptionChapter(ChapterKind.Stay, StayLabel: "At Anna's place"));
    Check(Bit(stay, CaptionBitKind.Where) is null, "Inside a stay chapter with the same label, the place is left out.");
  }

  private static void InferredWordsSayWhereTheyCameFrom()
  {
    CaptionItem[] inferred =
    [
        new(1, Day, Inferred: InferredPlaceSource.Nearby, InferredLocalName: "Snarøya, Bærum"),
        new(2, Day, Inferred: InferredPlaceSource.Visit, InferredLocalName: "Snarøya, Bærum"),
    ];
    var bit = Bit(DayCaptions.Bits(inferred, Context()), CaptionBitKind.Where)!;
    Check(bit.Text == "Snarøya" && bit.InferredSource == InferredPlaceSource.Nearby && bit.Target is null, "A word only inferred items give is inferred, with the first item's source.");

    var mixed = inferred.Append(new CaptionItem(3, Day, HasOwnPosition: true, OwnPlaceId: "p-snaroya", OwnPlaceName: "Snarøya, Bærum")).ToArray();
    var plain = Bit(DayCaptions.Bits(mixed, Context()), CaptionBitKind.Where)!;
    Check(plain.InferredSource is null && plain.Target?.Id == "p-snaroya", "One item with a position of its own makes the word plain and a button.");
  }

  private static void PlaceWordRulesPerItem()
  {
    var generated = DayCaptions.Bits([new CaptionItem(1, Day, HasOwnPosition: true, Inferred: InferredPlaceSource.Copy, InferredLocalName: "Elsewhere")], Context());
    Check(Bit(generated, CaptionBitKind.Where) is null, "An item with a position of its own whose places are all generated areas gives no word, and does not fall through.");

    var visit = DayCaptions.Bits([new CaptionItem(1, Day, Inferred: InferredPlaceSource.Visit, InferredVisitName: "Gym")], Context());
    Equal(Bit(visit, CaptionBitKind.Where)?.Text, "Gym", "Without a local name, the visit's own name is used.");

    var saved = DayCaptions.Bits([new CaptionItem(1, Day, Inferred: InferredPlaceSource.Nearby, InferredContextOnly: true, InferredLocalName: "Office")], Context());
    Check(Bit(saved, CaptionBitKind.Where) is null, "A place saved while there gives no word.");

    var whoseInferred = DayCaptions.Bits([new CaptionItem(1, Day, WhosePlace: "At Anna's place", WhosePlaceInferred: InferredPlaceSource.Visit)], Context());
    Equal(Bit(whoseInferred, CaptionBitKind.Where)?.InferredSource, InferredPlaceSource.Visit, "A whose-place label from an inferred place is inferred.");
  }

  private static void TripDayEventWorkoutsWeatherAndPeople()
  {
    var trips = new[] { new StoryTrip("t-early", "Sweden", new DateOnly(2024, 7, 30), Day), new StoryTrip("t-italy", "Italy", new DateOnly(2024, 8, 1), new DateOnly(2024, 8, 9)) };
    var events = new Dictionary<string, StoryEvent> { ["e1"] = new("e1", "Anna's party"), ["e2"] = new("e2", "Concert") };
    var workouts = new Dictionary<string, StoryWorkout>
    {
      ["w1"] = new("w1", "running", 10_249),
      ["w2"] = new("w2", "swimming", 150),
      ["w3"] = new("w3", "walking", 5_000),
    };
    var people = new Dictionary<string, StoryPerson>
    {
      ["anna"] = new("anna", "Anna Berg", new DateOnly(2017, 1, 1)),
      ["ben"] = new("ben", "Ben Berg"),
      ["carl"] = new("carl", "Carl Dahl"),
      ["dora"] = new("dora", "Dora Dahl"),
      ["hidden"] = new("hidden", "Hidden Person", Hidden: true),
      ["me"] = new("me", "Me Myself"),
    };
    var special = new SpecialDay("birthday:ben", SpecialDayGroup.Personal, "Ben’s birthday", "Ben’s 40th birthday");
    CaptionItem[] items =
    [
        new(1, Day, [special], ["e2"], WorkoutId: "w2", Temperature: 10, Sky: "rain", PersonIds: ["anna", "me", "hidden", "hidden"]),
        new(2, Day, [special], ["e1"], WorkoutId: "w1", Temperature: 12, Sky: "clear", PersonIds: ["anna", "ben"]),
        new(3, Day, [special], ["e1"], WorkoutId: "w3", Temperature: 13.5, Sky: "clear", PersonIds: ["anna", "ben", "carl"]),
        new(4, Day, [special], ["e1"], Temperature: 20, PersonIds: ["dora", "hidden"]),
    ];
    var bits = DayCaptions.Bits(items, Context(trips, events, workouts, people));
    Check(bits.Select(bit => bit.Kind).SequenceEqual([CaptionBitKind.SpecialDay, CaptionBitKind.TripDay, CaptionBitKind.Event, CaptionBitKind.Workout, CaptionBitKind.Workout, CaptionBitKind.Weather, CaptionBitKind.People]),
        "Bits come in order; the workout kind gives at most two bits.");
    Equal(Bit(bits, CaptionBitKind.SpecialDay)!.Text, "Ben’s 40th birthday", "The special day is the headline.");
    var tripDay = Bit(bits, CaptionBitKind.TripDay)!;
    Check(tripDay.Text == "Day 3 of Italy" && tripDay.Target!.Id == "t-italy", "On a day two trips share, the later trip's day number names it.");
    Equal(Bit(bits, CaptionBitKind.Event)!.Text, "Anna's party", "The event most items belong to.");
    var workoutBits = bits.Where(bit => bit.Kind == CaptionBitKind.Workout).Select(bit => bit.Text).ToArray();
    Check(workoutBits.SequenceEqual(["Swimming", "Running 10.2 km"]), $"Workouts in the order items first name them, a distance only over 200 m; got {string.Join(" | ", workoutBits)}.");
    var weather = Bit(bits, CaptionBitKind.Weather)!;
    Check(weather.Temperature == 14 && weather.Condition == "clear", "The median temperature (the upper middle, 13.5 rounds to 14) and the most common sky.");
    var who = Bit(bits, CaptionBitKind.People)!.People!;
    Check(who.Select(person => person.FirstName).SequenceEqual(["Anna", "Ben", "Carl"]), "The three people named most often, first names, the user and hidden people left out.");
    Equal(who[0].Age, "7", "A child under 18 shows the age on that day.");
    Check(who[1].Age is null, "Without a full birth date there is no age.");

    var withoutBen = items.Select(item => item with { PersonIds = item.PersonIds!.Where(id => id != "ben").ToArray() }).ToArray();
    Check(Bit(DayCaptions.Bits(withoutBen, Context(trips, events, workouts, people)), CaptionBitKind.SpecialDay) is null,
        "A birthday does not head a day whose photos do not have that person in them.");
    var holiday = new SpecialDay("holiday:NO:Constitution Day", SpecialDayGroup.Holiday, "Constitution Day", "Constitution Day");
    Equal(Bit(DayCaptions.Bits(withoutBen.Select(item => item with { SpecialDays = [special, holiday] }).ToArray(), Context(trips, events, workouts, people)), CaptionBitKind.SpecialDay)!.Text,
        "Constitution Day", "Without the birthday person, the next special day heads the day.");
    Check(!SpecialDays.BelongsWith(special, ["anna"]) && SpecialDays.BelongsWith(special, ["ben"]) && SpecialDays.BelongsWith(holiday, null),
        "A photo is of a birthday only with that person in it; other special days belong with any photo.");

    var inTrip = DayCaptions.Bits(items, Context(trips, events, workouts, people), new CaptionChapter(ChapterKind.Trip, "Anna's party"));
    Check(Bit(inTrip, CaptionBitKind.TripDay) is null && Bit(inTrip, CaptionBitKind.Event) is null, "Inside a trip chapter, no trip day, and no event with the trip's title.");
    var inEvent = DayCaptions.Bits(items, Context(trips, events, workouts, people), new CaptionChapter(ChapterKind.Event, EventId: "e1"));
    Check(Bit(inEvent, CaptionBitKind.Event) is null, "Inside the event's own chapter the event is left out.");

    var thinMonth = DayCaptions.Bits([items[0] with { Day = Day.AddDays(1) }, items[1]], Context(trips, events, workouts, people));
    Check(Bit(thinMonth, CaptionBitKind.SpecialDay) is null && Bit(thinMonth, CaptionBitKind.TripDay) is null && Bit(thinMonth, CaptionBitKind.People)!.People!.All(person => person.Age is null),
        "A block over several days has no special day, trip day or ages.");
  }

  private static void ChildrensAges()
  {
    var day = new DateOnly(2024, 8, 3);
    Equal(DayCaptions.AgeOn(day.AddDays(-21), day), "newborn", "Three weeks old is newborn.");
    Equal(DayCaptions.AgeOn(new DateOnly(2023, 10, 3), day), "10 mo", "Ten months old counts whole months.");
    Equal(DayCaptions.AgeOn(new DateOnly(2023, 10, 4), day), "9 mo", "A month is whole only on its day.");
    Equal(DayCaptions.AgeOn(new DateOnly(2022, 8, 3), day), "2", "From two years, whole years.");
    Equal(DayCaptions.AgeOn(new DateOnly(2006, 8, 4), day), "17", "The day before the 18th birthday is still 17.");
    Check(DayCaptions.AgeOn(new DateOnly(2006, 8, 3), day) is null, "From 18 there is no age.");
    Check(DayCaptions.AgeOn(day.AddDays(1), day) is null && DayCaptions.AgeOn(null, day) is null, "Before birth, or without a birth date, there is no age.");
  }

  private static ChapterDayInput Items(DateOnly date, int count, Func<int, ChapterItem> item, int rough = 0) =>
      new(date, Enumerable.Range(0, count).Select(item).ToArray(), rough);

  private static void ShortEventsNeedThirtyPercent()
  {
    var events = new Dictionary<string, StoryEvent>
    {
      ["party"] = new("party", "Party weekend", Start: new DateOnly(2024, 8, 2), End: new DateOnly(2024, 8, 3)),
      ["long"] = new("long", "Long festival", Start: new DateOnly(2024, 8, 1), End: new DateOnly(2024, 8, 16)),
      ["trip"] = new("trip", "Trip event", IsTrip: true, Start: new DateOnly(2024, 8, 1)),
    };
    var three = Chapters.Plan([Items(Day, 10, index => new ChapterItem(index < 3 ? ["party"] : []))], [], events);
    Check(three.Days.Single().Kind == ChapterKind.Event && three.Chapters.Single().Title == "Party weekend", "3 of 10 items in a two-day event make an event chapter.");
    var two = Chapters.Plan([Items(Day, 10, index => new ChapterItem(index < 2 ? ["party"] : []))], [], events);
    Equal(two.Days.Single().Key, "month:2024-08", "2 of 10 do not.");
    var festival = Chapters.Plan([Items(Day, 10, _ => new ChapterItem(["long", "trip"]))], [], events);
    Equal(festival.Days.Single().Kind, ChapterKind.Everyday, "An event of 15 days, or of kind trip, never makes a chapter of its own.");
  }

  private static void StaysNeedHalfTheLabelledItemsAndAMinimum()
  {
    var anna = new ChapterItem(WhosePlace: "At Anna's place");
    var home = new ChapterItem(WhosePlace: "At home", WhosePlaceBaseline: true);
    var none = new ChapterItem();
    var thirty = Chapters.Plan([Items(Day, 40, index => index < 30 ? anna : none)], [], new Dictionary<string, StoryEvent>());
    Check(thirty.Days.Single().Kind == ChapterKind.Stay && thirty.Chapters.Single().Title == "At Anna's place", "One day with 30 items at another person's place makes a stay.");
    var twenty = Chapters.Plan([Items(Day, 20, _ => anna)], [], new Dictionary<string, StoryEvent>());
    Equal(twenty.Days.Single().Kind, ChapterKind.Everyday, "One day with 20 items is too short for a stay.");
    var twoDays = Chapters.Plan([Items(Day, 5, _ => anna), Items(Day.AddDays(3), 5, _ => anna)], [], new Dictionary<string, StoryEvent>());
    Check(twoDays.Chapters.Count == 1 && twoDays.Chapters[0].Kind == ChapterKind.Stay && twoDays.Chapters[0].Days.Count == 2, "Two consecutive photo days with 5 items each are a stay; days without items do not break the run.");
    var baseline = Chapters.Plan([Items(Day, 30, _ => home), Items(Day.AddDays(1), 30, _ => home)], [], new Dictionary<string, StoryEvent>());
    Check(baseline.Days.All(day => day.Kind == ChapterKind.Everyday), "Home, work and school never make a stay.");
    var half = Chapters.Plan([Items(Day, 30, index => index < 15 ? anna : home)], [], new Dictionary<string, StoryEvent>());
    Equal(half.Days.Single().Kind, ChapterKind.Stay, "Half the labelled items at another place is enough.");
    var less = Chapters.Plan([Items(Day, 30, index => index < 14 ? anna : home)], [], new Dictionary<string, StoryEvent>());
    Equal(less.Days.Single().Kind, ChapterKind.Everyday, "Less than half is not.");
  }

  private static void TripsTakeTheirDaysAndLaterTripsWin()
  {
    var trips = new[] { new StoryTrip("a", "Sweden", new DateOnly(2024, 8, 1), Day), new StoryTrip("b", "Italy", Day, new DateOnly(2024, 8, 6)) };
    var plan = Chapters.Plan(
        [Items(new DateOnly(2024, 8, 2), 3, _ => new ChapterItem()), Items(Day, 3, _ => new ChapterItem()), Items(new DateOnly(2024, 8, 5), 0, _ => new ChapterItem(), rough: 2)],
        trips,
        new Dictionary<string, StoryEvent>());
    Equal(plan.Days[0].Key, "trip:a", "A day inside a trip belongs to its chapter.");
    Equal(plan.Days[1].Key, "trip:b", "A day two trips share goes to the trip with the later first day.");
    Equal(plan.Days[2].Key, "trip:b", "A day with only rough-dated items inside a trip takes the trip key.");
    Check(plan.Chapters.Select(chapter => chapter.Title).SequenceEqual(["Sweden", "Italy"]), "Trip chapters take the trip's title.");
  }

  private static void ChapterIdsAndRuns()
  {
    var trips = new[] { new StoryTrip("t", "Italy", new DateOnly(2024, 8, 10), new DateOnly(2024, 8, 12)) };
    var days = new[] { 3, 5, 11, 20, 28 }.Select(day => Items(new DateOnly(2024, 8, day), 2, _ => new ChapterItem())).Reverse().ToArray();
    var plan = Chapters.Plan(days, trips, new Dictionary<string, StoryEvent>());
    Check(plan.Chapters.Select(chapter => chapter.Id).SequenceEqual(["month:2024-08/2024-08-03", "trip:t/2024-08-11", "month:2024-08/2024-08-20"]),
        "An everyday month cut by a trip gives two everyday chapters; an id is the key plus the earliest day.");
    Check(plan.Chapters[0].Title is null && plan.Chapters[0].Days.Count == 2, "Everyday chapters have no stored title.");

    var roughOnly = Chapters.Plan([Items(new DateOnly(1987, 7, 1), 0, _ => new ChapterItem(), rough: 3)], [], new Dictionary<string, StoryEvent>());
    Equal(roughOnly.Days.Single().Key, "month:1987-07", "A day with only rough-dated items outside trips takes the everyday key.");
  }

  private static void TitlesSpansAndFolding()
  {
    Equal(Chapters.EverydayTitle(new DateOnly(2024, 8, 1), new DateOnly(2024, 8, 31), 5), "August 2024", "A chapter covering the whole month is titled by the month.");
    Equal(Chapters.EverydayTitle(new DateOnly(2024, 8, 2), new DateOnly(2024, 8, 30), 21), "August 2024", "More than 20 photo days is titled by the month.");
    Equal(Chapters.EverydayTitle(new DateOnly(2024, 8, 3), new DateOnly(2024, 8, 17), 20), "3–17 August 2024", "Otherwise the span of its days.");
    Equal(Chapters.SpanText(Day, Day), "Sat 3 Aug 2024", "One day.");
    Equal(Chapters.SpanText(new DateOnly(2024, 7, 28), new DateOnly(2024, 8, 4)), "28 Jul – 4 Aug 2024", "Across months.");
    Equal(Chapters.SpanText(new DateOnly(2024, 1, 2), new DateOnly(2023, 12, 28)), "28 Dec 2023 – 2 Jan 2024", "Across years, the earlier day first.");
    Equal(Chapters.DayLabel(Day), "Sat 3 Aug", "A day label.");
    Equal(Chapters.DayLabel(Day, new DateOnly(2024, 7, 30)), "Day 5 · Sat 3 Aug", "A trip day label counts from the trip's first day.");
    Equal(Chapters.FoldedCount(1_200, 200), 10, "perRow = 1200 ÷ 250 = 4.8; round(9.6) = 10.");
    Equal(Chapters.FoldedCount(300, 200), 6, "perRow is at least 3.");
    Check(Chapters.IsFoldable(ChapterKind.Everyday, 11, 10) && !Chapters.IsFoldable(ChapterKind.Everyday, 10, 10) && !Chapters.IsFoldable(ChapterKind.Trip, 500, 10), "Only everyday chapters with more items than the folded count fold.");
    Equal(Chapters.Mostly(["At home", "At home", "At home", null, null, null, null, null, "At work", null]), "mostly at home", "A label on 30% of the items in view.");
    Check(Chapters.Mostly(["At home", "At home", null, null, null, null, null, null, null, null]) is null, "Under 30% there is no mostly.");
  }

  private static void SummaryAndTripMetadataChangesPublishTimelineDimensions()
  {
    using var library = new StoryTestLibrary();
    var facts = new TestStoryFacts();
    library.SetSetting(IntentSettings.HomeCountry, "NO");
    for (var day = 1; day <= 6; day++)
    {
      library.AddItem($"2024-05-{day:00}T12:00:00", lat: 59.91, lon: 10.75);
    }

    var away = new List<string>();
    for (var day = 10; day <= 12; day++)
    {
      var id = library.AddItem($"2024-06-{day:00}T11:00:00", lat: 60.39, lon: 5.32);
      facts.ByItem[id] = new StoryItemFacts(PlaceIds: new[] { "place:bergen" }, PlaceName: "Bryggen, Bergen", CountryCode: "NO");
      away.Add(id);
    }

    facts.Places["place:bergen"] = new TripPlace("Bryggen, Bergen", false);
    var earlyJune = library.AddItem("2024-06-02T09:00:00", lat: 59.91, lon: 10.75);
    var lateJune = library.AddItem("2024-06-15T09:00:00", lat: 59.91, lon: 10.75);
    var forLibrary = JsonSerializer.SerializeToElement(new { derivations = new { wholeLibrary = true }, work = new { wholeLibrary = true, marker = true } });

    var trips = new FindTripsStageExecutor(facts, library.Changes);
    var days = new SummarizeDaysStageExecutor(facts, library.Changes);
    library.RunOnItems(trips, library.AllItems());
    library.RunOnItems(days, library.AllItems());

    // Retitle the domestic trip place without changing trip membership: find_trips publishes trip/event dimensions,
    // and a library-stand-in summarize_days pass publishes day/event dimensions for the updated trip captions.
    facts.Places["place:bergen"] = new TripPlace("Voss", false);
    foreach (var id in away)
    {
      facts.ByItem[id] = new StoryItemFacts(PlaceIds: new[] { "place:bergen" }, PlaceName: "Voss", CountryCode: "NO");
    }

    library.Changes.Clear();
    library.RunOnItems(trips, away);
    Equal(library.Scalar<string>("SELECT title FROM trips;"), "Voss", "The domestic trip takes the updated place title.");
    Check(library.Changes.ItemsOf(StoryFacets.TripDimension).IsSupersetOf(away) && library.Changes.ItemsOf(StoryFacets.EventDimension).IsSupersetOf(away),
        "A trip whose metadata changed without membership changing still publishes its items with trip and event dimensions.");

    library.Changes.Clear();
    library.RunOnItems(days, library.AllItems().Take(1), forLibrary);
    Check(library.Changes.ItemsOf(StoryFacets.DayDimension).IsSupersetOf(away) && library.Changes.ItemsOf(StoryFacets.EventDimension).IsSupersetOf(away),
        "A summarize_days stand-in pass that updates day captions publishes the affected day's items with day and event dimensions.");

    // Negative: repeating both passes with nothing changed publishes nothing.
    library.Changes.Clear();
    library.RunOnItems(trips, away);
    library.RunOnItems(days, library.AllItems().Take(1), forLibrary);
    Equal(library.Changes.All.Count, 0, "Unchanged passes publish nothing.");

    // Isolated chapterChanges path: remove the June 10-12 trip by moving those items home, then seed summarize_days
    // with only the moved items. June 15 (lateJune) is NOT in summaries, but its chapter merges back with June 2
    // (earlyJune), so chapterChanges alone must publish lateJune in day/event dimensions.
    var chapterBefore = library.Scalar<string>("SELECT chapter_id FROM day_summaries WHERE date = '2024-06-15';");
    var earlyChapter = library.Scalar<string>("SELECT chapter_id FROM day_summaries WHERE date = '2024-06-02';");
    Check(chapterBefore != earlyChapter, $"June 15 ({chapterBefore}) starts in a separate chapter from June 2 ({earlyChapter}) while split by the trip.");
    foreach (var id in away)
    {
      library.Execute("UPDATE minnex_items SET latitude = 59.91, longitude = 10.75 WHERE id = $id;", ("$id", id));
      facts.ByItem.Remove(id);
    }

    library.RunOnItems(trips, away);
    library.Changes.Clear();
    library.RunOnItems(days, away);
    var chapterAfter = library.Scalar<string>("SELECT chapter_id FROM day_summaries WHERE date = '2024-06-15';");
    Equal(chapterAfter, earlyChapter, "Removing the mid-month trip merges June 15 back into June 2's chapter.");
    Check(library.Changes.ItemsOf(StoryFacets.DayDimension).Contains(lateJune) && library.Changes.ItemsOf(StoryFacets.EventDimension).Contains(lateJune),
        $"An untouched day ({lateJune}) whose chapter assignment changed without being re-summarized is published in day and event dimensions.");
    Check(earlyJune.Length > 0, "Sanity check on earlyJune item id.");
  }
}
