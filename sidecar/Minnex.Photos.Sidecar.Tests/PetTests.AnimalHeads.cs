using Minnex.Photos.Sidecar;

/// <summary>
/// An animal's head is a face of kind animal only (issue #74): the face detector of people also finds the heads of cats
/// and dogs, and detect_pets takes those faces out. The rule and its measured numbers are on <c>AnimalHeads</c>; the
/// measurement on public pictures is <see cref="PetModelTests"/>.
/// </summary>
internal static partial class PetTests
{
  private static void FacesFoundAfterTheAnimalsAskForTheAnimalsAgain()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(74);
    var dog = library.AddItem("dog");
    var cat = library.AddItem("cat");
    library.Execute("INSERT INTO item_species (minnex_item_id, species) VALUES ($dog, 'dog'), ($cat, 'cat');", ("$dog", dog), ("$cat", cat));
    library.AddAnimalFace(dog, "dog", new sbyte[PetSchema.EmbeddingValues]);
    library.AddAnimalFace(cat, "cat", new sbyte[PetSchema.EmbeddingValues]);
    library.AddFace(dog, faces.Face("head"));
    library.AddFace(cat, faces.Face("head"));
    Require(PetDetectionRules.RequestMissing(library.Path, new EngineDerivationRequests()) == 0, "Faces found before the animals ask for nothing.");

    // The faces of the dog's photo are found again after its animals: only that photo is asked for again.
    library.Execute("UPDATE face_detections SET detected_at = '2026-09-29T11:00:00.000Z' WHERE minnex_item_id = $dog;", ("$dog", dog));
    var requests = new EngineDerivationRequests();
    Require(PetDetectionRules.RequestMissing(library.Path, requests) == 1, "Faces found after the animals ask for the photo's animals again, so the faces on them are told apart again.");
    Require(requests.Take(_ => false).Single().MinnexItemIds.SequenceEqual(new[] { dog }), "Only the photo whose faces were found after its animals is asked for.");

    // A photo with no animals has no faces to take out: faces found after its detection ask for nothing.
    library.Execute("UPDATE pet_detections SET state = 'no_animals', crop_count = 0 WHERE minnex_item_id = $dog;", ("$dog", dog));
    Require(PetDetectionRules.RequestMissing(library.Path, new EngineDerivationRequests()) == 0, "A photo without animals is not asked for again when its faces are found again.");
  }

  /// <summary>
  /// Photos associated with an active pet via <c>pet_photos</c> (including via <c>minnex_item_aliases</c>) or tagged
  /// in <c>file_person_names</c> (pet region source, active pet name, or active pet alias) trigger <c>detect_pets</c>
  /// even with zero <c>item_species</c> rows, agree with <see cref="DetectPetsStageExecutor"/>'s <c>ShowsAnimal</c>
  /// predicate, never loop once detected, and poke the watch when <c>pets.addPhotos</c> commits.
  /// </summary>
  private static void PetPhotosAndFilePersonNamesTriggerPetDetectionAndNeverLoop()
  {
    using var library = new FaceTestLibrary();
    var clock = new ManualTimeProvider();
    var watchPokes = 0;
    using var watch = PetDetectionRules.Watch(library.Path, () => Interlocked.Increment(ref watchPokes), quiet: TimeSpan.FromSeconds(1), mostWait: TimeSpan.FromSeconds(5), time: clock);

    var purre = library.Run("pets.create", new { name = "Purre", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Run("people.update", new { alsoCalled = new[] { "Purrepus" } }, new[] { purre }, surface: "person_page");
    var anna = library.Person("Anna");

    var byPetPhoto = library.AddItem("by_pet_photo");
    var byAliasPhoto = library.AddItem("by_alias_photo");
    var byPetName = library.AddItem("by_pet_name");
    var byPetAlias = library.AddItem("by_pet_alias");
    var byPetSource = library.AddItem("by_pet_source");
    var humanOnly = library.AddItem("human_only");

    // 1. Direct pet_photos + IntentService watch poke.
    library.Run("pets.addPhotos", new { petId = purre }, new[] { byPetPhoto }, surface: "person_page");
    clock.Advance(TimeSpan.FromSeconds(2));
    Require(watchPokes >= 1, "Adding a photo to a pet pokes the pet detection watch.");

    // 2. pet_photos pointing at a retired alias of byAliasPhoto.
    library.Execute("""
        INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at)
        VALUES ('retired_pet_alias', $item, '2026-09-29T10:00:00.000Z');
        INSERT INTO pet_photos (pet_id, minnex_item_id, added_at, change_id)
        VALUES ($pet, 'retired_pet_alias', '2026-09-29T10:00:00.000Z', 'chg_alias');
        """, ("$item", byAliasPhoto), ("$pet", purre));

    // 3. file_person_names matching active pet name, active pet alias, pet source, and human-only control.
    void AddName(string itemId, string? name, string source, bool boxed = false)
    {
      var rev = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", itemId));
      library.Execute("""
          INSERT INTO file_person_names (revision_id, seq, name, source, box_x, box_y, box_w, box_h)
          VALUES ($rev, 1, $name, $source, $x, $y, $w, $h);
          """,
          ("$rev", rev),
          ("$name", (object?)name ?? DBNull.Value),
          ("$source", source),
          ("$x", boxed ? 0.5 : (object)DBNull.Value),
          ("$y", boxed ? 0.5 : (object)DBNull.Value),
          ("$w", boxed ? 0.2 : (object)DBNull.Value),
          ("$h", boxed ? 0.2 : (object)DBNull.Value));
    }

    AddName(byPetName, "Purre", EmbeddedPersonNames.FileSource, boxed: true);
    AddName(byPetAlias, "purrepus", EmbeddedPersonNames.PersonInImageTag);
    AddName(byPetSource, null, OsxPhotosJson.PetNameSource, boxed: true);
    AddName(humanOnly, "Anna", EmbeddedPersonNames.FileSource, boxed: true);

    // Give every item a large thumbnail row so DetectPetsStageExecutor reaches the models check when ShowsAnimal is true.
    foreach (var itemId in new[] { byPetPhoto, byAliasPhoto, byPetName, byPetAlias, byPetSource, humanOnly })
    {
      var rev = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", itemId));
      library.Execute("""
          INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class,
                                           decode_path, encode_path, quality, settings, source_lineage, content_sha256)
          VALUES ($tid, $rev, 'large', 'missing.jpg', 512, 512, 100, 'jpeg', '2026-09-29T10:00:00.000Z', 'derived_thumbnail',
                  'libvips-still', 'libvips-jpeg', 88, '{}', '{}', NULL);
          """, ("$tid", $"{rev}_large"), ("$rev", rev));
    }

    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_species;") == 0, "Zero item_species rows exist.");
    var expected = new[] { byPetPhoto, byAliasPhoto, byPetName, byPetAlias, byPetSource }.Order(StringComparer.Ordinal).ToArray();
    var requests = new EngineDerivationRequests();
    var asked = PetDetectionRules.RequestMissing(library.Path, requests);
    Require(asked == expected.Length, $"RequestMissing must ask for all {expected.Length} pet-known photos and exclude human-only; got {asked}.");
    var requestedIds = requests.Take(_ => false).Single().MinnexItemIds.Order(StringComparer.Ordinal).ToArray();
    Require(requestedIds.SequenceEqual(expected), $"Requested items mismatch: {string.Join(", ", requestedIds)}");

    // Verify DetectPetsStageExecutor.ReadPlan agrees 100%: without animal models installed, ShowsAnimal=true blocks on
    // ModelsNotInstalledReason while humanOnly (ShowsAnimal=false) completes with state = 'none'.
    var emptyModels = Path.Combine(Path.GetDirectoryName(library.Path)!, "empty-models");
    Directory.CreateDirectory(emptyModels);
    using var runtime = new ModelRuntime(new ModelRuntimeOptions(emptyModels, "cpu", ModelCatalog.DefaultImageModelId, TimeSpan.FromSeconds(10), 0));
    var work = expected.Append(humanOnly).Select((id, i) => new PipelineWorkItem($"w_{i}", i, null, null, id)).ToArray();
    var outcomes = PipelineEngineTestSupport.RunLaneBatch(
        new DetectPetsStageExecutor(library.Path, runtime),
        library.Path,
        "job_pet_pred",
        "sub_pet_pred",
        Minnex.Photos.Pipeline.PetStageContracts.DetectPetsStageId,
        work,
        default).ToDictionary(r => r.ItemId, r => r.Result);
    for (var i = 0; i < expected.Length; i++)
    {
      var res = outcomes[$"w_{i}"];
      Require(!res.Success && res.BlockedReason == DetectPetsStageExecutor.ModelsNotInstalledReason,
          $"Item {expected[i]} must report ShowsAnimal=true in DetectPetsStageExecutor (got Success={res.Success}, Blocked={res.BlockedReason}).");
    }

    var humanRes = outcomes[$"w_{expected.Length}"];
    Require(humanRes.Success && library.Scalar<string>("SELECT state FROM pet_detections WHERE minnex_item_id = $id;", ("$id", humanOnly)) == PetSchema.StateNone,
        "Human-only photo reports ShowsAnimal=false and writes state = 'none'.");

    // Once detected with current models (even state='no_animals'), RequestMissing returns 0 and never loops.
    foreach (var itemId in expected)
    {
      var rev = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", itemId));
      library.Execute("""
          INSERT INTO pet_detections (minnex_item_id, revision_id, state, crop_count, detector_model, embedding_model, error, detected_at)
          VALUES ($id, $rev, 'no_animals', 0, $det, $emb, NULL, '2026-09-29T12:00:00.000Z')
          ON CONFLICT (minnex_item_id) DO UPDATE SET state = 'no_animals', detector_model = excluded.detector_model, embedding_model = excluded.embedding_model;
          """, ("$id", itemId), ("$rev", rev), ("$det", DetectPetsStageExecutor.DetectorModelId), ("$emb", DetectPetsStageExecutor.EmbeddingModelId));
    }

    Require(PetDetectionRules.RequestMissing(library.Path, new EngineDerivationRequests()) == 0,
        "Once detected with current models, RequestMissing returns 0 and never loops.");

    // EXPLAIN QUERY PLAN regression check: neither RequestMissing nor DetectPetsStageExecutor.ReadPlan
    // may perform unindexed full table scans of minnex_items, file_person_names, persons, or person_aliases.
    using var planConn = PipelineSqlite.OpenRead(library.Path);
    string Explain(string sql, params (string Name, object Value)[] parameters)
    {
      using var cmd = planConn.CreateCommand();
      cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
      foreach (var (name, value) in parameters)
      {
        cmd.Parameters.AddWithValue(name, value);
      }

      var lines = new List<string>();
      using var reader = cmd.ExecuteReader();
      while (reader.Read())
      {
        lines.Add(reader.GetString(3));
      }

      return string.Join(" | ", lines);
    }

    var requestPlan = Explain(
        PetDetectionRules.RequestMissingSql(),
        ("$after", long.MinValue),
        ("$detector", DetectPetsStageExecutor.DetectorModelId),
        ("$embedding", DetectPetsStageExecutor.EmbeddingModelId),
        ("$limit", PetDetectionRules.MostPerRequest));
    foreach (var forbidden in new[]
    {
      "SCAN minnex_items", "SCAN m ", "SCAN file_person_names", "SCAN fpn ",
      "SCAN person_aliases", "SCAN pa ", "SCAN persons AS pet\n", "SCAN pet ",
      "SCAN file_copies", "SCAN fc ", "SCAN item_species", "SCAN pet_photos",
    })
    {
      var disallowed = forbidden.TrimEnd();
      // Partial covering index scans (idx_persons_active_pet, idx_file_person_names_pet_source) only touch pet rows.
      var offending = requestPlan.Split(" | ").Any(line =>
          line.Contains(disallowed, StringComparison.Ordinal)
          && !line.Contains("idx_persons_active_pet", StringComparison.Ordinal)
          && !line.Contains("idx_file_person_names_pet_source", StringComparison.Ordinal));
      Require(!offending, $"RequestMissing query plan must stay index-driven without full table scans ({disallowed}): {requestPlan}");
    }

    var readPlanSql = $"""
        SELECT m.state, m.shown_revision_id, t.file_path, {PetDetectionRules.ShowsAnimalSql("m")}
        FROM minnex_items AS m
        LEFT JOIN thumbnail_artifacts AS t ON t.revision_id = m.shown_revision_id AND t.size_tier = 'large'
        WHERE m.id = $id;
        """;
    var singleItemPlan = Explain(readPlanSql, ("$id", byPetName));
    foreach (var forbidden in new[] { "SCAN minnex_items", "SCAN m ", "SCAN file_person_names", "SCAN fpn ", "SCAN person_aliases", "SCAN pa ", "SCAN pet " })
    {
      var disallowed = forbidden.TrimEnd();
      var offending = singleItemPlan.Split(" | ").Any(line =>
          line.Contains(disallowed, StringComparison.Ordinal)
          && !line.Contains("idx_persons_active_pet", StringComparison.Ordinal));
      Require(!offending, $"DetectPetsStageExecutor.ReadPlan query plan must stay index-driven ({disallowed}): {singleItemPlan}");
    }
  }

  private static void AnAnimalsHeadIsNoPersonsFace()
  {
    // The rule, on the boxes measured on the public pictures (AnimalHeads).
    var dog = new FaceBox(0.5, 0.5, 0.4, 0.4);
    var head = new FaceBox(0.5, 0.4, 0.1, 0.1);
    Require(AnimalHeads.IsAnimalHead(head, [dog], []), "A face that lies on an animal and in no person is the animal's head.");
    Require(!AnimalHeads.IsAnimalHead(new FaceBox(0.9, 0.4, 0.1, 0.1), [dog], []), "A face beside the animal is a person's.");
    Require(!AnimalHeads.IsAnimalHead(new FaceBox(0.73, 0.4, 0.1, 0.1), [dog], []), "A face that lies less than half on the animal is a person's.");
    Require(AnimalHeads.IsAnimalHead(new FaceBox(0.69, 0.4, 0.1, 0.1), [dog], []), "A face that lies more than half on the animal is the animal's.");
    var girl = new FaceBox(0.5, 0.4, 0.1, 0.1);
    Require(!AnimalHeads.IsAnimalHead(girl, [dog], [new FaceBox(0.5, 0.6, 0.6, 0.8)]), "A face at the head of a person who holds the animal is the person's (1.5 face heights under the top).");
    Require(AnimalHeads.IsAnimalHead(girl, [dog], [new FaceBox(0.5, 0.55, 0.6, 0.9)]), "The head of an animal held 2.5 face heights under the top of a person is the animal's.");
    Require(AnimalHeads.IsAnimalHead(girl, [dog], [new FaceBox(0.95, 0.5, 0.1, 1)]), "A person beside the face does not make it theirs.");

    // Stored faces: detect_pets takes them out when it writes the animals; an answered face stays as lost, a drawn face stays.
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(74);
    var photo = library.AddItem("dog");
    var heads = library.AddFace(photo, faces.Face("rex"), x: 0.5, y: 0.4, w: 0.1, h: 0.1);
    var answered = library.AddFace(photo, faces.Face("rex"), x: 0.4, y: 0.6, w: 0.1, h: 0.1);
    var person = library.AddFace(photo, faces.Face("anna"), x: 0.9, y: 0.3, w: 0.1, h: 0.1);
    var anna = library.Person("Anna");
    library.Run("faces.assign", new { personId = anna }, new[] { answered });
    library.Execute("UPDATE faces SET detection_source = 'manual' WHERE id = $id;", ("$id", library.AddFace(photo, faces.Face("rex"), x: 0.55, y: 0.55, w: 0.1, h: 0.1)));
    library.Execute("INSERT INTO face_attributes (face_id, model, expression, expression_p, age, age_p, eyewear, eyewear_p, read_at) VALUES ($id, 'm', 'smile', 0.9, 'adult', 0.9, 'none', 0.9, '2026-09-29T10:00:00.000Z');", ("$id", heads));
    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      Require(AnimalHeads.TakeOut(command, photo, [dog], [], "2026-09-29T12:00:00.000Z") == 2, "The two detected faces on the dog are taken out.");
      transaction.Commit();
    }

    Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE id = $id;", ("$id", heads)) == 0 && library.Scalar<long>("SELECT COUNT(*) FROM face_attributes WHERE face_id = $id;", ("$id", heads)) == 0, "A face on the animal goes with what was read of it.");
    Require(library.Scalar<string>("SELECT state FROM faces WHERE id = $id;", ("$id", answered)) == "lost", "A face the user answered stays as lost, with its answer, out of learning.");
    Require(library.Scalar<string>("SELECT state FROM faces WHERE id = $id;", ("$id", person)) == "current", "The person beside the dog keeps their face.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE minnex_item_id = $id AND detection_source = 'manual' AND state = 'current';", ("$id", photo)) == 1, "A face the user drew stays.");
    Require(library.Scalar<long>("SELECT face_count FROM face_detections WHERE minnex_item_id = $id;", ("$id", photo)) == 1, "The photo's face count is the detected faces it keeps.");
  }

  private static void PetDetectionWatchRunsOnTimeProvider()
  {
    var clock = new ManualTimeProvider();
    var runs = 0;
    var path = Path.Combine(Path.GetTempPath(), "minnex.photos", "pet-watch", Guid.NewGuid().ToString("N"), "library.sqlite");
    using var watch = PetDetectionRules.Watch(path, () => Interlocked.Increment(ref runs), quiet: TimeSpan.FromSeconds(5), mostWait: TimeSpan.FromSeconds(12), time: clock);

    PetDetectionRules.Changed(path);
    clock.Advance(TimeSpan.FromSeconds(4));
    Require(runs == 0, "The watch waits for the quiet period before asking.");
    PetDetectionRules.Changed(path);
    clock.Advance(TimeSpan.FromSeconds(4));
    Require(runs == 0, "A second change pushes the quiet deadline back.");
    PetDetectionRules.Changed(path);
    clock.Advance(TimeSpan.FromSeconds(4));
    Require(runs == 1, "Continuous changes still trigger once mostWait has elapsed.");

    PetDetectionRules.Changed(path);
    clock.Advance(TimeSpan.FromSeconds(5));
    Require(runs == 2, "A single change runs once the quiet period elapses.");
  }

  private static void ApplePetRegionMatchesFullBodyAnimalBoxByContainment()
  {
    static Minnex.Photos.Sidecar.People.FaceEmbeddingMatrix DummyEmbeddings(int count) =>
        new(new sbyte[count * Minnex.Photos.Sidecar.People.FaceEmbeddingMatrix.Dimensions]);

    // Purre-like geometry: Apple Photos writes a tight pet-head region (0.34, 0.56, 0.20, 0.24) while YOLOX keeps a
    // full-body cat box (0.525, 0.655, 0.51, 0.43). Pure IoU ≈ 0.18 < 0.25, but ~85% of the head region lies inside.
    var faces = new Minnex.Photos.Sidecar.People.FaceLearningFaces(
        embeddings: DummyEmbeddings(2),
        item: [0, 0],
        px: [400, 120],
        score: [0.85f, 0.90f],
        sharpness: [100f, 100f],
        yaw: [0f, 0f],
        boxes: [0.525f, 0.655f, 0.51f, 0.43f, 0.34f, 0.56f, 0.20f, 0.24f],
        set: [(byte)Minnex.Photos.Sidecar.People.FaceSetKind.Cat, (byte)Minnex.Photos.Sidecar.People.FaceSetKind.Person]);
    var itemFaces = faces.BuildItemIndex(1);
    var persons = new[]
    {
      new Minnex.Photos.Sidecar.People.LearningPerson(Active: true, Pet: true, Species: Minnex.Photos.Sidecar.People.FaceSetKind.Cat),
      new Minnex.Photos.Sidecar.People.LearningPerson(Active: true, Pet: false),
    };

    // Pet head region inside the full-body cat box matches face 0 (cat) via containment fallback, NOT face 1 (person).
    var petMatched = Minnex.Photos.Sidecar.People.FaceOwnership.MatchRegions(
        faces,
        itemFaces,
        [new Minnex.Photos.Sidecar.People.FaceItemNames(Regions: [new Minnex.Photos.Sidecar.People.MetadataFaceRegion(0, 0.34f, 0.56f, 0.20f, 0.24f)])],
        persons);
    Require(petMatched[0] == 0 && petMatched[1] == -1, "An Apple Photos head-only pet region inside a full-body cat box binds to the cat box via containment.");

    // A distant pet region (< 50% inside the cat box) does not match.
    var distant = Minnex.Photos.Sidecar.People.FaceOwnership.MatchRegions(
        faces,
        itemFaces,
        [new Minnex.Photos.Sidecar.People.FaceItemNames(Regions: [new Minnex.Photos.Sidecar.People.MetadataFaceRegion(0, 0.10f, 0.15f, 0.15f, 0.15f)])],
        persons);
    Require(distant[0] == -1, "A distant pet region outside the animal box does not match.");

    // Human regions still require direct IoU > 0.25 (containment fallback is pet-only).
    var humanSmallInsideLarge = new Minnex.Photos.Sidecar.People.FaceLearningFaces(
        embeddings: DummyEmbeddings(1),
        item: [0],
        px: [400],
        score: [0.95f],
        sharpness: [100f],
        yaw: [0f],
        boxes: [0.5f, 0.5f, 0.6f, 0.6f],
        set: [(byte)Minnex.Photos.Sidecar.People.FaceSetKind.Person]);
    var humanMatched = Minnex.Photos.Sidecar.People.FaceOwnership.MatchRegions(
        humanSmallInsideLarge,
        humanSmallInsideLarge.BuildItemIndex(1),
        [new Minnex.Photos.Sidecar.People.FaceItemNames(Regions: [new Minnex.Photos.Sidecar.People.MetadataFaceRegion(1, 0.5f, 0.5f, 0.15f, 0.15f)])],
        persons);
    Require(humanMatched[0] == -1, "Human face regions keep the strict 0.25 IoU requirement.");
  }

  private static void NestedAnimalFacesCollapseIntoEnclosingBodyAndKeepIntent()
  {
    using var library = new FaceTestLibrary();
    var purre = library.Run("pets.create", new { name = "Purre", species = "cat" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var embedding = new sbyte[PetSchema.EmbeddingValues];
    embedding[0] = 64;

    // Photo 1: Purre-style head box (user-named + portrait) nested inside body box (higher score).
    var purrePhoto = library.AddItem("purre_nested");
    var headFace = library.AddAnimalFace(purrePhoto, "cat", embedding, x: 0.34, y: 0.56, w: 0.20, h: 0.24, score: 0.78);
    var bodyFace = library.AddAnimalFace(purrePhoto, "cat", embedding, x: 0.525, y: 0.655, w: 0.51, h: 0.43, score: 0.85);
    library.Run("faces.assign", new { personId = purre }, new[] { headFace });
    library.Execute("UPDATE persons SET portrait_face_id = $face WHERE id = $person;", ("$face", headFace), ("$person", purre));

    // Photo 2: 4B9C02AE-style higher-scoring inner box (0.67) nested 99% inside confident body box (0.64).
    var innerHigherPhoto = library.AddItem("inner_higher");
    var innerFace = library.AddAnimalFace(innerHigherPhoto, "cat", embedding, x: 0.304, y: 0.519, w: 0.585, h: 0.167, score: 0.668);
    var outerFace = library.AddAnimalFace(innerHigherPhoto, "cat", embedding, x: 0.503, y: 0.482, w: 0.975, h: 0.329, score: 0.641);

    // Photo 3: Two distinct cats side by side — must BOTH remain!
    var twoCatsPhoto = library.AddItem("two_cats");
    library.AddAnimalFace(twoCatsPhoto, "cat", embedding, x: 0.25, y: 0.5, w: 0.30, h: 0.35, score: 0.88);
    library.AddAnimalFace(twoCatsPhoto, "cat", embedding, x: 0.75, y: 0.5, w: 0.30, h: 0.35, score: 0.84);

    // Photo 4: Cross-species nested box (cat 97% inside dog at IoU ≈ 0.66 < 0.70) — stronger dog box stays.
    var crossPhoto = library.AddItem("cross_nested");
    var dogBox = library.AddAnimalFace(crossPhoto, "dog", embedding, x: 0.454, y: 0.539, w: 0.748, h: 0.878, score: 0.613);
    var catBox = library.AddAnimalFace(crossPhoto, "cat", embedding, x: 0.429, y: 0.435, w: 0.726, h: 0.625, score: 0.553);

    var derivations = new EngineDerivationRequests(library.Path);
    var folded = PetSuppressionRules.Run(library.Path, library.Intent, derivations);
    Require(folded == 3, $"Expected 3 nested animal boxes collapsed across photos 1, 2 and 4; got {folded}.");

    // Photo 1: body face survives, head face is deleted, Purre's answer and portrait moved onto body face.
    Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE minnex_item_id = $id AND kind = 'animal' AND state = 'current';", ("$id", purrePhoto)) == 1, "Only the enclosing body box remains on Purre's photo.");
    Require(library.Scalar<string>("SELECT id FROM faces WHERE minnex_item_id = $id AND kind = 'animal' AND state = 'current';", ("$id", purrePhoto)) == bodyFace, "The surviving face is the enclosing body box.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE id = $id;", ("$id", headFace)) == 0, "The folded head box has no leftover face row after its intent moved.");
    Require(library.Scalar<string>("SELECT person_id FROM face_answers WHERE face_id = $id AND answer = 'person';", ("$id", bodyFace)) == purre, "Purre's user answer moved from the folded head box onto the enclosing body box.");
    Require(library.Scalar<string>("SELECT portrait_face_id FROM persons WHERE id = $id;", ("$id", purre)) == bodyFace, "Purre's portrait moved onto the surviving body box.");
    Require(library.Scalar<long>("SELECT crop_count FROM pet_detections WHERE minnex_item_id = $id;", ("$id", purrePhoto)) == 1, "pet_detections.crop_count updated to 1.");

    // Photo 2: confident enclosing outer box replaced higher-scoring inner box.
    Require(library.Scalar<string>("SELECT id FROM faces WHERE minnex_item_id = $id AND kind = 'animal' AND state = 'current';", ("$id", innerHigherPhoto)) == outerFace, "The enclosing outer body box survives even when the inner box scored slightly higher.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE id = $id;", ("$id", innerFace)) == 0, "The inner box was deleted.");

    // Photo 3: both distinct cats stay.
    Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE minnex_item_id = $id AND kind = 'animal' AND state = 'current';", ("$id", twoCatsPhoto)) == 2, "Two distinct side-by-side cats remain two faces.");

    // Photo 4: stronger enclosing dog box stays, nested cat box removed.
    Require(library.Scalar<string>("SELECT id FROM faces WHERE minnex_item_id = $id AND kind = 'animal' AND state = 'current';", ("$id", crossPhoto)) == dogBox, "Stronger cross-species box stays.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE id = $id;", ("$id", catBox)) == 0, "Nested cross-species box was deleted.");

    // FoldedFaces derivation was queued for the 3 folded photos, and a second run is a no-op.
    var queued = derivations.Take(_ => false).Single();
    Require(queued.Derivation == EngineDerivationRequests.FoldedFaces && queued.MinnexItemIds.Count == 3, "FoldedFaces derivation queued for the folded photos.");
    Require(PetSuppressionRules.Run(library.Path, library.Intent, new EngineDerivationRequests(library.Path)) == 0, "Second run is a no-op once version 1 is recorded.");
  }
}
