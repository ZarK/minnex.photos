using Minnex.Photos.Sidecar;

internal static class FacetQueryTests
{
  public static void Run()
  {
    CountsCascadeOverEveryOtherDimension();
    LeavingOutAloneKeepsEverythingElse();
    LeavingOutAValueDropsItemsWithItAndAnythingElse();
    GroupedDimensionsWidenWithinAGroupAndNarrowAcross();
    SensitiveDimensionKeepsVeiledItemsOutUntilARowIsChosen();
    HiddenPeopleStayOutUntilAskedFor();
    SelectionStatesAndTransitionsFollowTheFilterPanel();
    RowsKeepTheirSetAcrossSelections();
    ScopeNarrowsBeforeEverySelection();
    MissingValuesAndDimensionsMatchNothing();
    CaptureKeysKeepTheDayAndPutDateOnlyLast();
    OrdersByCaptureTimeWithDateOnlyAndUndatedRules();
    CutsDateSectionsByYearMonthAndDay();
    FoldsStacksAtTheirFirstMemberWithTheBestCover();
    GroupsSearchResultsIntoMatchTiers();
    GroupsByTheValuesItemsHold();
    SuggestsValuesByPrefixThenCount();
    DatesFileRoughDatesUnderTheKnownLevel();
    RejectsABatchWithUnknownValuesWithoutChangingAnything();
    StopsASupersededQuery();
    MatchesTheReferenceOnRandomLibraries();
  }

  /// <summary>
  /// People: Anna, Ben, the hidden Cleo and Dag, and "Nobody named". Places: Italy (Rome, Florence),
  /// Spain (Madrid) and "No place yet". Workouts, Weather (grouped), Details (each value its own
  /// group) and Sensitive (grouped, keeping blurred and hidden items out by default).
  /// </summary>
  private static FacetTestLibrary SmallWorld()
  {
    var library = new FacetTestLibrary();
    var people = library.AddDimension(new FacetDimensionDefinition("person", "People", "Person", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued | FacetDimensionOptions.HiddenValuesVeilItems, FacetPresentation.Faces));
    people.Add("person:anna", "Anna");
    people.Add("person:ben", "Ben");
    people.Add("person:cleo", "Cleo", flags: FacetNodeFlags.Hidden);
    people.Add("person:dag", "Dag", flags: FacetNodeFlags.Hidden);
    people.Add("person:none", "Nobody named", order: 1000, flags: FacetNodeFlags.Missing);
    var places = library.AddDimension(new FacetDimensionDefinition("place", "Places", "Place", FacetDimensionKind.Hierarchy, FacetDimensionOptions.MultiValued));
    places.Add("place:italy", "Italy");
    places.Add("place:rome", "Rome", "place:italy");
    places.Add("place:florence", "Florence", "place:italy");
    places.Add("place:spain", "Spain");
    places.Add("place:madrid", "Madrid", "place:spain");
    places.Add("place:none", "No place yet", order: 1000, flags: FacetNodeFlags.Missing);
    var workouts = library.AddDimension(new FacetDimensionDefinition("workout", "Workouts", "Workout", FacetDimensionKind.Hierarchy));
    workouts.Add("workout:running", "Running");
    workouts.Add("workout:run1", "Tue 3", "workout:running");
    workouts.Add("workout:cycling", "Cycling");
    workouts.Add("workout:ride1", "Sat 7", "workout:cycling");
    var weather = library.AddDimension(new FacetDimensionDefinition("weather", "Weather", "Weather", FacetDimensionKind.Grouped, FacetDimensionOptions.NaturalOrder | FacetDimensionOptions.MultiValued));
    weather.Add("weather:cond", "Conditions", order: 1);
    weather.Add("weather:rain", "Rain", "weather:cond");
    weather.Add("weather:snow", "Snow", "weather:cond");
    weather.Add("weather:clear", "Clear", "weather:cond");
    weather.Add("weather:temp", "Temperature", order: 2);
    weather.Add("weather:cold", "Cold", "weather:temp");
    weather.Add("weather:warm", "Warm", "weather:temp");
    var details = library.AddDimension(new FacetDimensionDefinition("detail", "Details", "Detail", FacetDimensionKind.Grouped, FacetDimensionOptions.MultiValued));
    details.Add("detail:burst", "Bursts", order: 1);
    details.Add("detail:scan", "Scans and prints", order: 2);
    details.Add("detail:gps", "Has GPS", order: 3);
    var sensitive = library.AddDimension(new FacetDimensionDefinition("sensitive", "Sensitive", "Sensitive", FacetDimensionKind.Grouped, FacetDimensionOptions.NaturalOrder | FacetDimensionOptions.MultiValued));
    sensitive.Add("sensitive:state", "State", order: 1);
    sensitive.Add("sensitive:not", "Not sensitive", "sensitive:state", 1);
    sensitive.Add("sensitive:blurred", "Blurred", "sensitive:state", 2);
    sensitive.Add("sensitive:hidden", "Hidden", "sensitive:state", 3);
    sensitive.Add("sensitive:category", "Category", order: 2);
    sensitive.Add("sensitive:exposure", "Partial exposure", "sensitive:category");
    sensitive.DefaultExclusions.AddRange(new[] { "sensitive:blurred", "sensitive:hidden" });

    var day = new DateOnly(2024, 5, 17);
    long At(int ordinal) => CaptureSortKey.From(day.AddDays(ordinal), new TimeOnly(12, 0));
    library.AddItem(0, At(0)).With("person", "person:anna").With("place", "place:rome").With("workout", "workout:run1").With("weather", "weather:rain", "weather:cold").With("detail", "detail:burst").With("sensitive", "sensitive:not");
    library.AddItem(1, At(1)).With("person", "person:anna", "person:ben").With("place", "place:florence").With("weather", "weather:snow", "weather:cold").With("sensitive", "sensitive:not");
    library.AddItem(2, At(2)).With("person", "person:ben").With("place", "place:madrid").With("workout", "workout:ride1").With("weather", "weather:clear", "weather:warm").With("detail", "detail:gps").With("sensitive", "sensitive:not");
    library.AddItem(3, At(3)).With("person", "person:none").With("place", "place:rome", "place:madrid").With("weather", "weather:rain", "weather:warm").With("detail", "detail:scan", "detail:gps").With("sensitive", "sensitive:not");
    library.AddItem(4, At(4)).With("person", "person:cleo").With("place", "place:rome").With("sensitive", "sensitive:not");
    library.AddItem(5, At(5)).With("person", "person:cleo", "person:dag").With("sensitive", "sensitive:not");
    library.AddItem(6, At(6)).With("person", "person:anna").With("weather", "weather:rain").With("sensitive", "sensitive:blurred", "sensitive:exposure");
    library.AddItem(7, At(7)).With("person", "person:ben").With("place", "place:spain").With("sensitive", "sensitive:hidden");
    library.AddItem(8, At(8)).With("person", "person:none").With("place", "place:none").With("sensitive", "sensitive:not");
    library.AddItem(9, At(9)).With("person", "person:anna", "person:cleo").With("place", "place:florence").With("sensitive", "sensitive:not");
    return library;
  }

  private static void CountsCascadeOverEveryOtherDimension()
  {
    var (library, engine) = Open(SmallWorld());
    Require(Members(engine, LibraryQuery.Library).SetEquals(new[] { 0, 1, 2, 3, 8 }), "The unfiltered library should leave out the photos of hidden people and veiled sensitive items.");

    var anna = LibraryQuery.Library.WithSelection("person", FacetSelection.Of(new[] { "person:anna" }));
    Require(Members(engine, anna).SetEquals(new[] { 0, 1 }), "Choosing Anna should show only the minnex items where Anna is named and not veiled.");

    var counts = engine.Count(anna, new[] { new FacetCountRequest("place", new[] { "place", "place:italy" }), new FacetCountRequest("person") });
    var place = counts["place"];
    Require(place.Total == 2 && place.Nodes["place:italy"] == 2 && place.Nodes["place:rome"] == 1 && place.Nodes["place:florence"] == 1 && place.Nodes["place:spain"] == 0,
        "Places should count among the items that pass the People choice.");

    // The People section counts under every other dimension, so Ben still shows his photos.
    var people = counts["person"];
    Require(people.Total == 5, $"People should count every item that passes the other dimensions, got {people.Total}.");
    Require(people.Nodes["person:anna"] == 2 && people.Nodes["person:ben"] == 2 && people.Nodes["person:none"] == 2, "People counts should ignore the People choice itself.");
    Require(people.Nodes["person"] == 5, "The level's own node (the top) should count every item that passes the other dimensions.");
    RequireMatchesReference(library, engine, anna, "choosing Anna");
  }

  private static void LeavingOutAloneKeepsEverythingElse()
  {
    var (library, engine) = Open(SmallWorld());
    var notAnna = LibraryQuery.Library.WithSelection("person", FacetSelection.Of(excluded: new[] { "person:anna" }));
    Require(Members(engine, notAnna).SetEquals(new[] { 2, 3, 8 }), "Leaving out Anna alone should keep everything without Anna, nobody named included, and drop Anna with Ben.");

    // Workouts has no missing-data value: photos from no workout must still pass.
    var notRunning = LibraryQuery.Library.WithSelection("workout", FacetSelection.Of(excluded: new[] { "workout:running" }));
    Require(Members(engine, notRunning).SetEquals(new[] { 1, 2, 3, 8 }), "Leaving out Running alone should keep photos that are not from any workout.");

    var notRain = LibraryQuery.Library.WithSelection("weather", FacetSelection.Of(excluded: new[] { "weather:rain" }));
    Require(Members(engine, notRain).SetEquals(new[] { 1, 2, 8 }), "Leaving out Rain alone should keep photos without weather data.");

    var notBursts = LibraryQuery.Library.WithSelection("detail", FacetSelection.Of(excluded: new[] { "detail:burst" }));
    Require(Members(engine, notBursts).SetEquals(new[] { 1, 2, 3, 8 }), "Leaving out Bursts alone should keep photos with no detail value.");
    foreach (var query in new[] { notAnna, notRunning, notRain, notBursts })
    {
      RequireMatchesReference(library, engine, query, "a value left out alone");
    }
  }

  private static void LeavingOutAValueDropsItemsWithItAndAnythingElse()
  {
    var (library, engine) = Open(SmallWorld());

    // "Not Italy" drops the photo with Rome and Madrid too.
    var notItaly = LibraryQuery.Library.WithSelection("place", FacetSelection.Of(excluded: new[] { "place:italy" }));
    Require(Members(engine, notItaly).SetEquals(new[] { 2, 8 }), "Leaving out Italy should drop every photo with a place in Italy, even with a place elsewhere.");

    // Italy chosen with Rome left out under it.
    var italyNotRome = LibraryQuery.Library.WithSelection("place", FacetSelection.Of(new[] { "place:italy" }, new[] { "place:rome" }));
    Require(Members(engine, italyNotRome).SetEquals(new[] { 1 }), "Italy without Rome should keep Florence only.");

    // A value that is an inner node of the tree is itself a leaf of an item (Spain) and counts for its parent chain.
    var spain = LibraryQuery.Library.WithSelection("place", FacetSelection.Of(new[] { "place:spain" })) with { IncludeVeiled = true };
    Require(Members(engine, spain).SetEquals(new[] { 2, 3, 7 }), "Choosing Spain should include items placed in Spain itself and in Madrid.");
    RequireMatchesReference(library, engine, notItaly, "leaving out Italy");
    RequireMatchesReference(library, engine, italyNotRome, "Italy without Rome");
    RequireMatchesReference(library, engine, spain, "Spain with veiled items");
  }

  private static void GroupedDimensionsWidenWithinAGroupAndNarrowAcross()
  {
    var (library, engine) = Open(SmallWorld());
    var rainOrSnow = LibraryQuery.Library.WithSelection("weather", FacetSelection.Of(new[] { "weather:rain", "weather:snow" }));
    Require(Members(engine, rainOrSnow).SetEquals(new[] { 0, 1, 3 }), "Rain and Snow in one group should widen to either.");

    var rainAndWarm = LibraryQuery.Library.WithSelection("weather", FacetSelection.Of(new[] { "weather:rain", "weather:warm" }));
    Require(Members(engine, rainAndWarm).SetEquals(new[] { 3 }), "Rain and Warm in two groups should narrow to both.");

    var conditions = LibraryQuery.Library.WithSelection("weather", FacetSelection.Of(new[] { "weather:cond", "weather:cold" }));
    Require(Members(engine, conditions).SetEquals(new[] { 0, 1 }), "Choosing a whole group narrows with a choice in another group.");

    var scanWithGps = LibraryQuery.Library.WithSelection("detail", FacetSelection.Of(new[] { "detail:scan", "detail:gps" }));
    Require(Members(engine, scanWithGps).SetEquals(new[] { 3 }), "Each Details value is its own group, so Scans and Has GPS narrow.");

    var rainNotCold = LibraryQuery.Library.WithSelection("weather", FacetSelection.Of(new[] { "weather:rain" }, new[] { "weather:cold" }));
    Require(Members(engine, rainNotCold).SetEquals(new[] { 3 }), "A value left out in another group still removes its items.");
    foreach (var query in new[] { rainOrSnow, rainAndWarm, conditions, scanWithGps, rainNotCold })
    {
      RequireMatchesReference(library, engine, query, "a grouped selection");
    }
  }

  private static void SensitiveDimensionKeepsVeiledItemsOutUntilARowIsChosen()
  {
    var (library, engine) = Open(SmallWorld());
    var counts = engine.Count(LibraryQuery.Library, new[] { new FacetCountRequest("sensitive", new[] { "sensitive:state" }), new FacetCountRequest("weather", new[] { "weather:cond" }) });
    Require(counts["sensitive"].Nodes["sensitive:blurred"] == 1 && counts["sensitive"].Nodes["sensitive:hidden"] == 1 && counts["sensitive"].Nodes["sensitive:not"] == 5,
        "The Sensitive rows should count the items the default keeps out.");
    Require(counts["weather"].Nodes["weather:rain"] == 2, "Veiled items should not count in any other dimension.");

    var blurred = LibraryQuery.Library.WithSelection("sensitive", FacetSelection.Of(new[] { "sensitive:blurred" }));
    Require(Members(engine, blurred).SetEquals(new[] { 6 }), "Choosing a Sensitive row should bring flagged items back.");

    var notNotSensitive = LibraryQuery.Library.WithSelection("sensitive", FacetSelection.Of(excluded: new[] { "sensitive:not" }));
    Require(Members(engine, notNotSensitive).SetEquals(new[] { 6, 7 }), "Leaving out a Sensitive row should also lift the default.");

    var everything = LibraryQuery.Library with { IncludeVeiled = true };
    Require(Members(engine, everything).SetEquals(Enumerable.Range(0, 10)), "Asking for veiled items should show every minnex item.");
    foreach (var query in new[] { LibraryQuery.Library, blurred, notNotSensitive, everything })
    {
      RequireMatchesReference(library, engine, query, "the Sensitive default");
    }
  }

  private static void HiddenPeopleStayOutUntilAskedFor()
  {
    var (library, engine) = Open(SmallWorld());
    var counts = engine.Count(LibraryQuery.Library, new[] { new FacetCountRequest("person"), new FacetCountRequest("place", new[] { "place:italy" }) });
    Require(counts["place"].Nodes["place:rome"] == 2 && counts["place"].Nodes["place:florence"] == 1, "The photos of hidden people should appear in no count.");

    // A hidden person has no row but on their own page.
    Require(!counts["person"].Nodes.ContainsKey("person:cleo") && !counts["person"].Nodes.ContainsKey("person:dag"), "A hidden person is in no count.");

    var cleo = LibraryQuery.Library.WithSelection("person", FacetSelection.Of(new[] { "person:cleo" }));
    Require(Members(engine, cleo).Count == 0, "A hidden person who is chosen, as in a saved selection, matches nothing.");
    var chosen = engine.Count(cleo, new[] { new FacetCountRequest("person") })["person"].Nodes;
    Require(!chosen.ContainsKey("person:cleo") && !chosen.ContainsKey("person:dag"), "Chosen, a hidden person is still in no count.");

    var cleosPage = LibraryQuery.Library with { Scope = new LibraryScope { Nodes = new[] { new FacetNodeRef("person", "person:cleo") } } };
    Require(Members(engine, cleosPage).SetEquals(new[] { 4, 9 }), "A hidden person's own page should show their photos.");

    var both = LibraryQuery.Library.WithSelection("person", FacetSelection.Of(new[] { "person:cleo", "person:dag" }));
    Require(Members(engine, both).Count == 0, "Choosing both hidden people matches nothing either.");

    var bensPage = LibraryQuery.Library with { Scope = new LibraryScope { Nodes = new[] { new FacetNodeRef("person", "person:ben") } } };
    Require(Members(engine, bensPage).SetEquals(new[] { 1, 2 }), "Ben's page should show his photos that are not veiled.");
    foreach (var query in new[] { LibraryQuery.Library, cleo, cleosPage, both, bensPage })
    {
      RequireMatchesReference(library, engine, query, "hidden people");
    }
  }

  private static void SelectionStatesAndTransitionsFollowTheFilterPanel()
  {
    var (_, engine, index) = OpenWithIndex(SmallWorld());
    var none = FacetSelection.Empty;

    // Choosing Italy, then clicking Rome (chosen through Italy) leaves Rome out.
    var italy = index.Toggle("place", "place:italy", none);
    Require(italy.Selected.SequenceEqual(new[] { "place:italy" }) && italy.Excluded.Count == 0, "A click on a value with no state should choose it.");
    Require(index.StateOf("place", "place:rome", italy) == FacetValueState.Inherited, "Rome should be chosen through Italy.");
    var italyNotRome = index.Toggle("place", "place:rome", italy);
    Require(italyNotRome.Excluded.SequenceEqual(new[] { "place:rome" }) && italyNotRome.Selected.SequenceEqual(new[] { "place:italy" }), "A click on an inherited value should leave it out under its chosen parent.");
    Require(index.StateOf("place", "place:italy", italyNotRome) == FacetValueState.Partial, "Italy with Rome left out should be partly chosen.");
    Require(index.StateOf("place", "place:rome", italyNotRome) == FacetValueState.Excluded, "Rome should be left out.");

    // A click on a chosen value removes it; on a partly chosen value it chooses the value fully and
    // clears what was left out below it.
    var cleared = index.Toggle("place", "place:italy", new FacetSelection(new[] { "place:italy" }, Array.Empty<string>()));
    Require(cleared.IsEmpty, "A click on a chosen value should remove it.");
    var partialClick = index.Toggle("place", "place:italy", italyNotRome);
    Require(partialClick.Selected.SequenceEqual(new[] { "place:italy" }) && partialClick.Excluded.Count == 0, "A click on a partly chosen value should choose it fully and clear what was left out below it.");
    var romeAlone = new FacetSelection(Array.Empty<string>(), new[] { "place:rome" });
    Require(index.StateOf("place", "place:rome", romeAlone) == FacetValueState.Excluded && index.StateOf("place", "place:italy", romeAlone) == FacetValueState.None, "A value left out on its own is left out, and its parent has no state.");

    // Leaving Rome out alone, then choosing and removing Spain, keeps "not Rome"; choosing Italy then clears it.
    var notRome = index.Exclude("place", "place:rome", none);
    var spain = index.Toggle("place", "place:spain", notRome);
    Require(spain.Excluded.SequenceEqual(new[] { "place:rome" }), "Choosing Spain should keep Rome left out on its own.");
    var spainRemoved = index.Toggle("place", "place:spain", spain);
    Require(spainRemoved.Excluded.SequenceEqual(new[] { "place:rome" }) && spainRemoved.Selected.Count == 0, "Removing Spain should keep Rome left out.");
    var italyAfter = index.Toggle("place", "place:italy", spainRemoved);
    Require(italyAfter.Selected.SequenceEqual(new[] { "place:italy" }) && italyAfter.Excluded.Count == 0, "Choosing Italy should make it fully chosen and clear the left-out Rome under it.");

    // Leaving a chosen value out stops choosing it and clears everything below it; leaving it out again takes it back.
    var excludedItaly = index.Exclude("place", "place:italy", italyNotRome);
    Require(excludedItaly.Selected.Count == 0 && excludedItaly.Excluded.SequenceEqual(new[] { "place:italy" }), "Leaving out a chosen value should replace the choice and clear below it.");
    Require(index.Exclude("place", "place:italy", excludedItaly).IsEmpty, "Leaving out a left-out value should take it back.");
    Require(index.StateOf("place", "place:italy", new FacetSelection(new[] { "place:rome" }, Array.Empty<string>())) == FacetValueState.Partial, "A value with a chosen child should be partly chosen.");
    Require(index.StateOf("place", "place:spain", italyNotRome) == FacetValueState.None, "A value outside every choice should have no state.");
    Require(Members(engine, LibraryQuery.Library.WithSelection("place", italyNotRome)).SetEquals(new[] { 1 }), "The selection a click sequence makes should filter as its sets say.");
  }

  private static void RowsKeepTheirSetAcrossSelections()
  {
    var (_, engine) = Open(SmallWorld());
    var request = new[] { new FacetCountRequest("place", new[] { "place", "place:italy", "place:spain" }) };
    var baseCounts = engine.Count(LibraryQuery.Library, request)["place"];
    var anna = LibraryQuery.Library.WithSelection("person", FacetSelection.Of(new[] { "person:anna" }));
    var filtered = engine.Count(anna, request)["place"];
    Require(baseCounts.Nodes.Keys.OrderBy(key => key).SequenceEqual(filtered.Nodes.Keys.OrderBy(key => key)), "Counts should come back for the same rows whatever is chosen.");
    Require(filtered.Nodes["place:madrid"] == 0 && baseCounts.Nodes["place:madrid"] == 2, "A row whose count drops to zero should still be counted, not dropped.");
    var again = engine.Count(LibraryQuery.Library, request)["place"];
    Require(again.Nodes.All(pair => baseCounts.Nodes[pair.Key] == pair.Value), "Base counts should not change after a query with selections.");
  }

  private static void ScopeNarrowsBeforeEverySelection()
  {
    var (library, engine) = Open(SmallWorld());
    var album = OrdinalBitmap.FromSorted(new[] { 0, 2, 3, 6 });
    var inAlbum = LibraryQuery.Library with { Scope = new LibraryScope { Sets = new[] { album } } };
    Require(Members(engine, inAlbum).SetEquals(new[] { 0, 2, 3 }), "A fixed album's items should be the scope, still without veiled items.");
    var counts = engine.Count(inAlbum, new[] { new FacetCountRequest("person") })["person"];
    Require(counts.Total == 3 && counts.Nodes["person:anna"] == 1 && counts.Nodes["person:ben"] == 1, "Counts should count inside the scope only.");

    var colour = OrdinalBitmap.FromSorted(new[] { 0, 1, 2 });
    var both = inAlbum with { Scope = new LibraryScope { Sets = new[] { album, colour } } };
    Require(Members(engine, both).SetEquals(new[] { 0, 2 }), "A colour match and an album should both narrow the scope.");
    RequireMatchesReference(library, engine, inAlbum, "an album scope");
    RequireMatchesReference(library, engine, both, "two scope sets");
  }

  private static void MissingValuesAndDimensionsMatchNothing()
  {
    var (library, engine) = Open(SmallWorld());
    var removedPerson = LibraryQuery.Library.WithSelection("person", FacetSelection.Of(new[] { "person:removed" }));
    Require(Members(engine, removedPerson).Count == 0, "A chosen value that no longer exists should match no minnex item.");
    var removedAndBen = LibraryQuery.Library.WithSelection("person", FacetSelection.Of(new[] { "person:removed", "person:ben" }));
    Require(Members(engine, removedAndBen).SetEquals(new[] { 1, 2 }), "A missing chosen value should not stop the other chosen values from matching.");
    var removedLeftOut = LibraryQuery.Library.WithSelection("person", FacetSelection.Of(excluded: new[] { "person:removed" }));
    Require(Members(engine, removedLeftOut).SetEquals(new[] { 0, 1, 2, 3, 8 }), "A missing left-out value should leave nothing out.");
    var unknownDimension = LibraryQuery.Library.WithSelection("trip", FacetSelection.Of(new[] { "trip:2024-rome" }));
    Require(Members(engine, unknownDimension).Count == 0, "A chosen value of a dimension without values yet should match nothing.");
    var unknownPage = LibraryQuery.Library with { Scope = new LibraryScope { Nodes = new[] { new FacetNodeRef("person", "person:removed") } } };
    Require(Members(engine, unknownPage).Count == 0, "The page of a person the index does not have should be empty.");
    foreach (var query in new[] { removedPerson, removedAndBen, removedLeftOut, unknownDimension, unknownPage })
    {
      RequireMatchesReference(library, engine, query, "missing values");
    }
  }

  private static void CaptureKeysKeepTheDayAndPutDateOnlyLast()
  {
    var day = new DateOnly(2024, 2, 29);
    var midnight = CaptureSortKey.From(day, new TimeOnly(0, 0));
    var lastMillisecond = CaptureSortKey.From(new DateTime(2024, 2, 29, 23, 59, 59, 999));
    var dateOnly = CaptureSortKey.From(day, null);
    var nextDay = CaptureSortKey.From(day.AddDays(1), new TimeOnly(0, 0));
    Require(midnight < lastMillisecond && lastMillisecond < dateOnly && dateOnly < nextDay && nextDay < CaptureSortKey.Undated, "A date-only key should sort after every time of its day and before the next day.");
    Require(CaptureSortKey.DayOf(midnight) == day && CaptureSortKey.DayOf(lastMillisecond) == day && CaptureSortKey.DayOf(dateOnly) == day && CaptureSortKey.DayOf(nextDay) == day.AddDays(1), "Every key should keep its local calendar day.");
    Require(CaptureSortKey.IsDateOnly(dateOnly) && !CaptureSortKey.IsDateOnly(lastMillisecond) && !CaptureSortKey.IsDateOnly(CaptureSortKey.Undated), "Only a key made without a time should be date-only.");
    Require(CaptureSortKey.IsDated(midnight) && !CaptureSortKey.IsDated(CaptureSortKey.Undated), "Only the undated key should read as undated.");
    var earliest = CaptureSortKey.From(new DateOnly(1826, 1, 1), new TimeOnly(12, 0));
    Require(CaptureSortKey.DayOf(earliest) == new DateOnly(1826, 1, 1) && CaptureSortKey.DayOf(CaptureSortKey.From(new DateOnly(9999, 12, 31), null)) == new DateOnly(9999, 12, 31), "The keys should hold every day a capture time can have.");
  }

  private static void OrdersByCaptureTimeWithDateOnlyAndUndatedRules()
  {
    var library = new FacetTestLibrary();
    library.AddDimension(new FacetDimensionDefinition("source", "Sources", "Source", FacetDimensionKind.Flat)).Add("source:phone", "Phone");
    var day = new DateOnly(2024, 5, 17);
    library.AddItem(10, CaptureSortKey.From(day, new TimeOnly(10, 0)), idOrder: 50);
    library.AddItem(11, CaptureSortKey.From(day, null), idOrder: 40);
    library.AddItem(12, CaptureSortKey.From(day, new TimeOnly(8, 0)), idOrder: 30);
    library.AddItem(13, CaptureSortKey.From(day, new TimeOnly(10, 0)), idOrder: 20);
    library.AddItem(14, CaptureSortKey.Undated, idOrder: 5);
    library.AddItem(15, CaptureSortKey.Undated, idOrder: 2);
    library.AddItem(16, CaptureSortKey.From(new DateOnly(2023, 12, 31), new TimeOnly(23, 59)), idOrder: 1);
    var (_, engine) = Open(library);

    var oldest = engine.Query(LibraryQuery.Library with { Sort = LibrarySort.Oldest });
    Require(oldest.Members.SequenceEqual(new[] { 16, 12, 13, 10, 11, 15, 14 }), $"Oldest first should order by time, date-only last in its day, ties by id order, undated last; got {string.Join(",", oldest.Members)}.");
    var newest = engine.Query(LibraryQuery.Library);
    Require(newest.Members.SequenceEqual(new[] { 11, 13, 10, 12, 16, 15, 14 }), $"Newest first should put the date-only item first in its day, keep ties in id order and undated items last; got {string.Join(",", newest.Members)}.");
    Require(newest.FirstDate == new DateOnly(2023, 12, 31) && newest.LastDate == day, "The dated span should run from the first to the last dated member.");
    RequireMatchesReference(library, engine, LibraryQuery.Library with { Sort = LibrarySort.Oldest }, "oldest first");
    RequireMatchesReference(library, engine, LibraryQuery.Library, "newest first");
  }

  private static void CutsDateSectionsByYearMonthAndDay()
  {
    var library = new FacetTestLibrary();
    library.AddDimension(new FacetDimensionDefinition("source", "Sources", "Source", FacetDimensionKind.Flat)).Add("source:phone", "Phone");
    library.AddItem(1, CaptureSortKey.From(new DateOnly(2024, 5, 17), new TimeOnly(9, 0)));
    library.AddItem(2, CaptureSortKey.From(new DateOnly(2024, 5, 17), new TimeOnly(18, 0)));
    library.AddItem(3, CaptureSortKey.From(new DateOnly(2024, 5, 2), new TimeOnly(12, 0)));
    library.AddItem(4, CaptureSortKey.From(new DateOnly(2024, 3, 2), new TimeOnly(12, 0)));
    library.AddItem(5, CaptureSortKey.From(new DateOnly(2022, 3, 2), new TimeOnly(12, 0)));
    library.AddItem(6);
    library.AddItem(7);
    var (_, engine) = Open(library);
    var result = engine.Query(LibraryQuery.Library);
    Require(result.Members.SequenceEqual(new[] { 2, 1, 3, 4, 5, 6, 7 }), "Newest first should order the minnex items by date, undated last.");
    string Describe(LibrarySectionLevel level) => string.Join(" ", result.Sections.Where(section => section.Level == level).Select(section => $"{section.Key}:{section.FirstTile}+{section.TileCount}/{section.ItemCount}"));
    Require(Describe(LibrarySectionLevel.Year) == "2024:0+4/4 2022:4+1/1 none:5+2/2", $"Year sections should cover the tiles by year, got {Describe(LibrarySectionLevel.Year)}.");
    Require(Describe(LibrarySectionLevel.Month) == "2024-05:0+3/3 2024-03:3+1/1 2022-03:4+1/1 none:5+2/2", $"Month sections should cover the tiles by month, got {Describe(LibrarySectionLevel.Month)}.");
    Require(Describe(LibrarySectionLevel.Day) == "2024-05-17:0+2/2 2024-05-02:2+1/1 2024-03-02:3+1/1 2022-03-02:4+1/1 none:5+2/2", $"Day sections should cover the tiles by day, got {Describe(LibrarySectionLevel.Day)}.");

    var empty = engine.Query(LibraryQuery.Library.WithSelection("source", FacetSelection.Of(new[] { "source:phone" })));
    Require(empty.ItemCount == 0 && empty.TileCount == 0 && empty.Sections.Count == 0 && empty.FirstDate is null, "An empty result should have no tiles, sections or dated span.");
  }

  private static void FoldsStacksAtTheirFirstMemberWithTheBestCover()
  {
    var library = new FacetTestLibrary();
    var source = library.AddDimension(new FacetDimensionDefinition("detail", "Details", "Detail", FacetDimensionKind.Grouped));
    source.Add("detail:marked", "Marked");
    var day = new DateOnly(2024, 6, 1);
    long At(int hour, int minute, int second, int millisecond = 0) => CaptureSortKey.From(day, new TimeOnly(hour, minute, second, millisecond));
    library.AddItem(1, At(10, 0, 0), stack: 7, cover: 1);
    library.AddItem(2, At(10, 0, 1), stack: 7, cover: 5).With("detail", "detail:marked");
    library.AddItem(3, At(10, 0, 1, 500));
    library.AddItem(4, At(10, 0, 2), stack: 7, cover: 3);

    // A burst across midnight shows once in each day.
    library.AddItem(5, CaptureSortKey.From(day.AddDays(-1), new TimeOnly(23, 59, 59)), stack: 9, cover: 1);
    library.AddItem(6, CaptureSortKey.From(day, new TimeOnly(0, 0, 1)), stack: 9, cover: 2);
    var (_, engine) = Open(library);

    var oldest = engine.Query(LibraryQuery.Library with { Sort = LibrarySort.Oldest });
    Require(Tiles(oldest) == "5 | 6 | 1,2,4 | 3", $"Oldest first should fold the burst at its first frame and split the one across midnight, got {Tiles(oldest)}.");
    Require(oldest.CoverOf(2) == 2, "The burst's cover should be the frame with the best cover score.");

    var newest = engine.Query(LibraryQuery.Library);
    Require(Tiles(newest) == "4,2,1 | 3 | 6 | 5", $"Newest first should fold the burst at the place of its newest frame, got {Tiles(newest)}.");
    Require(newest.CoverOf(0) == 2 && newest.TileCovers[0] == 1, "The cover's position among the members should be reported.");

    var withoutMarked = engine.Query(LibraryQuery.Library.WithSelection("detail", FacetSelection.Of(excluded: new[] { "detail:marked" })) with { Sort = LibrarySort.Oldest });
    Require(Tiles(withoutMarked) == "5 | 6 | 1,4 | 3" && withoutMarked.CoverOf(2) == 4, "A filter that removes the cover should leave a tile of the passing frames with the best of them as cover.");

    var unfolded = engine.Query(LibraryQuery.Library with { Stacks = StackLevel.Photos, Sort = LibrarySort.Oldest });
    Require(Tiles(unfolded) == "5 | 6 | 1 | 2 | 3 | 4", "With stacks expanded every member should be its own tile, in date order.");
    Require(oldest.ItemCount == 6 && oldest.TileCount == 4, "Counts should count every frame while tiles count stacks.");
    RequireMatchesReference(library, engine, LibraryQuery.Library with { Sort = LibrarySort.Oldest }, "folded stacks");
    RequireMatchesReference(library, engine, LibraryQuery.Library, "folded stacks, newest first");

    // Stack ids far beyond the item count fold the same way.
    foreach (var item in library.Items.Values.Where(item => item.Stack != 0))
    {
      item.Stack += 1 << 28;
    }

    var (_, farEngine) = Open(library);
    Require(Tiles(farEngine.Query(LibraryQuery.Library with { Sort = LibrarySort.Oldest })) == "5 | 6 | 1,2,4 | 3", "Large stack ids should fold like small ones.");
    RequireMatchesReference(library, farEngine, LibraryQuery.Library, "folded stacks with large ids");

    // A new stack while the capture order is current: frames 1 and 3 become a burst of their own.
    var (_, restacked, index) = OpenWithIndex(library);
    restacked.Query(LibraryQuery.Library);
    var batch = new FacetIndexBatch();
    batch.SetStack(1, 11, 9);
    batch.SetStack(3, 11, 1);
    library.Items[1].Stack = 11;
    library.Items[1].Cover = 9;
    library.Items[3].Stack = 11;
    library.Items[3].Cover = 1;
    index.Apply(batch);
    Require(Tiles(restacked.Query(LibraryQuery.Library with { Sort = LibrarySort.Oldest })) == "5 | 6 | 1,3 | 2,4", "A stack changed after a query should fold at once.");
    RequireMatchesReference(library, restacked, LibraryQuery.Library, "restacked frames");
  }

  private static void GroupsSearchResultsIntoMatchTiers()
  {
    var (library, engine) = Open(SmallWorld());
    var words = new LibrarySearch(new[] { 0, 1, 2, 3, 6 }, new[] { 0.5f, 0.05f, 0.01f, 0.2f, 0.9f }, MatchTierRule.PictureWords);
    var query = LibraryQuery.Library with { Search = words, GroupBy = LibraryGrouping.Match };
    var result = engine.Query(query);
    Require(result.Members.SequenceEqual(new[] { 0, 3, 1, 2 }), $"Matches should come best tier first, best score first inside a tier, veiled items left out; got {string.Join(",", result.Members)}.");
    Require(result.Scores!.SequenceEqual(new[] { 0.5f, 0.2f, 0.05f, 0.01f }), "Each member should carry its score.");
    var tiers = string.Join(" ", result.Sections.Select(section => $"{section.Key}:{section.FirstTile}+{section.TileCount}"));
    Require(tiers == "best:0+2 good:2+1 possible:3+1", $"Tier sections should split at 0.1 and 0.02, got {tiers}.");

    var like = new LibrarySearch(new[] { 0, 1, 2, 3 }, new[] { 0.9f, 0.85f, 0.7f, 0.6f }, MatchTierRule.LooksLike);
    var likeResult = engine.Query(LibraryQuery.Library with { Search = like, GroupBy = LibraryGrouping.Match });
    var likeTiers = string.Join(" ", likeResult.Sections.Select(section => $"{section.Key}:{section.FirstTile}+{section.TileCount}"));
    Require(likeTiers == "best:0+2 possible:2+2", $"Look-alike tiers should be measured below the best score, got {likeTiers}.");

    var byDate = engine.Query(LibraryQuery.Library with { Search = words });
    Require(byDate.Members.SequenceEqual(new[] { 3, 2, 1, 0 }), "A search under the date grouping should narrow the result and keep the date order.");
    RequireMatchesReference(library, engine, query, "match tiers");
    RequireMatchesReference(library, engine, LibraryQuery.Library with { Search = like, GroupBy = LibraryGrouping.Match }, "look-alike tiers");
  }

  private static void GroupsByTheValuesItemsHold()
  {
    var (library, engine) = Open(SmallWorld());
    string Describe(LibraryQueryResult result) => string.Join(" | ", result.Sections.Select(section =>
        $"{section.Key}:{string.Join(",", result.Members[result.TileStarts[section.FirstTile]..result.TileStarts[section.FirstTile + section.TileCount]])}"));
    LibraryQuery ByPlace(LibrarySort sort) => LibraryQuery.Library with { GroupBy = LibraryGrouping.Dimension, GroupDimension = "place", Sort = sort };

    // Madrid and Rome hold two items each, Florence one; "No place yet" goes last as the group without a value.
    var byCount = engine.Query(ByPlace(LibrarySort.Count));
    Require(Describe(byCount) == "place:madrid:3,2 | place:rome:3,0 | place:florence:1 | none:8", $"Groups by count should put the largest first, ties by name; got {Describe(byCount)}.");
    Require(byCount.ItemCount == 5 && byCount.Members.Length == 6, "An item in two places shows in both groups and counts once.");
    Require(byCount.Sections.All(section => section.Level == LibrarySectionLevel.Group), "A dimension grouping should cut group sections.");

    var byName = engine.Query(ByPlace(LibrarySort.Name));
    Require(Describe(byName) == "place:florence:1 | place:madrid:3,2 | place:rome:3,0 | none:8", $"Groups by name should run A to Z; got {Describe(byName)}.");

    // A renamed value takes its new place among the names.
    var (_, renamedEngine, renamedIndex) = OpenWithIndex(SmallWorld());
    renamedEngine.Query(ByPlace(LibrarySort.Name));
    var rename = new FacetIndexBatch();
    rename.UpsertNode("place", new FacetNodeSpec("place:florence", "Zagreb", "place:italy"));
    renamedIndex.Apply(rename);
    var renamed = renamedEngine.Query(ByPlace(LibrarySort.Name));
    Require(Describe(renamed) == "place:madrid:3,2 | place:rome:3,0 | place:florence:1 | none:8", $"A renamed value should move to its new name's place; got {Describe(renamed)}.");

    var byEarliest = engine.Query(ByPlace(LibrarySort.Oldest));
    Require(Describe(byEarliest) == "place:rome:0,3 | place:florence:1 | place:madrid:2,3 | none:8", $"Groups by earliest item should run oldest first, items oldest first; got {Describe(byEarliest)}.");

    var byLatest = engine.Query(ByPlace(LibrarySort.Newest));
    Require(Describe(byLatest) == "place:madrid:3,2 | place:rome:3,0 | place:florence:1 | none:8", $"Groups by newest item should run newest first; got {Describe(byLatest)}.");

    var byPerson = engine.Query(LibraryQuery.Library with { GroupBy = LibraryGrouping.Dimension, GroupDimension = "person", Sort = LibrarySort.Count });
    Require(Describe(byPerson) == "person:anna:1,0 | person:ben:2,1 | none:8,3", $"People groups should leave hidden people out and put nobody named last; got {Describe(byPerson)}.");

    var noValues = engine.Query(LibraryQuery.Library with { GroupBy = LibraryGrouping.Dimension, GroupDimension = "trip" });
    Require(Describe(noValues) == "none:8,3,2,1,0", $"Grouping by a dimension without values should put every item in the group without a value; got {Describe(noValues)}.");
    foreach (var sort in new[] { LibrarySort.Count, LibrarySort.Name, LibrarySort.Oldest, LibrarySort.Newest })
    {
      RequireMatchesReference(library, engine, ByPlace(sort), $"places grouped by {sort}");
    }
  }

  private static void SuggestsValuesByPrefixThenCount()
  {
    var library = SmallWorld();
    var hue = library.AddDimension(new FacetDimensionDefinition("hue", "Hue", "Hue", FacetDimensionKind.Flat, FacetDimensionOptions.Hidden, FacetPresentation.Swatches));
    hue.Add("hue:gray", "Gray");
    var tags = library.AddDimension(new FacetDimensionDefinition("tag", "AI keywords", "AI keyword", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued));
    tags.Add("tag:banner", "Banner");
    tags.Add("tag:annex", "Annex");
    tags.Add("tag:gray-cat", "Gray cat");
    library.Items[0].With("tag", "tag:banner", "tag:annex");
    library.Items[1].With("tag", "tag:banner").With("hue", "hue:gray");
    library.Items[2].With("tag", "tag:banner", "tag:gray-cat").With("hue", "hue:gray");
    library.Items[3].With("hue", "hue:gray");
    var (_, engine) = Open(library);

    var ann = engine.Suggest("Ann", LibraryQuery.Library);
    Require(string.Join(",", ann.Select(s => $"{s.NodeId}={s.Count}")) == "person:anna=2,tag:annex=1,tag:banner=3",
        $"Suggestions should rank labels that start with the text first, then by count; got {string.Join(",", ann.Select(s => $"{s.NodeId}={s.Count}"))}.");
    Require(engine.Suggest("dag", LibraryQuery.Library).Count == 0, "A value with no count under the query should not be suggested.");
    Require(engine.Suggest("cleo", LibraryQuery.Library).Count == 0, "A hidden person is never suggested, though choosing her would show photos.");
    Require(engine.Suggest("madr", LibraryQuery.Library).Single().Count == 2, "A place should be suggested with its count.");

    var gray = engine.Suggest("gray", LibraryQuery.Library);
    Require(gray.Select(s => s.NodeId).SequenceEqual(new[] { "hue:gray", "tag:gray-cat" }), "Suggestions should search hidden dimensions too.");

    var underBen = engine.Suggest("an", LibraryQuery.Library.WithSelection("person", FacetSelection.Of(new[] { "person:ben" })));
    Require(underBen.Single(s => s.NodeId == "tag:banner").Count == 2 && underBen.Single(s => s.NodeId == "person:anna").Count == 2,
        "Suggestion counts should be cascading counts under the current filters.");
    Require(engine.Suggest("a", LibraryQuery.Library, limit: 3).Count == 3, "Suggestions should stop at the limit.");
    Require(engine.Suggest("zz", LibraryQuery.Library).Count == 0 && engine.Suggest(string.Empty, LibraryQuery.Library).Count == 0, "Text that names nothing should suggest nothing.");
  }

  private static void DatesFileRoughDatesUnderTheKnownLevel()
  {
    var index = new FacetIndex();
    var batch = new FacetIndexBatch();
    batch.DefineDimension(DateFacet.Definition);
    var exact = DateFacet.AddDay(batch, new DateOnly(1987, 3, 5));
    var yearOnly = DateFacet.AddMonthNotKnown(batch, 1987);
    var monthOnly = DateFacet.AddDayNotKnown(batch, 1987, 3);
    var later = DateFacet.AddDay(batch, new DateOnly(2024, 1, 1));
    var noDate = DateFacet.AddNoDate(batch);
    var leaves = new[] { exact, yearOnly, monthOnly, later, noDate };
    for (var ordinal = 0; ordinal < leaves.Length; ordinal++)
    {
      batch.AddItem(ordinal);
      batch.SetLeaves(ordinal, DateFacet.DimensionKey, new[] { leaves[ordinal] });
    }

    index.Apply(batch);
    Require(index.Children(DateFacet.DimensionKey).Select(node => node.Id).SequenceEqual(new[] { "date:2024", "date:1987", "date:none" }), "Years should run newest first with No date last.");
    Require(index.Children(DateFacet.DimensionKey, "date:1987").Select(node => node.Label).SequenceEqual(new[] { "March", "Month not known" }), "Month not known should be the last row inside its year.");
    Require(index.Children(DateFacet.DimensionKey, "date:1987-03").Select(node => node.Label).SequenceEqual(new[] { "Thu 5", "Day not known" }), "Day not known should be the last row inside its month, after the days.");
    Require(index.FindNode(DateFacet.DimensionKey, "date:none")!.Flags == FacetNodeFlags.Missing, "No date should be the dimension's missing-data value.");
    Require(index.PathTo(DateFacet.DimensionKey, "date:1987-03-05").Select(node => node.Id).SequenceEqual(new[] { "date:1987", "date:1987-03", "date:1987-03-05" }), "The path of a day should run from its year down.");

    var engine = new LibraryQueryEngine(index);
    var year = engine.Query(LibraryQuery.Library.WithSelection(DateFacet.DimensionKey, FacetSelection.Of(new[] { "date:1987" })));
    Require(year.Members.OrderBy(value => value).SequenceEqual(new[] { 0, 1, 2 }), "Choosing 1987 should include its exact, month-only and year-only dates.");
    var counts = engine.Count(LibraryQuery.Library, new[] { new FacetCountRequest(DateFacet.DimensionKey, new[] { "date:1987" }) })[DateFacet.DimensionKey];
    Require(counts.Nodes["date:1987"] == 3 && counts.Nodes["date:1987~"] == 1 && counts.Nodes["date:1987-03"] == 2, "Date counts should count every item under each node.");
  }

  private static void RejectsABatchWithUnknownValuesWithoutChangingAnything()
  {
    var (_, engine, index) = OpenWithIndex(SmallWorld());
    var before = index.Version;
    var items = index.ItemCount;
    var batch = new FacetIndexBatch();
    batch.UpsertNode("person", new FacetNodeSpec("person:eve", "Eve"));
    batch.AddItem(50);
    batch.SetLeaves(50, "person", new[] { "person:eve" });
    batch.SetLeaves(0, "place", new[] { "place:atlantis" });
    RequireThrows(() => index.Apply(batch), "A batch naming an unknown value should be refused.");
    Require(index.Version == before && index.ItemCount == items && index.FindNode("person", "person:eve") is null, "A refused batch should change nothing.");

    var orphan = new FacetIndexBatch();
    orphan.SetLeaves(99, "person", new[] { "person:anna" });
    RequireThrows(() => index.Apply(orphan), "Values for a minnex item that is not in the index should be refused.");
    var cycle = new FacetIndexBatch();
    cycle.UpsertNode("place", new FacetNodeSpec("place:italy", "Italy", "place:rome"));
    RequireThrows(() => index.Apply(cycle), "Moving a node under its own subtree should be refused.");
    var parentWithChildren = new FacetIndexBatch();
    parentWithChildren.RemoveNode("place", "place:italy");
    RequireThrows(() => index.Apply(parentWithChildren), "Removing a node that still has values under it should be refused.");
    Require(index.Version == before, "Refused batches should not raise the version.");
    Require(Members(engine, LibraryQuery.Library).SetEquals(new[] { 0, 1, 2, 3, 8 }), "Queries should see the index as it was before the refused batches.");
  }

  private static void StopsASupersededQuery()
  {
    var (library, engine) = Open(SmallWorld());
    using var superseded = new CancellationTokenSource();
    superseded.Cancel();
    var counts = library.Dimensions.Select(dimension => new FacetCountRequest(dimension.Definition.Key)).ToArray();
    foreach (var run in new Action[]
    {
      () => engine.Query(LibraryQuery.Library, counts, superseded.Token),
      () => engine.Count(LibraryQuery.Library, counts, superseded.Token),
      () => engine.Suggest("an", LibraryQuery.Library, cancellationToken: superseded.Token),
    })
    {
      try
      {
        run();
        throw new InvalidOperationException("A query whose token is cancelled should stop.");
      }
      catch (OperationCanceledException)
      {
        // The superseded query stopped.
      }
    }

    Require(engine.Query(LibraryQuery.Library).ItemCount == 5, "The next query should answer after a cancelled one.");
  }

  private static void MatchesTheReferenceOnRandomLibraries()
  {
    var nonEmpty = 0;
    var total = 0;
    var stacked = 0;
    for (var seed = 1; seed <= 12; seed++)
    {
      var random = new Random(seed);
      var library = FacetRandomLibrary.Create(random, itemCount: 160 + seed * 20);
      var (_, engine) = Open(library);
      for (var round = 0; round < 25; round++)
      {
        var query = FacetRandomLibrary.RandomQuery(random, library);
        RequireMatchesReference(library, engine, query, $"seed {seed} round {round}");
        var result = engine.Query(query);
        total++;
        nonEmpty += result.ItemCount > 0 ? 1 : 0;
        stacked += result.TileCount < result.ItemCount ? 1 : 0;
      }
    }

    Require(nonEmpty * 5 > total * 2 && stacked * 10 > total, $"Random queries should often return items and fold stacks: {nonEmpty} of {total} returned items, {stacked} folded stacks.");
  }

  internal static void RequireMatchesReference(FacetTestLibrary library, LibraryQueryEngine engine, LibraryQuery query, string label)
  {
    var expected = library.Evaluate(query);
    var requests = library.Dimensions.Select(dimension => new FacetCountRequest(dimension.Definition.Key, Nodes: dimension.Nodes.Select(node => node.Id).ToArray())).ToArray();
    var actual = engine.Query(query, requests);
    Require(actual.Members.SequenceEqual(expected.Members), $"The members of {label} should match the reference: expected {string.Join(",", expected.Members)}, got {string.Join(",", actual.Members)}.");
    Require(actual.TileCount == expected.Tiles.Length, $"The tiles of {label} should match the reference: expected {expected.Tiles.Length}, got {actual.TileCount}.");
    Require(actual.ItemCount == expected.Members.Distinct().Count(), $"The item count of {label} should count each minnex item once.");
    for (var tile = 0; tile < expected.Tiles.Length; tile++)
    {
      Require(actual.TileSize(tile) == expected.Tiles[tile].Length && actual.TileCovers[tile] == expected.Covers[tile], $"Tile {tile} of {label} should match the reference.");
    }

    foreach (var dimension in library.Dimensions)
    {
      var key = dimension.Definition.Key;
      var (total, nodes) = library.Counts(query, key);
      var counts = actual.Counts[key];
      Require(counts.Total == total, $"The {key} total of {label} should be {total}, got {counts.Total}.");
      foreach (var (nodeId, count) in nodes)
      {
        Require(counts.Nodes[nodeId] == count, $"The count of {nodeId} in {label} should be {count}, got {counts.Nodes[nodeId]}.");
      }
    }
  }

  private static (FacetTestLibrary Library, LibraryQueryEngine Engine) Open(FacetTestLibrary library)
  {
    var (_, engine, _) = OpenWithIndex(library);
    return (library, engine);
  }

  private static (FacetTestLibrary Library, LibraryQueryEngine Engine, FacetIndex Index) OpenWithIndex(FacetTestLibrary library)
  {
    var index = library.BuildIndex();
    return (library, new LibraryQueryEngine(index), index);
  }

  private static HashSet<int> Members(LibraryQueryEngine engine, LibraryQuery query) => engine.Query(query).Members.ToHashSet();

  private static string Tiles(LibraryQueryResult result) =>
      string.Join(" | ", Enumerable.Range(0, result.TileCount).Select(tile => string.Join(",", result.Members[result.TileStarts[tile]..result.TileStarts[tile + 1]])));

  private static void RequireThrows(Action action, string message)
  {
    try
    {
      action();
    }
    catch (InvalidOperationException)
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
