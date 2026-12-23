using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// The Fuse Metadata stage over real library records: the file copy that shows a minnex item, the
/// values it takes from its file copies with where each came from, look-alike times, and the
/// effective time and location with the user's intent applied.
/// </summary>
internal static class FuseMetadataStageTests
{
  public static void Run()
  {
    AFileCopyAloneGivesItsOwnValuesAndTheirSources();
    TheCameraOriginalShowsThePhotoAndSetAsideMovesIt();
    TheScoreOfEachFileIsStored();
    ChangingThePixelWeightAndRunningAgainFlipsTheVisualCopy();
    AChosenFileStaysWhenAWeightChanges();
    ACopyOfThePhotosBytesNeverShowsItInsteadOfItsFile();
    SetAsideOrAMissingFileMovesThePhotoToACopyOfItsBytes();
    TheCameraTimeWithAFractionBeatsAnExportAnHourOff();
    FourCopiesOfOnePictureTakeTheOldestTime();
    APreciseGpsBeatsAStandInPosition();
    TheUsersChoicesWinAndPutBackRestoresTheLibrarysOwn();
    ANearIdenticalLookAlikeLendsItsCameraTime();
    ALookAlikeTimeHonoursNotThisTimeAndKeepDateOnly();
    ACaptureRoleWithoutItsPartnerIsDropped();
    APhotoMergedByOlderRulesIsMergedAgainOnceToShowItsRicherFile();
    ChangingTheShownFileChangesNoMergedValue();
    FusionAfterAnotherShownFileGivesTheSameValues();
    ThePixelSizeStaysWhenTheUserShowsASmallerFile();
    ALivePhotoTakesNoDurationFromItsClip();
    TheCameraSettingsComeAsOneSetFromTheFileWithTheMostOfThem();
    KeywordsAndTitlesKeepTheirOrderWhenTheShownFileChanges();
    TheFileNameWithoutARenameMarkerIsThePhotosFileName();
    ThePhotosFolderComesFromItsFiles();
    ASyncServiceNameGivesWayToTheEarlierName();
    AFolderWithANameOfItsOwnComesFirst();
    TheRootFolderOfASyncServiceIsNotPartOfTheFolder();
    AnItemChangedSinceThePassReadItRunsAgain();
    APathChangedSinceThePassReadItRunsAgain();
    APathThatSpellsAnotherFileIsAChange();
    AWorkItemWithoutAMinnexItemFails();
    Console.WriteLine("Fuse metadata stage tests passed.");
  }

  private static void AFileCopyAloneGivesItsOwnValuesAndTheirSources()
  {
    using var library = new CopyStageTestLibrary();
    var item = library.AddFile(
        "a",
        "2020/06/IMG_0001.JPG",
        CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", subsecond: "34", offset: 120),
        new ResolvedValuesSeed(Latitude: 59.91234, Longitude: 10.75012, Keywords: new[] { "Oslo", "summer" }));

    var results = library.Run(library.FuseStage(), item);

    Require(results.Count == 1 && results[0].Result.Success, "The work item completes.");
    var outputs = results[0].Result.OutputFields!;
    Require(
        outputs[CopyStageContracts.CanonicalFileCopyField.Value] == "file_copy_a"
            && outputs[CopyStageContracts.EffectiveCaptureTimeField.Value] == "datetime"
            && outputs[CopyStageContracts.EffectiveLocationField.Value] == "gps"
            && results[0].Result.MinnexItemId == "minnex_item_a",
        "The outputs name the shown file copy, the time's precision and the location's source.");
    Require(
        library.Scalar<string>("SELECT captured_at_local || '|' || captured_at_offset || '|' || captured_at_precision || '|' || captured_at_source || '|' || captured_at_from || '|' || subsecond FROM effective_values WHERE minnex_item_id = 'minnex_item_a';")
            == "2020-06-03T14:03:22.34|120|datetime|camera|file_copy_a|34",
        "The effective time is the file's own camera time with its fraction, offset and source.");
    Require(
        library.Scalar<string>("SELECT camera_moment FROM effective_values WHERE minnex_item_id = 'minnex_item_a';") == "2020-06-03T14:03:22.34",
        "A camera moment of a camera file is what bursts and lending read.");
    Require(
        library.Scalar<string>("SELECT latitude || '|' || longitude || '|' || location_source || '|' || location_from FROM effective_values WHERE minnex_item_id = 'minnex_item_a';")
            == "59.91234|10.75012|gps|file_copy_a",
        "The effective location is the file's GPS.");
    Require(
        library.Scalar<string>("SELECT values_from || '|' || keywords || '|' || camera_model FROM minnex_items WHERE id = 'minnex_item_a';")
            == "fusion|[\"Oslo\",\"summer\"]|Canon EOS 5D",
        "The minnex item's values come from fusion.");
    Require(
        library.Scalar<long>("SELECT shown_file_count FROM effective_values WHERE minnex_item_id = 'minnex_item_a';") == 1
            && library.Scalar<long>("SELECT captured_at_sort_key FROM effective_values WHERE minnex_item_id = 'minnex_item_a';")
                == CaptureSortKey.From(new DateTime(2020, 6, 3, 14, 3, 22, 340)),
        "One file shows no count, and the sort key orders the item by its time.");
    Require(
        library.Scalar<string>("SELECT json_extract(provenance, '$.capturedAt.rule') || '|' || json_extract(provenance, '$.capturedAt.revisionId') FROM effective_values;")
            == "camera_time|file_copy_revision_a",
        "The provenance names the rule and the revision of each merged value.");
    Require(
        library.Scalar<string>("SELECT json_extract(provenance, '$.pixelSize.fileCopyId') || '|' || json_extract(provenance, '$.pixelSize.revisionId') || '|' || json_extract(provenance, '$.pixelSize.rule') || '|' || json_extract(provenance, '$.camera.rule') FROM effective_values;")
            == "file_copy_a|file_copy_revision_a|highest_quality|most_specific_camera",
        "The provenance names the file, revision and rule of the pixel size, and the rule of the camera.");
    Require(library.Scalar<long>("SELECT json_type(provenance, '$.duration') IS NULL FROM effective_values;") == 1, "A still has no duration and no source for one.");
    Require(library.Changes.Changes.Count == 1 && library.Changes.Changes[0].MinnexItemIds.SequenceEqual(new[] { "minnex_item_a" }), "The change of the item is published after the commit.");

    library.Changes.Clear();
    library.Run(library.FuseStage(), item);
    Require(library.Changes.Changes.Count == 0, "Fusing an item again without a change publishes nothing.");
    Require(library.Captures.Reads == 1, "The capture facts of a revision are read once and kept.");
  }

  private static void TheCameraOriginalShowsThePhotoAndSetAsideMovesIt()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "DCIM/IMG_1.JPG", CopyStageTestLibrary.Capture(width: 4000, height: 3000));
    library.AddFile("b", "Edits/IMG_1-edit.jpg", CopyStageTestLibrary.Capture(width: 4000, height: 3000, origin: CaptureOrigins.None, make: null, model: null));
    library.AddFile("c", "Chat/IMG-20200603-WA0001.jpg", CopyStageTestLibrary.Capture(width: 1600, height: 1200, origin: CaptureOrigins.Social, make: null, model: null, time: null));
    var item = Merge(library, "minnex_item_a", "minnex_item_b", "minnex_item_c");

    library.Run(library.FuseStage(), original);
    Require(Canonical(library, item) == "file_copy_a|score", "The camera original shows the photo.");
    Require(library.Scalar<long>("SELECT shown_file_count FROM effective_values WHERE minnex_item_id = $id;", ("$id", item)) == 3, "The tile counts three files.");

    library.Command("setFileCopyAside", new { aside = true }, "file_copy_a");
    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(Canonical(library, item) == "file_copy_b|score", "With the original set aside, the file without camera data shows the photo.");
    Require(library.Scalar<long>("SELECT set_aside_count FROM effective_values WHERE minnex_item_id = $id;", ("$id", item)) == 1, "The set-aside file is counted.");

    library.Command("setFileCopyAside", new { aside = true }, "file_copy_b", "file_copy_c");
    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(Canonical(library, item) == "file_copy_a|score", "With every file set aside, the camera original shows the photo again.");
  }

  private static void TheScoreOfEachFileIsStored()
  {
    using var library = new CopyStageTestLibrary();
    var full = library.AddFile("a", "Photos/IMG_0001.JPG", CopyStageTestLibrary.Capture(width: 4000, height: 3000));
    library.AddFile("b", "Mail/IMG_0001.JPG", CopyStageTestLibrary.Capture(width: 2000, height: 1500));
    library.AddFile("c", "Web/IMG_0001.JPG", CopyStageTestLibrary.Capture(width: 1000, height: 750));
    var item = Merge(library, "minnex_item_a", "minnex_item_b", "minnex_item_c");
    library.Execute("UPDATE file_copies SET size = CASE id WHEN 'file_copy_a' THEN 4000000 WHEN 'file_copy_b' THEN 1200000 ELSE 350000 END WHERE id IN ('file_copy_a', 'file_copy_b', 'file_copy_c');");

    var single = library.AddFile("s", "Photos/SINGLE.JPG", CopyStageTestLibrary.Capture(width: 4000, height: 3000));

    library.Run(library.FuseStage(), full, single);

    var scoreA = library.Scalar<double>("SELECT duplicate_quality_score FROM file_copies WHERE id = 'file_copy_a';");
    var scoreB = library.Scalar<double>("SELECT duplicate_quality_score FROM file_copies WHERE id = 'file_copy_b';");
    var scoreC = library.Scalar<double>("SELECT duplicate_quality_score FROM file_copies WHERE id = 'file_copy_c';");
    Require(scoreA > scoreB && scoreB > scoreC, $"The visual copy's stored score is above the two others: {scoreA}, {scoreB}, {scoreC}.");
    Require(Canonical(library, item) == "file_copy_a|score", "The highest-scoring copy is the visual copy.");

    foreach (var id in new[] { "file_copy_a", "file_copy_b", "file_copy_c" })
    {
      var breakdownText = library.Scalar<string>("SELECT duplicate_score_breakdown FROM file_copies WHERE id = $id;", ("$id", id));
      Require(!string.IsNullOrEmpty(breakdownText), $"{id} has a stored JSON breakdown.");
      var doc = System.Text.Json.Nodes.JsonNode.Parse(breakdownText!)!.AsObject();
      foreach (var factor in new[] { "format", "pixel", "size", "source", "filename", "folder" })
      {
        Require(doc[factor]?.AsObject() is { } f && f["weight"] is not null && f["value"] is not null, $"{id} breakdown has {factor}.");
      }

      var parts = doc["format"]!["parts"]!.AsObject();
      foreach (var part in new[] { "raw", "bitDepth", "lossless", "colorProfile", "chroma", "alphaHdr", "decode" })
      {
        Require(parts[part] is not null, $"{id} breakdown format.parts has {part}.");
      }
    }

    Require(
        library.Scalar<long>("SELECT duplicate_quality_score IS NULL AND duplicate_score_breakdown IS NULL FROM file_copies WHERE id = 'file_copy_s';") == 1,
        "A minnex item of one file copy has both score columns NULL.");

    var before = library.Rows("SELECT id || '|' || COALESCE(CAST(duplicate_quality_score AS TEXT), 'null') || '|' || COALESCE(duplicate_score_breakdown, 'null') FROM file_copies ORDER BY id;");
    library.Changes.Clear();
    library.Run(library.FuseStage(), library.ItemFor(item), library.ItemFor("minnex_item_s"));
    var after = library.Rows("SELECT id || '|' || COALESCE(CAST(duplicate_quality_score AS TEXT), 'null') || '|' || COALESCE(duplicate_score_breakdown, 'null') FROM file_copies ORDER BY id;");
    Require(before.SequenceEqual(after) && library.Changes.Changes.Count == 0, "A second fusion run changes no stored score or breakdown row.");
  }

  private static void ChangingThePixelWeightAndRunningAgainFlipsTheVisualCopy()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("a", "backup/IMG_1.JPG", CopyStageTestLibrary.Capture(width: 4000, height: 3000));
    library.AddFile("b", "photos/IMG_1.JPG", CopyStageTestLibrary.Capture(width: 2000, height: 1500));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Execute("UPDATE file_copies SET size = CASE id WHEN 'file_copy_a' THEN 4800000 ELSE 1200000 END WHERE id IN ('file_copy_a', 'file_copy_b');");

    var highWeight = library.Intent.Execute(IntentTestLibrary.Request("settings.set", new { key = IntentSettings.PixelWeight, value = 1000 }, surface: "settings"));
    Require(highWeight.Derivations.Count == 0, "Setting pixelWeight queues no derivation.");
    library.Run(library.FuseStage(), library.ItemFor(item));

    Require(Canonical(library, item) == "file_copy_a|score", "With pixelWeight 1000, the larger file in backup/ is the visual copy.");
    foreach (var id in new[] { "file_copy_a", "file_copy_b" })
    {
      var weight = library.Scalar<double>("SELECT json_extract(duplicate_score_breakdown, '$.pixel.weight') FROM file_copies WHERE id = $id;", ("$id", id));
      Require(weight == 1000d, $"{id} breakdown holds pixel weight 1000; got {weight}.");
    }

    var zeroWeight = library.Intent.Execute(IntentTestLibrary.Request("settings.set", new { key = IntentSettings.PixelWeight, value = 0 }, surface: "settings"));
    Require(zeroWeight.Derivations.Count == 0, "Setting pixelWeight to 0 queues no derivation.");
    Require(Canonical(library, item) == "file_copy_a|score", "Before a new run, the visual copy does not change.");
    Require(
        library.Scalar<double>("SELECT json_extract(duplicate_score_breakdown, '$.pixel.weight') FROM file_copies WHERE id = 'file_copy_a';") == 1000d,
        "Before a new run, the stored breakdown still holds the weight it was made with.");
    Require(
        ShownFileRules.Stale(library.DatabasePath).Contains(item, StringComparer.Ordinal),
        "ShownFileRules.Stale reads the configured library weights and sees that the item would now show the other copy.");

    library.Run(library.FuseStage(), library.ItemFor(item));

    Require(Canonical(library, item) == "file_copy_b|score", "After a new run with pixelWeight 0, the smaller file in photos/ is the visual copy.");
    foreach (var id in new[] { "file_copy_a", "file_copy_b" })
    {
      var weight = library.Scalar<double>("SELECT json_extract(duplicate_score_breakdown, '$.pixel.weight') FROM file_copies WHERE id = $id;", ("$id", id));
      Require(weight == 0d, $"{id} breakdown holds pixel weight 0 after re-run; got {weight}.");
    }
  }

  private static void AChosenFileStaysWhenAWeightChanges()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("a", "backup/IMG_1.JPG", CopyStageTestLibrary.Capture(width: 4000, height: 3000));
    library.AddFile("b", "photos/IMG_1.JPG", CopyStageTestLibrary.Capture(width: 2000, height: 1500));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Execute("UPDATE file_copies SET size = CASE id WHEN 'file_copy_a' THEN 4800000 ELSE 1200000 END WHERE id IN ('file_copy_a', 'file_copy_b');");

    library.Command("showFileCopy", new { fileCopyId = "file_copy_b" }, item);
    library.Intent.Execute(IntentTestLibrary.Request("settings.set", new { key = IntentSettings.PixelWeight, value = 1000 }, surface: "settings"));
    library.Run(library.FuseStage(), library.ItemFor(item));

    Require(Canonical(library, item) == "file_copy_b|user", "The user's choice of the smaller file stays through a weight change and new run.");
    Require(
        library.Scalar<double>("SELECT json_extract(duplicate_score_breakdown, '$.pixel.weight') FROM file_copies WHERE id = 'file_copy_b';") == 1000d,
        "The stored breakdown still reflects the weights used in the run.");
  }

  /// <summary>
  /// A photo saved from a chat gets a copy of its bytes under a camera name: the copy would score higher, but the
  /// photo keeps showing its own file, as the pixels are the same. A file of other bytes that scores higher shows it,
  /// and the user's choice of the copy wins.
  /// </summary>
  private static void ACopyOfThePhotosBytesNeverShowsItInsteadOfItsFile()
  {
    using var library = new CopyStageTestLibrary();
    var saved = library.AddFile("a", "Chat/IMG-20200603-WA0001.jpg", CopyStageTestLibrary.Capture(width: 1600, height: 1200, origin: CaptureOrigins.Social), contentHash: "a1");
    library.AddFile("b", "DCIM/IMG_0001.jpg", CopyStageTestLibrary.Capture(width: 1600, height: 1200, origin: CaptureOrigins.Camera), contentHash: "a1");
    var item = Merge(library, "minnex_item_a", "minnex_item_b");

    library.Run(library.FuseStage(), saved);
    Require(Canonical(library, item) == "file_copy_a|score", "The photo keeps showing its file; a copy of its bytes never shows it instead.");

    library.AddFile("c", "DCIM/IMG_0001_full.jpg", CopyStageTestLibrary.Capture(width: 4000, height: 3000, origin: CaptureOrigins.Camera), contentHash: "c1");
    Merge(library, item, "minnex_item_c");
    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(Canonical(library, item) == "file_copy_c|score", "A bigger file of other bytes shows the photo.");

    library.Command("showFileCopy", new { fileCopyId = "file_copy_b" }, item);
    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(Canonical(library, item) == "file_copy_b|user", "The user's choice of the copy wins.");
  }

  /// <summary>
  /// Two files of the same bytes, the photo's own file and a copy that joined it: setting the shown file aside moves
  /// the photo to the copy, and the minnex item shows the copy's revision; using it again keeps the copy, as the pixels
  /// are the same. A shown file that goes missing gives way to the copy of its bytes the same way.
  /// </summary>
  private static void SetAsideOrAMissingFileMovesThePhotoToACopyOfItsBytes()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "DCIM/IMG_0001.jpg", CopyStageTestLibrary.Capture(width: 1600, height: 1200, origin: CaptureOrigins.Camera), contentHash: "a1");
    library.AddFile("b", "Backup/IMG_0001.jpg", CopyStageTestLibrary.Capture(width: 1600, height: 1200, origin: CaptureOrigins.Camera), contentHash: "a1");
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Run(library.FuseStage(), original);
    Require(Canonical(library, item) == "file_copy_a|score", "The photo shows its own file.");

    library.Command("setFileCopyAside", new { aside = true }, "file_copy_a");
    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(Canonical(library, item) == "file_copy_b|score", "With its file set aside, the photo shows the copy of its bytes.");
    Require(library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", item)) == "file_copy_revision_b", "The minnex item shows the copy's revision.");

    library.Command("setFileCopyAside", new { aside = false }, "file_copy_a");
    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(Canonical(library, item) == "file_copy_b|score", "Used again, the file does not take the photo back from the copy of its bytes.");

    library.Execute("UPDATE file_copies SET state = 'missing' WHERE id = 'file_copy_b';");
    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(Canonical(library, item) == "file_copy_a|score", "With the shown copy missing, the photo shows the file of its bytes that is there.");
    Require(library.Scalar<string>("SELECT shown_revision_id FROM minnex_items WHERE id = $id;", ("$id", item)) == "file_copy_revision_a", "The minnex item shows that file's revision.");
  }

  private static void TheCameraTimeWithAFractionBeatsAnExportAnHourOff()
  {
    using var library = new CopyStageTestLibrary();
    var camera = library.AddFile("a", "camera.jpg", CopyStageTestLibrary.Capture(time: "2021-04-02T10:15:02", subsecond: "340", width: 2000, height: 1500));
    library.AddFile("b", "export.jpg", CopyStageTestLibrary.Capture(time: "2021-04-02T09:15:02", width: 4000, height: 3000));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");

    library.Run(library.FuseStage(), camera);

    Require(Canonical(library, item) == "file_copy_b|score", "The bigger export shows the photo.");
    Require(
        library.Scalar<string>("SELECT captured_at_local || '|' || captured_at_from FROM effective_values WHERE minnex_item_id = $id;", ("$id", item))
            == "2021-04-02T10:15:02.340|file_copy_a",
        "The camera time with a real fraction wins over the export's time an hour off, and names the camera file.");
    Require(
        library.Scalar<string>("SELECT json_extract(provenance, '$.capturedAt.rule') FROM effective_values WHERE minnex_item_id = $id;", ("$id", item)) == "camera_time",
        "The rule says the time came from a camera file.");
  }

  private static void FourCopiesOfOnePictureTakeTheOldestTime()
  {
    // One picture found as a file without camera data, two Picasa re-saves and a Facebook save with only a date: every
    // time is one an app wrote, and the oldest one wins, whichever file shows the photo.
    using var library = new CopyStageTestLibrary();
    var plain = library.AddFile(
        "a",
        "Downloads/image-upload-126-719203.jpg",
        CopyStageTestLibrary.Capture(time: "2010-01-24T18:28:49", width: 800, height: 600, origin: CaptureOrigins.None, make: null, model: null));
    library.AddFile(
        "b",
        "Picasa/2013-July-05_22-15-09.000_800x600.jpg",
        CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", width: 800, height: 600, origin: CaptureOrigins.None, make: null, model: null));
    library.AddFile(
        "c",
        "Google Photos/IMG_0412.jpg",
        CopyStageTestLibrary.Capture(time: "2013-07-05T22:16:25", width: 1600, height: 1200, origin: CaptureOrigins.None, make: null, model: null));
    library.AddFile(
        "d",
        "Facebook/10151234_n.jpg",
        CopyStageTestLibrary.Capture(time: "2013-12-18T00:00:00", precision: CapturePrecision.Date, width: 604, height: 453, origin: CaptureOrigins.Social, make: null, model: null));
    var item = Merge(library, "minnex_item_a", "minnex_item_b", "minnex_item_c", "minnex_item_d");

    library.Run(library.FuseStage(), plain);

    Require(Canonical(library, item) == "file_copy_c|score", "The biggest file shows the photo.");
    Require(
        library.Scalar<string>("SELECT captured_at_local || '|' || captured_at_from FROM effective_values WHERE minnex_item_id = $id;", ("$id", item))
            == "2010-01-24T18:28:49|file_copy_a",
        "The oldest time of the four files is the photo's time.");
    Require(
        library.Scalar<string>("SELECT json_extract(provenance, '$.capturedAt.rule') FROM effective_values WHERE minnex_item_id = $id;", ("$id", item)) == "earliest_time",
        "The rule says the oldest time of the files won.");
  }

  private static void APreciseGpsBeatsAStandInPosition()
  {
    using var library = new CopyStageTestLibrary();
    var first = library.AddFile("a", "a.jpg", CopyStageTestLibrary.Capture(width: 4000, height: 3000), new ResolvedValuesSeed(Latitude: 50.0, Longitude: 10.0));
    library.AddFile("b", "b.jpg", CopyStageTestLibrary.Capture(width: 2000, height: 1500), new ResolvedValuesSeed(Latitude: 50.12345, Longitude: 10.54321));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");

    library.Run(library.FuseStage(), first);

    Require(
        library.Scalar<string>("SELECT latitude || '|' || longitude || '|' || location_from || '|' || location_stand_in FROM effective_values WHERE minnex_item_id = $id;", ("$id", item))
            == "50.12345|10.54321|file_copy_b|0",
        "A precise position of another copy wins over the shown copy's stand-in position.");
    Require(library.Scalar<string>("SELECT latitude || '|' || longitude FROM minnex_items WHERE id = $id;", ("$id", item)) == "50.12345|10.54321", "The merged GPS is the minnex item's.");
  }

  private static void TheUsersChoicesWinAndPutBackRestoresTheLibrarysOwn()
  {
    using var library = new CopyStageTestLibrary();
    var first = library.AddFile("a", "a.jpg", CopyStageTestLibrary.Capture(width: 4000, height: 3000), new ResolvedValuesSeed(Latitude: 60.1, Longitude: 5.1));
    library.AddFile("b", "b.jpg", CopyStageTestLibrary.Capture(width: 1600, height: 1200, origin: CaptureOrigins.Social));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Run(library.FuseStage(), first);

    var shown = library.Command("showFileCopy", new { fileCopyId = "file_copy_b" }, item);
    library.Command("setCaptureTime", new { at = "2019-12-24T18:00:00" }, item);
    library.Command("setPlace", new { location = new { lat = 61.5, lon = 7.25 } }, item);
    library.Run(library.FuseStage(), library.ItemFor(item));

    Require(Canonical(library, item) == "file_copy_b|user", "The user's choice shows the photo.");
    Require(library.Scalar<string>("SELECT width || 'x' || height FROM minnex_items WHERE id = $id;", ("$id", item)) == "4000x3000", "The pixel size stays the larger file's while the user shows the smaller one.");
    Require(
        library.Scalar<string>("SELECT captured_at_local || '|' || captured_at_precision || '|' || captured_at_source FROM effective_values WHERE minnex_item_id = $id;", ("$id", item))
            == "2019-12-24T18:00:00|datetime|user",
        "The user's time is the effective time.");
    Require(
        library.Scalar<string>("SELECT latitude || '|' || longitude || '|' || location_source FROM effective_values WHERE minnex_item_id = $id;", ("$id", item)) == "61.5|7.25|user",
        "The user's place wins over the camera's GPS.");
    Require(library.Scalar<string>("SELECT latitude FROM minnex_items WHERE id = $id;", ("$id", item)) == "60.1", "The GPS stays the minnex item's merged value.");

    library.Command("setRoughDate", new { precision = "season", year = 1987, season = "summer" }, item);
    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(
        library.Scalar<string>("SELECT captured_at_local || '|' || captured_at_precision || '|' || json_extract(rough_date, '$.season') FROM effective_values WHERE minnex_item_id = $id;", ("$id", item))
            == "1987-07-15T12:00:00|season|summer",
        "A rough date orders the item at its representative moment and keeps what the user said.");

    library.Command("undo", new { changeSetId = shown.ChangeSetId });
    library.Command("clearCaptureTime", null, item);
    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(Canonical(library, item) == "file_copy_a|score", "Putting back the choice lets the library choose again.");
    Require(
        library.Scalar<string>("SELECT captured_at_source FROM effective_values WHERE minnex_item_id = $id;", ("$id", item)) == "camera",
        "Clearing the time gives the files' time back.");
  }

  private static void ANearIdenticalLookAlikeLendsItsCameraTime()
  {
    using var library = new CopyStageTestLibrary();
    var standIn = library.AddFile("a", "export/a.jpg", CopyStageTestLibrary.Capture(time: "2018-07-14T16:00:00", standIn: true, precision: CapturePrecision.Date, momentFromTime: false));
    var fileDate = library.AddFile("b", "copied/b.jpg", CopyStageTestLibrary.Capture(time: "2022-01-05T08:30:00", source: CaptureTimeSource.FileDate, origin: CaptureOrigins.None, make: null, model: null));
    var faraway = library.AddFile("c", "copied/c.jpg", CopyStageTestLibrary.Capture(time: "2022-01-05T08:31:00", source: CaptureTimeSource.FileDate, origin: CaptureOrigins.None, make: null, model: null));
    var lender = library.AddFile("d", "DCIM/d.jpg", CopyStageTestLibrary.Capture(time: "2018-07-14T11:22:33", subsecond: "5"));
    library.SetSimilar("minnex_item_a", 1, ("minnex_item_d", 0.96f));
    library.SetSimilar("minnex_item_b", 1, ("minnex_item_d", 0.98f));
    library.SetSimilar("minnex_item_c", 1, ("minnex_item_d", 0.96f));
    library.SetSimilar("minnex_item_d", 1, ("minnex_item_b", 0.98f), ("minnex_item_a", 0.96f), ("minnex_item_c", 0.96f));

    // The look-alike is fused in the same pass: the items read its fresh camera time.
    library.Run(library.FuseStage(), standIn, fileDate, faraway, lender);

    Require(
        library.Scalar<string>("SELECT captured_at_local || '|' || captured_at_source || '|' || captured_at_from FROM effective_values WHERE minnex_item_id = 'minnex_item_a';")
            == "2018-07-14T11:22:33.5|copy|minnex_item_d",
        "A stand-in time takes the camera time of a look-alike at 0.95 or more taken the same day.");
    Require(
        library.Scalar<string>("SELECT captured_at_local || '|' || captured_at_source FROM effective_values WHERE minnex_item_id = 'minnex_item_b';") == "2018-07-14T11:22:33.5|copy",
        "A file date takes the camera time of a look-alike at 0.97 or more on any day.");
    Require(
        library.Scalar<string>("SELECT captured_at_source FROM effective_values WHERE minnex_item_id = 'minnex_item_c';") == "file_date",
        "A file date keeps its own time from a look-alike under 0.97 on another day.");
    Require(
        library.Scalar<string>("SELECT json_extract(provenance, '$.lentTime.minnexItemId') FROM effective_values WHERE minnex_item_id = 'minnex_item_a';") == "minnex_item_d",
        "The provenance names the look-alike that lent the time.");
    using (var connection = library.Open())
    using (var ctx = new IntentSqlContext(connection))
    {
      Require(library.Evidence.CopyTime(ctx, "minnex_item_a") == new IntentCopyTime("minnex_item_d", "2018-07-14T11:22:33"), "The evidence of the lent time names the look-alike and the time.");
      Require(library.Evidence.CopyTime(ctx, "minnex_item_d") is null, "An item with its own camera time took nothing from a look-alike.");
    }

    // A look-alike fused later lends its time to the items of its group that can take one.
    using var later = new CopyStageTestLibrary();
    var borrower = later.AddFile("a", "export/a.jpg", CopyStageTestLibrary.Capture(time: "2018-07-14T16:00:00", standIn: true, precision: CapturePrecision.Date, momentFromTime: false));
    later.Run(later.FuseStage(), borrower);
    Require(later.Scalar<string>("SELECT captured_at_source FROM effective_values WHERE minnex_item_id = 'minnex_item_a';") == "camera", "Alone, the stand-in keeps its day.");
    var arriving = later.AddFile("d", "DCIM/d.jpg", CopyStageTestLibrary.Capture(time: "2018-07-14T11:22:33"));
    later.SetSimilar("minnex_item_a", 4, ("minnex_item_d", 0.96f));
    later.SetSimilar("minnex_item_d", 4, ("minnex_item_a", 0.96f));
    later.Run(later.FuseStage(), arriving);
    Require(
        later.Scalar<string>("SELECT captured_at_source || '|' || captured_at_from FROM effective_values WHERE minnex_item_id = 'minnex_item_a';") == "copy|minnex_item_d",
        "The borrower of the arriving look-alike's group takes its time without a work item of its own.");
  }

  private static void ALookAlikeTimeHonoursNotThisTimeAndKeepDateOnly()
  {
    using var library = new CopyStageTestLibrary();
    var standIn = library.AddFile("a", "export/a.jpg", CopyStageTestLibrary.Capture(time: "2018-07-14T16:00:00", standIn: true, precision: CapturePrecision.Date, momentFromTime: false));
    var kept = library.AddFile("b", "export/b.jpg", CopyStageTestLibrary.Capture(time: "2018-07-14T16:00:00", standIn: true, precision: CapturePrecision.Date, momentFromTime: false));
    var lender = library.AddFile("d", "DCIM/d.jpg", CopyStageTestLibrary.Capture(time: "2018-07-14T11:22:33"));
    library.SetSimilar("minnex_item_a", 1, ("minnex_item_d", 0.96f));
    library.SetSimilar("minnex_item_b", 1, ("minnex_item_d", 0.96f));
    library.Run(library.FuseStage(), standIn, kept, lender);
    Require(library.Scalar<string>("SELECT captured_at_source FROM effective_values WHERE minnex_item_id = 'minnex_item_a';") == "copy", "The look-alike lends its time.");

    library.Command("rejectCopyTime", null, "minnex_item_a");
    library.Command("keepDateOnly", null, "minnex_item_b");
    library.Run(library.FuseStage(), library.ItemFor("minnex_item_a"), library.ItemFor("minnex_item_b"));

    Require(
        library.Scalar<string>("SELECT captured_at_local || '|' || captured_at_precision || '|' || captured_at_source FROM effective_values WHERE minnex_item_id = 'minnex_item_a';")
            == "2018-07-14|date|camera",
        "\"Not this time\" puts back the item's own day.");
    Require(
        library.Scalar<string>("SELECT captured_at_local || '|' || captured_at_source || '|' || keep_date_only FROM effective_values WHERE minnex_item_id = 'minnex_item_b';")
            == "2018-07-14T11:22:33|copy|1",
        "Keeping the date only marks the item and changes neither its time nor where the time came from.");
    Require(
        library.Scalar<string>("SELECT rejected_source_minnex_item_id || '|' || rejected_value FROM item_time_rejections WHERE minnex_item_id = 'minnex_item_a';") == "minnex_item_d|2018-07-14T11:22:33",
        "The rejection records the look-alike and the time it lent, from the stage's evidence.");
  }

  private static void ACaptureRoleWithoutItsPartnerIsDropped()
  {
    using var library = new CopyStageTestLibrary();
    var raw = library.AddFile("a", "IMG_1.CR2", CopyStageTestLibrary.Capture(format: "cr2", kind: CaptureProfiles.RawKind));
    library.AddFile("b", "IMG_1.JPG", CopyStageTestLibrary.Capture());
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Execute("UPDATE file_copies SET capture_role = 'raw_source' WHERE id = 'file_copy_a';");
    library.Execute("UPDATE file_copies SET capture_role = 'processed_still' WHERE id = 'file_copy_b';");
    library.Run(library.FuseStage(), raw);
    Require(Canonical(library, item) == "file_copy_b|score", "The processed still shows a RAW pair.");
    Require(
        library.Scalar<string>("SELECT preservation_file_copy_id || '|' || shown_file_count || '|' || format_count FROM effective_values WHERE minnex_item_id = $id;", ("$id", item))
            == "file_copy_a|1|1",
        "The RAW is the richest source; it does not count in the tile's count or its formats.");

    using (var picture = CopyStageTestLibrary.Scene(600, 400, seed: 21))
    {
      library.SetTier("a", picture);
    }

    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(Canonical(library, item) == "file_copy_b|score", "A RAW whose previews are smaller than its still's leaves the still shown.");

    using (var picture = CopyStageTestLibrary.Scene(1024, 683, seed: 21))
    {
      library.SetTier("a", picture);
    }

    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(Canonical(library, item) == "file_copy_b|score", "A RAW of a pair leaves its still shown, also with previews as large.");
    Require(
        library.Scalar<string>("SELECT preservation_file_copy_id || '|' || shown_file_count FROM effective_values WHERE minnex_item_id = $id;", ("$id", item)) == "file_copy_a|1",
        "The RAW is still its richest source and still not counted.");

    library.Command("splitFileCopy", new { fileCopyId = "file_copy_b" }, item);
    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(Canonical(library, item) == "file_copy_a|score", "The RAW alone shows its photo once its processed still is split off.");
    Require(library.Scalar<string>("SELECT capture_role FROM file_copies WHERE id = 'file_copy_a';") is null, "The RAW's role goes with its partner.");
  }

  /// <summary>
  /// A library whose photos were merged by older rules (a RAW of a pair showed it once its previews were as large as its
  /// still's, and a copy saved again showed in place of its original when it was found first) asks once to merge again
  /// the photos these rules give another shown file, as the library's own work for new rules; merged again, each shows
  /// the file these rules choose and asks its picture steps to read it. A photo whose file the user chose, a RAW pair
  /// that shows its still, a photo whose file written first is a copy saved smaller under the original's size, and
  /// photos whose other file is only as rich as the one shown are left as they are: among them an original whose copy an
  /// app saved again at a lower quality, and wrote first by giving it the time the photo was taken.
  /// </summary>
  private static void APhotoMergedByOlderRulesIsMergedAgainOnceToShowItsRicherFile()
  {
    using var library = new CopyStageTestLibrary();
    FileCopyCapture Raw() => CopyStageTestLibrary.Capture(format: "cr2", kind: CaptureProfiles.RawKind);
    void Tier(string key, int width, int height)
    {
      using var picture = CopyStageTestLibrary.Scene(width, height, seed: 31);
      library.SetTier(key, picture);
    }

    // The RAW joined the photo of its still, which keeps its id and shows the still as older rules chose.
    void Pair(string still, string raw, int rawPreview)
    {
      library.AddFile(still, $"IMG_{still}.JPG", CopyStageTestLibrary.Capture());
      library.AddFile(raw, $"IMG_{still}.CR2", Raw());
      Merge(library, $"minnex_item_{still}", $"minnex_item_{raw}");
      library.Execute("UPDATE file_copies SET capture_role = 'processed_still' WHERE id = $id;", ("$id", $"file_copy_{still}"));
      library.Execute("UPDATE file_copies SET capture_role = 'raw_source' WHERE id = $id;", ("$id", $"file_copy_{raw}"));
      Tier(still, 1024, 683);
      Tier(raw, rawPreview, rawPreview * 2 / 3);
    }

    Pair("a", "b", 1024);
    Pair("e", "f", 1024);
    Pair("g", "h", 600);
    // Older rules showed the RAW of a pair whose previews were as large as its still's.
    Pair("p", "q", 1024);
    library.MinnexItems.SetCanonicalCopy("minnex_item_p", "file_copy_q");
    library.Command("showFileCopy", new { fileCopyId = "file_copy_e" }, "minnex_item_e");
    // Two equally good files of as many bytes: the one found first shows, though the other was written first.
    library.AddFile("c", "Export/IMG_0003.JPG", CopyStageTestLibrary.Capture());
    library.AddFile("d", "DCIM/IMG_0003.JPG", CopyStageTestLibrary.Capture());
    Merge(library, "minnex_item_c", "minnex_item_d");
    library.Execute("UPDATE file_copies SET modified_time = CASE id WHEN 'file_copy_c' THEN 2000 ELSE 1000 END WHERE id IN ('file_copy_c', 'file_copy_d');");
    // A copy saved smaller that kept the original's size in its metadata and was written first: its preview shows it is smaller.
    library.AddFile("i", "DCIM/IMG_0009.JPG", CopyStageTestLibrary.Capture());
    library.AddFile("j", "Sent/IMG_0009.JPG", CopyStageTestLibrary.Capture());
    Merge(library, "minnex_item_i", "minnex_item_j");
    library.Execute("UPDATE file_copies SET modified_time = CASE id WHEN 'file_copy_i' THEN 2000 ELSE 1000 END WHERE id IN ('file_copy_i', 'file_copy_j');");
    Tier("i", 1024, 768);
    Tier("j", 640, 480);
    // An app saved the photo again at the same size and a lower quality (Q=80, 0.89 MB against the original's Q=93,
    // 1.34 MB), and gave its copy the time the photo was taken, so it was written two hours before the original.
    FileCopyCapture Saved() => CopyStageTestLibrary.Capture(origin: CaptureOrigins.Social);
    library.AddFile("k", "Instagram/IMG_7196.JPG", Saved());
    library.AddFile("l", "Instagram/2015-07-15_21.53.18.jpg", Saved());
    Merge(library, "minnex_item_k", "minnex_item_l");
    library.Execute("UPDATE file_copies SET size = CASE id WHEN 'file_copy_k' THEN 1340000 ELSE 890000 END, modified_time = CASE id WHEN 'file_copy_k' THEN 72000000000 ELSE 1000 END WHERE id IN ('file_copy_k', 'file_copy_l');");
    // A copy saved again at a lower quality was found first and shows; its original was written before it.
    library.AddFile("m", "Shared/IMG_0012_sent.JPG", CopyStageTestLibrary.Capture());
    library.AddFile("n", "DCIM/IMG_0012.JPG", CopyStageTestLibrary.Capture());
    Merge(library, "minnex_item_m", "minnex_item_n");
    library.Execute("UPDATE file_copies SET size = CASE id WHEN 'file_copy_m' THEN 2000000 ELSE 5000000 END, modified_time = CASE id WHEN 'file_copy_m' THEN 2000 ELSE 1000 END WHERE id IN ('file_copy_m', 'file_copy_n');");
    var shown = library.Rows("SELECT id || '=' || canonical_file_copy_id FROM minnex_items WHERE state = 'active' ORDER BY id;");
    Require(
        shown.SequenceEqual(new[] { "minnex_item_a=file_copy_a", "minnex_item_c=file_copy_c", "minnex_item_e=file_copy_e", "minnex_item_g=file_copy_g", "minnex_item_i=file_copy_i", "minnex_item_k=file_copy_k", "minnex_item_m=file_copy_m", "minnex_item_p=file_copy_q" }),
        $"Each photo shows the file older rules chose; got {string.Join(", ", shown)}.");

    var asked = ShownFileRules.RequestStale(library.DatabasePath, library.Derivations);

    Require(asked == 2, $"The two photos these rules show another file of are asked for; {asked} were.");
    var request = library.Derivations.Take(_ => false).SingleOrDefault(batch => batch.Derivation == EngineDerivationRequests.ShownFiles);
    Require(
        request is not null && request.MinnexItemIds.SequenceEqual(new[] { "minnex_item_m", "minnex_item_p" }) && request.Reason.Kind == "rules" && request.Reason.RulesName == "shown_files" && request.Reason.RulesVersion == ShownFileRules.Version,
        $"They are merged again as the library's own work for new rules, which Activity names; asked for {string.Join(", ", request?.MinnexItemIds ?? Array.Empty<string>())}.");
    Require(ShownFileRules.RequestStale(library.DatabasePath, library.Derivations) == 0 && library.Derivations.Take(_ => false).Count == 0, "A library brought to these rules asks for nothing at its next start.");

    library.Run(library.FuseStage(), library.ItemFor("minnex_item_m"), library.ItemFor("minnex_item_p"));
    Require(Canonical(library, "minnex_item_p") == "file_copy_p|score", "Merged again, the RAW pair shows its still.");
    Require(Canonical(library, "minnex_item_m") == "file_copy_n|score", "Merged again, the photo shows the original its file was saved again from.");
    var pixels = library.Derivations.Take(_ => false).SingleOrDefault(batch => batch.Derivation == EngineDerivationRequests.PixelProducts);
    Require(pixels is not null && pixels.MinnexItemIds.SequenceEqual(new[] { "minnex_item_m", "minnex_item_p" }), "Their picture steps read the file each shows now.");
    library.Run(library.FuseStage(), library.ItemFor("minnex_item_a"), library.ItemFor("minnex_item_c"), library.ItemFor("minnex_item_e"), library.ItemFor("minnex_item_g"), library.ItemFor("minnex_item_i"), library.ItemFor("minnex_item_k"));
    Require(Canonical(library, "minnex_item_e") == "file_copy_e|user" && Canonical(library, "minnex_item_g") == "file_copy_g|score", "The file the user chose, and the still of a RAW with smaller previews, stay shown.");
    Require(Canonical(library, "minnex_item_a") == "file_copy_a|score", "The still of a RAW pair stays shown, though the RAW's previews are as large.");
    Require(Canonical(library, "minnex_item_i") == "file_copy_i|score", "A copy whose preview shows it is smaller never shows the photo for being written first.");
    Require(Canonical(library, "minnex_item_c") == "file_copy_c|score", "Of two equally good files the one shown stays shown, though the other was written first.");
    Require(Canonical(library, "minnex_item_k") == "file_copy_k|score", "The original stays shown, though the copy an app saved again at a lower quality was written first.");
    Require(library.Derivations.Take(_ => false).All(batch => batch.Derivation != EngineDerivationRequests.PixelProducts), "Merging them again asks no picture step to read them.");
  }

  /// <summary>
  /// Each merged value comes from the file copy that has it best, by a rule of its own: a change of the file that shows
  /// the photo changes none of them, and their sources stay the same.
  /// </summary>
  private static void ChangingTheShownFileChangesNoMergedValue()
  {
    using var library = new CopyStageTestLibrary();
    var first = library.AddFile(
        "a",
        "DCIM/IMG_0001.JPG",
        CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", width: 4000, height: 3000, make: "Canon", model: "EOS 5D"),
        new ResolvedValuesSeed(Latitude: 59.91234, Longitude: 10.75012, Lens: "EF 24-70", Title: "Harbour", Keywords: new[] { "oslo" }, Aperture: 2.8, Orientation: 1));
    library.AddFile(
        "b",
        "Export/IMG_0001.jpg",
        CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", width: 1600, height: 1200, make: "Canon Inc.", model: "Canon EOS 5D Mark IV"),
        new ResolvedValuesSeed(Latitude: 60.39123, Longitude: 5.32415, Lens: "EF 24-70mm f/2.8L II USM", Title: "Oslo harbour", Description: "Evening", Keywords: new[] { "harbour", "oslo" }, Aperture: 4.0, ExposureTime: 0.004, Iso: 400, FocalLength: 50, FlashFired: 0, Orientation: 6));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Run(library.FuseStage(), first);
    Require(Canonical(library, item) == "file_copy_a|score", "The larger file shows the photo.");

    string Values() => library.Scalar<string>(
        """
        SELECT json_array(m.captured_at, m.captured_at_precision, m.captured_at_timezone, m.latitude, m.longitude, m.altitude,
                          m.camera_make, m.camera_model, m.lens_model, m.width, m.height, m.duration_seconds, m.orientation,
                          m.title, m.description, m.keywords, m.aperture, m.exposure_time, m.iso, m.focal_length, m.flash_fired)
               || json_remove(json(e.provenance), '$.canonical')
        FROM minnex_items AS m JOIN effective_values AS e ON e.minnex_item_id = m.id WHERE m.id = $id;
        """,
        ("$id", item))!;

    var before = Values();
    Require(
        library.Scalar<string>("SELECT camera_make || '|' || camera_model || '|' || lens_model FROM minnex_items WHERE id = $id;", ("$id", item)) == "Canon Inc.|Canon EOS 5D Mark IV|EF 24-70mm f/2.8L II USM",
        "Camera and lens come from the file with the longer texts, not the one shown.");
    library.Command("showFileCopy", new { fileCopyId = "file_copy_b" }, item);
    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(Canonical(library, item) == "file_copy_b|user", "The user shows the other file.");
    var after = Values();
    Require(after == before, $"No merged value and no source changes with the file shown; before {before}, after {after}.");
  }

  /// <summary>The pixel size and orientation are the ones of the file the show score picks, whichever file the user shows.</summary>
  private static void ThePixelSizeStaysWhenTheUserShowsASmallerFile()
  {
    using var library = new CopyStageTestLibrary();
    var large = library.AddFile("a", "DCIM/IMG_0001.JPG", CopyStageTestLibrary.Capture(width: 4000, height: 3000), new ResolvedValuesSeed(Orientation: 6));
    library.AddFile("b", "Sent/IMG_0001.JPG", CopyStageTestLibrary.Capture(width: 1600, height: 1200), new ResolvedValuesSeed(Orientation: 1));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Run(library.FuseStage(), large);

    library.Command("showFileCopy", new { fileCopyId = "file_copy_b" }, item);
    library.Run(library.FuseStage(), library.ItemFor(item));

    Require(Canonical(library, item) == "file_copy_b|user", "The user shows the smaller file.");
    Require(
        library.Scalar<string>("SELECT width || 'x' || height || '|' || orientation FROM minnex_items WHERE id = $id;", ("$id", item)) == "4000x3000|6",
        "The pixel size and orientation stay the large file's.");
    Require(
        library.Scalar<string>("SELECT json_extract(provenance, '$.pixelSize.fileCopyId') || '|' || json_extract(provenance, '$.pixelSize.rule') FROM effective_values WHERE minnex_item_id = $id;", ("$id", item))
            == "file_copy_a|highest_quality",
        "The provenance names the large file as the source of the pixel size.");
  }

  /// <summary>A Live Photo is a still: its clip never gives it a duration. A video alone gives its own.</summary>
  private static void ALivePhotoTakesNoDurationFromItsClip()
  {
    using var library = new CopyStageTestLibrary();
    var still = library.AddFile("a", "DCIM/IMG_0412.HEIC", CopyStageTestLibrary.Capture(contentId: "LIVE-1"));
    library.AddFile("b", "DCIM/IMG_0412.MOV", CopyStageTestLibrary.Capture(format: "mov", kind: CaptureProfiles.VideoKind, width: 1440, height: 1080, contentId: "LIVE-1"), new ResolvedValuesSeed(DurationSeconds: 2.8));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Execute("UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_a';");
    library.Execute("UPDATE file_copies SET capture_role = 'motion_clip' WHERE id = 'file_copy_b';");
    library.Run(library.FuseStage(), still);
    Require(
        library.Scalar<long>("SELECT m.duration_seconds IS NULL AND json_type(e.provenance, '$.duration') IS NULL FROM minnex_items AS m JOIN effective_values AS e ON e.minnex_item_id = m.id WHERE m.id = $id;", ("$id", item)) == 1,
        "A Live Photo has no duration and no source for one.");

    var video = library.AddFile("c", "DCIM/IMG_0500.MOV", CopyStageTestLibrary.Capture(format: "mov", kind: CaptureProfiles.VideoKind, width: 1920, height: 1080), new ResolvedValuesSeed(DurationSeconds: 12.5));
    library.Run(library.FuseStage(), video);
    Require(
        library.Scalar<string>("SELECT m.duration_seconds || '|' || json_extract(e.provenance, '$.duration.fileCopyId') || '|' || json_extract(e.provenance, '$.duration.rule') FROM minnex_items AS m JOIN effective_values AS e ON e.minnex_item_id = m.id WHERE m.id = 'minnex_item_c';")
            == "12.5|file_copy_c|highest_quality",
        "A video alone gives its duration and names its source.");
  }

  /// <summary>
  /// The five camera settings come as one set from the file that has the most of them; of files with as many, the file
  /// first by show score gives them. The file shown has no say.
  /// </summary>
  private static void TheCameraSettingsComeAsOneSetFromTheFileWithTheMostOfThem()
  {
    using (var library = new CopyStageTestLibrary())
    {
      var shown = library.AddFile("a", "DCIM/IMG_0001.JPG", CopyStageTestLibrary.Capture(width: 4000, height: 3000), new ResolvedValuesSeed(Aperture: 2.8));
      library.AddFile("b", "Export/IMG_0001.jpg", CopyStageTestLibrary.Capture(width: 1600, height: 1200), new ResolvedValuesSeed(Aperture: 4.0, ExposureTime: 0.004, Iso: 400));
      var item = Merge(library, "minnex_item_a", "minnex_item_b");
      library.Run(library.FuseStage(), shown);
      Require(Canonical(library, item) == "file_copy_a|score", "The larger file shows the photo.");
      Require(
          library.Scalar<string>("SELECT aperture || '|' || exposure_time || '|' || iso || '|' || COALESCE(focal_length, '-') || '|' || COALESCE(flash_fired, '-') FROM minnex_items WHERE id = $id;", ("$id", item))
              == "4.0|0.004|400|-|-",
          "The settings come as one set from the file with the most of them.");
      Require(
          library.Scalar<string>("SELECT json_extract(provenance, '$.cameraSettings.fileCopyId') || '|' || json_extract(provenance, '$.cameraSettings.rule') FROM effective_values WHERE minnex_item_id = $id;", ("$id", item))
              == "file_copy_b|most_settings",
          "The provenance names the file the settings came from.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      var large = library.AddFile("a", "DCIM/IMG_0001.JPG", CopyStageTestLibrary.Capture(width: 4000, height: 3000), new ResolvedValuesSeed(Aperture: 2.8, Iso: 100));
      library.AddFile("b", "Export/IMG_0001.jpg", CopyStageTestLibrary.Capture(width: 1600, height: 1200), new ResolvedValuesSeed(Aperture: 4.0, ExposureTime: 0.004));
      var item = Merge(library, "minnex_item_a", "minnex_item_b");
      library.Run(library.FuseStage(), large);
      library.Command("showFileCopy", new { fileCopyId = "file_copy_b" }, item);
      library.Run(library.FuseStage(), library.ItemFor(item));
      Require(
          library.Scalar<string>("SELECT aperture || '|' || COALESCE(exposure_time, '-') || '|' || iso FROM minnex_items WHERE id = $id;", ("$id", item)) == "2.8|-|100",
          "Of files with as many settings, the file first by show score gives all of them, though the user shows the other.");
    }
  }

  /// <summary>Titles and keywords are read in the order the files were found, whichever file shows the photo.</summary>
  private static void KeywordsAndTitlesKeepTheirOrderWhenTheShownFileChanges()
  {
    using var library = new CopyStageTestLibrary();
    var found = library.AddFile("a", "DCIM/IMG_0001.JPG", CopyStageTestLibrary.Capture(width: 1600, height: 1200), new ResolvedValuesSeed(Title: "Abc", Keywords: new[] { "oslo", "sunset" }));
    library.AddFile("b", "Export/IMG_0001.jpg", CopyStageTestLibrary.Capture(width: 4000, height: 3000), new ResolvedValuesSeed(Title: "Xyz", Keywords: new[] { "vacation", "oslo" }));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Run(library.FuseStage(), found);
    Require(Canonical(library, item) == "file_copy_b|score", "The larger file shows the photo.");

    string Texts() => library.Scalar<string>("SELECT title || '|' || keywords FROM minnex_items WHERE id = $id;", ("$id", item))!;
    Require(Texts() == "Abc|[\"oslo\",\"sunset\",\"vacation\"]", $"The title and keywords of the file found first come first; got {Texts()}.");
    library.Command("showFileCopy", new { fileCopyId = "file_copy_a" }, item);
    library.Run(library.FuseStage(), library.ItemFor(item));
    Require(Canonical(library, item) == "file_copy_a|user", "The user shows the other file.");
    Require(Texts() == "Abc|[\"oslo\",\"sunset\",\"vacation\"]", $"The title and keywords stay as they were; got {Texts()}.");
  }

  private static void AnItemChangedSinceThePassReadItRunsAgain()
  {
    using var library = new CopyStageTestLibrary();
    var first = library.AddFile("a", "a.jpg", CopyStageTestLibrary.Capture());
    library.AddFile("b", "b.jpg", CopyStageTestLibrary.Capture(width: 1000, height: 750));
    var stage = library.FuseStage();
    var context = new StageLaneContext(library.DatabasePath, CopyStageTestLibrary.JobId, "subtask", stage.StageId, PipelineExecutionClass.ConvergenceSweep, System.Text.Json.JsonDocument.Parse("{}").RootElement, 0, (_, _) => { });
    using var lane = stage.OpenLane(context);
    var commit = lane.ExecuteBatch(new[] { first }, CancellationToken.None);

    // Between the pass and its commit the minnex items merge.
    library.MinnexItems.Merge("minnex_item_a", "minnex_item_b", "test");
    using var connection = library.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var results = commit(command);
    transaction.Commit();

    Require(results.Count == 0, "A pass whose item changed before its commit writes nothing and gives no result, so the item runs again.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM effective_values;") == 0, "Nothing was written for the changed item.");
    library.Run(stage, first);
    Require(library.Scalar<long>("SELECT shown_file_count FROM effective_values WHERE minnex_item_id = 'minnex_item_a';") == 2, "The next run fuses the merged item.");
  }

  /// <summary>
  /// A photo takes one file name from the names of all its files, without the extension: a name without a rename marker
  /// before a name with one, else the file found first; the files keep their own paths, and the file shown has no say.
  /// </summary>
  private static void TheFileNameWithoutARenameMarkerIsThePhotosFileName()
  {
    using var library = new CopyStageTestLibrary();
    var numbered = TwoFiles(library, "n", "a/IMG_1234 (1).jpg", "b/IMG_1234.jpg");
    var copied = TwoFiles(library, "c", "Copy of IMG_1234.JPG", "IMG_1234.JPG");
    var alone = library.AddFile("o1", "IMG_1234 (1).jpg", CopyStageTestLibrary.Capture());
    var plain = TwoFiles(library, "p", "Beach-day.jpg", "Day/IMG_1234.jpg");
    var paths = Paths(library);

    library.Run(library.FuseStage(), library.ItemFor(numbered), library.ItemFor(copied), alone, library.ItemFor(plain));

    Require(FileName(library, numbered) == "IMG_1234|file_copy_n2|rule:no_rename_marker", $"A numbered suffix gives way to the name without one; got {FileName(library, numbered)}.");
    Require(FileName(library, copied) == "IMG_1234|file_copy_c2|rule:no_rename_marker", $"A copy prefix gives way to the name without one; got {FileName(library, copied)}.");
    Require(FileName(library, "minnex_item_o1") == "IMG_1234 (1)|file_copy_o1|rule:rename_marker", $"A photo whose files all carry a marker keeps it; got {FileName(library, "minnex_item_o1")}.");
    Require(FileName(library, plain) == "Beach-day|file_copy_p1|rule:no_rename_marker", $"Of two names without a marker the file found first gives it; got {FileName(library, plain)}.");
    Require(
        library.Scalar<string>("SELECT json_extract(provenance, '$.fileName.revisionId') FROM effective_values WHERE minnex_item_id = $id;", ("$id", numbered))
            == library.Scalar<string>("SELECT active_revision_id FROM file_copies WHERE id = 'file_copy_n2';"),
        "The provenance names the revision of the file the name came from.");
    Require(Paths(library) == paths, "Fusion writes no path, folder key or name key of a file.");

    var before = FileName(library, numbered);
    var other = OtherFile(library, numbered);
    library.Command("showFileCopy", new { fileCopyId = other }, numbered);
    library.Run(library.FuseStage(), library.ItemFor(numbered));
    Require(Canonical(library, numbered) == $"{other}|user", "The user shows the other file.");
    Require(FileName(library, numbered) == before, $"The file shown changes neither the name nor its source; before {before}, after {FileName(library, numbered)}.");
  }

  /// <summary>
  /// A photo takes one folder from the folders of all its files: the folder of the file found first, the root of the
  /// source folder included. A photo not merged yet has neither a file name nor a folder.
  /// </summary>
  private static void ThePhotosFolderComesFromItsFiles()
  {
    using var library = new CopyStageTestLibrary();
    var root = TwoFiles(library, "r", "x.jpg", "y.jpg");
    var trips = TwoFiles(library, "t", "Trips/2019 Rome/a.jpg", "Backup/b.jpg");
    var mixed = TwoFiles(library, "m", "c.jpg", "Album/d.jpg");
    library.AddFile("u1", "Loose/e.jpg", CopyStageTestLibrary.Capture());
    var paths = Paths(library);

    library.Run(library.FuseStage(), library.ItemFor(root), library.ItemFor(trips), library.ItemFor(mixed));

    Require(Folder(library, root) == "|file_copy_r1|rule:root", $"Files in the root give the root; got {Folder(library, root)}.");
    Require(Folder(library, trips) == "Trips/2019 Rome|file_copy_t1|rule:own_name", $"The file found first gives its folder; got {Folder(library, trips)}.");
    Require(Folder(library, mixed) == "|file_copy_m1|rule:root", $"The root is a folder like any other; got {Folder(library, mixed)}.");
    Require(
        library.Scalar<long>("SELECT file_name IS NULL AND folder IS NULL FROM minnex_items WHERE id = 'minnex_item_u1';") == 1,
        "A photo not merged yet has no file name and no folder.");
    Require(Paths(library) == paths, "Fusion writes no path, folder key or name key of a file.");

    var before = Folder(library, trips);
    var other = OtherFile(library, trips);
    library.Command("showFileCopy", new { fileCopyId = other }, trips);
    library.Run(library.FuseStage(), library.ItemFor(trips));
    Require(Canonical(library, trips) == $"{other}|user", "The user shows the other file.");
    Require(Folder(library, trips) == before, $"The file shown changes neither the folder nor its source; before {before}, after {Folder(library, trips)}.");
    Require(Paths(library) == paths, "Showing another file writes no path of a file either.");
  }

  /// <summary>
  /// A name a sync service gave the file is a rename marker and gives way to the earlier name; when every copy carries
  /// a marker the file found first keeps its name with its marker, and a phone's own name is not a marker.
  /// </summary>
  private static void ASyncServiceNameGivesWayToTheEarlierName()
  {
    using var library = new CopyStageTestLibrary();
    var synced = TwoFiles(library, "s", "Trip/2019-06-15 14.32.10.jpg", "Trip/IMG_3001.jpg");
    var alone = library.AddFile("a1", "2019-06-15 14.32.10.jpg", CopyStageTestLibrary.Capture());
    var allMarked = TwoFiles(library, "m", "Marked/2019-06-15 14.32.10.jpg", "Marked/Copy of IMG_3001.jpg");
    var phone = TwoFiles(library, "p", "20190615_143210.jpg", "IMG_3001.jpg");

    library.Run(library.FuseStage(), library.ItemFor(synced), alone, library.ItemFor(allMarked), library.ItemFor(phone));

    Require(
        FileName(library, synced) == "IMG_3001|file_copy_s2|rule:no_rename_marker",
        $"A sync-service name gives way to the earlier name; got {FileName(library, synced)}.");
    Require(
        FileName(library, "minnex_item_a1") == "2019-06-15 14.32.10|file_copy_a1|rule:rename_marker",
        $"A sync-service name alone stays as it is with rename_marker; got {FileName(library, "minnex_item_a1")}.");
    Require(
        FileName(library, allMarked) == "2019-06-15 14.32.10|file_copy_m1|rule:rename_marker",
        $"When every copy carries a marker, the file found first keeps its name with its marker; got {FileName(library, allMarked)}.");
    Require(
        FileName(library, phone) == "20190615_143210|file_copy_p1|rule:no_rename_marker",
        $"A phone's own name is not a marker; got {FileName(library, phone)}.");
  }

  /// <summary>
  /// A folder with a name of its own (or the source root) wins over a date-only or tool-given folder even when found
  /// later; between date-only and tool-given the file found first wins; file paths and showing another file are unaffected.
  /// </summary>
  private static void AFolderWithANameOfItsOwnComesFirst()
  {
    using var library = new CopyStageTestLibrary();
    var dated = TwoFiles(library, "d", "2019-06-15/a_d.jpg", "Rome trip/b_d.jpg");
    var month = TwoFiles(library, "mo", "April 2019/a_mo.jpg", "Rome trip/b_mo.jpg");
    var flat = TwoFiles(library, "fl", "20190615/a_fl.jpg", "Rome trip/b_fl.jpg");
    var card = TwoFiles(library, "k", "DCIM/100CANON/a_k.jpg", "Rome trip/b_k.jpg");
    var nested = TwoFiles(library, "y", "2019/06/15/a_y.jpg", "Trips/Rome/b_y.jpg");
    var dateFirst = TwoFiles(library, "e", "2019-06-15/a_e.jpg", "DCIM/100CANON/b_e.jpg");
    var toolFirst = TwoFiles(library, "f", "DCIM/100CANON/a_f.jpg", "2019-06-15/b_f.jpg");
    var rootWins = TwoFiles(library, "z", "2019-06-15/a_z.jpg", "b_z.jpg");
    var paths = Paths(library);

    library.Run(
        library.FuseStage(),
        library.ItemFor(dated),
        library.ItemFor(month),
        library.ItemFor(flat),
        library.ItemFor(card),
        library.ItemFor(nested),
        library.ItemFor(dateFirst),
        library.ItemFor(toolFirst),
        library.ItemFor(rootWins));

    Require(Folder(library, dated) == "Rome trip|file_copy_d2|rule:own_name", $"Own name beats ISO date; got {Folder(library, dated)}.");
    Require(Folder(library, month) == "Rome trip|file_copy_mo2|rule:own_name", $"Own name beats named month; got {Folder(library, month)}.");
    Require(Folder(library, flat) == "Rome trip|file_copy_fl2|rule:own_name", $"Own name beats flat YYYYMMDD; got {Folder(library, flat)}.");
    Require(Folder(library, card) == "Rome trip|file_copy_k2|rule:own_name", $"Own name beats card folder; got {Folder(library, card)}.");
    Require(Folder(library, nested) == "Trips/Rome|file_copy_y2|rule:own_name", $"Own name beats nested date; got {Folder(library, nested)}.");
    Require(Folder(library, dateFirst) == "2019-06-15|file_copy_e1|rule:date_only", $"Date-only found first beats tool-given; got {Folder(library, dateFirst)}.");
    Require(Folder(library, toolFirst) == "DCIM/100CANON|file_copy_f1|rule:tool_given", $"Tool-given found first beats date-only; got {Folder(library, toolFirst)}.");
    Require(Folder(library, rootWins) == "|file_copy_z2|rule:root", $"Root beats date-only; got {Folder(library, rootWins)}.");
    Require(
        library.Scalar<long>("SELECT json_type(provenance, '$.folder.removedSyncRoot') IS NULL FROM effective_values WHERE minnex_item_id = $id;", ("$id", dated)) == 1,
        "No removedSyncRoot is written when no sync-service root was removed.");
    Require(Paths(library) == paths, "Fusion writes no path, folder key or name key of a file.");

    var beforeFolder = Folder(library, dated);
    var beforeProvenance = library.Scalar<string>("SELECT json_extract(provenance, '$.folder') FROM effective_values WHERE minnex_item_id = $id;", ("$id", dated));
    var other = OtherFile(library, dated);
    library.Command("showFileCopy", new { fileCopyId = other }, dated);
    library.Run(library.FuseStage(), library.ItemFor(dated));
    Require(Canonical(library, dated) == $"{other}|user", "The user shows the other file.");
    Require(Folder(library, dated) == beforeFolder, $"Showing another file does not change the folder; before {beforeFolder}, after {Folder(library, dated)}.");
    Require(
        library.Scalar<string>("SELECT json_extract(provenance, '$.folder') FROM effective_values WHERE minnex_item_id = $id;", ("$id", dated)) == beforeProvenance,
        "Showing another file does not change the folder provenance.");
    Require(Paths(library) == paths, "Showing another file writes no path, folder key or name key of a file.");
  }

  /// <summary>
  /// Sync-service root folders are stripped at any depth before folder selection, recorded in provenance as
  /// <c>removedSyncRoot</c>, and never removed from <c>file_copies.relative_path</c>.
  /// </summary>
  private static void TheRootFolderOfASyncServiceIsNotPartOfTheFolder()
  {
    using var library = new CopyStageTestLibrary();
    var index = 0;
    foreach (var entry in SyncServiceRoots.Roots)
    {
      index++;
      var root = string.Join('/', entry);
      var key = $"sr{index}_";
      var paired = TwoFiles(library, key, $"{root}/Rome trip/a_{index}.jpg", $"2019-06-15/b_p{index}.jpg");
      var deepKey = $"sd{index}_";
      var deep = TwoFiles(library, deepKey, $"Backup/{root}/Rome trip/a_{index}.jpg", $"2019-06-15/b_d{index}.jpg");
      var onlyKey = $"so{index}";
      var alone = library.AddFile(onlyKey, $"{root}/a_{index}.jpg", CopyStageTestLibrary.Capture());

      library.Run(library.FuseStage(), library.ItemFor(paired), library.ItemFor(deep), alone);

      Require(
          Folder(library, paired) == $"Rome trip|file_copy_{key}1|rule:own_name",
          $"Root '{root}' is stripped before selection; got {Folder(library, paired)}.");
      Require(
          library.Scalar<string>("SELECT json_extract(provenance, '$.folder.removedSyncRoot') FROM effective_values WHERE minnex_item_id = $id;", ("$id", paired)) == root,
          $"Provenance records removedSyncRoot '{root}' for paired item.");

      Require(
          Folder(library, deep) == $"Backup/Rome trip|file_copy_{deepKey}1|rule:own_name",
          $"Root '{root}' is stripped at depth; got {Folder(library, deep)}.");
      Require(
          library.Scalar<string>("SELECT json_extract(provenance, '$.folder.removedSyncRoot') FROM effective_values WHERE minnex_item_id = $id;", ("$id", deep)) == root,
          $"Provenance records removedSyncRoot '{root}' for deep item.");

      var aloneItem = $"minnex_item_{onlyKey}";
      Require(
          Folder(library, aloneItem) == $"|file_copy_{onlyKey}|rule:root",
          $"Root '{root}' alone resolves to root; got {Folder(library, aloneItem)}.");
      Require(
          library.Scalar<string>("SELECT json_extract(provenance, '$.folder.removedSyncRoot') FROM effective_values WHERE minnex_item_id = $id;", ("$id", aloneItem)) == root,
          $"Provenance records removedSyncRoot '{root}' when root resolves to ''.");

      Require(
          library.Scalar<string>("SELECT relative_path FROM file_copies WHERE id = $id;", ("$id", $"file_copy_{key}1"))!.StartsWith($"{root}/", StringComparison.Ordinal),
          $"Paired file copy keeps '{root}/' in relative_path.");
      Require(
          library.Scalar<string>("SELECT relative_path FROM file_copies WHERE id = $id;", ("$id", $"file_copy_{onlyKey}"))!.StartsWith($"{root}/", StringComparison.Ordinal),
          $"Solo file copy keeps '{root}/' in relative_path.");
    }

    var strippedBeforeKind = TwoFiles(library, "sk", "Takeout/2019-06-15/a_sk.jpg", "Rome trip/b_sk.jpg");
    library.Run(library.FuseStage(), library.ItemFor(strippedBeforeKind));
    Require(
        Folder(library, strippedBeforeKind) == "Rome trip|file_copy_sk2|rule:own_name",
        $"Sync root is removed before kind ranking so Takeout/2019-06-15 yields to Rome trip; got {Folder(library, strippedBeforeKind)}.");

    var sigMove = library.AddFile("sm1", "Rome trip/a_sm.jpg", CopyStageTestLibrary.Capture());
    library.Run(library.FuseStage(), sigMove);
    var signatureBefore = library.Scalar<string>("SELECT signature FROM effective_values WHERE minnex_item_id = 'minnex_item_sm1';");
    library.Execute("UPDATE file_copies SET relative_path = 'Takeout/Rome trip/a_sm.jpg' WHERE id = 'file_copy_sm1';");
    library.Run(library.FuseStage(), sigMove);
    var signatureAfter = library.Scalar<string>("SELECT signature FROM effective_values WHERE minnex_item_id = 'minnex_item_sm1';");
    Require(
        signatureBefore != signatureAfter
        && library.Scalar<string>("SELECT json_extract(provenance, '$.folder.removedSyncRoot') FROM effective_values WHERE minnex_item_id = 'minnex_item_sm1';") == "Takeout",
        "Changing removedSyncRoot updates both provenance and effective_values.signature even when folder value stays Rome trip.");
  }

  /// <summary>A file that moved between the pass and its commit: the pass writes nothing, and the next run takes the new folder.</summary>
  private static void APathChangedSinceThePassReadItRunsAgain()
  {
    using var library = new CopyStageTestLibrary();
    var first = library.AddFile("a", "Old/a.jpg", CopyStageTestLibrary.Capture());
    var stage = library.FuseStage();
    var context = new StageLaneContext(library.DatabasePath, CopyStageTestLibrary.JobId, "subtask", stage.StageId, PipelineExecutionClass.ConvergenceSweep, System.Text.Json.JsonDocument.Parse("{}").RootElement, 0, (_, _) => { });
    using var lane = stage.OpenLane(context);
    var commit = lane.ExecuteBatch(new[] { first }, CancellationToken.None);

    // Between the pass and its commit the file moves.
    library.Execute("UPDATE file_copies SET relative_path = 'New place/a.jpg' WHERE id = 'file_copy_a';");
    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      var results = commit(command);
      transaction.Commit();
      Require(results.Count == 0, "A pass whose file moved before its commit gives no result, so the item runs again.");
    }

    Require(library.Scalar<long>("SELECT folder IS NULL FROM minnex_items WHERE id = 'minnex_item_a';") == 1, "No folder was written from the path the pass read.");
    library.Run(stage, first);
    Require(library.Scalar<string>("SELECT folder FROM minnex_items WHERE id = 'minnex_item_a';") == "New place", "The next run writes the new folder.");
  }

  /// <summary>
  /// A path may hold any character a file system allows, '|' and ':' included. A photo of two files whose second file
  /// leaves it while the path of the first takes the text of the second file: the pass writes nothing.
  /// </summary>
  private static void APathThatSpellsAnotherFileIsAChange()
  {
    using var library = new CopyStageTestLibrary();
    var item = TwoFiles(library, "s", "a.jpg", "b.jpg");
    library.AddFile("s3", "c.jpg", CopyStageTestLibrary.Capture());
    var stage = library.FuseStage();
    var context = new StageLaneContext(library.DatabasePath, CopyStageTestLibrary.JobId, "subtask", stage.StageId, PipelineExecutionClass.ConvergenceSweep, System.Text.Json.JsonDocument.Parse("{}").RootElement, 0, (_, _) => { });
    using var lane = stage.OpenLane(context);
    var commit = lane.ExecuteBatch(new[] { library.ItemFor(item) }, CancellationToken.None);

    // Between the pass and its commit the second file goes to another photo, and the path of the first file becomes
    // the first path followed by the second file as a list of files separated by '|' and ':' would spell it.
    var second = library.Scalar<string>("SELECT id || ':' || COALESCE(active_revision_id, '') || ':' || state || ':' || relative_path FROM file_copies WHERE id = 'file_copy_s2';")!;
    library.Execute("UPDATE file_copies SET minnex_item_id = 'minnex_item_s3' WHERE id = 'file_copy_s2';");
    library.Execute("UPDATE file_copies SET relative_path = $path WHERE id = 'file_copy_s1';", ("$path", "a.jpg|" + second));
    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      var results = commit(command);
      transaction.Commit();
      Require(results.Count == 0, "A pass whose files changed before its commit gives no result, whatever the new path spells.");
    }

    Require(
        library.Scalar<long>("SELECT file_name IS NULL AND folder IS NULL FROM minnex_items WHERE id = $id;", ("$id", item)) == 1,
        "No file name and no folder were written from the files the pass read.");
  }

  /// <summary>Two files <c>file_copy_{key}1</c> and <c>file_copy_{key}2</c>, found in that order, as one photo.</summary>
  private static string TwoFiles(CopyStageTestLibrary library, string key, string first, string second)
  {
    library.AddFile($"{key}1", first, CopyStageTestLibrary.Capture());
    library.AddFile($"{key}2", second, CopyStageTestLibrary.Capture());
    return Merge(library, $"minnex_item_{key}1", $"minnex_item_{key}2");
  }

  /// <summary>The file of a photo of two files that does not show it.</summary>
  private static string OtherFile(CopyStageTestLibrary library, string item) => library.Scalar<string>(
      "SELECT id FROM file_copies WHERE minnex_item_id = $id AND id <> (SELECT canonical_file_copy_id FROM minnex_items WHERE id = $id);",
      ("$id", item))!;

  private static string Paths(CopyStageTestLibrary library) =>
      library.Scalar<string>("SELECT group_concat(id || ':' || relative_path || ':' || folder_key || ':' || name_key, '|') FROM (SELECT * FROM file_copies ORDER BY id);")!;

  private static string? FileName(CopyStageTestLibrary library, string item) => library.Scalar<string>(
      "SELECT m.file_name || '|' || json_extract(e.provenance, '$.fileName.fileCopyId') || '|rule:' || json_extract(e.provenance, '$.fileName.rule') FROM minnex_items AS m JOIN effective_values AS e ON e.minnex_item_id = m.id WHERE m.id = $id;",
      ("$id", item));

  private static string? Folder(CopyStageTestLibrary library, string item) => library.Scalar<string>(
      "SELECT m.folder || '|' || json_extract(e.provenance, '$.folder.fileCopyId') || '|rule:' || json_extract(e.provenance, '$.folder.rule') FROM minnex_items AS m JOIN effective_values AS e ON e.minnex_item_id = m.id WHERE m.id = $id;",
      ("$id", item));

  private static void FusionAfterAnotherShownFileGivesTheSameValues()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile(
        "a",
        "Trip/Rome.jpg",
        CopyStageTestLibrary.Capture(time: "2021-07-04T12:00:00", width: 4000, height: 3000, make: null, model: null, sourceKey: "phone-a", sourceKind: "phone"),
        new ResolvedValuesSeed(Latitude: 41.90278, Longitude: 12.49637, Title: "Rome", Keywords: new[] { "Italy" }));
    library.AddFile(
        "b",
        "Trip/Holiday.jpg",
        CopyStageTestLibrary.Capture(time: "2021-07-04T12:05:00", width: 2000, height: 1500, make: null, model: null, sourceKey: "scanner-b", sourceKind: "scan"));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");

    library.Run(library.FuseStage(), library.ItemFor(item));
    var before = SnapshotInvariantColumns(library, item);
    Require(
        library.Scalar<string>("SELECT m.canonical_file_copy_id || '|' || m.display_name || '|' || e.is_scan || '|' || e.device_label FROM minnex_items AS m JOIN effective_values AS e ON e.minnex_item_id = m.id WHERE m.id = $id;", ("$id", item))
            == "file_copy_a|Rome|0|phone-a",
        "Before switching, the larger phone copy shows the photo and gives the display name, scan flag and device label.");

    library.Command("showFileCopy", new { fileCopyId = "file_copy_b" }, item);
    library.Run(library.FuseStage(), library.ItemFor(item));

    var after = SnapshotInvariantColumns(library, item);
    Require(Canonical(library, item) == "file_copy_b|user", "The chosen file B becomes the visual copy.");
    Require(
        library.Scalar<string>("SELECT m.display_name || '|' || e.is_scan || '|' || e.device_label FROM minnex_items AS m JOIN effective_values AS e ON e.minnex_item_id = m.id WHERE m.id = $id;", ("$id", item))
            == "Rome|0|phone-a",
        "Display name stays Rome, scan flag stays 0 and device label stays phone-a after fusing with B shown.");
    Require(after == before, $"Fusing again after showing B leaves every merged and effective value unchanged; before={before}; after={after}.");
  }

  private static string SnapshotInvariantColumns(CopyStageTestLibrary library, string minnexItemId)
  {
    var itemColumns = library.Scalar<string>(
        """
        SELECT json_array(
            id, ordinal, state, values_from, captured_at, captured_at_precision, captured_at_timezone,
            latitude, longitude, altitude, camera_make, camera_model, lens_model,
            width, height, duration_seconds, orientation, title, description, keywords,
            aperture, exposure_time, iso, focal_length, flash_fired,
            display_name, file_name, folder, all_copies_missing, created_at)
        FROM minnex_items WHERE id = $id;
        """,
        ("$id", minnexItemId));
    var effectiveColumns = library.Scalar<string>(
        """
        SELECT json_array(
            minnex_item_id, captured_at_local, captured_at_offset, captured_at_precision, captured_at_source, captured_at_from,
            captured_at_sort_key, rough_date, folder_month_disagrees, subsecond, keep_date_only, camera_moment, camera_moment_offset,
            latitude, longitude, location_source, location_from, location_stand_in, device_label, is_scan,
            preservation_file_copy_id, shown_file_count, byte_identical_copies, set_aside_count, format_count, has_gps)
        FROM effective_values WHERE minnex_item_id = $id;
        """,
        ("$id", minnexItemId));
    return $"{itemColumns}|{effectiveColumns}";
  }

  private static void AWorkItemWithoutAMinnexItemFails()
  {
    using var library = new CopyStageTestLibrary();
    var missing = new PipelineWorkItem("item_missing", 0, null, null, "minnex_item_missing");

    var results = library.Run(library.FuseStage(), missing);

    Require(
        results.Count == 1 && !results[0].Result.Success && results[0].Result.ErrorMessage == CopyStageSupport.NoMinnexItemMessage,
        "A work item that names no minnex item fails with its reason instead of being handed back to run again.");
  }

  private static string Merge(CopyStageTestLibrary library, string survivor, params string[] others)
  {
    foreach (var other in others.Where(other => other != survivor))
    {
      library.MinnexItems.Merge(survivor, other, "test");
    }

    return survivor;
  }

  private static string? Canonical(CopyStageTestLibrary library, string item) =>
      library.Scalar<string>(
          "SELECT m.canonical_file_copy_id || '|' || e.canonical_chosen_by FROM minnex_items AS m JOIN effective_values AS e ON e.minnex_item_id = m.id WHERE m.id = $id;",
          ("$id", item));

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
