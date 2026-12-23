using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The Detect Duplicates stage over real library records and real large tiers: same bytes, the
/// vetoes of recorded capture data before the pixel test, joins by aligned pixels, complete link,
/// the user's "not the same photo", Live Photo and RAW pairs by their capture data, and sweeps that
/// take only new file copies against the library.
/// </summary>
internal static class DetectDuplicatesStageTests
{
  public static void Run()
  {
    TheSameBytesJoinWhateverElseIsSaid();
    ASmallerCopyJoinsItsOriginalByItsPixels();
    ASmallerCopyJoinsAPhotoWhoseExactCopyWasNeverDecoded();
    AMergeThatShowsTheOriginalAsksForThePixelProductsAgain();
    MetadataDifferencesJoinOnPixelsWhileFaceExpressionRefusesBeforePixels();
    AFileMatchingACopyOfARefusedFrameStaysApart();
    AnAppReSavedCopyYearsLaterJoinsItsOriginal();
    AMergeFoldsTheFacesOfTheMergedFileAndAsksForTheirOwners();
    TheCopyRulesVersionResweepsTimeRefusedPairsAndKeepsUserSplits();
    AStoredTimeRefusalKeepsNothingApart();
    AnUnsweptFileIsRequestedAgainAtStart();
    APhotoWhoseTimeOlderRulesChoseIsAskedForAtEveryStartUntilFused();
    AStoredPixelRefusalIsTrustedOnlyAtTheCurrentScoreVersion();
    TheCopyRulesVersionComparesNearLookAlikesOfOtherDays();
    NotTheSamePhotoKeepsAFileOutEvenWithTheSameBytes();
    ALivePhotoIsOneMinnexItemWithItsClip();
    ARawIsOneMinnexItemWithItsProcessedStill();
    ARawAndProcessedStillPairByMatchingStemWithinOneSecondWhenPreviewsMatch();
    UnrelatedRawAndJpegWithCollidingNameAndTimestampNeverPair();
    ARawWithoutPreviewNeverPairsWithACollidingJpeg();
    APicasaOriginalAndItsEditedVersionAreOnePhoto();
    AnOsxphotosOriginalAndItsEditedFileAreOnePhoto();
    AnAppleEditedFileAndItsOriginalAreOnePhoto();
    ASplitAppleEditStaysApart();
    ATakeoutEditAndItsOriginalAreOnePhoto();
    ADerivedFileAndItsOriginalAreOnePhoto();
    ASplitDerivedFileStaysApart();
    ATurnedCopyIsFoundThroughItsTurnedDhash();
    ALaterSweepTakesOnlyNewFileCopiesAgainstTheLibrary();
    ASplitBeforeTheCommitReleasesTheSweep();
    Console.WriteLine("Detect duplicates stage tests passed.");
  }

  /// <summary>The Detect Duplicates stage over pictures of the test corpus; skipped when the corpus is absent.</summary>
  public static void RunOnCorpus(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, Path.Combine("retrieval", "photos", "inria_holidays", "copydays"));
    CopiesOfOnePictureJoinWhateverTheirRecordedTimes(repoRoot);
    Console.WriteLine("Detect duplicates stage tests on the corpus passed.");
  }

  private static void CopiesOfOnePictureJoinWhateverTheirRecordedTimes(string repoRoot)
  {
    var copydays = Path.Combine(repoRoot, "testdata", "corpora", "retrieval", "photos", "inria_holidays", "copydays");
    using var library = new CopyStageTestLibrary();
    PipelineWorkItem Add(string key, string file, FileCopyCapture capture)
    {
      var item = library.AddFile(key, $"DCIM/{key}.jpg", capture);
      using var original = LibvipsRuntime.Open(Path.Combine(copydays, file), NetVips.Enums.Access.Random);
      using var picture = original.ThumbnailImage(1024, height: 1024);
      library.SetTier(key, picture);
      return item;
    }

    // Two files of one picture two seconds apart, and two files of another picture in one second with other fractions.
    var a = Add("a", Path.Combine("original", "200000.jpg"), CopyStageTestLibrary.Capture(time: "2020-06-03T10:00:01"));
    var b = Add("b", Path.Combine("jpeg", "jpegqual", "75", "200000.jpg"), CopyStageTestLibrary.Capture(time: "2020-06-03T10:00:03"));
    var c = Add("c", Path.Combine("original", "200100.jpg"), CopyStageTestLibrary.Capture(time: "2020-06-03T11:00:01", subsecond: "12"));
    var d = Add("d", Path.Combine("jpeg", "jpegqual", "75", "200100.jpg"), CopyStageTestLibrary.Capture(time: "2020-06-03T11:00:01", subsecond: "45"));

    library.Run(library.DuplicatesStage(), a, b, c, d);

    Require(
        library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a"
            && library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_d';") == "minnex_item_c",
        $"Copies of one picture are one minnex item whatever their recorded times: {Decision(library, "a", "b")}, {Decision(library, "c", "d")}.");
    Require(Decision(library, "a", "b") == "joined|pixels|1", "Camera times two seconds apart keep nothing apart; the pixels join the pair.");
    Require(Decision(library, "c", "d") == "joined|pixels|1", "Fractions 0.12 and 0.45 of one second keep nothing apart; the pixels join the pair.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM copy_pair_decisions WHERE signal = 'vetoed_by_time';") == 0, "No pair is refused by a recorded time.");
    Require(library.Scalar<long>("SELECT COUNT(DISTINCT minnex_item_id) FROM file_copies;") == 2, "Two pictures are two minnex items.");
  }

  private static void TheSameBytesJoinWhateverElseIsSaid()
  {
    using var library = new CopyStageTestLibrary();
    var hash = new string('a', 64);
    var a = library.AddFile("a", "a/IMG_1041.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", subsecond: "12", counters: new FrameCounters("1041", null, null)), contentHash: hash, dhash: 11);
    var b = library.AddFile("b", "b/IMG_1042.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:25", subsecond: "45", counters: new FrameCounters("1042", null, null)), contentHash: hash, dhash: 11);

    var results = library.Run(library.DuplicatesStage(), a, b);

    Require(results.All(result => result.Result.Success && result.Result.MinnexItemId == "minnex_item_a"), "Both work items go on with the surviving minnex item, the older one.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "Byte-identical files are one minnex item whatever their times and counters say.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = 'minnex_item_b';") == "minnex_item_a", "The retired minnex item is an alias.");
    Require(Decision(library, "a", "b") == "joined|same_bytes|0", "The pair is decided by the same bytes, never compared.");
    Require(Count(library, CopySweep.PixelTestsCounter) == 0, "No picture is compared for the same bytes.");
    Require(library.Changes.Changes.Single().MinnexItemIds.OrderBy(id => id).SequenceEqual(new[] { "minnex_item_a", "minnex_item_b" }), "The merge is published with the retired id.");
  }

  private static void ASmallerCopyJoinsItsOriginalByItsPixels()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 1);
    var original = library.AddFile("a", "DCIM/IMG_0001.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", subsecond: "34", exposure: new CaptureExposure(2.8, 0.01, 100)));
    var chat = library.AddFile(
        "b",
        "Chat/IMG-20200603-WA0001.jpg",
        CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", width: 512, height: 384, origin: CaptureOrigins.Social, make: null, model: null, momentFromTime: false));
    library.SetTier("a", scene);
    using (var smaller = scene.Resize(0.5))
    {
      library.SetTier("b", smaller);
    }

    library.Run(library.DuplicatesStage(), original, chat);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The chat copy joins its original.");
    var decision = Decision(library, "a", "b");
    Require(decision is not null && decision.StartsWith("joined|pixels|1", StringComparison.Ordinal), $"The pair is joined by its pixels after the vetoes let it through; got {decision}.");
    Require(library.Scalar<double>("SELECT score FROM copy_pair_decisions;") >= SameShotScore.Threshold, "The same-shot score is recorded.");
    Require(library.Scalar<string>("SELECT source FROM copy_pair_decisions;") == "import_moment", "The pair was found by its capture second and dHash.");
    Require(Count(library, CopySweep.PixelTestsCounter) == 1, "One pair was compared by its pixels.");
  }

  /// <summary>
  /// A copy that joined its photo by its bytes was never decoded: it has no picture and no dHash of its own, so no pixel
  /// test pairs it. A smaller copy of the same moment joins the photo through its original, as it would without the
  /// copy, and is never refused for a picture the copy lacks.
  /// </summary>
  private static void ASmallerCopyJoinsAPhotoWhoseExactCopyWasNeverDecoded()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 1);
    var hash = new string('c', 64);
    var capture = CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", subsecond: "34", exposure: new CaptureExposure(2.8, 0.01, 100));
    var original = library.AddFile("a", "DCIM/IMG_0001.JPG", capture, contentHash: hash);
    var exact = library.AddFile("c", "Backup/IMG_0001.JPG", capture, contentHash: hash);
    library.MinnexItems.Merge("minnex_item_a", "minnex_item_c", "same_bytes");
    var chat = library.AddFile(
        "b",
        "Chat/IMG-20200603-WA0001.jpg",
        CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", width: 512, height: 384, origin: CaptureOrigins.Social, make: null, model: null, momentFromTime: false));
    library.SetTier("a", scene);
    using (var smaller = scene.Resize(0.5))
    {
      library.SetTier("b", smaller);
    }

    library.Run(library.DuplicatesStage(), original, exact, chat);

    Require(
        library.Scalar<long>("SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = 'minnex_item_a';") == 3,
        "The smaller copy joins the photo with its original and the copy of its bytes.");
    Require(
        library.Scalar<long>("SELECT COUNT(*) FROM copy_pair_decisions WHERE outcome = 'refused';") == 0,
        "No pair is refused for a picture the never decoded copy lacks.");
  }

  private static void AMergeThatShowsTheOriginalAsksForThePixelProductsAgain()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 1);
    var chat = library.AddFile(
        "a",
        "Chat/IMG-20200603-WA0001.jpg",
        CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", width: 512, height: 384, origin: CaptureOrigins.Social, make: null, model: null, momentFromTime: false));
    var original = library.AddFile("b", "DCIM/IMG_0001.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", subsecond: "34", exposure: new CaptureExposure(2.8, 0.01, 100)));
    library.SetTier("b", scene);
    using (var smaller = scene.Resize(0.5))
    {
      library.SetTier("a", smaller);
    }

    var shownBefore = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = 'minnex_item_a';");
    library.Run(library.DuplicatesStage(), chat, original);
    library.Run(library.FuseStage(), chat, original);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The original joins the older chat copy's minnex item.");
    var shownAfter = library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = 'minnex_item_a';");
    Require(shownAfter != shownBefore, "The surviving minnex item shows the original now.");
    var requested = library.Derivations.Take(_ => false);
    Require(requested.Count == 1 && requested[0].Derivation == EngineDerivationRequests.PixelProducts, "The sweeps ask for the pixel products again.");
    Require(requested[0].MinnexItemIds.SequenceEqual(new[] { "minnex_item_a" }), $"Only the survivor that shows another revision is asked for; got {string.Join(", ", requested[0].MinnexItemIds)}.");
    library.Run(library.FuseStage(), chat, original);
    Require(!library.Derivations.AnyPending, "A sweep that changes nothing it shows asks for nothing.");
  }

  private static void MetadataDifferencesJoinOnPixelsWhileFaceExpressionRefusesBeforePixels()
  {
    using var library = new CopyStageTestLibrary();
    var items = new List<PipelineWorkItem>();
    void Frame(string key, FileCopyCapture capture, NetVips.Image scene)
    {
      items.Add(library.AddFile(key, $"DCIM/{key}.JPG", capture));
      library.SetTier(key, scene);
    }

    // Five visually matching pairs with differing metadata (subseconds, counters, content IDs, exposure, stripped/shifted
    // EXIF) all join on their pixels; a sixth pair with a turned face expression is refused before the pixel test.
    var (a, b, c, d, e, f) = (
        CopyStageTestLibrary.Scene(1024, 768, seed: 2),
        CopyStageTestLibrary.Scene(1024, 768, seed: 8),
        CopyStageTestLibrary.Scene(1024, 768, seed: 9),
        CopyStageTestLibrary.Scene(1024, 768, seed: 12),
        CopyStageTestLibrary.Scene(1024, 768, seed: 14),
        CopyStageTestLibrary.Scene(1024, 768, seed: 15));
    Frame("a1", CopyStageTestLibrary.Capture(time: "2020-06-03T10:00:01", subsecond: "12"), a);
    Frame("a2", CopyStageTestLibrary.Capture(time: "2020-06-03T10:00:01", subsecond: "45"), a);
    Frame("b1", CopyStageTestLibrary.Capture(time: "2020-06-03T10:00:13", counters: new FrameCounters("1041", null, null)), b);
    Frame("b2", CopyStageTestLibrary.Capture(time: "2020-06-03T10:00:13", counters: new FrameCounters("1042", null, null)), b);
    Frame("c1", CopyStageTestLibrary.Capture(time: "2020-06-03T10:00:27", contentId: "CONTENT-1"), c);
    Frame("c2", CopyStageTestLibrary.Capture(time: "2020-06-03T10:00:27", contentId: "CONTENT-2"), c);
    Frame("d1", CopyStageTestLibrary.Capture(time: "2020-06-03T10:00:45", exposure: new CaptureExposure(2.8, 0.01, 100)), d);
    Frame("d2", CopyStageTestLibrary.Capture(time: "2020-06-03T10:00:45", exposure: new CaptureExposure(5.6, 0.002, 800)), d);
    Frame("e1", CopyStageTestLibrary.Capture(time: "2020-06-03T10:01:00", model: "Canon EOS R5"), e);
    Frame("e2", CopyStageTestLibrary.Capture(time: null, origin: CaptureOrigins.None, make: null, model: null, momentFromTime: false), e);
    Frame("f1", CopyStageTestLibrary.Capture(time: "2020-06-03T10:01:20"), f);
    Frame("f2", CopyStageTestLibrary.Capture(time: "2020-06-03T10:01:20"), f);
    library.SetFaceExpression("f1", turn: 2);
    library.SetFaceExpression("f2", turn: 16);

    library.Run(library.DuplicatesStage(), items.ToArray());

    Require(Decision(library, "a1", "a2") == "joined|pixels|1", "Differing subseconds join on matching pixels.");
    Require(Decision(library, "b1", "b2") == "joined|pixels|1", "Differing image counters join on matching pixels.");
    Require(Decision(library, "c1", "c2") == "joined|pixels|1", "Differing content identifiers join on matching pixels.");
    Require(Decision(library, "d1", "d2") == "joined|pixels|1", "Differing exposure settings join on matching pixels.");
    Require(Decision(library, "e1", "e2") == "joined|pixels|1", "A copy with stripped EXIF joins on matching pixels.");
    Require(Decision(library, "f1", "f2") == "refused|vetoed_by_faces|1", "A face expression change keeps distinct frames apart.");
    Require(library.Scalar<long>("SELECT COUNT(DISTINCT minnex_item_id) FROM file_copies;") == 7, "Five matching pairs join into five items while the face-vetoed pair stays two items.");
    Require(
        library.Scalar<long>("SELECT COUNT(*) FROM copy_pair_decisions WHERE signal = 'vetoed_by_faces' AND score IS NOT NULL;") == 0,
        "A face-vetoed pair is never scored.");
    Require(
        Count(library, CopySweep.PixelTestsCounter) == library.Scalar<long>("SELECT COUNT(*) FROM copy_pair_decisions WHERE score IS NOT NULL;"),
        "Only pairs not refused by face expressions were compared by their pixels.");
    Require(
        library.Scalar<long>("SELECT COUNT(*) FROM copy_pair_decisions WHERE signal IN ('vetoed_by_time', 'vetoed_by_counter', 'vetoed_by_content_id', 'vetoed_by_exposure');") == 0,
        "No pair is refused by any metadata veto.");

    // A clock an hour off, or two seconds later: the pixels decide.
    using var hours = new CopyStageTestLibrary();
    var camera = hours.AddFile("x", "DCIM/x.jpg", CopyStageTestLibrary.Capture(time: "2021-04-02T14:03:22"));
    var export = hours.AddFile("y", "export/y.jpg", CopyStageTestLibrary.Capture(time: "2021-04-02T13:03:22"));
    var next = hours.AddFile("z", "DCIM/z.jpg", CopyStageTestLibrary.Capture(time: "2021-04-02T14:03:24"));
    var picture = CopyStageTestLibrary.Scene(1024, 768, seed: 3);
    hours.SetTier("x", picture);
    hours.SetTier("y", picture);
    hours.SetTier("z", picture);
    hours.Run(hours.DuplicatesStage(), camera, export, next);
    Require(hours.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_y';") == "minnex_item_x", "An export whose clock is a whole hour off joins its camera file.");
    Require(hours.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_z';") == "minnex_item_x", "A file two seconds later with the same picture joins too.");
    Require(Decision(hours, "x", "z") == "joined|pixels|1", "The file two seconds later is joined by its pixels.");
  }

  private static void AFileMatchingACopyOfARefusedFrameStaysApart()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 4);
    var a = library.AddFile("a", "DCIM/a.jpg", CopyStageTestLibrary.Capture(time: "2019-01-01T10:00:00"));
    var b = library.AddFile("b", "chat/b.jpg", CopyStageTestLibrary.Capture(time: "2019-01-01T10:00:00", origin: CaptureOrigins.Social, make: null, model: null, momentFromTime: false));
    var c = library.AddFile("c", "DCIM/c.jpg", CopyStageTestLibrary.Capture(time: "2019-01-01T10:00:00"));
    library.SetTier("a", scene);
    library.SetTier("b", scene);
    library.SetTier("c", scene);
    library.SetFaceExpression("a", turn: 2);
    library.SetFaceExpression("c", turn: 16);

    library.Run(library.DuplicatesStage(), a, b, c);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The copy joins one frame.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_c';") == "minnex_item_c", "The other frame stays apart although it matches the copy.");
    Require(Decision(library, "a", "c") == "refused|vetoed_by_faces|1", "The two frames were refused by their differing face expression.");
    Require(Decision(library, "b", "c") == "refused|vetoed_by_group|1", "The copy's match with the other frame is refused through its group.");
  }

  private static void AnAppReSavedCopyYearsLaterJoinsItsOriginal()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 7);
    var original = library.AddFile("a", "DCIM/P1010227.JPG", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00", model: "DMC-TZ10"));
    var resave = library.AddFile("b", "Picasa/P1010227.jpg", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", origin: CaptureOrigins.None, make: null, model: null));
    var restamped = library.AddFile("c", "Organized/P1010227.jpg", CopyStageTestLibrary.Capture(time: "2010-08-01T20:08:39", model: "DMC-TZ10"));
    library.SetTier("a", scene);
    library.SetTier("b", scene);
    library.SetTier("c", scene);

    library.Run(library.DuplicatesStage(), original, resave, restamped);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "An app's re-save three years later joins its original by its pixels.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_c';") == "minnex_item_a", "A camera file whose time a tool rewrote a month off joins too.");
    Require(Decision(library, "a", "b") == "joined|pixels|1" && Decision(library, "a", "c") == "joined|pixels|1", "The pairs are joined by their pixels; no time refused them.");
  }

  private static void AMergeFoldsTheFacesOfTheMergedFileAndAsksForTheirOwners()
  {
    using var library = new CopyStageTestLibrary();
    var hash = new string('e', 64);
    var a = library.AddFile("a", "a.jpg", CopyStageTestLibrary.Capture(), contentHash: hash);
    var b = library.AddFile("b", "b.jpg", CopyStageTestLibrary.Capture(), contentHash: hash);
    library.Execute("""
        INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, px, score, detector_model, created_at, updated_at)
        VALUES ('face_a', 'minnex_item_a', 'file_copy_a', 'file_copy_revision_a', 'auto', 'current', 0.5, 0.5, 0.2, 0.2, 100, 0.9, 'test', '2026-01-01', '2026-01-01'),
               ('face_b', 'minnex_item_b', 'file_copy_b', 'file_copy_revision_b', 'auto', 'current', 0.5, 0.5, 0.2, 0.2, 100, 0.9, 'test', '2026-01-01', '2026-01-01');
        INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detected_at)
        VALUES ('minnex_item_a', 'file_copy_revision_a', 'detected', 1, '2026-01-01'), ('minnex_item_b', 'file_copy_revision_b', 'detected', 1, '2026-01-01');
        """);
    library.Command("faces.markStranger", new { twins = false }, "face_b");

    library.Run(library.DuplicatesStage(), a, b);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The copies are one photo.");
    Require(
        library.Scalar<string>("SELECT state FROM faces WHERE id = 'face_b';") == "lost" && library.Scalar<string>("SELECT state FROM faces WHERE id = 'face_a';") == "current",
        "The face found again on the merged file folds into the face the photo shows.");
    Require(library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = 'face_a';") == "set_aside", "Its answer moves to the shown face.");
    var asked = library.Derivations.Take(_ => false).ToDictionary(entry => entry.Derivation, entry => entry.MinnexItemIds);
    Require(asked.TryGetValue(EngineDerivationRequests.FoldedFaces, out var owners) && owners.SequenceEqual(new[] { "minnex_item_a" }), "The owners of the survivor's faces are learnt again.");
  }

  private static void TheCopyRulesVersionResweepsTimeRefusedPairsAndKeepsUserSplits()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 8);
    var a = library.AddFile("a", "DCIM/P1010227.JPG", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00", model: "DMC-TZ10"));
    var b = library.AddFile("b", "Organized/P1010227.JPG", CopyStageTestLibrary.Capture(time: "2010-08-01T20:08:39", model: "DMC-TZ10"));
    var c = library.AddFile("c", "Backup/P1010227.JPG", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00", model: "DMC-TZ10"));
    library.SetTier("a", scene);
    library.SetTier("c", scene);
    using (var other = CopyStageTestLibrary.Scene(1024, 768, seed: 9))
    {
      library.SetTier("b", other);
    }

    library.Run(library.DuplicatesStage(), a, b, c);
    library.Command("splitFileCopy", new { fileCopyId = "file_copy_c" }, "minnex_item_a");
    var splitOff = library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_c';")!;

    // As older rules left the library: b shows the same picture, but legacy metadata vetoes refused pairs, and a refusal
    // through its group refused it with c.
    var d = library.AddFile("d", "Archive/P1010227_d.JPG", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00", model: "DMC-TZ10", counters: new FrameCounters("201", null, null)));
    var e = library.AddFile("e", "Archive/P1010227_e.JPG", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00", model: "DMC-TZ10", contentId: "CID-2", exposure: new CaptureExposure(4.0, 0.02, 400)));
    using (var distinctD = CopyStageTestLibrary.Scene(1024, 768, seed: 29))
    using (var distinctE = CopyStageTestLibrary.Scene(1024, 768, seed: 30))
    {
      library.SetTier("d", distinctD);
      library.SetTier("e", distinctE);
    }

    library.Run(library.DuplicatesStage(), d, e);
    library.SetTier("b", scene);
    library.SetTier("d", scene);
    library.SetTier("e", scene);
    library.Execute("""
        INSERT INTO copy_pair_decisions (file_copy_a_id, file_copy_b_id, revision_a_id, revision_b_id, source, outcome, signal, compared, decided_at)
        VALUES ('file_copy_a', 'file_copy_b', 'file_copy_revision_a', 'file_copy_revision_b', 'dhash_index', 'refused', 'vetoed_by_time', 1, '2026-01-01'),
               ('file_copy_a', 'file_copy_d', 'file_copy_revision_a', 'file_copy_revision_d', 'dhash_index', 'refused', 'vetoed_by_counter', 1, '2026-01-01'),
               ('file_copy_a', 'file_copy_e', 'file_copy_revision_a', 'file_copy_revision_e', 'dhash_index', 'refused', 'vetoed_by_exposure', 1, '2026-01-01'),
               ('file_copy_d', 'file_copy_e', 'file_copy_revision_d', 'file_copy_revision_e', 'dhash_index', 'refused', 'vetoed_by_content_id', 1, '2026-01-01'),
               ('file_copy_b', 'file_copy_c', 'file_copy_revision_b', 'file_copy_revision_c', 'dhash_index', 'refused', 'vetoed_by_group', 1, '2026-01-01');
        """);
    library.Derivations.Take(_ => false);

    // One decision forgotten per write turn: the next turn reads on from where the last one ended.
    CopyRules.RequestStale(library.DatabasePath, library.Derivations, rowsPerTurn: 1);

    Require(
        Decision(library, "a", "b") is null
            && Decision(library, "a", "d") is null
            && Decision(library, "a", "e") is null
            && Decision(library, "d", "e") is null
            && Decision(library, "b", "c") is null,
        "All legacy metadata-veto and group decisions are forgotten.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copy_pair_decisions WHERE decision = 'not_same_photo';") == 1 && Decision(library, "a", "c") is not null, "The user's split and the other decisions stay.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM copy_file_facts WHERE swept_revision_id IS NULL;") == 5, "Their files are marked unswept.");
    var asked = library.Derivations.Take(_ => false).Single();
    Require(
        asked.Derivation == EngineDerivationRequests.CopyRules
            && asked.MinnexItemIds.OrderBy(id => id).SequenceEqual(new[] { "minnex_item_a", "minnex_item_b", "minnex_item_d", "minnex_item_e", splitOff }.OrderBy(id => id)),
        $"The photos of the unswept files are asked for again: {string.Join(", ", asked.MinnexItemIds)}.");

    library.Run(library.DuplicatesStage(), asked.MinnexItemIds.Select(library.ItemFor).ToArray());
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The re-saved file joins its original by its pixels.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_d';") == "minnex_item_a", "The counter-refused file joins its original by its pixels.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_e';") == "minnex_item_a", "The exposure/content-id-refused file joins its original by its pixels.");
    Require(Decision(library, "a", "b") == "joined|pixels|1", "The pair is joined by its pixels.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_c';") == splitOff, "The file the user split off stays apart.");

    var decisions = library.Rows("SELECT file_copy_a_id || file_copy_b_id || signal FROM copy_pair_decisions ORDER BY 1;");
    CopyRules.RequestStale(library.DatabasePath, library.Derivations);
    Require(!library.Derivations.AnyPending && library.Rows("SELECT file_copy_a_id || file_copy_b_id || signal FROM copy_pair_decisions ORDER BY 1;").SequenceEqual(decisions), "A second start does nothing.");
  }

  private static void AStoredTimeRefusalKeepsNothingApart()
  {
    foreach (var signal in new[] { "vetoed_by_time", "vetoed_by_counter", "vetoed_by_content_id", "vetoed_by_exposure" })
    {
      using var library = new CopyStageTestLibrary();
      var a = library.AddFile("a", "DCIM/a.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
      var b = library.AddFile("b", "DCIM/b.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:02"));
      using var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 8);
      library.SetTier("a", scene);
      using (var other = CopyStageTestLibrary.Scene(1024, 768, seed: 9))
      {
        library.SetTier("b", other);
      }

      library.Run(library.DuplicatesStage(), a, b);
      Require(Decision(library, "a", "b") is null, "Two other pictures are no candidate pair.");

      // As an older sweep left the library: b now shows a's picture, and the pair was refused by a legacy metadata veto.
      library.SetTier("b", scene);
      library.Execute(
          """
          INSERT INTO copy_pair_decisions (file_copy_a_id, file_copy_b_id, revision_a_id, revision_b_id, source, outcome, signal, compared, decided_at)
          VALUES ('file_copy_a', 'file_copy_b', 'file_copy_revision_a', 'file_copy_revision_b', 'dhash_index', 'refused', $signal, 1, '2026-01-01');
          UPDATE copy_file_facts SET swept_revision_id = NULL WHERE file_copy_id IN ('file_copy_a', 'file_copy_b');
          """,
          ("$signal", signal));

      library.Run(library.DuplicatesStage(), library.ItemFor("minnex_item_a"), library.ItemFor("minnex_item_b"));

      Require(
          library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a",
          $"A stored refusal {signal} keeps nothing apart: {Decision(library, "a", "b")}.");
      Require(Decision(library, "a", "b") == "joined|pixels|1", $"The pair previously refused by {signal} is joined by its pixels.");
    }
  }

  private static void AnUnsweptFileIsRequestedAgainAtStart()
  {
    using var library = new CopyStageTestLibrary();
    var hash = new string('f', 64);
    var a = library.AddFile("a", "a.jpg", CopyStageTestLibrary.Capture(), contentHash: hash);
    var b = library.AddFile("b", "b.jpg", CopyStageTestLibrary.Capture(), contentHash: hash);
    var c = library.AddFile("c", "c.jpg", CopyStageTestLibrary.Capture(time: "2021-01-01T10:00:00"));
    library.Run(library.DuplicatesStage(), a, b, c);
    library.Derivations.Take(_ => false);

    CopyRules.RequestStale(library.DatabasePath, library.Derivations);
    Require(!library.Derivations.AnyPending, "Nothing is asked for while every file is swept.");

    // A file a sweep cannot take (its revision is damaged) never keeps its photo asked for.
    library.Execute("""
        UPDATE copy_file_facts SET swept_revision_id = NULL WHERE file_copy_id = 'file_copy_c';
        UPDATE file_copy_revisions SET state = 'damaged' WHERE id = 'file_copy_revision_c';
        """);
    CopyRules.RequestStale(library.DatabasePath, library.Derivations);
    Require(!library.Derivations.AnyPending, "A damaged file is not asked for, though no sweep took it.");

    // A start stopped after a file was marked unswept and before a sweep took it.
    library.Execute("UPDATE copy_file_facts SET swept_revision_id = NULL WHERE file_copy_id = 'file_copy_b';");
    CopyRules.RequestStale(library.DatabasePath, library.Derivations);
    var again = library.Derivations.Take(_ => false).Single();
    Require(again.Derivation == EngineDerivationRequests.CopyRules && again.MinnexItemIds.SequenceEqual(new[] { "minnex_item_a" }), "The next start asks for the photo of the unswept file again.");
    library.Run(library.DuplicatesStage(), library.ItemFor("minnex_item_a"));
    CopyRules.RequestStale(library.DatabasePath, library.Derivations);
    Require(!library.Derivations.AnyPending, "Once swept, the file is not asked for again.");
  }

  /// <summary>
  /// A photo fused by older time rules says so in its provenance until it is fused again: every start asks for it,
  /// also after the copy rules version was written. A photo whose time now comes from another file takes its time
  /// and what follows it again; a photo whose time stays is only fused again; a time on an epoch day is noise.
  /// </summary>
  private static void APhotoWhoseTimeOlderRulesChoseIsAskedForAtEveryStartUntilFused()
  {
    using var library = new CopyStageTestLibrary();
    var shownHash = new string('1', 64);
    var keptHash = new string('2', 64);
    var a = library.AddFile("a", "DCIM/a.jpg", CopyStageTestLibrary.Capture(time: "2015-06-01T10:00:00", subsecond: "12"), contentHash: shownHash);
    var b = library.AddFile("b", "Old/b.jpg", CopyStageTestLibrary.Capture(time: "2014-01-01T09:00:00", origin: CaptureOrigins.None, make: null, model: null), contentHash: shownHash);
    var c = library.AddFile("c", "DCIM/c.jpg", CopyStageTestLibrary.Capture(time: "2016-03-03T08:00:00"), contentHash: keptHash);
    var d = library.AddFile("d", "Backup/c.jpg", CopyStageTestLibrary.Capture(time: "2016-03-03T08:00:00"), contentHash: keptHash);
    var epoch = library.AddFile("x", "Scans/x.jpg", CopyStageTestLibrary.Capture(time: "1970-01-01T00:00:00"));
    library.Run(library.DuplicatesStage(), a, b, c, d, epoch);
    library.Run(library.FuseStage(), library.ItemFor("minnex_item_a"), library.ItemFor("minnex_item_c"), library.ItemFor("minnex_item_x"));
    Require(library.Scalar<string>("SELECT captured_at_from FROM effective_values WHERE minnex_item_id = 'minnex_item_a';") == "file_copy_b", "The photo takes the oldest time of its files.");
    Require(library.Scalar<string>("SELECT captured_at_local FROM effective_values WHERE minnex_item_id = 'minnex_item_x';") is null, "A time on an epoch day is no time.");
    Require(library.Scalar<long>($"SELECT COUNT(*) FROM effective_values WHERE json_extract(provenance, '$.timeRules') = {CopyCaptureTimes.RulesVersion};") == 3, "The provenance records the time rules.");
    library.Derivations.Take(_ => false);

    // As older rules left them: the first photo took the time of the file it shows, the second the time it keeps, and
    // the scan the epoch day.
    library.Execute("""
        UPDATE effective_values SET provenance = jsonb_set(jsonb_remove(provenance, '$.timeRules'), '$.capturedAt.fileCopyId', 'file_copy_a'),
            captured_at_from = 'file_copy_a'
        WHERE minnex_item_id = 'minnex_item_a';
        UPDATE effective_values SET provenance = jsonb_remove(provenance, '$.timeRules') WHERE minnex_item_id = 'minnex_item_c';
        UPDATE effective_values SET provenance = jsonb_set(jsonb_remove(provenance, '$.timeRules'), '$.capturedAt', jsonb_object('fileCopyId', 'file_copy_x')),
            captured_at_local = '1970-01-01T00:00:00'
        WHERE minnex_item_id = 'minnex_item_x';
        """);
    Dictionary<string, IReadOnlyList<string>> Asked() => library.Derivations.Take(_ => false).ToDictionary(entry => entry.Derivation, entry => entry.MinnexItemIds);
    void RequireAsked(Dictionary<string, IReadOnlyList<string>> asked, string when)
    {
      Require(
          asked.Count == 2
              && asked.TryGetValue(EngineDerivationRequests.CopyTimes, out var moved) && moved.SequenceEqual(new[] { "minnex_item_a", "minnex_item_x" })
              && asked.TryGetValue(EngineDerivationRequests.CopyTimeRules, out var kept) && kept.SequenceEqual(new[] { "minnex_item_c" }),
          $"{when}: the photos whose time moves take it again with what follows it, and the photo whose time stays is only fused again; got {string.Join("; ", asked.Select(entry => $"{entry.Key}: {string.Join(", ", entry.Value)}"))}.");
    }

    CopyRules.RequestStale(library.DatabasePath, library.Derivations);
    RequireAsked(Asked(), "At the start that writes the copy rules version");
    Require(library.Scalar<long>("SELECT version FROM copy_rules;") == CopyRules.Version, "The copy rules version is written.");

    // The engine stopped before the requests ran: the next start asks again.
    CopyRules.RequestStale(library.DatabasePath, library.Derivations);
    RequireAsked(Asked(), "At the next start");
    Require(library.Scalar<long>("SELECT time_version FROM copy_rules;") == 0, "The time rules version waits for every photo to be fused.");

    library.Run(library.FuseStage(), library.ItemFor("minnex_item_a"), library.ItemFor("minnex_item_c"), library.ItemFor("minnex_item_x"));
    library.Derivations.Take(_ => false);
    CopyRules.RequestStale(library.DatabasePath, library.Derivations);
    Require(!library.Derivations.AnyPending, "Once fused, the photos are not asked for again.");
    Require(library.Scalar<long>("SELECT time_version FROM copy_rules;") == CopyCaptureTimes.RulesVersion, "The time rules version is written once no photo is left.");
    Require(library.Scalar<string>("SELECT captured_at_from FROM effective_values WHERE minnex_item_id = 'minnex_item_a';") == "file_copy_b", "The photo has the oldest time of its files.");
  }

  /// <summary>
  /// A stored refusal by the pixels keeps its score and is never tested again while the score version is current; a
  /// refusal scored by an older version is tested again, and its pixels decide.
  /// </summary>
  private static void AStoredPixelRefusalIsTrustedOnlyAtTheCurrentScoreVersion()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 13);
    var a = library.AddFile("a", "DCIM/a.jpg", CopyStageTestLibrary.Capture(time: "2018-05-05T10:00:00", subsecond: "10"));
    var b = library.AddFile("b", "chat/b.jpg", CopyStageTestLibrary.Capture(time: "2018-05-05T10:00:00", origin: CaptureOrigins.Social, make: null, model: null, momentFromTime: false));
    var c = library.AddFile("c", "export/c.jpg", CopyStageTestLibrary.Capture(time: "2018-05-05T10:00:00", origin: CaptureOrigins.Social, make: null, model: null, momentFromTime: false));
    library.SetTier("a", scene);
    library.SetTier("b", scene);
    library.SetTier("c", scene);
    library.Execute(
        """
        INSERT INTO copy_pair_decisions (file_copy_a_id, file_copy_b_id, revision_a_id, revision_b_id, source, score, method, score_version, outcome, signal, compared, decided_at)
        VALUES ('file_copy_a', 'file_copy_b', 'file_copy_revision_a', 'file_copy_revision_b', 'import_moment', 0.2, 'direct', $current, 'refused', 'vetoed_by_pixels', 1, '2026-01-01'),
               ('file_copy_a', 'file_copy_c', 'file_copy_revision_a', 'file_copy_revision_c', 'import_moment', 0.2, 'direct', 0, 'refused', 'vetoed_by_pixels', 1, '2026-01-01'),
               ('file_copy_b', 'file_copy_c', 'file_copy_revision_b', 'file_copy_revision_c', 'import_moment', NULL, NULL, NULL, 'refused', 'vetoed_by_pixels', 1, '2026-01-01');
        """,
        ("$current", SameShotScore.Version));

    library.Run(library.DuplicatesStage(), a, b, c);

    Require(Count(library, CopySweep.PixelTestsCounter) == 2, $"Only the refusals of an older score version, or without one, are tested again; got {Count(library, CopySweep.PixelTestsCounter)}.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_c';") == "minnex_item_a", "The pair scored by an older version joins by its pixels.");
    Require(
        library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_b"
            && library.Scalar<double>("SELECT score FROM copy_pair_decisions WHERE file_copy_a_id = 'file_copy_a' AND file_copy_b_id = 'file_copy_b';") == 0.2,
        "The refusal at the current score version keeps its score and its file apart.");
  }

  private static void TheCopyRulesVersionComparesNearLookAlikesOfOtherDays()
  {
    using var library = new CopyStageTestLibrary();
    var a = library.AddFile("a", "2015/a.jpg", CopyStageTestLibrary.Capture(time: "2015-01-01T10:00:00"));
    var b = library.AddFile("b", "2016/b.jpg", CopyStageTestLibrary.Capture(time: "2016-06-01T10:00:00"));
    using (var first = CopyStageTestLibrary.Scene(1024, 768, seed: 10))
    using (var second = CopyStageTestLibrary.Scene(1024, 768, seed: 11))
    {
      library.SetTier("a", first);
      library.SetTier("b", second);
    }

    library.Run(library.DuplicatesStage(), a, b);
    // The look-alikes were found after the sweep, as the image model reads photos later; older rules never compared them.
    library.SetSimilar("minnex_item_a", null, ("minnex_item_b", 0.96f));
    library.SetSimilar("minnex_item_b", null, ("minnex_item_a", 0.96f));
    library.Derivations.Take(_ => false);

    CopyRules.RequestStale(library.DatabasePath, library.Derivations);
    Require(
        library.Rows("SELECT file_copy_id FROM copy_file_facts WHERE swept_revision_id IS NULL ORDER BY 1;").SequenceEqual(new[] { "file_copy_a", "file_copy_b" }),
        "The canonical copies with a near look-alike of another day that no sweep compared are swept again.");
    var asked = library.Derivations.Take(_ => false).Single();
    library.Run(library.DuplicatesStage(), asked.MinnexItemIds.Select(library.ItemFor).ToArray());
    Require(
        library.Scalar<string>("SELECT source || '|' || signal FROM copy_pair_decisions WHERE file_copy_a_id = 'file_copy_a' AND file_copy_b_id = 'file_copy_b';") == "look_alike|vetoed_by_pixels",
        "The pair is compared as look-alikes, and its pixels decide.");
  }

  private static void NotTheSamePhotoKeepsAFileOutEvenWithTheSameBytes()
  {
    using var library = new CopyStageTestLibrary();
    var hash = new string('b', 64);
    var a = library.AddFile("a", "a.jpg", CopyStageTestLibrary.Capture(), contentHash: hash, dhash: 5);
    var b = library.AddFile("b", "b.jpg", CopyStageTestLibrary.Capture(), contentHash: hash, dhash: 5);
    library.Run(library.DuplicatesStage(), a, b);
    library.Command("splitFileCopy", new { fileCopyId = "file_copy_b" }, "minnex_item_a");
    var splitOff = library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';");

    var c = library.AddFile("c", "c.jpg", CopyStageTestLibrary.Capture(), contentHash: hash, dhash: 5);
    library.Run(library.DuplicatesStage(), c);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_c';") == "minnex_item_a", "A new identical file joins the minnex item it is not kept from.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == splitOff, "The file the user split off stays apart, directly or through the new file.");
    Require(Decision(library, "b", "c") == "refused|user_split|0", "The new file's pair with the split file is refused by the user's decision.");
  }

  private static void ALivePhotoIsOneMinnexItemWithItsClip()
  {
    using var library = new CopyStageTestLibrary();
    var still = library.AddFile("a", "IMG_0412.HEIC", CopyStageTestLibrary.Capture(time: "2022-08-01T12:00:00", subsecond: "512", format: "heic", contentId: "LIVE-1"));
    var clip = library.AddFile(
        "b",
        "IMG_0412.MOV",
        CopyStageTestLibrary.Capture(time: "2022-08-01T11:59:58", format: "mov", kind: CaptureProfiles.VideoKind, width: 1440, height: 1080, contentId: "LIVE-1"));
    var other = library.AddFile("c", "IMG_0413.HEIC", CopyStageTestLibrary.Capture(time: "2022-08-01T12:00:05", format: "heic", contentId: "LIVE-2"));

    library.Run(library.DuplicatesStage(), still, clip, other);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The clip joins its still by the content identifier.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_c';") == "minnex_item_c", "A photo with another content identifier stays apart.");
    Require(
        library.Scalar<string>("SELECT group_concat(id || '=' || capture_role, ',') FROM (SELECT id, capture_role FROM file_copies WHERE minnex_item_id = 'minnex_item_a' ORDER BY id);")
            == "file_copy_a=still,file_copy_b=motion_clip",
        "The still and the clip play their roles.");
    Require(Decision(library, "a", "b") == "joined|live_photo|0", "The pair is decided by its capture data, never by pixels.");

    library.Run(library.FuseStage(), still);
    Require(
        library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_a"
            && library.Scalar<long>("SELECT shown_file_count FROM effective_values WHERE minnex_item_id = 'minnex_item_a';") == 1,
        "The still shows the Live Photo, and the clip does not count in the tile's count.");
  }

  private static void ARawIsOneMinnexItemWithItsProcessedStill()
  {
    using var library = new CopyStageTestLibrary();
    using var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 21);
    using var nextScene = CopyStageTestLibrary.Scene(1024, 768, seed: 22);
    var raw = library.AddFile("a", "DSC_0001.NEF", CopyStageTestLibrary.Capture(time: "2018-05-06T07:08:09", subsecond: "25", format: "nef", kind: CaptureProfiles.RawKind, model: "NIKON D750", counters: new FrameCounters(null, null, "4350")));
    var jpeg = library.AddFile("b", "DSC_0001.JPG", CopyStageTestLibrary.Capture(time: "2018-05-06T07:08:09", subsecond: "25", model: "NIKON D750", counters: new FrameCounters(null, null, "4350")));
    var next = library.AddFile("c", "DSC_0002.JPG", CopyStageTestLibrary.Capture(time: "2018-05-06T07:08:09", subsecond: "75", model: "NIKON D750", counters: new FrameCounters(null, null, "4351")));
    library.SetTier("a", scene);
    library.SetTier("b", scene);
    library.SetTier("c", nextScene);

    library.Run(library.DuplicatesStage(), raw, jpeg, next);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The processed still joins its RAW when capture evidence and previews match.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_c';") == "minnex_item_c", "The next frame's JPEG stays apart.");
    Require(
        library.Scalar<string>("SELECT group_concat(id || '=' || capture_role, ',') FROM (SELECT id, capture_role FROM file_copies WHERE minnex_item_id = 'minnex_item_a' ORDER BY id);")
            == "file_copy_a=raw_source,file_copy_b=processed_still",
        "The RAW is the RAW source and the JPEG the processed still.");
    Require(Decision(library, "a", "b") == "joined|raw_pair|0", "The pair is decided as a RAW+JPEG capture pair.");
    library.Run(library.FuseStage(), raw);
    Require(
        library.Scalar<string>("SELECT m.canonical_file_copy_id || '|' || e.preservation_file_copy_id FROM minnex_items AS m JOIN effective_values AS e ON e.minnex_item_id = m.id WHERE m.id = 'minnex_item_a';")
            == "file_copy_b|file_copy_a",
        "The processed still shows the photo; the RAW is its richest source.");
  }

  private static void ARawAndProcessedStillPairByMatchingStemWithinOneSecondWhenPreviewsMatch()
  {
    using var library = new CopyStageTestLibrary();
    using var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 30);
    var raw = library.AddFile("a", "Camera/DSC_0100.ARW", CopyStageTestLibrary.Capture(time: "2022-07-10T09:15:00", format: "arw", kind: CaptureProfiles.RawKind, model: "ILCE-7S"));
    var jpeg = library.AddFile("b", "Exports/dsc_0100.jpg", CopyStageTestLibrary.Capture(time: "2022-07-10T09:15:01", model: "ILCE-7S"));
    library.SetTier("a", scene);
    library.SetTier("b", scene);

    // Import RAW first, then JPEG in a second sweep so ±1s database partner discovery is exercised end-to-end.
    library.Run(library.DuplicatesStage(), raw);
    library.Run(library.DuplicatesStage(), jpeg);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "Same-stem RAW+JPEG within 1 second joins when previews visually match.");
    Require(
        library.Scalar<string>("SELECT group_concat(id || '=' || capture_role, ',') FROM (SELECT id, capture_role FROM file_copies WHERE minnex_item_id = 'minnex_item_a' ORDER BY id);")
            == "file_copy_a=raw_source,file_copy_b=processed_still",
        "The matching-stem pair receives raw_source and processed_still roles.");
    Require(Decision(library, "a", "b") == "joined|raw_pair|0", "The pair is recorded as a raw_pair.");
  }

  private static void UnrelatedRawAndJpegWithCollidingNameAndTimestampNeverPair()
  {
    using var library = new CopyStageTestLibrary();
    using var rawPreview = CopyStageTestLibrary.Scene(1024, 768, seed: 31);
    using var unrelatedPhoto = CopyStageTestLibrary.Scene(1024, 768, seed: 32);
    var raw = library.AddFile("a", "DCIM/DSC_0001.NEF", CopyStageTestLibrary.Capture(time: "2018-05-06T07:08:09", subsecond: "25", format: "nef", kind: CaptureProfiles.RawKind, model: "NIKON D750", counters: new FrameCounters(null, null, "4350")));
    var unrelated = library.AddFile("b", "DCIM/DSC_0001.JPG", CopyStageTestLibrary.Capture(time: "2018-05-06T07:08:09", subsecond: "25", model: "NIKON D750", counters: new FrameCounters(null, null, "4350")));
    library.SetTier("a", rawPreview);
    library.SetTier("b", unrelatedPhoto);

    library.Run(library.DuplicatesStage(), raw, unrelated);

    Require(library.Scalar<long>("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 2, "Unrelated shots with colliding name, camera, and timestamp stay two separate minnex items.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_b", "The unrelated JPEG is not merged into the RAW's item.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copies WHERE capture_role IS NOT NULL;") == 0, "Neither file receives a RAW+JPEG capture role.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM copy_pair_decisions WHERE signal = 'raw_pair';") == 0, "No raw_pair decision is recorded when previews do not visually match.");
  }

  private static void ARawWithoutPreviewNeverPairsWithACollidingJpeg()
  {
    using var library = new CopyStageTestLibrary();
    using var jpegPicture = CopyStageTestLibrary.Scene(1024, 768, seed: 33);
    var raw = library.AddFile("a", "DCIM/DSC_0001.NEF", CopyStageTestLibrary.Capture(time: "2018-05-06T07:08:09", subsecond: "25", format: "nef", kind: CaptureProfiles.RawKind, model: "NIKON D750", counters: new FrameCounters(null, null, "4350")));
    var jpeg = library.AddFile("b", "DCIM/DSC_0001.JPG", CopyStageTestLibrary.Capture(time: "2018-05-06T07:08:09", subsecond: "25", model: "NIKON D750", counters: new FrameCounters(null, null, "4350")));
    // Intentionally leave the RAW without a large-tier preview to verify fail-closed behavior.
    library.SetTier("b", jpegPicture);

    library.Run(library.DuplicatesStage(), raw, jpeg);

    Require(library.Scalar<long>("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 2, "A RAW without an available preview never coerces into a RAW+JPEG pair.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copies WHERE capture_role IS NOT NULL;") == 0, "No capture role is assigned without visual verification.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM copy_pair_decisions WHERE signal = 'raw_pair';") == 0, "No raw_pair decision is written when visual similarity cannot be verified.");
  }

  /// <summary>
  /// A file in a Picasa <c>.picasaoriginals</c> folder and the file with its name in the folder above are one photo by
  /// their statements, though no rule of copy detection pairs them and the pixel test refused the pair or the edited
  /// version against an exact copy of the original; the user's "not the same photo" keeps them apart.
  /// </summary>
  private static void APicasaOriginalAndItsEditedVersionAreOnePhoto()
  {
    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", "Album/.picasaoriginals/P1010227.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
      var edited = library.AddFile("b", "Album/P1010227.jpg", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));

      library.Run(library.DuplicatesStage(), original, edited);

      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The edited version joins its original.");
      Require(library.Scalar<string>("SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = 'minnex_item_b';") == "minnex_item_a", "The minnex item of the edited version is an alias of the original's.");
      Require(Decision(library, "a", "b") == "joined|edited_version|0", $"The pair is joined by its statement, not compared: {Decision(library, "a", "b")}.");
      Require(
          library.Scalar<string>("SELECT source FROM copy_pair_decisions WHERE file_copy_a_id = 'file_copy_a' AND file_copy_b_id = 'file_copy_b';") == "explicit_metadata",
          "The decision names explicit metadata as its source.");
      Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copies WHERE capture_role IS NOT NULL;") == 0, "Neither file gets a capture role.");
      Require(Count(library, CopySweep.PairsCounter) == 1, $"The sweep counts one pair; got {Count(library, CopySweep.PairsCounter)}.");

      // "Not the same photo" keeps the two apart through a sweep that reads them again; both statements stay.
      library.Command("splitFileCopy", new { fileCopyId = "file_copy_b" }, "minnex_item_a");
      var splitItem = library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';")!;
      Require(splitItem != "minnex_item_a", "The split takes the edited version out.");
      library.Execute("UPDATE copy_file_facts SET swept_revision_id = NULL;");
      library.Run(library.DuplicatesStage(), library.ItemFor("minnex_item_a"), library.ItemFor(splitItem));
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == splitItem, "The split file stays in the minnex item the split made.");
      Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copy_pair_decisions WHERE decision = 'not_same_photo';") == 1, "One \"not the same photo\" is stored.");
      Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copy_version_statements;") == 2, "Both statements stay stored.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      var hash = new string('7', 64);
      var original = library.AddFile("a", "Album/.picasaoriginals/P1010227.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"), contentHash: hash);
      var edited = library.AddFile("b", "Album/P1010227.jpg", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
      var backup = library.AddFile("c", "Backup/P1010227.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"), contentHash: hash);
      library.Execute(
          """
          INSERT INTO copy_pair_decisions (file_copy_a_id, file_copy_b_id, revision_a_id, revision_b_id, source, score, method, score_version, outcome, signal, compared, decided_at)
          VALUES ('file_copy_a', 'file_copy_b', 'file_copy_revision_a', 'file_copy_revision_b', 'import_moment', 0.2, 'direct', $current, 'refused', 'vetoed_by_pixels', 1, '2026-01-01'),
                 ('file_copy_b', 'file_copy_c', 'file_copy_revision_b', 'file_copy_revision_c', 'import_moment', 0.2, 'direct', $current, 'refused', 'vetoed_by_pixels', 1, '2026-01-01');
          """,
          ("$current", SameShotScore.Version));

      library.Run(library.DuplicatesStage(), original, edited, backup);

      Require(
          library.Scalar<long>("SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = 'minnex_item_a' AND id IN ('file_copy_a', 'file_copy_b', 'file_copy_c');") == 3,
          "The original, its exact copy and the edited version are one photo, though the pixel test refused the edited version.");
      Require(Decision(library, "a", "b") == "joined|edited_version|0", $"The refusal of the pair is replaced by its statement: {Decision(library, "a", "b")}.");
      Require(Decision(library, "b", "c") == "refused|vetoed_by_pixels|1", $"The refusal against the exact copy stays: {Decision(library, "b", "c")}.");
      Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = 'file_copy_c';") == 0, "The exact copy elsewhere has no statement.");
    }
  }

  private static void AnOsxphotosOriginalAndItsEditedFileAreOnePhoto()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Export/wedding.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
    var edited = library.AddFile("b", "Export/wedding_edited.jpeg", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
    library.Execute(
        """
        INSERT INTO apple_photos_records (revision_id, apple_uuid, original_filename, hidden, burst_id, burst_picked, burst_default_pick, favorite, record)
        VALUES ('file_copy_revision_a', 'E9BC5C36-7CD1-40A1-A72B-8B8FAC227D51', 'wedding.jpg', 0, NULL, 0, 0, 0, '{"schema":"osxphotos-runner/full-sidecar/v1","uuid":"E9BC5C36-7CD1-40A1-A72B-8B8FAC227D51","exported_variant":"original"}'),
               ('file_copy_revision_b', 'E9BC5C36-7CD1-40A1-A72B-8B8FAC227D51', 'wedding.jpg', 0, NULL, 0, 0, 0, '{"schema":"osxphotos-runner/full-sidecar/v1","uuid":"E9BC5C36-7CD1-40A1-A72B-8B8FAC227D51","exported_variant":"edited"}');
        """);

    library.Run(library.DuplicatesStage(), original, edited);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The osxphotos edited version joins its original.");
    Require(Decision(library, "a", "b") == "joined|edited_version|0", $"The pair is joined by its statement without pixel comparison: {Decision(library, "a", "b")}.");
    Require(
        library.Scalar<string>("SELECT source FROM copy_pair_decisions WHERE file_copy_a_id = 'file_copy_a' AND file_copy_b_id = 'file_copy_b';") == "explicit_metadata",
        "The decision names explicit_metadata as its source.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copies WHERE capture_role IS NOT NULL;") == 0, "Neither file gets a capture role.");
  }

  private static void AnAppleEditedFileAndItsOriginalAreOnePhoto()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "DCIM/IMG_1234.JPG", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
    var edited = library.AddFile("b", "DCIM/IMG_E1234.JPG", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
    library.Execute("INSERT INTO companion_file_stamps (file_copy_id, stamp) VALUES ('file_copy_b', 'aae=512:987654321');");
    library.Execute(
        """
        INSERT INTO copy_pair_decisions (file_copy_a_id, file_copy_b_id, revision_a_id, revision_b_id, source, score, method, score_version, outcome, signal, compared, decided_at)
        VALUES ('file_copy_a', 'file_copy_b', 'file_copy_revision_a', 'file_copy_revision_b', 'import_moment', 0.2, 'direct', $current, 'refused', 'vetoed_by_pixels', 1, '2026-01-01');
        """,
        ("$current", SameShotScore.Version));

    library.Run(library.DuplicatesStage(), original, edited);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The Apple edited file joins its original even after a pixel refusal.");
    Require(Decision(library, "a", "b") == "joined|edited_version|0", $"The pixel refusal is replaced by the statement join: {Decision(library, "a", "b")}.");
    Require(
        library.Scalar<string>("SELECT source FROM copy_pair_decisions WHERE file_copy_a_id = 'file_copy_a' AND file_copy_b_id = 'file_copy_b';") == "explicit_metadata",
        "The decision names explicit_metadata as its source.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copies WHERE capture_role IS NOT NULL;") == 0, "Neither file gets a capture role.");
  }

  private static void ASplitAppleEditStaysApart()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "DCIM/IMG_1234.JPG", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
    var edited = library.AddFile("b", "DCIM/IMG_E1234.JPG", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
    library.Execute("INSERT INTO companion_file_stamps (file_copy_id, stamp) VALUES ('file_copy_b', 'aae=512:987654321');");
    library.Run(library.DuplicatesStage(), original, edited);
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The pair starts joined.");

    library.Command("splitFileCopy", new { fileCopyId = "file_copy_b" }, "minnex_item_a");
    var splitItem = library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';")!;
    Require(splitItem != "minnex_item_a", "The split moves the edited file out.");

    library.Execute("UPDATE copy_file_facts SET swept_revision_id = NULL;");
    library.Run(library.DuplicatesStage(), library.ItemFor("minnex_item_a"), library.ItemFor(splitItem));
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == splitItem, "The split Apple edited file stays apart after a re-sweep.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copy_version_statements WHERE source = 'apple_edited';") == 2, "Both apple_edited statements stay stored after the split.");
  }

  private static void ATakeoutEditAndItsOriginalAreOnePhoto()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Takeout/000000540502.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
    var edited = library.AddFile("b", "Takeout/000000540502-edited.jpg", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
    library.Execute("INSERT INTO file_derivation_facts (revision_id, fact, value, source) VALUES ('file_copy_revision_b', 'takeout_json', '000000540502.jpg.supplemental-metadata.json', 'takeout_json');");

    library.Run(library.DuplicatesStage(), original, edited);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The Takeout edited version joins its original.");
    Require(Decision(library, "a", "b") == "joined|edited_version|0", $"The Takeout pair is joined without pixel comparison: {Decision(library, "a", "b")}.");
    Require(
        library.Scalar<string>("SELECT source FROM copy_pair_decisions WHERE file_copy_a_id = 'file_copy_a' AND file_copy_b_id = 'file_copy_b';") == "explicit_metadata",
        "The Takeout decision names explicit_metadata as its source.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copies WHERE capture_role IS NOT NULL;") == 0, "Neither file gets a capture role.");
  }

  private static void ADerivedFileAndItsOriginalAreOnePhoto()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Originals/photoshop-original.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
    var derived = library.AddFile("b", "Exports/photoshop-derived.jpg", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
    library.Execute("""
        INSERT INTO file_derivation_facts (revision_id, fact, value, source) VALUES
            ('file_copy_revision_a', 'document_id', 'xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4', 'file'),
            ('file_copy_revision_a', 'instance_id', 'xmp.iid:1f9c2a44-5b8e-4d21-8c30-7e4a9b1023d1', 'file'),
            ('file_copy_revision_b', 'original_document_id', 'xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4', 'file'),
            ('file_copy_revision_b', 'derived_from_document_id', 'xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4', 'file'),
            ('file_copy_revision_b', 'derived_from_instance_id', 'xmp.iid:1f9c2a44-5b8e-4d21-8c30-7e4a9b1023d1', 'file');
        """);

    library.Run(library.DuplicatesStage(), original, derived);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The XMP derived file joins its original across folders.");
    Require(Decision(library, "a", "b") == "joined|edited_version|0", $"The XMP pair is joined without pixel comparison: {Decision(library, "a", "b")}.");
    Require(
        library.Scalar<string>("SELECT source FROM copy_pair_decisions WHERE file_copy_a_id = 'file_copy_a' AND file_copy_b_id = 'file_copy_b';") == "explicit_metadata",
        "The XMP decision names explicit_metadata as its source.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copies WHERE capture_role IS NOT NULL;") == 0, "Neither file gets a capture role.");
  }

  private static void ASplitDerivedFileStaysApart()
  {
    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", "Originals/photoshop-original.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
      var derived = library.AddFile("b", "Exports/photoshop-derived.jpg", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
      library.Execute("""
          INSERT INTO file_derivation_facts (revision_id, fact, value, source) VALUES
              ('file_copy_revision_a', 'document_id', 'xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4', 'file'),
              ('file_copy_revision_a', 'instance_id', 'xmp.iid:1f9c2a44-5b8e-4d21-8c30-7e4a9b1023d1', 'file'),
              ('file_copy_revision_b', 'original_document_id', 'xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4', 'file'),
              ('file_copy_revision_b', 'derived_from_document_id', 'xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4', 'file'),
              ('file_copy_revision_b', 'derived_from_instance_id', 'xmp.iid:1f9c2a44-5b8e-4d21-8c30-7e4a9b1023d1', 'file');
          """);
      library.Run(library.DuplicatesStage(), original, derived);
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The XMP pair starts joined.");

      library.Command("splitFileCopy", new { fileCopyId = "file_copy_b" }, "minnex_item_a");
      var splitItem = library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';")!;
      Require(splitItem != "minnex_item_a", "The split moves the derived file out.");

      library.Execute("UPDATE copy_file_facts SET swept_revision_id = NULL;");
      library.Run(library.DuplicatesStage(), library.ItemFor("minnex_item_a"), library.ItemFor(splitItem));
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == splitItem, "The split XMP derived file stays apart after a re-sweep.");
      Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copy_version_statements WHERE source = 'xmp';") == 2, "Both xmp statements stay stored after the split.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", "Takeout/000000540502.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
      var edited = library.AddFile("b", "Takeout/000000540502-edited.jpg", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
      library.Execute("INSERT INTO file_derivation_facts (revision_id, fact, value, source) VALUES ('file_copy_revision_b', 'takeout_json', '000000540502.jpg.supplemental-metadata.json', 'takeout_json');");
      library.Run(library.DuplicatesStage(), original, edited);

      library.Command("splitFileCopy", new { fileCopyId = "file_copy_b" }, "minnex_item_a");
      var splitItem = library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';")!;
      library.Execute("UPDATE copy_file_facts SET swept_revision_id = NULL;");
      library.Run(library.DuplicatesStage(), library.ItemFor("minnex_item_a"), library.ItemFor(splitItem));
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == splitItem, "The split Takeout edited file stays apart after a re-sweep.");
      Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copy_version_statements WHERE source = 'google_takeout';") == 2, "Both google_takeout statements stay stored after the split.");
    }
  }

  private static void ATurnedCopyIsFoundThroughItsTurnedDhash()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 5);
    var original = library.AddFile("a", "a.jpg", CopyStageTestLibrary.Capture(time: "2017-03-04T05:06:07"));
    var turned = library.AddFile("b", "turned/b.jpg", CopyStageTestLibrary.Capture(time: null, origin: CaptureOrigins.None, make: null, model: null, width: 768, height: 1024));
    library.SetTier("a", scene);
    using (var rotated = scene.Rot90())
    {
      library.SetTier("b", rotated);
    }

    library.Run(library.DuplicatesStage(), original, turned);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "A copy turned a quarter joins its original.");
    Require(library.Scalar<string>("SELECT source || '|' || signal FROM copy_pair_decisions;") == "dhash_index|pixels", "The turned copy was found by its turned dHash and joined by its pixels.");
  }

  private static void ALaterSweepTakesOnlyNewFileCopiesAgainstTheLibrary()
  {
    using var library = new CopyStageTestLibrary();
    var hash = new string('c', 64);
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 6);
    var a = library.AddFile("a", "a.jpg", CopyStageTestLibrary.Capture(time: "2016-02-03T04:05:06"), contentHash: hash);
    var b = library.AddFile("b", "b.jpg", CopyStageTestLibrary.Capture(time: "2016-02-03T04:05:06"), contentHash: hash);
    library.SetTier("a", scene);
    library.SetTier("b", scene);
    library.Run(library.DuplicatesStage(), a, b);
    Require(Count(library, CopySweep.SweptCounter) == 2, "The first sweep takes both files.");

    var later = library.AddFile("c", "later/c.jpg", CopyStageTestLibrary.Capture(time: "2016-02-03T04:05:06", width: 1000, height: 750));
    using (var edit = scene.Linear(new[] { 1.1 }, new[] { 5.0 }).Cast(NetVips.Enums.BandFormat.Uchar))
    {
      library.SetTier("c", edit);
    }

    library.Run(library.DuplicatesStage(), later);
    Require(Count(library, CopySweep.SweptCounter) == 3, "The later sweep takes only the new file.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_c';") == "minnex_item_a", "The new file joins the minnex item of its copies in the library.");
    Require(library.Scalar<long>("SELECT file_copy_count FROM minnex_items WHERE id = 'minnex_item_a';") == 3, "The minnex item holds three file copies.");

    library.Run(library.DuplicatesStage(), library.ItemFor("minnex_item_a"));
    Require(Count(library, CopySweep.SweptCounter) == 3, "A work item of a minnex item whose file copies were swept at their revisions sweeps nothing.");
  }

  private static void ASplitBeforeTheCommitReleasesTheSweep()
  {
    using var library = new CopyStageTestLibrary();
    var hash = new string('d', 64);
    var a = library.AddFile("a", "a.jpg", CopyStageTestLibrary.Capture(), contentHash: hash);
    var b = library.AddFile("b", "b.jpg", CopyStageTestLibrary.Capture(), contentHash: hash);
    var c = library.AddFile("c", "c.jpg", CopyStageTestLibrary.Capture(), contentHash: hash);
    library.MinnexItems.Merge("minnex_item_a", "minnex_item_b", "test");
    var stage = library.DuplicatesStage();
    var context = new StageLaneContext(library.DatabasePath, CopyStageTestLibrary.JobId, LibraryTestRecords.SubtaskId(CopyStageTestLibrary.JobId, stage.StageId.Value), stage.StageId, PipelineExecutionClass.ConvergenceSweep, System.Text.Json.JsonDocument.Parse("{}").RootElement, 0, (_, _) => { });
    using var lane = stage.OpenLane(context);
    var commit = lane.ExecuteBatch(new[] { c }, CancellationToken.None);

    library.Command("splitFileCopy", new { fileCopyId = "file_copy_b" }, "minnex_item_a");
    using var connection = library.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var results = commit(command);
    transaction.Commit();

    Require(results.Count == 0, "A sweep whose file copies moved before its commit writes nothing and runs again.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_c';") == "minnex_item_c", "Nothing was merged.");
    library.Run(stage, c);
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_c';") == "minnex_item_a", "The next run joins the new file where the user's decision allows.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") != "minnex_item_a", "The split file stays apart.");
  }

  private static string? Decision(CopyStageTestLibrary library, string first, string second)
  {
    var (a, b) = string.CompareOrdinal(first, second) < 0 ? (first, second) : (second, first);
    return library.Scalar<string>(
        "SELECT outcome || '|' || signal || '|' || compared FROM copy_pair_decisions WHERE file_copy_a_id = $a AND file_copy_b_id = $b;",
        ("$a", $"file_copy_{a}"),
        ("$b", $"file_copy_{b}"));
  }

  private static long Count(CopyStageTestLibrary library, string counter) =>
      library.Scalar<long?>("SELECT SUM(total) FROM subtask_counts WHERE counter = $counter;", ("$counter", counter)) ?? 0;

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
