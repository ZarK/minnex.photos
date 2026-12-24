using System.Globalization;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.People;
using static Minnex.Photos.Sidecar.PlaceLevels;

/// <summary>
/// The people queries that answer from what the engine keeps: person cards, a person without their statistics, the
/// Faces tab in one read, the "Who is this?" sheet a page at a time, select alike, the people map, household
/// suggestions with their home, circles, the places people go and the set-aside sheet.
/// </summary>
internal static partial class PeopleQueryTests
{
  public static void Run()
  {
    CardsNameAndPicturePersonsFromMemory();
    FacesOfEveryBandInOneReadEqualBandByBand();
    AGroupSheetComesAPageAtATime();
    AGroupClearlySomeoneIsAskedAboutAsThemOnly();
    FacesOfAGroupInPhotosTaggedWithThemAreOfferedAsThem();
    AGroupWhoseOwnerIsNamedInEveryPhotoSaysSoAndListsThosePhotos();
    AGroupClearlyAHiddenPersonDoesNotSayItIsThem();
    WhoIsThisReadsAgainOnlyTheCardsThatChanged();
    WhoIsThisReadsOnlyTheGroupsItShows();
    LikenessToASelectionIsTheMeanLikeness();
    WhereaboutsListOnlyPeopleWithAPlace();
    CirclesAndPlacesPeopleGoAreKeptUntilTheyChange();
    CirclesFollowTheUsersOwnChangesAtOnce();
    AnswersKeptAreWorkedOutOneAtATime();
    SetAsidePagesFollowOneOrder();
    TheSetAsideSheetReadsAPageAsLargeAsAnyPeopleRead();
    AReadDoesNotWaitLongForAnswersAndTheWorkerWarms();
    TripsFollowPhotosWaitingForTheirAssessment();
    ACropOfALargeFaceIsDecodedSmallerAndLooksTheSame();
    PetQueries();
    APersonNamedInAFileCountsAsThePeopleRouteDoes();
    APersonsPlacesCountShownPlacesAndOmitHiddenOrUncheckedPhotos();
    APersonsPlacesAreCappedAtTenOrderedByCountThenName();
    SuggestionsIncludeRunnerUpLooksLikeWhenCloseAndNotHiddenOrRejected();
    PortraitsAndReviewPreferThumbnailedPhotosAndRefreshWhenThumbnailsArrive();
    ReadCropSourceFallsBackToMediumThumbnailAndThumbnailQueryUsesCoveringIndex();
    PersonStatisticsPlacesIncludePlaceIdAndSuggestionsIncludeLikenessAndHighConfidence();
    SuggestionsMaterializesAllTilesPastMaxSuggestionTiles();
    WorthCheckingSortsConflictsAndWeakestFacesFirst();
    Console.WriteLine("People query tests passed.");
  }

  /// <summary>
  /// A person an XMP region names over a face owns the face and counts the photo on the People page and on their page
  /// alike, shown and hidden; as a candidate of a face like theirs they score their likeness and no more.
  /// </summary>
  private static void APersonNamedInAFileCountsAsThePeopleRouteDoes()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(167);
    var named = library.AddItem("nora", "2020-05-01T10:00:00");
    var face = library.AddFace(named, faces.Face("nora", 0.01), x: 0.5, y: 0.4, w: 0.2, h: 0.25);
    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", named));
      EmbeddedPersonNames.Replace(command, revision, new[] { new EmbeddedPersonName("Nora Vik", EmbeddedPersonNames.FileSource, new FaceBox(0.5, 0.4, 0.2, 0.25)) });
    }

    var other = library.AddItem("other", "2024-05-01T10:00:00");
    var unnamed = library.AddFace(other, faces.Face("nora-like", 0.01));
    library.Sweep(named, other);
    var nora = library.Scalar<string>("SELECT id FROM persons WHERE name = 'Nora Vik';");
    Require(library.Scalar<string?>("SELECT owner_person_id FROM face_people WHERE face_id = $id;", ("$id", face)) == nora, "Nora Vik owns the face her region lies on.");
    int Listed(string? group) => library.Queries.List(null, false, false, 0, 10, group)["people"]!.AsArray().Single(person => person!["id"]!.GetValue<string>() == nora)!["photoCount"]!.GetValue<int>();
    int Page() => library.Queries.Get(nora)!["statistics"]!["photoCount"]!.GetValue<int>();
    Require(Listed(null) == 1 && Page() == 1, $"The People page and her page count one photo ({Listed(null)}, {Page()}).");
    var candidate = library.Queries.Candidates([unnamed], null, null, photoFace: false)["candidates"]!.AsArray().Single(entry => entry!["personId"]!.GetValue<string>() == nora)!;
    Require(Math.Abs(candidate["score"]!.GetValue<double>() - candidate["likeness"]!.GetValue<double>()) < 0.002, $"A person scores their likeness and no more ({candidate.ToJsonString()}).");
    library.Run("setPersonHidden", new { hidden = true }, new[] { nora }, surface: "people_page");
    library.People.RunPending();
    Require(Listed("hidden") == Page(), $"Hidden, the list and her page give one count ({Listed("hidden")}, {Page()}).");
  }

  /// <summary>
  /// A large face cropped small is cut from the tier decoded at a fraction of its size: the crop has the size asked
  /// for and the pixels of a crop cut from the whole tier.
  /// </summary>
  private static void ACropOfALargeFaceIsDecodedSmallerAndLooksTheSame()
  {
    var folder = Path.Combine(Path.GetTempPath(), "minnex.photos", "crop-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try
    {
      var tier = Path.Combine(folder, "large.jpg");
      using (var xy = NetVips.Image.Xyz(1024, 768))
      using (var red = xy[0] * 0.24)
      using (var green = xy[1] * 0.32)
      using (var blue = (xy[0] + xy[1]) * 0.1)
      using (var joined = red.Bandjoin(green, blue))
      using (var picture = joined.Cast(NetVips.Enums.BandFormat.Uchar))
      {
        picture.Jpegsave(tier, q: 95);
      }

      var big = new FaceBox(0.5, 0.5, 0.5, 0.6);
      using (var opened = PeopleEndpoints.OpenForCrop(tier, big, 96))
      {
        Require(opened.Width == 128 && opened.Height == 96, $"A crop of a large face is cut from the tier decoded at an eighth of its size ({opened.Width} × {opened.Height}).");
      }

      using var small = NetVips.Image.NewFromBuffer(PeopleEndpoints.CropPicture(tier, big, 96, 0));
      Require(small.Width == 96 && small.Height == 96, $"A crop has the size asked for ({small.Width} × {small.Height}).");
      using var whole = NetVips.Image.NewFromFile(tier);
      var side = Math.Min((int)Math.Round(Math.Max(big.Width * whole.Width, big.Height * whole.Height) * PeopleEndpoints.CropSideOverFace), Math.Min(whole.Width, whole.Height));
      using var cut = whole.Crop(Math.Clamp((int)Math.Round((big.CenterX * whole.Width) - (side / 2.0)), 0, whole.Width - side), Math.Clamp((int)Math.Round((big.CenterY * whole.Height) - (side / 2.0)), 0, whole.Height - side), side, side);
      using var expected = cut.Resize(96 / (double)side, kernel: NetVips.Enums.Kernel.Lanczos3);
      using var difference = (small - expected).Abs();
      Require(difference.Avg() < 4, $"A crop decoded smaller looks as one cut from the whole tier (mean difference {difference.Avg():F1}).");
      using var tiny = NetVips.Image.NewFromBuffer(PeopleEndpoints.CropPicture(tier, new FaceBox(0.3, 0.3, 0.05, 0.06), 96, 1));
      Require(tiny.Width == 96 && tiny.Height == 96, "A small face is cropped at the size asked for too.");
    }
    finally
    {
      Directory.Delete(folder, recursive: true);
    }
  }

  /// <summary>
  /// The trips list kept by the trips queries is made again when the check of a photo of a trip changes: a result the settings
  /// keep out takes the photo out of the trip's count at once, and a check that is to run again brings it back, as the Library
  /// shows it.
  /// </summary>
  private static void TripsFollowPhotosWaitingForTheirAssessment()
  {
    using var library = new FaceTestLibrary();
    var items = Enumerable.Range(0, 3).Select(index => library.AddItem($"t{index}", $"2015-07-0{index + 1}T12:00:00")).ToList();
    library.Execute(
        """
        INSERT INTO trips (id, title, first_day, last_day, days, photo_days, home_latitude, home_longitude, home_from_record, path, path_m, farthest_m,
                           farthest_latitude, farthest_longitude, countries, places, people, workout_ids, item_count, updated_at)
        VALUES ('trip_a', 'Bergen', '2015-07-01', '2015-07-03', 3, 3, 59.9, 10.7, 0, x'', 0, 300000, 60.4, 5.3, '[]', '[]', '[]', '[]', 3, '2026-09-29T10:00:00.000Z');
        """);
    foreach (var item in items)
    {
      library.Execute("INSERT INTO trip_items (minnex_item_id, trip_id) VALUES ($id, 'trip_a');", ("$id", item));
      library.Execute(
          """
          INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at)
          VALUES ($id, 1, NULL, 'policy', 'no_faces', 'read', 'not_sensitive', 0, '2026-09-29T10:00:00.000Z');
          """,
          ("$id", item));
    }

    var stories = new Minnex.Photos.Sidecar.Stories.StoryQueries(library.Path);
    int Count() => stories.Trips()["trips"]!.AsArray().Single()!["itemCount"]!.GetValue<int>();
    Require(Count() == 3, "A trip counts the photos that show.");
    library.Execute("INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c', '2026-09-29T10:00:00.000Z');");
    library.Execute("UPDATE item_sensitivity SET state = 'blurred', out_of_sight = 1 WHERE minnex_item_id = $id;", ("$id", items[0]));
    Require(Count() == 2, "A photo of a trip the settings keep out after its check leaves the trip's count at once.");
    library.Execute("UPDATE item_sensitivity SET assessed = 0, not_assessed_reason = 'waiting_for_fast_path', state = NULL, out_of_sight = 0 WHERE minnex_item_id = $id;", ("$id", items[0]));
    Require(Count() == 3, "A photo of a trip waiting for its check again is counted again at once, as the Library shows it.");
  }

  private static void AReadDoesNotWaitLongForAnswersAndTheWorkerWarms()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(37);
    var anna = library.Person("Anna");
    var item = library.AddItem("w0", "2016-01-01T10:00:00");
    var face = library.AddFace(item, faces.Face("anna"));
    library.Sweep(item);
    var people = library.People;
    var warmed = 0;
    people.Warming = () => warmed++;
    people.RunPending();
    var before = people.Read(generation => generation.Version);

    // A long read holds the state while an answer is written: the next read sees the state as it is, at once.
    using var holding = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    var reader = Task.Run(() => people.Read(_ =>
    {
      holding.Set();
      release.Wait();
      return 0;
    }));
    holding.Wait();
    library.Run("faces.assign", new { personId = anna }, new[] { face });
    var during = Task.Run(() => people.Read(generation => generation.Version)).WaitAsync(TestWait.Limit).GetAwaiter().GetResult();
    Require(during == before, "A read beside a long read does not wait for the answer to be applied.");
    release.Set();
    reader.Wait();
    Require(people.Read(generation => generation.Version) > before, "The answer is applied by the next read that can.");
    var warmedBefore = warmed;
    Thread.Sleep(600);
    people.RunPending();
    Require(warmed == warmedBefore + 1, "After the state changed, the worker works out ahead what the queries keep.");
    people.RunPending();
    Require(warmed == warmedBefore + 1, "Without a change the worker does not work it out again.");
  }

  private static void Require(bool condition, string message) => FaceStageTests.Require(condition, message);

  private static void CardsNameAndPicturePersonsFromMemory()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(31);
    var anna = library.Person("Anna Berg");
    var otherAnna = library.Person("Anna Lie");
    var ben = library.Person("Ben");
    var items = new List<string>();
    for (var index = 0; index < 3; index++)
    {
      var item = library.AddItem($"c{index}", $"2020-0{index + 1}-05T10:00:00");
      items.Add(item);
      library.Run("faces.assign", new { personId = anna }, new[] { library.AddFace(item, faces.Face("anna"), x: 0.3) });
      library.Run("faces.assign", new { personId = ben }, new[] { library.AddFace(item, faces.Face("ben"), x: 0.7) });
    }

    library.Run("people.setMe", null, new[] { ben }, surface: "person_page");
    var merged = library.Person("Benny");
    library.Run("people.merge", new { intoPersonId = ben }, new[] { merged }, surface: "person_page");
    library.Sweep(items.ToArray());
    var queries = library.Queries;
    var cards = queries.Cards(new[] { anna, merged, "person_unknown", anna, otherAnna })["people"]!.AsArray();
    Require(cards.Count == 3, "Each person asked for has one card; an unknown id has none.");
    var annaCard = cards.Single(card => card!["id"]!.GetValue<string>() == anna)!;
    var full = queries.Get(anna)!;
    Require(annaCard["name"]!.GetValue<string>() == "Anna Berg" && annaCard["shortName"]!.GetValue<string>() == full["shortName"]!.GetValue<string>() && annaCard["shortName"]!.GetValue<string>() == "Anna Berg", "A card names the person as the People page does: the full name when another shares the first.");
    Require(annaCard["portrait"]!["faceId"]!.GetValue<string>() == full["portrait"]!["faceId"]!.GetValue<string>(), "A card's portrait is the person's portrait.");
    Require(!annaCard["isMe"]!.GetValue<bool>() && !annaCard["hidden"]!.GetValue<bool>(), "A card says whether the person is you or hidden.");
    var benCard = cards.Single(card => card!["resolvedFrom"]?.GetValue<string>() == merged)!;
    Require(benCard["id"]!.GetValue<string>() == ben && benCard["isMe"]!.GetValue<bool>(), "A person merged into another answers with the person they went into.");
    Require(annaCard.AsObject().Select(entry => entry.Key).Order(StringComparer.Ordinal).SequenceEqual(new[] { "hidden", "id", "isMe", "name", "portrait", "shortName" }), "A card holds only what names and pictures a person.");

    library.Run("homes.add", new { kind = "home", label = "Berg", location = new { lat = 60.1, lon = 10.2 } }, new[] { anna }, surface: "person_page");
    var core = queries.Get(anna, core: true)!;
    Require(core["statistics"] is null && core["faceCounts"] is null && core["familySuggestions"] is null, "A person's core leaves out what is worked out over their photos and faces.");
    Require(core["name"]!.GetValue<string>() == "Anna Berg" && core["homes"]!.AsArray().Count == 1 && core["portrait"] is not null, "A person's core names them and keeps their homes and portrait.");
    var counts = queries.Get(anna)!["faceCounts"]!;
    Require(counts["faceTiles"]!.GetValue<int>() == queries.Faces(anna, null, 0, 100)!["page"]!["total"]!.GetValue<int>(), "The person page counts the tiles its Faces tab shows.");
  }

  private static void FacesOfEveryBandInOneReadEqualBandByBand()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(32);
    var anna = library.Person("Anna");
    var items = new List<string>();
    var annaFaces = new List<string>();
    for (var index = 0; index < 7; index++)
    {
      var item = library.AddItem($"f{index}", $"2019-0{index + 1}-0{index + 1}T10:00:00");
      items.Add(item);
      annaFaces.Add(library.AddFace(item, faces.Face(index < 5 ? "anna" : "carl", noise: 0.02 + (index * 0.01)), x: 0.4));
    }

    library.Run("faces.assign", new { personId = anna }, annaFaces.ToArray());
    library.Sweep(items.ToArray());
    var queries = library.Queries;
    var asked = new[] { ("look", 2), ("maybe", 2), ("auto", 2), ("sure", 2) };
    var all = queries.FacesByBand(anna, asked)!;
    var total = 0;
    foreach (var (band, first) in asked)
    {
      var one = queries.Faces(anna, band, 0, first)!;
      var list = all["lists"]![band]!;
      Require(list["total"]!.GetValue<int>() == one["page"]!["total"]!.GetValue<int>(), $"One read counts band {band} as reading it alone does.");
      Require(list["tiles"]!.ToJsonString() == one["tiles"]!.ToJsonString(), $"One read gives the first tiles of band {band} as reading it alone does.");
      Require(list["tiles"]!.AsArray().Count == Math.Min(first, list["total"]!.GetValue<int>()), $"One read gives at most the first tiles asked for of band {band}.");
      total += list["total"]!.GetValue<int>();
    }

    Require(all["bands"]!.ToJsonString() == queries.Faces(anna, null, 0, 1)!["bands"]!.ToJsonString() && total == 7, "One read counts every band.");
    var second = queries.Faces(anna, "sure", 2, 2)!["tiles"]!.AsArray().Select(tile => tile!["faceId"]!.GetValue<string>());
    var whole = queries.Faces(anna, "sure", 0, 10)!["tiles"]!.AsArray().Select(tile => tile!["faceId"]!.GetValue<string>()).Skip(2).Take(2);
    Require(second.SequenceEqual(whole), "A later page of a band follows the first.");

    // Settled bands run strongest-first; Look again runs weakest / most-likely-wrong first; unfiltered keeps doubt order.
    Require(asked.Any(entry => all["lists"]![entry.Item1]!["total"]!.GetValue<int>() >= 2), "A band holds two faces or more, so its order is tested.");
    foreach (var (band, _) in asked)
    {
      var likeness = queries.Faces(anna, band, 0, 10)!["tiles"]!.AsArray().Select(tile => tile!["likeness"]!.GetValue<double>()).ToArray();
      if (band == "look")
      {
        Require(likeness.SequenceEqual(likeness.OrderBy(value => value)), "Band look goes from the weakest match up.");
      }
      else
      {
        Require(likeness.SequenceEqual(likeness.OrderByDescending(value => value)), $"Band {band} goes from the strongest match down.");
      }

      var first = queries.Faces(anna, band, 0, 1)!["tiles"]!.AsArray().Select(tile => tile!["faceId"]!.GetValue<string>());
      Require(first.SequenceEqual(queries.Faces(anna, band, 0, 10)!["tiles"]!.AsArray().Take(1).Select(tile => tile!["faceId"]!.GetValue<string>())), $"A page of band {band} starts at its first ranked face.");
    }

    var everyBand = queries.Faces(anna, null, 0, 10)!["tiles"]!.AsArray().Select(tile => tile!["band"]!.GetValue<string>()).ToArray();
    var bandRank = new[] { "look", "maybe", "auto", "sure" };
    Require(everyBand.SequenceEqual(everyBand.OrderBy(band => Array.IndexOf(bandRank, band))), "The read of every face keeps the doubt order: Look again first, Sure last.");
  }

  /// <summary>
  /// Worth checking (<c>band == "look"</c>) puts the most likely mistakes on row 1: faces that match another person
  /// more strongly ordered by largest conflict margin first, followed by uncontested faces ordered by lowest likeness
  /// ascending, in both <c>Faces</c> and <c>FacesByBand</c>, while settled bands stay strongest-first.
  /// </summary>
  private static void WorthCheckingSortsConflictsAndWeakestFacesFirst()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(311);
    var anna = library.Person("Anna");
    var gerhard = library.Person("Gerhard");
    var items = new List<string>();
    var annaRefs = new List<string>();
    var gerhardRefs = new List<string>();
    for (var i = 0; i < 8; i++)
    {
      var aItem = library.AddItem($"a{i}", $"2020-01-{10 + i:D2}T10:00:00");
      items.Add(aItem);
      annaRefs.Add(library.AddFace(aItem, faces.Face("anna", noise: 0.01 + (i * 0.005)), x: 0.4));

      var gItem = library.AddItem($"g{i}", $"2020-02-{10 + i:D2}T10:00:00");
      items.Add(gItem);
      gerhardRefs.Add(library.AddFace(gItem, faces.Face("gerhard", noise: 0.01 + (i * 0.005)), x: 0.4));
    }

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

    // Four faces misassigned to Anna:
    // 1. strongConflict: looks strongly like Gerhard (~0.80 vs ~0.20 Anna)
    // 2. mildConflict: looks somewhat more like Gerhard (~0.62 vs ~0.35 Anna)
    // 3. strangerWeak: no conflict, very low likeness to Anna (~0.10)
    // 4. borderlineWeak: no conflict, higher weak likeness to Anna (~0.34)
    var strongConflictItem = library.AddItem("sc", "2021-01-01T10:00:00");
    var mildConflictItem = library.AddItem("mc", "2021-01-02T10:00:00");
    var strangerWeakItem = library.AddItem("sw", "2021-01-03T10:00:00");
    var borderlineWeakItem = library.AddItem("bw", "2021-01-04T10:00:00");
    items.AddRange([strongConflictItem, mildConflictItem, strangerWeakItem, borderlineWeakItem]);

    var strongConflict = library.AddFace(strongConflictItem, Blend("gerhard", 0.85, "anna", 0.20, "n1", 0.45), x: 0.4);
    var mildConflict = library.AddFace(mildConflictItem, Blend("gerhard", 0.65, "anna", 0.35, "n2", 0.65), x: 0.4);
    var strangerWeak = library.AddFace(strangerWeakItem, Blend("anna", 0.10, "s1", 0.99, "n3", 0.10), x: 0.4);
    var borderlineWeak = library.AddFace(borderlineWeakItem, Blend("anna", 0.33, "s2", 0.94, "n4", 0.10), x: 0.4);

    // User answers keep faces in Sure; metadata/automatic ownership places low-similarity & conflicted faces in LookAgain.
    library.Run("faces.assign", new { personId = anna }, annaRefs.ToArray());
    library.Run("faces.assign", new { personId = gerhard }, gerhardRefs.ToArray());
    foreach (var autoFace in new[] { borderlineWeak, strangerWeak, mildConflict, strongConflict })
    {
      library.Execute("""
          INSERT INTO face_automatic_names (face_id, person_id, rule, likeness, margin, model, pass, created_at)
          VALUES ($face, $person, 'a', 0.30, 0.05, 'arcface-r100', 1, '2026-01-01T00:00:00.000Z');
          """, ("$face", autoFace), ("$person", anna));
    }

    library.Sweep(items.ToArray());

    var queries = library.Queries;
    var bandTiles = queries.Faces(anna, "look", 0, 20)!["tiles"]!.AsArray();
    var byBandTiles = queries.FacesByBand(anna, [("look", 20), ("sure", 20)])!["lists"]!["look"]!["tiles"]!.AsArray();
    var ids = bandTiles.Select(tile => tile!["faceId"]!.GetValue<string>()).ToArray();
    var byBandIds = byBandTiles.Select(tile => tile!["faceId"]!.GetValue<string>()).ToArray();
    Require(ids.SequenceEqual(byBandIds), "Faces(band: 'look') and FacesByBand('look') must return the exact same order.");
    Require(ids.SequenceEqual([strongConflict, mildConflict, strangerWeak, borderlineWeak]),
        $"Worth checking must rank largest OtherPerson conflict first, then smaller conflict, then lowest likeness first; got [{string.Join(", ", ids)}].");

    var sureLikeness = queries.Faces(anna, "sure", 0, 20)!["tiles"]!.AsArray().Select(tile => tile!["likeness"]!.GetValue<double>()).ToArray();
    Require(sureLikeness.Length >= 2 && sureLikeness.SequenceEqual(sureLikeness.OrderByDescending(value => value)),
        "Settled 'sure' band remains ordered strongest-first.");
  }

  private static void AGroupSheetComesAPageAtATime()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(33);
    var items = new List<string>();
    for (var index = 0; index < 14; index++)
    {
      var item = library.AddItem($"g{index}", string.Create(CultureInfo.InvariantCulture, $"2021-{index % 12 + 1:D2}-{index / 12 + 10}T10:00:00"));
      items.Add(item);
      library.AddFace(item, faces.Face("stranger", noise: 0.02), x: 0.5);
    }

    library.Sweep(items.ToArray());
    var queries = library.Queries;
    var card = queries.UnknownGroups(1, 0, 10, 4)["groups"]!.AsArray().Single()!;
    var groupId = card["groupId"]!.GetValue<string>();
    var all = queries.UnknownGroup(groupId, 0, 1_000)!;
    var tiles = all["tiles"]!.AsArray().Select(tile => tile!.ToJsonString()).ToList();
    Require(all["page"]!["total"]!.GetValue<int>() == all["tileCount"]!.GetValue<int>() && tiles.Count == all["tileCount"]!.GetValue<int>() && tiles.Count >= 10, "A sheet counts every tile of its group.");
    var paged = new List<string>();
    for (var offset = 0; offset < tiles.Count; offset += 5)
    {
      var page = queries.UnknownGroup(groupId, offset, 5)!;
      Require(page["leadCount"]!.GetValue<int>() == all["leadCount"]!.GetValue<int>() && page["faceCount"]!.GetValue<int>() == all["faceCount"]!.GetValue<int>(), "Every page of a sheet counts the whole group.");
      Require(page["candidates"] is JsonArray, "Every page of a sheet says who the group could be.");
      paged.AddRange(page["tiles"]!.AsArray().Select(tile => tile!.ToJsonString()));
    }

    Require(paged.SequenceEqual(tiles), "The pages of a sheet together are its tiles in review order.");
    Require(card["leadCount"]!.GetValue<int>() == all["leadCount"]!.GetValue<int>() && card["tileCount"]!.GetValue<int>() == tiles.Count, "A group's card counts as its sheet does.");
    Require(card["tiles"]!.AsArray().Select(tile => tile!.ToJsonString()).SequenceEqual(tiles.Take(4)), "A group's card shows the first tiles of its sheet.");

    // Faces of the first page answered, the group's own key face among them, leave the group: the sheet reads on by
    // the faces it has not read, and no face is skipped.
    static string FaceId(JsonNode? tile) => tile!["faceId"]!.GetValue<string>();
    var everyFace = all["tiles"]!.AsArray().Select(FaceId).ToList();
    var first = queries.UnknownGroup(groupId, 0, 5)!;
    var seen = first["tiles"]!.AsArray().Select(FaceId).ToList();
    Require(first["following"]!.GetValue<string>() == everyFace[5], "A page of a sheet names the face of the tile after it.");
    Require(queries.UnknownGroups(1, 0, 10, 4)["groups"]!.AsArray().Single()!["following"] is null, "A group's card leaves out what only its sheet reads.");
    var answered = seen.Take(3).Append(groupId).Distinct(StringComparer.Ordinal).ToArray();
    library.Run("faces.markNotFace", null, answered);
    Require(queries.UnknownGroup(seen[3], 0, 1) is not null, "A group is found by any face it still holds.");
    var rest = queries.UnknownGroupFaces(first["following"]!.GetValue<string>(), seen, 1_000)!;
    var unread = everyFace.Skip(5).ToList();
    Require(rest["page"]!["total"]!.GetValue<int>() == unread.Count && rest["tiles"]!.AsArray().Select(FaceId).Order(StringComparer.Ordinal).SequenceEqual(unread.Order(StringComparer.Ordinal)), "More faces of a sheet are every face it has not read, whatever was answered meanwhile.");
    Require(rest["tiles"]!.AsArray().All(tile => tile!["lead"] is JsonValue), "More faces of a sheet say which are lead faces.");
    var byRead = queries.UnknownGroupFaces(groupId, seen, 2)!;
    Require(byRead["tiles"]!.AsArray().Count == 2 && byRead["page"]!["total"]!.GetValue<int>() == unread.Count && byRead["following"] is JsonValue, "A sheet whose own key face has an answer finds its group by a face it read that is still in it.");
    Require(queries.UnknownGroupFaces(groupId, answered, 2) is null, "A sheet none of whose faces is in a group any more has no more faces.");
  }

  /// <summary>
  /// A group of faces that is clearly someone you named is asked about as them, in "Is this…?" and the band of faces
  /// that may be them, and not in "Who is this?" as well; the counts of the People page heading follow. Once the user
  /// says its faces are not them, the group is asked about in "Who is this?" again, with no guess.
  /// </summary>
  private static void AGroupClearlySomeoneIsAskedAboutAsThemOnly()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(41);
    // Anna as a child, in more photos than a face's list of nearest faces holds: each face's nearest faces are other
    // childhood faces, so none is suggested as Anna one by one, but together they are clearly her.
    faces.LookAlike("young", "anna", 0.6);
    var anna = library.Person("Anna Berg");
    var items = new List<string>();
    string[] Faces(string identity, int count, int year, double noise) => Enumerable.Range(0, count).Select(index =>
    {
      var item = library.AddItem($"{identity}{index}", string.Create(CultureInfo.InvariantCulture, $"{year}-{index % 12 + 1:D2}-{index / 12 + 10}T10:00:00"));
      items.Add(item);
      return library.AddFace(item, faces.Face(identity, noise));
    }).ToArray();
    var named = Faces("anna", 8, 2019, 0.025);
    var young = Faces("young", FaceNeighbourTable.DefaultK + 2, 2005, 0.005);
    var stranger = Faces("stranger", 4, 2021, 0.025);
    library.Run("faces.assign", new { personId = anna }, named);
    library.Sweep(items.ToArray());
    var queries = library.Queries;
    static string[] FacesOf(JsonNode? card) => card!["tiles"]!.AsArray().Select(tile => tile!["faceId"]!.GetValue<string>()).ToArray();

    var mayBe = queries.Suggestions(anna)!;
    Require(young.All(face => mayBe["tiles"]!.AsArray().Any(tile => tile!["faceId"]!.GetValue<string>() == face && tile["source"]!.GetValue<string>() == "group")), "The childhood faces are offered as Anna, as a group.");
    var groups = queries.UnknownGroups(1, 0, 20, 4);
    var cards = groups["groups"]!.AsArray();
    Require(cards.Count == 1 && FacesOf(cards[0]).Order(StringComparer.Ordinal).SequenceEqual(stranger.Order(StringComparer.Ordinal)), $"Who is this? lists only the group with no good guess, got {cards.Count} groups.");
    Require(groups["recurring"]!.GetValue<int>() == 1 && groups["oneDay"]!.GetValue<int>() == 0, "Who is this? counts only the groups it lists.");
    var naming = queries.List(null, false, false, 0, 10)["naming"]!;
    Require(naming["recurringGroups"]!.GetValue<int>() == 1 && naming["oneDayGroups"]!.GetValue<int>() == 0, "The heading counts the groups to name as Who is this? does.");
    Require(naming["facesToConfirm"]!.GetValue<int>() == mayBe["faceCount"]!.GetValue<int>(), "The heading counts the faces to confirm as Is this…? offers them.");

    // The user says the younger faces are not Anna: they leave her faces that may be her and are asked about in Who is
    // this? again, with no guess.
    library.Run("faces.takeAway", new { personId = anna }, young, surface: "person_page");
    Require(queries.Suggestions(anna)!["tiles"]!.AsArray().All(tile => !young.Contains(tile!["faceId"]!.GetValue<string>())), "Faces the user said are not Anna are not offered as her.");
    cards = queries.UnknownGroups(1, 0, 20, 4)["groups"]!.AsArray();
    var back = cards.SingleOrDefault(card => FacesOf(card).Intersect(young).Any());
    Require(cards.Count == 2 && back is not null && back["clearlyPerson"] is null && back["likelyPersonId"] is null, "The group is asked about in Who is this? again, without Anna as its guess.");
    var sheet = queries.UnknownGroup(back!["groupId"]!.GetValue<string>())!;
    Require(sheet["clearlyPerson"] is null, "Its sheet does not say the faces look clearly like Anna.");
    naming = queries.List(null, false, false, 0, 10)["naming"]!;
    Require(naming["recurringGroups"]!.GetValue<int>() == 2 && naming["facesToConfirm"]!.GetValue<int>() == queries.Suggestions(anna)!["faceCount"]!.GetValue<int>(), "The heading follows.");
  }

  /// <summary>
  /// A face of a group that is clearly someone, in a photo the files tag them in without saying which face is theirs,
  /// is offered as them with the rest of the group; a face in a photo where they already have a face is not. The person
  /// page counts the photos they are not in yet, and every group left out of "Who is this?" is offered as a person
  /// "Is this…?" lists.
  /// </summary>
  private static void FacesOfAGroupInPhotosTaggedWithThemAreOfferedAsThem()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(41);
    faces.LookAlike("young", "anna", 0.6);
    var anna = library.Person("Anna Berg");
    var items = new List<string>();
    string[] Faces(string identity, int count, int year, double noise) => Enumerable.Range(0, count).Select(index =>
    {
      var item = library.AddItem($"{identity}{index}", string.Create(CultureInfo.InvariantCulture, $"{year}-{index % 12 + 1:D2}-{index / 12 + 10}T10:00:00"));
      items.Add(item);
      return library.AddFace(item, faces.Face(identity, noise), x: 0.3);
    }).ToArray();
    var named = Faces("anna", 8, 2019, 0.025).ToList();
    var young = Faces("young", FaceNeighbourTable.DefaultK + 2, 2005, 0.005);
    var youngItems = items.Skip(named.Count).ToArray();

    // The files of three childhood photos say Anna is in them, without a box; a fourth also has a face of hers.
    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      foreach (var item in youngItems.Take(3))
      {
        var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", item));
        EmbeddedPersonNames.Replace(command, revision, new[] { new EmbeddedPersonName("Anna Berg", EmbeddedPersonNames.FileSource, null) });
      }
    }

    named.Add(library.AddFace(youngItems[3], faces.Face("anna", 0.025), x: 0.7));
    library.Run("faces.assign", new { personId = anna }, named.ToArray());
    library.Sweep(items.ToArray());
    var queries = library.Queries;
    var presence = library.People.Read(generation =>
    {
      var person = generation.PersonOrdinal(anna);
      return youngItems.Take(4)
          .Select(item => generation.Items.TryGet(item, out var row) ? (Present: generation.Session.IsPresent(row, person), Faced: generation.Session.IsFaced(row, person)) : (Present: false, Faced: false))
          .ToList();
    });
    Require(presence.Take(3).All(entry => entry is (true, false)) && presence[3] is (true, true), "The files tag Anna in three childhood photos, with no face of hers; a fourth has her face.");

    var mayBe = queries.Suggestions(anna)!;
    var offered = mayBe["tiles"]!.AsArray().Select(tile => tile!["faceId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
    Require(young.Take(3).All(offered.Contains), "The faces of the group in photos the files tag Anna in are offered as Anna.");
    Require(!offered.Contains(young[3]), "The face of the group in a photo where Anna has a face is not.");
    Require(young.Skip(4).All(offered.Contains) && offered.Count == young.Length - 1, "The rest of the group is offered as Anna.");
    Require(queries.UnknownGroups(1, 0, 20, 4)["groups"]!.AsArray().All(card => !card!["tiles"]!.AsArray().Any(tile => young.Contains(tile!["faceId"]!.GetValue<string>()))), "The group is asked about as Anna, not in Who is this?.");

    var counts = queries.Get(anna)!["faceCounts"]!;
    var faceCount = mayBe["faceCount"]!.GetValue<int>();
    Require(counts["suggestedFaces"]!.GetValue<int>() == faceCount && counts["suggestedItems"]!.GetValue<int>() == faceCount - 3, $"The person page counts every face that may be Anna, and only the photos she is not in yet: {counts.ToJsonString()}.");
    var naming = queries.List(null, false, false, 0, 10)["naming"]!;
    Require(naming["facesToConfirm"]!.GetValue<int>() == faceCount, "The heading counts the faces to confirm as Is this…? offers them.");

    // Every group left out of Who is this? is offered as someone Is this…? lists.
    var listed = queries.UnknownGroupKeys(1, 4, null)["keys"]!.AsArray().Select(key => key!["groupId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
    var suggestedPeople = PeopleSuggestionQueries.Of(library.Path, library.People, queries).Suggested(0, PeopleQueries.MaxPageSize, 4, null)["people"]!.AsArray()
        .Select(entry => entry!["personId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
    var left = library.People.Read(generation =>
    {
      var view = queries.Views(generation);
      return view.VisibleListings
          .Where(listing => !listed.Contains(generation.FaceIds[listing.Group.Key]))
          .Select(listing => view.OwnerOf(listing) is { } owner ? generation.PersonId(owner.Person) : null)
          .ToList();
    });
    Require(left.Count > 0 && left.All(personId => personId is not null && suggestedPeople.Contains(personId)), "Each group left out of Who is this? belongs to a person Is this…? lists.");
  }

  /// <summary>
  /// The user's own faces, unnamed, in fourteen photos where the user's name sits on another face (a name on the wrong
  /// face): "Is this…?" does not offer them, so they wait in "Who is this?". Its sheet says the faces look clearly like
  /// the user, offers the user first with every photo where the user is named too, and does not also say the faces are
  /// often with the user. A face the user said is not them leaves the rest as the user; when the user said so of every
  /// face, the sheet no longer says they are the user.
  /// </summary>
  private static void AGroupWhoseOwnerIsNamedInEveryPhotoSaysSoAndListsThosePhotos()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(47);
    faces.LookAlike("selfie", "sam", 0.6);
    var sam = library.Person("Sam Test");
    var items = new List<string>();
    var named = Enumerable.Range(0, 30).Select(index =>
    {
      var item = library.AddItem($"sam{index}", string.Create(CultureInfo.InvariantCulture, $"2019-{index % 12 + 1:D2}-{index / 12 + 10}T10:00:00"));
      items.Add(item);
      return library.AddFace(item, faces.Face("sam", 0.025));
    }).ToList();
    var groupItems = new List<string>();
    var selfies = Enumerable.Range(0, 14).Select(index =>
    {
      var item = library.AddItem($"selfie{index}", string.Create(CultureInfo.InvariantCulture, $"2005-{index % 12 + 1:D2}-{index / 12 + 10}T10:00:00"));
      items.Add(item);
      groupItems.Add(item);
      named.Add(library.AddFace(item, faces.Face($"stranger{index}", 0.025), x: 0.7));
      return library.AddFace(item, faces.Face("selfie", 0.005), x: 0.3);
    }).ToArray();
    library.Run("faces.assign", new { personId = sam }, named.ToArray());
    library.Sweep(items.ToArray());
    var queries = library.Queries;

    static string[] FacesOf(JsonNode? card) => card!["tiles"]!.AsArray().Select(tile => tile!["faceId"]!.GetValue<string>()).ToArray();
    JsonObject Sheet()
    {
      var card = queries.UnknownGroups(1, 0, 20, 4)["groups"]!.AsArray().SingleOrDefault(card => FacesOf(card).Intersect(selfies).Any());
      Require(card is not null, "The faces wait in Who is this?.");
      return queries.UnknownGroup(card!["groupId"]!.GetValue<string>(), 0, 1_000)!;
    }

    Require(queries.Suggestions(sam)!["tiles"]!.AsArray().All(tile => !selfies.Contains(tile!["faceId"]!.GetValue<string>())), "Is this…? does not offer faces in photos where Sam is named.");
    var sheet = Sheet();
    Require(sheet["clearlyPerson"]?["personId"]?.GetValue<string>() == sam, $"The sheet says the faces look clearly like Sam; got {sheet["clearlyPerson"]?.ToJsonString() ?? "nothing"}.");
    Require(sheet["oftenWith"]!.AsArray().All(id => id!.GetValue<string>() != sam), "The sheet does not also say the faces are often with Sam.");
    var first = sheet["candidates"]!.AsArray()[0]!;
    Require(first["personId"]!.GetValue<string>() == sam, "Sam is offered first.");
    var together = first["reasons"]!.AsArray().SingleOrDefault(reason => reason!["kind"]!.GetValue<string>() == "together");
    Require(together is not null, $"With the reason that Sam is named in these photos too; got {first.ToJsonString()}.");
    var listed = together!["minnexItemIds"]!.AsArray().Select(id => id!.GetValue<string>()).ToArray();
    Require(together["itemCount"]!.GetValue<int>() == groupItems.Count && together["taggedCount"]!.GetValue<int>() == groupItems.Count, $"Sam is named in all 14 of these photos; got {together.ToJsonString()}.");
    Require(listed.Length == together["itemCount"]!.GetValue<int>() && listed.Order(StringComparer.Ordinal).SequenceEqual(groupItems.Order(StringComparer.Ordinal)), $"Every photo the count names is listed, and only those; got {listed.Length}.");

    // The user says one face is not Sam: the other faces still look clearly like Sam.
    library.Run("faces.takeAway", new { personId = sam }, [selfies[0]], surface: "person_page");
    sheet = Sheet();
    Require(sheet["clearlyPerson"]?["personId"]?.GetValue<string>() == sam, "With one face said not to be Sam, the sheet still says the others look clearly like Sam.");

    // The user says every face is not Sam: the sheet no longer says they are.
    library.Run("faces.takeAway", new { personId = sam }, selfies, surface: "person_page");
    sheet = Sheet();
    Require(sheet["clearlyPerson"] is null, "With every face said not to be Sam, the sheet does not say they look clearly like Sam.");
  }

  /// <summary>
  /// A group of faces clearly like someone the user hid, in photos without them: the sheet does not say the faces
  /// look clearly like them, and does not offer them.
  /// </summary>
  private static void AGroupClearlyAHiddenPersonDoesNotSayItIsThem()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(53);
    faces.LookAlike("young", "hilde", 0.6);
    var hilde = library.Person("Hilde Test");
    var items = new List<string>();
    string[] Faces(string identity, int count, int year, double noise) => Enumerable.Range(0, count).Select(index =>
    {
      var item = library.AddItem($"{identity}{index}", string.Create(CultureInfo.InvariantCulture, $"{year}-{index % 12 + 1:D2}-{index / 12 + 10}T10:00:00"));
      items.Add(item);
      return library.AddFace(item, faces.Face(identity, noise));
    }).ToArray();
    var named = Faces("hilde", 8, 2019, 0.025);
    var young = Faces("young", FaceNeighbourTable.DefaultK + 2, 2005, 0.005);
    library.Run("faces.assign", new { personId = hilde }, named);
    library.Run("setPersonHidden", new { hidden = true }, new[] { hilde }, surface: "person_page");
    library.Sweep(items.ToArray());
    var queries = library.Queries;
    var card = queries.UnknownGroups(1, 0, 20, 4)["groups"]!.AsArray().SingleOrDefault(card => card!["tiles"]!.AsArray().Any(tile => young.Contains(tile!["faceId"]!.GetValue<string>())));
    Require(card is not null, "The faces wait in Who is this?, as Is this…? does not ask about a hidden person.");
    var sheet = queries.UnknownGroup(card!["groupId"]!.GetValue<string>(), 0, 1_000)!;
    Require(sheet["clearlyPerson"] is null, "The sheet does not say the faces look clearly like the hidden person.");
    Require(sheet["candidates"]!.AsArray().All(candidate => candidate!["personId"]!.GetValue<string>() != hilde), "Nor offers them.");
  }

  /// <summary>
  /// "Who is this?" reads its list again by the tags of its cards: the list's tag stays while nothing it shows changed,
  /// after an answer only the card that changed has a new tag, and a card read by its id carries the same tag.
  /// </summary>
  private static void WhoIsThisReadsAgainOnlyTheCardsThatChanged()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(43);
    var items = new List<string>();
    var byIdentity = new Dictionary<string, string[]>();
    foreach (var (identity, year) in new[] { ("ada", 2018), ("bo", 2019), ("cy", 2020) })
    {
      byIdentity[identity] = Enumerable.Range(0, 4).Select(index =>
      {
        var item = library.AddItem($"{identity}{index}", string.Create(CultureInfo.InvariantCulture, $"{year}-{index + 1:D2}-10T10:00:00"));
        items.Add(item);
        return library.AddFace(item, faces.Face(identity, noise: 0.02));
      }).ToArray();
    }

    library.Sweep(items.ToArray());
    var queries = library.Queries;
    static string Id(JsonNode? node) => node!["groupId"]!.GetValue<string>();
    var cards = queries.UnknownGroups(2, 0, 20, 4)["groups"]!.AsArray();
    var keys = queries.UnknownGroupKeys(2, 4, null);
    Require(cards.Count == 3 && keys["keys"]!.AsArray().Select(Id).SequenceEqual(cards.Select(Id)) && keys["recurring"]!.GetValue<int>() == 3, "The keys are the groups of the list, in its order.");
    var tag = keys["tag"]!.GetValue<string>();
    var same = queries.UnknownGroupKeys(2, 4, tag);
    Require(same["same"]?.GetValue<bool>() == true && same["keys"] is null && same["recurring"]!.GetValue<int>() == 3 && same["oneDay"]!.GetValue<int>() == 0, "Asked with the list's tag as it is, only the counts come back.");
    var before = keys["keys"]!.AsArray().ToDictionary(Id, key => key!["tag"]!.GetValue<string>());

    // One of Bo's faces is not a face: only Bo's card changes.
    var bo = cards.Single(card => card!["tiles"]!.AsArray().Any(tile => byIdentity["bo"].Contains(tile!["faceId"]!.GetValue<string>())));
    library.Run("faces.markNotFace", null, new[] { byIdentity["bo"].First(face => face != Id(bo)) });
    var after = queries.UnknownGroupKeys(2, 4, tag);
    Require(after["same"] is null && after["tag"]!.GetValue<string>() != tag, "An answer that changes a card changes the list's tag.");
    var changed = after["keys"]!.AsArray().Where(key => before.GetValueOrDefault(Id(key)) != key!["tag"]!.GetValue<string>()).ToList();
    Require(changed.Count == 1 && Id(changed[0]) == Id(bo), "Only the card that changed has a new tag.");
    var read = queries.UnknownGroupCards([Id(bo), "face_none"], 4)["groups"]!.AsArray();
    Require(read.Count == 1 && read[0]!["tag"]!.GetValue<string>() == changed[0]!["tag"]!.GetValue<string>() && read[0]!["tiles"]!.AsArray().Count == 3, "A card read by its id carries the tag the keys give it, and an id the list does not hold is left out.");
  }

  /// <summary>
  /// The People page shows a row of "Who is this?": the keys answer the first groups of the list only, with the counts of
  /// the whole list, and the groups seen on one day only can be asked for on their own.
  /// </summary>
  private static void WhoIsThisReadsOnlyTheGroupsItShows()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(47);
    var items = new List<string>();
    foreach (var (identity, year, sameDay) in new[] { ("ada", 2018, false), ("bo", 2019, false), ("cy", 2020, false), ("dag", 2021, true) })
    {
      for (var index = 0; index < 4; index++)
      {
        var at = sameDay ? string.Create(CultureInfo.InvariantCulture, $"{year}-03-05T{index + 10:D2}:00:00") : string.Create(CultureInfo.InvariantCulture, $"{year}-{index + 1:D2}-10T10:00:00");
        var item = library.AddItem($"{identity}{index}", at);
        items.Add(item);
        library.AddFace(item, faces.Face(identity, noise: 0.02));
      }
    }

    library.Sweep(items.ToArray());
    var queries = library.Queries;
    static List<string> Ids(JsonObject answer) => answer["keys"]!.AsArray().Select(key => key!["groupId"]!.GetValue<string>()).ToList();
    var every = queries.UnknownGroupKeys(2, 4, null);
    var first = queries.UnknownGroupKeys(2, 4, null, limit: 2);
    Require(Ids(every).Count == 3 && Ids(first).SequenceEqual(Ids(every).Take(2)), "A limit answers the first groups of the list, in its order.");
    Require(first["recurring"]!.GetValue<int>() == 3 && first["oneDay"]!.GetValue<int>() == 1, "The counts are those of the whole list.");
    Require(queries.UnknownGroupKeys(2, 4, first["tag"]!.GetValue<string>(), limit: 2)["same"]?.GetValue<bool>() == true, "The tag of the first groups tells when they are as they were.");
    var oneDay = Ids(queries.UnknownGroupKeys(1, 4, null, maxDays: 1));
    var cards = queries.UnknownGroupCards(oneDay, 4)["groups"]!.AsArray();
    Require(oneDay.Count == 1 && !Ids(every).Contains(oneDay[0]) && cards.Single()!["days"]!.GetValue<int>() == 1, "The groups seen on one day only can be asked for on their own.");
  }

  private static void LikenessToASelectionIsTheMeanLikeness()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(34);
    var items = new List<string>();
    var ids = new List<string>();
    for (var index = 0; index < 12; index++)
    {
      var item = library.AddItem($"l{index}", $"2018-01-{index + 10}T10:00:00");
      items.Add(item);
      ids.Add(library.AddFace(item, faces.Face(index % 3 == 0 ? "ada" : index % 3 == 1 ? "bo" : "cy", noise: 0.05), x: 0.3));
      if (index == 0)
      {
        ids.Add(library.AddFace(item, faces.Face("dag", noise: 0.05), x: 0.7));
      }
    }

    library.Sweep(items.ToArray());
    library.People.Read(generation =>
    {
      var session = generation.Session;
      var rows = ids.Select(id => generation.RowOfFace[id]).ToList();
      var selected = new[] { rows[0], rows[3], rows[5] };
      var among = rows.Except(selected).ToList();
      var likeness = PersonFaceReview.LikenessToSelection(session, selected, among);
      var selectedItems = selected.Select(row => session.Faces.Item[row]).ToHashSet();
      foreach (var row in among)
      {
        if (selectedItems.Contains(session.Faces.Item[row]))
        {
          Require(!likeness.ContainsKey(row), "A face in the photo of a selected face is never alike.");
          continue;
        }

        var expected = selected.Average(other => session.Faces.Embeddings.Cosine(row, other));
        Require(Math.Abs(likeness[row] - expected) < 1e-4, $"A face's likeness to a selection is its mean likeness to the selected faces ({likeness[row]} against {expected}).");
      }

      return 0;
    });
  }

  private static void WhereaboutsListOnlyPeopleWithAPlace()
  {
    using var library = new FaceTestLibrary();
    var anna = library.Person("Anna");
    var ben = library.Person("Ben");
    var carl = library.Person("Carl");
    var dora = library.Person("Dora");
    var hilde = library.Person("Hilde");
    var home = library.Run("homes.add", new { kind = "home", label = "Berg", location = new { lat = 60.1, lon = 10.2 }, stays = new[] { new { personId = ben } } }, new[] { anna }, surface: "person_page").Created["homeId"]!.GetValue<string>();
    var hiddenOnly = library.Run("homes.add", new { kind = "home", label = "Hidden", location = new { lat = 61.1, lon = 11.2 } }, new[] { hilde }, surface: "person_page").Created["homeId"]!.GetValue<string>();
    library.Run("workplaces.add", new { name = "Mill", people = new[] { new { personId = carl, from = "2010-01" } } }, surface: "person_page");
    library.Run("setPersonHidden", new { hidden = true }, new[] { hilde });
    var queries = library.Queries;
    var text = queries.Whereabouts();
    var people = JsonNode.Parse(text)!["people"]!.AsArray();
    Require(people.Select(person => person!["id"]!.GetValue<string>()).Order(StringComparer.Ordinal).SequenceEqual(new[] { anna, ben, carl }.Order(StringComparer.Ordinal)), "The people map lists the people with a home or a workplace; a hidden person's home is not theirs to show.");
    Require(people.All(person => person!.AsObject().Select(entry => entry.Key).All(key => key is "id" or "name" or "shortName" or "hidden" or "isMe" or "portrait" or "born" or "died" or "homes" or "workplaces")), "The people map holds only what it draws.");
    Require(people.Single(person => person!["id"]!.GetValue<string>() == ben)!["homes"]!.AsArray().Single()!["id"]!.GetValue<string>() == home, "A resident of a home is where the home is.");
    Require(people.Single(person => person!["id"]!.GetValue<string>() == carl)!["workplaces"]!.AsArray().Single()!["name"]!.GetValue<string>() == "Mill", "A person who worked somewhere is at the workplace.");
    Require(ReferenceEquals(text, queries.Whereabouts()), "The people map is answered from the text kept while nothing changed.");
    // An orphan home row with zero active stays is omitted from GET /api/app/homes.
    library.Execute("INSERT INTO homes (id, kind, label, latitude, longitude, radius_m, state, created_at, updated_at) VALUES ('home_orphan', 'home', 'Orphan', 62.0, 10.0, 80, 'active', '2026-01-01', '2026-01-01');");
    var allHomes = queries.Homes()["homes"]!.AsArray();
    Require(allHomes.Select(entry => entry!["id"]!.GetValue<string>()).SequenceEqual(new[] { home }), "GET /api/app/homes lists visible homes and omits hidden-only and zero-stay orphan homes.");
    Require(allHomes[0]!["stays"]!.AsArray().Count == 2 && allHomes[0]!["id"]!.GetValue<string>() != hiddenOnly, "Homes list includes all visible resident stays.");
    library.Run("workplaces.add", new { name = "Yard", people = new[] { new { personId = dora, from = "2012-01" } } }, surface: "person_page");
    Require(JsonNode.Parse(queries.Whereabouts())!["people"]!.AsArray().Any(person => person!["id"]!.GetValue<string>() == dora), "A workplace added puts its person on the map at once.");
    library.Run("people.setMe", null, new[] { anna }, surface: "person_page");
    Require(JsonNode.Parse(queries.Whereabouts())!["people"]!.AsArray().Single(person => person!["id"]!.GetValue<string>() == anna)!["isMe"]!.GetValue<bool>(), "The person the user says is them is them on the map at once.");

    library.Run("links.add", new { kind = "partner" }, new[] { anna, carl }, surface: "person_page");
    var suggestion = queries.HouseholdSuggestions()["suggestions"]!.AsArray().Single(entry => entry!["personId"]!.GetValue<string>() == carl)!;
    Require(suggestion["home"]!["id"]!.GetValue<string>() == home && suggestion["home"]!["label"]!.GetValue<string>() == "Berg" && suggestion["home"]!["stays"]!.AsArray().Count == 2, "A household suggestion carries the home it is for.");
  }

  private static void CirclesAndPlacesPeopleGoAreKeptUntilTheyChange()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(35);
    var anna = library.Person("Anna");
    var ben = library.Person("Ben");
    var carl = library.Person("Carl");
    var items = new List<string>();
    for (var index = 0; index < 6; index++)
    {
      var item = library.AddItem($"p{index}", $"2022-0{index + 1}-0{index + 2}T18:00:00");
      items.Add(item);
      library.Run("faces.assign", new { personId = anna }, new[] { library.AddFace(item, faces.Face("anna"), x: 0.2) });
      library.Run("faces.assign", new { personId = ben }, new[] { library.AddFace(item, faces.Face("ben"), x: 0.5) });
      library.Run("faces.assign", new { personId = carl }, new[] { library.AddFace(item, faces.Face("carl"), x: 0.8) });
      library.Execute("UPDATE minnex_items SET latitude = $lat, longitude = $lon WHERE id = $id;", ("$lat", 59.9139 + (index * 0.00001)), ("$lon", 10.7522), ("$id", item));
    }

    library.Sweep(items.ToArray());
    var queries = library.Queries;
    var (circles, tag) = queries.Circles("circles");
    var computed = queries.CirclesComputations;
    var parsed = JsonNode.Parse(circles)!;
    Require(parsed["mode"]!.GetValue<string>() == "circles" && parsed["circles"]!.AsArray().Count == 1 && parsed["nodes"]!.AsArray().Count == 3, "Three people in photos together are one circle.");
    var (years, yearsTag) = queries.Circles("years");
    Require(queries.CirclesComputations == computed && JsonNode.Parse(years)!["mode"]!.GetValue<string>() == "years" && yearsTag != tag, "Circles asked again while nothing changed are answered from those kept.");
    Require(queries.Circles("circles").Tag == tag, "The same circles keep their tag.");
    library.Run("links.add", new { kind = "sibling" }, new[] { anna, ben }, surface: "person_page");
    _ = queries.Circles("circles");
    Require(queries.CirclesComputations == computed + 1, "A change of the people records works the circles out again before answering.");

    var places = queries.PlacesPeopleGo(true, 10)["places"]!.AsArray();
    var computedPlaces = queries.PlacesGoComputations;
    Require(places.Count == 1 && places[0]!["days"]!.GetValue<int>() == 6, "A place photographed on six days is a place people go.");
    Require(queries.PlacesPeopleGo(true, 10)["places"]!.ToJsonString() == places.ToJsonString() && queries.PlacesGoComputations == computedPlaces, "Places asked again while nothing changed are answered from those kept.");
    var none = queries.PlacesPeopleGo(true, 0);
    Require(none["places"]!.AsArray().Count == 0 && none["total"]!.GetValue<int>() == 1, "A request takes its share of the places kept, and says how many there are.");

    // Adding or removing a visible home_stay on a home whose only prior resident is hidden must invalidate PlacesPeopleGo immediately (UserPeopleStamp includes home_stay).
    var hiddenPerson = library.Person("Hidden");
    library.Run("setPersonHidden", new { hidden = true }, new[] { hiddenPerson });
    var sharedHome = library.Run("homes.add", new { kind = "home", label = "Spot", location = new { lat = places[0]!["latitude"]!.GetValue<double>(), lon = places[0]!["longitude"]!.GetValue<double>() }, radius = 120 }, new[] { hiddenPerson }, surface: "person_page").Created["homeId"]!.GetValue<string>();
    Require(queries.PlacesPeopleGo(false, 10)["places"]!.AsArray().Count == 1, "A home with only a hidden stay does not cover the recurring place.");
    var addedVisible = library.Run("homes.update", new { addStays = new[] { new { personId = anna } } }, new[] { sharedHome }, surface: "person_page");
    var visibleStayId = addedVisible.Created["stayId"]!.GetValue<string>();
    Require(queries.PlacesPeopleGo(false, 10)["places"]!.AsArray().Count == 0, "Adding a visible stay via home_stay immediately invalidates PlacesPeopleGo cache and covers the place.");
    library.Run("homes.update", new { removeStays = new[] { visibleStayId } }, new[] { sharedHome }, surface: "person_page");
    Require(queries.PlacesPeopleGo(false, 10)["places"]!.AsArray().Count == 1, "Removing the visible stay via home_stay immediately uncovers the place.");

    library.Run("places.dismissSuggestion", new { location = new { lat = places[0]!["latitude"]!.GetValue<double>(), lon = places[0]!["longitude"]!.GetValue<double>() }, radius = 120 }, surface: "people_page");
    Require(queries.PlacesPeopleGo(true, 10)["places"]!.AsArray().Count == 0, "A place the user said is none is gone at once.");
  }

  /// <summary>
  /// The user's own changes are in the circles at once: who the user is, and a group of faces they named from the
  /// circles, which then is the person named and no longer a group to name.
  /// </summary>
  private static void CirclesFollowTheUsersOwnChangesAtOnce()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(38);
    var anna = library.Person("Anna");
    var ben = library.Person("Ben");
    var items = new List<string>();
    var strangers = new List<string>();
    for (var index = 0; index < 8; index++)
    {
      var item = library.AddItem($"c{index}", $"2023-0{index + 1}-1{index}T18:00:00");
      items.Add(item);
      library.Run("faces.assign", new { personId = anna }, new[] { library.AddFace(item, faces.Face("anna"), x: 0.2) });
      library.Run("faces.assign", new { personId = ben }, new[] { library.AddFace(item, faces.Face("ben"), x: 0.5) });
      strangers.Add(library.AddFace(item, faces.Face("dora", noise: 0.02), x: 0.8));
    }

    library.Sweep(items.ToArray());
    var queries = library.Queries;
    var before = JsonNode.Parse(queries.Circles("circles").Json)!;
    var group = before["nodes"]!.AsArray().Select(node => node!["groupId"]?.GetValue<string>()).SingleOrDefault(id => id is not null);
    Require(group is not null && before["me"] is null, "Faces in photos with named people and no name are a group in the circles.");
    library.Run("people.setMe", null, new[] { anna }, surface: "person_page");
    var mine = JsonNode.Parse(queries.Circles("circles").Json)!;
    Require(mine["me"] is JsonValue, "The person the user says is them is them in the circles at once.");
    var dora = library.Person("Dora");
    library.Run("faces.assign", new { personId = dora }, strangers.ToArray(), surface: "people_page");
    var named = JsonNode.Parse(queries.Circles("circles").Json)!["nodes"]!.AsArray();
    Require(named.All(node => node!["groupId"] is null) && named.Any(node => node!["personId"]?.GetValue<string>() == dora), "A group named from the circles is the person named in them at once.");
  }

  /// <summary>
  /// An answer of library-wide work is worked out once at a time: requests and refreshes while it is worked out wait
  /// for it or leave it be, and a request that needs the user's newer changes gets one more computation after it.
  /// </summary>
  private static void AnswersKeptAreWorkedOutOneAtATime()
  {
    var kept = new KeptAnswer<string>(TimeSpan.FromMinutes(1), askedFor: TimeSpan.FromMilliseconds(200));
    using var release = new ManualResetEventSlim();
    var computed = 0;
    Func<string> Compute(string answer) => () =>
    {
      Interlocked.Increment(ref computed);
      release.Wait();
      return answer;
    };

    Require(!kept.Asked, "An answer never asked for is not worked out ahead.");
    kept.Refresh("k1", "w1", Compute("a1"));
    var waiting = new List<Task<string>>();
    for (var round = 2; round < 12; round++)
    {
      var key = $"k{round}";
      kept.Refresh(key, "w1", Compute($"a{round}"));
      waiting.Add(Task.Run(() => kept.Get(key, "w1", Compute("late"))));
    }

    var newer = Task.Run(() => kept.Get("k20", "w2", Compute("a20")));
    Thread.Sleep(200);
    Require(kept.Computations == 1, $"Requests and refreshes while an answer is worked out start no other ({kept.Computations}).");
    release.Set();
    Require(Task.WaitAll(waiting.ToArray(), TimeSpan.FromSeconds(10)) && waiting.All(task => task.Result == "a1"), "Requests for the same changes of the user take the answer being worked out.");
    Require(newer.Wait(TimeSpan.FromSeconds(10)) && newer.Result == "a20", "A request that needs the user's newer changes gets an answer worked out after them.");
    Require(kept.Computations == 2 && computed == 2, $"One more computation follows for the newer changes ({kept.Computations}).");
    Require(kept.Get("k21", "w2", Compute("stale")) == "a20" && kept.Computations == 2, "A key moved by the engine alone is answered from the answer kept within the pause.");
    Require(kept.Asked, "An answer asked for lately is worked out ahead.");
    Thread.Sleep(300);
    Require(!kept.Asked, "An answer no one asked for a while is no longer worked out ahead.");
  }

  private static void SetAsidePagesFollowOneOrder()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(36);
    var items = new List<string>();
    var strangers = new List<string>();
    for (var index = 0; index < 7; index++)
    {
      var item = library.AddItem($"s{index}", $"2017-0{index + 1}-0{index + 1}T10:00:00");
      items.Add(item);
      strangers.Add(library.AddFace(item, faces.Face($"stranger{index}"), x: 0.5));
    }

    foreach (var face in strangers)
    {
      library.Run("faces.markStranger", new { twins = false }, new[] { face });
    }

    library.Sweep(items.ToArray());
    var queries = library.Queries;
    var all = queries.SetAside("you", 0, 50);
    var paged = queries.SetAside("you", 0, 3)["tiles"]!.AsArray().Concat(queries.SetAside("you", 3, 3)["tiles"]!.AsArray()).Concat(queries.SetAside("you", 6, 3)["tiles"]!.AsArray())
        .Select(tile => tile!["faceId"]!.GetValue<string>());
    Require(all["counts"]!["you"]!.GetValue<int>() == 7 && all["page"]!["total"]!.GetValue<int>() == 7, "The set-aside sheet counts the faces set aside.");
    Require(paged.SequenceEqual(all["tiles"]!.AsArray().Select(tile => tile!["faceId"]!.GetValue<string>())), "The pages of the set-aside sheet follow one order.");
  }

  /// <summary>The set-aside sheet reads every face at once, in pages as large as any people read: more than 500 here.</summary>
  private static void TheSetAsideSheetReadsAPageAsLargeAsAnyPeopleRead()
  {
    const int count = 520;
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(37);
    var items = new List<string>();
    var strangers = new List<string>();
    for (var index = 0; index < count; index++)
    {
      var item = library.AddItem($"a{index}", "2018-05-01T10:00:00");
      items.Add(item);
      strangers.Add(library.AddFace(item, faces.Face($"stranger{index}"), x: 0.5));
    }

    library.Run("faces.markStranger", new { twins = false }, strangers.ToArray());
    library.Sweep(items.ToArray());
    var page = library.Queries.SetAside("you", 0, PeopleQueries.MaxPageSize);
    Require(page["page"]!["total"]!.GetValue<int>() == count, "Every face set aside is counted.");
    Require(page["page"]!["limit"]!.GetValue<int>() == PeopleQueries.MaxPageSize, "A page of the set-aside sheet is as large as any people read.");
    Require(page["tiles"]!.AsArray().Count == count, "One read gives every face set aside.");
  }

  /// <summary>
  /// A person's Places come from the shown places of their non-veiled photos through <see cref="PeopleQueries.Get"/>:
  /// local places roll up to their town, unnamed areas keep their own name, context-only inferred places are ignored,
  /// and excluded, Apple-hidden, hidden-person, sensitivity-hidden, and (under Hide mode) unassessed photos do not count.
  /// </summary>
  private static void APersonsPlacesCountShownPlacesAndOmitHiddenOrUncheckedPhotos()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(177);
    var anna = library.Person("Anna Solberg");
    var hiddenPerson = library.Person("Ben Hidden");

    Place(library, "no:municipality:0301", Town, "Oslo", "Oslo", null);
    Place(library, "local:vika", Local, "Vika", "Vika, Oslo", "no:municipality:0301");
    Place(library, "no:municipality:4601", Town, "Bergen", "Bergen", null);
    Place(library, "unnamed:finse", UnnamedArea, "Photo area near Finse", "Photo area near Finse", null);
    Place(library, "no:municipality:5001", Town, "Trondheim", "Trondheim", null);
    Place(library, "no:municipality:1103", Town, "Stavanger", "Stavanger", null);
    Place(library, "no:municipality:5501", Town, "Tromso", "Tromso", null);
    Place(library, "no:municipality:3301", Town, "Drammen", "Drammen", null);
    Place(library, "no:municipality:4204", Town, "Kristiansand", "Kristiansand", null);
    Place(library, "no:municipality:1508", Town, "Alesund", "Alesund", null);
    Place(library, "no:municipality:1804", Town, "Bodo", "Bodo", null);

    var osloDirect = library.AddItem("oslo-direct", "2022-05-01T10:00:00");
    var osloLocal = library.AddItem("oslo-local", "2022-05-02T10:00:00");
    var bergen = library.AddItem("bergen", "2022-05-03T10:00:00");
    var finse = library.AddItem("finse", "2022-05-04T10:00:00");
    var contextOnly = library.AddItem("context-only", "2022-05-05T10:00:00");
    var leftOut = library.AddItem("left-out", "2022-05-06T10:00:00");
    var appleHidden = library.AddItem("apple-hidden", "2022-05-07T10:00:00");
    var withHiddenPerson = library.AddItem("with-hidden-person", "2022-05-08T10:00:00");
    var sensitiveHidden = library.AddItem("sensitive-hidden", "2022-05-09T10:00:00");
    var uncheckedPhoto = library.AddItem("unchecked", "2022-05-10T10:00:00");
    var uncheckedCleared = library.AddItem("unchecked-cleared", "2022-05-11T10:00:00");

    At(library, osloDirect, "no:municipality:0301");
    At(library, osloLocal, "local:vika");
    At(library, bergen, "no:municipality:4601");
    At(library, finse, "unnamed:finse");
    At(library, contextOnly, "no:municipality:5001", contextOnly: true);
    At(library, leftOut, "no:municipality:1103");
    At(library, appleHidden, "no:municipality:5501");
    At(library, withHiddenPerson, "no:municipality:3301");
    At(library, sensitiveHidden, "no:municipality:4204");
    At(library, uncheckedPhoto, "no:municipality:1508");
    At(library, uncheckedCleared, "no:municipality:1804");

    var allItems = new[]
    {
      osloDirect, osloLocal, bergen, finse, contextOnly, leftOut, appleHidden,
      withHiddenPerson, sensitiveHidden, uncheckedPhoto, uncheckedCleared,
    };
    var annaFaces = allItems.Select(item => library.AddFace(item, faces.Face("anna"), x: 0.35)).ToArray();
    var benFace = library.AddFace(withHiddenPerson, faces.Face("ben"), x: 0.7);
    library.Run("faces.assign", new { personId = anna }, annaFaces);
    library.Run("faces.assign", new { personId = hiddenPerson }, new[] { benFace });
    library.Run("setPersonHidden", new { hidden = true }, new[] { hiddenPerson }, surface: "person_page");
    library.Sweep(allItems);

    static void MarkAssessed(FaceTestLibrary lib, string itemId, string state, bool outOfSight) =>
        lib.Execute(
            """
            INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at)
            VALUES ($id, 1, NULL, 'policy', 'no_faces', 'read', $state, $out, '2026-11-23T10:00:00.000Z');
            """,
            ("$id", itemId),
            ("$state", state),
            ("$out", outOfSight ? 1 : 0));

    foreach (var assessedClear in new[] { osloDirect, osloLocal, bergen, finse, contextOnly, leftOut, appleHidden, withHiddenPerson })
    {
      MarkAssessed(library, assessedClear, "not_sensitive", outOfSight: false);
    }

    MarkAssessed(library, sensitiveHidden, "blurred", outOfSight: true);
    library.Execute("INSERT INTO left_out_photos (minnex_item_id, reason, left_at) VALUES ($id, 'photo', '2026-11-23T10:00:00.000Z');", ("$id", leftOut));
    var appleRevision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", appleHidden));
    library.Execute(
        """
        INSERT INTO apple_photos_records (revision_id, apple_uuid, original_filename, hidden, burst_id, burst_picked, burst_default_pick, favorite, record)
        VALUES ($rev, 'apple-uuid-hidden', 'hidden.jpg', 1, NULL, 0, 0, 0, '{}');
        """,
        ("$rev", appleRevision));
    library.Execute(
        "INSERT INTO sensitive_content_overrides (minnex_item_id, override_state, created_at, updated_at) VALUES ($id, 'not_sensitive', '2026-11-23T10:00:00.000Z', '2026-11-23T10:00:00.000Z');",
        ("$id", uncheckedCleared));

    string[] Places() => library.Queries.Get(anna)!["statistics"]!["places"]!.AsArray()
        .Select(entry => $"{entry!["name"]}:{entry["count"]}")
        .ToArray();

    // Enable sensitivity with Show mode: unassessed photos remain counted, while context-only, excluded, Apple-hidden, hidden-person, and out-of-sight photos do not.
    library.Execute("INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c0', '2026-11-23T10:00:00.000Z'), ('sensitive.flagged', '\"show\"', 'c0', '2026-11-23T10:00:00.000Z');");
    var underShow = Places();
    var expectedUnderShow = new[] { "Oslo:2", "Alesund:1", "Bergen:1", "Bodo:1", "Photo area near Finse:1" };
    Require(underShow.SequenceEqual(expectedUnderShow), $"Under default Show mode, Places returns shown places including unassessed photos and omits context-only and hidden items; got [{string.Join(", ", underShow)}].");

    // Hide mode: unassessed photos without a not_sensitive override are omitted immediately.
    library.Execute("INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.flagged', '\"hide\"', 'c1', '2026-11-23T10:00:00.000Z');");
    var underHide = Places();
    var expectedUnderHide = new[] { "Oslo:2", "Bergen:1", "Bodo:1", "Photo area near Finse:1" };
    Require(underHide.SequenceEqual(expectedUnderHide), $"Under Hide mode, unassessed photos without an override do not count in Places; got [{string.Join(", ", underHide)}].");

    // Showing Apple-hidden photos includes Tromso immediately; restoring Show brings Alesund back.
    library.Execute("INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('apple.hidden', '\"show\"', 'c2', '2026-11-23T10:00:00.000Z');");
    library.Execute("INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.flagged', '\"show\"', 'c3', '2026-11-23T10:00:00.000Z');");
    var withAppleShown = Places();
    var expectedWithAppleShown = new[] { "Oslo:2", "Alesund:1", "Bergen:1", "Bodo:1", "Photo area near Finse:1", "Tromso:1" };
    Require(withAppleShown.SequenceEqual(expectedWithAppleShown), $"Enabling apple.hidden=show and sensitive.flagged=show restores Tromso and Alesund; got [{string.Join(", ", withAppleShown)}].");
  }

  /// <summary>
  /// A person's Places list caps at <see cref="PersonStatistics.MaximumPlaces"/> entries, ordered most photos first with
  /// alphabetical ties.
  /// </summary>
  private static void APersonsPlacesAreCappedAtTenOrderedByCountThenName()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(178);
    var anna = library.Person("Anna Traveller");
    var items = new List<string>();
    var annaFaces = new List<string>();
    for (var index = 0; index < 12; index++)
    {
      var placeId = $"town:{index:D2}";
      var label = $"Town-{index:D2}";
      Place(library, placeId, Town, label, label, null);
      var copies = index == 11 ? 3 : index == 10 ? 2 : 1;
      for (var copy = 0; copy < copies; copy++)
      {
        var item = library.AddItem($"p{index}_{copy}", $"2023-01-{(index + 1):D2}T10:0{copy}:00");
        At(library, item, placeId);
        items.Add(item);
        annaFaces.Add(library.AddFace(item, faces.Face("anna")));
      }
    }

    library.Run("faces.assign", new { personId = anna }, annaFaces.ToArray());
    library.Sweep(items.ToArray());

    var places = library.Queries.Get(anna)!["statistics"]!["places"]!.AsArray()
        .Select(entry => $"{entry!["name"]}:{entry["count"]}")
        .ToArray();
    var expected = new[]
    {
      "Town-11:3", "Town-10:2",
      "Town-00:1", "Town-01:1", "Town-02:1", "Town-03:1", "Town-04:1", "Town-05:1", "Town-06:1", "Town-07:1",
    };
    Require(places.Length == PersonStatistics.MaximumPlaces && places.SequenceEqual(expected), $"Places caps at {PersonStatistics.MaximumPlaces} entries ordered by count descending then name ascending; got [{string.Join(", ", places)}].");
  }

  /// <summary>
  /// Suggested faces for a person include a runner-up <c>looksLike</c> object when another active, non-hidden,
  /// non-rejected person reaches at least 0.35 likeness, and omit it when below 0.35, hidden, or rejected.
  /// </summary>
  private static void SuggestionsIncludeRunnerUpLooksLikeWhenCloseAndNotHiddenOrRejected()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(259);
    // Maja looks somewhat like Anna (0.48) so a face between Anna and Maja is suggested for Anna with Maja as runner-up >= 0.35.
    faces.LookAlike("maja", "anna", 0.48);
    faces.LookAlike("anna-only", "anna", 0.56);
    var anna = library.Person("Anna Berg");
    var maja = library.Person("Maja Holm");
    var items = new List<string>();
    var annaFaces = new List<string>();
    var majaFaces = new List<string>();
    for (var i = 0; i < 6; i++)
    {
      var itemA = library.AddItem($"a{i}", $"2021-01-{(i + 1):D2}T10:00:00");
      items.Add(itemA);
      annaFaces.Add(library.AddFace(itemA, faces.Face("anna", 0.02)));
      var itemM = library.AddItem($"m{i}", $"2021-02-{(i + 1):D2}T10:00:00");
      items.Add(itemM);
      majaFaces.Add(library.AddFace(itemM, faces.Face("maja", 0.02)));
    }

    // One unassigned face leaning toward Anna while still close to Maja (>= 0.35), and one close only to Anna.
    var sharedItem = library.AddItem("shared-sugg", "2022-05-01T10:00:00");
    items.Add(sharedItem);
    var sharedRaw = faces.Face("anna", 0.01).Zip(faces.Face("maja", 0.01), (x, y) => x * 0.72f + y * 0.52f).ToArray();
    var sharedNorm = MathF.Sqrt(sharedRaw.Sum(v => v * v));
    var sharedVec = sharedRaw.Select(v => (sbyte)Math.Clamp((int)Math.Round(v / sharedNorm * 127f), -127, 127)).ToArray();

    var sharedFace = library.AddFace(sharedItem, sharedVec);

    var pureItem = library.AddItem("pure-sugg", "2022-05-02T10:00:00");
    items.Add(pureItem);
    var pureFace = library.AddFace(pureItem, faces.Face("anna-only", 0.01));

    library.Run("faces.assign", new { personId = anna }, annaFaces.ToArray());
    library.Run("faces.assign", new { personId = maja }, majaFaces.ToArray());
    library.Sweep(items.ToArray());

    JsonNode? TileOf(string faceId) => library.Queries.Suggestions(anna)!["tiles"]!.AsArray()
        .SingleOrDefault(entry => entry!["faceId"]!.GetValue<string>() == faceId);

    var sharedTile = TileOf(sharedFace);
    Require(sharedTile is not null, "The Anna-leaning face is suggested for Anna.");
    Require(sharedTile!["looksLike"] is JsonObject runner && runner["personId"]!.GetValue<string>() == maja && runner["likeness"]!.GetValue<double>() >= 0.35,
        $"Expected Maja as runner-up >= 0.35, got {sharedTile["looksLike"]?.ToJsonString() ?? "null"}.");

    var pureTile = TileOf(pureFace);
    Require(pureTile is not null, "The pure Anna face is suggested for Anna.");
    Require(pureTile!["looksLike"] is null || pureTile["looksLike"]!["likeness"]!.GetValue<double>() >= 0.35,
        "Any emitted runner-up meets the 0.35 threshold.");

    // Hiding Maja omits her from looksLike.
    library.Run("setPersonHidden", new { hidden = true }, [maja]);
    Require(TileOf(sharedFace)!["looksLike"] is null, "A hidden person is never emitted as a suggested runner-up.");

    // Unhiding Maja restores her; rejecting Maja on that face omits her again.
    library.Run("setPersonHidden", new { hidden = false }, [maja]);
    Require(TileOf(sharedFace)!["looksLike"]?["personId"]?.GetValue<string>() == maja, "Unhiding restores the runner-up.");
    library.Run("faces.takeAway", new { personId = maja }, [sharedFace]);
    Require(TileOf(sharedFace)!["looksLike"] is null, "A rejected person is never emitted as a suggested runner-up.");
  }

  /// <summary>
  /// During import, metadata extraction runs ahead of thumbnail generation: portraits must pick a photo that
  /// already has a thumbnail, return null (clean initial avatar) when none of a person's photos have thumbnails yet,
  /// automatically gain a portrait once a thumbnail arrives without rebuilding face learning, and never deal
  /// un-thumbnailed faces into UnknownGroups, Suggested, or NextReviewBatch.
  /// </summary>
  private static void PortraitsAndReviewPreferThumbnailedPhotosAndRefreshWhenThumbnailsArrive()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(293);

    // Person A ("Tjalve"): one smaller face WITH a thumbnail, plus one metadata-only region with a higher-scoring box WITHOUT a thumbnail.
    var thumbItem = library.AddItem("tjalve-thumb", "2020-06-01T12:00:00");
    var thumbFace = library.AddFace(thumbItem, faces.Face("tjalve", 0.01), x: 0.5, y: 0.4, w: 0.12, h: 0.15);
    var metaOnlyItem = library.AddItem("tjalve-meta", "2024-06-01T12:00:00");
    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      var revThumb = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", thumbItem));
      var revMeta = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", metaOnlyItem));
      EmbeddedPersonNames.Replace(command, revThumb, new[] { new EmbeddedPersonName("Tjalve Aarflot", EmbeddedPersonNames.FileSource, new FaceBox(0.5, 0.4, 0.12, 0.15)) });
      EmbeddedPersonNames.Replace(command, revMeta, new[] { new EmbeddedPersonName("Tjalve Aarflot", EmbeddedPersonNames.FileSource, new FaceBox(0.5, 0.4, 0.45, 0.45)) });
    }

    // Person B ("Olav"): ONLY has a metadata-only photo with no thumbnail yet.
    var olavItem = library.AddItem("olav-meta", "2024-07-01T12:00:00");
    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      var revOlav = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", olavItem));
      EmbeddedPersonNames.Replace(command, revOlav, new[] { new EmbeddedPersonName("Olav Aas", EmbeddedPersonNames.FileSource, new FaceBox(0.5, 0.4, 0.35, 0.35)) });
    }

    // Unnamed cluster whose thumbnails were removed: must not appear in UnknownGroups or NextReviewBatch.
    var ghostA = library.AddItem("ghost-a", "2023-01-01T10:00:00");
    var ghostB = library.AddItem("ghost-b", "2023-02-01T10:00:00");
    library.AddFace(ghostA, faces.Face("ghost", 0.01));
    library.AddFace(ghostB, faces.Face("ghost", 0.01));
    library.Execute("DELETE FROM thumbnail_artifacts WHERE revision_id IN (SELECT shown_revision_id FROM minnex_items WHERE id IN ($a, $b));", ("$a", ghostA), ("$b", ghostB));

    library.Sweep(thumbItem, metaOnlyItem, olavItem, ghostA, ghostB);
    var tjalve = library.Scalar<string>("SELECT id FROM persons WHERE name = 'Tjalve Aarflot';");
    var olav = library.Scalar<string>("SELECT id FROM persons WHERE name = 'Olav Aas';");

    JsonNode PersonEntry(string id) => library.Queries.List(null, false, false, 0, 20)["people"]!.AsArray()
        .Single(entry => entry!["id"]!.GetValue<string>() == id)!;

    var tjalveBefore = PersonEntry(tjalve);
    Require(tjalveBefore["photoCount"]!.GetValue<int>() == 2, "Metadata-only photos still count toward photoCount.");
    Require(tjalveBefore["portrait"]?["faceId"]?.GetValue<string>() == thumbFace,
        $"Portrait must pick the thumbnailed face instead of the higher-scoring un-thumbnailed metadata region, got {tjalveBefore["portrait"]?.ToJsonString() ?? "null"}.");

    var olavBefore = PersonEntry(olav);
    Require(olavBefore["photoCount"]!.GetValue<int>() == 1, "Olav still appears in Everyone with photoCount 1.");
    Require(olavBefore["portrait"] is null, $"Person with zero thumbnails gets portrait=null, got {olavBefore["portrait"]?.ToJsonString()}.");

    // Un-thumbnailed unknown group must not be dealt into UnknownGroups or NextReviewBatch.
    var groupsBefore = library.Queries.UnknownGroups(1, 0, 20, 4)["groups"]!.AsArray();
    Require(groupsBefore.Count == 0, $"Un-thumbnailed unknown faces must not appear in UnknownGroups, got {groupsBefore.Count}.");
    var batchBefore = library.Queries.NextReviewBatch(20)!;
    Require(batchBefore["kind"]!.GetValue<string>() == "empty", $"Un-thumbnailed faces must not be dealt by NextReviewBatch, got {batchBefore.ToJsonString()}.");

    // Once Generate Thumbnails finishes Olav's photo and the ghost cluster, portraits and review groups appear automatically.
    library.AddThumbnail(olavItem, "medium");
    var olavAfter = PersonEntry(olav);
    Require(olavAfter["portrait"]?["minnexItemId"]?.GetValue<string>() == olavItem,
        $"Olav gains a portrait once a thumbnail arrives without a PeopleGeneration rebuild, got {olavAfter["portrait"]?.ToJsonString() ?? "null"}.");

    library.AddThumbnail(ghostA, "large");
    library.AddThumbnail(ghostB, "large");
    var groupsAfter = library.Queries.UnknownGroups(1, 0, 20, 4)["groups"]!.AsArray();
    Require(groupsAfter.Count == 1, $"Once thumbnails arrive, the unknown group becomes visible in UnknownGroups ({groupsAfter.Count}).");
    var batchAfter = library.Queries.NextReviewBatch(20)!;
    Require(batchAfter["kind"]!.GetValue<string>() != "empty", $"Once thumbnails arrive, NextReviewBatch deals the review batch, got {batchAfter.ToJsonString()}.");
  }

  private static void ReadCropSourceFallsBackToMediumThumbnailAndThumbnailQueryUsesCoveringIndex()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(311);
    var item = library.AddItem("med-only", "2024-03-01T10:00:00");
    var face = library.AddFace(item, faces.Face("med", 0.01));
    library.Execute("DELETE FROM thumbnail_artifacts;");
    library.AddThumbnail(item, "medium", filePath: "thumbs/med_only.jpg");

    using (var connection = library.Open())
    {
      var crop = PeopleEndpoints.ReadCropSource(connection, face, string.Empty);
      Require(crop.Refusal is null && crop.Tier is not null && crop.Tier.EndsWith("med_only.jpg", StringComparison.Ordinal),
          $"ReadCropSource falls back to medium thumbnail when large is absent, got {crop.Tier ?? "null"}.");

      // Verify EXPLAIN QUERY PLAN for ReadItemsWithThumbnails uses covering index on thumbnail_artifacts and idx_faces_item with zero table scans.
      using var planCmd = connection.CreateCommand();
      planCmd.CommandText = """
          EXPLAIN QUERY PLAN
          WITH wanted(id) AS (SELECT DISTINCT value FROM json_each($ids))
          SELECT w.id
          FROM wanted AS w
          LEFT JOIN minnex_item_aliases AS a ON a.alias_id = w.id
          JOIN minnex_items AS m ON m.id = COALESCE(a.minnex_item_id, w.id)
          WHERE EXISTS (
            SELECT 1 FROM thumbnail_artifacts AS ta
            WHERE ta.revision_id = m.shown_revision_id AND ta.size_tier IN ('large', 'medium')
          )
          OR EXISTS (
            SELECT 1 FROM faces AS f
            JOIN thumbnail_artifacts AS fta ON fta.revision_id = f.revision_id AND fta.size_tier IN ('large', 'medium')
            WHERE f.minnex_item_id IN (w.id, m.id) AND f.state = 'current'
          );
          """;
      planCmd.Parameters.AddWithValue("$ids", $"[\"{item}\"]");
      var lines = new List<string>();
      using (var reader = planCmd.ExecuteReader())
      {
        while (reader.Read())
        {
          lines.Add(reader.GetString(3));
        }
      }

      var joined = string.Join(" | ", lines);
      Require(lines.Any(line => line.Contains("thumbnail_artifacts", StringComparison.Ordinal) && line.Contains("COVERING INDEX", StringComparison.Ordinal)),
          $"thumbnail_artifacts lookup must use COVERING INDEX, got: {joined}");
      Require(!lines.Any(line => line.Contains("SCAN thumbnail_artifacts", StringComparison.Ordinal)
              || line.Contains("SCAN minnex_items", StringComparison.Ordinal)
              || line.Contains("SCAN faces", StringComparison.Ordinal)),
          $"thumbnail availability query must never full-scan minnex_items, faces, or thumbnail_artifacts, got: {joined}");
    }
  }

  private static void PersonStatisticsPlacesIncludePlaceIdAndSuggestionsIncludeLikenessAndHighConfidence()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(317);
    var anna = library.Person("Anna");
    var annaFaces = new List<string>();
    var items = new List<string>();
    for (var i = 0; i < 6; i++)
    {
      var item = library.AddItem($"ref{i}", $"2022-05-0{i + 1}T10:00:00");
      items.Add(item);
      annaFaces.Add(library.AddFace(item, faces.Face("anna", noise: 0.02 + (i * 0.005))));
    }

    var suggItem = library.AddItem("sugg", "2022-06-10T10:00:00");
    items.Add(suggItem);
    var suggFace = library.AddFace(suggItem, faces.Face("anna", noise: 0.03));
    library.Run("faces.assign", new { personId = anna }, annaFaces.ToArray());

    library.Execute("""
        INSERT INTO places (id, level, kind, label, name, parent_id, country, country_code, updated_at) VALUES
          ('place_no', 'country', 'named', 'Norway', 'Norway', NULL, 'Norway', 'NO', '2026-06-01T00:00:00Z'),
          ('place_oslo', 'town', 'named', 'Oslo', 'Oslo', 'place_no', 'Norway', 'NO', '2026-06-01T00:00:00Z'),
          ('place_grunerlokka', 'local', 'named', 'Grünerløkka', 'Grünerløkka, Oslo', 'place_oslo', 'Norway', 'NO', '2026-06-01T00:00:00Z');
        INSERT INTO item_places (minnex_item_id, latitude, longitude, place_id, place_source, own_position, context_only, inputs, stage_version, derived_by, derived_at) VALUES
          ($i0, 59.92, 10.76, 'place_grunerlokka', 'gps', 1, 0, 'x', 1, 'name_places', '2026-06-01T00:00:00Z'),
          ($i1, 59.91, 10.75, 'place_oslo', 'gps', 1, 0, 'x', 1, 'name_places', '2026-06-01T00:00:00Z');
        """, ("$i0", items[0]), ("$i1", items[1]));

    library.Sweep(items.ToArray());
    var person = library.Queries.Get(anna)!;
    var places = person["statistics"]!["places"]!.AsArray();
    Require(places.Count == 1
        && places[0]!["id"]!.GetValue<string>() == "place_oslo"
        && places[0]!["name"]!.GetValue<string>() == "Oslo"
        && places[0]!["count"]!.GetValue<int>() == 2,
        $"statistics.places must expose resolved town placeId alongside name and count: {places.ToJsonString()}.");

    var suggestions = library.Queries.Suggestions(anna)!["tiles"]!.AsArray();
    var hit = suggestions.Single(t => t!["faceId"]!.GetValue<string>() == suggFace)!;
    Require(hit["likeness"] is not null && hit["likeness"]!.GetValue<double>() >= 0.45,
        $"people.suggestions must expose likeness >= 0.45: {hit.ToJsonString()}.");
    Require(hit["highConfidence"]?.GetValue<bool>() == true,
        $"Strong uncontested suggestion must carry highConfidence = true: {hit.ToJsonString()}.");
  }

  /// <summary>
  /// <c>people.suggestions</c> bounds each page to <see cref="PeopleQueries.MaxSuggestionTiles"/>, exposes
  /// <c>offset</c>/<c>limit</c> paging so every tile past 200 is reachable, and computes full runner-up
  /// <c>looksLike</c> and <c>highConfidence</c> on later pages (never omitting runner-up checks on tile 201+).
  /// </summary>
  private static void SuggestionsMaterializesAllTilesPastMaxSuggestionTiles()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(416);
    var anna = library.Person("Anna");
    var ben = library.Person("Ben");
    var annaFaces = new List<string>();
    var benFaces = new List<string>();
    var items = new List<string>();
    var annaBase = faces.Face("anna", noise: 0.0);
    var benBase = faces.Face("ben", noise: 0.0);
    for (var i = 0; i < 4; i++)
    {
      var itemA = library.AddItem($"refA{i}", $"2022-01-0{i + 1}T10:00:00");
      items.Add(itemA);
      annaFaces.Add(library.AddFace(itemA, faces.Face("anna", noise: 0.01 + (i * 0.004))));
      var itemB = library.AddItem($"refB{i}", $"2022-02-0{i + 1}T10:00:00");
      items.Add(itemB);
      benFaces.Add(library.AddFace(itemB, faces.Face("ben", noise: 0.01 + (i * 0.004))));
    }

    library.Run("faces.assign", new { personId = anna }, annaFaces.ToArray());
    library.Run("faces.assign", new { personId = ben }, benFaces.ToArray());

    // 200 strong uncontested Anna suggestions (fill page 1) + 5 lower-likeness Anna/Ben blend suggestions (page 2).
    const int strongCount = PeopleQueries.MaxSuggestionTiles;
    const int contestedCount = 5;
    const int totalSuggested = strongCount + contestedCount;
    for (var i = 0; i < strongCount; i++)
    {
      var item = library.AddItem($"sugg{i:D3}", $"2023-01-01T10:{i / 60:D2}:{i % 60:D2}");
      items.Add(item);
      library.AddFace(item, faces.Face("anna", noise: 0.015 + ((i % 7) * 0.002)));
    }

    // Create 5 blends that lean Anna (~0.74) with Ben clearly above 0.35 (~0.67, margin ~0.07 >= 0.05) so they rank after
    // the 200 near-exact Anna faces and land on page 2 while still passing Anna's suggestion floor.
    static sbyte[] Blend(sbyte[] a, float wa, sbyte[] b, float wb)
    {
      var v = new float[a.Length];
      for (var d = 0; d < a.Length; d++)
      {
        v[d] = (a[d] * wa) + (b[d] * wb);
      }

      var stored = new sbyte[a.Length];
      Int8EmbeddingSet.Quantize(v, stored);
      return stored;
    }

    var contestedFaceIds = new HashSet<string>(StringComparer.Ordinal);
    for (var i = 0; i < contestedCount; i++)
    {
      var item = library.AddItem($"contested{i:D2}", $"2023-06-01T10:00:{i:D2}");
      items.Add(item);
      contestedFaceIds.Add(library.AddFace(item, Blend(annaBase, 0.74f + (i * 0.002f), benBase, 0.67f - (i * 0.002f))));
    }

    library.Sweep(items.ToArray());

    var page1 = library.Queries.Suggestions(anna, 0, PeopleQueries.MaxSuggestionTiles)!;
    var page1Tiles = page1["tiles"]!.AsArray();
    Require(page1["tileCount"]!.GetValue<int>() == totalSuggested
        && page1["page"]!["offset"]!.GetValue<int>() == 0
        && page1["page"]!["limit"]!.GetValue<int>() == PeopleQueries.MaxSuggestionTiles
        && page1["page"]!["total"]!.GetValue<int>() == totalSuggested
        && page1Tiles.Count == PeopleQueries.MaxSuggestionTiles,
        $"Page 1 must be bounded to {PeopleQueries.MaxSuggestionTiles} tiles while reporting total {totalSuggested}: {page1["page"]}.");

    var page2 = library.Queries.Suggestions(anna, PeopleQueries.MaxSuggestionTiles, PeopleQueries.MaxSuggestionTiles)!;
    var page2Tiles = page2["tiles"]!.AsArray();
    Require(page2["page"]!["offset"]!.GetValue<int>() == PeopleQueries.MaxSuggestionTiles
        && page2["page"]!["total"]!.GetValue<int>() == totalSuggested
        && page2Tiles.Count == contestedCount,
        $"Page 2 must return the remaining {contestedCount} tiles (got {page2Tiles.Count}).");

    foreach (var node in page2Tiles)
    {
      var tile = node!.AsObject();
      var faceId = tile["faceId"]!.GetValue<string>();
      Require(contestedFaceIds.Contains(faceId), $"Page 2 tile {faceId} should be one of the lower-ranked blended faces.");
      Require(tile["looksLike"]?["personId"]?.GetValue<string>() == ben
          && tile["looksLike"]!["likeness"]!.GetValue<double>() >= 0.50,
          $"Page 2 tile {faceId} must still compute runner-up looksLike for Ben: {tile.ToJsonString()}.");
    }
  }
}
