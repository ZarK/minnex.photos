using System.Globalization;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.People;

/// <summary>
/// The species of a pet ranks the names an animal face is offered and never removes one: a pet of the faces' species
/// scores 0.3 more, a pet of another species, of a species no set learns or of none is still scored, suggested and
/// named by its likeness, and the list stays the short list of people. Shown on made-up animal embeddings of the animal
/// model's size.
/// </summary>
internal static class PetRankingTests
{
  public static void Run()
  {
    SpeciesRanksCandidatesAndNeverRemovesThem();
    TheCandidateListIsShort();
    APetOfAnotherStoredSpeciesIsSuggested();
    APetWithFacesOfTwoSpeciesReadsItsBands();
  }

  /// <summary>
  /// Four pets named on cats' faces by hand, a cat, a dog, a rabbit and one with no species: each is a candidate of an
  /// unnamed cat face, only the cat gets the species' 0.3, and the pet the face looks like is first; for a face like
  /// none of them all four are listed and the cat is first.
  /// </summary>
  private static void SpeciesRanksCandidatesAndNeverRemovesThem()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(201, FaceLearningSet.AnimalDimensions);
    var people = new SyntheticFaces(202);
    // Like Rex between the cat's low and high: offered, not named for the user.
    animals.LookAlike("rex-like", "rex", 0.6);
    var pets = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["mimi"] = Pet(library, "Mimi", "cat"),
      ["rex"] = Pet(library, "Rex", "dog"),
      ["tass"] = Pet(library, "Tass", "rabbit"),
      ["milo"] = Pet(library, "Milo", null),
    };
    var items = new List<string>();
    var day = 0;
    foreach (var (identity, pet) in pets)
    {
      var faces = new List<string>();
      for (var index = 0; index < 3; index++)
      {
        var item = library.AddItem($"{identity}{index}", new DateTime(2018, 1, 1).AddDays(day++ * 5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        faces.Add(library.AddAnimalFace(item, "cat", animals.Face(identity, 0.01)));
        items.Add(item);
      }

      library.Sweep([.. items]);
      library.Run("faces.assign", new { personId = pet }, [.. faces]);
    }

    var anna = library.Person("Anna");
    var annaItem = library.AddItem("anna", "2018-06-01");
    var annaFace = library.AddFace(annaItem, people.Face("anna"));
    // Years after the named photos, so no pet is "around at the time".
    var likeRex = library.AddItem("like-rex", "2024-01-01");
    var likeRexFace = library.AddAnimalFace(likeRex, "cat", animals.Face("rex-like", 0.01));
    var stranger = library.AddItem("stranger", "2024-03-01");
    var strangerFace = library.AddAnimalFace(stranger, "cat", animals.Face("stranger", 0.01));
    library.Sweep([.. items, annaItem, likeRex, stranger]);
    library.Run("faces.assign", new { personId = anna }, [annaFace]);

    var list = Candidates(library, likeRexFace);
    Require(list.Select(entry => entry.Person).ToHashSet().SetEquals(pets.Values), $"Every pet, of any species or of none, is a candidate of a cat's face, and no person ({Show(list, pets)}).");
    foreach (var (identity, pet) in pets)
    {
      var entry = list.Single(candidate => candidate.Person == pet);
      var bonus = entry.Score - entry.Likeness;
      Require(Math.Abs(bonus - (identity == "mimi" ? 0.3 : 0)) < 0.002, $"Only the cat gets the species' addition ({identity}: {bonus:F3}).");
    }

    Require(list[0].Person == pets["rex"], $"The dog the cat's face looks like is first ({Show(list, pets)}).");
    var unlike = Candidates(library, strangerFace);
    Require(unlike.Count == 4 && unlike[0].Person == pets["mimi"], $"For a face like none of them the four are listed and the cat is first ({Show(unlike, pets)}).");
  }

  /// <summary>
  /// Eight pets named on cats' faces, stored as cats, dogs, rabbits and with no species, and four pets with no face: an
  /// unnamed cat face is offered five, ordered by score, none of the four; the photo sheet six at most.
  /// </summary>
  private static void TheCandidateListIsShort()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(203, FaceLearningSet.AnimalDimensions);
    var items = new List<string>();
    for (var cat = 0; cat < 8; cat++)
    {
      var pet = Pet(library, $"Cat{cat}", new[] { "cat", "dog", "rabbit", null }[cat % 4]);
      var faces = new List<string>();
      for (var index = 0; index < 3; index++)
      {
        var item = library.AddItem($"cat{cat}-{index}", new DateTime(2018, 1, 1).AddDays((cat * 3) + index).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        faces.Add(library.AddAnimalFace(item, "cat", animals.Face($"cat{cat}", 0.01)));
        items.Add(item);
      }

      library.Sweep([.. items]);
      library.Run("faces.assign", new { personId = pet }, [.. faces]);
    }

    var empty = Enumerable.Range(0, 4).Select(index => Pet(library, $"Empty{index}", index % 2 == 0 ? "cat" : "dog")).ToList();
    var unnamed = library.AddItem("unnamed", "2024-01-01");
    var face = library.AddAnimalFace(unnamed, "cat", animals.Face("cat0", 0.2));
    library.Sweep([.. items, unnamed]);
    var list = library.Queries.Candidates([face], null, null, photoFace: false)["candidates"]!.AsArray();
    var scores = list.Select(entry => entry!["score"]!.GetValue<double>()).ToList();
    Require(list.Count == NameCandidates.MaximumCandidates, $"Eight cats with faces give the short list of five ({list.Count}).");
    Require(scores.SequenceEqual(scores.OrderByDescending(score => score)), "The list is ordered by score.");
    Require(!list.Any(entry => empty.Contains(entry!["personId"]!.GetValue<string>())), "A pet with no likeness and no reason is not listed.");
    var photo = library.Queries.Candidates([face], null, null, photoFace: true)["candidates"]!.AsArray();
    Require(photo.Count <= NameCandidates.MaximumCandidates + 1, $"The photo sheet offers six at most ({photo.Count}).");
  }

  /// <summary>
  /// Bella is stored as a dog and named by hand on three cat faces: cat faces like hers in other photos (between the cat's
  /// low and high) are suggested as her and "Is this Bella?" offers them; a group of cat faces less like her, which no
  /// face suggests, has her as its first candidate; a face as like as her own is named as her for the user. Her species
  /// stays.
  /// </summary>
  private static void APetOfAnotherStoredSpeciesIsSuggested()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(204, FaceLearningSet.AnimalDimensions);
    animals.LookAlike("bella-mid", "bella", 0.68);
    animals.LookAlike("bella-far", "bella", 0.45);
    var bella = Pet(library, "Bella", "dog");
    var named = new List<string>();
    var items = new List<string>();
    for (var index = 0; index < 3; index++)
    {
      var item = library.AddItem($"bella{index}", new DateTime(2021, 1, 1).AddDays(index * 7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
      named.Add(library.AddAnimalFace(item, "cat", animals.Face("bella", 0.005)));
      items.Add(item);
    }

    var like = new List<string>();
    for (var index = 0; index < 3; index++)
    {
      var item = library.AddItem($"mid{index}", new DateTime(2021, 6, 1).AddDays(index * 7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
      like.Add(library.AddAnimalFace(item, "cat", animals.Face("bella-mid", 0.005)));
      items.Add(item);
    }

    var far = new List<string>();
    for (var index = 0; index < 3; index++)
    {
      var item = library.AddItem($"far{index}", new DateTime(2021, 3, 1).AddDays(index * 7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
      far.Add(library.AddAnimalFace(item, "cat", animals.Face("bella-far", 0.005)));
      items.Add(item);
    }

    library.Sweep([.. items]);
    library.Run("faces.assign", new { personId = bella }, [.. named]);
    var suggested = library.People.Read(generation => like.Select(face => generation.Session.SuggestionPerson[generation.RowOfFace[face]] is var person and >= 0 ? generation.PersonId(person) : null).ToList());
    Require(suggested.All(person => person == bella), $"Each cat face like hers is suggested as the dog Bella ({string.Join(", ", suggested)}).");
    var group = library.Queries.UnknownGroup(far[0]);
    Require(group?["candidates"]?[0]?["personId"]?.GetValue<string>() == bella, $"Bella is the first candidate of the group of cat faces less like her ({group?["candidates"]?.ToJsonString()}).");
    var offered = library.Queries.Suggestions(bella)!["tiles"]!.AsArray().Select(tile => tile!["faceId"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
    Require(like.All(offered.Contains), "\"Is this Bella?\" offers the faces like hers.");

    var same = library.AddItem("same", "2021-09-01");
    var sameFace = library.AddAnimalFace(same, "cat", animals.Face("bella", 0.005));
    library.Sweep([.. items, same]);
    Require(library.Scalar<string?>("SELECT person_id FROM face_automatic_names WHERE face_id = $id;", ("$id", sameFace)) == bella, "A face as like as her own is named as Bella for the user.");
    Require(library.Scalar<string>("SELECT species FROM persons WHERE id = $id;", ("$id", bella)) == "dog", "Bella stays a dog.");
  }

  /// <summary>
  /// A pet named in files on three cat faces and three dog faces: each face reads in the band of its own set's thresholds,
  /// and no face is Look again for the faces of the other set.
  /// </summary>
  private static void APetWithFacesOfTwoSpeciesReadsItsBands()
  {
    using var library = new FaceTestLibrary();
    var animals = new SyntheticFaces(205, FaceLearningSet.AnimalDimensions);
    var luna = Pet(library, "Luna", null);
    var items = new List<string>();
    var faces = new List<(string Face, string Species)>();
    foreach (var species in new[] { "cat", "dog" })
    {
      for (var index = 0; index < 3; index++)
      {
        var item = library.AddItem($"{species}{index}", new DateTime(2021, 1, 1).AddDays(items.Count * 7).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        faces.Add((library.AddAnimalFace(item, species, animals.Face($"luna-{species}", 0.005)), species));
        NameInFile(library, item, "Luna");
        items.Add(item);
      }
    }

    library.Sweep([.. items]);
    var read = library.Queries.FacesByBand(luna, [("look", 10), ("maybe", 10), ("auto", 10), ("sure", 10)])!;
    string BandOf(string face) => new[] { "look", "maybe", "auto", "sure" }.First(band => read["lists"]![band]!["tiles"]!.AsArray().Any(tile => tile!["faceId"]!.GetValue<string>() == face));
    var bands = faces.Select(face => $"{face.Species}:{BandOf(face.Face)}").ToList();
    Require(faces.All(face => library.Scalar<string?>("SELECT owner_person_id FROM face_people WHERE face_id = $id;", ("$id", face.Face)) == luna), "Luna owns the faces her regions lie on, of both species.");
    Require(bands.All(band => band.EndsWith(":sure", StringComparison.Ordinal)), $"Each face is in the band of its own set: alike faces of one set are Sure, none is Look again ({string.Join(", ", bands)}).");
  }

  private static string Pet(FaceTestLibrary library, string name, string? species) =>
      library.Run("pets.create", species is null ? (object)new { name } : new { name, species }, surface: "people_page").Created["personId"]!.GetValue<string>();

  /// <summary>A name region of the photo's file over the default box of an animal face.</summary>
  private static void NameInFile(FaceTestLibrary library, string item, string name)
  {
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", item));
    EmbeddedPersonNames.Replace(command, revision, new[] { new EmbeddedPersonName(name, EmbeddedPersonNames.FileSource, new FaceBox(0.5, 0.5, 0.4, 0.4)) });
  }

  private static List<(string Person, double Score, double Likeness)> Candidates(FaceTestLibrary library, string face) =>
      [.. library.Queries.Candidates([face], null, null, photoFace: false)["candidates"]!.AsArray().Select(entry => (
          entry!["personId"]!.GetValue<string>(),
          entry["score"]!.GetValue<double>(),
          entry["likeness"]?.GetValue<double>() ?? double.NaN))];

  private static string Show(IEnumerable<(string Person, double Score, double Likeness)> list, IReadOnlyDictionary<string, string> pets) =>
      string.Join(", ", list.Select(entry => $"{pets.FirstOrDefault(pet => pet.Value == entry.Person).Key ?? entry.Person}={entry.Score:F3}/{entry.Likeness:F3}"));

  private static void Require(bool condition, string message) => FaceStageTests.Require(condition, message);
}
