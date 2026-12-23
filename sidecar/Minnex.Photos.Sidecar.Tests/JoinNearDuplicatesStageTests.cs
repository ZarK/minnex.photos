using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Join Near-Duplicates over real library records and real large tiers: a file made smaller, saved again or turned
/// joins the photo it is the same as, before its pixels are read for itself, and the copy sweep still sees it; the
/// richer file becomes the one shown unless the user chose one, and the JPEG of a RAW pair whichever arrives first; a
/// file only as rich as the one shown takes its place only when it is the original that file was saved again from; a
/// file whose photo shows another file by the time it is decided is a copy, so the picture steps read each photo once;
/// the vetoes keep
/// the frames of a burst apart; a file that would bring two photos together, whose photos changed since its check, that
/// the scan did not find new, whose minnex item the user changed, that the user said is not the photo or that is the
/// same as a deleted photo does not join; a new file still waiting for its own decision is no photo another file joins
/// as the library's, so files of one picture end as one photo whatever order and claims they are decided in; no file is
/// decided before the dHash index holds the library; and a file waits out of sight while an import still has its
/// decision to make.
/// </summary>
internal static class JoinNearDuplicatesStageTests
{
  public static void Run()
  {
    ASmallerFileJoinsThePhotoItIsTheSameAs();
    TheRicherFileArrivingSecondBecomesTheFileThePhotoShows();
    NearDuplicateJoinScoresWithLibraryWeights();
    AFileTheUserChoseStaysShown();
    ARawPairShowsItsJpegWhicheverFileArrivesFirst();
    RawPairJoinComputesRolesOutsideWriteTransaction();
    AFileSavedAgainAtALowerQualityIsACopyThoughItWasWrittenFirst();
    AFileWhosePhotoShowsAnotherFileByItsDecisionIsACopy();
    TwoNewCopiesOfALibraryPhotoBothJoinIt();
    AnOriginalAndTwoCopiesOfItInOneImportEndAsOnePhotoReadOnce();
    AFileIsNotShownWhileARicherFileOfItsPictureWaitsForItsDecision();
    ATurnedFileJoinsThroughItsTurnedDhash();
    FramesOfABurstStayPhotosOfTheirOwn();
    AFileThatWouldBringTwoPhotosTogetherStaysAPhotoOfItsOwn();
    AFileWhosePhotoChangedSinceItsCheckRunsAgain();
    AFileTheScanDidNotFindNewIsNotChecked();
    AMinnexItemTheUserChangedIsNotJoined();
    AFileTheUserSaidIsNotThePhotoStaysApart();
    ANearDuplicateOfADeletedPhotoStaysOut();
    NoFileIsDecidedBeforeTheIndexHoldsTheLibrary();
    AFileWaitsOutOfSightUntilItsDecision();
    AFileWaitsForCopyCheckAndPublishesOnCompletion();
    Console.WriteLine("Join near-duplicates stage tests passed.");
  }

  private static FileCopyCapture Camera() => CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", subsecond: "34", exposure: new CaptureExposure(2.8, 0.01, 100));

  private static FileCopyCapture Chat() =>
      CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", width: 512, height: 384, origin: CaptureOrigins.Social, make: null, model: null, momentFromTime: false);

  private static void ASmallerFileJoinsThePhotoItIsTheSameAs()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 1);
    library.AddFile("a", "DCIM/IMG_0001.JPG", Camera());
    var chat = library.AddFile("b", "Chat/IMG-20200603-WA0001.jpg", Chat());
    library.SetTier("a", scene);
    using (var smaller = scene.Resize(0.5))
    {
      library.SetTier("b", smaller);
    }

    var result = library.Run(library.NearStage(), chat).Single().Result;

    Require(result.Success && result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Copy && result.MinnexItemId == "minnex_item_a", "The smaller file is a copy of the photo, and its work goes on with the photo.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The smaller file joins the photo as one of its file copies.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = 'minnex_item_b';") == "minnex_item_a", "The minnex item the scan made for it is an alias of the photo.");
    Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_a", "The photo keeps showing its larger file.");
    var decision = Decision(library, "a", "b");
    Require(decision is not null && decision.StartsWith("joined|pixels|1", StringComparison.Ordinal), $"The pair is joined by its pixels; got {decision}.");
    Require(Count(library, JoinNearDuplicatesStageExecutor.JoinedCounter) == 1 && Count(library, JoinNearDuplicatesStageExecutor.ShownCounter) == 0, "One file joined, none shown.");
    Require(library.Changes.Changes.Single().MinnexItemIds.OrderBy(id => id).SequenceEqual(new[] { "minnex_item_a", "minnex_item_b" }), "The join is published with the retired id.");
    Require(library.Scalar<string>("SELECT swept_revision_id FROM copy_file_facts WHERE file_copy_id = 'file_copy_b';") is null, "The check leaves the file to the copy sweep.");

    library.Run(library.DuplicatesStage(), chat);
    Require(library.Scalar<string>("SELECT swept_revision_id FROM copy_file_facts WHERE file_copy_id = 'file_copy_b';") == "file_copy_revision_b", "The copy sweep still sweeps the file.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = 'minnex_item_a';") == 2, "The copy sweep leaves the photo whole.");
  }

  private static void TheRicherFileArrivingSecondBecomesTheFileThePhotoShows()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 2);
    library.AddFile("a", "Chat/IMG-20200603-WA0001.jpg", Chat());
    var original = library.AddFile("b", "DCIM/IMG_0001.JPG", Camera());
    using (var smaller = scene.Resize(0.5))
    {
      library.SetTier("a", smaller);
    }

    library.SetTier("b", scene);

    var result = library.Run(library.NearStage(), original).Single().Result;

    Require(result.Success && result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Shown && result.MinnexItemId == "minnex_item_a", "The richer file joins the photo and is the file it shows, so its picture steps run for the photo.");
    Require(library.Scalar<string>("SELECT canonical_file_copy_id || '|' || shown_revision_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_b|file_copy_revision_b", "The photo shows the richer file now.");
    Require(Count(library, JoinNearDuplicatesStageExecutor.ShownCounter) == 1, "One joined file is shown.");
  }

  private static void NearDuplicateJoinScoresWithLibraryWeights()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 24);
    library.AddFile("a", "backup/IMG_0001.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", width: 1024, height: 768));
    var smaller = library.AddFile("b", "photos/IMG_0001.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", width: 512, height: 384));
    library.Execute("UPDATE file_copies SET size = CASE id WHEN 'file_copy_a' THEN 400000 ELSE 100000 END WHERE id IN ('file_copy_a', 'file_copy_b');");
    library.SetTier("a", scene);
    using (var half = scene.Resize(0.5))
    {
      library.SetTier("b", half);
    }

    // With pixelWeight 0, the smaller copy in photos/ outscores the larger copy in backup/ via the source folder signal.
    library.Intent.Execute(IntentTestLibrary.Request("settings.set", new { key = IntentSettings.PixelWeight, value = 0 }, surface: "settings"));
    var result = library.Run(library.NearStage(), smaller).Single().Result;

    Require(
        result.Success && result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Shown && result.MinnexItemId == "minnex_item_a",
        $"Near-duplicate join should promote the copy favored by library weights; got {result.OutputFields?[CopyStageContracts.NearDuplicateDecisionField.Value]}.");
    Require(
        library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_b",
        "ShowRicherFile switches the canonical copy according to the configured library weights.");
  }

  private static void AFileTheUserChoseStaysShown()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 3);
    library.AddFile("a", "Chat/IMG-20200603-WA0001.jpg", Chat());
    var original = library.AddFile("b", "DCIM/IMG_0001.JPG", Camera());
    using (var smaller = scene.Resize(0.5))
    {
      library.SetTier("a", smaller);
    }

    library.SetTier("b", scene);
    library.Command("showFileCopy", new { fileCopyId = "file_copy_a" }, "minnex_item_a");

    var result = library.Run(library.NearStage(), original).Single().Result;

    Require(result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Copy, "The richer file joins as a copy the photo does not show.");
    Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_a", "The file the user chose stays shown.");
  }

  private static FileCopyCapture RawPair(string format, string kind) =>
      CopyStageTestLibrary.Capture(time: "2018-05-06T07:08:09", subsecond: "25", format: format, kind: kind, model: "NIKON D750", width: 1024, height: 768, counters: new FrameCounters(null, null, "4350"));

  /// <summary>
  /// The JPEG of a RAW+JPEG pair shows the photo whichever file arrives first: the early check reads the two as a pair by
  /// their capture data, as the copy sweep will. A RAW arriving after its JPEG joins as a copy and the JPEG stays shown
  /// through the copy sweep and the fusion, so nothing asks the photo's picture steps to read it again. A JPEG arriving
  /// after its RAW joins and shows the photo.
  /// </summary>
  private static void ARawPairShowsItsJpegWhicheverFileArrivesFirst()
  {
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 12);
    using (var library = new CopyStageTestLibrary())
    {
      library.AddFile("a", "DCIM/DSC_0001.JPG", RawPair("jpeg", CaptureProfiles.PhotoKind));
      var raw = library.AddFile("b", "DCIM/DSC_0001.NEF", RawPair("nef", CaptureProfiles.RawKind));
      library.SetTier("a", scene);
      library.SetTier("b", scene);

      var result = library.Run(library.NearStage(), raw).Single().Result;

      Require(result.Success && result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Copy && result.MinnexItemId == "minnex_item_a", $"The RAW joins its JPEG's photo as a copy; got {Describe(result)}.");
      Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_a", "The photo shows the JPEG after the join.");

      library.Run(library.DuplicatesStage(), raw);
      Require(
          library.Scalar<string>("SELECT group_concat(id || '=' || capture_role, ',') FROM (SELECT id, capture_role FROM file_copies WHERE minnex_item_id = 'minnex_item_a' ORDER BY id);")
              == "file_copy_a=processed_still,file_copy_b=raw_source",
          "The copy sweep pairs the two as the processed still and its RAW.");
      Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_a", "The photo shows the JPEG after the copy sweep.");
      library.Run(library.FuseStage(), raw);
      Require(library.Scalar<string>("SELECT canonical_file_copy_id || '|' || shown_revision_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_a|file_copy_revision_a", "Merging the photo's values keeps the JPEG shown: what the early check chose holds.");
      Require(library.Derivations.Take(_ => false).All(asked => asked.Derivation != EngineDerivationRequests.PixelProducts), "Nothing asks the photo's picture steps to run again.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      library.AddFile("a", "DCIM/DSC_0001.NEF", RawPair("nef", CaptureProfiles.RawKind));
      var jpeg = library.AddFile("b", "DCIM/DSC_0001.JPG", RawPair("jpeg", CaptureProfiles.PhotoKind));
      library.SetTier("a", scene);
      library.SetTier("b", scene);

      var result = library.Run(library.NearStage(), jpeg).Single().Result;

      Require(result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Shown && result.MinnexItemId == "minnex_item_a", $"A JPEG after its RAW joins the RAW's photo and shows it; got {Describe(result)}.");
      Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_b", "The photo shows the JPEG.");
    }
  }

  /// <summary>
  /// RAW pair roles are computed on the read lane before the SQLite write transaction: deleting the large tier files
  /// between check and commit still lets ShowRicherFile promote the JPEG over the RAW with zero image decoding inside
  /// the write transaction. When the tiers are already missing during the read lane, the visual check cannot match.
  /// </summary>
  private static void RawPairJoinComputesRolesOutsideWriteTransaction()
  {
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 29);

    using (var library = new CopyStageTestLibrary())
    {
      library.AddFile("a", "DCIM/DSC_0042.NEF", RawPair("nef", CaptureProfiles.RawKind));
      var jpeg = library.AddFile("b", "DCIM/DSC_0042.JPG", RawPair("jpeg", CaptureProfiles.PhotoKind));
      library.SetTier("a", scene);
      library.SetTier("b", scene);

      var stage = library.NearStage();
      var commit = Pending(library, stage, jpeg);

      var tierPaths = library.Rows("SELECT file_path FROM thumbnail_artifacts WHERE size_tier = 'large';");
      Require(tierPaths.Count == 2, $"Expected 2 large tiers on disk; got {tierPaths.Count}.");
      using (var connection = library.Open())
      {
        var folder = LibraryFiles.Folder(connection);
        foreach (var relativePath in tierPaths)
        {
          var fullPath = LibraryFiles.FullPath(folder, relativePath);
          File.Delete(fullPath);
          Require(!File.Exists(fullPath), $"Tier file '{fullPath}' must be deleted before commit.");
        }
      }

      var results = Commit(library, commit);
      var result = results.Single().Result;
      Require(result.Success && result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Shown && result.MinnexItemId == "minnex_item_a", $"Commit must promote the JPEG using precomputed RAW pair roles without decoding tiers; got {Describe(result)}.");
      Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_b", "ShowRicherFile promotes the JPEG over the RAW using precomputed roles.");
    }

    // Negative counterexample: tiers missing before the read lane cannot pass visual verification.
    using (var library = new CopyStageTestLibrary())
    {
      library.AddFile("a", "DCIM/DSC_0042.NEF", RawPair("nef", CaptureProfiles.RawKind));
      var jpeg = library.AddFile("b", "DCIM/DSC_0042.JPG", RawPair("jpeg", CaptureProfiles.PhotoKind));
      library.SetTier("a", scene);
      library.SetTier("b", scene);
      using (var connection = library.Open())
      {
        var folder = LibraryFiles.Folder(connection);
        foreach (var relativePath in library.Rows("SELECT file_path FROM thumbnail_artifacts WHERE size_tier = 'large';"))
        {
          File.Delete(LibraryFiles.FullPath(folder, relativePath));
        }
      }

      var result = library.Run(library.NearStage(), jpeg).Single().Result;
      Require(result.Success && result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Photo && result.MinnexItemId == "minnex_item_b", $"Without readable tiers on the read lane, the pair cannot join; got {Describe(result)}.");
    }
  }

  /// <summary>
  /// A file an app saved again at the same size and a lower quality never takes the place of the file its photo shows,
  /// though the app gave it the time the photo was taken and so wrote it first: it joins as a copy, and nothing asks the
  /// picture steps to read the photo again. The original a shown file was saved again from, as large, less compressed and
  /// written before it, shows the photo when it joins.
  /// </summary>
  private static void AFileSavedAgainAtALowerQualityIsACopyThoughItWasWrittenFirst()
  {
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 25);
    FileCopyCapture Saved() => CopyStageTestLibrary.Capture(width: 1024, height: 768, origin: CaptureOrigins.Social, make: null, model: null);
    using (var library = new CopyStageTestLibrary())
    {
      library.AddFile("a", "Instagram/IMG_7196.JPG", Saved());
      var export = library.AddFile("b", "Instagram/2015-07-15_21.53.18.jpg", Saved());
      library.Execute("UPDATE file_copies SET size = CASE id WHEN 'file_copy_a' THEN 1340000 ELSE 890000 END, modified_time = CASE id WHEN 'file_copy_a' THEN 72000000000 ELSE 1000 END;");
      library.SetTier("a", scene);
      library.SetTier("b", scene);

      var result = library.Run(library.NearStage(), export).Single().Result;

      Require(result.Success && result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Copy && result.MinnexItemId == "minnex_item_a", $"The file saved again at a lower quality is a copy of the photo; got {Describe(result)}.");
      Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_a", "The photo keeps showing its original.");
      Require(Count(library, JoinNearDuplicatesStageExecutor.ShownCounter) == 0, "No joined file is shown.");
      library.Run(library.FuseStage(), export);
      Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_a", "Merging the photo's values keeps its original shown.");
      Require(library.Derivations.Take(_ => false).All(asked => asked.Derivation != EngineDerivationRequests.PixelProducts), "Nothing asks the photo's picture steps to run again.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      library.AddFile("a", "Shared/IMG_0012_sent.JPG", Saved());
      var original = library.AddFile("b", "Phone/IMG_0012.JPG", Saved());
      library.Execute("UPDATE file_copies SET size = CASE id WHEN 'file_copy_a' THEN 450000 ELSE 900000 END, modified_time = CASE id WHEN 'file_copy_a' THEN 2000 ELSE 1000 END;");
      library.SetTier("a", scene);
      library.SetTier("b", scene);

      var result = library.Run(library.NearStage(), original).Single().Result;

      Require(result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Shown && result.MinnexItemId == "minnex_item_a", $"The original the shown file was saved again from joins and shows the photo; got {Describe(result)}.");
      Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_b", "The photo shows its original.");
    }
  }

  /// <summary>
  /// The richer file's decision commits before the smaller file's: the original joins the smaller file's photo and
  /// shows it, and the smaller file, decided after, is a copy of that photo, whether its own check found the original
  /// or not, so of the two exactly one asks the picture steps to read the photo. A file a copy sweep already joined to
  /// a library photo is a copy as well.
  /// </summary>
  private static void AFileWhosePhotoShowsAnotherFileByItsDecisionIsACopy()
  {
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 10);
    foreach (var originalPreviewedFirst in new[] { false, true })
    {
      using var library = new CopyStageTestLibrary();
      var chat = library.AddFile("a", "Chat/IMG-20200603-WA0001.jpg", Chat());
      var original = library.AddFile("b", "DCIM/IMG_0001.JPG", Camera());
      using (var smaller = scene.Resize(0.5))
      {
        library.SetTier("a", smaller);
      }

      if (originalPreviewedFirst)
      {
        library.SetTier("b", scene);
      }

      var stage = library.NearStage();
      var smallerDecision = Pending(library, stage, chat);
      if (!originalPreviewedFirst)
      {
        library.SetTier("b", scene);
      }

      var richer = library.Run(stage, original).Single().Result;
      var decided = Commit(library, smallerDecision);
      var smallerResult = decided.SingleOrDefault()?.Result ?? library.Run(stage, chat).Single().Result;

      var how = originalPreviewedFirst ? "found the original" : "found nothing";
      Require(richer.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Shown && richer.MinnexItemId == "minnex_item_a", $"The original joins the smaller file's photo and shows it; got {Describe(richer)}.");
      Require(decided.Count == (originalPreviewedFirst ? 0 : 1), $"A smaller file whose check {how} commits {(originalPreviewedFirst ? "nothing and runs again" : "its decision")}.");
      Require(smallerResult.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Copy && smallerResult.MinnexItemId == "minnex_item_a", $"The smaller file whose check {how} is a copy of the photo the original shows; got {Describe(smallerResult)}.");
      var reads = new[] { richer, smallerResult }.Count(result => result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] != CopyDecisions.Copy);
      Require(reads == 1, $"Exactly one of the two decisions has the picture steps read the photo; {reads} do.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      library.AddFile("a", "DCIM/IMG_0001.JPG", Camera());
      var chat = library.AddFile("c", "Chat/IMG-20200603-WA0001.jpg", Chat());
      library.SetTier("a", scene);
      using (var smaller = scene.Resize(0.5))
      {
        library.SetTier("c", smaller);
      }

      library.Run(library.DuplicatesStage(), chat);
      Require(library.Scalar<string>("SELECT m.id || '|' || m.canonical_file_copy_id FROM file_copies AS c JOIN minnex_items AS m ON m.id = c.minnex_item_id WHERE c.id = 'file_copy_c';") == "minnex_item_a|file_copy_a", "The copy sweep joined the file to the library photo, which shows its own file.");

      var result = library.Run(library.NearStage(), chat).Single().Result;

      Require(result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Copy && result.MinnexItemId == "minnex_item_a", $"A file in a photo that shows another file is a copy of it; got {Describe(result)}.");
    }
  }

  /// <summary>
  /// Two smaller files of a photo the library has, found by one import: each joins the photo, whether their previews are
  /// made one at a time, both before the first is checked, or both are checked in one claim or on two lanes at once. A
  /// file still waiting for its own decision is no second photo that keeps the other from joining.
  /// </summary>
  private static void TwoNewCopiesOfALibraryPhotoBothJoinIt()
  {
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 22);
    foreach (var order in new[] { "one at a time", "previews first", "one claim", "two lanes" })
    {
      using var library = new CopyStageTestLibrary();
      library.AddFile("a", "DCIM/IMG_0001.JPG", Camera());
      var b = library.AddFile("b", "Chat/IMG-20200603-WA0001.jpg", Chat());
      var c = library.AddFile("c", "Chat/IMG-20200603-WA0002.jpg", Chat());
      library.SetTier("a", scene);
      Waiting(library, b, c);
      void Preview(string key, double scale)
      {
        using var smaller = scene.Resize(scale);
        library.SetTier(key, smaller);
      }

      var stage = library.NearStage();
      var decided = new Dictionary<string, StageExecutionResult>(StringComparer.Ordinal);
      switch (order)
      {
        case "one at a time":
          Preview("b", 0.5);
          Decide(library, stage, decided, b);
          Preview("c", 0.625);
          Decide(library, stage, decided, c);
          break;
        case "previews first":
          Preview("b", 0.5);
          Preview("c", 0.625);
          Decide(library, stage, decided, b);
          Decide(library, stage, decided, c);
          break;
        case "one claim":
          Preview("b", 0.5);
          Preview("c", 0.625);
          Decide(library, stage, decided, b, c);
          break;
        default:
          Preview("b", 0.5);
          Preview("c", 0.625);
          var first = Pending(library, stage, b);
          var second = Pending(library, stage, c);
          Record(library, decided, Commit(library, first), b, c);
          Record(library, decided, Commit(library, second), b, c);
          Decide(library, stage, decided, new[] { b, c }.Where(item => !decided.ContainsKey(item.ItemId)).ToArray());
          break;
      }

      foreach (var item in new[] { b, c })
      {
        var result = decided[item.ItemId];
        Require(result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Copy && result.MinnexItemId == "minnex_item_a", $"{order}: {item.ItemId} is a copy of the library photo; got {Describe(result)}.");
      }

      Require(library.Rows("SELECT id || '=' || minnex_item_id FROM file_copies ORDER BY id;").SequenceEqual(new[] { "file_copy_a=minnex_item_a", "file_copy_b=minnex_item_a", "file_copy_c=minnex_item_a" }), $"{order}: both files are file copies of the photo.");
      Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_a", $"{order}: the photo keeps showing its own file.");
    }
  }

  /// <summary>
  /// An original and two smaller files of it, all new in one import: whatever order and claims they are decided in, the
  /// three end as one photo that shows the original, and of their decisions exactly one has the picture steps read the
  /// photo. A file joins the new file holding the richest file of their picture while that one waits for its decision,
  /// and a file decided first is the photo the others join.
  /// </summary>
  private static void AnOriginalAndTwoCopiesOfItInOneImportEndAsOnePhotoReadOnce()
  {
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 23);
    var orders = new[] { "s,r,o", "o,s,r", "r,o,s", "s|r|o", "o|r|s", "r,s|o" };
    foreach (var order in orders)
    {
      using var library = new CopyStageTestLibrary();
      var items = new Dictionary<string, PipelineWorkItem>(StringComparer.Ordinal)
      {
        ["o"] = library.AddFile("o", "DCIM/IMG_0001.JPG", Camera()),
        ["s"] = library.AddFile("s", "Chat/IMG-20200603-WA0001.jpg", Chat()),
        ["r"] = library.AddFile("r", "Chat/IMG-20200603-WA0002.jpg", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", width: 768, height: 576, origin: CaptureOrigins.Social, make: null, model: null, momentFromTime: false)),
      };
      library.SetTier("o", scene);
      using (var smaller = scene.Resize(0.5))
      {
        library.SetTier("s", smaller);
      }

      using (var sent = scene.Resize(0.75))
      {
        library.SetTier("r", sent);
      }

      Waiting(library, items.Values.ToArray());
      var stage = library.NearStage();
      var decided = new Dictionary<string, StageExecutionResult>(StringComparer.Ordinal);

      // A comma joins the files claimed together; a bar starts the next claim.
      foreach (var claim in order.Split('|'))
      {
        Decide(library, stage, decided, claim.Split(',').Select(key => items[key]).ToArray());
      }

      Require(library.Rows("SELECT DISTINCT minnex_item_id FROM file_copies;").Count == 1, $"{order}: the three files are one photo.");
      Require(library.Scalar<string>("SELECT m.canonical_file_copy_id FROM minnex_items AS m WHERE m.state = 'active';") == "file_copy_o", $"{order}: the photo shows the original.");
      var reads = decided.Values.Where(result => result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] != CopyDecisions.Copy).ToArray();
      Require(reads.Length == 1, $"{order}: exactly one decision has the picture steps read the photo; got {string.Join(", ", decided.Select(pair => $"{pair.Key} {Describe(pair.Value)}"))}.");
    }
  }

  /// <summary>
  /// A smaller file of a new photo is decided first, before the original and a file saved again at three quarters have
  /// previews. The file saved again, richer than the smaller one, joins its photo while the original waits for its own
  /// decision: it is a copy, not shown, as a richer file of the picture is still to come. The original then joins and
  /// shows the photo, so the picture steps read it twice, for the smaller file and once more for the original, not a
  /// third time for the file saved again.
  /// </summary>
  private static void AFileIsNotShownWhileARicherFileOfItsPictureWaitsForItsDecision()
  {
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 24);
    using var library = new CopyStageTestLibrary();
    var o = library.AddFile("o", "DCIM/IMG_0001.JPG", Camera());
    var s = library.AddFile("s", "Chat/IMG-20200603-WA0001.jpg", Chat());
    var r = library.AddFile("r", "Chat/IMG-20200603-WA0002.jpg", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", width: 768, height: 576, origin: CaptureOrigins.Social, make: null, model: null, momentFromTime: false));
    Waiting(library, o, s, r);
    using (var smaller = scene.Resize(0.5))
    {
      library.SetTier("s", smaller);
    }

    var stage = library.NearStage();
    var decided = new Dictionary<string, StageExecutionResult>(StringComparer.Ordinal);
    Decide(library, stage, decided, s);
    Require(decided[s.ItemId].OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Photo, $"The smaller file, the only one with previews, is a photo of its own; got {Describe(decided[s.ItemId])}.");

    library.SetTier("o", scene);
    using (var sent = scene.Resize(0.75))
    {
      library.SetTier("r", sent);
    }

    Decide(library, stage, decided, r);
    Require(
        decided[r.ItemId].OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Copy && decided[r.ItemId].MinnexItemId == s.MinnexItemId,
        $"The file saved again joins the photo as a copy while the original still waits; got {Describe(decided[r.ItemId])}.");
    Decide(library, stage, decided, o);
    Require(decided[o.ItemId].OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Shown, $"The original joins and shows the photo; got {Describe(decided[o.ItemId])}.");
    Require(library.Scalar<string>("SELECT m.canonical_file_copy_id FROM minnex_items AS m WHERE m.state = 'active';") == "file_copy_o", "The photo shows the original.");
    var reads = decided.Where(pair => pair.Value.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] != CopyDecisions.Copy).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
    Require(reads.SequenceEqual(new[] { o.ItemId, s.ItemId }.Order(StringComparer.Ordinal)), $"The picture steps read the photo for the smaller file and once more for the original; got {string.Join(", ", reads)}.");
  }

  /// <summary>Gives the files the work of the import's decision step still to do, as the engine does once their previews are made.</summary>
  private static void Waiting(CopyStageTestLibrary library, params PipelineWorkItem[] items)
  {
    library.Execute(
        "INSERT OR IGNORE INTO job_subtasks (id, job_id, stage_id, display_name, ready_items, created_at) VALUES ($subtask, $job, 'join_near_duplicates', 'Join Near-Duplicates', 0, '2026-09-29T10:00:00.000Z');",
        ("$subtask", NearSubtask),
        ("$job", CopyStageTestLibrary.JobId));
    foreach (var item in items)
    {
      library.Execute(
          """
          INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at, discovered_file_id)
          VALUES ($subtask || ':' || $index, $subtask, $job, $item, $index, 'ready', '2026-09-29T10:00:00.000Z', $file);
          """,
          ("$subtask", NearSubtask),
          ("$job", CopyStageTestLibrary.JobId),
          ("$item", item.MinnexItemId),
          ("$index", item.ItemIndex),
          ("$file", item.DiscoveredFileId));
    }
  }

  private const string NearSubtask = "subtask_" + CopyStageTestLibrary.JobId + "_join_near_duplicates";

  /// <summary>
  /// Claims the items together on one lane and commits, as the engine does, until each is decided: an item the commit
  /// gives no result runs again in the next claim. Each decided item's work is done, as the engine writes it.
  /// </summary>
  private static void Decide(CopyStageTestLibrary library, JoinNearDuplicatesStageExecutor stage, Dictionary<string, StageExecutionResult> decided, params PipelineWorkItem[] items)
  {
    var left = items;
    for (var round = 0; left.Length > 0; round++)
    {
      Require(round < 5, $"The items {string.Join(", ", left.Select(item => item.ItemId))} are decided within five claims.");
      Record(library, decided, Commit(library, Pending(library, stage, left)), left);
      left = left.Where(item => !decided.ContainsKey(item.ItemId)).ToArray();
    }
  }

  /// <summary>Keeps the results of a commit and marks the work of the decided items done, as the engine writes it.</summary>
  private static void Record(CopyStageTestLibrary library, Dictionary<string, StageExecutionResult> decided, IReadOnlyList<StageItemResult> results, params PipelineWorkItem[] items)
  {
    foreach (var result in results)
    {
      Require(result.Result.Success, $"{result.ItemId} is decided; got {Describe(result.Result)}.");
      decided[result.ItemId] = result.Result;
      var item = items.Single(candidate => candidate.ItemId == result.ItemId);
      library.Execute("UPDATE job_subtask_items SET state = 'completed' WHERE id = $id;", ("$id", $"{NearSubtask}:{item.ItemIndex}"));
    }
  }

  private static void ATurnedFileJoinsThroughItsTurnedDhash()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 5);
    library.AddFile("a", "a.jpg", CopyStageTestLibrary.Capture(time: "2017-03-04T05:06:07"));
    var turned = library.AddFile("b", "turned/b.jpg", CopyStageTestLibrary.Capture(time: null, origin: CaptureOrigins.None, make: null, model: null, width: 768, height: 1024));
    library.SetTier("a", scene);
    using (var rotated = scene.Rot90())
    {
      library.SetTier("b", rotated);
    }

    library.Run(library.NearStage(), turned);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "A file turned a quarter joins its photo.");
    Require(library.Scalar<string>("SELECT source || '|' || signal FROM copy_pair_decisions;") == "dhash_index|pixels", "The turned file was found by its turned dHash and joined by its pixels.");
    Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = 'minnex_item_a';") == "file_copy_a", "A file no richer than the one shown leaves the photo as it shows.");
  }

  private static void FramesOfABurstStayPhotosOfTheirOwn()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 7);
    library.AddFile("a", "DCIM/IMG_1041.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", subsecond: "12"));
    var next = library.AddFile("b", "DCIM/IMG_1042.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", subsecond: "45"));
    library.SetTier("a", scene);
    library.SetTier("b", scene);
    library.SetFaceExpression("a", turn: 2);
    library.SetFaceExpression("b", turn: 16);

    var result = library.Run(library.NearStage(), next).Single().Result;

    Require(result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Photo && result.MinnexItemId == "minnex_item_b", "The next frame is a photo of its own.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_b", "The frames stay apart.");
    var decision = Decision(library, "a", "b");
    Require(decision == "refused|vetoed_by_faces|1", $"The face-expression refusal is recorded for the copy sweep; got {decision}.");
    Require(Count(library, CopySweep.PixelTestsCounter) == 0, "The media-content face veto refuses the frames before the pixel test.");
    Require(library.Changes.Changes.Single().MinnexItemIds.SequenceEqual(new[] { "minnex_item_b" }), "The photo is published once its decision is made.");
  }

  private static void AFileThatWouldBringTwoPhotosTogetherStaysAPhotoOfItsOwn()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 8);
    library.AddFile("a", "DCIM/IMG_0001.JPG", Camera());
    library.AddFile("b", "Export/IMG_0001.jpg", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", width: 768, height: 576, origin: CaptureOrigins.None, make: null, model: null, momentFromTime: false));
    var chat = library.AddFile("c", "Chat/IMG-20200603-WA0001.jpg", Chat());
    library.SetTier("a", scene);
    using (var export = scene.Resize(0.75))
    {
      library.SetTier("b", export);
    }

    using (var smaller = scene.Resize(0.5))
    {
      library.SetTier("c", smaller);
    }

    var result = library.Run(library.NearStage(), chat).Single().Result;

    Require(result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Photo, "A file the same as two photos is a photo of its own until the copy sweep decides.");
    Require(library.Rows("SELECT minnex_item_id FROM file_copies ORDER BY id;").SequenceEqual(new[] { "minnex_item_a", "minnex_item_b", "minnex_item_c" }), "No photo is joined to another.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM copy_pair_decisions WHERE outcome = 'joined';") == 0, "No join is recorded that was not made.");
  }

  private static void AFileWhosePhotoChangedSinceItsCheckRunsAgain()
  {
    using var library = new CopyStageTestLibrary();
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed: 9);
    library.AddFile("a", "DCIM/IMG_0001.JPG", Camera(), contentHash: new string('e', 64));
    library.AddFile("d", "Backup/IMG_0001.JPG", Camera(), contentHash: new string('e', 64));
    var chat = library.AddFile("b", "Chat/IMG-20200603-WA0001.jpg", Chat());
    library.SetTier("a", scene);
    using (var smaller = scene.Resize(0.5))
    {
      library.SetTier("b", smaller);
    }

    var stage = library.NearStage();
    var commit = Pending(library, stage, chat);

    // A file of the photo's bytes joins it after the check read the photo.
    library.MinnexItems.Merge("minnex_item_a", "minnex_item_d", "same_bytes");
    Require(Commit(library, commit).Count == 0, "A check whose photo changed before its commit writes nothing and runs again.");

    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_b", "Nothing was joined.");
    library.Run(stage, chat);
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The next run joins the file to the photo as it is now.");
  }

  /// <summary>A library photo and a smaller file of it the scan found, both with their large tiers.</summary>
  private static PipelineWorkItem SmallerFileOfAPhoto(CopyStageTestLibrary library, int seed)
  {
    var scene = CopyStageTestLibrary.Scene(1024, 768, seed);
    library.AddFile("a", "DCIM/IMG_0001.JPG", Camera());
    var chat = library.AddFile("b", "Chat/IMG-20200603-WA0001.jpg", Chat());
    library.SetTier("a", scene);
    using var smaller = scene.Resize(0.5);
    library.SetTier("b", smaller);
    return chat;
  }

  private static void RequireApart(CopyStageTestLibrary library, IReadOnlyList<StageItemResult> results, string why)
  {
    var result = results.Single().Result;
    Require(result.Success && result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Photo && result.MinnexItemId == "minnex_item_b", $"{why}: the file is a photo of its own; got {Describe(result)}.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_b", $"{why}: the file is not joined.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM copy_pair_decisions WHERE outcome = 'joined';") == 0, $"{why}: no join is recorded.");
  }

  /// <summary>A file the scan found changed or moved is not checked: what it is was decided when it was found new.</summary>
  private static void AFileTheScanDidNotFindNewIsNotChecked()
  {
    foreach (var outcome in new[] { "changed", "moved" })
    {
      using var library = new CopyStageTestLibrary();
      var chat = SmallerFileOfAPhoto(library, seed: 13);
      library.Execute("UPDATE discovered_files SET outcome = $outcome WHERE file_copy_id = 'file_copy_b';", ("$outcome", outcome));

      RequireApart(library, library.Run(library.NearStage(), chat), $"A file found {outcome}");
      Require(library.Scalar<long>("SELECT COUNT(*) FROM copy_pair_decisions;") == 0 && Count(library, CopySweep.PixelTestsCounter) == 0, $"A file found {outcome} is not compared.");
    }
  }

  /// <summary>A minnex item the user changed keeps its file: before the check and between the check and its commit.</summary>
  private static void AMinnexItemTheUserChangedIsNotJoined()
  {
    using (var library = new CopyStageTestLibrary())
    {
      var chat = SmallerFileOfAPhoto(library, seed: 14);
      library.Execute("UPDATE minnex_items SET has_user_intent = 1 WHERE id = 'minnex_item_b';");
      RequireApart(library, library.Run(library.NearStage(), chat), "A minnex item the user changed before the check");
    }

    using (var library = new CopyStageTestLibrary())
    {
      var chat = SmallerFileOfAPhoto(library, seed: 14);
      var stage = library.NearStage();
      var commit = Pending(library, stage, chat);
      library.Execute("UPDATE minnex_items SET has_user_intent = 1 WHERE id = 'minnex_item_b';");
      Require(Commit(library, commit).Count == 0, "A minnex item the user changed after the check is not joined: the item runs again.");
      RequireApart(library, library.Run(stage, chat), "A minnex item the user changed after the check");
    }
  }

  /// <summary>The user's "not the same photo" keeps the file apart: said before the check and between the check and its commit.</summary>
  private static void AFileTheUserSaidIsNotThePhotoStaysApart()
  {
    const string notTheSame = "INSERT INTO file_copy_pair_decisions (file_copy_a_id, file_copy_b_id, decision, decided_at) VALUES ('file_copy_a', 'file_copy_b', 'not_same_photo', '2026-09-29T10:00:00.000Z');";
    using (var library = new CopyStageTestLibrary())
    {
      var chat = SmallerFileOfAPhoto(library, seed: 15);
      library.Execute(notTheSame);
      RequireApart(library, library.Run(library.NearStage(), chat), "A file the user said is not the photo before the check");
    }

    using (var library = new CopyStageTestLibrary())
    {
      var chat = SmallerFileOfAPhoto(library, seed: 15);
      var stage = library.NearStage();
      var commit = Pending(library, stage, chat);
      library.Execute(notTheSame);
      Require(Commit(library, commit).Count == 0, "A file the user said is not the photo after the check is not joined: the item runs again.");
      RequireApart(library, library.Run(stage, chat), "A file the user said is not the photo after the check");
    }
  }

  /// <summary>A file the same as a deleted photo stays a photo of its own and the deleted photo stays deleted.</summary>
  private static void ANearDuplicateOfADeletedPhotoStaysOut()
  {
    using (var library = new CopyStageTestLibrary())
    {
      var chat = SmallerFileOfAPhoto(library, seed: 16);
      library.MinnexItems.Delete("minnex_item_a");
      RequireApart(library, library.Run(library.NearStage(), chat), "A near-duplicate of a photo deleted before the check");
      Require(library.Scalar<string>("SELECT state FROM minnex_items WHERE id = 'minnex_item_a';") == "deleted", "The deleted photo stays deleted.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      var chat = SmallerFileOfAPhoto(library, seed: 16);
      var stage = library.NearStage();
      var commit = Pending(library, stage, chat);
      library.MinnexItems.Delete("minnex_item_a");
      Require(Commit(library, commit).Count == 0, "A file whose photo was deleted after the check is not joined: the item runs again.");
      RequireApart(library, library.Run(stage, chat), "A near-duplicate of a photo deleted after the check");
    }
  }

  /// <summary>
  /// While the dHash index of a library made before it is being filled, neither the early check nor the copy sweep
  /// decides a file: their items run again, and the sweep marks no file swept that it compared without the library's
  /// photos. Once filled, both find the photo.
  /// </summary>
  private static void NoFileIsDecidedBeforeTheIndexHoldsTheLibrary()
  {
    using var library = new CopyStageTestLibrary();
    var chat = SmallerFileOfAPhoto(library, seed: 17);
    library.Execute("DELETE FROM dhash_segments; UPDATE dhash_segment_counts SET filled = 0;");

    Require(library.Run(library.NearStage(), chat).Count == 0, "The early check decides nothing before the index is filled.");
    Require(library.Run(library.DuplicatesStage(), chat).Count == 0, "The copy sweep decides nothing before the index is filled.");
    Require(library.Scalar<string>("SELECT swept_revision_id FROM copy_file_facts WHERE file_copy_id = 'file_copy_b';") is null, "No file is marked swept without the library's photos.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_b", "Nothing is joined.");

    DhashSegmentStore.Fill(library.DatabasePath);

    var result = library.Run(library.NearStage(), chat).Single().Result;
    Require(result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value] == CopyDecisions.Copy && result.MinnexItemId == "minnex_item_a", $"Once the index is filled the early check joins the file to its photo; got {Describe(result)}.");
    library.Run(library.DuplicatesStage(), chat);
    Require(library.Scalar<string>("SELECT swept_revision_id FROM copy_file_facts WHERE file_copy_id = 'file_copy_b';") == "file_copy_revision_b", "Once filled, the copy sweep sweeps the file.");
  }

  /// <summary>
  /// A file with its previews waits out of sight while a running or paused import has its decision to make, and shows
  /// once decided; an import that ended makes no decision, so the files it left undecided show.
  /// </summary>
  private static void AFileWaitsOutOfSightUntilItsDecision()
  {
    using var library = new CopyStageTestLibrary();
    var chat = SmallerFileOfAPhoto(library, seed: 18);
    const string subtask = "subtask_" + CopyStageTestLibrary.JobId + "_join_near_duplicates";
    library.Execute(
        """
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, ready_items, created_at) VALUES ($subtask, $job, 'join_near_duplicates', 'Join Near-Duplicates', 1, '2026-09-29T10:00:00.000Z');
        INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at, discovered_file_id)
        VALUES ($subtask || ':0', $subtask, $job, 'minnex_item_b', 0, 'ready', '2026-09-29T10:00:00.000Z', $file);
        """,
        ("$subtask", subtask),
        ("$job", CopyStageTestLibrary.JobId),
        ("$file", chat.DiscoveredFileId));
    bool Shows(string minnexItemId)
    {
      using var connection = library.Open();
      return LibraryItemRecords.ReadIds(connection, new[] { minnexItemId }).Single().IsTile;
    }

    Require(Shows("minnex_item_a") && !Shows("minnex_item_b"), "The file waiting for its decision is out of sight; the photo beside it shows.");
    foreach (var state in new[] { "paused", "cancelling" })
    {
      library.Execute("UPDATE jobs SET state = $state WHERE id = $job;", ("$state", state), ("$job", CopyStageTestLibrary.JobId));
      Require(!Shows("minnex_item_b"), $"A file still waits while its import is {state}.");
    }

    foreach (var state in new[] { "cancelled", "failed" })
    {
      library.Execute("UPDATE jobs SET state = $state WHERE id = $job;", ("$state", state), ("$job", CopyStageTestLibrary.JobId));
      Require(Shows("minnex_item_b"), $"An import {state} makes no decision: the file it left undecided shows.");
    }

    library.Execute("UPDATE jobs SET state = 'running' WHERE id = $job; UPDATE job_subtask_items SET state = 'completed' WHERE subtask_id = $subtask;", ("$job", CopyStageTestLibrary.JobId), ("$subtask", subtask));
    Require(Shows("minnex_item_b"), "A decided file shows.");
  }

  /// <summary>
  /// While an unfinished import has copy detection to do for a file, the file stays out of the Library even after
  /// join_near_duplicates finishes; once detect_duplicates finishes, both single non-merged items and merged items
  /// publish a LibraryChange and enter the Library. The revisions query uses both partial indexes with zero table scans.
  /// </summary>
  private static void AFileWaitsForCopyCheckAndPublishesOnCompletion()
  {
    using var library = new CopyStageTestLibrary();
    var sceneA = CopyStageTestLibrary.Scene(1024, 768, seed: 31);
    var sceneB = CopyStageTestLibrary.Scene(1024, 768, seed: 32);
    var solo = library.AddFile("a", "DCIM/IMG_0101.JPG", CopyStageTestLibrary.Capture(time: "2021-07-01T10:00:00"));
    var orig = library.AddFile("b", "DCIM/IMG_0102.JPG", CopyStageTestLibrary.Capture(time: "2021-07-02T11:00:00"));
    var copy = library.AddFile("c", "Chat/IMG-20210702-WA0001.jpg", CopyStageTestLibrary.Capture(time: "2021-07-02T11:00:00", width: 512, height: 384, origin: CaptureOrigins.Social, make: null, model: null, momentFromTime: false));
    library.SetTier("a", sceneA);
    library.SetTier("b", sceneB);
    using (var smaller = sceneB.Resize(0.5))
    {
      library.SetTier("c", smaller);
    }

    const string nearSubtask = "subtask_" + CopyStageTestLibrary.JobId + "_join_near_duplicates";
    const string copySubtask = "subtask_" + CopyStageTestLibrary.JobId + "_detect_duplicates";
    library.Execute(
        """
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, ready_items, created_at)
        VALUES ($near, $job, 'join_near_duplicates', 'Join Near-Duplicates', 0, '2026-09-29T10:00:00.000Z'),
               ($copy, $job, 'detect_duplicates', 'Detect Copies', 3, '2026-09-29T10:00:00.000Z');
        INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, item_index, state, created_at, discovered_file_id)
        VALUES ($near || ':0', $near, $job, 'minnex_item_a', 0, 'completed', '2026-09-29T10:00:00.000Z', $fileA),
               ($near || ':1', $near, $job, 'minnex_item_b', 1, 'completed', '2026-09-29T10:00:00.000Z', $fileB),
               ($near || ':2', $near, $job, 'minnex_item_c', 2, 'completed', '2026-09-29T10:00:00.000Z', $fileC),
               ($copy || ':0', $copy, $job, 'minnex_item_a', 0, 'ready', '2026-09-29T10:00:00.000Z', $fileA),
               ($copy || ':1', $copy, $job, 'minnex_item_b', 1, 'ready', '2026-09-29T10:00:00.000Z', $fileB),
               ($copy || ':2', $copy, $job, 'minnex_item_c', 2, 'ready', '2026-09-29T10:00:00.000Z', $fileC);
        """,
        ("$near", nearSubtask),
        ("$copy", copySubtask),
        ("$job", CopyStageTestLibrary.JobId),
        ("$fileA", solo.DiscoveredFileId),
        ("$fileB", orig.DiscoveredFileId),
        ("$fileC", copy.DiscoveredFileId));

    // Verify EXPLAIN QUERY PLAN for UndecidedNearDuplicates.Revisions uses both partial indexes and no table SCAN.
    using (var connection = library.Open())
    {
      using var explain = connection.CreateCommand();
      explain.CommandText = "EXPLAIN QUERY PLAN " + UndecidedNearDuplicates.RevisionsQuerySql;
      explain.Parameters.AddWithValue("$revisions", "[\"file_copy_revision_a\"]");
      var plan = new List<string>();
      using (var reader = explain.ExecuteReader())
      {
        while (reader.Read())
        {
          plan.Add(reader.GetString(3));
        }
      }

      var joined = string.Join("\n", plan);
      Require(plan.Any(line => line.Contains("idx_items_near_decision", StringComparison.Ordinal)), $"Revisions query must use idx_items_near_decision:\n{joined}");
      Require(plan.Any(line => line.Contains("idx_items_copy_decision", StringComparison.Ordinal)), $"Revisions query must use idx_items_copy_decision:\n{joined}");
      Require(plan.All(line => !line.StartsWith("SCAN ", StringComparison.Ordinal) || line.Contains("VIRTUAL TABLE", StringComparison.Ordinal)), $"Revisions query must not perform a table SCAN:\n{joined}");

      // Column-4 Items() stays gated solely on join_near_duplicates.
      using var itemsCmd = connection.CreateCommand();
      var undecidedItems = UndecidedNearDuplicates.Items(itemsCmd, new[] { "minnex_item_a", "minnex_item_b", "minnex_item_c" });
      Require(undecidedItems.Count == 0, "UndecidedNearDuplicates.Items checks only join_near_duplicates.");
    }

    LibraryItemRecord ReadRecord(string minnexItemId)
    {
      using var connection = library.Open();
      return LibraryItemRecords.ReadIds(connection, new[] { minnexItemId }).Single();
    }

    // All three finished join_near_duplicates, but wait out of sight while detect_duplicates is ready.
    var beforeSolo = ReadRecord("minnex_item_a");
    Require(!beforeSolo.IsTile && beforeSolo.WaitsForThumbnail, "Single item stays out of Library until detect_duplicates finishes.");
    Require(!ReadRecord("minnex_item_b").IsTile && !ReadRecord("minnex_item_c").IsTile, "Pair stays out of Library until detect_duplicates finishes.");

    // Single non-merged item completes detect_duplicates: publishes LibraryChange and enters Library.
    library.Changes.Clear();
    var soloResult = library.Run(library.DuplicatesStage(), solo).Single().Result;
    Require(soloResult.Success && soloResult.MinnexItemId == "minnex_item_a", "Single item copy check succeeds.");
    Require(library.Changes.Changes.Count == 1, "Single non-merged item publishes a LibraryChange on detect_duplicates completion.");
    Require(library.Changes.Changes[0].MinnexItemIds.SequenceEqual(new[] { "minnex_item_a" }), "Published change names the non-merged item.");
    Require(library.Changes.Changes[0].Dimensions is null, "Non-merged completion leaves Dimensions null so new tiles load all facets.");
    library.Execute("UPDATE job_subtask_items SET state = 'completed' WHERE id = $id;", ("$id", $"{copySubtask}:0"));
    var afterSolo = ReadRecord("minnex_item_a");
    Require(afterSolo.IsTile && !afterSolo.WaitsForThumbnail, "Single item enters Library as soon as detect_duplicates completes.");

    // Merging pair completes detect_duplicates: publishes survivor + retired ids with Dimensions and enters Library as one tile.
    library.Changes.Clear();
    var pairResults = library.Run(library.DuplicatesStage(), orig, copy);
    Require(pairResults.All(entry => entry.Result.Success), "Pair copy check succeeds.");
    Require(library.Changes.Changes.Count == 1, "Merged pair publishes a LibraryChange.");
    Require(library.Changes.Changes[0].MinnexItemIds.OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(new[] { "minnex_item_b", "minnex_item_c" }), "Published change includes survivor and retired id.");
    Require(library.Changes.Changes[0].Dimensions is { } mergedDims && mergedDims.SequenceEqual(DetectDuplicatesStageExecutor.Dimensions), "Merged completion publishes copy/file/tidy dimensions.");
    library.Execute("UPDATE job_subtask_items SET state = 'completed' WHERE id IN ($b, $c);", ("$b", $"{copySubtask}:1"), ("$c", $"{copySubtask}:2"));
    var afterSurvivor = ReadRecord("minnex_item_b");
    Require(afterSurvivor.IsTile && !afterSurvivor.WaitsForThumbnail, "Surviving merged photo enters Library immediately on detect_duplicates completion.");
  }

  /// <summary>Runs the checks of items claimed together on a lane of the stage and returns their commit, for the engine writer to run later.</summary>
  private static StageBatchCommit Pending(CopyStageTestLibrary library, JoinNearDuplicatesStageExecutor stage, params PipelineWorkItem[] items)
  {
    var context = new StageLaneContext(library.DatabasePath, CopyStageTestLibrary.JobId, LibraryTestRecords.SubtaskId(CopyStageTestLibrary.JobId, stage.StageId.Value), stage.StageId, PipelineExecutionClass.StreamingItemWorker, System.Text.Json.JsonDocument.Parse("{}").RootElement, 0, (_, _) => { });
    using var lane = stage.OpenLane(context);
    return lane.ExecuteBatch(items, CancellationToken.None);
  }

  /// <summary>Runs a commit in a write transaction, as the engine writer does, and returns its results.</summary>
  private static IReadOnlyList<StageItemResult> Commit(CopyStageTestLibrary library, StageBatchCommit commit)
  {
    using var connection = library.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var results = commit(command);
    transaction.Commit();
    return results;
  }

  private static string Describe(StageExecutionResult result) =>
      result.Success ? $"{result.OutputFields![CopyStageContracts.NearDuplicateDecisionField.Value]} for {result.MinnexItemId}" : $"failed: {result.ErrorMessage}";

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
