using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.People;

internal static class PeopleFaceLearningTests
{
  private static void Require(bool condition, string message) => PeopleTestLibrary.Require(condition, message);

  public static void Run()
  {
    EmbeddingDotProductsAreExact();
    NeighbourBoundIsTheLastSimilarityOfAFullRow();
    CalibrationFollowsTheDifferentPersonPercentile();
    CalibrationClampsAndDefaults();
    OwnersFollowAnswersThenRegionsThenAutomaticNames();
    ContradictedRegionsLeaveTheItem();
    AnUnmatchedRegionIsMarked();
    SuggestionNeedsTheLinkAndAClearMargin();
    SuggestionLeavesOutItsPhotoPresentPeopleAndRejections();
    SuggestionIsHeldToTheNearestFaceBound();
    LookAlikesOfSetAsideFacesAreSetAside();
    GroupsNeverHoldTwoFacesOfOnePhotoOrKeptApartFaces();
    AverageLinkageStopsABridgingChain();
    WeakerFacesJoinOnlyOncePerPhoto();
    AutomaticNamesNeedTwentyReferencesAndRuleA();
    AutomaticNamesByRuleBFindUnnamedGroups();
    AutomaticNamesRespectLifeDatesAndOnePerPhoto();
    AutomaticNamesNeverChangeAverages();
    FitBandsFollowAnswersThenLikeness();
    GroupOwnersNeedLikenessAndMargin();
    SuggestedFacesForAPersonSkipTheirPhotos();
    SuggestedFacesNeverOfferAFaceWithAnOwner();
    ACopyOfANamedFaceIsNeverOfferedAsSomeoneElse();
    NameCandidatesRankByLikenessWithTieBreakers();
    NameCandidatesLeaveOutPeopleInThePhotosAndOutsideTheirLives();
    NameCandidatesInACollageOfferWhoIsAlreadyInIt();
    AStrongMatchNamedInSomeOfThesePhotosIsOfferedFirstLoweredWithTheReason();
    MajorityCoOccurringSiblingsAreExcludedUnlessExtraordinarilyAlikeAndPenalizedBehindBetterMatches();
    UnknownGroupListingLeadsWithOneFacePerDay();
    AGroupsLikelyPersonCanBeNamedInSomeOfItsPhotos();
    TwinsNeedTheSameMomentAndCloseFaces();
    RelearningUpdatesAffectedFacesAtOnce();
    RemovingAPersonTakesThemOutOfEveryItem();
    NotTheSamePersonSplitsAGroup();
    AnOutdatedRegroupingIsDropped();
    ImportFacesAreSetAsideRecognisedOrGrouped();
    NamingCountsCountFaces();
    GoodFacesNeedSizeScoreTurnAndSharpness();
    LookAlikesNeedAClearMarginOverNamedPeople();
    WeakerFacesNeedAClearMarginBetweenGroups();
    AutomaticNamesNeedFortyPixelsAndLikeness();
    GroupOwnersNeedAMargin();
    NameCandidatesFavourTheUsersFamily();
    LifeStagesIncludeYoungAdultAdultAndSixtyFivePlus();
    PortraitQualityPrefersRealSharpFrontalOpenEyeFacesOverMetadataAndBadFaces();
    SuggestionGuardrailsRejectWeakPoisonedSingletonsContestedStrangersAndBadAges();
    UnknownGroupListingIgnoresCrossKindTaggedPetsOnPersonClustersAndKeepsThemOnAnimalClusters();
    FitAgeChecksPromoteUnconfirmedFacesAndProtectUserAnswers();
    PeopleQueriesExposeBornDiedAndAgeCheckPayloadsAndSorting();
  }

  private static void EmbeddingDotProductsAreExact()
  {
    var random = new Random(7);
    var values = new sbyte[FaceEmbeddingMatrix.Dimensions * 3];
    random.NextBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()));
    for (var i = 0; i < values.Length; i++)
    {
      values[i] = (sbyte)Math.Clamp((int)values[i], -127, 127);
    }

    var matrix = new FaceEmbeddingMatrix(values);
    for (var a = 0; a < 3; a++)
    {
      for (var b = 0; b < 3; b++)
      {
        long expected = 0;
        for (var d = 0; d < FaceEmbeddingMatrix.Dimensions; d++)
        {
          expected += values[(a * 512) + d] * values[(b * 512) + d];
        }

        Require(FaceEmbeddingMatrix.Dot(matrix.Row(a), matrix.Row(b)) == expected, "The vectorised int8 dot product must equal the scalar sum.");
      }
    }

    Require(Math.Abs(matrix.Cosine(1, 1) - 1f) < 1e-5f, "A face must have cosine 1 with itself.");
  }

  private static void NeighbourBoundIsTheLastSimilarityOfAFullRow()
  {
    var table = new FaceNeighbourTable(3, 2, [1, 2, 0, -1, 0, 1], [0.9f, 0.5f, 0.8f, 0f, 0.7f, 0.6f]);
    Require(Math.Abs(table.Bound(0) - 0.5f) < 1e-6, "A full row binds faces outside it at its last similarity.");
    Require(table.Bound(1) == -1f, "A row that is not full holds every other face, so nothing outside it binds.");
    Require(table.Faces(1).Length == 1, "Empty slots are not neighbours.");
    var reverse = table.BuildReverse();
    Require(reverse.HoldersOf(0).ToArray().Order().SequenceEqual([1, 2]), "The reverse index lists the faces that hold a face.");
  }

  private static void CalibrationFollowsTheDifferentPersonPercentile()
  {
    var random = new Random(11);
    var library = new PeopleTestLibrary();
    var refs = new List<int>();
    var persons = new List<int>();
    var centres = new[] { library.NewAxis(), library.NewAxis(), library.NewAxis(), library.NewAxis() };
    var shared = library.NewAxis();
    for (var p = 0; p < centres.Length; p++)
    {
      for (var i = 0; i < 12; i++)
      {
        // Different people share a little of one axis, with a spread, so their cross similarities vary.
        var face = library.AddFaceInOwnItem(PeopleTestLibrary.Mix(
                (centres[p], 0.8),
                (shared, 0.25 + (random.NextDouble() * 0.35)),
                (library.NewAxis(), 0.5)));
        refs.Add(face);
        persons.Add(p);
      }
    }

    var faces = library.BuildFaces();
    var result = FaceCalibration.Compute(faces, refs.ToArray(), persons.ToArray());
    var different = new List<double>();
    long same = 0;
    for (var i = 0; i < refs.Count; i++)
    {
      for (var j = i + 1; j < refs.Count; j++)
      {
        if (persons[i] == persons[j])
        {
          same++;
        }
        else
        {
          different.Add(faces.Embeddings.Cosine(refs[i], refs[j]));
        }
      }
    }

    different.Sort();
    var rank = 0.995 * (different.Count - 1);
    var low = (int)Math.Floor(rank);
    var percentile = different[low] + ((different[Math.Min(low + 1, different.Count - 1)] - different[low]) * (rank - low));
    var expected = Math.Clamp(percentile + 0.04, 0.28, 0.60);
    Require(Math.Abs(result.Link - expected) < 1e-4, $"The link must be the 99.5th percentile of different-person similarities plus 0.04 ({expected:F5}), not {result.Link:F5}.");
    Require(Math.Abs(result.Average - (result.Link - 0.05f)) < 1e-6, "The average threshold is the link less 0.05.");
    Require(result.SamePersonPairs == same && result.DifferentPersonPairs == different.Count, "Calibration must count its pairs.");
    Require(result.Link >= 0.28f && result.Link <= 0.60f, "The link stays within 0.28..0.60.");
  }

  private static void CalibrationClampsAndDefaults()
  {
    var library = new PeopleTestLibrary();
    var a = library.NewAxis();
    var b = library.NewAxis();
    var close = library.NewAxis();
    var far = new[]
    {
      library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 1))),
      library.AddFaceInOwnItem(PeopleTestLibrary.Mix((b, 1))),
    };
    var near = new[]
    {
      library.AddFaceInOwnItem(PeopleTestLibrary.Mix((close, 0.9), (library.NewAxis(), 0.1))),
      library.AddFaceInOwnItem(PeopleTestLibrary.Mix((close, 0.9), (library.NewAxis(), 0.1))),
    };
    var sameItem = library.AddItem();
    var together = new[]
    {
      library.AddFace(sameItem, PeopleTestLibrary.Mix((a, 1))),
      library.AddFace(sameItem, PeopleTestLibrary.Mix((b, 1))),
    };
    var faces = library.BuildFaces();
    var low = FaceCalibration.Compute(faces, far, [0, 1]);
    Require(Math.Abs(low.Link - 0.28f) < 1e-6, "Unlike people clamp the link to 0.28.");
    var high = FaceCalibration.Compute(faces, near, [0, 1]);
    Require(Math.Abs(high.Link - 0.60f) < 1e-6, "Very alike people clamp the link to 0.60.");
    var none = FaceCalibration.Compute(faces, together, [0, 1]);
    Require(none.DifferentPersonPairs == 0 && Math.Abs(none.Link - 0.40f) < 1e-6, "Pairs in one minnex item do not count; without pairs the link is 0.40.");
    Require(Math.Abs(FaceCalibrationResult.FromLink(0.34f).ImportNamingFloor - 0.40f) < 1e-6
            && Math.Abs(FaceCalibrationResult.FromLink(0.45f).ImportNamingFloor - 0.45f) < 1e-6,
            "Import naming uses max(link, 0.40).");
  }

  private static void OwnersFollowAnswersThenRegionsThenAutomaticNames()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var ben = library.AddPerson();
    var gone = library.AddPerson(active: false);
    var item = library.AddItem();
    var axis = library.NewAxis();
    var named = library.AddFace(item, library.Toward(axis, 0.5), box: [0.3f, 0.5f, 0.2f, 0.2f]);
    var answered = library.AddFace(item, library.Toward(axis, 0.5), box: [0.7f, 0.5f, 0.2f, 0.2f]);
    var automatic = library.AddFaceInOwnItem(library.Toward(axis, 0.5));
    var rejected = library.AddFaceInOwnItem(library.Toward(axis, 0.5));
    var removed = library.AddFaceInOwnItem(library.Toward(axis, 0.5));
    // Two regions: one overlaps the first face well, one the second face.
    library.SetNames(item, new FaceItemNames(Regions: [new MetadataFaceRegion(anna, 0.31f, 0.5f, 0.2f, 0.2f), new MetadataFaceRegion(ben, 0.7f, 0.52f, 0.2f, 0.2f)]));
    var names = new Dictionary<int, AutomaticFaceName>
    {
      [automatic] = new(ben, AutomaticNamingRule.ByNeighbours, 0.7f, 0.3f, 1),
      [rejected] = new(ben, AutomaticNamingRule.ByNeighbours, 0.7f, 0.3f, 1),
      [removed] = new(gone, AutomaticNamingRule.ByNeighbours, 0.7f, 0.3f, 1),
    };
    var session = library.Build(
            intents =>
            {
              intents.SetAnswer(answered, FaceAnswer.Nobody);
              intents.Reject(rejected, ben);
            },
            automaticNames: names);
    Require(session.Owner[named] == anna && session.OwnerSource[named] == FaceOwnerSource.Metadata, "A region overlapping a face above 0.25 names it.");
    Require(session.Owner[answered] < 0, "A Nobody answer wins over a region, and means nobody.");
    Require(session.Owner[automatic] == ben && session.OwnerSource[automatic] == FaceOwnerSource.Automatic, "An automatic name owns a face without an answer.");
    Require(session.Owner[rejected] < 0, "A person rejected for a face never gets it through an automatic name.");
    Require(session.Owner[removed] < 0, "A removed person owns nothing.");
    Require(session.IsFree(answered) && !session.IsFree(named), "A face taken away from a person is free again.");
    session.SetAutomaticNaming(false);
    Require(session.Owner[automatic] < 0 && session.IsFree(automatic) && !session.IsPresent(session.Faces.Item[automatic], ben),
            "With automatic naming off, automatic names are ignored everywhere.");
    Require(session.NameAutomatically().Count == 0, "With automatic naming off, no new names are made.");
    session.SetAutomaticNaming(true);
    Require(session.Owner[automatic] == ben && session.IsPresent(session.Faces.Item[automatic], ben), "Turning automatic naming on brings the names back.");
    Require(FaceOwnership.IntersectionOverUnion(0.5f, 0.5f, 0.2f, 0.2f, 0.5f, 0.5f, 0.2f, 0.2f) > 0.999f, "Equal boxes overlap fully.");
    Require(FaceOwnership.IntersectionOverUnion(0.5f, 0.5f, 0.2f, 0.2f, 0.8f, 0.5f, 0.2f, 0.2f) == 0f, "Apart boxes do not overlap.");
  }

  private static void ContradictedRegionsLeaveTheItem()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var ben = library.AddPerson();
    var carl = library.AddPerson();
    var item = library.AddItem();
    var face = library.AddFace(item, library.Toward(library.NewAxis(), 0.5), box: [0.5f, 0.5f, 0.2f, 0.2f]);
    library.SetNames(item, new FaceItemNames(
            Regions: [new MetadataFaceRegion(anna, 0.5f, 0.5f, 0.2f, 0.2f), new MetadataFaceRegion(carl, 0.1f, 0.1f, 0.05f, 0.05f)],
            Tagged: [ben]));
    var session = library.Build(intents => intents.SetAnswer(face, FaceAnswer.Person, ben));
    var people = session.ItemPeople[item];
    Require(people.Contains(new PersonPresence(ben, true, false)), "The answered person is in the item with their face.");
    Require(!people.Any(p => p.Person == anna), "A region the answer contradicts leaves the item with its person.");
    Require(people.Contains(new PersonPresence(carl, true, true)), "A region that overlaps no detected face stays as an unmatched face region.");
    Require(!people.Any(p => p.Person == ben && !p.Faced), "A person with a face in the item is not also only tagged.");
  }

  private static void AnUnmatchedRegionIsMarked()
  {
    var persons = new[]
    {
      new LearningPerson(true),
      new LearningPerson(true),
      new LearningPerson(true),
      new LearningPerson(true, Pet: true, Species: FaceSetKind.Dog),
    };
    const int anna = 0;
    const int bea = 1;
    const int carl = 2;
    const int rex = 3;

    var names = new FaceItemNames(
        Regions: [new MetadataFaceRegion(anna, 0.5f, 0.5f, 0.2f, 0.2f), new MetadataFaceRegion(carl, 0.1f, 0.1f, 0.05f, 0.05f)],
        Tagged: [bea]);
    var people = FaceOwnership.ResolveItemPeople([0], names, [anna], [0], persons);
    Require(people.Contains(new PersonPresence(anna, true, false)), "A region that matches a detected face has UnmatchedRegion false.");
    Require(people.Contains(new PersonPresence(carl, true, true)), "A region that matches no detected face has UnmatchedRegion true.");
    Require(people.Contains(new PersonPresence(bea, false, false)), "A person tagged without a box has UnmatchedRegion false.");

    var withSecond = names with
    {
      Regions = [.. names.Regions!, new MetadataFaceRegion(anna, 0.8f, 0.8f, 0.1f, 0.1f)],
    };
    var annaBoth = FaceOwnership.ResolveItemPeople([0], withSecond, [anna], [0], persons);
    Require(annaBoth.Contains(new PersonPresence(anna, true, true)), "A person with a matched face and a second unmatched region has Faced true and UnmatchedRegion true.");

    var contradicted = FaceOwnership.ResolveItemPeople([0], names, [bea], [0], persons);
    Require(!contradicted.Any(p => p.Person == anna), "A region contradicted by the user's answer is not in the result.");

    var noFaces = FaceOwnership.ResolveItemPeople([], names, [], [], persons);
    Require(noFaces.Contains(new PersonPresence(anna, true, true)) && noFaces.Contains(new PersonPresence(carl, true, true)),
        "With no detected faces, every active region gives UnmatchedRegion true.");

    // A pet with an unmatched region that is also in Tagged must appear once with Faced false, UnmatchedRegion true.
    var petUnmatched = new FaceItemNames(
        Regions: [new MetadataFaceRegion(rex, 0.2f, 0.2f, 0.1f, 0.1f)],
        Tagged: [rex]);
    var petOnlyUnmatched = FaceOwnership.ResolveItemPeople([], petUnmatched, [], [], persons);
    Require(petOnlyUnmatched.Length == 1 && petOnlyUnmatched[0] == new PersonPresence(rex, false, true),
        $"A pet in both unmatched region and Tagged emits one presence with UnmatchedRegion true: {string.Join(", ", petOnlyUnmatched)}");

    // A pet whose region matches an animal face has Faced true and UnmatchedRegion false.
    var petMatched = FaceOwnership.ResolveItemPeople([0], petUnmatched, [rex], [0], persons);
    Require(petMatched.Length == 1 && petMatched[0] == new PersonPresence(rex, true, false),
        $"A pet whose region matches an animal face has UnmatchedRegion false: {string.Join(", ", petMatched)}");
  }

  // Link 0.40 throughout: a face at 36 px or more is suggested as the named person whose three most alike faces
  // among its nearest faces reach the link and beat the next person by 0.05.
  private static FaceLearningSession SuggestionCase(double annaSim, double benSim, int px = 120, Action<PeopleTestLibrary, int, int, FaceIntentState>? more = null, int k = 32)
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var ben = library.AddPerson();
    var anchor = library.NewAxis();
    var face = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((anchor, 1)), px);
    var annaFaces = new[] { annaSim + 0.02, annaSim, annaSim - 0.02 }.Select(c => library.AddFaceInOwnItem(library.Toward(anchor, c))).ToArray();
    var benFace = library.AddFaceInOwnItem(library.Toward(anchor, benSim));
    return library.Build(
            intents =>
            {
              foreach (var f in annaFaces)
              {
                intents.SetAnswer(f, FaceAnswer.Person, anna);
              }

              intents.SetAnswer(benFace, FaceAnswer.Person, ben);
              more?.Invoke(library, anna, face, intents);
            },
            k: k);
  }

  private static void SuggestionNeedsTheLinkAndAClearMargin()
  {
    var session = SuggestionCase(0.48, 0.40);
    session.SuggestAll();
    Require(session.SuggestionPerson[0] == 0, "A face whose best person reaches the link with a 0.08 margin is suggested.");
    Require(Math.Abs(session.SuggestionScore[0] - 0.48f) < 0.01f, "The suggestion score is the mean of the three most alike faces.");
    session = SuggestionCase(0.48, 0.45);
    session.SuggestAll();
    Require(session.SuggestionPerson[0] < 0, "A margin of 0.03 over the next person is not enough.");
    session = SuggestionCase(0.38, 0.20);
    session.SuggestAll();
    Require(session.SuggestionPerson[0] < 0, "A best score under the link gives no suggestion.");
    session = SuggestionCase(0.48, 0.40, px: 35);
    session.SuggestAll();
    Require(session.SuggestionPerson[0] < 0, "A face under 36 px gets no suggestion.");
    session = SuggestionCase(0.48, 0.40, px: 36);
    session.SuggestAll();
    Require(session.SuggestionPerson[0] == 0, "A face of 36 px gets a suggestion.");
  }

  private static void SuggestionLeavesOutItsPhotoPresentPeopleAndRejections()
  {
    var session = SuggestionCase(0.48, 0.40, more: (_, anna, face, intents) => intents.Reject(face, anna));
    session.SuggestAll();
    Require(session.SuggestionPerson[0] != 0, "A face is never suggested as a person the user said it is not.");

    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var anchor = library.NewAxis();
    var item = library.AddItem();
    var face = library.AddFace(item, PeopleTestLibrary.Mix((anchor, 1)));
    var annaFaces = new[] { 0.5, 0.48, 0.46 }.Select(c => library.AddFaceInOwnItem(library.Toward(anchor, c))).ToArray();
    library.SetNames(item, new FaceItemNames(Tagged: [anna]));
    var tagged = library.Build(intents =>
    {
      foreach (var f in annaFaces)
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }
    });
    tagged.SuggestAll();
    Require(tagged.SuggestionPerson[face] < 0, "A face in a minnex item where the person is tagged is never suggested as them.");

    library = new PeopleTestLibrary();
    anna = library.AddPerson();
    anchor = library.NewAxis();
    item = library.AddItem();
    face = library.AddFace(item, PeopleTestLibrary.Mix((anchor, 1)));
    var samePhoto = new[] { library.AddFace(item, library.Toward(anchor, 0.6)), library.AddFace(item, library.Toward(anchor, 0.6)) };
    var elsewhere = library.AddFaceInOwnItem(library.Toward(anchor, 0.3));
    var same = library.Build(intents =>
    {
      intents.SetAnswer(samePhoto[0], FaceAnswer.Person, anna);
      intents.SetAnswer(elsewhere, FaceAnswer.Person, anna);
    });
    same.SuggestAll();
    Require(same.SuggestionPerson[face] < 0, "Faces in the same minnex item never count for a suggestion, and their person is present there.");
  }

  private static void SuggestionIsHeldToTheNearestFaceBound()
  {
    // With K = 4 the list is full: the fourth similarity (Ben, 0.40) is the bound anyone outside is held to. An
    // unnamed face at 0.45 fills the fourth slot and pushes Ben out, so the bound is 0.45.
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var anchor = library.NewAxis();
    var face = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((anchor, 1)));
    var annaFaces = new[] { 0.52, 0.50, 0.48 }.Select(c => library.AddFaceInOwnItem(library.Toward(anchor, c))).ToArray();
    library.AddFaceInOwnItem(library.Toward(anchor, 0.47));
    var session = library.Build(
            intents =>
            {
              foreach (var f in annaFaces)
              {
                intents.SetAnswer(f, FaceAnswer.Person, anna);
              }
            },
            k: 4);
    session.SuggestAll();
    Require(session.Neighbours.Bound(face) > 0.46f, "The bound is the fourth similarity.");
    Require(session.SuggestionPerson[face] < 0, "A best score of 0.50 does not beat a bound of 0.47 by 0.05.");
    var wide = SuggestionCase(0.52, 0.10, k: 32);
    wide.SuggestAll();
    Require(wide.SuggestionPerson[0] == 0, "Without a full list, only the next person binds.");
  }

  private static void LookAlikesOfSetAsideFacesAreSetAside()
  {
    // Set-aside faces at link + 0.03 and the best named person 0.06 below them.
    FaceLearningSession Case(double setAsideSim, bool askAgain, int px = 120)
    {
      var library = new PeopleTestLibrary();
      var anna = library.AddPerson();
      var anchor = library.NewAxis();
      var face = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((anchor, 1)), px);
      var strangers = Enumerable.Range(0, 3).Select(_ => library.AddFaceInOwnItem(library.Toward(anchor, setAsideSim))).ToArray();
      var annaFaces = Enumerable.Range(0, 3).Select(_ => library.AddFaceInOwnItem(library.Toward(anchor, 0.37))).ToArray();
      var session = library.Build(intents =>
      {
        foreach (var f in strangers)
        {
          intents.SetAnswer(f, FaceAnswer.SetAside);
        }

        foreach (var f in annaFaces)
        {
          intents.SetAnswer(f, FaceAnswer.Person, anna);
        }

        intents.AskAgain[face] = askAgain;
      });
      session.SuggestAll();
      return session;
    }

    var set = Case(0.43, askAgain: false);
    Require(set.IsLookAlikeSetAside(0) && !set.IsFree(0), "A face whose set-aside look-alikes average link + 0.03, 0.06 above its best person, is set aside.");
    Require(!Case(0.43, askAgain: true).IsLookAlikeSetAside(0), "A face the user asked about again is never set aside for a look-alike.");
    Require(!Case(0.415, askAgain: false).IsLookAlikeSetAside(0), "Set-aside look-alikes under link + 0.02 do not set a face aside.");
    Require(!Case(0.43, askAgain: false, px: 31).IsLookAlikeSetAside(0), "Faces under 32 px are not set aside for a look-alike.");
    Require(Case(0.43, askAgain: false, px: 32).IsLookAlikeSetAside(0), "Faces of 32 px are.");
  }

  // Faces of one identity: √0.7 of a shared axis and the rest their own, so any two have similarity 0.7.
  private static int[] Identity(PeopleTestLibrary library, int axis, int count, int px = 120, Func<int, int>? item = null) =>
          [.. Enumerable.Range(0, count).Select(i => library.AddFace(item?.Invoke(i) ?? library.AddItem(), library.Toward(axis, Math.Sqrt(0.7)), px))];

  private static UnknownFaceGroup? GroupOf(FaceLearningSession session, int face) =>
          session.Groups.FirstOrDefault(group => group.Faces.Contains(face));

  private static void GroupsNeverHoldTwoFacesOfOnePhotoOrKeptApartFaces()
  {
    var library = new PeopleTestLibrary();
    var x = library.NewAxis();
    var y = library.NewAxis();
    var shared = library.AddItem();
    var xs = Identity(library, x, 5, item: i => i == 4 ? shared : library.AddItem());
    var ys = Identity(library, y, 5, item: i => i == 0 ? shared : library.AddItem());
    var extra = library.AddFace(shared, library.Toward(x, Math.Sqrt(0.7)));
    var session = library.Build(intents => intents.KeepApart(ys[1], ys[2]));
    session.Learn();
    Require(session.Groups.Count >= 2, "Two people form two groups.");
    foreach (var group in session.Groups)
    {
      var items = group.Faces.Select(face => session.Faces.Item[face]).ToArray();
      Require(items.Distinct().Count() == items.Length, "No unknown group holds two faces of one minnex item.");
      Require(!(group.Faces.Contains(ys[1]) && group.Faces.Contains(ys[2])), "No group holds two faces the user kept apart.");
      Require(!(group.Faces.Intersect(xs).Any() && group.Faces.Intersect(ys).Any()), "Two people never share a group.");
    }

    Require(GroupOf(session, xs[0]) is { } gx && gx.Faces.Intersect(xs.Take(4)).Count() == 4, "One person's faces in different photos form one group.");
    Require(!(GroupOf(session, xs[4])?.Faces.Contains(extra) ?? false), "Two faces of one person in one photo never meet in a group.");
  }

  private static void AverageLinkageStopsABridgingChain()
  {
    // A and C are unlike (0.0); B sits between them at 0.41 to each. A and B join, but C would bring the pair's mean
    // similarity to 0.205, under the average threshold (0.35), so C stays out.
    var library = new PeopleTestLibrary();
    var a = library.NewAxis();
    var c = library.NewAxis();
    var fa = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 1)));
    var w = 0.41 * Math.Sqrt(2);
    var fb = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, w / Math.Sqrt(2)), (c, w / Math.Sqrt(2)), (library.NewAxis(), Math.Sqrt(1 - (w * w)))));
    var fc = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((c, 1)));
    var session = library.Build();
    session.Learn();
    var group = GroupOf(session, fb);
    Require(group is not null && group.Faces.Length == 2, "The bridging face joins one side only.");
    Require(GroupOf(session, fc) is null || GroupOf(session, fa) is null, "Average linkage keeps one bridging pair from chaining two people together.");
  }

  private static void WeakerFacesJoinOnlyOncePerPhoto()
  {
    var library = new PeopleTestLibrary();
    var x = library.NewAxis();
    var xs = Identity(library, x, 6);
    var item = library.AddItem();
    // Two weaker faces (40 px, not good) of one photo, both clearly this person.
    var weakA = library.AddFace(item, library.Toward(x, Math.Sqrt(0.7)), facePx: 40);
    var weakB = library.AddFace(item, library.Toward(x, Math.Sqrt(0.7)), facePx: 40);
    var tiny = library.AddFaceInOwnItem(library.Toward(x, Math.Sqrt(0.7)), facePx: 31);
    var session = library.Build();
    session.Learn();
    var group = GroupOf(session, xs[0]);
    Require(group is not null && xs.All(group.Faces.Contains), "Good faces form the group.");
    var joined = new[] { weakA, weakB }.Count(group!.Faces.Contains);
    Require(joined == 1, "Two weaker faces of one minnex item never both join one group in the same pass.");
    var index = Array.IndexOf(group.Faces, group.Faces.Contains(weakA) ? weakA : weakB);
    Require(group.Weak[index], "A face that joined later is marked weak.");
    Require(!group.Faces.Contains(tiny), "Faces under 32 px never join a group.");
    Require(group.Key == group.Faces.Min(), "A group's key is its lowest face.");
  }

  // Anna's reference faces: identity faces on one axis. Returns (session, the new face).
  private static (FaceLearningSession Session, int Face) NamingCase(int references, DateTime? captured = null, string? born = null, CaptureSurface surface = CaptureSurface.None, int px = 120)
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson(born: born);
    var ben = library.AddPerson();
    var a = library.NewAxis();
    var b = library.NewAxis();
    var refs = Identity(library, a, references);
    var benRefs = Identity(library, b, 20);
    var face = library.AddFace(library.AddItem(captured, surface: surface), library.Toward(a, Math.Sqrt(0.7)), px);
    var session = library.Build(intents =>
    {
      foreach (var f in refs)
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }

      foreach (var f in benRefs)
      {
        intents.SetAnswer(f, FaceAnswer.Person, ben);
      }
    });
    session.Learn();
    return (session, face);
  }

  private static void AutomaticNamesNeedTwentyReferencesAndRuleA()
  {
    var (few, fewFace) = NamingCase(19);
    Require(few.Owner[fewFace] < 0, "A person with 19 reference faces gets no automatic names.");
    Require(few.SuggestionPerson[fewFace] == 0, "They still get suggestions.");
    var (enough, face) = NamingCase(20);
    Require(enough.Owner[face] == 0 && enough.OwnerSource[face] == FaceOwnerSource.Automatic, "With 20 reference faces, a face meeting rule a is named automatically.");
    Require(enough.AutomaticNames[face].Rule == AutomaticNamingRule.ByNeighbours, "The name records rule a.");
    Require(enough.AutomaticNames[face].Likeness >= 0.6f && enough.AutomaticNames[face].Margin >= 0.15f, "Rule a needs likeness 0.6 and margin 0.15.");
    Require(enough.Averages.ReferenceCount(0) == 20, "An automatic name is not a reference face.");
  }

  private static void AutomaticNamesByRuleBFindUnnamedGroups()
  {
    // Five unnamed faces of Anna that are closer to each other (0.89) than to her references (0.67): with K = 4
    // their nearest faces are only each other, so rule a cannot apply; rule b compares them directly.
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var a = library.NewAxis();
    var refs = Identity(library, a, 20);
    var sub = library.NewAxis();
    var unnamed = Enumerable.Range(0, 5)
            .Select(_ => library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.8), (sub, 0.5), (library.NewAxis(), 0.3))))
            .ToArray();
    var session = library.Build(
            intents =>
            {
              foreach (var f in refs)
              {
                intents.SetAnswer(f, FaceAnswer.Person, anna);
              }
            },
            k: 4);
    session.Learn();
    Require(unnamed.All(face => session.Owner[face] == anna), "Faces of a big unnamed group are named by rule b.");
    Require(unnamed.All(face => session.AutomaticNames[face].Rule == AutomaticNamingRule.Direct), "They record rule b.");
  }

  private static void AutomaticNamesRespectLifeDatesAndOnePerPhoto()
  {
    var (before, beforeFace) = NamingCase(20, new DateTime(1989, 12, 31, 12, 0, 0), born: "1990");
    Require(before.Owner[beforeFace] < 0, "A person born in 1990 is never named on a face captured on 31 December 1989.");
    var (after, afterFace) = NamingCase(20, new DateTime(1990, 1, 1, 12, 0, 0), born: "1990");
    Require(after.Owner[afterFace] == 0, "They are named on 1 January 1990.");
    var (print, printFace) = NamingCase(20, new DateTime(1985, 6, 1), born: "1990", surface: CaptureSurface.Print);
    Require(print.Owner[printFace] == 0, "A photo of a print is exempt from the life dates.");

    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var a = library.NewAxis();
    var refs = Identity(library, a, 20);
    var item = library.AddItem();
    var closer = library.AddFace(item, library.Toward(a, 0.9));
    var other = library.AddFace(item, library.Toward(a, Math.Sqrt(0.7)));
    var session = library.Build(intents =>
    {
      foreach (var f in refs)
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }
    });
    session.Learn();
    Require(session.Owner[closer] == anna && session.Owner[other] < 0, "Two faces of one minnex item never both get a person's name in one pass; the more alike one keeps it.");
  }

  private static void AutomaticNamesNeverChangeAverages()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var a = library.NewAxis();
    var refs = Identity(library, a, 20);
    var news = Identity(library, a, 5);
    var session = library.Build(intents =>
    {
      foreach (var f in refs)
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }
    });
    session.SuggestAll();
    var before = session.Averages.Average(anna).ToArray();
    session.Learn();
    Require(news.All(face => session.OwnerSource[face] == FaceOwnerSource.Automatic), "The new faces are named automatically.");
    Require(before.SequenceEqual(session.Averages.Average(anna).ToArray()), "Automatic names never change a person's average face.");
    session.Intents.Reject(news[0], anna);
    session.Relearn([news[0]]);
    Require(session.Owner[news[0]] < 0, "A face said not to be someone never keeps their automatic name.");
    session.Learn();
    Require(session.Owner[news[0]] != anna, "It never gets that name back.");
  }

  private static void FitBandsFollowAnswersThenLikeness()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var ben = library.AddPerson();
    var a = library.NewAxis();
    var b = library.NewAxis();
    var refs = Identity(library, a, 6);
    var benRefs = Identity(library, b, 6);
    var userOdd = library.AddFaceInOwnItem(library.Toward(a, 0.3));
    var metadataOdd = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.25), (library.NewAxis(), 0.75)));
    library.SetNames(library.ItemCount - 1, new FaceItemNames(Regions: [new MetadataFaceRegion(anna, 0.5f, 0.5f, 0.1f, 0.1f)]));
    var moreLikeBen = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((b, 0.8), (a, 0.2), (library.NewAxis(), 0.3)));
    var session = library.Build(intents =>
    {
      foreach (var f in refs)
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }

      foreach (var f in benRefs)
      {
        intents.SetAnswer(f, FaceAnswer.Person, ben);
      }

      intents.SetAnswer(userOdd, FaceAnswer.Person, anna);
      intents.SetAnswer(moreLikeBen, FaceAnswer.Person, anna);
    });
    var fits = PersonFaceReview.FitOf(session, anna).ToDictionary(fit => fit.Face);
    Require(fits[userOdd].Band == FaceFitBand.Sure && fits[userOdd].Likeness < 0.40f, "A face the user named is Sure whatever its likeness.");
    Require(fits[metadataOdd].Band == FaceFitBand.LookAgain && fits[metadataOdd].Likeness < 0.40f, "A metadata-named face under 0.40 is in Look again.");
    Require(fits[moreLikeBen].OtherPerson == ben, "A face that looks more like someone else names them.");
    Require(fits[refs[0]].Band == FaceFitBand.Sure && fits[refs[0]].Likeness >= 0.55f, "A right face is clearly like the person's other faces.");
    Require(PersonFaceReview.BandOf(FaceOwnerSource.Metadata, 0.39f, false) == FaceFitBand.LookAgain
            && PersonFaceReview.BandOf(FaceOwnerSource.Metadata, 0.40f, false) == FaceFitBand.Probably
            && PersonFaceReview.BandOf(FaceOwnerSource.Metadata, 0.549f, false) == FaceFitBand.Probably
            && PersonFaceReview.BandOf(FaceOwnerSource.Metadata, 0.55f, false) == FaceFitBand.Sure
            && PersonFaceReview.BandOf(FaceOwnerSource.Metadata, 0.60f, true) == FaceFitBand.LookAgain
            && PersonFaceReview.BandOf(FaceOwnerSource.Automatic, 0.39f, false) == FaceFitBand.LookAgain
            && PersonFaceReview.BandOf(FaceOwnerSource.Automatic, 0.60f, true) == FaceFitBand.LookAgain
            && PersonFaceReview.BandOf(FaceOwnerSource.Automatic, 0.40f, false) == FaceFitBand.NamedForYou
            && PersonFaceReview.BandOf(FaceOwnerSource.User, 0.10f, true) == FaceFitBand.Sure,
            "Bands: User stays Sure, Look again under 0.40 or more like someone else (including Automatic), Named for you for confident Automatic, Probably from 0.40, Sure from 0.55.");
    var catSet = FaceLearningSet.Animal(FaceSetKind.Cat, 0.66f, 0.08f, 0.50f, 0.55f);
    Require(PersonFaceReview.BandOf(catSet, FaceOwnerSource.Automatic, catSet.LookAgainBelow - 0.01f, false) == FaceFitBand.LookAgain
            && PersonFaceReview.BandOf(catSet, FaceOwnerSource.Automatic, catSet.SureFrom, true) == FaceFitBand.LookAgain
            && PersonFaceReview.BandOf(catSet, FaceOwnerSource.Automatic, catSet.LookAgainBelow, false) == FaceFitBand.NamedForYou
            && PersonFaceReview.BandOf(catSet, FaceOwnerSource.User, 0.05f, true) == FaceFitBand.Sure,
            "Animal sets also route doubtful Automatic faces into LookAgain while keeping User answers Sure.");
  }

  private static void GroupOwnersNeedLikenessAndMargin()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var a = library.NewAxis();
    var refs = Identity(library, a, 6);
    var sub = library.NewAxis();
    // A group whose mean face is about 0.5 like Anna's average face.
    var group = Enumerable.Range(0, 4).Select(_ => library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.5), (sub, 0.8), (library.NewAxis(), 0.3)))).ToArray();
    var session = library.Build(intents =>
    {
      foreach (var f in refs)
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }
    });
    var owners = PersonFaceReview.GroupOwners(session, [new UnknownFaceGroup(group, new bool[group.Length])]);
    Require(owners.Count == 1 && owners[0].Person == anna && owners[0].Likeness >= 0.45f, "A group whose mean face is 0.45 or more like one person, 0.08 over anyone else, is theirs.");
    var far = Enumerable.Range(0, 4).Select(_ => library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.3), (sub, 0.9), (library.NewAxis(), 0.3)))).ToArray();
    session = library.Build(intents =>
    {
      foreach (var f in refs)
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }
    });
    Require(PersonFaceReview.GroupOwners(session, [new UnknownFaceGroup(far, new bool[far.Length])]).Count == 0, "A group under 0.45 is nobody's.");
  }

  private static void SuggestedFacesForAPersonSkipTheirPhotos()
  {
    var session = SuggestionCase(0.48, 0.40);
    session.SuggestAll();
    Require(PersonFaceReview.SuggestedFacesFor(session, 0).SequenceEqual([0]), "The faces suggested one by one come first.");
  }

  private static void SuggestedFacesNeverOfferAFaceWithAnOwner()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var ben = library.AddPerson();
    var a = library.NewAxis();
    var refs = Identity(library, a, 6);
    var sub = library.NewAxis();
    var group = Enumerable.Range(0, 4).Select(_ => library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.5), (sub, 0.8), (library.NewAxis(), 0.3)))).ToArray();
    var session = library.Build(intents =>
    {
      foreach (var f in refs)
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }
    });
    session.Regroup();
    var listings = UnknownGroupListing.List(session);
    var owners = PersonFaceReview.GroupOwners(session, listings.Select(listing => listing.Group));
    Require(PersonFaceReview.SuggestedFacesFor(session, anna, listings, owners).Contains(group[0]), "The faces of a group that is clearly Anna are offered as Anna.");

    // The user says one of them is not Anna: the group is still clearly Anna, but that face is not offered as her again.
    session.Intents.Reject(group[1], anna);
    var offered = PersonFaceReview.SuggestedFacesFor(session, anna, listings, owners);
    Require(!offered.Contains(group[1]) && offered.Contains(group[2]), "A face the user said is not Anna is never offered as Anna, the rest of its group still is.");
    session.Intents.RemoveRejection(group[1], anna);

    // The user names one of them Ben; a list of groups made before the answer still holds the face.
    session.Intents.SetAnswer(group[0], FaceAnswer.Person, ben);
    session.Relearn([group[0]]);
    Require(!PersonFaceReview.SuggestedFacesFor(session, anna, listings, owners).Contains(group[0]), "A face named as someone else is never offered as Anna.");
  }

  private static void ACopyOfANamedFaceIsNeverOfferedAsSomeoneElse()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var ben = library.AddPerson();
    var anchor = library.NewAxis();
    var annaFaces = new[] { 0.50, 0.48, 0.46 }.Select(c => library.AddFaceInOwnItem(library.Toward(anchor, c))).ToArray();
    // One photo in two file copies: the same face is found twice at one place, and the user named one of them Ben.
    var item = library.AddItem();
    var face = library.AddFace(item, PeopleTestLibrary.Mix((anchor, 1)), box: [0.60f, 0.15f, 0.12f, 0.16f]);
    var copy = library.AddFace(item, PeopleTestLibrary.Mix((anchor, 1)), box: [0.61f, 0.15f, 0.11f, 0.16f]);
    var session = library.Build(intents =>
    {
      foreach (var f in annaFaces)
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }

      intents.SetAnswer(copy, FaceAnswer.Person, ben);
    });
    session.SuggestAll();
    Require(session.IsCopyOfOwnedFace(face) && !session.IsFree(face), "A face lying on a named face of the same photo is that face, not a free one.");
    Require(session.SuggestionPerson[face] < 0, "A copy of a face named Ben is not suggested as Anna.");
    Require(!PersonFaceReview.SuggestedFacesFor(session, anna).Contains(face), "A copy of a face named Ben is not in Anna's review.");
  }

  private static void NameCandidatesRankByLikenessWithTieBreakers()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var ben = library.AddPerson();
    var carl = library.AddPerson();
    var dora = library.AddPerson();
    var a = library.NewAxis();
    var b = library.NewAxis();
    var refsA = Identity(library, a, 4);
    var refsB = Identity(library, b, 4);
    var when = new DateTime(2015, 6, 1);
    var item = library.AddItem(when);
    var face = library.AddFace(item, library.Toward(a, Math.Sqrt(0.7)));
    library.SetNames(item, new FaceItemNames(Tagged: [carl]));
    // Dora is in 3 photos within a year.
    for (var i = 0; i < 3; i++)
    {
      library.SetNames(library.AddItem(when.AddMonths(i + 1)), new FaceItemNames(Tagged: [dora]));
    }

    var session = library.Build(intents =>
    {
      foreach (var f in refsA)
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }

      foreach (var f in refsB)
      {
        intents.SetAnswer(f, FaceAnswer.Person, ben);
      }
    });
    var graph = new RelationshipGraph([new PersonLink(ben, anna, RelationshipKind.Sibling)]);
    var context = new NameCandidateContext(graph, new PeopleTimeIndex(session.Items), AboutPerson: anna, Excluded: new HashSet<int> { anna });
    var candidates = NameCandidates.For(session, [face], context);
    var byPerson = candidates.ToDictionary(candidate => candidate.Person);
    Require(!byPerson.ContainsKey(anna), "A person the sheet leaves out is not offered.");
    Require(byPerson[carl].Reasons[0].Kind == NameCandidateReasonKind.Tagged && Math.Abs(byPerson[carl].Score - (0.2f + 0.3f)) < 1e-5,
            "A person tagged on the one photo scores 0.2 without an average face, plus min(0.3, 0.6 × 1 / 1), with the tag as first reason.");
    Require(byPerson[ben].Reasons.Any(reason => reason.Kind == NameCandidateReasonKind.Relation && reason.Relationship == RelationshipKind.Sibling),
            "A relation of the person the sheet is about is a reason.");
    Require(Math.Abs(byPerson[ben].Score - (byPerson[ben].Likeness!.Value + 0.02f)) < 1e-5, "A relation adds 0.02.");
    Require(Math.Abs(byPerson[dora].Score - (0.2f + 0.003f)) < 1e-5 && byPerson[dora].Reasons.Any(reason => reason.Kind == NameCandidateReasonKind.Around),
            "Three photos within a year add 0.003 and the reason around at the time.");
    Require(candidates.Count <= NameCandidates.MaximumCandidates, "At most 5 candidates.");
    var unavailable = NameCandidates.For(session, [face], context with { LikenessAvailable = false }).ToDictionary(candidate => candidate.Person);
    Require(Math.Abs(unavailable[carl].Score - (0.12f + 0.3f)) < 1e-5 && unavailable[carl].Likeness is null, "Without likeness every person scores 0.12.");
  }

  private static void NameCandidatesLeaveOutPeopleInThePhotosAndOutsideTheirLives()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson(born: "1990");
    var ben = library.AddPerson();
    var a = library.NewAxis();
    var refsA = Identity(library, a, 4);
    var item = library.AddItem(new DateTime(1989, 12, 31));
    var face = library.AddFace(item, library.Toward(a, Math.Sqrt(0.7)));
    var benFace = library.AddFace(item, library.Toward(library.NewAxis(), 0.5));
    var session = library.Build(intents =>
    {
      foreach (var f in refsA)
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }

      intents.SetAnswer(benFace, FaceAnswer.Person, ben);
    });
    var context = new NameCandidateContext(new RelationshipGraph([]), new PeopleTimeIndex(session.Items));
    var candidates = NameCandidates.For(session, [face], context);
    Require(candidates.All(candidate => candidate.Person != anna), "A person born in 1990 is never offered for a face captured on 31 December 1989.");
    Require(candidates.All(candidate => candidate.Person != ben), "Someone already named by face in the photo is someone else.");
  }

  /// <summary>
  /// The user's selfies, unnamed, in ten photos; in three of them the user's name sits on another face (a name from the
  /// files on the wrong face). The user still looks like these faces: they are offered first, lowered, with the reason
  /// "named in 3 of these photos". Someone who is named in those photos and does not look alike is still left out, and
  /// in one photo a person named on another face of it is still someone else.
  /// </summary>
  private static void AStrongMatchNamedInSomeOfThesePhotosIsOfferedFirstLoweredWithTheReason()
  {
    var library = new PeopleTestLibrary();
    var me = library.AddPerson();
    var ann = library.AddPerson();
    var m = library.NewAxis();
    var a = library.NewAxis();
    var mine = Identity(library, m, 6);
    var anns = Identity(library, a, 6);
    var items = Enumerable.Range(0, 10).Select(_ => library.AddItem(new DateTime(2016, 5, 1))).ToArray();
    var selfies = items.Select(item => library.AddFace(item, library.Toward(m, Math.Sqrt(0.7)))).ToArray();
    // The user's name on a stranger's face in three photos, and Ann's name on another stranger in the same three.
    var wrong = items.Take(3).Select(item => library.AddFace(item, library.Toward(library.NewAxis(), 1.0))).ToArray();
    var annThere = items.Take(3).Select(item => library.AddFace(item, library.Toward(library.NewAxis(), 1.0))).ToArray();
    var session = library.Build(intents =>
    {
      foreach (var face in mine.Concat(wrong))
      {
        intents.SetAnswer(face, FaceAnswer.Person, me);
      }

      foreach (var face in anns.Concat(annThere))
      {
        intents.SetAnswer(face, FaceAnswer.Person, ann);
      }
    });
    var context = new NameCandidateContext(new RelationshipGraph([]), new PeopleTimeIndex(session.Items));
    var candidates = NameCandidates.For(session, selfies, context);
    Require(candidates.Count > 0 && candidates[0].Person == me, $"The user is offered first; got {string.Join(", ", candidates.Select(candidate => candidate.Person))}.");
    var together = candidates[0].Reasons.SingleOrDefault(reason => reason.Kind == NameCandidateReasonKind.Together);
    Require(together is { ItemCount: 3, TaggedCount: 10 }, $"With the reason: named in 3 of these 10 photos; got {string.Join(", ", candidates[0].Reasons)}.");
    Require(candidates[0].Score < candidates[0].Likeness && candidates[0].Likeness - candidates[0].Score <= NameCandidates.TogetherCap + 1e-6f, "The score is lowered, by at most the cap.");
    Require(candidates.All(candidate => candidate.Person != ann), "Someone named in those photos who does not look alike is left out.");
    Require(NameCandidates.For(session, [selfies[0]], context).All(candidate => candidate.Person != me), "In one photo, a person named on another face of it is someone else.");
  }

  /// <summary>
  /// An unnamed 5th sibling standing next to four already-named siblings in group photos: siblings already confirmed
  /// on other faces in a majority of the photos (at least two) with ordinary sibling resemblance (0.45–0.55) are
  /// excluded completely rather than flooding suggestions. When a co-occurring person has extraordinarily high likeness
  /// (0.65+), they stay with the Together reason but are penalized strongly enough that a better non-present match
  /// outranks them. A single mislabel in a two-photo batch (1 of 2) is still preserved.
  /// </summary>
  private static void MajorityCoOccurringSiblingsAreExcludedUnlessExtraordinarilyAlikeAndPenalizedBehindBetterMatches()
  {
    var library = new PeopleTestLibrary();
    var targetAxis = library.NewAxis();
    var sibling1 = library.AddPerson();
    var sibling2 = library.AddPerson();
    var sibling3 = library.AddPerson();
    var twinLike = library.AddPerson();
    var absentMatch = library.AddPerson();
    var minoritySibling = library.AddPerson();
    var me = library.AddPerson();

    int[] RefsWithLikeness(double cos)
    {
      var ortho = library.NewAxis();
      var vec = PeopleTestLibrary.Mix((targetAxis, cos), (ortho, Math.Sqrt(1.0 - (cos * cos))));
      return [.. Enumerable.Range(0, 6).Select(_ => library.AddFace(library.AddItem(new DateTime(2023, 5, 1)), vec))];
    }

    var sib1Refs = RefsWithLikeness(0.45);
    var sib2Refs = RefsWithLikeness(0.50);
    var sib3Refs = RefsWithLikeness(0.55);
    var twinRefs = RefsWithLikeness(0.65);
    var absentRefs = RefsWithLikeness(0.50);
    var minSibRefs = RefsWithLikeness(0.48);

    // 4 group photos of the unnamed 5th child standing next to siblings 1..3 and twinLike in 3–4 of the 4 photos,
    // plus minoritySibling in only 1 of 4 photos.
    var groupItems = Enumerable.Range(0, 4).Select(i => library.AddItem(new DateTime(2024, 6, i + 1))).ToArray();
    var unnamed = groupItems.Select(item => library.AddFace(item, PeopleTestLibrary.Mix((targetAxis, 1.0)))).ToArray();
    var sib1Here = groupItems.Select(item => library.AddFace(item, PeopleTestLibrary.Mix((library.NewAxis(), 1.0)))).ToArray();
    var sib2Here = groupItems.Take(3).Select(item => library.AddFace(item, PeopleTestLibrary.Mix((library.NewAxis(), 1.0)))).ToArray();
    var sib3Here = groupItems.Take(2).Select(item => library.AddFace(item, PeopleTestLibrary.Mix((library.NewAxis(), 1.0)))).ToArray();
    var twinHere = groupItems.Select(item => library.AddFace(item, PeopleTestLibrary.Mix((library.NewAxis(), 1.0)))).ToArray();
    var minSibHere = new[] { library.AddFace(groupItems[0], PeopleTestLibrary.Mix((library.NewAxis(), 1.0))) };

    var session = library.Build(intents =>
    {
      foreach (var f in sib1Refs.Concat(sib1Here)) intents.SetAnswer(f, FaceAnswer.Person, sibling1);
      foreach (var f in sib2Refs.Concat(sib2Here)) intents.SetAnswer(f, FaceAnswer.Person, sibling2);
      foreach (var f in sib3Refs.Concat(sib3Here)) intents.SetAnswer(f, FaceAnswer.Person, sibling3);
      foreach (var f in twinRefs.Concat(twinHere)) intents.SetAnswer(f, FaceAnswer.Person, twinLike);
      foreach (var f in absentRefs) intents.SetAnswer(f, FaceAnswer.Person, absentMatch);
      foreach (var f in minSibRefs.Concat(minSibHere)) intents.SetAnswer(f, FaceAnswer.Person, minoritySibling);
    });

    // Give siblings family + around bonuses to verify Together penalty + majority exclusion still beats them.
    var graph = new RelationshipGraph([
      new PersonLink(sibling1, me, RelationshipKind.Child),
      new PersonLink(sibling2, me, RelationshipKind.Child),
      new PersonLink(sibling3, me, RelationshipKind.Child),
      new PersonLink(twinLike, me, RelationshipKind.Child),
      new PersonLink(minoritySibling, me, RelationshipKind.Child),
    ]);
    var context = new NameCandidateContext(graph, new PeopleTimeIndex(session.Items), Me: me);
    var candidates = NameCandidates.For(session, unnamed, context);
    var ids = candidates.Select(c => c.Person).ToArray();

    Require(!ids.Contains(sibling1), $"Sibling confirmed in 4/4 photos at ~0.45 likeness must be excluded; got [{string.Join(", ", ids)}].");
    Require(!ids.Contains(sibling2), $"Sibling confirmed in 3/4 photos at ~0.50 likeness must be excluded; got [{string.Join(", ", ids)}].");
    Require(!ids.Contains(sibling3), $"Sibling confirmed in 2/4 photos at ~0.55 likeness must be excluded; got [{string.Join(", ", ids)}].");
    Require(ids.Contains(twinLike), $"Extraordinarily high likeness (~0.65) candidate in 4/4 photos stays with Together reason; got [{string.Join(", ", ids)}].");
    var twinCand = candidates.Single(c => c.Person == twinLike);
    Require(twinCand.Reasons.Any(r => r.Kind == NameCandidateReasonKind.Together && r.ItemCount == 4 && r.TaggedCount == 4),
            "Kept majority-together candidate carries Together reason with exact counts.");
    Require(candidates[0].Person == absentMatch,
            $"Non-present match (~0.50) must outrank heavily penalized co-occurring candidate (~0.65 - 0.25) and minority sibling; got order [{string.Join(", ", candidates.Select(c => $"{c.Person}:{c.Score:F3}"))}].");

    // Single-mislabel edge case in a 2-photo batch (1 of 2, facedCount == 1): preserved when likeness >= 0.40,
    // and strong likeness still ranks first when no non-present match beats it.
    var twoItems = groupItems.Take(2).ToArray();
    var twoUnnamed = unnamed.Take(2).ToArray();
    var singleContext = context with { Excluded = new HashSet<int> { absentMatch, twinLike } };
    var twoCandidates = NameCandidates.For(session, twoUnnamed, singleContext);
    Require(twoCandidates.Any(c => c.Person == minoritySibling && c.Reasons.Any(r => r.Kind == NameCandidateReasonKind.Together && r.ItemCount == 1 && r.TaggedCount == 2)),
            $"Single mislabel in 1 of 2 photos (facedCount=1) is preserved with Together reason; got [{string.Join(", ", twoCandidates.Select(c => c.Person))}].");
  }

  private static void NameCandidatesInACollageOfferWhoIsAlreadyInIt()
  {
    (FaceLearningSession Session, int Ben, int[] Faces, int Item) Case(CaptureSurface surface)
    {
      var library = new PeopleTestLibrary();
      var ben = library.AddPerson();
      var b = library.NewAxis();
      var refs = Identity(library, b, 4);
      var item = library.AddItem(new DateTime(2015, 6, 1), surface: surface);
      var named = library.AddFace(item, library.Toward(b, Math.Sqrt(0.7)));
      var first = library.AddFace(item, library.Toward(b, Math.Sqrt(0.7)));
      var second = library.AddFace(item, library.Toward(b, Math.Sqrt(0.7)));
      var session = library.Build(intents =>
      {
        foreach (var f in refs)
        {
          intents.SetAnswer(f, FaceAnswer.Person, ben);
        }

        intents.SetAnswer(named, FaceAnswer.Person, ben);
      });
      return (session, ben, [first, second], item);
    }

    var plain = Case(CaptureSurface.None);
    var context = new NameCandidateContext(new RelationshipGraph([]), new PeopleTimeIndex(plain.Session.Items));
    Require(NameCandidates.For(plain.Session, [plain.Faces[0]], context).All(candidate => candidate.Person != plain.Ben),
            "In a plain photo someone already named on a face of it is someone else.");
    var collage = Case(CaptureSurface.Collage);
    context = new NameCandidateContext(new RelationshipGraph([]), new PeopleTimeIndex(collage.Session.Items));
    var one = NameCandidates.For(collage.Session, [collage.Faces[0]], context);
    Require(one.Count > 0 && one[0].Person == collage.Ben && one[0].Reasons[0] is { Kind: NameCandidateReasonKind.InCollage, ItemCount: 1 },
            "In a collage the person already named on another face of it is offered first, with how many times they are in it.");
    var both = NameCandidates.For(collage.Session, collage.Faces, context);
    Require(both.Count > 0 && both[0].Person == collage.Ben && both[0].Reasons[0].ItemCount == 1,
            "Several faces of one collage picked together get the same offer; the picked faces do not count as already named.");
    var item = collage.Session.Items[collage.Item];
    Require(new LearningPerson(true, LifeDate.Parse("2020")).CanAppearAt(item.CaptureTime, item.Surface),
            "A collage's date says nothing about when its faces looked like that.");
  }

  private static void UnknownGroupListingLeadsWithOneFacePerDay()
  {
    var library = new PeopleTestLibrary();
    var carl = library.AddPerson();
    var x = library.NewAxis();
    var day1 = new DateTime(2012, 5, 1, 10, 0, 0);
    var day2 = new DateTime(2019, 7, 2, 10, 0, 0);
    var faces = new List<int>();
    for (var i = 0; i < 3; i++)
    {
      var item = library.AddItem(day1.AddMinutes(i));
      library.SetNames(item, new FaceItemNames(Tagged: [carl]));
      faces.Add(library.AddFace(item, library.Toward(x, Math.Sqrt(0.7)), faceSharpness: 200 + i));
    }

    var late = library.AddItem(day2);
    library.SetNames(late, new FaceItemNames(Tagged: [carl]));
    faces.Add(library.AddFace(late, library.Toward(x, Math.Sqrt(0.7))));
    var session = library.Build();
    session.Learn();
    var listing = UnknownGroupListing.List(session).Single();
    Require(listing.Days == 2 && listing.Recurring, "Two capture days make a recurring person.");
    Require(listing.LeadCount == 2, "One lead face per day.");
    Require(listing.ReviewOrder[0] == faces[2], "The best face of each day (sharpness × px) leads.");
    Require(listing.FirstYear == 2012 && listing.LastYear == 2019, "The years span the capture years.");
    Require(listing.LikelyPerson == carl && listing.Tagged[0] == (carl, 4), "A person tagged without a face on at least half the photos is the likely person.");
  }

  /// <summary>
  /// A group of four faces in four photos; in the first photo the user's name is on another face. The faces of the
  /// other three are suggested as the user one by one: the user gets their votes and is the group's likely person,
  /// and is listed as named in the group's photos.
  /// </summary>
  private static void AGroupsLikelyPersonCanBeNamedInSomeOfItsPhotos()
  {
    var library = new PeopleTestLibrary();
    var me = library.AddPerson();
    var x = library.NewAxis();
    var items = Enumerable.Range(0, 4).Select(day => library.AddItem(new DateTime(2016, 5, 1 + day))).ToArray();
    var faces = items.Select(item => library.AddFace(item, library.Toward(x, Math.Sqrt(0.7)))).ToArray();
    var wrong = library.AddFace(items[0], library.Toward(library.NewAxis(), 1.0));
    var session = library.Build(intents => intents.SetAnswer(wrong, FaceAnswer.Person, me));
    session.Learn();
    Require(session.IsFaced(items[0], me) && !session.IsFaced(items[1], me), "The user is named by face in the first photo only.");
    foreach (var face in faces.Skip(1))
    {
      session.SuggestionPerson[face] = me;
    }

    var listing = UnknownGroupListing.Describe(session, new UnknownFaceGroup(faces, new bool[faces.Length]));
    Require(listing.OftenWith.Contains(me), "The user is listed as named in the group's photos.");
    Require(listing.LikelyPerson == me, $"The faces suggested as the user make the user the likely person; got {listing.LikelyPerson}.");
  }

  private static void TwinsNeedTheSameMomentAndCloseFaces()
  {
    var library = new PeopleTestLibrary();
    var x = library.NewAxis();
    var burstA = library.AddItem(stack: 7);
    var burstB = library.AddItem(stack: 7);
    var burstC = library.AddItem(stack: 7);
    var loneA = library.AddItem();
    var loneB = library.AddItem();
    var common = library.NewAxis();
    var twinA = library.AddFace(burstA, PeopleTestLibrary.Mix((x, 0.95), (common, 0.1), (library.NewAxis(), 0.2)));
    var twinB = library.AddFace(burstB, PeopleTestLibrary.Mix((x, 0.95), (common, 0.1), (library.NewAxis(), 0.2)));
    var loose = library.AddFace(burstC, library.Toward(x, 0.7));
    var soloA = library.AddFace(loneA, PeopleTestLibrary.Mix((x, 0.95), (common, 0.1), (library.NewAxis(), 0.2)));
    var soloB = library.AddFace(loneB, PeopleTestLibrary.Mix((x, 0.95), (common, 0.1), (library.NewAxis(), 0.2)));
    var faces = library.BuildFaces();
    var neighbours = PeopleTestLibrary.ExactNeighbours(faces, 32);
    Require(faces.Embeddings.Cosine(soloA, soloB) >= 0.9f, "The two lone faces are nearly identical.");
    var twins = FaceTwins.Find(faces, neighbours, library.Items);
    Require(twins[twinA] == twins[twinB] && twins[twinA] == Math.Min(twinA, twinB), "Nearly identical faces in two frames of one burst are twins, numbered by the lower face.");
    Require(twins[loose] == loose, "A face under 0.82 is not a twin.");
    Require(twins[soloA] != twins[soloB], "Faces at 0.9 in minnex items sharing no group, burst or second are not twins; a missing burst id never matches.");
    Require(FaceTwins.SameMoment(new FaceLearningItem(null, CaptureSecond: 100), new FaceLearningItem(null, CaptureSecond: 100))
            && FaceTwins.SameMoment(new FaceLearningItem(null, DuplicateGroupId: 3), new FaceLearningItem(null, DuplicateGroupId: 3))
            && !FaceTwins.SameMoment(new FaceLearningItem(null), new FaceLearningItem(null)),
            "The same second or near-duplicate group is one moment; missing keys never are.");
  }

  private static void RelearningUpdatesAffectedFacesAtOnce()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var anchor = library.NewAxis();
    var face = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((anchor, 1)));
    var others = new[] { 0.5, 0.48, 0.46 }.Select(c => library.AddFaceInOwnItem(library.Toward(anchor, c))).ToArray();
    var session = library.Build();
    session.Learn();
    Require(session.SuggestionPerson[face] < 0, "Without names there is no suggestion.");
    foreach (var f in others)
    {
      session.Intents.SetAnswer(f, FaceAnswer.Person, anna);
    }

    var result = session.Relearn(others);
    Require(session.SuggestionPerson[face] == anna, "Naming a face's neighbours suggests it at once.");
    Require(result.ChangedPersons.Contains(anna) && session.Averages.ReferenceCount(anna) == 3, "The person's average face takes in the new references.");
    Require(session.Groups.All(group => group.Faces.All(f => session.IsFree(f) && session.SuggestionPerson[f] < 0)), "Groups keep only free faces without a suggestion.");
    session.Intents.SetAnswer(others[0], FaceAnswer.Nobody);
    session.Relearn([others[0]]);
    Require(session.Averages.ReferenceCount(anna) == 2 && session.IsFree(others[0]), "Taking a face away frees it and removes it from the references.");
  }

  private static void RemovingAPersonTakesThemOutOfEveryItem()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var ben = library.AddPerson();
    var axis = library.NewAxis();
    var faced = library.AddItem();
    var face = library.AddFace(faced, library.Toward(axis, 0.5));
    var tagged = library.AddItem();
    library.SetNames(tagged, new FaceItemNames(Tagged: [anna, ben]));
    var drawn = library.AddItem();
    library.SetNames(drawn, new FaceItemNames(ManualFacePersons: [anna]));
    var session = library.Build(intents => intents.SetAnswer(face, FaceAnswer.Person, anna));
    Require(session.IsFaced(faced, anna) && session.IsPresent(tagged, anna) && session.IsFaced(drawn, anna), "Anna is in her faced, tagged and drawn minnex items.");

    session.UpdatePerson(anna, new LearningPerson(Active: false));
    Require(session.Owner[face] < 0 && session.Averages.ReferenceCount(anna) == 0, "A removed person owns no face and has no references.");
    Require(!session.IsPresent(faced, anna) && !session.IsPresent(tagged, anna) && !session.IsPresent(drawn, anna),
            "A removed person leaves every minnex item, also those that only tag them or hold a face drawn for them.");
    Require(session.IsPresent(tagged, ben), "Other people stay in the minnex item.");

    session.UpdatePerson(anna, new LearningPerson(Active: true));
    Require(session.Owner[face] == anna && session.IsPresent(tagged, anna) && session.IsFaced(drawn, anna), "Bringing the person back restores them everywhere.");
  }

  private static void NotTheSamePersonSplitsAGroup()
  {
    var library = new PeopleTestLibrary();
    var x = library.NewAxis();
    var faces = Identity(library, x, 10);
    var session = library.Build();
    session.Learn();
    Require(GroupOf(session, faces[0])?.Faces.Length == 10, "Ten faces of one person form one group.");
    var selected = faces.Take(3).ToArray();
    foreach (var a in selected)
    {
      foreach (var b in faces.Skip(3))
      {
        session.Intents.KeepApart(a, b);
      }
    }

    session.Relearn(selected);
    session.Learn();
    foreach (var group in session.Groups)
    {
      Require(!(group.Faces.Intersect(selected).Any() && group.Faces.Intersect(faces.Skip(3)).Any()),
              "After regrouping, faces kept apart from the rest are never in a group with them.");
    }

    Require(GroupOf(session, faces[5])?.Faces.Length == 7, "The other seven stay one group.");
  }

  private static void AnOutdatedRegroupingIsDropped()
  {
    var library = new PeopleTestLibrary();
    var x = library.NewAxis();
    var faces = Identity(library, x, 4);
    var session = library.Build();
    var pass = session.StartPass();
    session.SuggestAll();
    session.Relearn([faces[0]]);
    Require(session.Regroup(pass) is null && session.Groups.Count == 0, "A regrouping still running when an answer arrives is dropped.");
    Require(session.Regroup(session.StartPass()) is { Count: 1 }, "The current pass keeps its groups.");
  }

  private static void ImportFacesAreSetAsideRecognisedOrGrouped()
  {
    var library = new PeopleTestLibrary();
    var a = library.NewAxis();
    var b = library.NewAxis();
    var st = library.NewAxis();
    var annaRefs = Identity(library, a, 3);
    var benRefs = Identity(library, b, 3);
    var strangers = Enumerable.Range(0, 3).Select(_ => library.AddFaceInOwnItem(library.Toward(st, 0.9))).ToArray();
    var faces = library.BuildFaces();
    var recognition = new ImportFaceRecognition(FaceCalibrationResult.FromLink(0.34f));
    recognition.UseReferences(faces.Embeddings, [.. annaRefs.Select(f => (f, 0)), .. benRefs.Select(f => (f, 1))], strangers);
    var fresh = library.NewAxis();
    var newcomer = library.NewAxis();
    ImportFace Face(long key, int item, float[] vector, bool good = true) => new(key, item, vector, good, 1f);
    var outcomes = recognition.Add(
    [
      Face(1, 100, library.Toward(a, Math.Sqrt(0.7))),
      Face(2, 101, library.Toward(st, 0.9)),
      // Anna at 0.38 × her references: above the link 0.34 but under the import floor 0.40.
      Face(3, 102, PeopleTestLibrary.Mix((a, 0.38 / Math.Sqrt(0.7)), (fresh, Math.Sqrt(1 - (0.38 * 0.38 / 0.7))))),
      Face(4, 103, library.Toward(newcomer, 0.9)),
      Face(5, 104, library.Toward(newcomer, 0.9)),
      Face(6, 104, library.Toward(newcomer, 0.9)),
      Face(7, 105, library.Toward(newcomer, 0.9), good: false),
      Face(8, 106, library.Toward(newcomer, 0.9)),
    ]);
    Require(outcomes[0].Kind == ImportFaceOutcomeKind.Recognised && outcomes[0].Person == 0, "A face clearly like one named person's reference faces is recognised.");
    Require(outcomes[1].Kind == ImportFaceOutcomeKind.SetAside, "A face like the faces the user set aside is set aside.");
    Require(outcomes[2].Kind != ImportFaceOutcomeKind.Recognised, "Recognition during an import needs max(link, 0.40), not the link.");
    Require(outcomes[3].Kind == ImportFaceOutcomeKind.Grouped && outcomes[4].Group == outcomes[3].Group, "Good faces of a new person join one group.");
    Require(outcomes[5].Group != outcomes[4].Group, "A group never takes a second face of one photo.");
    Require(outcomes[6].Kind == ImportFaceOutcomeKind.Alone, "Faces that are not good are not grouped during an import.");
    var summary = recognition.Summary();
    Require(summary.Faces == 8 && summary.SetAside == 1 && summary.Recognised.Single().Person == 0, "The status counts faces, set-asides and recognised people.");
    Require(summary.NewPeople == 1 && summary.LargestNewPeople[0].Items == 3, "New people are groups with faces in 3 or more photos.");
    recognition.UseReferences(faces.Embeddings, [.. annaRefs.Select(f => (f, 0))], []);
    Require(recognition.Outcomes[1].Kind != ImportFaceOutcomeKind.SetAside, "When the answers change, every face of the import is sorted again.");
  }

  private static void NamingCountsCountFaces()
  {
    var session = SuggestionCase(0.48, 0.40);
    session.Learn();
    var counts = NamingSummary.Count(session);
    Require(counts.AutomaticallyNamedFaces == 0 && counts.SetAsideByUser == 0 && counts.SetAsideAsLookAlikes == 0, "Nothing was named for the user or set aside.");
    var twins = FaceTwins.Find(session.Faces, session.Neighbours, session.Items);
    var anna = NamingSummary.ForPerson(session, 0, twins);
    Require(anna.FaceTiles == 3 && anna.SuggestedFaces == 1 && anna.SuggestedItems == 1, "A person's counts give their tiles and the faces that may be them.");
  }

  private static void GoodFacesNeedSizeScoreTurnAndSharpness()
  {
    Require(Math.Abs(Minnex.Photos.Sidecar.People.FaceQuality.SharpnessFloor([8, 1, 7, 2, 6, 3, 5, 4]) - 3f) < 1e-6, "The sharpness floor is the element at a quarter of the sorted sharpness values.");
    var library = new PeopleTestLibrary();
    var axis = library.NewAxis();
    var item = library.AddItem();
    var faces = new[]
    {
      library.AddFace(item, library.Toward(axis, 0.5), facePx: 48, faceScore: 0.85f, faceYaw: 0.35f, faceSharpness: 100),
      library.AddFace(item, library.Toward(axis, 0.5), facePx: 47, faceScore: 0.95f, faceYaw: 0.1f, faceSharpness: 100),
      library.AddFace(item, library.Toward(axis, 0.5), facePx: 60, faceScore: 0.849f, faceYaw: 0.1f, faceSharpness: 100),
      library.AddFace(item, library.Toward(axis, 0.5), facePx: 60, faceScore: 0.95f, faceYaw: 0.351f, faceSharpness: 100),
      library.AddFace(item, library.Toward(axis, 0.5), facePx: 60, faceScore: 0.95f, faceYaw: 0.1f, faceSharpness: 99),
    };
    var built = library.BuildFaces();
    var good = faces.Select(face => Minnex.Photos.Sidecar.People.FaceQuality.IsGood(built, face, 100f)).ToArray();
    Require(good.SequenceEqual([true, false, false, false, false]), "A good face has px of 48 or more, score of 0.85 or more, yaw of 0.35 or less and sharpness at or above the floor.");

    // Three of the faces went (copies of one photo folded): their rows stay, holding no face.
    var px = built.Px.ToArray();
    var sharpness = built.Sharpness.ToArray();
    foreach (var gone in faces[2..])
    {
      px[gone] = 0;
      sharpness[gone] = 0;
    }

    var afterFold = new FaceLearningFaces(built.Embeddings, built.Item, px, built.Score, sharpness, built.Yaw, built.Boxes);
    Require(Minnex.Photos.Sidecar.People.FaceQuality.SharpnessFloor(afterFold) == 100f, "The faces that went do not lower the sharpness floor of the faces there are.");
  }

  private static void LookAlikesNeedAClearMarginOverNamedPeople()
  {
    // Set-aside faces at 0.43 (link + 0.03), but a named person at 0.40: a margin of 0.03 is not enough.
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var anchor = library.NewAxis();
    var face = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((anchor, 1)));
    var strangers = Enumerable.Range(0, 3).Select(_ => library.AddFaceInOwnItem(library.Toward(anchor, 0.43))).ToArray();
    var annaFaces = Enumerable.Range(0, 3).Select(_ => library.AddFaceInOwnItem(library.Toward(anchor, 0.40))).ToArray();
    var session = library.Build(intents =>
    {
      foreach (var f in strangers)
      {
        intents.SetAnswer(f, FaceAnswer.SetAside);
      }

      foreach (var f in annaFaces)
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }
    });
    session.SuggestAll();
    Require(!session.IsLookAlikeSetAside(face), "A look-alike needs to be 0.05 more like the set-aside faces than like its best named person.");
  }

  private static void WeakerFacesNeedAClearMarginBetweenGroups()
  {
    var library = new PeopleTestLibrary();
    var x = library.NewAxis();
    var y = library.NewAxis();
    var xs = Identity(library, x, 6);
    var ys = Identity(library, y, 6);
    var between = library.AddFace(library.AddItem(), PeopleTestLibrary.Mix((x, 0.6), (y, 0.6), (library.NewAxis(), Math.Sqrt(1 - 0.72))), facePx: 40);
    var session = library.Build();
    session.Learn();
    Require(GroupOf(session, xs[0]) is not null && GroupOf(session, ys[0]) is not null, "Both people form groups.");
    Require(GroupOf(session, between) is null, "A weaker face as alike to two groups joins neither.");
  }

  private static void AutomaticNamesNeedFortyPixelsAndLikeness()
  {
    var (small, smallFace) = NamingCase(20, px: 39);
    Require(small.Owner[smallFace] < 0, "A face under 40 px is never named automatically.");
    var (enough, face) = NamingCase(20, px: 40);
    Require(enough.Owner[face] == 0, "A face of 40 px is.");

    // The face's nearest reference faces are three of Anna's that share a direction with it, but her average face
    // points elsewhere: likeness about 0.43, under 0.6, so only a suggestion.
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var a = library.NewAxis();
    var sub = library.NewAxis();
    var main = Enumerable.Range(0, 17).Select(_ => library.AddFaceInOwnItem(library.Toward(a, 0.9))).ToArray();
    var side = Enumerable.Range(0, 3).Select(_ => library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.6), (sub, 0.8)))).ToArray();
    var odd = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.3), (sub, 0.95)));
    var session = library.Build(intents =>
    {
      foreach (var f in main.Concat(side))
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }
    });
    session.Learn();
    Require(session.Owner[odd] < 0 && session.SuggestionPerson[odd] == anna, "Nearest named faces alone do not name a face when its likeness to the person is under 0.6.");
  }

  private static void GroupOwnersNeedAMargin()
  {
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var ben = library.AddPerson();
    var a = library.NewAxis();
    var b = library.NewAxis();
    var annaRefs = Enumerable.Range(0, 6).Select(_ => library.AddFaceInOwnItem(library.Toward(a, 0.8))).ToArray();
    var benRefs = Enumerable.Range(0, 6).Select(_ => library.AddFaceInOwnItem(library.Toward(b, 0.8))).ToArray();
    var sub = library.NewAxis();
    // About 0.55 like Anna's average face and 0.50 like Ben's: clearly over 0.45, but only 0.05 apart.
    var group = Enumerable.Range(0, 4).Select(_ => library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.55), (b, 0.5), (sub, 0.65), (library.NewAxis(), 0.15)))).ToArray();
    var session = library.Build(intents =>
    {
      foreach (var f in annaRefs)
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }

      foreach (var f in benRefs)
      {
        intents.SetAnswer(f, FaceAnswer.Person, ben);
      }
    });
    Require(PersonFaceReview.GroupOwners(session, [new UnknownFaceGroup(group, new bool[group.Length])]).Count == 0,
            "A group only 0.05 more like one person than another is nobody's.");
  }

  private static void NameCandidatesFavourTheUsersFamily()
  {
    var library = new PeopleTestLibrary();
    var me = library.AddPerson();
    var cousin = library.AddPerson();
    var friend = library.AddPerson();
    var face = library.AddFaceInOwnItem(library.Toward(library.NewAxis(), 0.5));
    var session = library.Build();
    var graph = new RelationshipGraph([new PersonLink(cousin, me, RelationshipKind.Cousin), new PersonLink(friend, me, RelationshipKind.Friend)]);
    var candidates = NameCandidates.For(session, [face], new NameCandidateContext(graph, new PeopleTimeIndex(session.Items), Me: me)).ToDictionary(c => c.Person);
    Require(Math.Abs(candidates[cousin].Score - 0.21f) < 1e-5 && candidates[cousin].Reasons.Single().Kind == NameCandidateReasonKind.YourFamily,
            "Family of the user gets +0.01 and the reason your cousin.");
    Require(!candidates.ContainsKey(friend), "A friend of the user has no reason and no likeness, so is not listed.");
    Require(!candidates.ContainsKey(me), "The user without a reason or a likeness is not listed.");
  }

  private static void LifeStagesIncludeYoungAdultAdultAndSixtyFivePlus()
  {
    Require(FaceLifeStages.Ordered.Count == 7, $"Expected 7 life stages, got {FaceLifeStages.Ordered.Count}.");
    Require(FaceLifeStages.Ordered.Select(s => (s.Key, s.Label)).SequenceEqual([
      ("baby", "Baby"),
      ("toddler", "Toddler"),
      ("child", "Child"),
      ("teen", "Teen"),
      ("young_adult", "Young adult"),
      ("adult", "Adult"),
      ("senior", "65+"),
    ]), "Life stages must expose exact 7-stage keys and labels including Young adult, Adult, and 65+.");
    Require(FaceLifeStages.StageForAge(0.5) == "baby"
        && FaceLifeStages.StageForAge(1.0) == "toddler"
        && FaceLifeStages.StageForAge(3.0) == "child"
        && FaceLifeStages.StageForAge(12.0) == "teen"
        && FaceLifeStages.StageForAge(18.0) == "young_adult"
        && FaceLifeStages.StageForAge(34.9) == "young_adult"
        && FaceLifeStages.StageForAge(35.0) == "adult"
        && FaceLifeStages.StageForAge(64.9) == "adult"
        && FaceLifeStages.StageForAge(65.0) == "senior",
        "Age thresholds must map accurately across all 7 named life stages.");
    Require(FaceLifeStages.StageForCoarse("adult") == "young_adult"
        && FaceLifeStages.StageForCoarse("middle") == "adult"
        && FaceLifeStages.StageForCoarse("senior") == "senior",
        "Coarse stage fallback maps 1-to-1 to young_adult, adult, and senior.");
  }

  private static void PortraitQualityPrefersRealSharpFrontalOpenEyeFacesOverMetadataAndBadFaces()
  {
    // Real detected face (Face >= 0) strictly outranks an unmatched metadata box (Face < 0), even if the metadata box is larger.
    var detected = new Portrait(0, 0, Face: 2, 0.5f, 0.5f, 0.12f, 0.12f, 0.05f);
    var metadata = new Portrait(0, 1, Face: -1, 0.5f, 0.5f, 0.45f, 0.45f, 0.495f);
    Require(PersonPortraits.IsBetter(detected, metadata) && !PersonPortraits.IsBetter(metadata, detected),
        "A real detected face must strictly beat an unmatched metadata box.");
    Require(Math.Abs(PersonPortraits.AloneBonus - 1.1f) < 1e-6f, "Solo portrait tie-breaker must be a gentle 1.1x.");

    // Compare crisp frontal open-eyed portrait vs blinking, not_fitted, sunglasses, blurry, turned, edge-clipped, dark, and LookAgain faces.
    var library = new PeopleTestLibrary();
    var anna = library.AddPerson();
    var axis = library.NewAxis();
    var goodItem = library.AddItem(lightness: 52f, pickScore: 80f);
    var darkItem = library.AddItem(lightness: 14f, pickScore: 80f);
    var goodFace = library.AddFace(goodItem, library.Toward(axis, 0.9), facePx: 180, faceScore: 0.99f, faceSharpness: 220f, faceYaw: 0.04f,
        box: [0.5f, 0.45f, 0.25f, 0.25f], visualQuality: new FaceVisualQuality(true, false, 1f, 0.8f, 1f, false));
    var blinking = library.AddFace(goodItem, library.Toward(axis, 0.9), facePx: 180, faceScore: 0.99f, faceSharpness: 220f, faceYaw: 0.04f,
        box: [0.5f, 0.45f, 0.25f, 0.25f], visualQuality: new FaceVisualQuality(true, false, 0.05f, 0f, 1f, false));
    var notFitted = library.AddFace(goodItem, library.Toward(axis, 0.9), facePx: 180, faceScore: 0.99f, faceSharpness: 220f, faceYaw: 0.04f,
        box: [0.5f, 0.45f, 0.25f, 0.25f], visualQuality: new FaceVisualQuality(true, true, 0f, 0f, 0f, false));
    var shades = library.AddFace(goodItem, library.Toward(axis, 0.9), facePx: 180, faceScore: 0.99f, faceSharpness: 220f, faceYaw: 0.04f,
        box: [0.5f, 0.45f, 0.25f, 0.25f], visualQuality: new FaceVisualQuality(true, false, 1f, 0.5f, 1f, true));
    var turned = library.AddFace(goodItem, library.Toward(axis, 0.9), facePx: 180, faceScore: 0.99f, faceSharpness: 220f, faceYaw: 1.05f,
        box: [0.5f, 0.45f, 0.25f, 0.25f], visualQuality: new FaceVisualQuality(true, false, 1f, 0.8f, 1f, false));
    var blurry = library.AddFace(goodItem, library.Toward(axis, 0.9), facePx: 180, faceScore: 0.99f, faceSharpness: 6f, faceYaw: 0.04f,
        box: [0.5f, 0.45f, 0.25f, 0.25f], visualQuality: new FaceVisualQuality(true, false, 1f, 0.8f, 1f, false));
    var clipped = library.AddFace(goodItem, library.Toward(axis, 0.9), facePx: 180, faceScore: 0.99f, faceSharpness: 220f, faceYaw: 0.04f,
        box: [0.05f, 0.45f, 0.25f, 0.25f], visualQuality: new FaceVisualQuality(true, false, 1f, 0.8f, 1f, false));
    var darkFace = library.AddFace(darkItem, library.Toward(axis, 0.9), facePx: 180, faceScore: 0.99f, faceSharpness: 220f, faceYaw: 0.04f,
        box: [0.5f, 0.45f, 0.25f, 0.25f], visualQuality: new FaceVisualQuality(true, false, 1f, 0.8f, 1f, false));
    var session = library.Build(intents =>
    {
      foreach (var f in new[] { goodFace, blinking, notFitted, shades, turned, blurry, clipped, darkFace })
      {
        intents.SetAnswer(f, FaceAnswer.Person, anna);
      }
    });

    var goodScore = PersonPortraits.ScoreFace(session, goodFace, goodItem, 0.25f, alone: false, FaceFitBand.Sure);
    Require(goodScore > PersonPortraits.ScoreFace(session, blinking, goodItem, 0.25f, false, FaceFitBand.Sure), "Open eyes beat closed eyes.");
    Require(goodScore > PersonPortraits.ScoreFace(session, notFitted, goodItem, 0.25f, false, FaceFitBand.Sure), "Fitted face beats not_fitted.");
    Require(goodScore > PersonPortraits.ScoreFace(session, shades, goodItem, 0.25f, false, FaceFitBand.Sure), "Bare eyes beat sunglasses.");
    Require(goodScore > PersonPortraits.ScoreFace(session, turned, goodItem, 0.25f, false, FaceFitBand.Sure), "Frontal face beats turned profile.");
    Require(goodScore > PersonPortraits.ScoreFace(session, blurry, goodItem, 0.25f, false, FaceFitBand.Sure), "Sharp face beats blurry face.");
    Require(goodScore > PersonPortraits.ScoreFace(session, clipped, goodItem, 0.25f, false, FaceFitBand.Sure), "Framed face beats edge-clipped face.");
    Require(goodScore > PersonPortraits.ScoreFace(session, darkFace, darkItem, 0.25f, false, FaceFitBand.Sure), "Well-exposed photo beats very dark photo.");
    Require(goodScore > PersonPortraits.ScoreFace(session, goodFace, goodItem, 0.25f, false, FaceFitBand.LookAgain), "Sure fit band beats LookAgain.");

    // Hard tier gate: a huge sharp frontal LookAgain face must NEVER beat a smaller blurry settled (Sure/Probably) face
    // for a person's main avatar OR per-year portrait — even when its visual quality score is much higher.
    var tierLib = new PeopleTestLibrary();
    var person = tierLib.AddPerson();
    var tierAxis = tierLib.NewAxis();
    var item2022Good = tierLib.AddItem(new DateTime(2022, 6, 1), lightness: 52f, pickScore: 95f);
    var item2022Small = tierLib.AddItem(new DateTime(2022, 7, 1), lightness: 18f, pickScore: 20f);
    var hugeLookAgain = tierLib.AddFace(item2022Good, tierLib.Toward(tierAxis, 0.9), facePx: 260, faceScore: 0.99f, faceSharpness: 320f, faceYaw: 0.01f,
        box: [0.5f, 0.45f, 0.44f, 0.44f], visualQuality: new FaceVisualQuality(true, false, 1f, 0.9f, 1f, false));
    var smallSettled = tierLib.AddFace(item2022Small, tierLib.Toward(tierAxis, 0.9), facePx: 48, faceScore: 0.72f, faceSharpness: 10f, faceYaw: 0.55f,
        box: [0.5f, 0.5f, 0.08f, 0.08f], visualQuality: new FaceVisualQuality(true, false, 0.4f, 0f, 0.5f, false));
    var tierSession = tierLib.Build(intents =>
    {
      intents.SetAnswer(hugeLookAgain, FaceAnswer.Person, person);
      intents.SetAnswer(smallSettled, FaceAnswer.Person, person);
    });
    FaceFitBand? FitBand(int f) => f == hugeLookAgain ? FaceFitBand.LookAgain : FaceFitBand.Probably;
    var builtPortraits = PersonPortraits.Build(tierSession, _ => false, _ => true, fitBandOf: FitBand);
    Require(builtPortraits[person].Face == smallSettled,
        "A huge sharp frontal LookAgain face must NEVER beat a smaller settled (Probably/Sure) face for the main portrait.");
    var yearStats = PersonStatistics.For(tierSession, person, _ => false, fitBandOf: FitBand);
    Require(yearStats.Years.Single().Face?.Face == smallSettled,
        "A huge sharp frontal LookAgain face must NEVER beat a smaller settled face for the per-year portrait.");

    // Within Tier 2 (all LookAgain), an uncontested face strictly beats a sharper face with an OtherPerson conflict,
    // and any LookAgain detected face still strictly beats an unmatched metadata box (Face < 0).
    var builtLookOnly = PersonPortraits.Build(
        tierSession,
        _ => false,
        _ => true,
        fitBandOf: _ => FaceFitBand.LookAgain,
        hasConflictOf: f => f == hugeLookAgain);
    Require(builtLookOnly[person].Face == smallSettled,
        "When all faces are LookAgain, an uncontested face strictly beats one with an OtherPerson conflict.");
    var lookCandidate = new Portrait(person, item2022Small, smallSettled, 0.5f, 0.5f, 0.08f, 0.08f, 0.01f, IsLookAgain: true, HasOtherPersonConflict: true);
    var metaBox = new Portrait(person, item2022Good, -1, 0.5f, 0.5f, 0.45f, 0.45f, 0.495f);
    Require(PersonPortraits.IsBetter(lookCandidate, metaBox) && !PersonPortraits.IsBetter(metaBox, lookCandidate),
        "A detected LookAgain face still strictly beats an unmatched metadata region (Face < 0).");
  }

  private static void UnknownGroupListingIgnoresCrossKindTaggedPetsOnPersonClustersAndKeepsThemOnAnimalClusters()
  {
    // A YuNet human-face cluster on 4 photos where a pet ("Purre") is tagged/in pet_photos MUST NEVER receive Purre
    // as LikelyPerson or Tagged, whereas a true cat-face cluster on those same photos DOES get Purre as LikelyPerson.
    var personVec = new sbyte[FaceEmbeddingMatrix.Dimensions];
    personVec[0] = 127;
    var animalVec = new sbyte[FaceLearningSet.AnimalDimensions];
    animalVec[0] = 127;
    var personSet = new Minnex.Photos.Sidecar.Int8EmbeddingSet(FaceEmbeddingMatrix.Dimensions);
    var catSet = new Minnex.Photos.Sidecar.Int8EmbeddingSet(FaceLearningSet.AnimalDimensions);
    var dogSet = new Minnex.Photos.Sidecar.Int8EmbeddingSet(FaceLearningSet.AnimalDimensions);
    for (var i = 0; i < 4; i++)
    {
      personSet.Add(personVec);
      catSet.Add(animalVec);
    }

    var set = new byte[] { (byte)FaceSetKind.Person, (byte)FaceSetKind.Person, (byte)FaceSetKind.Person, (byte)FaceSetKind.Person, (byte)FaceSetKind.Cat, (byte)FaceSetKind.Cat, (byte)FaceSetKind.Cat, (byte)FaceSetKind.Cat };
    var setIndex = new[] { 0, 1, 2, 3, 0, 1, 2, 3 };
    var embeddingMatrix = new FaceEmbeddingMatrix([personSet, catSet, dogSet], set, setIndex);
    var faces = new FaceLearningFaces(
        embeddingMatrix,
        item: [0, 1, 2, 3, 0, 1, 2, 3],
        px: [120, 120, 120, 120, 120, 120, 120, 120],
        score: [0.95f, 0.95f, 0.95f, 0.95f, 0.95f, 0.95f, 0.95f, 0.95f],
        sharpness: [200f, 200f, 200f, 200f, 200f, 200f, 200f, 200f],
        yaw: [0.05f, 0.05f, 0.05f, 0.05f, 0.05f, 0.05f, 0.05f, 0.05f],
        boxes: Enumerable.Repeat(new[] { 0.5f, 0.5f, 0.2f, 0.2f }, 8).SelectMany(b => b).ToArray(),
        set: set);
    var items = Enumerable.Range(0, 4).Select(day => new FaceLearningItem(new DateTime(2024, 3, 1 + day))).ToArray();
    var purre = 0;
    var persons = new[] { new LearningPerson(Active: true, Born: null, Died: null, Pet: true, Species: FaceSetKind.Cat) };
    var names = Enumerable.Range(0, 4).Select(_ => new FaceItemNames(Tagged: [purre])).ToArray();
    var neighbours = new FaceNeighbourTable(8, 1, [-1, -1, -1, -1, -1, -1, -1, -1], new float[8]);
    var session = new FaceLearningSession(faces, neighbours, items, persons, names, new FaceIntentState(8), FaceCalibrationResult.FromLink(FaceCalibrationResult.DefaultLink));

    var personListing = UnknownGroupListing.Describe(session, new UnknownFaceGroup([0, 1, 2, 3], new bool[4]));
    Require(personListing.LikelyPerson == -1 && personListing.Tagged.Length == 0,
        $"A person face cluster must never be labelled with a pet as LikelyPerson or Tagged; got LikelyPerson={personListing.LikelyPerson}, Tagged={personListing.Tagged.Length}.");

    var catListing = UnknownGroupListing.Describe(session, new UnknownFaceGroup([4, 5, 6, 7], new bool[4]));
    Require(catListing.LikelyPerson == purre && catListing.Tagged.Length == 1 && catListing.Tagged[0] == (purre, 4),
        $"A cat face cluster on those same photos must still get Purre as LikelyPerson; got LikelyPerson={catListing.LikelyPerson}, Tagged={catListing.Tagged.Length}.");
  }

  private static void SuggestionGuardrailsRejectWeakPoisonedSingletonsContestedStrangersAndBadAges()
  {
    // 1. Calibration Link below 0.40 still enforces SuggestFrom >= 0.40 (never below Worth checking) and requires ownAvg >= 0.45 for established persons.
    {
      var library = new PeopleTestLibrary();
      var anna = library.AddPerson(born: "1990-01-01", died: "2020-01-01");
      var ben = library.AddPerson();
      var a = library.NewAxis();
      var b = library.NewAxis();
      var outlierAxis = library.NewAxis();
      var babyAxis = library.NewAxis();
      var strangerAxis = library.NewAxis();

      var annaRefs = Enumerable.Range(0, 8).Select(_ => library.AddFaceInOwnItem(library.Toward(a, 0.92))).ToArray();
      var benRefs = Enumerable.Range(0, 8).Select(_ => library.AddFaceInOwnItem(library.Toward(b, 0.92))).ToArray();
      // Misclicked weak outlier user-assigned to Anna (likeness ~0.10 to Anna's average) — must NEVER poison suggestions!
      var poisonedOutlier = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.10), (outlierAxis, 0.995)));
      var poisonedTarget = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.10), (outlierAxis, 0.995)));
      var poisonedFriend = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.10), (outlierAxis, 0.995)));
      // Weak candidates below 0.45 average likeness (0.41 and 0.44 to Anna, 0 to Ben) -> rejected!
      var weakBelow45 = library.AddFaceInOwnItem(library.Toward(a, 0.41));
      var weakAt44 = library.AddFaceInOwnItem(library.Toward(a, 0.44));
      // Contested candidate: 0.50 to Anna and 0.48 to Ben (margin 0.02 < 0.05) -> rejected!
      var contested = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.50), (b, 0.48), (library.NewAxis(), 0.72)));
      // Closer to Ben's average than Anna's (even if kNN neighbors lean Anna) -> rejected!
      var runnerUpCloser = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.46), (b, 0.54), (library.NewAxis(), 0.70)));
      // Singleton n=1: 1 trusted Anna ref on a side branch, candidate matches ONLY that 1 ref strongly -> rejected when refs >= 5.
      var singleAxis = library.NewAxis();
      var singleRef = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.55), (singleAxis, 0.835)));
      var singletonTarget = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.48), (singleAxis, 0.877)));
      // Valid multi-age / baby escape hatch: 3 trusted Anna refs in baby cluster (0.46 to Anna avg -> trusted!),
      // target is ~0.39 to Anna's avg (>= 0.36) and ~0.85 to all 3 baby refs (>= 0.52) -> allowed!
      var babyRefs = Enumerable.Range(0, 3).Select(_ => library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.47), (babyAxis, 0.88)))).ToArray();
      var babyTarget = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.39), (babyAxis, 0.92)));
      // Lifespan violation: taken in 2023 (after Anna's 2020 death), even with 0.85 match -> rejected!
      var afterDeath = library.AddFace(library.AddItem(new DateTime(2023, 6, 1)), library.Toward(a, 0.90));
      // Extreme age contradiction: Anna born 1990, photo taken 2005 (true age 15), face age est 55 ± 3 (diff 40y, z=13.3) -> rejected!
      var badAge = library.AddFace(library.AddItem(new DateTime(2005, 6, 1)), library.Toward(a, 0.90), faceAgeEst: 55f, faceAgeSd: 3f);
      // Stranger cluster: 5 unassigned faces tightly clustered together (0.95 to each other) and only ~0.41 to Anna (below GroupOwners 0.45) -> not stolen!
      var strangers = Enumerable.Range(0, 5).Select(_ => library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.41), (strangerAxis, 0.91)))).ToArray();
      // Genuine high-confidence uncontested match in Anna's lifetime -> suggested!
      var goodMatch = library.AddFace(library.AddItem(new DateTime(2015, 6, 1)), library.Toward(a, 0.80));

      var session = library.Build(intents =>
      {
        foreach (var f in annaRefs.Concat(babyRefs).Append(poisonedOutlier).Append(singleRef))
        {
          intents.SetAnswer(f, FaceAnswer.Person, anna);
        }

        foreach (var f in benRefs)
        {
          intents.SetAnswer(f, FaceAnswer.Person, ben);
        }
      }, link: 0.35f);

      session.SuggestAll();
      var set = FaceLearningSet.Person(FaceCalibrationResult.FromLink(0.35f));
      Require(set.SuggestFrom >= PersonFaceReview.LookAgainBelow, $"SuggestFrom ({set.SuggestFrom:F3}) must never dip below LookAgainBelow ({PersonFaceReview.LookAgainBelow:F2}).");
      Require(session.SuggestionPerson[poisonedTarget] < 0 && session.SuggestionPerson[poisonedFriend] < 0, "Weak misclicked outlier (< 0.40) must never poison subsequent suggestions.");
      Require(session.SuggestionPerson[weakBelow45] < 0 && session.SuggestionPerson[weakAt44] < 0, "Weak candidates below 0.45 average likeness (0.41 and 0.44) must not be suggested.");
      Require(session.SuggestionPerson[contested] < 0, "Contested candidate within 0.05 of another person's average must not be suggested.");
      Require(session.SuggestionPerson[runnerUpCloser] != anna, "Face closer to Ben's average must never be suggested for Anna.");
      Require(session.SuggestionPerson[afterDeath] < 0, "Lifespan guardrail must block suggestions after death.");
      Require(session.SuggestionPerson[badAge] < 0, "Extreme age contradiction guardrail must block impossible-age suggestions.");
      Require(strangers.All(s => session.SuggestionPerson[s] < 0), "Unassigned stranger cluster with >= 4 closer unassigned neighbors must not be stolen.");
      Require(session.SuggestionPerson[babyTarget] == anna, "Strict 3-neighbor multi-age/baby escape hatch must allow strong uncontested childhood match.");
      Require(session.SuggestionPerson[goodMatch] == anna, "High-confidence uncontested match inside lifespan must be suggested.");
      var singletonUnit = new float[FaceEmbeddingMatrix.Dimensions];
      session.Faces.Embeddings.CopyUnit(singletonTarget, singletonUnit);
      Require(session.SuggestionPerson[singletonTarget] < 0 || session.Averages.Dot(singletonUnit, anna) >= PersonFaceReview.GroupOwnerLikeness,
          "Singleton n=1 neighbor without strong multi-neighbor support must not slip through as a weak fluke.");
    }

    // 2. Explicit singleton n=1 check (candidate matches only 1 ref of Anna >= 0.40, orthogonal to the other 7 refs).
    {
      var library = new PeopleTestLibrary();
      var anna = library.AddPerson();
      var a = library.NewAxis();
      var side = library.NewAxis();
      var mainRefs = Enumerable.Range(0, 7).Select(_ => library.AddFaceInOwnItem(library.Toward(a, 0.92))).ToArray();
      var oneSideRef = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.48), (side, 0.877)));
      // Candidate has similarity ~0.85 to oneSideRef, ~0.25 to mainRefs -> only 1 trusted neighbor >= 0.40!
      var fluke = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.25), (side, 0.968)));
      var session = library.Build(intents =>
      {
        foreach (var f in mainRefs.Append(oneSideRef))
        {
          intents.SetAnswer(f, FaceAnswer.Person, anna);
        }
      }, link: 0.35f);
      session.SuggestAll();
      Require(session.SuggestionPerson[fluke] < 0, "A singleton n=1 neighbor must be rejected when person has >= 5 reference faces.");
    }

    // 3. Large-library top-32 kNN saturation: 35 Anna faces saturate the candidate's entire top-32 neighbour row so
    // Ben has zero faces in Neighbours(candidate), yet Ben's average face (0.56) is closer than Anna's (0.50).
    // Global early-exit average verification must STILL block suggesting Anna!
    {
      var library = new PeopleTestLibrary();
      var anna = library.AddPerson();
      var ben = library.AddPerson();
      var a = library.NewAxis();
      var b = library.NewAxis();
      var c = library.NewAxis();
      // Place 35 Anna faces at (a: 0.50, c: +0.866) and 35 at (a: 0.50, c: -0.866) so Anna's average equals axis a
      // (dot = 0.50 with candidate), while the 35 +c faces each score ~0.82 and saturate candidate's top-32 kNN row.
      // Ben's 6 faces sit near axis b (dot = 0.56 with candidate), closer on average than Anna's 0.50.
      var annaPlus = Enumerable.Range(0, 35).Select(_ => library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.50), (c, 0.866)))).ToArray();
      var annaMinus = Enumerable.Range(0, 35).Select(_ => library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.50), (c, -0.866)))).ToArray();
      var benRefs = Enumerable.Range(0, 6).Select(_ => library.AddFaceInOwnItem(library.Toward(b, 0.99))).ToArray();
      var candidate = library.AddFaceInOwnItem(PeopleTestLibrary.Mix((a, 0.50), (b, 0.56), (c, 0.66)));
      var session = library.Build(intents =>
      {
        foreach (var f in annaPlus.Concat(annaMinus))
        {
          intents.SetAnswer(f, FaceAnswer.Person, anna);
        }

        foreach (var f in benRefs)
        {
          intents.SetAnswer(f, FaceAnswer.Person, ben);
        }
      }, link: 0.35f);
      session.SuggestAll();
      Require(!session.Neighbours.Faces(candidate).ToArray().Any(n => session.Owner[n] == ben),
          "Test setup must saturate candidate's top-32 neighbour row with Anna so Ben is absent from Neighbours(candidate).");
      Require(session.SuggestionPerson[candidate] != anna,
          "Even when Ben sits outside candidate's top-32 kNN neighbours, Ben's closer average face (0.56 vs Anna 0.50) must block suggesting Anna.");
    }
  }

  private static void FitAgeChecksPromoteUnconfirmedFacesAndProtectUserAnswers()
  {
    // 1. Rule A (before_birth / after_death), Rule B (general + tight child/adult age_mismatch), User protection,
    //    surface/reliability guards, and backward-compatible BandOf overloads.
    {
      var library = new PeopleTestLibrary();
      var elise = library.AddPerson(born: "2007-08-01", died: "2024-06-15");
      var older = library.AddPerson(born: "1980-01-01");
      var yearBornOnly = library.AddPerson(born: "2007");
      var yearDiedOnly = library.AddPerson(died: "2020");
      var eAxis = library.NewAxis();
      var oAxis = library.NewAxis();
      var ybAxis = library.NewAxis();
      var ydAxis = library.NewAxis();

      var eliseRefs = Enumerable.Range(0, 6)
          .Select(i => library.AddFace(library.AddItem(new DateTime(2018, 1 + i, 15)), library.Toward(eAxis, 0.95), faceAgeEst: 11f, faceAgeSd: 1.5f))
          .ToArray();
      var olderRefs = Enumerable.Range(0, 4)
          .Select(i => library.AddFace(library.AddItem(new DateTime(2020, 1 + i, 15)), library.Toward(oAxis, 0.95), faceAgeEst: 40f, faceAgeSd: 2.0f))
          .ToArray();

      int AddMetadataFace(int person, int axis, DateTime? time, CaptureSurface surface = CaptureSurface.None, float ageEst = float.NaN, float ageSd = float.NaN)
      {
        var item = library.AddItem(time, surface: surface);
        var face = library.AddFace(item, library.Toward(axis, 0.92), faceAgeEst: ageEst, faceAgeSd: ageSd);
        library.SetNames(item, new FaceItemNames(Regions: [new MetadataFaceRegion(person, 0.5f, 0.5f, 0.1f, 0.1f)]));
        return face;
      }

      // Rule A: before birth (>90 days) without Tier 2 age, with Tier 2 age, and within 90-day grace.
      var metaBeforeBirthNoTier2 = AddMetadataFace(elise, eAxis, new DateTime(2007, 4, 1));
      var autoBeforeBirthWithTier2 = library.AddFace(library.AddItem(new DateTime(2006, 6, 1)), library.Toward(eAxis, 0.92), faceAgeEst: 2.0f, faceAgeSd: 1.0f);
      var metaBeforeBirthGrace = AddMetadataFace(elise, eAxis, new DateTime(2007, 6, 15));

      // Rule A: after death (>90 days) without Tier 2 age and within 90-day grace.
      var metaAfterDeathNoTier2 = AddMetadataFace(elise, eAxis, new DateTime(2024, 11, 1));
      var metaAfterDeathGrace = AddMetadataFace(elise, eAxis, new DateTime(2024, 7, 15));

      // Rule B: 19yo tagged on 2yo toddler (general + child/adult), 13yo on 3yo (tight child/adult guard only: diff=10 < 12, z=2.86 >= 2.5),
      //         1yo baby on 18yo adult (tight baby/adult guard only: z=3.09 < 3.5), high-sd uncertain reading (no false positive),
      //         and normal close age.
      var autoToddlerMismatch = library.AddFace(library.AddItem(new DateTime(2023, 12, 20)), library.Toward(eAxis, 0.92), faceAgeEst: 2.1f, faceAgeSd: 1.3f);
      var metaChildAdultGuard = AddMetadataFace(elise, eAxis, new DateTime(2020, 8, 1), ageEst: 3.0f, ageSd: 3.5f);
      var metaBabyAdultGuard = AddMetadataFace(elise, eAxis, new DateTime(2008, 8, 1), ageEst: 18.0f, ageSd: 5.5f);
      var metaHighSdNoTrigger = AddMetadataFace(elise, eAxis, new DateTime(2023, 8, 1), ageEst: 1.0f, ageSd: 8.0f);
      var metaNormalAge = AddMetadataFace(elise, eAxis, new DateTime(2023, 8, 1), ageEst: 17.5f, ageSd: 2.5f);

      // General Rule B on adult (40yo looking 22 ± 4 -> diff=18 >= 12, z=4.5 >= 3.5).
      var metaAdultGeneralMismatch = AddMetadataFace(older, oAxis, new DateTime(2020, 1, 15), ageEst: 22.0f, ageSd: 4.0f);

      // User-confirmed faces with before_birth, after_death, and age_mismatch must stay Band == Sure while retaining AgeCheck.
      var userBeforeBirth = library.AddFace(library.AddItem(new DateTime(2005, 5, 1)), library.Toward(eAxis, 0.92));
      var userAfterDeath = library.AddFace(library.AddItem(new DateTime(2025, 6, 1)), library.Toward(eAxis, 0.92));
      var userAgeMismatch = library.AddFace(library.AddItem(new DateTime(2023, 12, 20)), library.Toward(eAxis, 0.92), faceAgeEst: 2.0f, faceAgeSd: 1.2f);

      // Non-plain surfaces & undated items must never trigger age checks.
      var printBeforeBirth = AddMetadataFace(elise, eAxis, new DateTime(2005, 1, 1), CaptureSurface.Print, ageEst: 20f, ageSd: 1.5f);
      var screenMismatch = AddMetadataFace(elise, eAxis, new DateTime(2023, 12, 20), CaptureSurface.Screen, ageEst: 2.0f, ageSd: 1.2f);
      var collageAfterDeath = AddMetadataFace(elise, eAxis, new DateTime(2025, 6, 1), CaptureSurface.Collage);
      var undatedFace = AddMetadataFace(elise, eAxis, null, ageEst: 2.0f, ageSd: 1.0f);

      // Year-only born/died handling (no false positives inside birth/death year; triggers outside +90d).
      var yearBornInSameYear = AddMetadataFace(yearBornOnly, ybAxis, new DateTime(2007, 2, 1));
      var yearBornBefore = AddMetadataFace(yearBornOnly, ybAxis, new DateTime(2006, 6, 1));
      var yearDiedInSameYear = AddMetadataFace(yearDiedOnly, ydAxis, new DateTime(2020, 11, 15));
      var yearDiedAfter = AddMetadataFace(yearDiedOnly, ydAxis, new DateTime(2021, 5, 1));

      var autos = new Dictionary<int, AutomaticFaceName>
      {
        [autoBeforeBirthWithTier2] = new AutomaticFaceName(elise, AutomaticNamingRule.ByNeighbours, 0.90f, 0.30f, 1),
        [autoToddlerMismatch] = new AutomaticFaceName(elise, AutomaticNamingRule.ByNeighbours, 0.90f, 0.30f, 1),
      };

      var session = library.Build(intents =>
      {
        foreach (var f in eliseRefs.Append(userBeforeBirth).Append(userAfterDeath).Append(userAgeMismatch))
        {
          intents.SetAnswer(f, FaceAnswer.Person, elise);
        }

        foreach (var f in olderRefs)
        {
          intents.SetAnswer(f, FaceAnswer.Person, older);
        }
      }, automaticNames: autos);

      var eliseFits = PersonFaceReview.FitOf(session, elise).ToDictionary(fit => fit.Face);
      Require(eliseFits[eliseRefs[0]].Band == FaceFitBand.Sure && !eliseFits[eliseRefs[0]].AgeCheck.IsFlagged,
          "In-lifetime reference face has no age flag and stays Sure.");

      Require(eliseFits[metaBeforeBirthNoTier2].Band == FaceFitBand.LookAgain
              && eliseFits[metaBeforeBirthNoTier2].AgeCheck.Kind == FaceAgeCheckKind.BeforeBirth
              && eliseFits[metaBeforeBirthNoTier2].AgeCheck.ExpectedAge < 0
              && eliseFits[metaBeforeBirthNoTier2].AgeCheck.EstimatedAge is null
              && eliseFits[metaBeforeBirthNoTier2].AgeCheck.EstimatedSd is null
              && eliseFits[metaBeforeBirthNoTier2].AgeCheck.ReliableTime,
          "Metadata face >90 days before birth moves to LookAgain with BeforeBirth and omitted Tier 2 estimate.");
      Require(eliseFits[autoBeforeBirthWithTier2].Band == FaceFitBand.LookAgain
              && eliseFits[autoBeforeBirthWithTier2].AgeCheck.Kind == FaceAgeCheckKind.BeforeBirth
              && eliseFits[autoBeforeBirthWithTier2].AgeCheck.EstimatedAge == 2.0f
              && eliseFits[autoBeforeBirthWithTier2].AgeCheck.EstimatedSd == 1.0f,
          "Automatic face >90 days before birth moves to LookAgain with BeforeBirth.");
      Require(eliseFits[metaBeforeBirthGrace].Band == FaceFitBand.Sure && !eliseFits[metaBeforeBirthGrace].AgeCheck.IsFlagged,
          "Photo within 90 days before birth stays unflagged.");

      Require(eliseFits[metaAfterDeathNoTier2].Band == FaceFitBand.LookAgain
              && eliseFits[metaAfterDeathNoTier2].AgeCheck.Kind == FaceAgeCheckKind.AfterDeath
              && eliseFits[metaAfterDeathNoTier2].AgeCheck.EstimatedAge is null
              && eliseFits[metaAfterDeathNoTier2].AgeCheck.EstimatedSd is null
              && eliseFits[metaAfterDeathNoTier2].AgeCheck.ReliableTime,
          "Metadata face >90 days after death moves to LookAgain with AfterDeath.");
      Require(eliseFits[metaAfterDeathGrace].Band == FaceFitBand.Sure && !eliseFits[metaAfterDeathGrace].AgeCheck.IsFlagged,
          "Photo within 90 days after death stays unflagged.");

      Require(eliseFits[autoToddlerMismatch].Band == FaceFitBand.LookAgain
              && eliseFits[autoToddlerMismatch].AgeCheck.Kind == FaceAgeCheckKind.AgeMismatch
              && eliseFits[autoToddlerMismatch].AgeCheck.EstimatedAge == 2.1f
              && eliseFits[autoToddlerMismatch].AgeCheck.EstimatedSd == 1.3f,
          "Automatic toddler mismatch on teenage/adult person moves to LookAgain with AgeMismatch.");
      Require(eliseFits[metaChildAdultGuard].Band == FaceFitBand.LookAgain
              && eliseFits[metaChildAdultGuard].AgeCheck.Kind == FaceAgeCheckKind.AgeMismatch,
          "Tight child/adult guard catches 13-year-old tagged on a toddler even when diff < 12 and z is 2.86.");
      Require(eliseFits[metaBabyAdultGuard].Band == FaceFitBand.LookAgain
              && eliseFits[metaBabyAdultGuard].AgeCheck.Kind == FaceAgeCheckKind.AgeMismatch,
          "Tight baby/adult guard catches 1-year-old baby tagged on an adult when z >= 2.5.");
      Require(eliseFits[metaHighSdNoTrigger].Band == FaceFitBand.Sure && !eliseFits[metaHighSdNoTrigger].AgeCheck.IsFlagged,
          "High-uncertainty Tier 2 age estimate does not falsely trigger AgeMismatch.");
      Require(eliseFits[metaNormalAge].Band == FaceFitBand.Sure && !eliseFits[metaNormalAge].AgeCheck.IsFlagged,
          "Consistent Tier 2 age stays unflagged in Sure.");

      var olderFits = PersonFaceReview.FitOf(session, older).ToDictionary(fit => fit.Face);
      Require(olderFits[metaAdultGeneralMismatch].Band == FaceFitBand.LookAgain
              && olderFits[metaAdultGeneralMismatch].AgeCheck.Kind == FaceAgeCheckKind.AgeMismatch,
          "General Rule B (diff >= 12, z >= 3.5) promotes adult age mismatch to LookAgain.");

      Require(eliseFits[userBeforeBirth].Band == FaceFitBand.Sure && eliseFits[userBeforeBirth].AgeCheck.Kind == FaceAgeCheckKind.BeforeBirth,
          "User-confirmed face before birth stays Sure while still carrying BeforeBirth metadata.");
      Require(eliseFits[userAfterDeath].Band == FaceFitBand.Sure && eliseFits[userAfterDeath].AgeCheck.Kind == FaceAgeCheckKind.AfterDeath,
          "User-confirmed face after death stays Sure while still carrying AfterDeath metadata.");
      Require(eliseFits[userAgeMismatch].Band == FaceFitBand.Sure && eliseFits[userAgeMismatch].AgeCheck.Kind == FaceAgeCheckKind.AgeMismatch,
          "User-confirmed face with Tier 2 mismatch stays Sure while still carrying AgeMismatch metadata.");

      Require(eliseFits[printBeforeBirth].Band == FaceFitBand.Sure && !eliseFits[printBeforeBirth].AgeCheck.IsFlagged,
          "Print-surface photo never triggers age check.");
      Require(eliseFits[screenMismatch].Band == FaceFitBand.Sure && !eliseFits[screenMismatch].AgeCheck.IsFlagged,
          "Screen-surface photo never triggers age check.");
      Require(eliseFits[collageAfterDeath].Band == FaceFitBand.Sure && !eliseFits[collageAfterDeath].AgeCheck.IsFlagged,
          "Collage-surface photo never triggers age check.");
      Require(eliseFits[undatedFace].Band == FaceFitBand.Sure && !eliseFits[undatedFace].AgeCheck.IsFlagged,
          "Undated photo never triggers age check.");

      var ybFits = PersonFaceReview.FitOf(session, yearBornOnly).ToDictionary(fit => fit.Face);
      Require(!ybFits[yearBornInSameYear].AgeCheck.IsFlagged && ybFits[yearBornInSameYear].Band == FaceFitBand.Sure,
          "Year-only birth date never falsely flags a photo taken earlier in that same year.");
      Require(ybFits[yearBornBefore].AgeCheck.Kind == FaceAgeCheckKind.BeforeBirth && ybFits[yearBornBefore].Band == FaceFitBand.LookAgain,
          "Year-only birth date flags a photo taken >90 days before Jan 1 of birth year.");

      var ydFits = PersonFaceReview.FitOf(session, yearDiedOnly).ToDictionary(fit => fit.Face);
      Require(!ydFits[yearDiedInSameYear].AgeCheck.IsFlagged && ydFits[yearDiedInSameYear].Band == FaceFitBand.Sure,
          "Year-only death date never falsely flags a photo taken inside the death year.");
      Require(ydFits[yearDiedAfter].AgeCheck.Kind == FaceAgeCheckKind.AfterDeath
              && ydFits[yearDiedAfter].AgeCheck.ExpectedAge is null
              && ydFits[yearDiedAfter].Band == FaceFitBand.LookAgain,
          "Year-only death date without birth date flags photo >90 days after Dec 31 with null ExpectedAge.");

      Require(PersonFaceReview.BandOf(FaceOwnerSource.Metadata, 0.90f, false, hasAgeConflict: true) == FaceFitBand.LookAgain
              && PersonFaceReview.BandOf(FaceOwnerSource.Automatic, 0.90f, false, hasAgeConflict: true) == FaceFitBand.LookAgain
              && PersonFaceReview.BandOf(FaceOwnerSource.User, 0.90f, false, hasAgeConflict: true) == FaceFitBand.Sure,
          "BandOf overload promotes unconfirmed age conflicts to LookAgain while keeping User answers Sure.");
    }

    // 2. Unreliable capture time (ReliableCaptureTime == false) never triggers age checks.
    {
      var axis = PeopleTestLibrary.Mix((1, 1.0));
      var quantized = new sbyte[FaceEmbeddingMatrix.Dimensions];
      FaceEmbeddingMatrix.Quantize(axis, quantized);
      var faces = new FaceLearningFaces(
          new FaceEmbeddingMatrix(quantized),
          item: [0],
          px: [120],
          score: [0.95f],
          sharpness: [200f],
          yaw: [0.05f],
          boxes: [0.5f, 0.5f, 0.1f, 0.1f],
          ageEst: [2.0f],
          ageSd: [1.0f],
          isTier2Age: [true]);
      var items = new[] { new FaceLearningItem(new DateTime(2000, 1, 1), ReliableCaptureTime: false) };
      var persons = new[] { new LearningPerson(true, Born: LifeDate.Parse("2007-08-01")) };
      var names = new[] { new FaceItemNames(Regions: [new MetadataFaceRegion(0, 0.5f, 0.5f, 0.1f, 0.1f)]) };
      var session = new FaceLearningSession(
          faces,
          PeopleTestLibrary.ExactNeighbours(faces, 1),
          items,
          persons,
          names,
          new FaceIntentState(1),
          FaceCalibrationResult.FromLink(0.40f));
      var fit = PersonFaceReview.FitOf(session, 0).Single();
      Require(!fit.AgeCheck.IsFlagged && fit.Band == FaceFitBand.Sure,
          "Unreliable capture time must never trigger age checks or push a face to LookAgain.");
    }

    // 3. Pet/animal learning sets never trigger age checks even with life dates.
    {
      var axis = PeopleTestLibrary.Mix((1, 1.0));
      var quantized = new sbyte[FaceEmbeddingMatrix.Dimensions];
      FaceEmbeddingMatrix.Quantize(axis, quantized);
      var faces = new FaceLearningFaces(
          new FaceEmbeddingMatrix(quantized),
          item: [0],
          px: [120],
          score: [0.95f],
          sharpness: [200f],
          yaw: [0.05f],
          boxes: [0.5f, 0.5f, 0.1f, 0.1f],
          set: [(byte)FaceSetKind.Cat]);
      var items = new[] { new FaceLearningItem(new DateTime(2015, 1, 1), ReliableCaptureTime: true) };
      var persons = new[] { new LearningPerson(true, Born: LifeDate.Parse("2020-01-01"), Pet: true, Species: FaceSetKind.Cat) };
      var names = new[] { new FaceItemNames(Regions: [new MetadataFaceRegion(0, 0.5f, 0.5f, 0.1f, 0.1f)]) };
      var session = new FaceLearningSession(
          faces,
          PeopleTestLibrary.ExactNeighbours(faces, 1),
          items,
          persons,
          names,
          new FaceIntentState(1),
          FaceCalibrationResult.FromLink(0.40f));
      var fit = PersonFaceReview.FitOf(session, 0).Single();
      Require(!fit.AgeCheck.IsFlagged && !PersonFaceReview.AgeCheckOf(session, 0, 0).IsFlagged,
          "Pet/animal sets must never trigger human age checks.");
    }
  }

  private static void PeopleQueriesExposeBornDiedAndAgeCheckPayloadsAndSorting()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(409);
    var elise = library.Person("Elise");
    var other = library.Person("Other");
    var undated = library.Person("Plain");

    library.Run("people.update", new { born = "2007-08-01", died = "2024-06-15" }, new[] { elise }, surface: "person_page");

    sbyte[] Blend(string primary, double pWeight, string secondary, double sWeight, string noiseName, double nWeight)
    {
      var a = faces.Face(primary, 0);
      var b = faces.Face(secondary, 0);
      var n = faces.Face(noiseName, 0);
      var acc = new float[a.Length];
      var norm = 0.0;
      for (var d = 0; d < acc.Length; d++)
      {
        acc[d] = (float)((a[d] * pWeight) + (b[d] * sWeight) + (n[d] * nWeight));
        norm += acc[d] * acc[d];
      }

      var scale = norm > 0 ? 127.0 / Math.Sqrt(norm) : 0.0;
      var q = new sbyte[acc.Length];
      for (var d = 0; d < acc.Length; d++)
      {
        q[d] = (sbyte)Math.Clamp(Math.Round(acc[d] * scale), -127, 127);
      }

      return q;
    }

    var items = new List<string>();
    var eliseRefs = new List<string>();
    var otherRefs = new List<string>();
    for (var i = 0; i < 6; i++)
    {
      var eItem = library.AddItem($"elise_ref_{i}", $"2018-0{i + 1}-15T10:00:00");
      items.Add(eItem);
      eliseRefs.Add(library.AddFace(eItem, faces.Face("elise", noise: 0.01 + (i * 0.005)), x: 0.4));

      var oItem = library.AddItem($"other_ref_{i}", $"2018-0{i + 1}-16T10:00:00");
      items.Add(oItem);
      otherRefs.Add(library.AddFace(oItem, faces.Face("other", noise: 0.01 + (i * 0.005)), x: 0.4));
    }

    var plainItem = library.AddItem("plain_ref", "2019-06-01T10:00:00");
    items.Add(plainItem);
    var plainFace = library.AddFace(plainItem, faces.Face("plain", noise: 0.01), x: 0.5);

    var beforeBirthItem = library.AddItem("elise_before_birth", "2006-05-01T10:00:00");
    var afterDeathItem = library.AddItem("elise_after_death", "2025-02-01T10:00:00");
    var otherConflictItem = library.AddItem("elise_other_conflict", "2019-03-01T10:00:00");
    var ageMismatchItem = library.AddItem("elise_age_mismatch", "2023-12-20T10:00:00");
    var weakLowItem = library.AddItem("elise_weak_low", "2019-03-02T10:00:00");
    var userMismatchItem = library.AddItem("elise_user_mismatch", "2023-12-21T10:00:00");
    var unreliableTimeItem = library.AddItem("elise_unreliable_time", "2005-01-01T10:00:00");
    items.AddRange([beforeBirthItem, afterDeathItem, otherConflictItem, ageMismatchItem, weakLowItem, userMismatchItem, unreliableTimeItem]);

    // Camera EXIF makes capture time reliable (unlike bare file timestamps such as unreliableTimeItem).
    foreach (var reliableItem in new[] { beforeBirthItem, afterDeathItem, otherConflictItem, ageMismatchItem, weakLowItem, userMismatchItem })
    {
      library.Execute(
          "UPDATE minnex_items SET camera_make = 'Apple', camera_model = 'iPhone' WHERE id = $id;",
          ("$id", reliableItem));
    }

    var beforeBirthFace = library.AddFace(beforeBirthItem, faces.Face("elise", noise: 0.02), x: 0.4);
    var afterDeathFace = library.AddFace(afterDeathItem, faces.Face("elise", noise: 0.02), x: 0.4);
    var otherConflictFace = library.AddFace(otherConflictItem, Blend("other", 0.85, "elise", 0.20, "n1", 0.45), x: 0.4);
    var ageMismatchFace = library.AddFace(ageMismatchItem, faces.Face("elise", noise: 0.02), x: 0.4);
    var weakLowFace = library.AddFace(weakLowItem, Blend("elise", 0.15, "s1", 0.98, "n2", 0.10), x: 0.4);
    var userMismatchFace = library.AddFace(userMismatchItem, faces.Face("elise", noise: 0.02), x: 0.4);
    var unreliableTimeFace = library.AddFace(unreliableTimeItem, faces.Face("elise", noise: 0.02), x: 0.4);

    // Seed Tier 2 continuous age attributes on the two age-mismatch faces (and leave beforeBirth/afterDeath without Tier 2).
    foreach (var (faceId, est, sd) in new[] { (ageMismatchFace, 2.1, 1.3), (userMismatchFace, 2.0, 1.2) })
    {
      library.Execute(
          """
          INSERT INTO face_attributes (face_id, model, expression, expression_p, age, age_p, age_est, age_sd, eyewear, eyewear_p, read_at)
          VALUES ($face, 'minnex-face-age-v1', 'neutral', 0.9, 'child', 0.9, $est, $sd, 'none', 0.95, '2026-09-29T10:00:00.000Z');
          """,
          ("$face", faceId),
          ("$est", est),
          ("$sd", sd));
    }

    library.Run("faces.assign", new { personId = elise }, eliseRefs.Append(userMismatchFace).ToArray());
    library.Run("faces.assign", new { personId = other }, otherRefs.ToArray());
    library.Run("faces.assign", new { personId = undated }, new[] { plainFace });
    foreach (var autoFace in new[] { weakLowFace, ageMismatchFace, otherConflictFace, afterDeathFace, beforeBirthFace, unreliableTimeFace })
    {
      library.Execute(
          """
          INSERT INTO face_automatic_names (face_id, person_id, rule, likeness, margin, model, pass, created_at)
          VALUES ($face, $person, 'a', 0.80, 0.25, 'arcface-r100', 1, '2026-01-01T00:00:00.000Z');
          """,
          ("$face", autoFace),
          ("$person", elise));
    }

    library.Sweep(items.ToArray());
    var queries = library.Queries;

    // 1. Person cards expose both "born" and "died" when set, and omit them when unset.
    var cards = queries.Cards([elise, undated])["people"]!.AsArray();
    var eliseCard = cards.Single(card => card!["id"]!.GetValue<string>() == elise)!.AsObject();
    var plainCard = cards.Single(card => card!["id"]!.GetValue<string>() == undated)!.AsObject();
    Require(eliseCard["born"]?.GetValue<string>() == "2007-08-01" && eliseCard["died"]?.GetValue<string>() == "2024-06-15",
        $"Person card must expose born and died when non-empty ({eliseCard.ToJsonString()}).");
    Require(!plainCard.ContainsKey("born") && !plainCard.ContainsKey("died"),
        $"Person card omits born/died when unset ({plainCard.ToJsonString()}).");

    // 2. Photo face owner exposes both "born" and "died" when set, and omits when unset.
    var eliseOwner = queries.FacesOfItem(items[0])!["faces"]!.AsArray().Single()!["owner"]!.AsObject();
    var plainOwner = queries.FacesOfItem(plainItem)!["faces"]!.AsArray().Single()!["owner"]!.AsObject();
    Require(eliseOwner["born"]?.GetValue<string>() == "2007-08-01" && eliseOwner["died"]?.GetValue<string>() == "2024-06-15",
        $"Photo face owner must expose born and died when non-empty ({eliseOwner.ToJsonString()}).");
    Require(!plainOwner.ContainsKey("born") && !plainOwner.ContainsKey("died"),
        $"Photo face owner omits born/died when unset ({plainOwner.ToJsonString()}).");

    // 3. Person Faces "look" band surfaces age conflicts and OtherPerson conflicts ahead of low-likeness faces,
    //    excludes unreliable-timestamp items, and serializes exact "ageCheck" payloads in both Faces() and FacesByBand().
    var lookTiles = queries.Faces(elise, "look", 0, 20)!["tiles"]!.AsArray();
    var byBand = queries.FacesByBand(elise, [("look", 20), ("auto", 20), ("sure", 20)])!;
    var byBandLook = byBand["lists"]!["look"]!["tiles"]!.AsArray();
    var lookIds = lookTiles.Select(tile => tile!["faceId"]!.GetValue<string>()).ToArray();
    var byBandLookIds = byBandLook.Select(tile => tile!["faceId"]!.GetValue<string>()).ToArray();
    Require(lookIds.SequenceEqual(byBandLookIds), "Faces('look') and FacesByBand('look') must return the exact same order.");
    Require(lookIds.Length == 5, $"Expected 5 tiles in Worth checking, got {lookIds.Length} ({string.Join(", ", lookIds)}).");
    Require(!lookIds.Contains(unreliableTimeFace), "Unreliable-timestamp photo must not be pushed into Worth checking.");
    var autoTiles = byBand["lists"]!["auto"]!["tiles"]!.AsArray();
    var unreliableTile = autoTiles.Single(tile => tile!["faceId"]!.GetValue<string>() == unreliableTimeFace)!.AsObject();
    Require(!unreliableTile.ContainsKey("ageCheck"), "Unreliable-timestamp tile stays in auto without ageCheck.");
    Require(lookIds[^1] == weakLowFace, $"Weak low-likeness face without conflict must sort after clear conflicts; got [{string.Join(", ", lookIds)}].");
    Require(lookIds[0] is var first && (first == beforeBirthFace || first == afterDeathFace)
            && (lookIds[1] == beforeBirthFace || lookIds[1] == afterDeathFace)
            && lookIds[2] == otherConflictFace
            && lookIds[3] == ageMismatchFace,
        $"Expected [beforeBirth/afterDeath, otherConflict, ageMismatch, weakLow]; got [{string.Join(", ", lookIds)}].");

    var beforeTile = lookTiles.Single(tile => tile!["faceId"]!.GetValue<string>() == beforeBirthFace)!.AsObject();
    var beforeCheck = beforeTile["ageCheck"]!.AsObject();
    Require(beforeCheck["reason"]!.GetValue<string>() == "before_birth"
            && beforeCheck["expectedAge"]!.GetValue<double>() < 0
            && !beforeCheck.ContainsKey("estimatedAge")
            && !beforeCheck.ContainsKey("estimatedSd")
            && beforeCheck["reliableTime"]!.GetValue<bool>(),
        $"before_birth tile ageCheck payload mismatch: {beforeCheck.ToJsonString()}");

    var afterTile = lookTiles.Single(tile => tile!["faceId"]!.GetValue<string>() == afterDeathFace)!.AsObject();
    var afterCheck = afterTile["ageCheck"]!.AsObject();
    Require(afterCheck["reason"]!.GetValue<string>() == "after_death"
            && !afterCheck.ContainsKey("estimatedAge")
            && !afterCheck.ContainsKey("estimatedSd")
            && afterCheck["reliableTime"]!.GetValue<bool>(),
        $"after_death tile ageCheck payload mismatch: {afterCheck.ToJsonString()}");

    var mismatchTile = lookTiles.Single(tile => tile!["faceId"]!.GetValue<string>() == ageMismatchFace)!.AsObject();
    var mismatchCheck = mismatchTile["ageCheck"]!.AsObject();
    Require(mismatchCheck["reason"]!.GetValue<string>() == "age_mismatch"
            && Math.Abs(mismatchCheck["expectedAge"]!.GetValue<double>() - 16.3) < 0.2
            && Math.Abs(mismatchCheck["estimatedAge"]!.GetValue<double>() - 2.1) < 0.05
            && Math.Abs(mismatchCheck["estimatedSd"]!.GetValue<double>() - 1.3) < 0.05
            && mismatchCheck["reliableTime"]!.GetValue<bool>(),
        $"age_mismatch tile ageCheck payload mismatch: {mismatchCheck.ToJsonString()}");

    var weakTile = lookTiles.Single(tile => tile!["faceId"]!.GetValue<string>() == weakLowFace)!.AsObject();
    Require(!weakTile.ContainsKey("ageCheck"), "Unflagged low-likeness tile must not include ageCheck.");

    // 4. User-confirmed age-mismatch face stays in "sure" band while still carrying "ageCheck" metadata.
    var sureTiles = byBand["lists"]!["sure"]!["tiles"]!.AsArray();
    var userTile = sureTiles.Single(tile => tile!["faceId"]!.GetValue<string>() == userMismatchFace)!.AsObject();
    Require(userTile["band"]!.GetValue<string>() == "sure"
            && userTile["ageCheck"]?["reason"]?.GetValue<string>() == "age_mismatch",
        $"User-confirmed age-mismatch face must remain in sure with ageCheck attached ({userTile.ToJsonString()}).");
  }
}
