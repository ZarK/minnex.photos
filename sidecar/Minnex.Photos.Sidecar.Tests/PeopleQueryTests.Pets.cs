using System.Globalization;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.People;
using static Minnex.Photos.Sidecar.PlaceLevels;

/// <summary>
/// The people queries for pets (issue #74): a pet reads as a person, with often with, places and years; a person's places
/// fill; the naming counts and the set-aside counts sum people's and animals' faces and say the animals' part; "Is this…?"
/// lists pets beside people with the totals per kind.
/// </summary>
internal static partial class PeopleQueryTests
{
  private static void PetQueries()
  {
    APetReadsAsAPersonWithOftenWithPlacesAndYears();
    NamingCountsAndTheSetAsideCountTheAnimalsApart();
    SuggestedListsPetsBesidePeopleWithTheTotalsPerKind();
    TheCropOfAnAnimalIsWiderAndKeepsTheHidingChecks();
    AHiddenPetNamedInAFileCountsAsThePetsRouteDoes();
  }

  /// <summary>
  /// The pet an Apple Photos record names, with no species and no face, counts the photos that name it on the People
  /// page, on its page and on the pets route alike, shown and hidden.
  /// </summary>
  private static void AHiddenPetNamedInAFileCountsAsThePetsRouteDoes()
  {
    var record = Path.Combine(FingerprintRepositoryTestSupport.FindRepoRoot(AppContext.BaseDirectory), "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "osxphotos", "generated", "pet-face.osxphotos.json");
    using var library = new FaceTestLibrary();
    var photos = new[] { library.AddItem("king1", "2020-05-01T10:00:00"), library.AddItem("king2", "2020-05-08T10:00:00") };
    foreach (var photo in photos)
    {
      var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", photo));
      using var connection = library.Open();
      using var command = connection.CreateCommand();
      EmbeddedPersonNames.Replace(command, revision, EmbeddedPersonNames.Of(OsxPhotosTests.EvidenceOf(record, "pet-face.jpg")));
    }

    library.Sweep(photos);
    var king = library.Scalar<string>("SELECT id FROM persons WHERE name = 'King';");
    string Counts() =>
        $"{library.Queries.ListPets(0, 10)["people"]![0]!["photoCount"]}/{library.Queries.Get(king)!["statistics"]!["photoCount"]}/{new PetQueries(library.Path).Get(king)!["photoCount"]}";
    Require(Counts() == "2/2/2", $"The People page, the pet's page and the pets route count the same photos ({Counts()}).");
    library.Run("setPersonHidden", new { hidden = true }, new[] { king }, surface: "people_page");
    library.People.RunPending();
    var route = new PetQueries(library.Path).Get(king)!["photoCount"]!.GetValue<int>();
    Require(Counts() == $"{route}/{route}/{route}", $"Hidden, the pet counts as the pets route does ({Counts()}).");
  }

  private const string Now = "2026-11-23T10:00:00.000Z";

  private static void Place(FaceTestLibrary library, string id, string level, string label, string name, string? parent) =>
      library.Execute(
          "INSERT INTO places (id, level, kind, label, name, parent_id, country, country_code, updated_at) VALUES ($id, $level, $kind, $label, $name, $parent, $country, $code, $now);",
          ("$id", id),
          ("$level", level),
          ("$kind", level == PlaceLevels.UnnamedArea ? "unnamed_area" : "named"),
          ("$label", label),
          ("$name", name),
          ("$parent", parent),
          ("$country", level == PlaceLevels.UnnamedArea ? "Unnamed areas" : "Norway"),
          ("$code", level == PlaceLevels.UnnamedArea ? null : "NO"),
          ("$now", Now));

  private static void At(FaceTestLibrary library, string minnexItemId, string placeId, bool contextOnly = false) =>
      library.Execute(
          """
          INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, inputs, stage_version, derived_by, derived_at)
          VALUES ($id, 59.9, 10.7, $source, $own, $context, $place, '{}', 1, 'name_places', $now);
          """,
          ("$id", minnexItemId),
          ("$source", contextOnly ? "coarse_timeline" : "gps"),
          ("$own", contextOnly ? 0 : 1),
          ("$context", contextOnly ? 1 : 0),
          ("$place", placeId),
          ("$now", Now));

  /// <summary>
  /// A pet reads in the person shape: its photos (put with it), the people it is often with, its places (the town of
  /// each photo's place, else the place's own name: "Photo area near Finse" with no town above it), its years, and its
  /// owners by their short names. A person's Places fill the same way, and a pet is among the people they are often with.
  /// </summary>
  private static void APetReadsAsAPersonWithOftenWithPlacesAndYears()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(90);
    var anna = library.Person("Anna Dahl");
    var mimi = library.Run("pets.create", new { name = "Mimi", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Run("links.add", new { kind = "owner" }, new[] { anna, mimi }, surface: "person_page");
    Place(library, "no:municipality:0301", PlaceLevels.Town, "Oslo", "Oslo", null);
    Place(library, "local:vika", Local, "Vika", "Vika, Oslo", "no:municipality:0301");
    Place(library, "unnamed:finse", PlaceLevels.UnnamedArea, "Photo area near Finse", "Photo area near Finse", null);
    var a = library.AddItem("a", "2021-05-01T10:00:00");
    var b = library.AddItem("b", "2022-05-01T10:00:00");
    var c = library.AddItem("c", "2022-06-01T10:00:00");
    var d = library.AddItem("d", "2022-07-01T10:00:00");
    var e = library.AddItem("e", "2023-01-01T10:00:00");
    At(library, a, "local:vika");
    At(library, b, "local:vika");
    At(library, c, "unnamed:finse");
    At(library, e, "no:municipality:0301");
    library.Run("pets.addPhotos", new { petId = mimi }, new[] { a, b, c, d }, surface: "people_page");
    var annaFaces = new[] { a, b, e }.Select(item => library.AddFace(item, faces.Face("anna"))).ToArray();
    library.Run("faces.assign", new { personId = anna }, annaFaces);
    library.Sweep(a, b, c, d, e);

    var pet = library.Queries.Get(mimi)!;
    var statistics = pet["statistics"]!;
    Require(pet["kind"]!.GetValue<string>() == "animal" && pet["owners"]![0]!["personId"]!.GetValue<string>() == anna && pet["owners"]![0]!["shortName"]!.GetValue<string>() == "Anna", $"A pet reads with its kind and its owners by their short names ({pet["owners"]!.ToJsonString()}).");
    Require(statistics["photoCount"]!.GetValue<int>() == 4, $"A pet's photos are the photos put with it ({statistics["photoCount"]}).");
    Require(statistics["oftenWith"]!.AsArray().Select(entry => $"{entry!["personId"]}:{entry["count"]}").SequenceEqual(new[] { $"{anna}:2" }), $"A pet is often with the people of its photos ({statistics["oftenWith"]!.ToJsonString()}).");
    Require(statistics["places"]!.AsArray().Select(entry => $"{entry!["name"]}:{entry["count"]}").SequenceEqual(new[] { "Oslo:2", "Photo area near Finse:1" }), $"A pet's places are the towns of its photos, else the place's own name ({statistics["places"]!.ToJsonString()}).");
    Require(statistics["years"]!.AsArray().Select(entry => $"{entry!["year"]}:{entry["count"]}").SequenceEqual(new[] { "2021:1", "2022:3" }), $"A pet's years count its photos ({statistics["years"]!.ToJsonString()}).");

    var person = library.Queries.Get(anna)!["statistics"]!;
    Require(person["places"]!.AsArray().Select(entry => $"{entry!["name"]}:{entry["count"]}").SequenceEqual(new[] { "Oslo:3" }), $"A person's Places fill from the towns of their photos ({person["places"]!.ToJsonString()}).");
    Require(person["oftenWith"]!.AsArray().Any(entry => entry!["personId"]!.GetValue<string>() == mimi && entry["count"]!.GetValue<int>() == 2), "A person is often with their pet.");
  }

  /// <summary>
  /// The naming counts sum the faces of every set; the set-aside counts say the part of them that are animals' faces;
  /// the set-aside sheet lists an animal face the user does not know beside a person's.
  /// </summary>
  private static void NamingCountsAndTheSetAsideCountTheAnimalsApart()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(91, FaceLearningSet.AnimalDimensions);
    var people = new SyntheticFaces(92);
    var catItem = library.AddItem("cat", "2021-05-01T10:00:00");
    var cat = library.AddAnimalFace(catItem, "cat", animals.Face("stray"));
    var personItem = library.AddItem("person", "2021-05-02T10:00:00");
    var stranger = library.AddFace(personItem, people.Face("stranger"));
    library.Sweep(catItem, personItem);
    library.Run("faces.markStranger", null, new[] { cat, stranger });
    var naming = library.Queries.List(null, false, false, 0, 10)["naming"]!;
    Require(naming["setAsideByUser"]!.GetValue<int>() == 2 && naming["setAsideAnimalsByUser"]!.GetValue<int>() == 1 && naming["setAsideAnimalsAsLookAlikes"]!.GetValue<int>() == 0, $"The set-aside counts sum the sets and give the animals' part ({naming.ToJsonString()}).");
    Require(naming["people"]!.GetValue<int>() == 0, "The people count counts persons only.");
    var aside = library.Queries.SetAside("you", 0, 10);
    Require(aside["tiles"]!.AsArray().Select(tile => tile!["faceId"]!.GetValue<string>()).Order(StringComparer.Ordinal).SequenceEqual(new[] { cat, stranger }.Order(StringComparer.Ordinal)), "The set-aside sheet lists the animal face set aside beside the person's.");
    // Each tile says its kind and species, so the sheet names an animal's faces with pets of its species.
    var kinds = aside["tiles"]!.AsArray().ToDictionary(tile => tile!["faceId"]!.GetValue<string>(), tile => $"{tile!["kind"]?.GetValue<string>()}/{tile["species"]?.GetValue<string>()}");
    Require(kinds[cat] == "animal/cat" && kinds[stranger] == "person/", $"A set-aside tile carries its kind and species ({string.Join(", ", kinds)}).");
  }

  /// <summary>
  /// "Is this…?" lists a pet with faces that may be it beside a person, each with its kind, and counts the whole list per
  /// kind (<c>totals</c>), not only the entries read.
  /// </summary>
  private static void SuggestedListsPetsBesidePeopleWithTheTotalsPerKind()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(93, FaceLearningSet.AnimalDimensions);
    animals.LookAlike("mimi-like", "mimi", 0.7);
    var people = new SyntheticFaces(94);
    library.Run("settings.set", new { key = "faces.autoNaming", value = "off" }, surface: "settings");
    var mimi = library.Run("pets.create", new { name = "Mimi", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var anna = library.Person("Anna");
    var items = new List<string>();
    var references = new List<string>();
    for (var index = 0; index < 3; index++)
    {
      var item = library.AddItem($"ref{index}", $"2021-0{index + 1}-01T10:00:00");
      library.AddAnimalFace(item, "cat", animals.Face("mimi", 0.005));
      references.Add(item);
      items.Add(item);
      var withAnna = library.AddItem($"anna{index}", $"2021-0{index + 1}-02T10:00:00");
      library.Run("faces.assign", new { personId = anna }, new[] { library.AddFace(withAnna, people.Face("anna")) });
      items.Add(withAnna);
    }

    library.Run("pets.addPhotos", new { petId = mimi }, references.ToArray(), surface: "people_page");
    var maybeMimi = library.AddItem("maybe-mimi", "2021-06-01T10:00:00");
    library.AddAnimalFace(maybeMimi, "cat", animals.Face("mimi-like", 0.005));
    var maybeAnna = library.AddItem("maybe-anna", "2021-06-02T10:00:00");
    library.AddFace(maybeAnna, people.Face("anna"));
    items.Add(maybeMimi);
    items.Add(maybeAnna);
    library.Sweep([.. items]);
    var suggested = PeopleSuggestionQueries.Of(library.Path, library.People, library.Queries).Suggested(0, 1, 4, null);
    Require(suggested["total"]!.GetValue<int>() == 2 && suggested["totals"]!["person"]!.GetValue<int>() == 1 && suggested["totals"]!["animal"]!.GetValue<int>() == 1, $"\"Is this…?\" counts the people and the pets of the whole list ({suggested.ToJsonString()}).");
    var all = PeopleSuggestionQueries.Of(library.Path, library.People, library.Queries).Suggested(0, 10, 4, null)["people"]!.AsArray();
    Require(all.Any(entry => entry!["personId"]!.GetValue<string>() == mimi && entry["kind"]!.GetValue<string>() == "animal") && all.Any(entry => entry!["personId"]!.GetValue<string>() == anna && entry["kind"]!.GetValue<string>() == "person"), "A pet is listed beside a person, each with its kind.");
    var facesToConfirm = library.Queries.List(null, false, false, 0, 10)["naming"]!["facesToConfirm"]!.GetValue<int>();
    Require(facesToConfirm == 2, $"The faces to confirm count a pet's faces and a person's ({facesToConfirm}).");
  }

  /// <summary>
  /// The crop of an animal face is 1.24 times its box's larger side, a person's face 1.6 times; an animal face in a photo
  /// a hidden pet veils is not served.
  /// </summary>
  private static void TheCropOfAnAnimalIsWiderAndKeepsTheHidingChecks()
  {
    Require(Math.Abs(PeopleEndpoints.CropSideOverAnimal - 1.24) < 1e-9 && Math.Abs(PeopleEndpoints.CropSideOverFace - 1.6) < 1e-9, "An animal's crop is 1.24 times its box, a person's face 1.6 times.");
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

      var box = new FaceBox(0.5, 0.5, 0.3, 0.3);
      using var animal = NetVips.Image.NewFromBuffer(PeopleEndpoints.CropPicture(tier, box, 96, 0, PeopleEndpoints.CropSideOverAnimal));
      using var whole = NetVips.Image.NewFromFile(tier);
      var side = (int)Math.Round(Math.Max(box.Width * whole.Width, box.Height * whole.Height) * PeopleEndpoints.CropSideOverAnimal);
      using var cut = whole.Crop((int)Math.Round((box.CenterX * whole.Width) - (side / 2.0)), (int)Math.Round((box.CenterY * whole.Height) - (side / 2.0)), side, side);
      using var expected = cut.Resize(96 / (double)side, kernel: NetVips.Enums.Kernel.Lanczos3);
      using var difference = (animal - expected).Abs();
      Require(animal.Width == 96 && difference.Avg() < 4, $"An animal's crop is cut at 1.24 times its box (mean difference {difference.Avg():F1}).");
    }
    finally
    {
      Directory.Delete(folder, recursive: true);
    }

    // The crop route reads its source with the same hiding checks for both kinds.
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(95, FaceLearningSet.AnimalDimensions);
    var people = new SyntheticFaces(96);
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var photo = library.AddItem("crop", "2021-05-01T10:00:00");
    var dog = library.AddAnimalFace(photo, "dog", animals.Face("rex"));
    var person = library.AddFace(photo, people.Face("anna"), x: 0.2);
    library.Execute("INSERT INTO item_sensitivity (minnex_item_id, assessed, policy_id, faces, detector, out_of_sight, assessed_at, state) VALUES ($id, 1, 'p', 'no_faces', 'read', 0, '2026-01-01T00:00:00Z', 'not_sensitive');", ("$id", photo));
    library.Run("pets.addPhotos", new { petId = rex }, new[] { photo }, surface: "people_page");
    using (var connection = library.Open())
    {
      var ofDog = PeopleEndpoints.ReadCropSource(connection, dog, string.Empty);
      var ofPerson = PeopleEndpoints.ReadCropSource(connection, person, string.Empty);
      Require(ofDog.Refusal is null && ofDog.SideOver == PeopleEndpoints.CropSideOverAnimal && ofPerson.SideOver == PeopleEndpoints.CropSideOverFace, "The crop route cuts an animal face at 1.24 and a person's face at 1.6.");
      Require(PeopleEndpoints.ReadCropSource(connection, "face_unknown", string.Empty).Refusal == "face_not_found", "An unknown face has no crop.");
    }

    library.Run("setPersonHidden", new { hidden = true }, new[] { rex }, surface: "people_page");
    using (var connection = library.Open())
    {
      Require(PeopleEndpoints.ReadCropSource(connection, dog, string.Empty).Refusal == "face_veiled" && PeopleEndpoints.ReadCropSource(connection, person, string.Empty).Refusal == "face_veiled", "A face in a photo a hidden pet veils is not served.");
      Require(PeopleEndpoints.ReadCropSource(connection, dog, rex).Refusal is null, "It is served for the hidden pet's own surfaces.");
    }

    library.Run("setPersonHidden", new { hidden = false }, new[] { rex }, surface: "people_page");
    library.Execute("UPDATE item_sensitivity SET out_of_sight = 1 WHERE minnex_item_id = $id;", ("$id", photo));
    using (var connection = library.Open())
    {
      Require(PeopleEndpoints.ReadCropSource(connection, dog, rex).Refusal == "face_out_of_sight", "An animal face in a photo out of sight is never served.");
    }
  }
}
