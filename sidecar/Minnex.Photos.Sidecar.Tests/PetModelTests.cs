using System.Diagnostics;
using System.Globalization;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.People;

/// <summary>
/// The animal stages on public pictures of known cats and dogs, with the local models on the CPU. The pictures are a folder
/// <c>MINNEX_PETS_TESTDATA</c> of <c>&lt;individual&gt;/*.jpg</c>, where an individual's name starts with <c>cat-</c> or <c>dog-</c>
/// (the pictures of <c>testdata/selections/pets_commons.json</c>). detect_pets must write the animals as animal faces, keep
/// their ids when it detects again and read nothing it has read; the thresholds of <see cref="PetThresholds"/> are measured
/// here through the people engine: the first five pictures of each individual (of one animal of its species) are put with
/// its pet, the faces are matched and learnt (match_faces, learn_people) with automatic naming off, and every other animal
/// face is scored by the animal set's <see cref="FaceLearningSession.PersonScores"/>; learn_people must then decide as the
/// measurement did. With <c>MINNEX_PETS_GRID=1</c> the whole grid of high scores and margins is printed.
/// </summary>
internal static class PetModelTests
{
  private const int ConfirmedPerIndividual = 5;

  /// <summary>
  /// What was measured with the constants of <see cref="PetThresholds"/> on the 20 public individuals of the folder,
  /// one entry per species: the least share of matched faces that are of the pet they are matched with (animals of pets
  /// not in the library counted as wrong), the least share of the faces of known pets that are matched, the least share
  /// of faces offered that are of the pet offered, the least share of the faces of known pets that are matched or offered
  /// with their pet, the least purity of the groups, and the least share of all faces grouped when no pet is known.
  /// </summary>
  private static readonly Dictionary<string, Floors> Measured = new(StringComparer.Ordinal)
  {
    // Measured again through the animal set's nearest faces (issue #74): the cats' offers were 62% and 88% when every
    // reference was scored on main, 56.2% and 86.8% now; the thresholds hold by their rules (high 0.66 still the lowest
    // score with 95% right a step either side, low 0.50 still right more often than not).
    ["cat"] = new(0.95, 0.33, 0.56, 0.86, 0.95, 0.32),
    ["dog"] = new(0.95, 0.64, 0.81, 0.93, 0.95, 0.52),
  };

  private sealed record Floors(double MatchedPrecision, double MatchedRecall, double ReviewPrecision, double Surfaced, double GroupPurity, double GroupCoverage);

  public static Task RunAsync(bool requireModels)
  {
    var folder = Environment.GetEnvironmentVariable("MINNEX_PETS_TESTDATA");
    var modelsRoot = PackStoreRoot.Resolve();
    using var runtime = new ModelRuntime(new ModelRuntimeOptions(modelsRoot, "cpu", ModelCatalog.DefaultImageModelId, TimeSpan.FromMinutes(1), 0));
    if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
    {
      FaceStageTests.Require(!requireModels, "The pet stage tests with models need the folder MINNEX_PETS_TESTDATA of <individual>/*.jpg.");
      TestGroups.Skip("PetModelTests", "a folder of pictures of cats and dogs (MINNEX_PETS_TESTDATA)");
      return Task.CompletedTask;
    }

    if (!DetectPetsStageExecutor.IsInstalled(runtime))
    {
      FaceStageTests.Require(!requireModels, $"The pet stage tests with models need the animal models in {modelsRoot}.");
      TestGroups.Skip("PetModelTests", "the animal model packs");
      return Task.CompletedTask;
    }

    var individuals = Directory.GetDirectories(folder)
        .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
        .Where(path => SpeciesOf(path) is not null)
        .Select(path => (Name: Path.GetFileName(path), Species: SpeciesOf(path)!, Pictures: Directory.GetFiles(path, "*.jpg").Order(StringComparer.Ordinal).ToArray()))
        .Where(entry => entry.Pictures.Length > 0)
        .ToList();
    FaceStageTests.Require(individuals.Count >= 2, "The folder holds pictures of cats and dogs.");
    using var library = new FaceTestLibrary();
    var seeded = Seed(library, individuals);
    var items = seeded.Select(entry => entry.MinnexItemId).ToArray();

    var watch = Stopwatch.StartNew();
    var results = Detect(library, runtime, items);
    watch.Stop();
    FaceStageTests.Require(results.All(result => result.Result.Success), "detect_pets completes every minnex item.");
    Console.WriteLine($"detect_pets on the CPU through the model lane: {items.Length} public pictures, {library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE kind = 'animal';")} animals, {watch.Elapsed.TotalSeconds:F1} s.");
    FaceStageTests.Require(library.Scalar<long>("SELECT COUNT(*) FROM faces AS f JOIN face_embeddings AS e ON e.face_ordinal = f.ordinal WHERE f.kind = 'animal' AND e.model = $model AND length(e.vector) = 384 AND f.species IN ('cat', 'dog') AND f.px > 0;", ("$model", DetectPetsStageExecutor.EmbeddingModelId)) == library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE kind = 'animal';"), "Each animal is an animal face of its species with an embedding of 384 values of the animal model.");

    DetectingAgainReadsNothingAndKeepsFaceIds(library, runtime, items);
    var crops = ReadCrops(library, seeded);
    Measure(library, individuals, seeded, crops, items);
    AnimalLearningTests.OnPublicPictures(library, individuals.Select(entry => (entry.Name, entry.Species)).ToList(), seeded.Select(picture => (picture.Individual, picture.MinnexItemId)).ToList());
    AnAnimalsHeadIsAnAnimalFaceOnly(runtime, individuals);
    return Task.CompletedTask;
  }

  /// <summary>
  /// The face detector of people also finds the heads of cats and dogs. On the public pictures of the folder, measured
  /// with the rule of <see cref="AnimalHeads"/> (issue #74): detect_faces finds 136 faces in 266 pictures; 25 of them
  /// touch an animal detect_pets finds. 22 of these are no person's face (21 heads of cats and dogs and a dog's eye, one
  /// a cloth under a dog) and lie with 0.545 to 1 of their box on the animal: they are taken out. The other 3 stay: a
  /// girl's face under a box the detector called a dog (0.968 on it, its top 1.52 face heights under the top of the
  /// person the detector finds there), a woman's face beside her cat (0.049 on it) and a wall found as a face (0.157 on
  /// a cat). The 111 faces that touch no animal stay. The rule holds in both orders:
  /// detect_pets after read_faces takes the stored faces out, and faces detected again after the animals make the
  /// photo's animals current no longer, so detect_pets runs again and takes them out again.
  /// </summary>
  private static void AnAnimalsHeadIsAnAnimalFaceOnly(ModelRuntime runtime, List<(string Name, string Species, string[] Pictures)> individuals)
  {
    if (!FaceTests.ModelsInstalled(PackStoreRoot.Resolve()) || !TestResources.HasPacks(ModelCatalog.SiglipBaseId))
    {
      TestGroups.Skip("PetModelTests: an animal's head is an animal face only", "the face model packs and the image model");
      return;
    }

    using var library = new FaceTestLibrary();
    var seeded = Seed(library, individuals);
    var items = seeded.Select(entry => entry.MinnexItemId).ToArray();
    var work = items.Select((id, index) => new PipelineWorkItem($"item_{index}", index, null, null, id)).ToArray();
    void DetectFaces()
    {
      foreach (var batch in work.Chunk(DetectFacesStageExecutor.ItemsPerBatch))
      {
        PipelineEngineTestSupport.RunLaneBatch(new DetectFacesStageExecutor(library.Path, runtime), library.Path, "job_faces", "subtask_detect", FaceStageContracts.DetectFacesStageId, batch, default);
      }
    }

    DetectFaces();
    foreach (var batch in work.Chunk(ReadFacesStageExecutor.ItemsPerBatch))
    {
      PipelineEngineTestSupport.RunLaneBatch(new ReadFacesStageExecutor(library.Path, runtime), library.Path, "job_faces", "subtask_read", FaceStageContracts.ReadFacesStageId, batch, default);
    }

    const string People = "SELECT COUNT(*) FROM faces WHERE kind = 'person' AND state = 'current';";
    var found = library.Scalar<long>(People);
    FaceStageTests.Require(found == 136, $"detect_faces finds 136 faces in the pictures of the folder, found {found}.");
    FaceStageTests.Require(library.Scalar<long>("SELECT COUNT(*) FROM face_attributes;") > 0, "read_faces read the faces before the animals are found.");
    string FaceOf(string individual, string file) => library.Scalar<string>(
        "SELECT f.id FROM faces AS f WHERE f.kind = 'person' AND f.minnex_item_id = $item ORDER BY f.box_x LIMIT 1;",
        ("$item", seeded.Single(picture => picture.Individual == individual && Path.GetFileName(picture.Path) == file).MinnexItemId));
    var girl = FaceOf("cat-larry-the-cat", "02.jpg");
    var woman = FaceOf("cat-leerie-asian-cat", "03.jpg");

    // detect_pets after read_faces: the faces stored on the animals' heads go with what was read of them.
    Detect(library, runtime, items);
    void Holds(string when)
    {
      var left = library.Scalar<long>(People);
      FaceStageTests.Require(left == 114, $"{when}: the 22 faces that are no person's are taken out and 114 stay, {left} stay.");
      FaceStageTests.Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE id IN ($girl, $woman) AND kind = 'person' AND state = 'current';", ("$girl", girl), ("$woman", woman)) == 2, $"{when}: the faces of people who hold an animal stay.");
      FaceStageTests.Require(library.Scalar<long>("SELECT COUNT(*) FROM face_attributes AS a WHERE NOT EXISTS (SELECT 1 FROM faces AS f WHERE f.id = a.face_id);") == 0, $"{when}: no reading of a face taken out stays.");
      FaceStageTests.Require(library.Scalar<long>("SELECT COUNT(*) FROM face_detections AS d WHERE d.face_count <> (SELECT COUNT(*) FROM faces AS f WHERE f.minnex_item_id = d.minnex_item_id AND f.kind = 'person' AND f.detection_source = 'auto' AND f.state = 'current');") == 0, $"{when}: each photo's face count is the faces it keeps.");
    }

    Holds("detect_pets after read_faces");

    // Faces detected again after the animals: the photos with animals are asked for again, and the rule holds again.
    library.Execute("UPDATE face_detections SET revision_id = 'file_copy_revision_earlier';");
    DetectFaces();
    FaceStageTests.Require(library.Scalar<long>(People) == 136, "Detecting the faces again finds the animals' heads again.");
    var derivations = new EngineDerivationRequests();
    var asked = PetDetectionRules.RequestMissing(library.Path, derivations);
    var withAnimals = library.Scalar<long>("SELECT COUNT(*) FROM pet_detections WHERE state = 'detected';");
    FaceStageTests.Require(asked == withAnimals, $"Faces detected after the animals ask for the {withAnimals} photos with animals again, asked {asked}.");
    Detect(library, runtime, items);
    Holds("detect_faces after detect_pets");
    FaceStageTests.Require(PetDetectionRules.RequestMissing(library.Path, new EngineDerivationRequests()) == 0, "Once the animals are found after the faces, nothing is asked for.");
    Console.WriteLine("An animal's head is an animal face only: 22 of 136 faces taken out in both orders, the 3 people beside animals kept.");
  }

  private static string? SpeciesOf(string path)
  {
    var name = Path.GetFileName(path);
    return name.StartsWith("cat-", StringComparison.Ordinal) ? "cat" : name.StartsWith("dog-", StringComparison.Ordinal) ? "dog" : null;
  }

  private static IReadOnlyList<StageItemResult> Detect(FaceTestLibrary library, ModelRuntime runtime, string[] minnexItemIds)
  {
    var results = new List<StageItemResult>();
    foreach (var batch in minnexItemIds.Select((id, index) => new PipelineWorkItem($"item_{index}", index, null, null, id)).Chunk(DetectPetsStageExecutor.ItemsPerBatch))
    {
      results.AddRange(PipelineEngineTestSupport.RunLaneBatch(new DetectPetsStageExecutor(library.Path, runtime), library.Path, "job_pets", "subtask_detect", PetStageContracts.DetectPetsStageId, batch, default));
    }

    return results;
  }

  /// <summary>A minnex item per picture whose shown revision has the picture as its large tier, tagged with the species of its folder.</summary>
  private static List<Picture> Seed(FaceTestLibrary library, IEnumerable<(string Name, string Species, string[] Pictures)> individuals)
  {
    var seeded = new List<Picture>();
    var index = 0;
    foreach (var individual in individuals)
    {
      foreach (var path in individual.Pictures)
      {
        // Each individual's pictures are taken a week apart, so its groups span days.
        var minnexItemId = library.AddItem($"pet{index}", new DateTime(2021, 1, 1).AddDays(7 * index).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture));
        var revision = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", minnexItemId));
        library.Execute(
            """
            INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class,
                                             decode_path, encode_path, quality, settings, source_lineage, content_sha256)
            VALUES ($id, $revision, 'large', $path, 1024, 768, $size, 'jpeg', '2026-09-29T10:00:00.000Z', 'derived_thumbnail',
                    'libvips-still', 'libvips-jpeg', 88, '{}', '{}', NULL);
            INSERT INTO item_species (minnex_item_id, species) VALUES ($item, $species);
            """,
            ("$id", $"{revision}_large"),
            ("$revision", revision),
            ("$path", Path.GetFullPath(path)),
            ("$size", new FileInfo(path).Length),
            ("$item", minnexItemId),
            ("$species", individual.Species));
        seeded.Add(new Picture(individual.Name, individual.Species, path, minnexItemId));
        index++;
      }
    }

    return seeded;
  }

  private static void DetectingAgainReadsNothingAndKeepsFaceIds(FaceTestLibrary library, ModelRuntime runtime, string[] items)
  {
    var before = library.Rows("SELECT minnex_item_id || '|' || detected_at FROM pet_detections ORDER BY 1;");
    Detect(library, runtime, items);
    FaceStageTests.Require(library.Rows("SELECT minnex_item_id || '|' || detected_at FROM pet_detections ORDER BY 1;").SequenceEqual(before), "A current detection is not made again.");

    // A detection made again (another revision shows the same picture) keeps every animal face's id.
    const string Ids = "SELECT id FROM faces WHERE kind = 'animal' ORDER BY id;";
    const string Vectors = "SELECT hex(e.vector) FROM face_embeddings AS e JOIN faces AS f ON f.ordinal = e.face_ordinal WHERE f.kind = 'animal' ORDER BY f.id;";
    var ids = library.Rows(Ids);
    var vectors = library.Rows(Vectors);
    library.Execute("UPDATE pet_detections SET revision_id = 'file_copy_revision_earlier';");
    Detect(library, runtime, items);
    FaceStageTests.Require(library.Rows(Ids).SequenceEqual(ids), "Detecting again keeps every animal face's id.");
    FaceStageTests.Require(library.Rows(Vectors).SequenceEqual(vectors), "Detecting again gives the same embeddings.");
    FaceStageTests.Require(library.Scalar<long>("SELECT COUNT(*) FROM face_embeddings AS e JOIN faces AS f ON f.ordinal = e.face_ordinal WHERE f.kind = 'animal';") == ids.Count, "Each animal face has one embedding.");
    FaceStageTests.Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE kind = 'person';") == 0, "Animal detection writes no face of a person.");
    Console.WriteLine($"detect_pets keeps the ids of its {ids.Count} animal faces when it detects again.");
  }

  private sealed record Picture(string Individual, string Species, string Path, string MinnexItemId);

  private sealed record Crop(long Ordinal, string Id, string MinnexItemId, string Species);

  private static Dictionary<string, List<Crop>> ReadCrops(FaceTestLibrary library, IReadOnlyList<Picture> seeded)
  {
    var crops = seeded.ToDictionary(picture => picture.MinnexItemId, _ => new List<Crop>(), StringComparer.Ordinal);
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT ordinal, id, minnex_item_id, species FROM faces WHERE kind = 'animal' ORDER BY ordinal;";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      crops[reader.GetString(2)].Add(new Crop(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
    }

    return crops;
  }

  /// <summary>The best and second pet of a face, by individual, with their scores; null without a pet.</summary>
  private sealed record Ranked(string Best, double BestScore, string? Second, double SecondScore);

  /// <summary>A face to score: whose it is when that is known, and what the pets say of it.</summary>
  /// <param name="StrangerRanked">What the pets say of the face when its own pet is not in the library, as when the animal is a stranger.</param>
  private sealed record Candidate(Crop Crop, string Folder, string? Truth, bool Known, Ranked? Ranking, Ranked? StrangerRanked);

  /// <summary>The decision the thresholds give a ranking: matched (named for the user), review (offered) or nothing.</summary>
  private static string? Decide(Ranked? ranked, PetThresholds.Set set)
  {
    if (ranked is null)
    {
      return null;
    }

    var margin = ranked.Second is null ? ranked.BestScore : ranked.BestScore - ranked.SecondScore;
    if (ranked.BestScore >= set.High && margin >= set.Margin)
    {
      return "matched";
    }

    return ranked.BestScore >= set.Low ? "review" : null;
  }

  private static void Measure(FaceTestLibrary library, List<(string Name, string Species, string[] Pictures)> individuals, List<Picture> seeded, Dictionary<string, List<Crop>> crops, string[] items)
  {
    // Every animal of the folder, as when no pet is in the library and all are left to be grouped.
    library.Run("settings.set", new { key = "faces.autoNaming", value = "off" }, surface: "settings");
    library.Sweep(items);
    var noPets = Groups(library);

    // The user puts the first five pictures of each individual that show one animal of its species with its pet.
    var confirmed = new Dictionary<string, List<Picture>>(StringComparer.Ordinal);
    foreach (var individual in individuals)
    {
      confirmed[individual.Name] = seeded
          .Where(picture => picture.Individual == individual.Name && crops[picture.MinnexItemId].Count(crop => crop.Species == individual.Species) == 1)
          .Take(ConfirmedPerIndividual)
          .ToList();
    }

    var petIds = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var individual in individuals)
    {
      var pet = library.Run("pets.create", new { name = individual.Name, species = individual.Species }, surface: "people_page").Created["personId"]!.GetValue<string>();
      petIds[individual.Name] = pet;
      library.Run("pets.addPhotos", new { petId = pet }, confirmed[individual.Name].Select(picture => picture.MinnexItemId).Order(StringComparer.Ordinal).ToArray(), surface: "people_page");
    }

    var individualOf = petIds.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);
    library.Sweep(items);
    var confirmedItems = confirmed.Values.SelectMany(list => list).Select(picture => picture.MinnexItemId).ToHashSet(StringComparer.Ordinal);
    var candidates = library.People.Read(generation =>
    {
      var session = generation.Session;
      Ranked? Rank(int row, int leaveOut)
      {
        var scores = session.PersonScores(row, leaveOut);
        return scores.Best < 0
            ? null
            : new Ranked(individualOf[generation.PersonId(scores.Best)!], scores.BestScore, scores.Second < 0 ? null : individualOf[generation.PersonId(scores.Second)!], scores.SecondScore);
      }

      var list = new List<Candidate>();
      foreach (var picture in seeded)
      {
        var own = crops[picture.MinnexItemId];
        foreach (var crop in own)
        {
          var row = generation.RowOfFace[crop.Id];
          if (confirmedItems.Contains(picture.MinnexItemId) && crop.Species == picture.Species)
          {
            // The animal of a picture the user put with a pet is the pet's reference face, not a face to score.
            FaceStageTests.Require(session.Owner[row] == generation.PersonOrdinal(petIds[picture.Individual]) && session.OwnerSource[row] == FaceOwnerSource.Metadata, "The one animal of its species in a photo put with a pet is the pet's reference face.");
            continue;
          }

          var sameSpecies = own.Count(other => other.Species == picture.Species);
          // A picture of one animal of the folder's species shows that individual; an animal of the other species is nobody's;
          // a picture of several animals of the species does not say which is which, and is left out of the counts.
          var (truth, known) = crop.Species != picture.Species ? ((string?)null, true) : sameSpecies == 1 ? (picture.Individual, true) : (null, false);
          var strangers = truth is null ? null : Rank(row, generation.PersonOrdinal(petIds[truth]));
          list.Add(new Candidate(crop, picture.Individual, truth, known, Rank(row, -1), strangers));
        }
      }

      return list;
    });

    // Every measure of both species is printed before any is held against its floor.
    var failures = new List<string>();
    void Check(bool condition, string message)
    {
      if (!condition)
      {
        failures.Add(message);
      }
    }

    foreach (var species in new[] { "cat", "dog" })
    {
      var inSpecies = candidates.Where(candidate => candidate.Crop.Species == species).ToList();
      var scored = inSpecies.Where(candidate => candidate.Known).ToList();
      var pets = individuals.Where(individual => individual.Species == species).ToList();
      Console.WriteLine($"{species}: {pets.Count} individuals, {pets.Sum(pet => confirmed[pet.Name].Count)} confirmed pictures, {inSpecies.Count} faces to score ({scored.Count(candidate => candidate.Truth is not null)} of known pets, {scored.Count(candidate => candidate.Truth is null)} of other animals, {inSpecies.Count - scored.Count} in pictures of several animals).");
      if (Environment.GetEnvironmentVariable("MINNEX_PETS_GRID") == "1")
      {
        PrintGrid(species, scored);
      }

      var set = PetThresholds.For(species);
      var floors = Measured[species];
      var result = Evaluate(scored, set);
      Console.WriteLine($"{species} at high {set.High:F2}, margin {set.Margin:F2}, low {set.Low:F2}: matched {result.Matched} faces, precision {result.KnownPrecision:P1} ({result.MatchedPrecision:P1} with {result.Strangers} strangers matched), recall {result.MatchedRecall:P1}; offered {result.Review} faces ({result.ReviewShare:P1} of all) and {result.StrangerReviews} strangers, precision {result.ReviewPrecision:P1}; matched or offered with the right pet {result.Surfaced:P1}.");
      Check(result.MatchedPrecision >= 0.95 && result.MatchedPrecision >= floors.MatchedPrecision, $"{species}: the faces matched are of the pet matched at least {floors.MatchedPrecision:P1} of the time, strangers counted as wrong (measured {result.MatchedPrecision:P1}).");
      Check(result.MatchedRecall >= floors.MatchedRecall, $"{species}: at least {floors.MatchedRecall:P1} of the faces of known pets are matched (measured {result.MatchedRecall:P1}).");
      Check(result.ReviewPrecision >= floors.ReviewPrecision, $"{species}: at least {floors.ReviewPrecision:P1} of the faces offered are of the pet offered, strangers counted as wrong (measured {result.ReviewPrecision:P1}).");
      Check(result.Surfaced >= floors.Surfaced, $"{species}: at least {floors.Surfaced:P1} of the faces of known pets are matched or offered with their pet (measured {result.Surfaced:P1}).");

      // The groups learn_people forms of the faces no pet matches or is offered for, and of every face when no pet is known.
      var truthOf = candidates.Where(candidate => candidate.Known).ToDictionary(candidate => candidate.Crop.Id, candidate => candidate.Truth ?? "(nobody)", StringComparer.Ordinal);
      var (purity, covered, groups) = GroupPurity(Groups(library), species, truthOf);
      Console.WriteLine($"{species} at link {set.Link:F2}: {groups} groups hold {covered} faces no pet is offered for, purity {purity:P1}.");
      Check(purity >= floors.GroupPurity, $"{species}: the groups are of one individual at least {floors.GroupPurity:P1} of the time (measured {purity:P1}).");

      var everyone = seeded.SelectMany(picture => crops[picture.MinnexItemId].Select(crop => (crop, picture))).Where(entry => entry.crop.Species == species).ToList();
      var allTruth = everyone
          .Where(entry => entry.crop.Species != entry.picture.Species || crops[entry.picture.MinnexItemId].Count(other => other.Species == entry.picture.Species) == 1)
          .ToDictionary(entry => entry.crop.Id, entry => entry.crop.Species != entry.picture.Species ? "(nobody)" : entry.picture.Individual, StringComparer.Ordinal);
      var (allPurity, allCovered, allGroups) = GroupPurity(noPets, species, allTruth);
      Console.WriteLine($"{species} without any pet at link {set.Link:F2}: {allGroups} groups hold {allCovered} of {everyone.Count} faces, purity {allPurity:P1}.");
      Check(allPurity >= floors.GroupPurity && allCovered >= floors.GroupCoverage * everyone.Count, $"{species}: with no pet the groups are of one individual at least {floors.GroupPurity:P1} of the time (measured {allPurity:P1}) and hold at least {floors.GroupCoverage:P1} of the faces (measured {(double)allCovered / everyone.Count:P1}).");
    }

    TheSweepDecidesAsTheMeasurementDid(library, items, petIds, candidates);
    FaceStageTests.Require(failures.Count == 0, string.Join(" ", failures));
  }

  /// <summary>The unknown groups learn_people formed, by species: each group's face ids.</summary>
  private static List<(string Species, List<string> Faces)> Groups(FaceTestLibrary library) => library.People.Read(generation =>
      generation.Session.Groups
          .Select(group => (FaceSets.SpeciesOf(generation.SetOfFace(group.Faces[0])) ?? "person", group.Faces.Select(face => generation.FaceIds[face]).ToList()))
          .ToList());

  /// <param name="MatchedPrecision">The share of faces matched that are of the pet they are matched with, the matches that animals whose pet is not in the library would get counted as wrong.</param>
  /// <param name="KnownPrecision">The same without those strangers.</param>
  /// <param name="Strangers">How many animals whose pet is not in the library would be matched with another pet.</param>
  /// <param name="ReviewPrecision">The share of faces offered that are of the pet offered, strangers offered counted as wrong.</param>
  /// <param name="Surfaced">The share of the faces of known pets that are matched with their pet or offered with it.</param>
  private sealed record Evaluation(double MatchedPrecision, double KnownPrecision, double MatchedRecall, int Matched, int Strangers, double ReviewPrecision, double ReviewShare, int Review, int StrangerReviews, double Surfaced);

  /// <summary>Matched precision and recall, and the offers' precision and share, over the faces whose owner is known; every face also counts once as a stranger.</summary>
  private static Evaluation Evaluate(List<Candidate> scored, PetThresholds.Set set)
  {
    int matched = 0, right = 0, review = 0, reviewRight = 0, strangers = 0, strangerReviews = 0;
    foreach (var candidate in scored)
    {
      if (candidate.StrangerRanked is not null && Decide(candidate.StrangerRanked, set) is { } asStranger)
      {
        if (asStranger == "matched")
        {
          strangers++;
        }
        else
        {
          strangerReviews++;
        }
      }

      var decision = Decide(candidate.Ranking, set);
      if (decision is null)
      {
        continue;
      }

      var ok = candidate.Ranking!.Best == candidate.Truth;
      if (decision == "matched")
      {
        matched++;
        right += ok ? 1 : 0;
      }
      else
      {
        review++;
        reviewRight += ok ? 1 : 0;
      }
    }

    var known = scored.Count(candidate => candidate.Truth is not null);
    return new Evaluation(
        matched + strangers == 0 ? 1 : (double)right / (matched + strangers),
        matched == 0 ? 1 : (double)right / matched,
        known == 0 ? 0 : (double)right / known,
        matched,
        strangers,
        review + strangerReviews == 0 ? 1 : (double)reviewRight / (review + strangerReviews),
        scored.Count == 0 ? 0 : (double)review / scored.Count,
        review,
        strangerReviews,
        known == 0 ? 0 : (double)(right + reviewRight) / known);
  }

  /// <summary>The purity of the groups of a species over the faces whose animal is known, the faces they hold and how many groups there are.</summary>
  private static (double Purity, int Covered, int Groups) GroupPurity(List<(string Species, List<string> Faces)> groups, string species, IReadOnlyDictionary<string, string> truthOf)
  {
    int inGroups = 0, plurality = 0, covered = 0, count = 0;
    foreach (var (_, faces) in groups.Where(group => group.Species == species))
    {
      count++;
      covered += faces.Count;
      var truths = faces.Where(truthOf.ContainsKey).Select(face => truthOf[face]).ToList();
      if (truths.Count == 0)
      {
        continue;
      }

      inGroups += truths.Count;
      plurality += truths.GroupBy(truth => truth).Max(set => set.Count());
    }

    return (inGroups == 0 ? 1 : (double)plurality / inGroups, covered, count);
  }

  private static void PrintGrid(string species, List<Candidate> scored)
  {
    Console.WriteLine($"{species}: matched precision (strangers counted as wrong) / recall / strangers matched, over high (rows) and margin (columns)");
    var margins = new[] { 0.0, 0.01, 0.02, 0.03, 0.05, 0.08 };
    Console.WriteLine("high   " + string.Join("  ", margins.Select(margin => $"m{margin:F2}      ")));
    for (var high = 0.44; high <= 0.721; high += 0.01)
    {
      var cells = margins.Select(margin =>
      {
        var result = Evaluate(scored, new PetThresholds.Set(high, margin, high, 1));
        return $"{result.MatchedPrecision:P1}/{result.MatchedRecall:P1}/{result.Strangers,2}";
      });
      Console.WriteLine($"{high:F2}   " + string.Join("  ", cells));
    }

    var known = scored.Count(candidate => candidate.Truth is not null);
    Console.WriteLine($"{species}: offers below the chosen high and margin, by low (precision, share of all scored, faces)");
    var chosen = PetThresholds.For(species);
    for (var low = 0.20; low <= chosen.High + 0.001; low += 0.05)
    {
      var result = Evaluate(scored, new PetThresholds.Set(chosen.High, chosen.Margin, low, 1));
      Console.WriteLine($"low {low:F2}: matched {result.Matched}, offered {result.Review,3} ({result.ReviewShare:P1}) and {result.StrangerReviews,3} strangers, precision {result.ReviewPrecision:P1}; matched or offered with the right pet {result.Surfaced:P1} of {known} known");
    }
  }

  /// <summary>
  /// learn_people on the library the pictures were detected in decides for every face as the measurement did: with
  /// automatic naming off it offers each face the pet the thresholds offer or match it with; with naming on it names the
  /// faces the thresholds match (one face per pet in a photo), and writes nothing the user said.
  /// </summary>
  private static void TheSweepDecidesAsTheMeasurementDid(FaceTestLibrary library, string[] items, Dictionary<string, string> petIds, List<Candidate> candidates)
  {
    var decided = candidates
        .Select(candidate => (candidate.Crop, Decision: Decide(candidate.Ranking, PetThresholds.For(candidate.Crop.Species)), candidate.Ranking))
        .Where(entry => entry.Decision is not null)
        .ToList();
    var offered = library.Rows("SELECT p.face_id || '|' || p.suggestion_person_id FROM face_people AS p JOIN faces AS f ON f.id = p.face_id WHERE f.kind = 'animal' AND p.suggestion_person_id IS NOT NULL ORDER BY 1;");
    var expectedOffers = decided.Select(entry => $"{entry.Crop.Id}|{petIds[entry.Ranking!.Best]}").Order(StringComparer.Ordinal).ToList();
    FaceStageTests.Require(offered.SequenceEqual(expectedOffers), $"With naming off, learn_people offers each animal face the pet the measurement offers or matches it with ({offered.Count} of {expectedOffers.Count}).");

    var put = library.Scalar<long>("SELECT COUNT(*) FROM pet_photos;");
    library.Run("settings.set", new { key = "faces.autoNaming", value = "on" }, surface: "settings");
    var watch = Stopwatch.StartNew();
    library.Sweep(items);
    watch.Stop();
    var named = library.Rows("SELECT n.face_id || '|' || n.person_id FROM face_automatic_names AS n JOIN faces AS f ON f.id = n.face_id WHERE f.kind = 'animal' ORDER BY 1;");
    var expectedNames = decided
        .Where(entry => entry.Decision == "matched")
        .GroupBy(entry => (entry.Crop.MinnexItemId, entry.Ranking!.Best))
        .Select(group => group.OrderByDescending(entry => entry.Ranking!.BestScore).ThenBy(entry => entry.Crop.Ordinal).First())
        .Select(entry => $"{entry.Crop.Id}|{petIds[entry.Ranking!.Best]}")
        .Order(StringComparer.Ordinal)
        .ToList();
    FaceStageTests.Require(named.SequenceEqual(expectedNames), $"learn_people names for the user the animal faces the measurement matches ({named.Count} of {expectedNames.Count}).");
    FaceStageTests.Require(library.Scalar<long>("SELECT COUNT(*) FROM pet_photos;") == put, "learn_people writes nothing the user said.");
    Console.WriteLine($"learn_people over {candidates.Count} animal faces and {petIds.Count} pets: {named.Count} named for you, {offered.Count} offered with naming off, {watch.Elapsed.TotalSeconds:F2} s.");
  }
}
