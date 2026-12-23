using Minnex.Photos.Sidecar;

/// <summary>
/// Faces asked about once per photo: the faces found on a minnex item's other files fold into the faces of the file
/// it shows. Answers, the persons a face is not, kept-apart pairs and portraits move to the shown face with history;
/// a face found only on another file stays, lost, with what the user said about it.
/// </summary>
internal static class FaceCopyFoldTests
{
  private const string FoldLabel = "Faces found again in another file of this photo";

  public static void Run()
  {
    FoldMovesAnAnswerToTheShownFace();
    FoldClearsAnIdenticalAnswer();
    TheShownFaceKeepsItsOwnAnswer();
    FoldFindsAQuarterTurnedCopy();
    FoldFindsACropByLikeness();
    AnUnmatchedAnsweredCopyStaysLostAndDrawn();
    FoldRekeysKeptApartPairsAndDropsSelfPairs();
    FoldWaitsForADetection();
    AnUnreadablePictureFoldsNothing();
    AFoldBeforeTheNewShownFileIsDetectedKeepsItsAnswerShown();
    AnAnswerOnlyAskingAgainTakesTheCopysAnswer();
    AnAnswerTheShownFaceRejectsStaysWithTheCopy();
    APortraitMovesWithTheFold();
    FacesRecordedUnderAMergedIdFold();
    DrawnFacesAreNeverFolded();
    AMergedCopyIsAskedOnce();
    Console.WriteLine("Face copy fold tests passed.");
  }

  private static void FoldMovesAnAnswerToTheShownFace()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(11);
    var anna = library.Person("Anna");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var shown = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    var other = library.AddFace(item, faces.Face("ben", 0.01), x: 0.70, y: 0.40, w: 0.10, h: 0.12);
    var copy = library.AddFace(item, faces.Face("anna", 0.01), x: 0.302, y: 0.401, w: 0.10, h: 0.12, revisionId: copyRevision);
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { copy });

    Require(Fold(library, item) == 1, "One face found on the other file stops being current.");
    Require(Answer(library, shown) == $"person|{anna}", "The answer moves to the shown face.");
    Require(Answer(library, copy) is null && Answer(library, other) is null, "The copy keeps no answer, and the other face gets none.");
    Require(library.Scalar<string>("SELECT state FROM faces WHERE id = $id;", ("$id", copy)) == "lost", "The copy's face is lost.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_embeddings WHERE face_ordinal = (SELECT ordinal FROM faces WHERE id = $id);", ("$id", copy)) == 0, "What was derived from the copy's face is gone.");
    Require(
        library.Rows("SELECT c.actor || '|' || c.target_id || '|' || (c.after IS NULL) FROM intent_changes AS c JOIN intent_change_sets AS s ON s.id = c.change_set_id WHERE s.label = $label AND s.origin = 'engine' ORDER BY c.seq;", ("$label", FoldLabel))
            .SequenceEqual(new[] { $"engine|{shown}|0", $"engine|{copy}|1" }),
        "The move is two engine changes in one change set: the shown face's answer and the copy's cleared.");
    var listed = library.Queries.FacesOfItem(item)!["faces"]!.AsArray().Select(face => face!["faceId"]!.GetValue<string>()).OrderBy(id => id, StringComparer.Ordinal).ToArray();
    Require(listed.SequenceEqual(new[] { shown, other }.OrderBy(id => id, StringComparer.Ordinal)), $"The photo's faces are the shown file's faces, without the copy's box: {string.Join(", ", listed)}.");

    var changes = library.Scalar<long>("SELECT COUNT(*) FROM intent_changes;");
    Require(Fold(library, item) == 0 && library.Scalar<long>("SELECT COUNT(*) FROM intent_changes;") == changes, "Folding again changes nothing.");
  }

  private static void FoldClearsAnIdenticalAnswer()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(12);
    var anna = library.Person("Anna");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var shown = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    var copy = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { shown, copy });

    Fold(library, item);
    Require(Answer(library, shown) == $"person|{anna}" && Answer(library, copy) is null, "The shown face keeps the answer and the copy's same answer is cleared.");
    Require(
        library.Rows("SELECT c.target_id FROM intent_changes AS c JOIN intent_change_sets AS s ON s.id = c.change_set_id WHERE s.label = $label;", ("$label", FoldLabel)).SequenceEqual(new[] { copy }),
        "Only the copy's answer changes.");
  }

  private static void TheShownFaceKeepsItsOwnAnswer()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(13);
    var anna = library.Person("Anna");
    var ben = library.Person("Ben");
    var carl = library.Person("Carl");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var shown = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    var copy = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    library.Run("faces.assign", new { personId = ben, twins = false }, new[] { shown });
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { copy });
    library.Run("faces.takeAway", new { personId = carl, twins = false }, new[] { copy });
    library.Run("faces.takeAway", new { personId = ben, twins = false }, new[] { copy });

    Fold(library, item);
    Require(Answer(library, shown) == $"person|{ben}", "The shown face keeps its own answer.");
    Require(Answer(library, copy) is null, "The copy's other answer is cleared, with history to put it back.");
    Require(Rejections(library, shown).SequenceEqual(new[] { carl }), "The copy's 'not Carl' moves; its 'not Ben' never contradicts the shown face's answer.");
    Require(Rejections(library, copy).Count == 0, "The copy keeps no rejection.");
  }

  private static void FoldFindsAQuarterTurnedCopy()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(14);
    var anna = library.Person("Anna");
    var ben = library.Person("Ben");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var left = new FaceBox(0.20, 0.30, 0.10, 0.15);
    var right = new FaceBox(0.70, 0.60, 0.08, 0.12);
    var shownLeft = library.AddFace(item, faces.Face("anna", 0.01), x: left.CenterX, y: left.CenterY, w: left.Width, h: left.Height);
    var shownRight = library.AddFace(item, faces.Face("ben", 0.01), x: right.CenterX, y: right.CenterY, w: right.Width, h: right.Height);

    // The copy shows the picture turned a quarter clockwise; its embeddings say nothing, so only the turn can match.
    var turnedLeft = left.TurnClockwise(1);
    var turnedRight = right.TurnClockwise(1);
    var copyLeft = library.AddFace(item, faces.Face("unrelated-1", 0.01), x: turnedLeft.CenterX, y: turnedLeft.CenterY, w: turnedLeft.Width, h: turnedLeft.Height, revisionId: copyRevision);
    var copyRight = library.AddFace(item, faces.Face("unrelated-2", 0.01), x: turnedRight.CenterX, y: turnedRight.CenterY, w: turnedRight.Width, h: turnedRight.Height, revisionId: copyRevision);
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { copyLeft });
    library.Run("faces.assign", new { personId = ben, twins = false }, new[] { copyRight });

    Require(Fold(library, item) == 2, "Both faces of the turned file fold.");
    Require(Answer(library, shownLeft) == $"person|{anna}" && Answer(library, shownRight) == $"person|{ben}", "Each answer moves to the same face of the shown file.");
  }

  private static void FoldFindsACropByLikeness()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(15);
    var anna = library.Person("Anna");
    var item = library.AddItem("a");
    var cropRevision = library.AddCopy(item, "a-crop");
    var shown = library.AddFace(item, faces.Face("anna", 0.01), x: 0.50, y: 0.40, w: 0.10, h: 0.12);
    var stranger = library.AddFace(item, faces.Face("stranger", 0.01), x: 0.85, y: 0.80, w: 0.08, h: 0.10);

    // A crop of the picture: the face is larger and elsewhere in it, and its embedding is Anna's.
    var crop = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.60, w: 0.20, h: 0.24, revisionId: cropRevision);
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { crop });

    Require(Fold(library, item) == 1, "The crop's face folds.");
    Require(Answer(library, shown) == $"person|{anna}" && Answer(library, stranger) is null, "The crop's face folds into the face it is like, whose box it does not overlap.");
  }

  private static void AnUnmatchedAnsweredCopyStaysLostAndDrawn()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(16);
    var anna = library.Person("Anna");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var shown = library.AddFace(item, faces.Face("ben", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    var only = library.AddFace(item, faces.Face("anna", 0.01), x: 0.85, y: 0.85, w: 0.06, h: 0.08, revisionId: copyRevision);
    var unnamed = library.AddFace(item, faces.Face("carl", 0.01), x: 0.10, y: 0.85, w: 0.06, h: 0.08, revisionId: copyRevision);
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { only });

    Require(Fold(library, item) == 2, "Both faces found only on the other file stop being current.");
    Require(Answer(library, only) == $"person|{anna}" && Answer(library, shown) is null, "A face with no counterpart keeps its answer.");
    Require(library.Rows("SELECT state FROM faces WHERE id IN ($a, $b);", ("$a", only), ("$b", unnamed)).All(state => state == "lost"), "Both are lost.");
    var listed = library.Queries.FacesOfItem(item)!["faces"]!.AsArray();
    Require(
        listed.Any(face => face!["faceId"]!.GetValue<string>() == only && !face["detected"]!.GetValue<bool>())
            && listed.All(face => face!["faceId"]!.GetValue<string>() != unnamed),
        "The answered face stays drawn on the photo; the unnamed one is not shown.");
  }

  private static void FoldRekeysKeptApartPairsAndDropsSelfPairs()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(17);
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var shownA = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    var shownB = library.AddFace(item, faces.Face("ben", 0.01), x: 0.70, y: 0.40, w: 0.10, h: 0.12);
    var copyA = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    var copyB = library.AddFace(item, faces.Face("ben", 0.01), x: 0.70, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    var elsewhere = library.AddFace(library.AddItem("b"), faces.Face("carl", 0.01));
    library.Run("faces.keepApart", new { }, new[] { copyA, copyB });
    library.Run("faces.keepApart", new { }, new[] { copyA, shownA });
    library.Run("faces.keepApart", new { }, new[] { copyB, elsewhere });

    Fold(library, item);
    var pairs = library.Rows("SELECT face_a_id || '|' || face_b_id FROM face_pairs_apart ORDER BY 1;");
    string Pair(string first, string second) => string.CompareOrdinal(first, second) < 0 ? $"{first}|{second}" : $"{second}|{first}";
    Require(
        pairs.SequenceEqual(new[] { Pair(shownA, shownB), Pair(shownB, elsewhere) }.OrderBy(pair => pair, StringComparer.Ordinal)),
        $"Kept-apart pairs move to the shown faces, and a pair that folds onto one face is dropped: {string.Join(", ", pairs)}.");
  }

  private static void FoldWaitsForADetection()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(18);
    var anna = library.Person("Anna");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var copy = library.AddFace(item, faces.Face("anna", 0.01), revisionId: copyRevision);
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { copy });

    Require(Fold(library, item) == 0, "Before the photo's faces were detected nothing folds.");
    Require(library.Scalar<string>("SELECT state FROM faces WHERE id = $id;", ("$id", copy)) == "current" && Answer(library, copy) == $"person|{anna}", "The face and its answer stay as they are.");
  }

  /// <summary>A detection that could not read the picture changes nothing about the faces, so nothing folds.</summary>
  private static void AnUnreadablePictureFoldsNothing()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(21);
    var anna = library.Person("Anna");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var shown = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    var copy = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { copy });

    // The photo shows the other file now, and its picture could not be read.
    library.Execute("UPDATE face_detections SET state = 'failed', revision_id = $revision WHERE minnex_item_id = $item;", ("$revision", copyRevision), ("$item", item));
    Require(Fold(library, item) == 0, "Nothing folds after a detection that could not read the picture.");
    Require(
        library.Rows("SELECT state FROM faces WHERE id IN ($a, $b);", ("$a", shown), ("$b", copy)).All(state => state == "current") && Answer(library, copy) == $"person|{anna}" && Answer(library, shown) is null,
        "Every face stays current with its answer.");
    var requests = new EngineDerivationRequests();
    Require(FaceCopyRules.Run(library.Path, library.Intent, requests) == 0 && Answer(library, copy) == $"person|{anna}", "The startup rollout leaves the photo as it is too.");
  }

  /// <summary>
  /// The photo shows another file than its faces were detected on: the fold keeps the faces of the detection, and the
  /// detection of the new file hands the answered face's id on.
  /// </summary>
  private static void AFoldBeforeTheNewShownFileIsDetectedKeepsItsAnswerShown()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(22);
    var anna = library.Person("Anna");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var shown = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    var copy = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { copy });
    library.Execute("UPDATE minnex_items SET shown_revision_id = $revision WHERE id = $item;", ("$revision", copyRevision), ("$item", item));

    Require(Fold(library, item) == 1 && Answer(library, shown) == $"person|{anna}", "The answer moves to the face of the detection.");
    var known = library.Rows("SELECT id FROM faces WHERE minnex_item_id = $item ORDER BY id;", ("$item", item))
        .Select(id => new KnownFace(
            id,
            new FaceBox(0.30, 0.40, 0.10, 0.12),
            library.Scalar<string>("SELECT revision_id FROM faces WHERE id = $id;", ("$id", id)),
            Answer(library, id) is not null,
            library.Scalar<string>("SELECT state FROM faces WHERE id = $id;", ("$id", id)) == "lost"))
        .ToList();
    var found = FaceIdentity.AssignIds(known, new[] { new FaceBox(0.301, 0.40, 0.10, 0.12) }, copyRevision);
    Require(found.Single() == shown, "Detecting the new file finds the answered face again, not the copy's lost one.");
  }

  /// <summary>A shown face only asked about again has no answer of its own: the copy's answer moves to it.</summary>
  private static void AnAnswerOnlyAskingAgainTakesTheCopysAnswer()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(23);
    var anna = library.Person("Anna");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var shown = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    var copy = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    library.Run("faces.markKnown", new { twins = false }, new[] { shown });
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { copy });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM face_answers WHERE face_id = $id AND ask_again = 1 AND answer IS NULL;", ("$id", shown)) == 1, "The shown face is only asked about again.");

    Fold(library, item);
    Require(Answer(library, shown) == $"person|{anna}" && Answer(library, copy) is null, "The copy's answer moves to the shown face.");
  }

  /// <summary>A copy face named as a person the shown face is not keeps its answer, and stays drawn with it.</summary>
  private static void AnAnswerTheShownFaceRejectsStaysWithTheCopy()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(24);
    var anna = library.Person("Anna");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var shown = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    var copy = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    library.Run("faces.takeAway", new { personId = anna, twins = false }, new[] { shown });
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { copy });

    Fold(library, item);
    Require(Answer(library, shown) is null && Rejections(library, shown).SequenceEqual(new[] { anna }), "The shown face stays not Anna, without her answer.");
    Require(Answer(library, copy) == $"person|{anna}" && library.Scalar<string>("SELECT state FROM faces WHERE id = $id;", ("$id", copy)) == "lost", "The copy's face keeps its answer and is lost.");
    var listed = library.Queries.FacesOfItem(item)!["faces"]!.AsArray();
    Require(listed.Any(face => face!["faceId"]!.GetValue<string>() == copy), "The copy's answered face stays drawn on the photo.");
  }

  private static void APortraitMovesWithTheFold()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(25);
    var anna = library.Person("Anna");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var shown = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    var copy = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    library.Run("faces.assign", new { personId = anna, twins = false }, new[] { copy });
    library.Execute("UPDATE persons SET portrait_face_id = $face WHERE id = $person;", ("$face", copy), ("$person", anna));

    Fold(library, item);
    Require(library.Scalar<string>("SELECT portrait_face_id FROM persons WHERE id = $person;", ("$person", anna)) == shown, "The portrait moves to the shown face.");
    Require(
        library.Rows("SELECT actor || '|' || after FROM intent_changes WHERE target_kind = 'person' AND target_id = $person AND field = 'portrait';", ("$person", anna))
            .SequenceEqual(new[] { $"engine|\"{shown}\"" }),
        "The portrait moves as an engine change in history.");
  }

  /// <summary>Faces still recorded under an id merged into the photo fold too, and become the photo's.</summary>
  private static void FacesRecordedUnderAMergedIdFold()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(26);
    var anna = library.Person("Anna");
    var carl = library.Person("Carl");
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    var alias = library.Scalar<string>("SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id = $item;", ("$item", item));
    var shown = library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    var aliased = library.AddFace(alias, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12, revisionId: copyRevision);
    var lost = library.AddFace(alias, faces.Face("carl", 0.01), x: 0.85, y: 0.85, w: 0.06, h: 0.08, revisionId: copyRevision);
    library.Execute(
        """
        INSERT INTO face_answers (face_id, answer, person_id, change_id) VALUES ($aliased, 'person', $anna, 'intent_change_seed_1'), ($lost, 'person', $carl, 'intent_change_seed_2');
        UPDATE faces SET state = 'lost' WHERE id = $lost;
        """,
        ("$aliased", aliased),
        ("$lost", lost),
        ("$anna", anna),
        ("$carl", carl));

    Require(Fold(library, item) == 1, "The current face recorded under the merged id stops being current.");
    Require(Answer(library, shown) == $"person|{anna}" && Answer(library, aliased) is null, "Its answer moves to the shown face.");
    Require(
        library.Rows("SELECT minnex_item_id || '|' || state FROM faces WHERE id IN ($a, $b);", ("$a", aliased), ("$b", lost)).All(row => row == $"{item}|lost"),
        "Both faces are the photo's now, lost.");
    Require(Answer(library, lost) == $"person|{carl}", "The lost face without a counterpart keeps its answer.");
  }

  private static void DrawnFacesAreNeverFolded()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(19);
    var item = library.AddItem("a");
    var copyRevision = library.AddCopy(item, "a-copy");
    library.AddFace(item, faces.Face("anna", 0.01), x: 0.30, y: 0.40, w: 0.10, h: 0.12);
    library.Execute(
        """
        INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, created_at, updated_at)
        VALUES ('face_drawn', $item, (SELECT file_copy_id FROM file_copy_revisions WHERE id = $revision), $revision, 'manual', 'current', 0.30, 0.40, 0.10, 0.12, $now, $now);
        """,
        ("$item", item),
        ("$revision", copyRevision),
        ("$now", "2026-09-29T10:00:00.000Z"));

    Require(Fold(library, item) == 0, "A drawn face is never folded.");
    Require(library.Scalar<string>("SELECT detection_source || '|' || state FROM faces WHERE id = 'face_drawn';") == "manual|current", "The drawn face keeps its box on the file it was drawn on.");
  }

  private static void AMergedCopyIsAskedOnce()
  {
    using var library = new FaceTestLibrary();
    var faces = new SyntheticFaces(20);
    var anna = library.Person("Anna Berg");
    var items = new List<string>();
    var named = new List<string>();
    for (var index = 0; index < 3; index++)
    {
      var item = library.AddItem($"anna{index}", $"2019-0{index + 1}-15T09:00:00");
      items.Add(item);
      named.Add(library.AddFace(item, faces.Face("anna")));
    }

    // One photo of Anna in two files, and a stranger in two photos, each in two files.
    var photo = library.AddItem("photo", "2020-05-01T12:00:00");
    items.Add(photo);
    var photoCopy = library.AddCopy(photo, "photo-copy");
    library.AddFace(photo, faces.Face("anna"), x: 0.30, y: 0.40, w: 0.15, h: 0.20);
    library.AddFace(photo, faces.Face("anna"), x: 0.30, y: 0.40, w: 0.15, h: 0.20, revisionId: photoCopy);
    foreach (var (key, at) in new[] { ("y", "2021-01-01T10:00:00"), ("z", "2021-06-01T10:00:00") })
    {
      var item = library.AddItem(key, at);
      items.Add(item);
      var copyRevision = library.AddCopy(item, $"{key}-copy");
      library.AddFace(item, faces.Face("stranger"), x: 0.70, y: 0.50, w: 0.15, h: 0.20);
      library.AddFace(item, faces.Face("stranger"), x: 0.70, y: 0.50, w: 0.15, h: 0.20, revisionId: copyRevision);
    }

    library.Run("faces.assign", new { personId = anna }, named.ToArray());
    library.Sweep(items.ToArray());
    Require(Naming(library) == 2, "Before the fold the face of one photo is asked about twice.");

    Require(Fold(library, items.ToArray()) == 3, "The three faces found again on other files fold.");
    library.Sweep(items.ToArray());
    Require(Naming(library) == 1, "After the fold the photo's face is asked about once.");
    var groups = library.Queries.UnknownGroups(2, 0, 20, 4)["groups"]!.AsArray();
    Require(groups.Count == 1 && groups[0]!["faceCount"]!.GetValue<int>() == 2, "The stranger is one group of two faces, not a group for each file.");
  }

  /// <summary>Folds the copy faces of minnex items as the startup rollout does, in one write transaction.</summary>
  public static int Fold(FaceTestLibrary library, params string[] minnexItemIds)
  {
    using var connection = library.Open();
    using var transaction = connection.BeginTransaction();
    var folded = library.Intent.FoldCopyFaces(connection, transaction, minnexItemIds);
    transaction.Commit();
    return folded;
  }

  private static int Naming(FaceTestLibrary library) => library.Queries.List(null, false, false, 0, 50)["naming"]!["facesToConfirm"]!.GetValue<int>();

  private static string? Answer(FaceTestLibrary library, string faceId) =>
      library.Rows("SELECT answer || '|' || IFNULL(person_id, '') FROM face_answers WHERE face_id = $id;", ("$id", faceId)).SingleOrDefault()?.TrimEnd('|');

  private static IReadOnlyList<string> Rejections(FaceTestLibrary library, string faceId) =>
      library.Rows("SELECT person_id FROM face_person_rejections WHERE face_id = $id ORDER BY person_id;", ("$id", faceId));

  private static void Require(bool condition, string message) => FaceStageTests.Require(condition, message);
}
