using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.People;

/// <summary>
/// Animal faces in the people engine (issue #74): cats' and dogs' faces are learnt as people's faces are, each species in
/// a learning set of its own with the thresholds measured for it. The rules are shown on made-up animal embeddings of
/// the animal model's size (384 values), and again on the public pictures of cats and dogs when the animal models and
/// the pictures are there (<see cref="OnPublicPictures"/>, run by <see cref="PetModelTests"/>).
/// </summary>
internal static class AnimalLearningTests
{
  public static void Run()
  {
    NoFaceIsNearAFaceOfAnotherSet();
    APhotoPutWithAPetGivesItsOneAnimalAsAReferenceFace();
    AnimalsAreNamedOnlyAtHighAndMarginAndOfferedFromLow();
    NoNamingIsRefusedForSpecies();
    AChangeOfSpeciesKeepsTheAnswers();
    PetRankingTests.Run();
    AnimalGroupsAreListedApartWithTheirDaysAndYears();
    AnimalBandsFollowTheThresholdsOfTheSpecies();
    DetectPetsRunsBeforeTheFacesAreMatched();
    Console.WriteLine("Animal learning tests passed.");
  }

  /// <summary>
  /// detect_pets runs after read_faces and before match_faces, so the nearest faces and learn_people take the animal
  /// faces in; match_faces waits for the animal faces when its job makes them; learn_pets is no more.
  /// </summary>
  private static void DetectPetsRunsBeforeTheFacesAreMatched()
  {
    static List<string> Of(string derivation) => IntentDerivationRoutes.For(derivation)!.StageIds.Select(stage => stage.Value).ToList();
    var pixels = Of("pixel_products");
    Require(pixels.IndexOf("read_faces") < pixels.IndexOf("detect_pets") && pixels.IndexOf("detect_pets") < pixels.IndexOf("match_faces") && pixels.IndexOf("match_faces") < pixels.IndexOf("learn_people"), $"detect_pets runs after read_faces and before match_faces ({string.Join(", ", pixels)}).");
    Require(Of(PetDetectionRules.Derivation).SequenceEqual(new[] { "detect_pets", "match_faces", "learn_people" }), "The photos to look for animals in are detected, matched and learnt.");
    Require(Of("pet_matches").SequenceEqual(new[] { "learn_people" }), "A photo put with a pet or taken out is learnt with the faces of people.");
    Require(!pixels.Contains("learn_pets") && Minnex.Photos.Pipeline.PipelineReferenceStages.CreateProductionRegistry().FindStage(new Minnex.Photos.Pipeline.StageId("learn_pets")) is null, "learn_pets is no stage.");
    Require(Minnex.Photos.Pipeline.FaceStageContracts.CreateMatchFacesContract().OptionalGates.Any(field => field.Value == "animal_face_embedding"), "match_faces waits for the animal faces when its job makes them.");
  }

  private static void Require(bool condition, string message) => FaceStageTests.Require(condition, message);

  /// <summary>Each identity a few photos a week apart, one face each.</summary>
  private static List<(string Item, string Face)> Photos(FaceTestLibrary library, SyntheticFaces faces, string identity, string species, int count, string key, int startDay = 0, double noise = 0.02)
  {
    var made = new List<(string, string)>();
    for (var index = 0; index < count; index++)
    {
      var item = library.AddItem($"{key}{index}", new DateTime(2021, 1, 1).AddDays(startDay + (index * 7)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
      made.Add((item, library.AddAnimalFace(item, species, faces.Face(identity, noise))));
    }

    return made;
  }

  /// <summary>
  /// A cat's face is never near a dog's face or a person's face, and the reverse: every stored nearest-face list names
  /// faces of the face's own set only, with the embedding model of its set.
  /// </summary>
  private static void NoFaceIsNearAFaceOfAnotherSet()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(74, FaceLearningSet.AnimalDimensions);
    var people = new SyntheticFaces(75);
    var items = new List<string>();
    items.AddRange(Photos(library, animals, "tig", "cat", 4, "cat").Select(photo => photo.Item));
    items.AddRange(Photos(library, animals, "rex", "dog", 4, "dog").Select(photo => photo.Item));

    // The same direction for a cat and a dog: alike as vectors, never compared.
    items.AddRange(Photos(library, animals, "twin", "cat", 2, "twinCat").Select(photo => photo.Item));
    items.AddRange(Photos(library, animals, "twin", "dog", 2, "twinDog").Select(photo => photo.Item));
    for (var index = 0; index < 4; index++)
    {
      var item = library.AddItem($"anna{index}", $"2021-02-0{index + 1}");
      library.AddFace(item, people.Face("anna"));
      items.Add(item);
    }

    library.Sweep([.. items]);
    var sets = library.Rows("SELECT f.ordinal, f.kind, COALESCE(f.species, ''), n.model, hex(n.neighbors) FROM faces AS f JOIN face_neighbors AS n ON n.face_ordinal = f.ordinal;")
        .Select(row => row.Split('|'))
        .ToList();
    var setOf = sets.ToDictionary(row => long.Parse(row[0], CultureInfo.InvariantCulture), row => row[1] + "/" + row[2]);
    Require(sets.Count == 16, $"Every face has its nearest faces ({sets.Count} of 16).");
    foreach (var row in sets)
    {
      var blob = Convert.FromHexString(row[4]);
      var expectedModel = row[1] == "animal" ? DetectPetsStageExecutor.EmbeddingModelId : DetectFacesStageExecutor.EmbeddingModelId;
      Require(row[3] == expectedModel, $"The nearest faces of a face of {row[1]} are stored with the model of its set ({row[3]}).");
      for (var offset = 0; offset + 5 <= blob.Length; offset += 5)
      {
        var neighbour = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(offset, 4));
        Require(setOf[neighbour] == setOf[long.Parse(row[0], CultureInfo.InvariantCulture)], $"A face of {setOf[long.Parse(row[0], CultureInfo.InvariantCulture)]} is near only faces of its own set, not one of {setOf[neighbour]}.");
      }
    }

    // A cat whose direction is a dog's is grouped with cats only.
    var groups = library.People.Read(generation => generation.Session.Groups.Select(group => group.Faces.Select(face => generation.SetOfFace(face)).Distinct().Count()).ToList());
    Require(groups.Count > 0 && groups.All(count => count == 1), "Every group holds faces of one set.");
  }

  /// <summary>
  /// A photo put with a pet has the pet in it, and its one animal of the pet's species is the pet's reference face; with
  /// two pets of the species put with the photo, it says which is which to no one and names no face; an answer on the
  /// face wins over it.
  /// </summary>
  private static void APhotoPutWithAPetGivesItsOneAnimalAsAReferenceFace()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(76, FaceLearningSet.AnimalDimensions);
    var mimi = library.Run("pets.create", new { name = "Mimi", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var tig = library.Run("pets.create", new { name = "Tig", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var one = library.AddItem("one", "2021-03-01");
    var oneFace = library.AddAnimalFace(one, "cat", animals.Face("mimi"));
    var dogInOne = library.AddAnimalFace(one, "dog", animals.Face("rex"), x: 0.2);
    var shared = library.AddItem("shared", "2021-03-08");
    var sharedFace = library.AddAnimalFace(shared, "cat", animals.Face("mimi"));
    var none = library.AddItem("none", "2021-03-15");
    library.Run("pets.addPhotos", new { petId = mimi }, [one, shared, none], surface: "people_page");
    library.Run("pets.addPhotos", new { petId = tig }, [shared], surface: "people_page");
    library.Sweep(one, shared, none);
    string? Owner(string face) => library.People.Read(generation => generation.RowOfFace.TryGetValue(face, out var row) && generation.Session.Owner[row] >= 0
        ? generation.PersonId(generation.Session.Owner[row]) + "|" + generation.Session.OwnerSource[row]
        : null);
    Require(Owner(oneFace) == $"{mimi}|{FaceOwnerSource.Metadata}", $"The one cat of a photo put with a cat is the cat's reference face ({Owner(oneFace)}).");
    Require(Owner(dogInOne) is null, "The dog of that photo is nobody's: the photo was put with a cat.");
    Require(Owner(sharedFace) is null, "A photo put with two cats names its one cat as neither.");
    var people = library.Rows("SELECT minnex_item_id || ':' || person_id FROM item_people ORDER BY 1;").ToHashSet(StringComparer.Ordinal);
    Require(people.Contains($"{one}:{mimi}") && people.Contains($"{shared}:{mimi}") && people.Contains($"{shared}:{tig}") && people.Contains($"{none}:{mimi}"), "Every photo put with a pet has the pet in it, as a person tagged in a file.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM pet_photo_members WHERE pet_id = $pet;", ("$pet", mimi)) == 3, "The pet's photos are the photos put with it and the photos it is in.");

    // The answer on the face wins over the photo, and taking the photo out of the pet takes its face away from it.
    library.Run("faces.assign", new { personId = tig }, [oneFace]);
    Require(Owner(oneFace) == $"{tig}|{FaceOwnerSource.User}", "An answer on the face wins over the photo put with a pet.");
    library.Run("faces.assign", new { personId = mimi }, [oneFace]);
    var removed = library.Run("pets.removePhotos", new { petId = mimi }, [one], surface: "people_page");
    Require(Owner(oneFace) is null, "Taking a photo out of the pet takes the pet's face in it away.");
    Require(library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = $id;", ("$id", oneFace)) == "none", "The face taken away has the answer none, as faces.takeAway gives.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_person_rejections WHERE face_id = $id AND person_id = $pet;", ("$id", oneFace), ("$pet", mimi)) == 1, "The face is not the pet again.");
    library.Sweep(one, shared, none);
    Require(!library.Rows("SELECT minnex_item_id || ':' || person_id FROM item_people;").Contains($"{one}:{mimi}"), "The photo taken out no longer has the pet in it.");
    library.Run("undo", new { changeSetId = removed.ChangeSetId });
    Require(Owner(oneFace) == $"{mimi}|{FaceOwnerSource.User}", "Undo puts the photo and the face back with the pet.");
    _ = rex;
  }

  /// <summary>
  /// A cat's face is named for the user only when its best pet scores the cat's high (0.66) or more and leads the second
  /// cat by its margin (0.03), with two reference faces; it is offered ("May be") from the cat's low (0.50).
  /// </summary>
  private static void AnimalsAreNamedOnlyAtHighAndMarginAndOfferedFromLow()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(77, FaceLearningSet.AnimalDimensions);
    animals.LookAlike("mimi-far", "mimi", 0.58);
    animals.LookAlike("tig", "mimi", 0.62);
    var mimi = library.Run("pets.create", new { name = "Mimi", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var references = Photos(library, animals, "mimi", "cat", 3, "ref", noise: 0.005);
    library.Run("pets.addPhotos", new { petId = mimi }, references.Select(photo => photo.Item).ToArray(), surface: "people_page");
    var close = Photos(library, animals, "mimi", "cat", 1, "close", 30, noise: 0.005)[0];
    var far = Photos(library, animals, "mimi-far", "cat", 1, "far", 40, noise: 0.005)[0];
    var stranger = Photos(library, animals, "other", "cat", 1, "stranger", 50, noise: 0.005)[0];
    library.Sweep([.. references.Select(photo => photo.Item), close.Item, far.Item, stranger.Item]);
    var state = library.People.Read(generation =>
    {
      var session = generation.Session;
      string Of(string face)
      {
        var row = generation.RowOfFace[face];
        var scores = session.PersonScores(row);
        return $"{(session.Owner[row] >= 0 ? generation.PersonId(session.Owner[row]) + "/" + session.OwnerSource[row] : "-")}|{(session.SuggestionPerson[row] >= 0 ? generation.PersonId(session.SuggestionPerson[row]) : "-")}|{scores.BestScore.ToString("F2", CultureInfo.InvariantCulture)}";
      }

      return (Close: Of(close.Face), Far: Of(far.Face), Stranger: Of(stranger.Face));
    });
    Require(state.Close.StartsWith($"{mimi}/{FaceOwnerSource.Automatic}", StringComparison.Ordinal), $"A cat's face that scores the high is named for the user ({state.Close}).");
    var farScore = double.Parse(state.Far.Split('|')[2], CultureInfo.InvariantCulture);
    Require(farScore is >= 0.50 and < 0.66 && state.Far == $"-|{mimi}|{state.Far.Split('|')[2]}", $"A cat's face between the low and the high is offered, not named ({state.Far}).");
    Require(state.Stranger.StartsWith("-|-|", StringComparison.Ordinal), $"A cat's face under the low is neither named nor offered ({state.Stranger}).");

    // A second cat as alike as Mimi leaves no margin: nothing is named for the user.
    using var two = new FaceTestLibrary();
    var mimi2 = two.Run("pets.create", new { name = "Mimi", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var tig2 = two.Run("pets.create", new { name = "Tig", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var shared = new SyntheticFaces(78, FaceLearningSet.AnimalDimensions);
    var mimiRefs = Photos(two, shared, "same", "cat", 2, "m", noise: 0.01);
    var tigRefs = Photos(two, shared, "same", "cat", 2, "t", 3, noise: 0.01);
    two.Run("pets.addPhotos", new { petId = mimi2 }, mimiRefs.Select(photo => photo.Item).ToArray(), surface: "people_page");
    two.Run("pets.addPhotos", new { petId = tig2 }, tigRefs.Select(photo => photo.Item).ToArray(), surface: "people_page");
    var between = Photos(two, shared, "same", "cat", 1, "b", 30, noise: 0.01)[0];
    two.Sweep([.. mimiRefs.Select(photo => photo.Item), .. tigRefs.Select(photo => photo.Item), between.Item]);
    Require(two.Scalar<long>("SELECT COUNT(*) FROM face_automatic_names WHERE face_id = $id;", ("$id", between.Face)) == 0, "A cat's face as like two cats is not named for the user: no margin.");
  }

  /// <summary>
  /// faces.assign takes a pet of any species or of none for an animal face of any detected species, and refuses a pet
  /// for a person's face and a person for an animal face; naming changes no field of the pet; the candidates of an animal
  /// face are pets only, at most the short list; a person's face is offered no pet.
  /// </summary>
  private static void NoNamingIsRefusedForSpecies()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(79, FaceLearningSet.AnimalDimensions);
    var people = new SyntheticFaces(80);
    var mimi = library.Run("pets.create", new { name = "Mimi", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var rex = library.Run("pets.create", new { name = "Rex", species = "dog" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var tass = library.Run("pets.create", new { name = "Tass", species = "rabbit" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var milo = library.Run("pets.create", new { name = "Milo" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var anna = library.Person("Anna");
    var item = library.AddItem("together", "2021-04-01");
    var cat = library.AddAnimalFace(item, "cat", animals.Face("mimi"));
    var person = library.AddFace(item, people.Face("anna"), x: 0.2);
    var dogs = library.AddItem("dogs", "2021-04-08");
    var firstDog = library.AddAnimalFace(dogs, "dog", animals.Face("tass"), x: 0.3);
    var secondDog = library.AddAnimalFace(dogs, "dog", animals.Face("milo"), x: 0.7);
    var other = library.AddItem("other", "2021-04-15");
    var otherCat = library.AddAnimalFace(other, "cat", animals.Face("rex"));
    library.Sweep(item, dogs, other);
    Require(library.Fails("faces.assign", new { personId = mimi }, [person], "payload.personId").Message == "A pet is named only on the face of an animal.", "A pet is not named on a person's face.");
    Require(library.Fails("faces.assign", new { personId = anna }, [cat], "payload.personId").Message.Contains("pet", StringComparison.Ordinal), "A person is not named on an animal face.");
    library.Run("faces.assign", new { personId = rex }, [otherCat]);
    library.Run("faces.assign", new { personId = tass }, [firstDog]);
    library.Run("faces.assign", new { personId = milo }, [secondDog]);
    library.Run("faces.assign", new { personId = mimi }, [cat]);
    library.Run("faces.assign", new { personId = anna }, [person]);
    library.Sweep(item, dogs, other);
    string? Owner(string face) => library.Scalar<string?>("SELECT owner_person_id FROM face_people WHERE face_id = $id;", ("$id", face));
    Require(Owner(otherCat) == rex && Owner(firstDog) == tass && Owner(secondDog) == milo && Owner(cat) == mimi, "A dog on a cat's face, a rabbit and a pet with no species on dogs' faces own them.");
    var species = string.Join("|", library.Rows("SELECT name || ':' || coalesce(species, '-') FROM persons WHERE kind = 'pet' ORDER BY name;"));
    Require(species == "Milo:-|Mimi:cat|Rex:dog|Tass:rabbit", $"Naming changes no pet's species ({species}).");
    var candidates = library.Queries.Candidates([cat], null, null, photoFace: false)["candidates"]!.AsArray().Select(entry => entry!["personId"]!.GetValue<string>()).ToList();
    var pets = new[] { mimi, rex, tass, milo };
    Require(candidates.All(pets.Contains) && candidates.Count <= NameCandidates.MaximumCandidates, $"Every candidate of a cat's face is a pet, at most the short list ({string.Join(", ", candidates)}).");
    var personCandidates = library.Queries.Candidates([person], null, null, photoFace: false)["candidates"]!.AsArray().Select(entry => entry!["personId"]!.GetValue<string>()).ToList();
    Require(!personCandidates.Any(pets.Contains), "A person's face is offered no pet.");
  }

  /// <summary>A change of species keeps the pet's answers and faces; a pet made a person has its animal faces asked about again, and undo brings them back.</summary>
  private static void AChangeOfSpeciesKeepsTheAnswers()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(84, FaceLearningSet.AnimalDimensions);
    var mimi = library.Run("pets.create", new { name = "Mimi", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var item = library.AddItem("cat", "2021-04-01");
    var cat = library.AddAnimalFace(item, "cat", animals.Face("mimi"));
    library.Sweep(item);
    library.Run("faces.assign", new { personId = mimi }, [cat]);
    library.Run("people.update", new { species = "dog" }, [mimi], surface: "people_page");
    Require(library.Scalar<string>("SELECT person_id FROM face_answers WHERE face_id = $id AND answer = 'person';", ("$id", cat)) == mimi, "A change of species keeps the pet's answer on its face.");
    library.Sweep(item);
    Require(library.Scalar<string?>("SELECT owner_person_id FROM face_people WHERE face_id = $id;", ("$id", cat)) == mimi, "The pet of another species still owns the face.");

    var madePerson = library.Run("pets.makePerson", null, [mimi], surface: "people_page");
    Require(library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = $id;", ("$id", cat)) == "none", "A pet made a person leaves its animal faces with no answer.");
    library.Run("undo", new { changeSetId = madePerson.ChangeSetId });
    Require(library.Scalar<string>("SELECT person_id FROM face_answers WHERE face_id = $id;", ("$id", cat)) == mimi, "Undo brings the answers back.");
  }

  /// <summary>
  /// The groups of animals' faces are listed with kind=animal and the groups of people's with kind=person, each group with
  /// its species, days and years; a group read by its id reads an animal group as it reads a person's.
  /// </summary>
  private static void AnimalGroupsAreListedApartWithTheirDaysAndYears()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(81, FaceLearningSet.AnimalDimensions);
    var people = new SyntheticFaces(82);
    var items = Photos(library, animals, "stray", "cat", 3, "stray", noise: 0.01).Select(photo => photo.Item).ToList();
    for (var index = 0; index < 3; index++)
    {
      var item = library.AddItem($"p{index}", $"2022-0{index + 1}-01");
      library.AddFace(item, people.Face("someone"));
      items.Add(item);
    }

    library.Sweep([.. items]);
    var cats = library.Queries.UnknownGroups(2, 0, 10, 4, "animal");
    var persons = library.Queries.UnknownGroups(2, 0, 10, 4, "person");
    Require(cats["groups"]!.AsArray().Count == 1 && persons["groups"]!.AsArray().Count == 1, $"Each kind lists its own groups ({cats["groups"]!.AsArray().Count} animal, {persons["groups"]!.AsArray().Count} person).");
    var group = cats["groups"]![0]!;
    Require(group["kind"]!.GetValue<string>() == "animal" && group["species"]!.GetValue<string>() == "cat", "An animal group carries its species.");
    Require(group["days"]!.GetValue<int>() == 3 && group["firstYear"]!.GetValue<int>() == 2021 && group["lastYear"]!.GetValue<int>() == 2021, $"An animal group has its days and years ({group.ToJsonString()}).");
    Require(persons["groups"]![0]!["kind"]!.GetValue<string>() == "person", "A group of people's faces is of kind person.");
    var read = library.Queries.UnknownGroup(group["groupId"]!.GetValue<string>());
    Require(read?["tiles"]?.AsArray().Count == 3, "An animal group is read by its id as a person's group is.");
    var keys = library.Queries.UnknownGroupKeys(2, 4, null, kind: "animal");
    Require(keys["keys"]!.AsArray().Count == 1 && keys["recurring"]!.GetValue<int>() == 1, "The keys of the animal groups are read apart.");
    var naming = library.Queries.List(null, false, false, 0, 10)["naming"]!;
    Require(naming["recurringGroups"]!.GetValue<int>() == 2, $"The groups to name count people's and animals' groups ({naming.ToJsonString()}).");
  }

  /// <summary>
  /// A pet's faces read in bands by the cat's thresholds: the user's answer is Sure, a face whose score against the pet's
  /// other faces reaches the high is Sure, from the low Probably, under it Look again; the faces read gives the set's sure
  /// and look-again values. The pet reads as a person does, in the person shape with its kind and species.
  /// </summary>
  private static void AnimalBandsFollowTheThresholdsOfTheSpecies()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(83, FaceLearningSet.AnimalDimensions);
    // Faces of the identity are about 0.82 alike once stored as int8; these are about 0.58 and 0.26 like them.
    animals.LookAlike("mimi-mid", "mimi", 0.68);
    animals.LookAlike("mimi-low", "mimi", 0.3);
    animals.LookAlike("mimi-mine", "mimi", 0.3);
    var mimi = library.Run("pets.create", new { name = "Mimi", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var references = Photos(library, animals, "mimi", "cat", 3, "ref", noise: 0.005);
    library.Run("pets.addPhotos", new { petId = mimi }, references.Select(photo => photo.Item).ToArray(), surface: "people_page");
    var mid = Photos(library, animals, "mimi-mid", "cat", 1, "mid", 30, noise: 0.005)[0];
    var low = Photos(library, animals, "mimi-low", "cat", 1, "low", 40, noise: 0.005)[0];
    var mine = Photos(library, animals, "mimi-mine", "cat", 1, "mine", 50, noise: 0.005)[0];
    library.Run("pets.addPhotos", new { petId = mimi }, [mid.Item, low.Item], surface: "people_page");
    library.Sweep([.. references.Select(photo => photo.Item), mid.Item, low.Item, mine.Item]);
    library.Run("faces.assign", new { personId = mimi }, [mine.Face]);
    var faces = library.Queries.FacesByBand(mimi, [("look", 10), ("maybe", 10), ("auto", 10), ("sure", 10)])!;
    Require(faces["kind"]!.GetValue<string>() == "animal" && Math.Abs(faces["sure"]!.GetValue<double>() - 0.66) < 1e-6 && Math.Abs(faces["lookAgain"]!.GetValue<double>() - 0.50) < 1e-6, $"The faces read gives the cat's sure and look-again ({faces["sure"]}, {faces["lookAgain"]}).");
    string BandOf(string face) => new[] { "look", "maybe", "auto", "sure" }.First(band => faces["lists"]![band]!["tiles"]!.AsArray().Any(tile => tile!["faceId"]!.GetValue<string>() == face));
    Require(BandOf(references[0].Face) == "sure", "A reference face as like the pet's other faces as the high is Sure.");
    string Tiles() => string.Join("; ", new[] { "look", "maybe", "auto", "sure" }.SelectMany(band => faces["lists"]![band]!["tiles"]!.AsArray().Select(tile => $"{band}:{tile!["faceId"]!.GetValue<string>()[^3..]}={tile["likeness"]}/{tile["by"]}/{tile["looksLike"]?.ToJsonString()}")));
    Require(BandOf(mid.Face) == "maybe", $"A face from the low to the high is Probably ({BandOf(mid.Face)}; mid {mid.Face[^3..]}, low {low.Face[^3..]}, mine {mine.Face[^3..]}: {Tiles()}).");
    Require(BandOf(mine.Face) == "sure", "The user's own answer is Sure.");
    Require(BandOf(low.Face) == "look", $"A face under the low is Look again ({BandOf(low.Face)}).");

    var pet = library.Queries.Get(mimi)!;
    Require(pet["kind"]!.GetValue<string>() == "animal" && pet["species"]!.GetValue<string>() == "cat" && pet["speciesLabel"]!.GetValue<string>() == "Cat", "A pet reads in the person shape with its kind and species.");
    Require(pet["faceCounts"]!["faceTiles"]!.GetValue<int>() == 6 && pet["statistics"]!["photoCount"]!.GetValue<int>() == 6, $"A pet's read counts its faces and photos ({pet["faceCounts"]!.ToJsonString()}).");
    var list = library.Queries.ListPets(0, 10);
    Require(list["people"]!.AsArray().Count == 1 && list["people"]![0]!["photoCount"]!.GetValue<int>() == 6 && list["people"]![0]!["kind"]!.GetValue<string>() == "animal", "people.list with kind=animal lists the pets in the person shape.");
    Require(library.Queries.List(null, false, false, 0, 10)["people"]!.AsArray().Count == 0, "people.list of people lists no pet.");
  }

  /// <summary>
  /// On the public pictures, after <see cref="PetModelTests"/> learnt them: every group of animals' faces is of one
  /// species, and the candidates of an animal face are pets, at most the short list.
  /// </summary>
  public static void OnPublicPictures(FaceTestLibrary library, IReadOnlyList<(string Name, string Species)> individuals, IReadOnlyList<(string Individual, string MinnexItemId)> pictures)
  {
    var species = individuals.ToDictionary(entry => entry.Name, entry => entry.Species, StringComparer.Ordinal);
    var groups = library.Queries.UnknownGroups(1, 0, PeopleQueries.MaxPageSize, 4, "animal")["groups"]!.AsArray();
    var petSpecies = library.Rows("SELECT id || '|' || species FROM persons WHERE kind = 'pet';").Select(row => row.Split('|')).ToDictionary(row => row[0], row => row[1], StringComparer.Ordinal);
    foreach (var group in groups)
    {
      var groupSpecies = group!["species"]!.GetValue<string>();
      var tileSpecies = group["tiles"]!.AsArray().Select(tile => library.Scalar<string>("SELECT species FROM faces WHERE id = $id;", ("$id", tile!["faceId"]!.GetValue<string>()))).Distinct().ToList();
      Require(tileSpecies.Count == 1 && tileSpecies[0] == groupSpecies, $"A group of animals' faces is of one species ({string.Join(", ", tileSpecies)}).");
      var candidates = library.Queries.Candidates([group["tiles"]![0]!["faceId"]!.GetValue<string>()], null, null, photoFace: false)["candidates"]!.AsArray();
      Require(candidates.All(candidate => petSpecies.ContainsKey(candidate!["personId"]!.GetValue<string>())) && candidates.Count <= NameCandidates.MaximumCandidates, "The candidates of an animal face are pets, at most the short list.");
    }

    Console.WriteLine($"On the public pictures: {groups.Count} groups of animals' faces, each of one species, with pets as candidates ({individuals.Count} individuals, {pictures.Count} pictures).");
    _ = species;
  }
}
