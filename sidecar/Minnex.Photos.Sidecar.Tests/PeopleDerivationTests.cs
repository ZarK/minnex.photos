using Minnex.Photos.Sidecar.People;

internal static class PeopleDerivationTests
{
  private static void Require(bool condition, string message) => PeopleTestLibrary.Require(condition, message);

  public static void Run()
  {
    RelationshipsReadFromEitherSide();
    InLawsAreDerived();
    FamilySuggestionsFollowFromLinks();
    DismissedFamilySuggestionsNeverReturn();
    ChildSpansEndAtEighteen();
    HouseholdSuggestionsOfferPartnersAndChildren();
    FamilyTreeRowsFollowGenerations();
    PortraitScoresPreferMidSizedFacesAlone();
    PortraitsSkipVeiledItemsAndHonourTheChosenFace();
    PortraitsOfManyMinnexItemsGoToTheFirstOfEqualCandidates();
    WhosePlaceNeedsRadiusAndPeriod();
    WorkplacePlacesCountDuringStints();
    UserPlacesTakeTheirPhotos();
    RecurringPlacesNeedFourDays();
    RecurringPlacesHintCoverAndDismissals();
    VisitTimelinesAddEvidenceOrPlaces();
    CircleLinksNeedTwoSharedMoments();
    UntangleFindsPeriodsEventsAndBridges();
    CirclesLeaveOutTheUserAndAreStable();
    CirclesAreNamedByWhatMembersShare();
    CircleOffersExtendSharedFacts();
    RecurringPlaceBoundaries();
    CirclesKeepTheTwentyFourMostSeenGroups();
    PeopleMapStaysAndMoves();
    PersonStatisticsCountEveryPhoto();
  }

  private static void RelationshipsReadFromEitherSide()
  {
    var graph = new RelationshipGraph([new PersonLink(1, 0, RelationshipKind.Sibling), new PersonLink(2, 0, RelationshipKind.Parent)]);
    Require(graph.RelationTo(1, 0) == RelationshipKind.Sibling && graph.RelationTo(0, 1) == RelationshipKind.Sibling, "A sibling link reads the same from both sides.");
    Require(graph.RelationTo(2, 0) == RelationshipKind.Parent && graph.RelationTo(0, 2) == RelationshipKind.Child, "The other side reads the inverse kind.");
    Require(RelationshipKinds.TryParse("auncle", out var kind) && kind == RelationshipKind.AuntOrUncle && RelationshipKinds.KeyOf(RelationshipKind.NieceOrNephew) == "nibling",
            "Kinds read and write their stored keys.");
    Require(RelationshipKinds.IsFamily(RelationshipKind.InLaw) && !RelationshipKinds.IsFamily(RelationshipKind.Friend), "In-laws are family; friends are not.");
  }

  private static void InLawsAreDerived()
  {
    const int anna = 0, bob = 1, carl = 2, dora = 3, eve = 4;
    var graph = new RelationshipGraph(
    [
      new PersonLink(anna, bob, RelationshipKind.Partner),
      new PersonLink(carl, bob, RelationshipKind.Parent),
      new PersonLink(dora, bob, RelationshipKind.Sibling),
      new PersonLink(eve, anna, RelationshipKind.InLaw),
      new PersonLink(eve, dora, RelationshipKind.Partner),
    ]);
    Require(graph.RelationTo(carl, anna) == RelationshipKind.ParentInLaw, "A parent of one's partner is a parent-in-law, with no stored link.");
    Require(graph.RelationTo(anna, carl) == RelationshipKind.ChildInLaw, "A partner of one's child is a child-in-law.");
    Require(graph.RelationTo(dora, anna) == RelationshipKind.SiblingInLaw, "A sibling of one's partner is a sibling-in-law.");
    Require(graph.RelationTo(eve, bob) == RelationshipKind.SiblingInLaw, "A partner of one's sibling is a sibling-in-law.");
    Require(graph.RelationTo(eve, anna) == RelationshipKind.InLaw, "A link that only says in-law stays in-law when the family gives no precise kind.");
    var inLaws = graph.InLawsOf(anna);
    Require(inLaws.Any(entry => entry.Person == carl && entry.Kind == RelationshipKind.ParentInLaw && entry.Through == bob), "In-laws list the person they come through.");
  }

  private static void FamilySuggestionsFollowFromLinks()
  {
    const int anna = 0, carl = 1, dora = 2, ben = 3, gran = 4, uncle = 5, cousin = 6, sis = 7, sis2 = 8;
    var suggestions = FamilySuggestions.Compute(
    [
      new PersonLink(carl, anna, RelationshipKind.Parent),
      new PersonLink(dora, carl, RelationshipKind.Partner),
      new PersonLink(ben, carl, RelationshipKind.Child),
      new PersonLink(gran, carl, RelationshipKind.Parent),
      new PersonLink(uncle, carl, RelationshipKind.Sibling),
      new PersonLink(uncle, cousin, RelationshipKind.Parent),
      new PersonLink(sis, anna, RelationshipKind.Sibling),
      new PersonLink(sis2, sis, RelationshipKind.Sibling),
    ],
    []);
    bool Has(int a, int b, RelationshipKind kind) => suggestions.Any(s => (s.A == a && s.B == b && s.Kind == kind)
            || (s.A == b && s.B == a && s.Kind == RelationshipKinds.Inverse(kind)));
    var doraParent = suggestions.Single(s => s.A == dora && s.B == anna);
    Require(doraParent.Kind == RelationshipKind.Parent && doraParent.Because.Count == 2 && doraParent.Key == $"{dora}|{anna}|parent",
            "A partner of a parent may be a parent, with the two links it follows from.");
    Require(Has(ben, anna, RelationshipKind.Sibling), "Children of one parent are siblings.");
    Require(Has(gran, anna, RelationshipKind.Grandparent), "A parent's parent is a grandparent.");
    Require(Has(uncle, anna, RelationshipKind.AuntOrUncle), "A parent's sibling is an aunt or uncle.");
    Require(suggestions.Single(s => s.A == cousin && s.B == anna).Because.Count == 3, "Their children are cousins, from three links.");
    Require(Has(carl, sis, RelationshipKind.Parent), "Siblings share parents.");
    Require(Has(sis2, anna, RelationshipKind.Sibling), "A sibling's sibling is a sibling.");
    Require(!Has(carl, anna, RelationshipKind.Parent) && !Has(anna, carl, RelationshipKind.Child), "Linked people get no suggestion.");
    var twoParents = FamilySuggestions.Compute([new PersonLink(carl, anna, RelationshipKind.Parent), new PersonLink(dora, anna, RelationshipKind.Parent)], []);
    Require(twoParents.Count == 1 && twoParents[0].Kind == RelationshipKind.Partner, "Two parents of one child are often partners.");
    var pairs = suggestions.Select(s => (Math.Min(s.A, s.B), Math.Max(s.A, s.B))).ToArray();
    Require(pairs.Length == pairs.Distinct().Count(), "A suggestion and its inverse are one suggestion.");
  }

  private static void DismissedFamilySuggestionsNeverReturn()
  {
    const int anna = 0, carl = 1, dora = 2;
    PersonLink[] links = [new PersonLink(carl, anna, RelationshipKind.Parent), new PersonLink(dora, carl, RelationshipKind.Partner)];
    Require(FamilySuggestions.Compute(links, [new LinkRejection(dora, anna, RelationshipKind.Parent)]).Count == 0, "A dismissed suggestion is not offered again.");
    Require(FamilySuggestions.Compute(links, [new LinkRejection(anna, dora, RelationshipKind.Child)]).Count == 0, "A dismissal matches the inverse too.");
    Require(FamilySuggestions.Compute(links, [], person => person != dora).Count == 0, "Links of removed or merged persons do not count.");
  }

  private static void ChildSpansEndAtEighteen()
  {
    Require(Households.ChildSpan(LifeDate.Parse("2001-03-15"), "1998-01", "2025-12") == new MonthSpan("2001-03", "2019-03"),
            "A child born 2001-03 at a home 1998–2025 lives there 2001-03 to 2019-03.");
    Require(Households.ChildSpan(LifeDate.Parse("2026-02-01"), "1998-01", "2025-12") is null, "A child born after the home ended cannot be added.");
    Require(Households.ChildSpan(LifeDate.Parse("2001"), "1998-01", "2025-12") == new MonthSpan("2001-01", "2019-12"),
            "A birth year alone gives 2001-01 to 2019-12.");
    Require(Households.ChildSpan(null, "1998-01", null) == new MonthSpan("1998-01", null), "Without a birth value, the home's period.");
    Require(Households.ChildSpan(LifeDate.Parse("1990-06-01"), "2000-05", null) == new MonthSpan("2000-05", "2008-06"),
            "A child moving in later starts at the home's start and leaves at 18.");
  }

  private static void HouseholdSuggestionsOfferPartnersAndChildren()
  {
    const int bob = 0, anna = 1, kid = 2, late = 3, member = 4, memberKid = 5;
    var graph = new RelationshipGraph(
    [
      new PersonLink(anna, bob, RelationshipKind.Partner),
      new PersonLink(kid, bob, RelationshipKind.Child),
      new PersonLink(late, bob, RelationshipKind.Child),
      new PersonLink(memberKid, member, RelationshipKind.Child),
    ]);
    var born = new Dictionary<int, LifeDate?> { [kid] = LifeDate.Parse("2001-03-01"), [late] = LifeDate.Parse("2030") };
    var home = new HomeRecord(1, HomeKind.Home, 59.9, 10.7, 80, [new HomeStay(bob, "1998-01", "2025-12"), new HomeStay(member, "1998-01", "2025-12")]);
    var cabin = home with { Id = 2, Kind = HomeKind.Cabin };
    var suggestions = Households.Suggest([home, cabin], graph, person => born.GetValueOrDefault(person), []);
    Require(suggestions.Any(s => s.Person == anna && !s.IsChild && s.Span == new MonthSpan("1998-01", "2025-12") && s.ViaKind == RelationshipKind.Partner),
            "An adult resident's partner is suggested for that stay's period.");
    Require(suggestions.Any(s => s.Person == kid && s.IsChild && s.Span == new MonthSpan("2001-03", "2019-03")), "A child is suggested for their child years.");
    Require(suggestions.Any(s => s.Person == memberKid && s.ViaPerson == member), "Children of adult residents are suggested too.");
    Require(suggestions.All(s => s.Person != late), "A child born after the home ended is not suggested.");
    Require(suggestions.All(s => s.HomeId == 1), "Cabins and other places get no household suggestions.");
    Require(Households.Suggest([home], graph, person => born.GetValueOrDefault(person), [(1, anna)]).All(s => s.Person != anna), "A dismissed pair is never offered again.");
    var died = new Dictionary<int, LifeDate?> { [anna] = LifeDate.Parse("2014-05-25") };
    var widowed = Households.Suggest([home], graph, person => born.GetValueOrDefault(person), [], diedOf: person => died.GetValueOrDefault(person));
    Require(widowed.Any(s => s.Person == anna && s.Span == new MonthSpan("1998-01", "2014-05")), "Someone who died is suggested for the home's time only until the month they died.");
    var later = home with { Stays = [new HomeStay(bob, "2016-01", null)] };
    Require(Households.Suggest([later], graph, person => born.GetValueOrDefault(person), [], diedOf: person => died.GetValueOrDefault(person)).All(s => s.Person != anna),
            "Someone who died before a home's time began is never suggested for it.");
    var candidates = Households.Candidates(graph, bob);
    Require(candidates[0].Person == anna && candidates[0].OnByDefault && candidates.Any(c => c.Person == kid && c.IsChild && c.OnByDefault),
            "Partners and children are household candidates ticked by default.");

    // Multiple disjoint stays by an adult at the same home suggest each disjoint stay (and skip spans the person already covers).
    var disjointHome = home with { Stays = [new HomeStay(bob, "1980-01", "1990-12"), new HomeStay(bob, "2002-01", "2016-04")] };
    var disjointSuggestions = Households.Suggest([disjointHome], graph, person => born.GetValueOrDefault(person), [])
        .Where(s => s.Person == anna)
        .Select(s => s.Span)
        .ToArray();
    Require(disjointSuggestions.SequenceEqual([new MonthSpan("1980-01", "1990-12"), new MonthSpan("2002-01", "2016-04")]),
            "Disjoint adult stays at the same home each generate a partner suggestion.");
    var partiallyCovered = disjointHome with { Stays = [.. disjointHome.Stays, new HomeStay(anna, "1980-01", "1990-12")] };
    var remainingSuggestions = Households.Suggest([partiallyCovered], graph, person => born.GetValueOrDefault(person), [])
        .Where(s => s.Person == anna)
        .Select(s => s.Span)
        .ToArray();
    Require(remainingSuggestions.SequenceEqual([new MonthSpan("2002-01", "2016-04")]),
            "An existing stay only suppresses overlapping suggestions for that person and still suggests later disjoint return stays.");
  }

  private static void FamilyTreeRowsFollowGenerations()
  {
    const int me = 0, mum = 1, dad = 2, gran = 3, kid = 4, partner = 5, aunt = 6;
    var links = new[]
    {
      new PersonLink(mum, me, RelationshipKind.Parent),
      new PersonLink(dad, me, RelationshipKind.Parent),
      new PersonLink(gran, mum, RelationshipKind.Parent),
      new PersonLink(kid, me, RelationshipKind.Child),
      new PersonLink(partner, me, RelationshipKind.Partner),
      new PersonLink(mum, dad, RelationshipKind.Partner),
      new PersonLink(me, 9, RelationshipKind.Friend),
    };
    var suggestions = FamilySuggestions.Compute(links, []);
    var tree = FamilyTreeLayout.Build(me, links, suggestions.Where(s => s.A == aunt || s.B == aunt));
    Require(tree is not null && tree.Rows == 4, "Four generations make four rows.");
    var nodes = tree!.Nodes.ToDictionary(node => node.Person);
    Require(nodes[gran].Generation == 2 && nodes[mum].Generation == 1 && nodes[me].Generation == 0 && nodes[kid].Generation == -1, "Generations spread from the user.");
    Require(nodes[gran].Row == 0 && nodes[kid].Row == 3, "The oldest generation is the top row.");
    Require(!nodes.ContainsKey(9), "Friends do not join the family tree.");
    Require(Math.Abs(nodes[me].Column - nodes[partner].Column) == 1 && Math.Abs(nodes[mum].Column - nodes[dad].Column) == 1, "Partners stand next to each other.");
    Require(tree.Widest == 2 && nodes[gran].Column == 0.5, "Rows are centred on the widest row.");
    Require(FamilyTreeLayout.Build(-1, links, []) is null && FamilyTreeLayout.Build(me, [], []) is null, "No tree without the user or with fewer than 2 people.");
    var withSuggestion = FamilyTreeLayout.Build(me, [new PersonLink(mum, me, RelationshipKind.Parent), new PersonLink(aunt, mum, RelationshipKind.Sibling)],
            FamilySuggestions.Compute([new PersonLink(mum, me, RelationshipKind.Parent), new PersonLink(aunt, mum, RelationshipKind.Sibling)], []));
    Require(withSuggestion!.ParentOf.Count == 1 && withSuggestion.Nodes.Any(node => node.Person == aunt), "Suggested links bring their people into the tree.");
  }

  private static void PortraitScoresPreferMidSizedFacesAlone()
  {
    Require(Math.Abs(PersonPortraits.Score(0.3f, false) - 0.3f) < 1e-6, "A face 0.3 wide scores 0.3.");
    Require(Math.Abs(PersonPortraits.Score(0.3f, true) - 0.33f) < 1e-6, "Alone in the photo, 1.1 times as much.");
    Require(Math.Abs(PersonPortraits.Score(0.45f, false) - 0.45f) < 1e-6, "0.45 wide is the best size.");
    Require(Math.Abs(PersonPortraits.Score(0.9f, false) - (0.45f * 0.25f)) < 1e-6, "A face filling the frame scores min(w, 0.45) × (0.45 / w)².");
  }

  private static void PortraitsSkipVeiledItemsAndHonourTheChosenFace()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var ben = library.AddPerson();
    var axis = library.NewAxis();
    var alone = library.AddItem();
    var small = library.AddFace(alone, library.Toward(axis, 0.8), box: [0.5f, 0.5f, 0.2f, 0.2f]);
    var veiled = library.AddItem();
    var big = library.AddFace(veiled, library.Toward(axis, 0.8), box: [0.5f, 0.5f, 0.4f, 0.4f]);
    var group = library.AddItem();
    var mid = library.AddFace(group, library.Toward(axis, 0.8), box: [0.3f, 0.5f, 0.3f, 0.3f]);
    library.SetNames(group, new FaceItemNames(Tagged: [ben]));
    var benOnly = library.AddItem();
    library.SetNames(benOnly, new FaceItemNames(Tagged: [ben]));
    var session = library.Build(intents =>
    {
      intents.SetAnswer(small, FaceAnswer.Person, anna);
      intents.SetAnswer(big, FaceAnswer.Person, anna);
      intents.SetAnswer(mid, FaceAnswer.Person, anna);
    });
    var portraits = PersonPortraits.Build(session, item => item == veiled, _ => true);
    Require(portraits[anna].Face == mid,
            "The best-scoring face that is not veiled is the portrait: 0.3 wide with someone else beats 0.2 wide alone (1.1x tie-breaker).");
    Require(portraits[anna].Face != big, "A portrait never comes from a veiled minnex item.");
    Require(portraits[ben].IsPhoto && portraits[ben].Item == benOnly, "Without a face region, a photo where they are alone.");
    var chosen = PersonPortraits.Build(session, item => item == veiled, _ => true, new Dictionary<int, int> { [anna] = small });
    Require(chosen[anna].Face == small, "The face the user chose wins while it is still theirs.");
    var hidden = PersonPortraits.Build(session, item => item == veiled, _ => true, new Dictionary<int, int> { [anna] = big });
    Require(hidden[anna].Face != big, "A chosen face in a veiled minnex item is not used.");
  }

  private static void PortraitsOfManyMinnexItemsGoToTheFirstOfEqualCandidates()
  {
    // Enough minnex items that portraits are read in several ranges side by side.
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var ben = library.AddPerson();
    var axis = library.NewAxis();
    var items = Enumerable.Range(0, 20_000).Select(_ => library.AddItem()).ToArray();
    var faces = new[] { 3, 9_000, 15_000, 19_990 }
        .Select(index => library.AddFace(items[index], library.Toward(axis, 0.8), box: [0.5f, 0.5f, 0.2f, 0.2f]))
        .ToArray();
    foreach (var index in new[] { 4_500, 12_000, 18_000 })
    {
      library.SetNames(items[index], new FaceItemNames(Tagged: [ben]));
    }

    var session = library.Build(intents =>
    {
      foreach (var face in faces)
      {
        intents.SetAnswer(face, FaceAnswer.Person, anna);
      }
    });
    var portraits = PersonPortraits.Build(session, item => item == items[3], _ => true);
    Require(portraits[anna].Face == faces[1], "Of equal faces, the portrait is the one in the first minnex item that is not veiled, across ranges.");
    Require(portraits[ben].IsPhoto && portraits[ben].Item == items[4_500], "Of equal photos, the portrait is the first minnex item, across ranges.");
  }

  private static void WhosePlaceNeedsRadiusAndPeriod()
  {
    const double lat = 59.9139, lon = 10.7522;
    var north = 50.0 / 111_195.0;
    PlacedItem?[] items =
    [
      new PlacedItem(lat + north, lon, false, MonthNumber.Of(2003, 6)),
      new PlacedItem(lat + north, lon, false, MonthNumber.Of(2007, 6)),
      new PlacedItem(lat + (north * 2), lon, false, MonthNumber.Of(2003, 6)),
      new PlacedItem(lat, lon, true, MonthNumber.Of(2003, 6)),
      new PlacedItem(lat, lon, false, null),
      null,
    ];
    var grid = new PlacedItemGrid(items);
    var home = new WhosePlaceTarget(7, false, lat, lon, 80, MonthNumber.Parse("1998-01"), MonthNumber.Parse("2005-12"));
    var matches = WhosePlace.Match(grid, [home]).ToDictionary(match => match.Item);
    Require(matches.ContainsKey(0), "A GPS photo 50 m from an 80 m home, in 2003, is at that home.");
    Require(!matches.ContainsKey(1), "One from 2007, after the home's period, is not.");
    Require(!matches.ContainsKey(2), "One 100 m away is outside the radius.");
    Require(matches[3].Inferred, "A photo placed by an inferred position is marked as such.");
    Require(!matches.ContainsKey(4), "Without a capture time, no place.");
    Require(Math.Abs(GeoDistance.Metres(lat, lon, lat + north, lon) - 50) < 0.5, "Distances are great-circle metres.");
    Require(MonthNumber.Parse("2005-12") == MonthNumber.Of(2005, 12) && MonthNumber.Parse("2005") is null && MonthNumber.Within(MonthNumber.Of(2005, 12), null, MonthNumber.Of(2005, 12)),
            "Periods compare month by month and include their end months.");
    var cabin = new WhosePlaceTarget(8, false, lat, lon, 150);
    var both = WhosePlace.Match(grid, [cabin, home]).Single(match => match.Item == 0);
    Require(both.Places.SequenceEqual([8, 7]), "An item can be at several places, in check order.");
  }

  private static void WorkplacePlacesCountDuringStints()
  {
    const double lat = 60.39, lon = 5.32;
    var grid = new PlacedItemGrid([new PlacedItem(lat, lon, false, MonthNumber.Of(2011, 3)), new PlacedItem(lat, lon, false, MonthNumber.Of(2015, 3))]);
    var office = new WhosePlaceTarget(1, true, lat, lon, 150, Stints: [(MonthNumber.Of(2010, 1), MonthNumber.Of(2012, 12))]);
    Require(WhosePlace.ItemsAt(grid, office).SequenceEqual([0]), "An office counts only in months when a recorded person worked there.");
    var nobody = office with { Stints = [] };
    Require(WhosePlace.ItemsAt(grid, nobody).SequenceEqual([0, 1]), "An office of a workplace with no recorded people counts at all times.");
  }

  private static void UserPlacesTakeTheirPhotos()
  {
    const double lat = 59.91, lon = 10.75;
    var grid = new PlacedItemGrid([new PlacedItem(lat, lon, false, null), new PlacedItem(lat, lon, true, null), new PlacedItem(lat + 0.01, lon, false, null)]);
    var assigned = UserPlaceAssignment.Assign(grid, [new UserPlaceArea(1, lat, lon, 60), new UserPlaceArea(2, lat, lon, 90)]);
    Require(assigned.Count == 1 && assigned[0] == 2, "Items within a user place's radius take it; a later place wins; inferred positions do not take the name.");
    Require(UserPlaceAssignment.Assign(grid, [new UserPlaceArea(1, lat, lon, 60)], item => item == 0).Count == 0, "An item the user named a place for keeps it.");
  }

  private static IEnumerable<RecurringPlaceItem> Visits(int item, double lat, double lon, DateTime first, int days, int hour, int[]? people = null)
  {
    for (var d = 0; d < days; d++)
    {
      yield return new RecurringPlaceItem(item + d, lat + (d * 0.00001), lon, first.AddDays(d).Date.AddHours(hour), people);
    }
  }

  private static void RecurringPlacesNeedFourDays()
  {
    const double lat = 59.95, lon = 10.8;
    var three = RecurringPlaces.Find([.. Visits(0, lat, lon, new DateTime(2020, 3, 2), 3, 12)], [], [], [], []);
    Require(three.Count == 0, "A spot photographed on 3 days is not a recurring place.");
    var four = RecurringPlaces.Find([.. Visits(0, lat, lon, new DateTime(2020, 3, 2), 4, 12, [5])], [], [], [], []);
    Require(four.Count == 1 && four[0].Days == 4 && four[0].ItemCount == 4, "On 4 days it is.");
    Require(four[0].RadiusM == 60, "The radius is clamped to at least 60 m.");
    Require(four[0].People.SequenceEqual([(5, 4)]) && four[0].Representatives.Count == 4, "It lists the people in its photos and representatives.");
    Require(four[0].FirstDay == "2020-03-02" && four[0].LastDay == "2020-03-05", "It spans its first and last day.");
  }

  private static void RecurringPlacesHintCoverAndDismissals()
  {
    const double lat = 59.95, lon = 10.8;
    // Monday 2 March 2020 onward: evenings make a home; weekdays by day make a workplace.
    var evening = RecurringPlaces.Find([.. Visits(0, lat, lon, new DateTime(2020, 3, 2), 5, 20)], [], [], [], []);
    Require(evening[0].Hint == RecurringPlaceHint.Home && evening[0].Pattern == RecurringPlacePattern.Evening, "Photos in the evening on 40% of the days hint home.");
    var work = RecurringPlaces.Find([.. Visits(0, lat, lon, new DateTime(2020, 3, 2), 5, 10)], [], [], [], []);
    Require(work[0].Hint == RecurringPlaceHint.Work, "Weekdays by day on 60% of the days hint work.");
    var weekends = RecurringPlaces.Find([.. Visits(0, lat, lon, new DateTime(2020, 3, 7), 2, 12), .. Visits(10, lat, lon, new DateTime(2020, 3, 14), 2, 12)], [], [], [], []);
    Require(weekends[0].Hint == RecurringPlaceHint.Cabin, "Weekends on 60% of the days hint a cabin.");
    var covered = RecurringPlaces.Find([.. Visits(0, lat, lon, new DateTime(2020, 3, 2), 4, 12)], [], [new PlaceCircle(lat + (150.0 / 111_195), lon, 80)], [], []);
    Require(covered[0].Covered, "A home within its radius + 120 m covers a recurring place.");
    var dismissedAt = evening[0];
    var moved = RecurringPlaces.Find(
            [.. Visits(0, lat, lon, new DateTime(2020, 3, 2), 5, 20), .. Visits(20, lat + (30.0 / 111_195), lon, new DateTime(2021, 3, 2), 6, 20)],
            [],
            [],
            [],
            [new PlaceCircle(dismissedAt.Latitude, dismissedAt.Longitude, dismissedAt.RadiusM)]);
    Require(moved.Count == 0, "New photos 30 m away that move the median centre do not bring a dismissed place back.");
  }

  private static void VisitTimelinesAddEvidenceOrPlaces()
  {
    const double lat = 59.95, lon = 10.8;
    var photos = Visits(0, lat, lon, new DateTime(2020, 3, 2), 4, 20).ToArray();
    VisitRecord Visit(string name, double vlat, double accuracy, int day, string? kind = null) =>
            new(name, kind, "timeline", vlat, lon, accuracy, new DateTime(2021, 1, day, 9, 0, 0), new DateTime(2021, 1, day, 17, 0, 0));
    var precise = RecurringPlaces.Find(photos, [Visit("Café", lat, 20, 1), Visit("Café", lat, 20, 2), Visit("Café", lat, 30, 3)], [], [], []);
    Require(precise.Count == 1 && precise[0].VisitEvidence is { Visits: 3, AccuracyM: 30 } && precise[0].Name == "Café",
            "A precise visit group within 200 m of a photo place adds its evidence and names it.");
    var rough = RecurringPlaces.Find(photos, [Visit("Hytte", lat, 550, 1), Visit("Hytte", lat, 550, 2), Visit("Hytte", lat, 550, 3)], [], [], []);
    Require(rough.Count == 2 && rough.Any(place => place.Pattern == RecurringPlacePattern.Visits && place.Hint == RecurringPlaceHint.Cabin && place.RadiusM == 80),
            "A visit group rougher than 200 m is a place of its own, with a hint from its name.");
    var few = RecurringPlaces.Find([], [Visit("Office", lat, 20, 1), Visit("Office", lat, 20, 2)], [], [], []);
    Require(few.Count == 0, "Places visited fewer than 3 times are not kept.");
  }

  private static CircleItem Photo(long moment, int year, params int[] persons) =>
          new(moment, new DateTime(year, 6, 1), null, persons, []);

  private static void UntangleFindsPeriodsEventsAndBridges()
  {
    // Anna, Bo and Cato in 2003–2005; Bo, Dag and Eli in 2010–2012: one circle in two periods with Bo in both.
    var items = new List<CircleItem>();
    var moment = 0L;
    foreach (var year in new[] { 2003, 2003, 2004, 2005, 2005 })
    {
      items.Add(new CircleItem(++moment, new DateTime(year, 3, (int)moment), null, [1, 2, 3], []));
    }

    foreach (var year in new[] { 2010, 2011, 2011, 2012, 2012 })
    {
      items.Add(new CircleItem(++moment, new DateTime(year, 3, (int)moment), null, [2, 4, 5], []));
    }

    var graph = SocialCircles.Graph(items);
    string[] circle = ["p1", "p2", "p3", "p4", "p5"];
    var periods = CircleUntangle.Periods(graph, circle);
    Require(periods is { Count: 2 } && periods[0] is { FirstYear: 2003, LastYear: 2005, Moments: 5 } && periods[1] is { FirstYear: 2010, LastYear: 2012 },
            "A circle with a gap of 3 years or more is two periods.");
    Require(periods![0].Keys.Order().SequenceEqual(new[] { "p1", "p2", "p3" }) && periods[1].Keys.Order().SequenceEqual(new[] { "p2", "p4", "p5" }),
            "Each period has its own members; a person in both is in both.");
    Require(CircleUntangle.Periods(graph, ["p1", "p2", "p3"]) is null, "A circle together in one stretch of years is one period.");
    var bo = CircleUntangle.Members(graph, circle).Single(span => span.Key == "p2");
    Require(bo is { Moments: 10, FirstYear: 2003, LastYear: 2012 }, "A member's span is the years of the circle's moments they are in.");
    Require(CircleUntangle.Strength(graph, circle).Strength == CircleStrength.Clear, "A circle whose members are only with each other, on many days, is clear.");

    // Six people in five photos of one day: an event, not a circle.
    var party = SocialCircles.Graph(Enumerable.Range(1, 5).Select(at => new CircleItem(at, new DateTime(2012, 8, 4, 12, at, 0), null, [11, 12, 13, 14, 15, 16], [])));
    Require(CircleUntangle.OneDay(party, ["p11", "p12", "p13", "p14", "p15", "p16"]) == new DateOnly(2012, 8, 4), "Most of a circle's photos on one day make it an event.");
    Require(CircleUntangle.OneDay(graph, circle) is null, "Photos over many days are no event.");
    Require(CircleUntangle.Strength(party, ["p11", "p12", "p13", "p14", "p15", "p16"]).Strength == CircleStrength.Unsure, "A group together on one day only is unsure, however closed it is.");
    var wedding = SocialCircles.Graph(items.Concat(Enumerable.Range(0, 30).Select(at => new CircleItem(100 + at, new DateTime(2006, 9, 2, 14, at, 0), null, [1, 2, 3, 4, 5, 6], []))));
    Require(CircleUntangle.OneDay(wedding, ["p1", "p2", "p3", "p4", "p5", "p6"]) is null, "A group seen on many days is a circle, even when one big day holds most of its photos.");

    // Ivar is often with both periods' people: he links them.
    var linked = items.ToList();
    for (var at = 0; at < 4; at++)
    {
      linked.Add(new CircleItem(++moment, new DateTime(2006 + at, 1, 1), null, [9, 1], []));
      linked.Add(new CircleItem(++moment, new DateTime(2013 + at, 1, 1), null, [9, 4], []));
    }

    var bridges = CircleUntangle.Bridges(SocialCircles.Graph(linked), [["p1", "p3"], ["p4", "p5"]]);
    Require(bridges.Any(bridge => bridge.Key == "p9" && bridge.Own is null && bridge.Links.Select(link => link.Circle).Order().SequenceEqual(new[] { 0, 1 })),
            "Someone often with the members of two circles links them, with the years of each.");
    Require(bridges.Single(bridge => bridge.Key == "p9").Links.Single(link => link.Circle == 1) is { Moments: 4, FirstYear: 2013, LastYear: 2016 },
            "A link has the moments and years the person shares with that circle.");
  }

  private static void CircleLinksNeedTwoSharedMoments()
  {
    var once = SocialCircles.Graph([Photo(1, 2020, 1, 2), Photo(2, 2020, 1), Photo(3, 2020, 2)]);
    Require(once.Edges.Count == 0, "Two people who share only 1 moment have no link.");
    var twice = SocialCircles.Graph([Photo(1, 2020, 1, 2), Photo(2, 2021, 1, 2)]);
    Require(twice.Edges.Single() == new CircleEdge("p1", "p2", 2), "With 2 shared moments they do.");
    var burst = SocialCircles.Graph([Photo(1, 2020, 1, 2), Photo(1, 2020, 1, 2), Photo(1, 2020, 1, 2)]);
    Require(burst.Edges.Count == 0 && burst.Moments.Count == 1, "Burst frames of one photo count as one moment.");
    var hidden = SocialCircles.Graph([Photo(1, 2020, 1, 2), Photo(2, 2021, 1, 2, 3)], hiddenPersons: new HashSet<int> { 3 });
    Require(hidden.Edges.Count == 0, "Minnex items with a hidden person are left out.");
    var collage = SocialCircles.Graph([Photo(1, 2020, 1, 2), new CircleItem(2, new DateTime(2021, 6, 1), null, [1, 2], [], Collage: true)]);
    Require(collage.Edges.Count == 0 && collage.Moments.Count == 1, "A collage is left out: its people were not together.");
    var groups = SocialCircles.Graph(
    [
      new CircleItem(1, null, null, [1], [40]),
      new CircleItem(2, null, null, [1], [40]),
      new CircleItem(3, null, null, [1], [41]),
      new CircleItem(4, null, null, [1], [41]),
      new CircleItem(5, null, null, [], [40]),
    ]);
    Require(groups.Nodes.Any(node => node.Key == "g40") && groups.Nodes.All(node => node.Key != "g41"), "Unknown groups need 3 or more moments.");
    Require(groups.TotalUnknownRecurringGroups == 1, $"Expected 1 recurring unknown group, got {groups.TotalUnknownRecurringGroups}.");

    var manyItems = new List<CircleItem>();
    long momentId = 100;
    for (var group = 0; group < 30; group++)
    {
      for (var repeat = 0; repeat < 3; repeat++)
      {
        manyItems.Add(new CircleItem(momentId++, new DateTime(2022, 1, 1), null, [1], [100 + group]));
      }
    }

    var capped = SocialCircles.Graph(manyItems);
    var unnamedNodeCount = capped.Nodes.Count(node => !node.IsPerson);
    Require(unnamedNodeCount == SocialCircles.MaximumGroups, $"Graph keeps top {SocialCircles.MaximumGroups} unnamed groups, got {unnamedNodeCount}.");
    Require(capped.TotalUnknownRecurringGroups == 30, $"Graph reports all 30 recurring unknown groups before capping, got {capped.TotalUnknownRecurringGroups}.");
  }

  private static void CirclesLeaveOutTheUserAndAreStable()
  {
    const int me = 0;
    var items = new List<CircleItem>();
    long moment = 0;
    // Two cliques that the user joins: 1-2-3 and 4-5-6, each pair in 3 moments together, all with the user.
    foreach (var clique in new[] { new[] { 1, 2, 3 }, new[] { 4, 5, 6 } })
    {
      for (var repeat = 0; repeat < 3; repeat++)
      {
        items.Add(Photo(moment++, 2019 + repeat, [me, .. clique]));
      }
    }

    items.Add(Photo(moment++, 2022, 3, 4));
    items.Add(Photo(moment, 2022, 3, 4));
    var graph = SocialCircles.Graph(items, me);
    Require(graph.Me == "p0" && graph.Nodes.Any(node => node.Key == "p0"), "The user stays in the graph.");
    var circles = SocialCircles.FindCircles(graph);
    Require(circles.All(circle => !circle.Contains("p0")), "The user never appears inside a found circle.");
    Require(circles.Count == 2 && circles.Any(c => c.Order().SequenceEqual(["p1", "p2", "p3"])) && circles.Any(c => c.Order().SequenceEqual(["p4", "p5", "p6"])),
            "The two groups of friends are two circles.");
    var again = SocialCircles.FindCircles(SocialCircles.Graph(Enumerable.Reverse(items), me));
    Require(again.Count == circles.Count && again.Zip(circles).All(pair => pair.First.SequenceEqual(pair.Second)), "The same graph always gives the same circles.");
  }

  private static void CirclesAreNamedByWhatMembersShare()
  {
    const int me = 0;
    var names = new Dictionary<int, string> { [1] = "Anna Berg", [2] = "Bob Berg", [3] = "Carl Dahl", [4] = "Dora", [5] = "Eve Lund" };
    CoAppearanceGraph Graph(params int[] members)
    {
      var items = new List<CircleItem>();
      for (var i = 0; i < 3; i++)
      {
        items.Add(new CircleItem(i, new DateTime(2015 + i, 1, 1), i < 2 ? "Oslo" : "Bergen", members, []));
      }

      return SocialCircles.Graph(items, me);
    }

    var family = new RelationshipGraph([new PersonLink(1, me, RelationshipKind.Sibling), new PersonLink(3, me, RelationshipKind.Cousin)]);
    var graph = Graph(1, 3, 4);
    var described = SocialCircles.Describe(graph, SocialCircles.FindCircles(graph)[0], family, me, names.GetValueOrDefault);
    Require(described.Rule == CircleNameRule.Family && described.Count == 2 && described.NamedMembers == 3, "Two of three named members family of the user: Family, 2 of 3.");
    Require(described.Moments == 3 && described.FirstYear == 2015 && described.LastYear == 2017, "A circle's moments and years come from moments with 2 or more members.");
    graph = Graph(1, 2, 3);
    var surname = SocialCircles.Describe(graph, SocialCircles.FindCircles(graph)[0], new RelationshipGraph([]), me, names.GetValueOrDefault);
    Require(surname.Rule == CircleNameRule.Surname && surname.Value == "Berg" && surname.Count == 2, "Two of three share a surname: The Bergs.");
    var workplaces = new Dictionary<int, IReadOnlySet<int>> { [77] = new HashSet<int> { 2, 3 } };
    var work = SocialCircles.Describe(graph, SocialCircles.FindCircles(graph)[0], new RelationshipGraph([]), me, names.GetValueOrDefault, workplaces);
    Require(work.Rule == CircleNameRule.Workplace && work.Value == "77", "A workplace 2 of 3 worked at names the circle before a surname.");
    graph = Graph(3, 4, 5);
    var members = SocialCircles.Describe(graph, SocialCircles.FindCircles(graph)[0], new RelationshipGraph([]), me, names.GetValueOrDefault);
    Require(members.Rule == CircleNameRule.Place && members.Value == "Oslo", "Two of three moments at one place (67%): named by the place.");
    Require(SocialCircles.Surname("Anna Berg") == "Berg" && SocialCircles.Surname("Dora") is null, "A surname is the last word of a name of two or more words.");
  }

  private static void CircleOffersExtendSharedFacts()
  {
    const int me = 0;
    string[] circle = ["p1", "p2", "p3", "p4", "p5", "g9"];
    var relationships = new RelationshipGraph(
    [
      new PersonLink(1, me, RelationshipKind.Colleague),
      new PersonLink(2, me, RelationshipKind.Colleague),
      new PersonLink(5, me, RelationshipKind.Sibling),
    ]);
    var workplaces = new Dictionary<int, IReadOnlySet<int>> { [7] = new HashSet<int> { 1, 2, 3 }, [8] = new HashSet<int> { 4 } };
    var circles = new Dictionary<int, string[]> { [1] = ["Work"], [2] = ["Work"], [3] = ["Hiking"] };
    var offers = CircleOffers.For(circle, me, relationships, workplaces, person => circles.GetValueOrDefault(person) ?? []);
    Require(offers.Count == 2, "At most 2 offers per circle.");
    Require(offers[0].Type == CircleOfferType.Workplace && offers[0].Value == "7" && offers[0].Rest.SequenceEqual([4, 5]), "The most shared fact first: a workplace 3 of 5 worked at, offered to the other 2.");
    Require(offers[1].Type == CircleOfferType.Relationship && offers[1].Value == "colleague" && offers[1].Rest.SequenceEqual([3, 4]),
            "A relationship to the user is not offered to someone who is already related to the user.");
    Require(offers.All(offer => !(offer.Type == CircleOfferType.Circle && offer.Value == "Work")), "Work is carried by the colleague relationship.");
    Require(CircleOffers.For(["p1", "p2", "g9"], me, relationships, workplaces, _ => []).Count == 0, "Circles with fewer than 3 named members get no offers.");
    var refused = CircleOffers.For(circle, me, relationships, workplaces, person => circles.GetValueOrDefault(person) ?? [], (person, type, value) => person == 4 && type == CircleOfferType.Workplace && value == "7");
    Require(refused[0].Type == CircleOfferType.Workplace && refused[0].Rest.SequenceEqual([5]), "Someone the user said no to for an offer is not asked again; the others still are.");
  }

  private static void RecurringPlaceBoundaries()
  {
    const double lat = 59.95, lon = 10.8;
    var monday = new DateTime(2020, 3, 2);
    // 2 of 5 days with an evening photo is 40%: home. 1 of 5 is 20%, and the weekday daytime photos make it work.
    var two = RecurringPlaces.Find([.. Visits(0, lat, lon, monday, 2, 19), .. Visits(10, lat, lon, monday.AddDays(2), 3, 10)], [], [], [], []);
    Require(two[0].Hint == RecurringPlaceHint.Home, "Evening photos on 40% of the days hint home.");
    var one = RecurringPlaces.Find([.. Visits(0, lat, lon, monday, 1, 19), .. Visits(10, lat, lon, monday.AddDays(1), 4, 10)], [], [], [], []);
    Require(one[0].Hint == RecurringPlaceHint.Work, "Evening photos on 20% of the days do not.");
    // Photos on four days at a cell's centre, and on one day at each corner of the 3 x 3 cells around it: the 80th
    // percentile distance (about 290 m) is past 250 m.
    var cell = RecurringPlaces.GridDegrees;
    var centreLat = 500 * cell;
    var scale = Math.Cos(centreLat * Math.PI / 180);
    var centreLon = Math.Round(10.5 * scale / cell) * cell / scale;
    var spread = new List<RecurringPlaceItem>();
    spread.AddRange(Visits(0, centreLat, centreLon, monday, 4, 12));
    var k = 100;
    var day = 10;
    foreach (var (dy, dx) in new[] { (1.3, 1.3), (-1.3, 1.3), (1.3, -1.3), (-1.3, -1.3) })
    {
      for (var i = 0; i < 5; i++)
      {
        spread.Add(new RecurringPlaceItem(k++, centreLat + (dy * cell), centreLon + (dx * cell / scale), monday.AddDays(day).AddHours(12 + i)));
      }

      day++;
    }

    var wide = RecurringPlaces.Find(spread, [], [], [], []);
    Require(wide.Count == 1 && wide[0].RadiusM == 250, "The radius is clamped to at most 250 m.");
  }

  private static void CirclesKeepTheTwentyFourMostSeenGroups()
  {
    var items = new List<CircleItem>();
    long moment = 0;
    for (var group = 0; group < 30; group++)
    {
      // Group g is seen in 3 + (g % 5) moments, always with person 1.
      for (var m = 0; m < 3 + (group % 5); m++)
      {
        items.Add(new CircleItem(moment++, null, null, [1], [group]));
      }
    }

    var graph = SocialCircles.Graph(items);
    Require(graph.Nodes.Count(node => !node.IsPerson) == 24, "At most the 24 most seen unknown groups are nodes.");
    Require(graph.Nodes.Where(node => !node.IsPerson).All(node => node.Moments >= 4), "The least seen groups are the ones left out.");
  }

  private static void PeopleMapStaysAndMoves()
  {
    const int anna = 0, kid = 1, ben = 2;
    const double lat = 59.91, lon = 10.75;
    var flat = new HomeRecord(1, HomeKind.Home, lat, lon, 80, [new HomeStay(anna, "2000-01", null), new HomeStay(kid, "2002-05", "2004-12")]);
    var house = new HomeRecord(2, HomeKind.Home, lat + 0.02, lon, 80, [new HomeStay(anna, "2005-03", null)]);
    var nearby = new HomeRecord(3, HomeKind.Home, lat + 0.02 + (500.0 / 111_195), lon, 80, [new HomeStay(anna, "2012-01", "2014-12")]);
    var office = new WorkplaceSite(9, 4, WorkplaceSiteKind.Office, lat, lon + 0.1, [(ben, "2010-01", null), (ben, "2018-01", "2019-12")]);
    var stays = PeopleMap.Stays([flat, house, nearby], [office], diedYearOf: person => person == ben ? 2021 : null);
    var annaFlat = stays.Single(stay => stay.Person == anna && stay.Place == 1);
    Require(annaFlat.FromYear == 2000 && annaFlat.ToYear == 2005, "A home without an end ends, on the map, in the year the next home begins.");
    Require(stays.Single(stay => stay.Person == kid).FromYear == 2002 && stays.Single(stay => stay.Person == kid).ToYear == 2004, "A resident stays for their own period.");
    Require(stays.Count(stay => stay.Person == ben) == 2 && stays.Where(stay => stay.Person == ben).All(stay => stay.Kind == HomeKind.Work)
        && stays.First(stay => stay.Person == ben && stay.FromYear == 2010).ToYear == 2021, "Multiple disjoint stays at a place are preserved and open-ended stays cap at the year of death.");
    Require(annaFlat.LivedThen(2003) && !annaFlat.LivedThen(2006), "A stay shows in the years it covers.");
    var moves = PeopleMap.Moves(stays);
    Require(moves.Count == 1 && moves[0].From.Place == 1 && moves[0].To.Place == 2 && moves[0].Year == 2005, "A move between homes more than 800 m apart shows from the year the later home starts.");
    var colours = PeopleMap.Colours(stays);
    Require(colours[anna] == 0 && colours[kid] == 1 && colours[ben] == 2, "Colours follow the order people first appear.");
  }

  private static void PersonStatisticsCountEveryPhoto()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var ben = library.AddPerson();
    var carl = library.AddPerson();
    var axis = library.NewAxis();
    var y2014 = new DateTime(2014, 5, 1);
    var small = library.AddItem(y2014);
    var smallFace = library.AddFace(small, library.Toward(axis, 0.8), box: [0.5f, 0.5f, 0.1f, 0.1f]);
    var veiled = library.AddItem(y2014.AddDays(1));
    var bigFace = library.AddFace(veiled, library.Toward(axis, 0.8), box: [0.5f, 0.5f, 0.4f, 0.4f]);
    var withBen = library.AddItem(y2014.AddDays(2));
    library.SetNames(withBen, new FaceItemNames(Tagged: [anna, ben, carl]));
    var alone = library.AddItem(new DateTime(2016, 1, 1));
    library.SetNames(alone, new FaceItemNames(Tagged: [anna]));
    var group = library.AddItem(new DateTime(2016, 2, 1));
    library.SetNames(group, new FaceItemNames(Tagged: [anna, ben]));
    library.SetNames(library.AddItem(), new FaceItemNames(Tagged: [anna]));
    var session = library.Build(intents =>
    {
      intents.SetAnswer(smallFace, FaceAnswer.Person, anna);
      intents.SetAnswer(bigFace, FaceAnswer.Person, anna);
    });
    var places = new Dictionary<int, (string Id, string Name)>
    {
      [small] = ("place_oslo", "Oslo"),
      [veiled] = ("place_oslo", "Oslo"),
      [alone] = ("place_bergen", "Bergen"),
    };
    var stats = PersonStatistics.For(
        session,
        anna,
        item => item == veiled,
        hiddenPersons: new HashSet<int> { carl },
        placesOf: wanted => wanted.Where(places.ContainsKey).ToDictionary(item => item, item => places[item]));
    Require(stats.PhotoCount == 5, "The photo count is every minnex item the person is in that is not veiled, undated ones included.");
    Require(stats.FirstYear == 2014 && stats.LastYear == 2016, "The years come from the dated minnex items.");
    Require(stats.OftenWith.SequenceEqual([(ben, 2)]), "Often with counts shared minnex items and leaves out hidden persons.");
    Require(stats.Places.SequenceEqual([new PersonPlaceCount("place_bergen", "Bergen", 1), new PersonPlaceCount("place_oslo", "Oslo", 1)]), "Places count the person's minnex items that are not veiled, most first.");
    var first = stats.Years[0];
    Require(first.Year == 2014 && first.Count == 2 && first.Item == small && first.Face?.Face == smallFace, "A year counts and pictures only minnex items that are not veiled.");
    var second = stats.Years[1];
    Require(second.Year == 2016 && second.Item == alone && second.Face is null, "Without a face, a photo of them alone that year.");
  }
}
