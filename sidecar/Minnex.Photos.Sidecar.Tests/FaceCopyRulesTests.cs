using Minnex.Photos.Sidecar;

/// <summary>
/// The startup rollout of the rule that faces are asked about once per photo: a library made before it folds the
/// faces found on its photos' other files once, asks for their owners to be learnt again, and records its version.
/// </summary>
internal static class FaceCopyRulesTests
{
  public static void Run()
  {
    ALibraryMadeBeforeTheRuleFoldsOnce();
    ManyPhotosFoldInBatchesAndAskForTheirOwnersOnce();
    AStartThatStoppedFoldsTheRestAndAsksForEveryFoldedPhoto();
    FoldedFacesLeaveTheLearningStateWithoutARestart();
    Console.WriteLine("Face copy rules tests passed.");
  }

  private static void ALibraryMadeBeforeTheRuleFoldsOnce()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(31);
    var anna = library.Person("Anna");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var shown = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    var copy = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { copy });

    // A face recorded under another photo, though its file belongs to this one now.
    var elsewhere = library.AddItem("b");
    var stray = library.AddFace(item, faces.Face("anna", 0.01), x: 0.31, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    library.Execute("UPDATE faces SET minnex_item_id = $other WHERE id = $id;", ("$other", elsewhere), ("$id", stray));
    var single = library.AddItem("c");
    library.AddFace(single, faces.Face("ben", 0.01));

    var requests = new EngineDerivationRequests();
    Require(FaceCopyRules.Run(library.Path, library.Intent, requests) == 2, "The two faces found on the other file of the photo fold.");
    Require(library.Scalar<string>("SELECT minnex_item_id || '|' || state FROM faces WHERE id = $id;", ("$id", stray)) == $"{item}|lost", "A face follows its file to the photo that holds it, and folds there.");
    Require(library.Rows("SELECT state FROM faces WHERE id = $id;", ("$id", copy)).Single() == "lost", "The copy's face is lost.");
    Require(library.Scalar<string>("SELECT person_id FROM face_answers WHERE face_id = $id;", ("$id", shown)) == anna, "Its answer moves to the shown face.");
    var asked = requests.Take(_ => false).Single();
    Require(asked.Derivation == EngineDerivationRequests.FoldedFaces && asked.MinnexItemIds.SequenceEqual(new[] { item }), "The owners of the folded photo's faces are learnt again, and only those.");
    Require(library.Scalar<long>("SELECT version FROM face_copy_rules;") == FaceCopyRules.Version, "The version is recorded after the last batch.");

    // A face found again after the rollout is the merges' to fold; the rollout runs once.
    library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    Require(FaceCopyRules.Run(library.Path, library.Intent, requests) == 0 && !requests.AnyPending, "A second start does nothing.");
  }

  private static void ManyPhotosFoldInBatchesAndAskForTheirOwnersOnce()
  {
    using var library = new FaceTestLibrary();
    var items = PhotosWithAnsweredCopies(library, 5, seed: 32);
    var requests = new EngineDerivationRequests();
    Require(FaceCopyRules.Run(library.Path, library.Intent, requests, itemsPerTurn: 2) == 5, "Every photo folds, two photos per write turn.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM faces WHERE state = 'current' AND revision_id <> (SELECT revision_id FROM face_detections AS d WHERE d.minnex_item_id = faces.minnex_item_id);") == 0, "No face of another file stays current.");
    var asked = requests.Take(_ => false);
    Require(
        asked.Count == 1 && asked[0].Derivation == EngineDerivationRequests.FoldedFaces && asked[0].MinnexItemIds.SequenceEqual(items.OrderBy(id => id, StringComparer.Ordinal)),
        "One request asks for the owners of every folded photo.");
    Require(library.Scalar<long>("SELECT version FROM face_copy_rules;") == FaceCopyRules.Version, "The version is written after the last batch.");
  }

  private static void AStartThatStoppedFoldsTheRestAndAsksForEveryFoldedPhoto()
  {
    using var library = new FaceTestLibrary();
    var items = PhotosWithAnsweredCopies(library, 4, seed: 33);

    // A start folded the first two photos and stopped before it asked for their owners or wrote the version.
    FaceCopyFoldTests.Fold(library, items[0], items[1]);
    var requests = new EngineDerivationRequests();
    Require(FaceCopyRules.Run(library.Path, library.Intent, requests, itemsPerTurn: 1) == 2, "The next start folds the two photos left.");
    var asked = requests.Take(_ => false).Single();
    Require(
        asked.Derivation == EngineDerivationRequests.FoldedFaces && asked.MinnexItemIds.SequenceEqual(items.OrderBy(id => id, StringComparer.Ordinal)),
        "It asks for the owners of the photos the stopped start folded too.");
    Require(library.Scalar<long>("SELECT version FROM face_copy_rules;") == FaceCopyRules.Version, "The version is written.");
  }

  /// <summary>Photos of two files each, with the same face found on both and answered on the file not shown.</summary>
  private static void FoldedFacesLeaveTheLearningStateWithoutARestart()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(37);
    var anna = library.Person("Anna");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    var copy = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { copy });

    // A photo merged into this one whose face the learning state still holds under the merged photo's id.
    var merged = library.AddItem("b");
    var mergedFace = library.AddFace(merged, faces.Face("anna", 0.02), x: 0.60, y: 0.40, w: 0.10, h: 0.12);
    var people = library.People;
    Require(people.Read(generation => generation.FaceIds.Contains(copy) && generation.FaceIds.Contains(mergedFace)), "The running state holds every face before the fold.");
    library.Execute("INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at) VALUES ($alias, $item, '2026-10-02T00:00:00Z');", ("$alias", merged), ("$item", item));
    library.Execute("UPDATE faces SET minnex_item_id = $item, state = 'lost' WHERE id = $id;", ("$item", item), ("$id", mergedFace));

    var requests = new EngineDerivationRequests();
    FaceCopyRules.Run(library.Path, library.Intent, requests);
    var asked = requests.Take(_ => false).Single();
    Require(IntentDerivationRoutes.For(asked.Derivation)!.StageIds.Select(stage => stage.Value).SequenceEqual(new[] { "match_faces", "learn_people" }), "Folded faces are matched again before their owners are learnt again.");

    // What the route runs: the face matching of the folded photo, then the learning pass.
    people.Match(asked.MinnexItemIds);
    people.LearnPass(CancellationToken.None);
    Require(people.Read(generation => !generation.FaceIds.Contains(copy) && !generation.FaceIds.Contains(mergedFace)), "The faces that went leave the running state, also one kept under a merged photo's id, without a restart.");
  }

  private static List<string> PhotosWithAnsweredCopies(FaceTestLibrary library, int count, int seed)
  {
    var faces = new SyntheticFaces(seed);
    var anna = library.Person("Anna");
    var items = new List<string>();
    for (var index = 0; index < count; index++)
    {
      var item = library.AddItem($"p{index}");
      var copyRevision = library.AddCopy(item, $"p{index}-copy");
      library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
      var copy = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
      library.Run("faces.assign", new { personId = anna, twins = false }, new[] { copy });
      items.Add(item);
    }

    return items;
  }

  private static void Require(bool condition, string message) => FaceStageTests.Require(condition, message);
}
