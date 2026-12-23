using System.Text.Json;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.People;

/// <summary>
/// The people and pets an osxphotos record names. The named faces are proven on the osxphotos project's own records
/// (Fixtures/osxphotos/real-*: Maria, Katie and Suzy), read through the real extraction of the sidecar. The pet is proven on
/// the one record generated for it (generated/pet-face.osxphotos.json): no real record has a pet.
/// </summary>
internal static class OsxPhotosPeopleTests
{
  public static void Run(string repoRoot)
  {
    var fixtures = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "osxphotos");
    NamedFacesOfRealRecordsMakeEachPersonOnceAndTheirBoxesNameTheFaces(fixtures);
    APersonWhoExistsIsNeverMadeAgainAndTheOwnersAnswersStayWhenTheExportComesAgain(fixtures);
    APetNamedInApplePhotosIsAPetWithItsPhotosAndNeverAPerson(fixtures);
    APetNamedInApplePhotosTakesTheSpeciesOfItsFacesAndIsSuggested(fixtures);
    APetNamedInApplePhotosCountsItsPhotosBeforeItHasASpecies(fixtures);
    TheSpeciesOfMostFacesWinsAndATieKeepsTheSpecies(fixtures);
    AFaceOfNoSpeciesGivesThePetNoSpecies(fixtures);
    ASpeciesSetByHandIsNeverChangedByTheEngine(fixtures);
    APetTaggedWithoutAMatchedFaceIsACandidateForItsGroup(fixtures);
    Console.WriteLine("Osxphotos people tests passed.");
  }

  private static string Real(string fixtures, string set, string name) => Path.Combine(fixtures, set, name + ".osxphotos.json");

  /// <summary>A photo in the library whose file has the osxphotos record next to it, its names kept the way extraction keeps them.</summary>
  private static string AddPhoto(FaceTestLibrary library, string key, string recordPath)
  {
    var item = library.AddItem(key, "2020-05-01T10:00:00");
    KeepNames(library, item, recordPath);
    return item;
  }

  private static void KeepNames(FaceTestLibrary library, string item, string recordPath)
  {
    var media = Path.GetFileName(recordPath)[..^".osxphotos.json".Length];
    var evidence = OsxPhotosTests.EvidenceOf(recordPath, Path.HasExtension(media) ? media : media + ".jpg");
    var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", item));
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    EmbeddedPersonNames.Replace(command, revision, EmbeddedPersonNames.Of(evidence));
  }

  private static string? OwnerOf(FaceTestLibrary library, string face) =>
      library.Scalar<string?>("SELECT owner_person_id FROM face_people WHERE face_id = $id;", ("$id", face));

  private static void NamedFacesOfRealRecordsMakeEachPersonOnceAndTheirBoxesNameTheFaces(string fixtures)
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(51);
    var wedding = AddPhoto(library, "wedding", Real(fixtures, "real-26.1", "wedding.jpg"));
    var pumpkinsOne = AddPhoto(library, "pumpkins1", Real(fixtures, "real-26.1", "Pumkins1.jpg"));
    var pumpkinsTwo = AddPhoto(library, "pumpkins2", Real(fixtures, "real-26.1", "Pumkins2.jpg"));
    var pumpkinsThree = AddPhoto(library, "pumpkins3", Real(fixtures, "real-26.1", "Pumpkins3.jpg"));
    // The photos of the 27.0 export have faces without a name.
    var unnamedWedding = AddPhoto(library, "wedding27", Real(fixtures, "real-27.0", "IMG_0001_wedding.jpg"));
    var unnamedPumpkins = AddPhoto(library, "pumpkins27", Real(fixtures, "real-27.0", "Pumpkins3.jpg"));

    // Each detected face lies where the record's box says; a stranger lies elsewhere in the wedding photo.
    var weddingBox = OsxPhotosJson.Names(Load(Real(fixtures, "real-26.1", "wedding.jpg")))[0].Box!.Value;
    var mariaFace = library.AddFace(wedding, faces.Face("maria"), weddingBox.CenterX, weddingBox.CenterY, weddingBox.Width, weddingBox.Height);
    var strangerFace = library.AddFace(wedding, faces.Face("stranger"), 0.9, 0.9, 0.05, 0.05);
    var pumpkinFaces = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var (item, record) in new[] { (pumpkinsOne, "Pumkins1.jpg"), (pumpkinsTwo, "Pumkins2.jpg"), (pumpkinsThree, "Pumpkins3.jpg") })
    {
      foreach (var name in OsxPhotosJson.Names(Load(Real(fixtures, "real-26.1", record))).Where(name => name.Box is not null))
      {
        var box = name.Box!.Value;
        pumpkinFaces[$"{record}:{name.Name}"] = library.AddFace(item, faces.Face(name.Name!.ToLowerInvariant()), box.CenterX, box.CenterY, box.Width, box.Height);
      }
    }

    library.Sweep(wedding, pumpkinsOne, pumpkinsTwo, pumpkinsThree, unnamedWedding, unnamedPumpkins);

    Require(string.Join("|", library.Rows("SELECT name || ':' || created_by || ':' || coalesce(kind, 'person') FROM persons ORDER BY name;")) == "Katie:embedded_name:person|Maria:embedded_name:person|Suzy:embedded_name:person",
        $"Each name of the real records makes one person, once however many photos name it, and an unnamed face makes nobody: {string.Join("|", library.Rows("SELECT name FROM persons ORDER BY name;"))}");
    var maria = library.Scalar<string>("SELECT id FROM persons WHERE name = 'Maria';");
    var katie = library.Scalar<string>("SELECT id FROM persons WHERE name = 'Katie';");
    var suzy = library.Scalar<string>("SELECT id FROM persons WHERE name = 'Suzy';");
    Require(library.Scalar<string>("SELECT owner_person_id || '|' || owner_by FROM face_people WHERE face_id = $id;", ("$id", mariaFace)) == $"{maria}|metadata", "The box of the record names the face it lies on.");
    var owners = library.Queries.FacesOfItem(wedding)!["faces"]!.AsArray().Select(face => face!["owner"]).ToList();
    Require(owners.Count(owner => owner is not null && owner["by"]!.GetValue<string>() == "metadata" && owner["namedFrom"]?.GetValue<string>() == "Apple Photos") == 1, "A face named by the record says it was named in Apple Photos.");
    Require(OwnerOf(library, strangerFace) is null, "A face away from every box stays unnamed.");
    Require(OwnerOf(library, pumpkinFaces["Pumkins1.jpg:Katie"]) == katie && OwnerOf(library, pumpkinFaces["Pumkins1.jpg:Suzy"]) == suzy
        && OwnerOf(library, pumpkinFaces["Pumkins2.jpg:Katie"]) == katie && OwnerOf(library, pumpkinFaces["Pumpkins3.jpg:Suzy"]) == suzy,
        "Two named faces in one photo each get their own person, and a second and third photo naming Katie reuse her.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_people WHERE person_id = $id;", ("$id", katie)) == 3, "Katie is in the three photos that name her.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_people;") == 1 + 2 + 1 + 2, "The unnamed faces of the other export put nobody in their photos.");
  }

  private static void APersonWhoExistsIsNeverMadeAgainAndTheOwnersAnswersStayWhenTheExportComesAgain(string fixtures)
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(52);
    // The owner has a Maria already, written in another letter case; Katie and Suzy are new.
    var mine = library.Person("maria");
    var wedding = AddPhoto(library, "wedding", Real(fixtures, "real-26.1", "wedding.jpg"));
    var pumpkins = AddPhoto(library, "pumpkins1", Real(fixtures, "real-26.1", "Pumkins1.jpg"));
    var pumpkinsBox = OsxPhotosJson.Names(Load(Real(fixtures, "real-26.1", "Pumkins1.jpg"))).ToDictionary(name => name.Name!, name => name.Box!.Value, StringComparer.Ordinal);
    var weddingBox = OsxPhotosJson.Names(Load(Real(fixtures, "real-26.1", "wedding.jpg")))[0].Box!.Value;
    library.AddFace(wedding, faces.Face("maria"), weddingBox.CenterX, weddingBox.CenterY, weddingBox.Width, weddingBox.Height);
    var katieFace = library.AddFace(pumpkins, faces.Face("katie"), pumpkinsBox["Katie"].CenterX, pumpkinsBox["Katie"].CenterY, pumpkinsBox["Katie"].Width, pumpkinsBox["Katie"].Height);
    library.AddFace(pumpkins, faces.Face("suzy"), pumpkinsBox["Suzy"].CenterX, pumpkinsBox["Suzy"].CenterY, pumpkinsBox["Suzy"].Width, pumpkinsBox["Suzy"].Height);
    library.Sweep(wedding, pumpkins);

    Require(library.Rows("SELECT id FROM persons WHERE lower(name) = 'maria';").SequenceEqual(new[] { mine }), "A person who has the name already is reused, whatever the letter case: no second Maria.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_people WHERE person_id = $id;", ("$id", mine)) == 1, "The photo that names Maria is hers.");
    var katie = library.Scalar<string>("SELECT id FROM persons WHERE name = 'Katie';");
    var suzy = library.Scalar<string>("SELECT id FROM persons WHERE name = 'Suzy';");

    // The owner's answers: Katie is renamed, Suzy is hidden, Maria is merged into Olga, and the face on Katie's box is taken away from her.
    library.Run("people.update", new { name = "Kate" }, new[] { katie }, surface: "people_page");
    library.Run("setPersonHidden", new { hidden = true }, new[] { suzy }, surface: "people_page");
    var other = library.Person("Olga");
    library.Run("people.merge", new { intoPersonId = other }, new[] { mine }, surface: "people_page");
    library.Run("faces.takeAway", new { personId = katie }, new[] { katieFace });
    library.People.RunPending();

    // The same export comes again: the evidence is written again, the engine starts afresh and learns.
    KeepNames(library, wedding, Real(fixtures, "real-26.1", "wedding.jpg"));
    KeepNames(library, pumpkins, Real(fixtures, "real-26.1", "Pumkins1.jpg"));
    library.Reopen();
    library.Sweep(wedding, pumpkins);

    var shown = string.Join("|", library.Rows("SELECT name || ':' || state || ':' || coalesce(hidden, 0) FROM persons WHERE merged_into_person_id IS NULL ORDER BY name;"));
    Require(shown == "Kate:active:0|Olga:active:0|Suzy:active:1", $"The renamed, hidden and merged persons are what the owner made them, and no one is made again: {shown}");
    Require(OwnerOf(library, katieFace) != katie, "A face the owner took away from a person is not given back by the same export.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_people WHERE person_id = $id;", ("$id", other)) == 1, "The photo of the person merged into Olga is Olga's.");
  }

  private static void APetNamedInApplePhotosIsAPetWithItsPhotosAndNeverAPerson(string fixtures)
  {
    var record = Path.Combine(fixtures, "generated", "pet-face.osxphotos.json");
    var pet = OsxPhotosJson.Names(Load(record));
    Require(pet.Count == 1 && pet[0].Name == "King" && pet[0].Source == OsxPhotosJson.PetNameSource, "A face Apple Photos marks as a pet's carries the pet source.");

    using var library = new FaceTestLibrary();
    var photo = AddPhoto(library, "king", record);
    var second = AddPhoto(library, "king2", record);
    library.Sweep(photo, second);
    Require(library.Rows("SELECT name || ':' || kind || ':' || created_by FROM persons;").SequenceEqual(new[] { "King:pet:embedded_name" }), $"A name only a pet has makes one pet, not a person: {string.Join("|", library.Rows("SELECT name || ':' || coalesce(kind, 'person') FROM persons;"))}");
    var king = library.Scalar<string>("SELECT id FROM persons WHERE name = 'King';");
    var queries = new PetQueries(library.Path);
    Require(queries.Get(king)!["photoCount"]!.GetValue<int>() == 2, "The photos that name the pet show on the pet's page.");
    var rows = library.Rows("SELECT person_id || ':' || faced FROM item_people ORDER BY minnex_item_id;");
    Require(rows.SequenceEqual(new[] { $"{king}:0", $"{king}:0" }), $"Each photo that names the pet has the pet in it, without a face: {string.Join("|", rows)}");

    // The owner renames the pet and takes one photo out: the same export does not undo either.
    library.Run("people.update", new { name = "Kingston" }, new[] { king }, surface: "person_page");
    library.Run("pets.removePhotos", new { petId = king }, new[] { second }, surface: "person_page");
    KeepNames(library, photo, record);
    KeepNames(library, second, record);
    library.Reopen();
    library.Sweep(photo, second);
    Require(library.Rows("SELECT name || ':' || kind FROM persons;").SequenceEqual(new[] { "Kingston:pet" }), "The renamed pet is not made again.");
    Require(queries.Get(king)!["photoCount"]!.GetValue<int>() == 1, "A photo the owner took out of the pet is not put back.");

    // A person who has the name already is never turned into a pet.
    using var people = new FaceTestLibrary();
    var existing = people.Person("king");
    var named = AddPhoto(people, "king", record);
    people.Sweep(named);
    Require(people.Rows("SELECT id || ':' || coalesce(kind, 'person') FROM persons;").SequenceEqual(new[] { $"{existing}:person" }), "An existing person of the name stays a person, and no pet is made beside them.");
  }

  /// <summary>
  /// A pet made from an Apple Photos record takes the species of the dog faces its regions lie on, as one engine change
  /// in its history, counts its photos, owns those faces and is suggested for a like dog face. Undo by hand leaves no
  /// species, which the engine never sets again; the pet still owns its faces and is still suggested.
  /// </summary>
  private static void APetNamedInApplePhotosTakesTheSpeciesOfItsFacesAndIsSuggested(string fixtures)
  {
    var record = Path.Combine(fixtures, "generated", "pet-face.osxphotos.json");
    var box = RegionBox(record);
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(161, FaceLearningSet.AnimalDimensions);
    // Like the pet between the dog's low and high: suggested, not named for the user.
    animals.LookAlike("king-like", "king", 0.55);
    var first = AddPhoto(library, "king1", record);
    var second = AddPhoto(library, "king2", record);
    var firstFace = library.AddAnimalFace(first, "dog", animals.Face("king", 0.01), box.CenterX, box.CenterY, box.Width, box.Height);
    var secondFace = library.AddAnimalFace(second, "dog", animals.Face("king", 0.01), box.CenterX, box.CenterY, box.Width, box.Height);
    var third = library.AddItem("king3", "2020-06-01T10:00:00");
    var thirdFace = library.AddAnimalFace(third, "dog", animals.Face("king-like", 0.01));
    library.Sweep(first, second, third);

    var king = library.Scalar<string>("SELECT id FROM persons WHERE name = 'King';");
    Require(SpeciesOf(library, king) == "dog", $"The pet takes the species of the faces its regions lie on ({SpeciesOf(library, king)}).");
    Require(EngineSpeciesChanges(library, king).SequenceEqual(new[] { "\"dog\"" }), $"The species is one engine change ({string.Join(", ", EngineSpeciesChanges(library, king))}).");
    var history = library.Intent.PersonHistory(king, 0, 50).Entries.Select(entry => entry.Text).ToList();
    Require(history.Count(text => text == "Species set to Dog") == 1, $"The pet's history shows the species change ({string.Join(" | ", history)}).");
    Require(PetPhotoCount(library) == 2, $"The People page counts the photos that name the pet ({PetPhotoCount(library)}).");
    Require(OwnerOf(library, firstFace) == king && OwnerOf(library, secondFace) == king, "The pet owns the dog faces its regions lie on.");
    Require(SuggestionOf(library, thirdFace) == king, "A like dog face is suggested as the pet.");
    Require(CandidateIds(library, thirdFace).FirstOrDefault() == king, "The pet is the first name candidate of a like dog face.");

    var change = library.Scalar<string>(
        "SELECT s.id FROM intent_change_sets AS s JOIN intent_changes AS c ON c.change_set_id = s.id WHERE c.target_id = $pet AND c.field = 'species' AND s.origin = 'engine';",
        ("$pet", king));
    library.Run("undo", new { changeSetId = change }, surface: "person_page");
    Require(SpeciesOf(library, king) is null, "Undo takes the species back.");
    library.Sweep(first, second, third);
    Require(SpeciesOf(library, king) is null, "A species undone by hand is not set again.");
    Require(PetPhotoCount(library) == 2, "The pet still counts its photos.");
    Require(OwnerOf(library, firstFace) == king && OwnerOf(library, secondFace) == king, "The pet without a species still owns its faces.");
    Require(SuggestionOf(library, thirdFace) == king, "The pet without a species is still suggested for the like face.");
  }

  /// <summary>
  /// A pet named in photos with no detected face counts those photos as the pets route does, renamed or not, and gets no
  /// species; once a dog face is detected under one of its regions it takes the species and owns the face.
  /// </summary>
  private static void APetNamedInApplePhotosCountsItsPhotosBeforeItHasASpecies(string fixtures)
  {
    var record = Path.Combine(fixtures, "generated", "pet-face.osxphotos.json");
    var box = RegionBox(record);
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(162, FaceLearningSet.AnimalDimensions);
    var first = AddPhoto(library, "king1", record);
    var second = AddPhoto(library, "king2", record);
    library.Sweep(first, second);
    var king = library.Scalar<string>("SELECT id FROM persons WHERE name = 'King';");
    library.Run("people.update", new { name = "Kingston" }, new[] { king }, surface: "person_page");
    library.Sweep(first, second);

    var route = new PetQueries(library.Path).Get(king)!["photoCount"]!.GetValue<int>();
    Require(route == 2 && PetPhotoCount(library) == route, $"The People page counts what the pets route counts ({PetPhotoCount(library)} and {route}).");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_people WHERE owner_person_id = $pet;", ("$pet", king)) == 0, "The pet owns no face: none is detected.");
    Require(SpeciesOf(library, king) is null && EngineSpeciesChanges(library, king).Count == 0, "With no face the pet keeps no species, and the engine writes no change.");

    var face = library.AddAnimalFace(second, "dog", animals.Face("king"), box.CenterX, box.CenterY, box.Width, box.Height);
    library.Sweep(first, second);
    Require(SpeciesOf(library, king) == "dog" && EngineSpeciesChanges(library, king).Count == 1, "A dog face detected under a region gives the renamed pet its species, once.");
    Require(OwnerOf(library, face) == king, "The pet owns the face.");
  }

  /// <summary>The species of most faces the pet's regions lie on wins; a tie keeps the species the pet has.</summary>
  private static void TheSpeciesOfMostFacesWinsAndATieKeepsTheSpecies(string fixtures)
  {
    var record = Path.Combine(fixtures, "generated", "pet-face.osxphotos.json");
    var box = RegionBox(record);
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(163, FaceLearningSet.AnimalDimensions);
    var photos = Enumerable.Range(1, 4).Select(index => AddPhoto(library, $"king{index}", record)).ToArray();
    string FaceAt(int photo, string species) => library.AddAnimalFace(photos[photo], species, animals.Face("king"), box.CenterX, box.CenterY, box.Width, box.Height);
    var faces = new List<string> { FaceAt(0, "cat") };
    library.Sweep(photos);
    var king = library.Scalar<string>("SELECT id FROM persons WHERE name = 'King';");
    Require(SpeciesOf(library, king) == "cat", "One cat face: the pet is a cat.");
    faces.Add(FaceAt(1, "dog"));
    faces.Add(FaceAt(2, "dog"));
    library.Sweep(photos);
    Require(SpeciesOf(library, king) == "dog", "Two dog faces and one cat face: the pet is a dog.");
    faces.Add(FaceAt(3, "cat"));
    library.Sweep(photos);
    Require(SpeciesOf(library, king) == "dog", "Two of each: the species stays.");
    Require(faces.All(face => OwnerOf(library, face) == king), "The pet owns the faces of both species.");
  }

  /// <summary>A face of no species under a pet's region gives the pet no species and does not tie with the faces of a species.</summary>
  private static void AFaceOfNoSpeciesGivesThePetNoSpecies(string fixtures)
  {
    var record = Path.Combine(fixtures, "generated", "pet-face.osxphotos.json");
    var box = RegionBox(record);
    using var library = new FaceTestLibrary();
    var people = new SyntheticFaces(166);
    var animals = new SyntheticFaces(167, FaceLearningSet.AnimalDimensions);
    var first = AddPhoto(library, "king1", record);
    library.AddFace(first, people.Face("guest"), box.CenterX, box.CenterY, box.Width, box.Height);
    library.Sweep(first);
    var king = library.Scalar<string>("SELECT id FROM persons WHERE name = 'King';");
    Require(SpeciesOf(library, king) is null, "A region over a person's face only: the pet has no species.");
    var second = AddPhoto(library, "king2", record);
    library.AddAnimalFace(second, "dog", animals.Face("king"), box.CenterX, box.CenterY, box.Width, box.Height);
    library.Sweep(first, second);
    Require(SpeciesOf(library, king) == "dog", "A person's face and one dog face: the pet is a dog.");
    Require(EngineSpeciesChanges(library, king).SequenceEqual(new[] { "\"dog\"" }), $"The engine set the species once, to dog ({string.Join(", ", EngineSpeciesChanges(library, king))}).");
  }

  /// <summary>A pet whose species the owner set or removed keeps it, and owns the faces its regions lie on of any species.</summary>
  private static void ASpeciesSetByHandIsNeverChangedByTheEngine(string fixtures)
  {
    var record = Path.Combine(fixtures, "generated", "pet-face.osxphotos.json");
    var box = RegionBox(record);
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(164, FaceLearningSet.AnimalDimensions);
    var king = library.Run("pets.create", new { name = "King", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var photo = AddPhoto(library, "king1", record);
    var face = library.AddAnimalFace(photo, "dog", animals.Face("king"), box.CenterX, box.CenterY, box.Width, box.Height);
    library.Sweep(photo);
    Require(SpeciesOf(library, king) == "cat", "A species set by hand stays.");
    Require(OwnerOf(library, face) == king, "The cat named on the dog face's region owns it.");
    library.Run("people.update", new { species = (string?)null }, new[] { king }, surface: "person_page");
    library.Sweep(photo);
    Require(SpeciesOf(library, king) is null, "A species removed by hand is not set again.");
    Require(OwnerOf(library, face) == king, "The pet still owns the face.");
  }

  /// <summary>
  /// A pet whose regions lie on no detected face is in its photos as tagged, so it is a Tagged candidate of the faces
  /// there, and the group of those faces names it among the tagged.
  /// </summary>
  private static void APetTaggedWithoutAMatchedFaceIsACandidateForItsGroup(string fixtures)
  {
    var record = Path.Combine(fixtures, "generated", "pet-face.osxphotos.json");
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(165, FaceLearningSet.AnimalDimensions);
    var first = AddPhoto(library, "king1", record);
    var second = AddPhoto(library, "king2", record);
    var faces = new[]
    {
      library.AddAnimalFace(first, "dog", animals.Face("stray", 0.01), 0.9, 0.9, 0.1, 0.1),
      library.AddAnimalFace(second, "dog", animals.Face("stray", 0.01), 0.9, 0.9, 0.1, 0.1),
    };
    library.Sweep(first, second);
    var king = library.Scalar<string>("SELECT id FROM persons WHERE name = 'King';");
    Require(faces.All(face => OwnerOf(library, face) is null), "A region away from the faces names none of them.");
    var candidates = library.Queries.Candidates(faces, null, null, photoFace: false)["candidates"]!.AsArray();
    var pet = candidates.FirstOrDefault(candidate => candidate!["personId"]!.GetValue<string>() == king);
    Require(pet is not null && pet["reasons"]!.AsArray().Any(reason => reason!["kind"]!.GetValue<string>() == "tagged"), $"The pet is a Tagged candidate of the faces ({candidates.ToJsonString()}).");
    var group = library.Queries.UnknownGroup(faces[0]);
    Require(group?["tagged"]?.AsArray().Any(entry => entry!["personId"]!.GetValue<string>() == king) == true, $"The group of the faces names the pet among the tagged ({group?["tagged"]?.ToJsonString()}).");
    Require(group!["candidates"]!.AsArray().Any(candidate => candidate!["personId"]!.GetValue<string>() == king), "The group's sheet offers the pet.");
  }

  private static FaceBox RegionBox(string record) => OsxPhotosJson.Names(Load(record))[0].Box!.Value;

  private static string? SpeciesOf(FaceTestLibrary library, string pet) =>
      library.Scalar<string?>("SELECT species FROM persons WHERE id = $id;", ("$id", pet));

  /// <summary>The values the engine wrote to the pet's species, in order.</summary>
  private static List<string> EngineSpeciesChanges(FaceTestLibrary library, string pet) =>
      [.. library.Rows(
          "SELECT coalesce(c.after, 'null') FROM intent_changes AS c JOIN intent_change_sets AS s ON s.id = c.change_set_id WHERE c.target_kind = 'person' AND c.target_id = $pet AND c.field = 'species' AND s.origin = 'engine' ORDER BY c.rowid;",
          ("$pet", pet))];

  private static int PetPhotoCount(FaceTestLibrary library) =>
      library.Queries.ListPets(0, 10)["people"]![0]!["photoCount"]!.GetValue<int>();

  private static string? SuggestionOf(FaceTestLibrary library, string face) => library.People.Read(generation =>
      generation.RowOfFace.TryGetValue(face, out var row) && generation.Session.SuggestionPerson[row] >= 0 ? generation.PersonId(generation.Session.SuggestionPerson[row]) : null);

  private static List<string> CandidateIds(FaceTestLibrary library, string face) =>
      [.. library.Queries.Candidates([face], null, null, photoFace: false)["candidates"]!.AsArray().Select(candidate => candidate!["personId"]!.GetValue<string>())];


  private static JsonElement Load(string path) => JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();

  private static void Require(bool condition, string message) => FaceStageTests.Require(condition, message);
}
