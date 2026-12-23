using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The identity of a library through real scans of temporary folders: file copies, revisions and
/// minnex items across imports, moves, edits, damage and missing files, and the minnex item
/// operations and listings built on them. Test photos are small files whose first line names the
/// picture they show; the test decoder and encoder turn that name into hash pixels.
/// </summary>
internal static partial class LibraryIdentityTests
{
  private const string EndMarker = "\nEND\n";
  private static readonly DateTime FileTime = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

  public static void Run()
  {
    AFirstImportGivesEveryFileOneFileCopyRevisionAndMinnexItem();
    ASecondImportOfAnUnchangedFolderCreatesNothingAndReadsNothing();
    ASecondImportRunsTheUnchangedFilesItsLastImportLeftUnfinished();
    AWatchedFolderScanSkipsHistoricalUnfinishedFilesAndImportsOnlyNew();
    ANewerOsxphotosFileBesideAnUnchangedPhotoRunsThePhotoAgain();
    ASubfolderOrTheSameFolderTwiceIsScannedAsOneSourceFolder();
    AParentFolderAbsorbsSourceFoldersAndKeepsTheirIds();
    AnAbsorbedSourceFolderAsksForItsPhotosFoldersAgain();
    ARenameThatChangesOnlyLetterCaseAsksForThePhotosFolderAgain();
    AMovedFileAsksForThePhotosFolderAgain();
    AnUnchangedFileAsksForNothing();
    TwoByteIdenticalFilesAreTwoFileCopies();
    ANewFileWithThePhotosBytesJoinsItAsOneOfItsFileCopies();
    CopiesThatJoinedAFileBeforeItWasDecidedGoWithItToThePhoto();
    OnlyANewFileReadWholeJoinsAndTheUsersSplitKeepsItApart();
    AnExactCopyOfADeletedPhotoJoinsItAndStaysOutOfTheLibrary();
    AMissingFileGivesWayToACopyOfItsBytesWithItsPreviews();
    AnIdenticalCopyBesideItsOriginalIsANewFileCopy();
    FolderLinksToFoldersOfTheScanAreSkipped();
    RenamesAndMovesKeepTheFileCopyWithoutReadingTheFile();
    AThousandRenamesAtOnceAreAThousandMoves();
    ARenumberedSeriesIsMovesNotChanges();
    AMoveToAnotherSourceFolderWithoutFileIdsKeepsTheFileCopyThroughTheContentHash();
    ThreeIdenticalFilesMovedTogetherArePairedByName();
    AnEditedFileMovedWithoutFileIdsJoinsTheMinnexItemOfItsMissingCopy();
    AnEditInPlaceBecomesActiveOnlyAfterBothChecks();
    AnEditThatKeepsTheBytesIsDiscarded();
    EmptyAndZeroFilledVersionsAreDamagedAndNotReadAgain();
    AnInterruptedReadOfAChangedFileIsBusyNotDamage();
    ATruncatedVersionThatNoLongerDecodesIsDamaged();
    AFailedTierWriteLeavesAChangedFilePending();
    ADifferentPhotoWithTheSameNameBecomesANewFileCopyInANewMinnexItem();
    ARotatedFileStaysTheSameFileCopy();
    DeletedFilesLeaveTheGridAndComeBackWithTheirIds();
    AnUnpluggedOrEmptyRootIsNotConnectedAndNothingGoesMissing();
    AMissingCanonicalCopyShowsAnotherPresentCopy();
    ADeletedMinnexItemIsNeverBroughtBackByAScan();
    MergeKeepsTheOlderIdAndTheOtherBecomesAnAlias();
    AMergeLeavesNoDerivedRowNamingTheIdMergedAway();
    SplitMovesAFileCopyToANewMinnexItemAndRecordsTheDecision();
    ASplitTakesTheFacesOfTheMovedFile();
    ASplitAfterAFoldKeepsTheAnswersOnBothPhotos();
    JoinFileCopyBringsItsFacesAndFoldsThem();
    AFolderLookTellsWhatTheLibraryAlreadyHasOfIt();
    UndoingAnImportTakesOutWhatItBroughtAndLeavesNothingBehind();
    UndoingAnImportGivesBackItsCopiesFromThePhotosTheLibraryHadBefore();
    UndoingAnImportOfOnlyCopiesOfLibraryPhotosCountsTheFilesItGivesBack();
    UndoingAnImportKeepsTheNamedFacesOfAPhotoThatShowedItsCopy();
    UndoingAnImportKeepsTheNamedFacesOfAPhotoThatShowedItsLargerFile();
    UndoingAnImportWhoseCopyStoodInForAMissingFileGivesTheFileItsPreviewsBack();
    UndoingAnImportWithOsxphotosFilesLeavesNoRowNamingWhatWent();
    AnUndoThatARowStillBlocksChangesNothingAndNamesTheTable();
    AnImportSaysWhichFilesFailedAndWhichFoldersAreOutOfReach();
  }

  /// <summary>
  /// An import whose files joined photos the library had before is undone: each such photo stays, and gives back exactly
  /// the import's file copies with their revisions; it is merged again. The import's own photo that a later import's
  /// file joined stays whole, and its photo of its own leaves. No row names a file copy, revision or scan-made minnex
  /// item that went.
  /// </summary>
  private static void UndoingAnImportGivesBackItsCopiesFromThePhotosTheLibraryHadBefore()
  {
    using var library = new Library();
    var first = library.Folder("first");
    var original = WritePhoto(Path.Combine(first, "a.jpg"), "A");
    var firstScan = library.Import(first);
    library.Process(firstScan);
    library.Join(firstScan);
    var photo = library.CopyAt("a.jpg");
    var shown = library.ShownRevision(photo.MinnexItemId);

    var second = library.Folder("second");
    File.Copy(original, Path.Combine(second, "a-copy.jpg"));
    var ownPhoto = WritePhoto(Path.Combine(second, "c.jpg"), "C");
    WritePhoto(Path.Combine(second, "d.jpg"), "D");
    var scan = library.Import(second);
    var fresh = library.CopyAt("a-copy.jpg").MinnexItemId;
    library.Fingerprint(scan);
    library.Join(scan);
    var copy = library.CopyAt("a-copy.jpg");
    var revisions = library.Rows($"SELECT id FROM file_copy_revisions WHERE file_copy_id = '{copy.FileCopyId}';");
    Require(copy.MinnexItemId == photo.MinnexItemId, "The import's copy joined the photo the library had.");

    // A later import's copy joins the import's own photo.
    var third = library.Folder("third");
    File.Copy(ownPhoto, Path.Combine(third, "c-copy.jpg"));
    var thirdScan = library.Import(third);
    library.Fingerprint(thirdScan);
    library.Join(thirdScan);
    var shared = library.CopyAt("c.jpg").MinnexItemId;
    Require(library.CopyAt("c-copy.jpg").MinnexItemId == shared, "The later import's copy joined the import's photo.");

    var plan = ImportUndo.Plan(library.DatabasePath, scan.JobId)!;
    Require(plan is { Photos: 1, KeptChanged: 0, KeptShared: 1 }, $"The plan takes out the import's photo of its own and keeps its photo with another import's file; a photo the library had is not the import's to count; got {plan}.");
    var requests = new EngineDerivationRequests(library.DatabasePath);
    var result = ImportUndo.Undo(library.DatabasePath, scan.JobId, () => DateTimeOffset.Parse("2026-10-03T12:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), requests)!.Value;
    Require(result.GaveBack.SequenceEqual(new[] { photo.MinnexItemId }), $"The photo the library had gives back the import's file; got {string.Join(", ", result.GaveBack)}.");
    Require(library.Count($"minnex_items WHERE id = '{photo.MinnexItemId}' AND state = 'active'") == 1 && library.Rows($"SELECT relative_path FROM file_copies WHERE minnex_item_id = '{photo.MinnexItemId}';").SequenceEqual(new[] { "a.jpg" }), "The photo stays with its own file only.");
    Require(
        library.Scalar<string>($"SELECT canonical_file_copy_id || '|' || file_copy_count || '|' || shown_revision_id FROM minnex_items WHERE id = '{photo.MinnexItemId}';") == $"{photo.FileCopyId}|1|{shown}",
        "The photo shows its file and counts one.");
    Require(library.Rows("SELECT relative_path FROM file_copies WHERE relative_path LIKE 'c%' ORDER BY relative_path;").SequenceEqual(new[] { "c-copy.jpg", "c.jpg" }) && library.CopyAt("c.jpg").MinnexItemId == shared, "The import's photo with another import's file stays whole.");
    Require(library.Count("file_copies WHERE relative_path = 'd.jpg'") == 0, "The import's photo of its own leaves.");
    Require(
        library.Rows($"SELECT derivation || ':' || minnex_item_ids FROM engine_requests WHERE job_id IS NULL AND derivation <> '{EngineDerivationRequests.ImportUndone}';").SequenceEqual(new[] { $"{EngineDerivationRequests.CopyTimeRules}:[\"{photo.MinnexItemId}\"]" }),
        "The photo that gave back a file is merged again.");

    RequireNothingNames(library, revisions.Append(copy.FileCopyId).Append(fresh));
  }

  /// <summary>
  /// An import that found only copies of photos the library had, which joined them, brought in no photo of its own and
  /// can still be undone: its plan counts the files it gives back and the photos that give them back, its undo gives
  /// them back, and the undone import says so when it is asked again and among the undone imports. A sweep that read
  /// the photos with those files before the undo runs again.
  /// </summary>
  private static void UndoingAnImportOfOnlyCopiesOfLibraryPhotosCountsTheFilesItGivesBack()
  {
    using var library = new Library();
    var first = library.Folder("first");
    var a = WritePhoto(Path.Combine(first, "a.jpg"), "A");
    var b = WritePhoto(Path.Combine(first, "b.jpg"), "B");
    var firstScan = library.Import(first);
    library.Process(firstScan);
    library.Join(firstScan);
    var photoA = library.CopyAt("a.jpg").MinnexItemId;
    var photoB = library.CopyAt("b.jpg").MinnexItemId;

    var second = library.Folder("second");
    File.Copy(a, Path.Combine(second, "a-copy.jpg"));
    File.Copy(a, Path.Combine(second, "a-again.jpg"));
    File.Copy(b, Path.Combine(second, "b-copy.jpg"));
    var scan = library.Import(second);
    library.Fingerprint(scan);
    library.Join(scan);
    Require(
        library.CopyAt("a-copy.jpg").MinnexItemId == photoA && library.CopyAt("a-again.jpg").MinnexItemId == photoA && library.CopyAt("b-copy.jpg").MinnexItemId == photoB,
        "Every file of the import joined the library's photo of its bytes.");

    var plan = ImportUndo.Plan(library.DatabasePath, scan.JobId)!;
    Require(
        plan is { Photos: 0, KeptChanged: 0, KeptShared: 0, Copies: 3, CopiesOf: 2, Undone: false },
        $"The plan of an import that brought only copies counts the 3 files it gives back and the 2 photos that give them back; got {plan}.");
    var result = ImportUndo.Undo(library.DatabasePath, scan.JobId, () => DateTimeOffset.Parse("2026-10-05T12:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), new EngineDerivationRequests(library.DatabasePath))!.Value;
    Require(result.Plan is { Photos: 0, Copies: 3, CopiesOf: 2, Undone: true } && result.Removed.Count == 0, $"The undo gives back the 3 files and takes no photo out; got {result.Plan}.");
    Require(
        library.Rows("SELECT relative_path FROM file_copies ORDER BY relative_path;").SequenceEqual(new[] { "a.jpg", "b.jpg" })
        && library.Count($"minnex_items WHERE id IN ('{photoA}', '{photoB}') AND state = 'active' AND file_copy_count = 1") == 2,
        "Both photos stay, each with its own file only.");
    Require(
        ImportUndo.Plan(library.DatabasePath, scan.JobId) is { Undone: true, Photos: 0, Copies: 3, CopiesOf: 2 }
        && ImportUndo.UndoneImports(library.DatabasePath).TryGetValue(scan.JobId, out var undone) && ImportUndo.UndoneJson(undone).ToJsonString() == "{\"photos\":0,\"keptChanged\":0,\"keptShared\":0,\"copies\":3,\"copiesOf\":2,\"at\":\"2026-10-05T12:00:00.000Z\"}",
        "Asked again, the undone import says what it gave back.");
    using var connection = PipelineSqlite.OpenRead(library.DatabasePath);
    using var command = connection.CreateCommand();
    Require(GoneMinnexItemRows.TakenOutSince(command, "2026-10-05T11:59:59.000Z"), "A sweep claimed before the files were given back runs again.");
    Require(!GoneMinnexItemRows.TakenOutSince(command, "2026-10-05T12:00:00.001Z"), "A sweep claimed after the undo commits.");
  }

  /// <summary>
  /// A photo the library had shows the import's exact copy of its file: the user chose the copy, and the faces were
  /// found again on it with their ids. Undoing the import gives the copy back, and the photo shows its own file again
  /// with everything it read of the copy, as the pixels are the same: its faces with their names, answers and owners,
  /// their detection, its other readings, the previews and the picture hash, so none has to be made again. Only the
  /// copy's own rows go, and the photo's pixel products are asked for.
  /// </summary>
  private static void UndoingAnImportKeepsTheNamedFacesOfAPhotoThatShowedItsCopy()
  {
    using var library = new Library();
    var first = library.Folder("first");
    var original = WritePhoto(Path.Combine(first, "a.jpg"), "A");
    var firstScan = library.Import(first);
    library.Process(firstScan);
    library.Join(firstScan);
    var photo = library.CopyAt("a.jpg");
    var shown = library.ShownRevision(photo.MinnexItemId);
    var previews = Previews(library, shown);
    var pictureHash = library.Scalar<long>($"SELECT dhash FROM perceptual_hashes WHERE revision_id = '{shown}';");
    AddDetectedFace(library, "face_named", photo.MinnexItemId, photo.FileCopyId, 0.3, 0.4);
    AddDetectedFace(library, "face_stranger", photo.MinnexItemId, photo.FileCopyId, 0.7, 0.4);
    library.Execute($"""
        INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detected_at) VALUES ('{photo.MinnexItemId}', '{shown}', 'detected', 2, '2026-01-01');
        INSERT INTO face_answers (face_id, answer, person_id, change_id) VALUES ('face_named', 'person', 'person_kari', 'intent_change_seed');
        INSERT INTO face_people (face_id, owner_person_id, owner_by, updated_at) VALUES ('face_named', 'person_kari', 'user', '2026-01-01');
        """);

    var second = library.Folder("second");
    File.Copy(original, Path.Combine(second, "a-copy.jpg"));
    var scan = library.Import(second);
    library.Fingerprint(scan);
    var fresh = library.CopyAt("a-copy.jpg").MinnexItemId;
    library.Join(scan);
    var copy = library.CopyAt("a-copy.jpg");
    var copyRevision = library.ActiveRevision(copy.FileCopyId);
    Require(copy.MinnexItemId == photo.MinnexItemId, "The import's copy joined the photo.");

    // The user chooses the copy: the photo shows it with its file's previews, and its faces are found again on it.
    library.MinnexItemService.SetCanonicalCopy(photo.MinnexItemId, copy.FileCopyId);
    Require(library.ShownRevision(photo.MinnexItemId) == copyRevision && Previews(library, copyRevision) == previews, "The photo shows the copy, with the previews of its bytes.");
    library.Execute($"""
        UPDATE faces SET file_copy_id = '{copy.FileCopyId}', revision_id = '{copyRevision}' WHERE minnex_item_id = '{photo.MinnexItemId}';
        UPDATE face_detections SET revision_id = '{copyRevision}' WHERE minnex_item_id = '{photo.MinnexItemId}';
        INSERT INTO similar_items (minnex_item_id, model_id, revision_id, neighbors, found_at) VALUES ('{photo.MinnexItemId}', 'test', '{copyRevision}', x'', '2026-01-01');
        """);

    var result = ImportUndo.Undo(library.DatabasePath, scan.JobId, () => DateTimeOffset.Parse("2026-10-04T12:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), new EngineDerivationRequests(library.DatabasePath))!.Value;
    Require(result.GaveBack.SequenceEqual(new[] { photo.MinnexItemId }), "The photo gives back the copy.");
    Require(
        library.Scalar<string>($"SELECT canonical_file_copy_id || '|' || file_copy_count || '|' || shown_revision_id FROM minnex_items WHERE id = '{photo.MinnexItemId}' AND state = 'active';") == $"{photo.FileCopyId}|1|{shown}",
        "The photo stays and shows its own file.");
    foreach (var face in new[] { "face_named", "face_stranger" })
    {
      Require(
          library.Scalar<string>($"SELECT minnex_item_id || '|' || file_copy_id || '|' || revision_id || '|' || state FROM faces WHERE id = '{face}';") == $"{photo.MinnexItemId}|{photo.FileCopyId}|{shown}|current",
          $"{face} stays a face of the photo, on its own file.");
    }

    Require(
        library.Scalar<string>("SELECT answer || '|' || person_id FROM face_answers WHERE face_id = 'face_named';") == "person|person_kari"
          && library.Scalar<string>("SELECT owner_person_id FROM face_people WHERE face_id = 'face_named';") == "person_kari",
        "The named face keeps its name and its owner.");
    Require(
        library.Scalar<string>($"SELECT revision_id FROM face_detections WHERE minnex_item_id = '{photo.MinnexItemId}';") == shown
          && library.Scalar<string>($"SELECT revision_id FROM similar_items WHERE minnex_item_id = '{photo.MinnexItemId}';") == shown,
        "The detection of its faces and its other readings are of the file it shows: they are not made again.");
    Require(
        Previews(library, shown) == previews && library.Scalar<long>($"SELECT dhash FROM perceptual_hashes WHERE revision_id = '{shown}';") == pictureHash,
        "The previews and the picture hash move back to the photo's own file.");
    Require(result.ThumbnailFiles.Count == 0, $"No preview file the photo keeps is deleted; got {string.Join(", ", result.ThumbnailFiles)}.");
    Require(
        library.Count($"engine_requests WHERE job_id IS NULL AND derivation = '{EngineDerivationRequests.PixelProducts}' AND minnex_item_ids = '[\"{photo.MinnexItemId}\"]'") == 1,
        "The pixel products of the photo are asked for.");
    RequireNothingNames(library, new[] { copy.FileCopyId, copyRevision, fresh });
  }

  /// <summary>
  /// A photo the library had shows the import's larger file of its picture, which the copy sweep merged into it and
  /// chose to show, and its faces were found again on that file. Undoing the import gives the file back: the photo
  /// shows its own file, its faces stay on it with their names, and what it read of the other bytes goes, the detection
  /// of its faces among it, so its faces are found again on its own file, where they keep their ids by their boxes.
  /// The previews of the file that went go with it.
  /// </summary>
  private static void UndoingAnImportKeepsTheNamedFacesOfAPhotoThatShowedItsLargerFile()
  {
    using var library = new Library();
    var first = library.Folder("first");
    WritePhoto(Path.Combine(first, "a.jpg"), "A");
    var firstScan = library.Import(first);
    library.Process(firstScan);
    library.Join(firstScan);
    var photo = library.CopyAt("a.jpg");
    var shown = library.ShownRevision(photo.MinnexItemId);
    var previews = Previews(library, shown);

    var second = library.Folder("second");
    WritePhoto(Path.Combine(second, "a-large.jpg"), "A", extra: 500);
    var scan = library.Import(second);
    RecordScanItems(library, scan);
    library.Process(scan);
    library.Join(scan);
    var larger = library.CopyAt("a-large.jpg");
    var largerRevision = library.ActiveRevision(larger.FileCopyId);
    var largerPreviews = Previews(library, largerRevision);
    Require(larger.MinnexItemId != photo.MinnexItemId && largerPreviews.Length > 0, "The larger file is a photo of its own, with its own previews.");
    Require(library.MinnexItemService.Merge(photo.MinnexItemId, larger.MinnexItemId, "duplicate") == photo.MinnexItemId, "The copy sweep merges it into the photo the library had.");
    library.MinnexItemService.SetCanonicalCopy(photo.MinnexItemId, larger.FileCopyId);
    Require(library.ShownRevision(photo.MinnexItemId) == largerRevision, "The photo shows the larger file.");
    AddDetectedFace(library, "face_named", photo.MinnexItemId, larger.FileCopyId, 0.3, 0.4);
    library.Execute($"""
        INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detected_at) VALUES ('{photo.MinnexItemId}', '{largerRevision}', 'detected', 1, '2026-01-01');
        INSERT INTO face_answers (face_id, answer, person_id, change_id) VALUES ('face_named', 'person', 'person_kari', 'intent_change_seed');
        INSERT INTO similar_items (minnex_item_id, model_id, revision_id, neighbors, found_at) VALUES ('{photo.MinnexItemId}', 'test', '{largerRevision}', x'', '2026-01-01');
        """);

    var result = ImportUndo.Undo(library.DatabasePath, scan.JobId, () => DateTimeOffset.Parse("2026-10-04T12:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), new EngineDerivationRequests(library.DatabasePath))!.Value;
    Require(
        library.Scalar<string>($"SELECT canonical_file_copy_id || '|' || file_copy_count || '|' || shown_revision_id FROM minnex_items WHERE id = '{photo.MinnexItemId}' AND state = 'active';") == $"{photo.FileCopyId}|1|{shown}",
        "The photo stays and shows its own file.");
    Require(
        library.Scalar<string>("SELECT minnex_item_id || '|' || file_copy_id || '|' || revision_id || '|' || state FROM faces WHERE id = 'face_named';") == $"{photo.MinnexItemId}|{photo.FileCopyId}|{shown}|current"
          && library.Scalar<string>("SELECT answer || '|' || person_id FROM face_answers WHERE face_id = 'face_named';") == "person|person_kari",
        "The named face stays on the photo's own file with its name.");
    Require(
        library.Count($"face_detections WHERE minnex_item_id = '{photo.MinnexItemId}'") == 0 && library.Count($"similar_items WHERE minnex_item_id = '{photo.MinnexItemId}'") == 0,
        "What the photo read of the other bytes goes, so its faces are found again on its own file.");
    Require(Previews(library, shown) == previews && result.ThumbnailFiles.Count == largerPreviews.Split('|').Length, "The photo's own file keeps its previews; those of the file that went are deleted.");
    Require(
        library.Count($"engine_requests WHERE job_id IS NULL AND derivation = '{EngineDerivationRequests.PixelProducts}' AND minnex_item_ids = '[\"{photo.MinnexItemId}\"]'") == 1,
        "The pixel products of the photo are asked for.");
    RequireNothingNames(library, new[] { larger.FileCopyId, largerRevision, larger.MinnexItemId });
    Require(
        library.Count($"minnex_item_events WHERE json_extract(detail, '$.retiredMinnexItemId') = '{larger.MinnexItemId}'") == 0,
        "The merge that retired the minnex item the scan made for the larger file leaves no event on the photo.");
  }

  /// <summary>
  /// The photo's file went missing, so it showed an exact copy the import found, with its file's previews. Undoing the
  /// import gives back both copies: the photo shows its own file again, missing as it is, never a revision that went,
  /// and takes its previews and picture hash back, so no preview file is deleted and none has to be made from a file
  /// that is not there. The face the user drew on the copy moves to the photo's file as a change with actor engine; a
  /// face found on the other copy keeps its answer as a lost face; a face there that nothing names goes with its copy.
  /// </summary>
  private static void UndoingAnImportWhoseCopyStoodInForAMissingFileGivesTheFileItsPreviewsBack()
  {
    using var library = new Library();
    var folder = library.Folder("moved");
    var original = WritePhoto(Path.Combine(folder, "original.jpg"), "M");
    WritePhoto(Path.Combine(folder, "other.jpg"), "O");
    library.Process(library.Import(folder));
    var photo = library.CopyAt("original.jpg");
    var shown = library.ShownRevision(photo.MinnexItemId);
    var previews = Previews(library, shown);
    var pictureHash = library.Scalar<long>($"SELECT dhash FROM perceptual_hashes WHERE revision_id = '{shown}';");

    var incoming = library.Folder("incoming");
    File.Copy(original, Path.Combine(incoming, "a.jpg"));
    File.Copy(original, Path.Combine(incoming, "b.jpg"));
    var scan = library.Import(incoming);
    library.Fingerprint(scan);
    var fresh = new[] { library.CopyAt("a.jpg").MinnexItemId, library.CopyAt("b.jpg").MinnexItemId };
    library.Join(scan);
    var copies = new[] { library.CopyAt("a.jpg"), library.CopyAt("b.jpg") };
    var gone = copies.SelectMany(copy => new[] { copy.FileCopyId, library.ActiveRevision(copy.FileCopyId) }).Concat(fresh).ToArray();
    Require(copies.All(copy => copy.MinnexItemId == photo.MinnexItemId), "Both copies joined the photo.");

    File.Move(original, Path.Combine(library.Folder("elsewhere"), "original.jpg"));
    library.Import(folder);
    var standIn = copies.Single(copy => library.ActiveRevision(copy.FileCopyId) == library.ShownRevision(photo.MinnexItemId));
    var other = copies.Single(copy => copy != standIn);
    var standInRevision = library.ActiveRevision(standIn.FileCopyId);
    Require(Previews(library, standInRevision) == previews && Previews(library, shown).Length == 0, "With its file missing, the photo shows a copy with its file's previews.");
    AddDetectedFace(library, "face_answered", photo.MinnexItemId, other.FileCopyId, 0.3, 0.4);
    AddDetectedFace(library, "face_unnamed", photo.MinnexItemId, other.FileCopyId, 0.7, 0.4);
    library.Execute($"""
        UPDATE faces SET state = 'lost' WHERE id IN ('face_answered', 'face_unnamed');
        INSERT INTO face_answers (face_id, answer, change_id) VALUES ('face_answered', 'not_a_face', 'intent_change_seed');
        INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, created_at, updated_at)
        VALUES ('face_drawn', '{photo.MinnexItemId}', '{standIn.FileCopyId}', '{standInRevision}', 'manual', 'current', 0.5, 0.5, 0.1, 0.1, '2026-01-01', '2026-01-01');
        """);

    var result = ImportUndo.Undo(library.DatabasePath, scan.JobId, () => DateTimeOffset.Parse("2026-10-04T12:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), new EngineDerivationRequests(library.DatabasePath))!.Value;
    Require(
        library.Scalar<string>($"SELECT canonical_file_copy_id || '|' || file_copy_count || '|' || all_copies_missing || '|' || shown_revision_id FROM minnex_items WHERE id = '{photo.MinnexItemId}' AND state = 'active';") == $"{photo.FileCopyId}|1|1|{shown}",
        "The photo stays with its missing file and shows it.");
    Require(
        Previews(library, shown) == previews && library.Scalar<long>($"SELECT dhash FROM perceptual_hashes WHERE revision_id = '{shown}';") == pictureHash,
        "The photo's file takes its previews and picture hash back.");
    Require(result.ThumbnailFiles.Count == 0, $"No preview file is deleted; got {string.Join(", ", result.ThumbnailFiles)}.");
    Require(
        library.Count($"engine_requests WHERE job_id IS NULL AND derivation = '{EngineDerivationRequests.PixelProducts}' AND minnex_item_ids = '[\"{photo.MinnexItemId}\"]'") == 1,
        "The pixel products of the photo are asked for, as the file it showed went.");
    Require(
        library.Scalar<string>("SELECT minnex_item_id || '|' || file_copy_id || '|' || revision_id || '|' || state FROM faces WHERE id = 'face_drawn';") == $"{photo.MinnexItemId}|{photo.FileCopyId}|{shown}|current"
          && library.Scalar<string>("SELECT actor || '|' || json_extract(after, '$.revisionId') || '|' || json_extract(after, '$.fileCopyId') FROM intent_changes WHERE target_id = 'face_drawn' AND field = 'drawn';") == $"engine|{shown}|{photo.FileCopyId}",
        "The drawn face moves to the photo's file, as a change with actor engine.");
    Require(
        library.Scalar<string>("SELECT minnex_item_id || '|' || revision_id || '|' || state FROM faces WHERE id = 'face_answered';") == $"{photo.MinnexItemId}|{shown}|lost"
          && library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = 'face_answered';") == "not_a_face",
        "The answered face of the other copy stays lost, with its answer.");
    Require(library.Count("faces WHERE id = 'face_unnamed'") == 0, "A face of the other copy that nothing names goes with it.");
    RequireNothingNames(library, gone);
  }

  /// <summary>The previews of a revision, tier and file, in tier order.</summary>
  private static string Previews(Library library, string revisionId) =>
      string.Join("|", library.Rows($"SELECT size_tier || '=' || file_path FROM thumbnail_artifacts WHERE revision_id = '{revisionId}' ORDER BY size_tier;"));

  /// <summary>
  /// Records the items of a scan as the engine writer does when an import's scan emits them: a completed discovery row of
  /// each item, numbered in the order emitted, and the import's item of each photo (<see cref="ImportPhotoItems"/>).
  /// </summary>
  private static void RecordScanItems(Library library, Scan scan)
  {
    var subtaskId = library.Scalar<string>($"SELECT id FROM job_subtasks WHERE job_id = '{scan.JobId}' AND stage_id = 'discovery';");
    var items = scan.Items.Select((item, index) => (Item: item, Index: index)).ToArray();
    library.Execute($"""
        INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, discovered_file_id, minnex_item_id, item_index, state, created_at, completed_at)
        VALUES {string.Join(", ", items.Select(entry => $"('{PipelineItemIds.For(subtaskId, entry.Index)}', '{subtaskId}', '{scan.JobId}', '{entry.Item.FilePath}', '{entry.Item.DiscoveredFileId}', '{entry.Item.MinnexItemId}', {entry.Index}, 'completed', '2026-01-01', '2026-01-01')"))};
        INSERT INTO job_photo_items (job_id, minnex_item_id, item_index)
        VALUES {string.Join(", ", items.Select(entry => $"('{scan.JobId}', '{entry.Item.MinnexItemId}', {entry.Index})"))};
        """);
  }

  /// <summary>Requires that no column of any table names one of the ids that went.</summary>
  private static void RequireNothingNames(Library library, IEnumerable<string> ids)
  {
    var gone = string.Join(", ", ids.Distinct(StringComparer.Ordinal).Select(id => $"'{id}'"));
    foreach (var table in library.Rows("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';"))
    {
      foreach (var column in library.Rows($"SELECT name FROM pragma_table_info('{table}');"))
      {
        var left = library.Scalar<long>($"SELECT COUNT(*) FROM \"{table}\" WHERE \"{column}\" IN ({gone});");
        Require(left == 0, $"{table}.{column} still names {left} of the file copies, revisions or minnex items that went.");
      }
    }
  }

  /// <summary>
  /// An import's problems: every file a step could not handle, once each with its path, the source folders that cannot
  /// be reached now, and the room left on the library's drive; a file a later try of the failed files did handle drops out.
  /// </summary>
  private static void AnImportSaysWhichFilesFailedAndWhichFoldersAreOutOfReach()
  {
    using var library = new Library();
    var folder = library.Folder("broken");
    File.WriteAllBytes(Path.Combine(folder, "empty.jpg"), Array.Empty<byte>());
    File.WriteAllText(Path.Combine(folder, "text.jpg"), "not a photo");
    WritePhoto(Path.Combine(folder, "fine.jpg"), "F1");
    var scan = library.Import(folder);
    // Reading the empty file failed with its path; making a preview of the other failed on its photo, which carries
    // no path of its own, as the engine records them.
    LibraryTestRecords.EnsureJob(library.DatabasePath, scan.JobId, "metadata_extraction", "generate_thumbnails");
    var empty = library.CopyAt("empty.jpg");
    var text = library.CopyAt("text.jpg");
    library.Execute($$"""
        INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, minnex_item_id, item_index, state, error_message, created_at, completed_at)
        VALUES ('item_failed_1', '{{LibraryTestRecords.SubtaskId(scan.JobId, "metadata_extraction")}}', '{{scan.JobId}}', '{{Path.Combine(folder, "empty.jpg").Replace("'", "''")}}', '{{empty.MinnexItemId}}', 0, 'failed', 'The file is empty', '2026-10-01T12:00:00.000Z', '2026-10-01T12:00:00.000Z'),
               ('item_failed_2', '{{LibraryTestRecords.SubtaskId(scan.JobId, "generate_thumbnails")}}', '{{scan.JobId}}', NULL, '{{text.MinnexItemId}}', 1, 'failed', 'Premature end of JPEG file', '2026-10-01T12:00:00.000Z', '2026-10-01T12:00:00.000Z');
        UPDATE job_subtasks SET failed_items = 1 WHERE id IN ('{{LibraryTestRecords.SubtaskId(scan.JobId, "metadata_extraction")}}', '{{LibraryTestRecords.SubtaskId(scan.JobId, "generate_thumbnails")}}');
        """);
    var problems = ImportProblems.Read(library.DatabasePath, scan.JobId)!;
    var failed = problems["failed"]!;
    var paths = failed["files"]!.AsArray().Select(file => file!["path"]?.GetValue<string>()).ToArray();
    Require(failed["total"]!.GetValue<long>() == 2 && paths.Length == 2, $"Each failed file is listed once; got {failed.ToJsonString()}.");
    Require(paths.All(path => path is not null && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)), $"Each failed file has its path in the folder; got {string.Join(", ", paths)}.");
    Require(!paths.Any(path => path!.EndsWith("fine.jpg", StringComparison.Ordinal)), "A photo that came in is no problem.");
    Require(problems["missingFolders"]!.AsArray().Count == 0, "A folder that is there is not missing.");
    Require(problems["room"] is null || problems["room"]!["freeBytes"]!.GetValue<long>() > 0, "The room left on the library's drive is told.");

    // The folder goes away: it is out of reach, on a drive that is still connected.
    var moved = folder + "-moved";
    Directory.Move(folder, moved);
    var missing = ImportProblems.Read(library.DatabasePath, scan.JobId)!["missingFolders"]!.AsArray();
    Require(missing.Count == 1 && missing[0]!["path"]!.GetValue<string>() == folder && missing[0]!["driveConnected"]!.GetValue<bool>(), $"A folder that went away is out of reach on a connected drive; got {missing.ToJsonString()}.");
    Require(ImportProblems.Read(library.DatabasePath, scan.JobId)!["failed"]!["files"]!.AsArray().All(file => file!["exists"]?.GetValue<bool>() == false), "A failed file that is not there now says so.");
    Directory.Move(moved, folder);
    Require(ImportProblems.Read(library.DatabasePath, "job_unknown") is null, "An unknown import has no problems to tell.");

    // The files are skipped: the import says so at once, and lists them again when asked.
    var digests = new ImportDigestService(library.DatabasePath);
    Require(digests.Tallies(scan.JobId)!["failuresSkipped"]!.GetValue<bool>() == false, "An import's failed files ask for a look until skipped.");
    Require(ImportProblems.SetSkipped(library.DatabasePath, scan.JobId, true) && digests.Tallies(scan.JobId)!["failuresSkipped"]!.GetValue<bool>(), "Skipped, the import says so at the next read.");
    Require(ImportProblems.Read(library.DatabasePath, scan.JobId)!["failed"]!["total"]!.GetValue<long>() == 2, "Skipped files are still listed in the import's problems.");
    Require(ImportProblems.SetSkipped(library.DatabasePath, scan.JobId, false) && !digests.Tallies(scan.JobId)!["failuresSkipped"]!.GetValue<bool>(), "Listed again, they ask for a look again.");
    Require(!ImportProblems.SetSkipped(library.DatabasePath, "job_unknown", true), "An unknown import cannot be skipped.");
  }

  /// <summary>
  /// Undoing an import takes out the minnex items it brought in, with every row about them, their files and their
  /// previews; a changed item stays; the other import is untouched; and importing the folder again finds the files new.
  /// </summary>
  private static void UndoingAnImportTakesOutWhatItBroughtAndLeavesNothingBehind()
  {
    using var library = new Library();
    var kept = library.Folder("kept");
    WritePhoto(Path.Combine(kept, "k1.jpg"), "K1");
    WritePhoto(Path.Combine(kept, "k2.jpg"), "K2");
    library.Process(library.Import(kept));
    var undone = library.Folder("undone");
    WritePhoto(Path.Combine(undone, "u1.jpg"), "U1");
    WritePhoto(Path.Combine(undone, "u2.jpg"), "U2");
    WritePhoto(Path.Combine(undone, "nested", "u3.jpg"), "U3");
    var scan = library.Import(undone);
    library.Process(scan);
    var changed = library.CopyAt("nested/u3.jpg");
    library.Execute($"UPDATE minnex_items SET has_user_intent = 1 WHERE id = '{changed.MinnexItemId}';");
    var gone = new[] { library.CopyAt("u1.jpg"), library.CopyAt("u2.jpg") };
    // The two are one photo now (merged as copies), and a derived row still names the id merged away.
    var survivor = library.MinnexItemService.Merge(gone[1].MinnexItemId, gone[0].MinnexItemId, "duplicate")!;
    var mergedAway = survivor == gone[0].MinnexItemId ? gone[1].MinnexItemId : gone[0].MinnexItemId;
    library.Execute($"INSERT INTO item_days (minnex_item_id, date, rough, located, video) VALUES ('{mergedAway}', '2026-01-01', 0, 0, 0);");
    // A face found on it, with the embedding and nearest faces kept by the face's ordinal.
    AddDetectedFace(library, "face_undone", survivor, gone.First(copy => copy.MinnexItemId == survivor).FileCopyId, 0.4, 0.4);
    var faceOrdinal = library.Scalar<long>("SELECT ordinal FROM faces WHERE id = 'face_undone';");
    library.Execute($"""
        INSERT INTO face_embeddings (face_ordinal, model, vector) VALUES ({faceOrdinal}, 'test', zeroblob(512));
        INSERT INTO face_neighbors (face_ordinal, model, neighbors) VALUES ({faceOrdinal}, 'test', x'');
        """);
    var revisions = gone.SelectMany(copy => library.Rows($"SELECT id FROM file_copy_revisions WHERE file_copy_id = '{copy.FileCopyId}';")).ToArray();
    var previews = gone.SelectMany(copy => library.Rows($"SELECT t.file_path FROM thumbnail_artifacts AS t JOIN file_copy_revisions AS r ON r.id = t.revision_id WHERE r.file_copy_id = '{copy.FileCopyId}';"))
        .Select(path => LibraryFiles.FullPath(LibraryFiles.Folder(library.DatabasePath), path))
        .ToArray();
    Require(previews.Length > 0 && previews.All(File.Exists), "The undone photos have previews on disk to start with.");

    var plan = ImportUndo.Plan(library.DatabasePath, scan.JobId)!;
    Require(plan is { Photos: 1, KeptChanged: 1, KeptShared: 0, Undone: false }, $"The plan takes out the unchanged photo (its two files) and keeps the changed one; got {plan}.");
    var requests = new EngineDerivationRequests(library.DatabasePath);
    var result = ImportUndo.Undo(library.DatabasePath, scan.JobId, () => DateTimeOffset.Parse("2026-10-01T12:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), requests)!.Value;
    Require(result.Plan.Photos == 1 && result.Removed.Count == 1, "Undoing takes out the photo.");
    var restarted = new EngineDerivationRequests(library.DatabasePath);
    restarted.Restore();
    Require(
        requests.AnyPending && restarted.AnyPending
          && library.Rows("SELECT derivation || ' ' || json_extract(reason, '$.refs.undoneImportJobId') FROM engine_requests WHERE job_id IS NULL;").SequenceEqual(new[] { $"{EngineDerivationRequests.ImportUndone} {scan.JobId}" }),
        "What follows the undo is asked for in its own write: kept in the library, with the undone import as its reason, for an engine that stops right after.");
    Require(
        result.RemainingNeighbours.Count == 0 && restarted.Snapshot().Single() is { WholeLibrary: true, Items: 0 },
        $"No photo shared a stack, a day or a place with the one that went, so it asks for the whole library, never for a photo that only stands for it; got {restarted.Snapshot().Single()}.");
    foreach (var file in result.ThumbnailFiles)
    {
      File.Delete(file);
    }

    Require(previews.All(file => !File.Exists(file)), "Their preview files go.");
    Require(library.Count("minnex_items") == 3 && library.Count("file_copies") == 3, "The other import's photos and the changed photo stay.");
    Require(File.Exists(Path.Combine(undone, "u1.jpg")) && File.Exists(Path.Combine(undone, "u2.jpg")), "No file on disk is touched.");

    // Not one row of any table still names a photo, file copy, revision or face that went.
    var removed = gone.SelectMany(copy => new[] { copy.MinnexItemId, copy.FileCopyId }).Concat(revisions).Append(mergedAway).ToHashSet(StringComparer.Ordinal);
    foreach (var table in library.Rows("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';"))
    {
      foreach (var column in library.Rows($"SELECT name FROM pragma_table_info('{table}');"))
      {
        var left = library.Scalar<long>($"SELECT COUNT(*) FROM \"{table}\" WHERE \"{column}\" IN ({string.Join(", ", removed.Select(id => $"'{id}'"))});");
        Require(left == 0, $"{table}.{column} still names {left} of the photos, copies or revisions that went.");
      }
    }

    Require(
        library.Count($"face_embeddings WHERE face_ordinal = {faceOrdinal}") == 0 && library.Count($"face_neighbors WHERE face_ordinal = {faceOrdinal}") == 0,
        "The embedding and nearest faces of a face that went go with it.");

    Require(result.Plan.UndoneAt == "2026-10-01T12:00:00.000Z", "Undoing says when it took the photo out.");
    Require(
        ImportUndo.Plan(library.DatabasePath, scan.JobId) is { Undone: true, Photos: 1, UndoneAt: "2026-10-01T12:00:00.000Z" }
          && ImportUndo.UndoneImports(library.DatabasePath)[scan.JobId] is { Photos: 1, UndoneAt: "2026-10-01T12:00:00.000Z" },
        "An undone import says what it took out, and when.");
    Require(
        ImportUndo.Undo(library.DatabasePath, scan.JobId, () => DateTimeOffset.Parse("2026-10-01T12:01:00.000Z", System.Globalization.CultureInfo.InvariantCulture), requests)!.Value is { Removed.Count: 0, Plan.UndoneAt: "2026-10-01T12:00:00.000Z" },
        "Undoing again takes out nothing more, and says when it was undone.");

    var again = library.Import(undone);
    Require(again.Count("new") == 2 && again.Count("unchanged") == 1, $"Importing the folder again finds the two files new; got {again}.");
    Require(library.Count("minnex_items") == 5, "They come back as photos of their own.");
  }

  /// <summary>A look at a folder counts its photos, and the files the library has of it, of the folder above and of one inside.</summary>
  private static void AFolderLookTellsWhatTheLibraryAlreadyHasOfIt()
  {
    using var library = new Library();
    var folder = library.Folder("family");
    WritePhoto(Path.Combine(folder, "a.jpg"), "A");
    WritePhoto(Path.Combine(folder, "b.jpg"), "B");
    WritePhoto(Path.Combine(folder, "summer", "c.jpg"), "C");
    WritePhoto(Path.Combine(folder, "summer", "beach", "d.jpg"), "D");
    var other = library.Folder("other");
    WritePhoto(Path.Combine(other, "e.jpg"), "E");
    library.Import(folder);
    WritePhoto(Path.Combine(folder, "new.jpg"), "N");

    Require(AddPhotosEndpoints.AlreadyHere(library.DatabasePath, folder) == 4, "Every imported file of the folder is already here.");
    Require(AddPhotosEndpoints.AlreadyHere(library.DatabasePath, Path.Combine(folder, "summer")) == 2, "A folder inside an imported one has its own files already here, with its folders' files.");
    Require(AddPhotosEndpoints.AlreadyHere(library.DatabasePath, Path.Combine(folder, "summer", "beach")) == 1, "A folder two levels down has only its own files already here.");
    Require(AddPhotosEndpoints.AlreadyHere(library.DatabasePath, library.Root) == 4, "The folder above an imported one has the imported files already here.");
    Require(AddPhotosEndpoints.AlreadyHere(library.DatabasePath, other) == 0, "A folder never imported has nothing already here.");
    Require(AddPhotosEndpoints.AlreadyHere(library.DatabasePath, folder + "x") == 0, "A folder whose name only starts like an imported one has nothing already here.");

    var look = AddPhotosEndpoints.Look(folder, library.DatabasePath, MediaFormatCatalog.CreateDefault(), CancellationToken.None);
    Require(look.Photos == 5 && look.Videos == 0 && look.AlreadyHere == 4 && look.Name == "family", $"The look should count five photos, four already here; got {look}.");
    Require(look.Samples == 0, "Files too small to be photos are never shown as samples.");
  }

  private static void AFirstImportGivesEveryFileOneFileCopyRevisionAndMinnexItem()
  {
    using var library = new Library();
    var folder = library.Folder("first");
    WritePhoto(Path.Combine(folder, "a.jpg"), "A");
    WritePhoto(Path.Combine(folder, "nested", "b.jpg"), "B");
    WritePhoto(Path.Combine(folder, "nested", "deeper", "c.png"), "C");

    var scan = library.Import(folder);

    Require(scan.Items.Count == 3 && scan.Count("new") == 3 && scan.Count("checked") == 3, $"A first import should find three new files; got {scan}.");
    Require(library.Count("source_folders") == 1 && library.Count("source_folder_locations") == 1, "A first import should add one source folder with its location on this host.");
    Require(
        library.Count("file_copies") == 3 && library.Count("minnex_items") == 3 && library.Count("file_copy_revisions") == 3
        && library.Count("file_copy_paths") == 3 && library.Count("discovered_files") == 3,
        "Each file should get one file copy, one minnex item, one revision, one path and one discovered file.");
    Require(
        library.Scalar<long>("""
            SELECT COUNT(*)
            FROM file_copies AS c
            JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.canonical_file_copy_id = c.id AND m.shown_revision_id = c.active_revision_id
            JOIN file_copy_revisions AS r ON r.id = c.active_revision_id AND r.seq = 1 AND r.state = 'active'
            WHERE c.state = 'present' AND m.state = 'active' AND m.file_copy_count = 1 AND m.all_copies_missing = 0;
            """) == 3,
        "Each minnex item should show the active first revision of its one file copy.");
    Require(
        library.Scalar<string>("SELECT group_concat(relative_path, '|') FROM (SELECT relative_path FROM file_copies ORDER BY relative_path);") == "a.jpg|nested/b.jpg|nested/deeper/c.png",
        "Relative paths should be relative to the source folder root, with '/' separators.");
    Require(library.Scalar<string>($"SELECT scan_state FROM job_source_folders WHERE job_id = '{scan.JobId}';") == "scanned", "The job's source folder should be scanned.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM source_folder_locations WHERE last_complete_scan_at IS NOT NULL;") == 1, "A complete scan should be recorded on the location.");
    if (library.IdReliability() == "strong")
    {
      Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copies WHERE fs_file_id IS NOT NULL AND fs_volume_id IS NOT NULL;") == 3, "The file ids of the listing should be recorded.");
    }

    var page = library.Queries.ListMinnexItems();
    Require(page.Total == 3 && page.Items.All(item => item.ShownState == ShownStates.Present && item.FileCopyCount == 1), "The grid should list the three minnex items as present.");
  }

  private static void ASecondImportOfAnUnchangedFolderCreatesNothingAndReadsNothing()
  {
    using var library = new Library();
    var folder = library.Folder("unchanged");
    var paths = Enumerable.Range(0, 50)
        .Select(index => WritePhoto(Path.Combine(folder, $"sub_{index % 5}", $"IMG_{index:D4}.jpg"), $"P{index}"))
        .ToArray();
    library.Import(folder);
    var before = library.IdentitySnapshot();

    Scan second;
    using (new ReadBlock(paths))
    {
      second = library.Import(folder);
    }

    Require(second.Items.Count == 0, "A second import of an unchanged folder should emit no work.");
    Require(
        second.Count("checked") == 50 && second.Count("unchanged") == 50
        && second.Count("new") + second.Count("changed") + second.Count("moved") + second.Count("missing") + second.Count("vanished") == 0,
        $"Every file should be reported unchanged, and none read; got {second}.");
    Require(library.Count($"discovered_files WHERE job_id = '{second.JobId}'") == 0, "A second import should record no discovered files.");
    Require(library.IdentitySnapshot() == before, "A second import should create or change no file copies, revisions, minnex items, paths or events.");
  }

  /// <summary>
  /// An unchanged file whose last import left a step blocked or failed (a model that was not installed) is emitted
  /// again, with its active revision; once an import of it leaves no step blocked or failed, it is not.
  /// </summary>
  private static void ASecondImportRunsTheUnchangedFilesItsLastImportLeftUnfinished()
  {
    using var library = new Library();
    var folder = library.Folder("unfinished");
    var blocked = WritePhoto(Path.Combine(folder, "blocked.jpg"), "B");
    var failed = WritePhoto(Path.Combine(folder, "failed.jpg"), "F");
    WritePhoto(Path.Combine(folder, "clean.jpg"), "C");
    var first = library.Import(folder);
    var discovery = library.Scalar<string>($"SELECT id FROM job_subtasks WHERE job_id = '{first.JobId}' AND stage_id = 'discovery';");
    void Row(string path, string state) => library.Execute($"""
        INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, item_index, state, created_at, completed_at, discovered_file_id)
        VALUES ('{Guid.NewGuid():N}', '{discovery}', '{first.JobId}', '{path.Replace("'", "''", StringComparison.Ordinal)}', 0, '{state}',
                '2026-01-01T00:00:01.000Z', '2026-01-01T00:00:01.000Z', '{first.Items.Single(item => item.FilePath == path).DiscoveredFileId}');
        """);
    Row(blocked, "blocked");
    Row(failed, "failed");

    var second = library.Import(folder);

    Require(second.Items.Select(item => item.FilePath).Order(StringComparer.Ordinal).SequenceEqual(new[] { blocked, failed }.Order(StringComparer.Ordinal)),
        $"The second import should run again only the files with a blocked or failed step; got {string.Join(", ", second.Items.Select(item => item.FilePath))}.");
    Require(second.Count("unchanged") == 3, $"The files are still counted unchanged; got {second}.");
    Require(library.Count($"discovered_files WHERE job_id = '{second.JobId}' AND outcome = 'unfinished'") == 2, "The files run again are recorded as unfinished.");
    Require(library.Count($"discovered_files AS d JOIN file_copies AS c ON c.id = d.file_copy_id WHERE d.job_id = '{second.JobId}' AND d.revision_id = c.active_revision_id") == 2,
        "An unfinished file runs again with its active revision.");
    Require(library.Import(folder).Items.Count == 0, "A third import should run nothing: the second left no step blocked or failed.");
  }

  /// <summary>
  /// An incremental watched-folder scan (RetryUnfinished = false) fast-skips unchanged files even when an earlier
  /// import left a step blocked or failed, and emits only newly added files.
  /// </summary>
  private static void AWatchedFolderScanSkipsHistoricalUnfinishedFilesAndImportsOnlyNew()
  {
    using var library = new Library();
    var folder = library.Folder("watch_incremental");
    var blocked = WritePhoto(Path.Combine(folder, "blocked.jpg"), "B");
    var failed = WritePhoto(Path.Combine(folder, "failed.jpg"), "F");
    WritePhoto(Path.Combine(folder, "clean.jpg"), "C");
    var first = library.Import(folder);
    var discovery = library.Scalar<string>($"SELECT id FROM job_subtasks WHERE job_id = '{first.JobId}' AND stage_id = 'discovery';");
    void Row(string path, string state) => library.Execute($"""
        INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, item_index, state, created_at, completed_at, discovered_file_id)
        VALUES ('{Guid.NewGuid():N}', '{discovery}', '{first.JobId}', '{path.Replace("'", "''", StringComparison.Ordinal)}', 0, '{state}',
                '2026-01-01T00:00:01.000Z', '2026-01-01T00:00:01.000Z', '{first.Items.Single(item => item.FilePath == path).DiscoveredFileId}');
        """);
    Row(blocked, "blocked");
    Row(failed, "failed");

    var added = WritePhoto(Path.Combine(folder, "new.jpg"), "N");
    var watchScan = library.Import(new DiscoveryWalkOptions(RetryUnfinished: false), folder);

    Require(watchScan.Items.Select(item => item.FilePath).SequenceEqual(new[] { added }, StringComparer.Ordinal),
        $"A watched-folder scan should emit only newly added files; got {string.Join(", ", watchScan.Items.Select(item => item.FilePath))}.");
    Require(watchScan.Count("unchanged") == 3, $"All three already-imported files are counted unchanged; got {watchScan}.");
    Require(watchScan.Count("new") == 1, $"Only the newly added file is counted new; got {watchScan}.");
    Require(library.Count($"discovered_files WHERE job_id = '{watchScan.JobId}' AND outcome = 'unfinished'") == 0,
        "A watched-folder scan must not emit historical unfinished rows.");
  }

  /// <summary>
  /// Undoing an import of photos with osxphotos files beside them takes out the stamps the scan wrote of those files,
  /// and the rows of a table it was never told about whose declared foreign key names a file copy, revision or minnex
  /// item that goes: no row with a declared foreign key to a minnex item, file copy or revision names one that went.
  /// </summary>
  private static void UndoingAnImportWithOsxphotosFilesLeavesNoRowNamingWhatWent()
  {
    using var library = new Library();
    var (scan, copies) = ImportWithOsxphotosFiles(library);
    Require(library.Count("companion_file_stamps") == 2, "The scan stamps the osxphotos file of each photo.");
    library.Execute($"""
        CREATE TABLE copy_notes_planted (file_copy_id TEXT NOT NULL REFERENCES file_copies(id), note TEXT);
        CREATE TABLE item_notes_planted (subject TEXT NOT NULL REFERENCES minnex_items(id));
        CREATE TABLE "copy_notes""--" ("copy""id" TEXT NOT NULL REFERENCES file_copies(id));
        INSERT INTO copy_notes_planted VALUES ('{copies[0].FileCopyId}', 'a');
        INSERT INTO "copy_notes""--" VALUES ('{copies[1].FileCopyId}');
        INSERT INTO item_notes_planted VALUES ('{copies[1].MinnexItemId}');
        """);
    var revisions = copies.SelectMany(copy => library.Rows($"SELECT id FROM file_copy_revisions WHERE file_copy_id = '{copy.FileCopyId}';")).ToArray();

    var result = ImportUndo.Undo(library.DatabasePath, scan.JobId, () => DateTimeOffset.Parse("2026-11-07T01:00:00.000Z", CultureInfo.InvariantCulture), new EngineDerivationRequests(library.DatabasePath))!.Value;
    Require(result.Plan is { Photos: 2, Undone: true } && library.Count("minnex_items") == 0 && library.Count("file_copies") == 0, $"The undo takes out both photos; got {result.Plan}.");
    var removed = copies.SelectMany(copy => new[] { copy.MinnexItemId, copy.FileCopyId }).Concat(revisions).ToHashSet(StringComparer.Ordinal);
    var children = library.Rows("""
        SELECT m.name || '.' || f."from" FROM sqlite_master AS m, pragma_foreign_key_list(m.name) AS f
        WHERE m.type = 'table' AND f."table" IN ('minnex_items', 'file_copies', 'file_copy_revisions') ORDER BY 1;
        """);
    Require(children.Contains("companion_file_stamps.file_copy_id") && children.Contains("copy_notes_planted.file_copy_id") && children.Contains("copy_notes\"--.copy\"id"), $"The check reads the declared foreign keys; got {string.Join(", ", children)}.");
    foreach (var child in children)
    {
      var (table, column) = (child[..child.IndexOf('.', StringComparison.Ordinal)], child[(child.IndexOf('.', StringComparison.Ordinal) + 1)..]);
      var left = library.Scalar<long>($"SELECT COUNT(*) FROM \"{table.Replace("\"", "\"\"", StringComparison.Ordinal)}\" WHERE \"{column.Replace("\"", "\"\"", StringComparison.Ordinal)}\" IN ({string.Join(", ", removed.Select(id => $"'{id}'"))});");
      Require(left == 0, $"{child} still names {left} of the photos, copies or revisions that went.");
    }
  }

  /// <summary>
  /// A row the undo cannot take out (here one a trigger writes back) stops it before it commits: the library keeps
  /// every photo and file, the error names the table, and once the row no longer comes back the import can be undone.
  /// </summary>
  private static void AnUndoThatARowStillBlocksChangesNothingAndNamesTheTable()
  {
    using var library = new Library();
    var (scan, copies) = ImportWithOsxphotosFiles(library);
    library.Execute($"""
        CREATE TABLE copy_marks_planted (file_copy_id TEXT NOT NULL REFERENCES file_copies(id));
        CREATE TRIGGER copy_marks_planted_stay AFTER DELETE ON copy_marks_planted BEGIN INSERT INTO copy_marks_planted VALUES (OLD.file_copy_id); END;
        INSERT INTO copy_marks_planted VALUES ('{copies[0].FileCopyId}');
        """);
    var before = string.Join("|", new[] { "minnex_items", "file_copies", "file_copy_revisions", "companion_file_stamps", "thumbnail_artifacts", "copy_marks_planted" }.Select(table => $"{table}={library.Count(table)}"));
    var clock = () => DateTimeOffset.Parse("2026-11-07T01:00:00.000Z", CultureInfo.InvariantCulture);
    try
    {
      ImportUndo.Undo(library.DatabasePath, scan.JobId, clock, new EngineDerivationRequests(library.DatabasePath));
      throw new InvalidOperationException("The undo took the photos out while a row still named one of their files.");
    }
    catch (ImportUndoBlockedException blocked)
    {
      Require(blocked.Message.Contains("copy_marks_planted", StringComparison.Ordinal) && blocked.Tables.SequenceEqual(new[] { "copy_marks_planted" }), $"The error names the table that blocks the undo; got {blocked.Message}.");
    }

    var after = string.Join("|", new[] { "minnex_items", "file_copies", "file_copy_revisions", "companion_file_stamps", "thumbnail_artifacts", "copy_marks_planted" }.Select(table => $"{table}={library.Count(table)}"));
    Require(after == before && ImportUndo.Plan(library.DatabasePath, scan.JobId) is { Undone: false, Photos: 2 }, $"A blocked undo changes nothing; before {before}, after {after}.");
    Require(ImportUndo.Rehearse(library.DatabasePath, scan.JobId, clock, new EngineDerivationRequests(library.DatabasePath))?.Message.Contains("copy_marks_planted", StringComparison.Ordinal) == true, "A rehearsal of the undo finds the same table without changing anything.");

    library.Execute("DROP TRIGGER copy_marks_planted_stay; DELETE FROM copy_marks_planted;");
    // A constraint that is not a row naming what goes keeps its own error.
    library.Execute("CREATE TRIGGER minnex_items_held BEFORE DELETE ON minnex_items BEGIN SELECT RAISE(ABORT, 'held for the test'); END;");
    try
    {
      ImportUndo.Undo(library.DatabasePath, scan.JobId, clock, new EngineDerivationRequests(library.DatabasePath));
      throw new InvalidOperationException("The undo went through a trigger that holds the photos.");
    }
    catch (SqliteException held) when (held.SqliteErrorCode == 19 && held.Message.Contains("held for the test", StringComparison.Ordinal))
    {
    }

    Require(library.Count("minnex_items") == 2, "The held undo changes nothing.");
    library.Execute("DROP TRIGGER minnex_items_held;");
    Require(ImportUndo.Rehearse(library.DatabasePath, scan.JobId, clock, new EngineDerivationRequests(library.DatabasePath)) is null, "Without the trigger the rehearsal finds nothing in the way.");
    Require(library.Count("minnex_items") == 2, "A rehearsal takes nothing out.");
    var result = ImportUndo.Undo(library.DatabasePath, scan.JobId, clock, new EngineDerivationRequests(library.DatabasePath))!.Value;
    Require(result.Plan is { Photos: 2, Undone: true } && library.Count("copy_marks_planted") == 0 && library.Count("minnex_items") == 0, $"The import can then be undone; got {result.Plan}.");
  }

  /// <summary>Imports two photos with an osxphotos file beside each, and runs both checks; returns the scan and the copies.</summary>
  private static (Scan Scan, CopyIds[] Copies) ImportWithOsxphotosFiles(Library library)
  {
    var folder = library.Folder("apple");
    var record = Path.Combine(FingerprintRepositoryTestSupport.FindRepoRoot(AppContext.BaseDirectory), "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "osxphotos", "real-26.1", "wedding.jpg.osxphotos.json");
    foreach (var name in new[] { "a1.jpg", "a2.jpg" })
    {
      var photo = WritePhoto(Path.Combine(folder, name), name.ToUpperInvariant());
      File.Copy(record, photo + ".osxphotos.json");
    }

    var scan = library.Import(folder);
    library.Process(scan);
    return (scan, new[] { library.CopyAt("a1.jpg"), library.CopyAt("a2.jpg") });
  }

  /// <summary>
  /// A photo whose osxphotos file appears, changes or goes while the photo stays as it is runs again once, with its active revision,
  /// so the new file is read; an import of the same files changes nothing.
  /// </summary>
  private static void ANewerOsxphotosFileBesideAnUnchangedPhotoRunsThePhotoAgain()
  {
    using var library = new Library();
    var folder = library.Folder("osxphotos");
    var photo = WritePhoto(Path.Combine(folder, "wedding.jpg"), "W");
    WritePhoto(Path.Combine(folder, "plain.jpg"), "P");
    var record = Path.Combine(FingerprintRepositoryTestSupport.FindRepoRoot(AppContext.BaseDirectory), "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "osxphotos", "real-26.1", "wedding.jpg.osxphotos.json");
    var sidecar = photo + ".osxphotos.json";
    File.Copy(record, sidecar);
    library.Import(folder);
    Require(library.Import(folder).Items.Count == 0, "An import of the same files runs nothing.");

    File.WriteAllText(sidecar, File.ReadAllText(record).Replace("\"wedding\"", "\"wedding\", \"Bergen 2019\"", StringComparison.Ordinal));
    var changed = library.Import(folder);
    Require(changed.Items.Select(item => item.FilePath).SequenceEqual(new[] { photo }) && changed.Count("unchanged") == 2,
        $"A newer osxphotos file runs only its photo again; got {string.Join(", ", changed.Items.Select(item => item.FilePath))}, {changed}.");
    Require(library.Count($"discovered_files WHERE job_id = '{changed.JobId}' AND outcome = 'unfinished'") == 1, "It is recorded as run again, with the photo's active revision.");
    Require(library.Import(folder).Items.Count == 0, "Once read, it is not run again.");

    File.Delete(sidecar);
    Require(library.Import(folder).Items.Count == 1, "A photo whose osxphotos file is gone runs again once.");
    Require(library.Import(folder).Items.Count == 0, "And then not.");
    File.Copy(record, sidecar);
    Require(library.Import(folder).Items.Count == 1, "A file that comes back runs its photo once more.");
  }

  private static void ASubfolderOrTheSameFolderTwiceIsScannedAsOneSourceFolder()
  {
    using var library = new Library();
    var folder = library.Folder("library");
    WritePhoto(Path.Combine(folder, "a.jpg"), "A");
    WritePhoto(Path.Combine(folder, "sub", "b.jpg"), "B");
    WritePhoto(Path.Combine(folder, "sub", "c.jpg"), "C");

    var twice = library.Import(folder, folder);
    Require(twice.Count("checked") == 3 && twice.Count("new") == 3, $"The same folder selected twice should be scanned once; got {twice}.");
    Require(library.Count("source_folders") == 1 && library.Count("file_copies") == 3, "The same folder selected twice should be one source folder.");
    Require(
        library.Count($"job_source_folders WHERE job_id = '{twice.JobId}' AND scan_state = 'scanned'") == 2,
        "Both selections should be recorded, and both end scanned.");

    var sub = library.Import(Path.Combine(folder, "sub"));
    Require(sub.Count("checked") == 2 && sub.Count("unchanged") == 2, $"A subfolder of a source folder should scan only that subfolder; got {sub}.");
    Require(library.Count("source_folders") == 1, "A subfolder should resolve to its source folder.");
    Require(library.Scalar<string>($"SELECT relative_root FROM job_source_folders WHERE job_id = '{sub.JobId}';") == "sub", "The selection should record the subfolder inside the source folder.");

    var both = library.Import(Path.Combine(folder, "sub"), folder);
    Require(both.Count("checked") == 3 && both.Count("unchanged") == 3, $"A subfolder selected with its source folder should be scanned once, as part of it; got {both}.");
    Require(library.Count($"job_source_folders WHERE job_id = '{both.JobId}' AND scan_state = 'scanned'") == 2, "The covered selection should end scanned with the folder that covers it.");
  }

  private static void AParentFolderAbsorbsSourceFoldersAndKeepsTheirIds()
  {
    using var library = new Library();
    var parent = library.Folder("parent");
    WritePhoto(Path.Combine(parent, "2024", "a.jpg"), "A");
    WritePhoto(Path.Combine(parent, "2025", "b.jpg"), "B");
    WritePhoto(Path.Combine(parent, "loose.jpg"), "L");
    library.Import(Path.Combine(parent, "2024"));
    library.Import(Path.Combine(parent, "2025"));
    var a = library.CopyAt("a.jpg");
    var b = library.CopyAt("b.jpg");

    var scan = library.Import(parent);

    Require(scan.Count("new") == 1 && scan.Count("unchanged") == 2, $"The parent's scan should find only the loose file new; got {scan}.");
    Require(library.Count("source_folders WHERE retired_into_id IS NULL") == 1 && library.Count("source_folders WHERE retired_into_id IS NOT NULL") == 2, "The parent should absorb the two source folders below it.");
    Require(library.Count("source_folder_locations") == 1, "Absorbed source folders should give up their locations.");
    Require(library.CopyAt("2024/a.jpg") == a && library.CopyAt("2025/b.jpg") == b, "Absorbed file copies should keep their ids under the new relative paths.");
    Require(library.MinnexItemOf(a.FileCopyId) == a.MinnexItemId && library.MinnexItemOf(b.FileCopyId) == b.MinnexItemId, "Absorbed file copies should keep their minnex items.");
    Require(library.Count("file_copies") == 3 && library.Count("minnex_items") == 3, "Absorbing should create no records for files already in the library.");
    Require(library.Count($"file_copy_paths WHERE file_copy_id = '{a.FileCopyId}' AND relative_path = '2024/a.jpg'") == 1, "The path history should follow the new root.");
  }

  /// <summary>
  /// A parent folder that absorbs source folders gives their file copies new paths: the scan asks for their photos to
  /// take their folders again, and not for the new file beside them.
  /// </summary>
  private static void AnAbsorbedSourceFolderAsksForItsPhotosFoldersAgain()
  {
    using var library = new Library();
    var parent = library.Folder("parent");
    WritePhoto(Path.Combine(parent, "2024", "a.jpg"), "A");
    WritePhoto(Path.Combine(parent, "2025", "b.jpg"), "B");
    WritePhoto(Path.Combine(parent, "loose.jpg"), "L");
    library.Import(Path.Combine(parent, "2024"));
    library.Import(Path.Combine(parent, "2025"));
    var a = library.CopyAt("a.jpg");
    var b = library.CopyAt("b.jpg");
    Require(FolderRequests(library).Count == 0, "Files found new ask for nothing: they have no earlier path.");

    library.Import(parent);

    var asked = FolderRequests(library);
    var loose = library.CopyAt("loose.jpg");
    Require(
        asked.Count == 1 && asked[0].OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(new[] { a.MinnexItemId, b.MinnexItemId }.OrderBy(id => id, StringComparer.Ordinal)),
        $"One request names the two absorbed photos; got {string.Join(" / ", asked.Select(ids => string.Join(", ", ids)))}.");
    Require(!asked.SelectMany(ids => ids).Contains(loose.MinnexItemId), "The new file beside them is not asked for.");
  }

  /// <summary>A rename that changes only the letter case of a file in a source folder that ignores case asks for its photo's folder again.</summary>
  private static void ARenameThatChangesOnlyLetterCaseAsksForThePhotosFolderAgain()
  {
    using var library = new Library();
    var folder = library.Folder("case");
    var lower = WritePhoto(Path.Combine(folder, "a.jpg"), "A");
    library.Import(folder);
    var copy = library.CopyAt("a.jpg");
    if (library.Scalar<long>("SELECT ignores_case FROM source_folders ORDER BY id LIMIT 1;") != 1)
    {
      // A source folder that tells letter case apart sees another file, not a rename.
      return;
    }

    File.Move(lower, Path.Combine(folder, "A.jpg"));
    library.Import(folder);

    Require(library.Scalar<string>($"SELECT relative_path FROM file_copies WHERE id = '{copy.FileCopyId}';") == "A.jpg", "The file copy takes the new spelling.");
    var asked = FolderRequests(library);
    Require(asked.Count == 1 && asked[0].SequenceEqual(new[] { copy.MinnexItemId }), $"One request names the renamed photo; got {string.Join(" / ", asked.Select(ids => string.Join(", ", ids)))}.");
  }

  /// <summary>A file moved to another folder asks for its photo's folder again.</summary>
  private static void AMovedFileAsksForThePhotosFolderAgain()
  {
    using var library = new Library();
    var folder = library.Folder("moved");
    var before = WritePhoto(Path.Combine(folder, "Old", "a.jpg"), "A");
    WritePhoto(Path.Combine(folder, "b.jpg"), "B");
    library.ImportForMoves(folder);
    var copy = library.CopyAt("Old/a.jpg");

    var after = Path.Combine(folder, "New place", "a.jpg");
    Directory.CreateDirectory(Path.GetDirectoryName(after)!);
    File.Move(before, after);
    var scan = library.Import(folder);

    Require(scan.Count("moved") == 1 && library.CopyAt("New place/a.jpg") == copy, $"The file copy moved; got {scan}.");
    var asked = FolderRequests(library);
    Require(asked.Count == 1 && asked[0].SequenceEqual(new[] { copy.MinnexItemId }), $"One request names the moved photo; got {string.Join(" / ", asked.Select(ids => string.Join(", ", ids)))}.");
  }

  /// <summary>A second scan of files that did not change asks for no folder.</summary>
  private static void AnUnchangedFileAsksForNothing()
  {
    using var library = new Library();
    var folder = library.Folder("unchanged");
    WritePhoto(Path.Combine(folder, "a.jpg"), "A");
    WritePhoto(Path.Combine(folder, "Sub", "b.jpg"), "B");
    library.Import(folder);

    var scan = library.Import(folder);

    Require(scan.Count("unchanged") == 2, $"Both files are unchanged; got {scan}.");
    Require(FolderRequests(library).Count == 0, "Unchanged files ask for nothing.");
  }

  /// <summary>The minnex items of each request the scans saved for photos to take their file name and folder again.</summary>
  private static IReadOnlyList<string[]> FolderRequests(Library library)
  {
    using var connection = ThumbnailTestSupport.OpenConnection(library.DatabasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_ids FROM engine_requests WHERE derivation = $derivation ORDER BY created_at, request_id;";
    command.Parameters.AddWithValue("$derivation", EngineDerivationRequests.ItemFolders);
    var requests = new List<string[]>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      requests.Add(JsonSerializer.Deserialize<string[]>(reader.GetString(0))!);
    }

    return requests;
  }

  private static void TwoByteIdenticalFilesAreTwoFileCopies()
  {
    using var library = new Library();
    var folder = library.Folder("identical");
    var original = WritePhoto(Path.Combine(folder, "one.jpg"), "A");
    var copy = Path.Combine(folder, "copy", "one.jpg");
    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
    File.Copy(original, copy);
    File.SetLastWriteTimeUtc(copy, FileTime);

    var scan = library.Import(folder);
    library.Fingerprint(scan);

    Require(scan.Count("new") == 2, "Both files should be new.");
    Require(library.Count("file_copies") == 2 && library.Count("minnex_items") == 2, "Two byte-identical files should be two file copies in two minnex items.");
    Require(library.Scalar<long>("SELECT COUNT(DISTINCT content_hash_hex) FROM fingerprints;") == 1, "Both file copies should have the same content hash.");
  }

  /// <summary>
  /// Right after its fingerprint, a new file whose bytes a photo already has joins that photo as one of its file copies,
  /// with its own path: a copy of a photo an earlier import brought, and copies of one photo inside the import, where
  /// the oldest minnex item of the bytes is the photo. The minnex item the scan made for the copy is gone and resolves to
  /// the photo; the photo keeps the file it shows and counts the copy; the pair is recorded as the same bytes, joined
  /// without a comparison; and the merge is in the photo's history. Every other file is a photo of its own.
  /// </summary>
  private static void ANewFileWithThePhotosBytesJoinsItAsOneOfItsFileCopies()
  {
    using var library = new Library();
    var first = library.Folder("first");
    var original = WritePhoto(Path.Combine(first, "a.jpg"), "A");
    WritePhoto(Path.Combine(first, "b.jpg"), "B");
    var firstScan = library.Import(first);
    library.Process(firstScan);
    Require(library.Join(firstScan).Values.All(decision => decision.Decision == CopyDecisions.Photo), "Files of their own bytes are photos of their own.");
    var photo = library.CopyAt("a.jpg");
    var shownBefore = library.ShownRevision(photo.MinnexItemId);

    var second = library.Folder("second");
    File.Copy(original, Path.Combine(Directory.CreateDirectory(Path.Combine(second, "phone")).FullName, "IMG_0001.jpg"));
    WritePhoto(Path.Combine(second, "c.jpg"), "C");
    WritePhoto(Path.Combine(second, "backup", "c.jpg"), "C");
    WritePhoto(Path.Combine(second, "d.jpg"), "D");
    var scan = library.Import(second);
    library.Fingerprint(scan);
    var scanned = new[] { "phone/IMG_0001.jpg", "c.jpg", "backup/c.jpg" }.ToDictionary(path => path, path => library.CopyAt(path), StringComparer.Ordinal);
    var decisions = library.Join(scan);

    var copy = library.CopyAt("phone/IMG_0001.jpg");
    Require(decisions["phone/IMG_0001.jpg"] == (CopyDecisions.Copy, photo.MinnexItemId) && copy.MinnexItemId == photo.MinnexItemId, $"A copy of a library photo joins it; got {decisions["phone/IMG_0001.jpg"]}.");
    Require(copy.FileCopyId == scanned["phone/IMG_0001.jpg"].FileCopyId && library.CopyAt("a.jpg").FileCopyId == photo.FileCopyId, "Each file stays its own file copy with its own path.");
    var cPhoto = library.CopyAt("c.jpg").MinnexItemId;
    Require(
        library.CopyAt("backup/c.jpg").MinnexItemId == cPhoto
          && (cPhoto == scanned["c.jpg"].MinnexItemId || cPhoto == scanned["backup/c.jpg"].MinnexItemId)
          && decisions.Count(pair => pair.Key.EndsWith("c.jpg", StringComparison.Ordinal) && pair.Value.Decision == CopyDecisions.Copy) == 1
          && decisions.Where(pair => pair.Key.EndsWith("c.jpg", StringComparison.Ordinal)).All(pair => pair.Value.MinnexItemId == cPhoto),
        "Two files of one picture in the import are one photo, the minnex item the scan made for one of them.");
    Require(decisions["d.jpg"].Decision == CopyDecisions.Photo && library.CopyAt("d.jpg").MinnexItemId == decisions["d.jpg"].MinnexItemId, "A file of its own bytes is a photo of its own.");
    Require(library.Count("minnex_items") == 4, "The library holds the four photos, not six files.");

    var fresh = scanned["phone/IMG_0001.jpg"].MinnexItemId;
    Require(library.Count($"minnex_items WHERE id = '{fresh}'") == 0 && library.MinnexItemService.ResolveId(fresh) == photo.MinnexItemId, "The minnex item the scan made for the copy is gone and resolves to the photo.");
    Require(
        library.ShownRevision(photo.MinnexItemId) == shownBefore
          && library.Scalar<string>($"SELECT canonical_file_copy_id || '|' || file_copy_count || '|' || all_copies_missing FROM minnex_items WHERE id = '{photo.MinnexItemId}';") == $"{photo.FileCopyId}|2|0",
        "The photo keeps the file it shows and counts its copy.");
    var copies = new CopiesQueries(library.DatabasePath);
    var photoTiers = copies.FileCopyTiers(photo.FileCopyId).Tiers.Select(tier => tier.FilePath).Order(StringComparer.Ordinal).ToArray();
    Require(
        photoTiers.Length > 0 && copies.FileCopyTiers(copy.FileCopyId).Tiers.Select(tier => tier.FilePath).Order(StringComparer.Ordinal).SequenceEqual(photoTiers),
        "The copy, never decoded, shows the previews of its photo's file of the same bytes.");
    var (a, b) = string.CompareOrdinal(photo.FileCopyId, copy.FileCopyId) < 0 ? (photo.FileCopyId, copy.FileCopyId) : (copy.FileCopyId, photo.FileCopyId);
    Require(
        library.Scalar<string>($"SELECT outcome || '|' || signal || '|' || compared || '|' || COALESCE(source, '') FROM copy_pair_decisions WHERE file_copy_a_id = '{a}' AND file_copy_b_id = '{b}';") == "joined|same_bytes|0|",
        "The pair is recorded as the same bytes, joined without a comparison.");
    Require(
        library.Scalar<string>($"SELECT json_extract(detail, '$.reason') || '|' || json_extract(detail, '$.retiredMinnexItemId') FROM minnex_item_events WHERE minnex_item_id = '{photo.MinnexItemId}' AND file_copy_id = '{copy.FileCopyId}' AND kind = 'merged';") == $"{JoinExactCopiesStageExecutor.Reason}|{fresh}",
        "The photo's history tells the copy joined it by its bytes.");
    Require(library.Counter(scan, CopyStageContracts.JoinExactCopiesStageId, JoinExactCopiesStageExecutor.JoinedCounter) == 2, "The step counts the two files that joined a photo.");

    // Run again, as a resumed import does with the minnex items its scan made: the same decisions, nothing moves.
    var before = library.IdentitySnapshot();
    var again = library.Join(scan, path => scanned.TryGetValue(path, out var ids) ? ids.MinnexItemId : null);
    Require(again.OrderBy(pair => pair.Key).SequenceEqual(decisions.OrderBy(pair => pair.Key)), "Deciding again gives the same decisions.");
    Require(library.IdentitySnapshot() == before, "Deciding again changes nothing.");
  }

  /// <summary>
  /// Three files of one picture, decided as their lanes reach the writer: the first is decided while the others are not
  /// read yet, so it is the photo; the third joins the second's minnex item before the second is decided; the second,
  /// decided last, finds the photo and takes the third along. The bytes end as one photo, and every minnex item the scan
  /// made for them resolves to it.
  /// </summary>
  private static void CopiesThatJoinedAFileBeforeItWasDecidedGoWithItToThePhoto()
  {
    using var library = new Library();
    var folder = library.Folder("lanes");
    WritePhoto(Path.Combine(folder, "first.jpg"), "L");
    WritePhoto(Path.Combine(folder, "second.jpg"), "L");
    WritePhoto(Path.Combine(folder, "third.jpg"), "L");
    var scan = library.Import(folder);
    library.Fingerprint(scan);
    var scanned = new[] { "first.jpg", "second.jpg", "third.jpg" }.ToDictionary(path => path, path => library.CopyAt(path), StringComparer.Ordinal);
    var notRead = $"'{library.ActiveRevision(scanned["second.jpg"].FileCopyId)}', '{library.ActiveRevision(scanned["third.jpg"].FileCopyId)}'";
    library.Execute($"UPDATE fingerprints SET hash_status = 'partial' WHERE revision_id IN ({notRead});");
    Require(library.Join(scan, null, "first.jpg")["first.jpg"].Decision == CopyDecisions.Photo, "The first file, decided alone, is a photo.");

    library.Execute($"UPDATE fingerprints SET hash_status = 'complete' WHERE revision_id IN ({notRead});");
    // The second file's minnex item is the oldest the third file finds.
    library.Execute($"UPDATE minnex_items SET created_at = '2000-01-01T00:00:00.000Z' WHERE id = '{scanned["second.jpg"].MinnexItemId}';");
    Require(library.Join(scan, null, "third.jpg")["third.jpg"] == (CopyDecisions.Copy, scanned["second.jpg"].MinnexItemId), "The third file joins the second's minnex item.");
    var second = library.Join(scan, null, "second.jpg")["second.jpg"];
    var photo = scanned["first.jpg"].MinnexItemId;
    Require(second == (CopyDecisions.Copy, photo), $"The second file finds the photo and goes to it; got {second}.");
    Require(
        scanned.Keys.All(path => library.CopyAt(path).MinnexItemId == photo) && library.Count("minnex_items") == 1
          && scanned.Values.All(ids => library.MinnexItemService.ResolveId(ids.MinnexItemId) == photo),
        "The bytes are one photo, and every minnex item the scan made resolves to it.");
    Require(library.Scalar<long>($"SELECT file_copy_count FROM minnex_items WHERE id = '{photo}';") == 3, "The photo counts its three files.");
  }

  /// <summary>
  /// Only a file the scan found new and read whole joins a photo by its bytes: a file read part-way, and a changed file
  /// of a photo, stay as they are. The oldest of two photos with the bytes takes the
  /// copy and the two stay apart for the copy sweep. A file the user split from a photo never joins it again.
  /// </summary>
  private static void OnlyANewFileReadWholeJoinsAndTheUsersSplitKeepsItApart()
  {
    using var library = new Library();
    var folder = library.Folder("library");
    var older = WritePhoto(Path.Combine(folder, "older.jpg"), "A");
    library.Process(library.Import(folder));
    var oldest = library.CopyAt("older.jpg");
    // Two photos of the same bytes, as a library has them from before copies joined first.
    File.Copy(older, Path.Combine(folder, "newer.jpg"));
    library.Fingerprint(library.Import(folder));
    var newer = library.CopyAt("newer.jpg");

    var incoming = library.Folder("incoming");
    File.Copy(older, Path.Combine(incoming, "copy.jpg"));
    File.Copy(older, Path.Combine(incoming, "partial.jpg"));
    var scan = library.Import(incoming);
    library.Fingerprint(scan);
    var partial = library.CopyAt("partial.jpg");
    library.Execute($"UPDATE fingerprints SET hash_status = 'partial' WHERE revision_id = '{library.ActiveRevision(partial.FileCopyId)}';");
    var decisions = library.Join(scan);
    Require(decisions["copy.jpg"] == (CopyDecisions.Copy, oldest.MinnexItemId), $"The copy joins the oldest of the photos with its bytes; got {decisions["copy.jpg"]}.");
    Require(library.CopyAt("newer.jpg").MinnexItemId == newer.MinnexItemId, "The two photos stay apart: joining them is the copy sweep's.");
    Require(decisions["partial.jpg"] == (CopyDecisions.Photo, partial.MinnexItemId), "A file read part-way stays a photo of its own.");

    // The file read part-way is edited: a changed file stays the photo it is.
    WritePhoto(Path.Combine(incoming, "partial.jpg"), "P", modified: FileTime.AddHours(1));
    var changed = library.Import(incoming);
    Require(changed.Count("changed") == 1, $"The scan finds the file changed; got {changed}.");
    library.Fingerprint(changed);
    Require(library.Join(changed)["partial.jpg"] == (CopyDecisions.Photo, partial.MinnexItemId), "A file the scan did not find new keeps its minnex item.");

    // The user says the copy is not that photo: run again, it stays apart.
    var copy = library.CopyAt("copy.jpg");
    var split = library.MinnexItemService.Split(oldest.MinnexItemId, copy.FileCopyId);
    var again = library.Join(scan);
    Require(again["copy.jpg"] == (CopyDecisions.Photo, split) && library.CopyAt("copy.jpg").MinnexItemId == split, "A file the user split from the photo never joins it again.");
  }

  /// <summary>
  /// A new file with the bytes of a photo the user deleted joins that photo, which stays deleted: the content does not
  /// come back as a new photo, and a file of bytes no photo of the library has is a photo of its own.
  /// </summary>
  private static void AnExactCopyOfADeletedPhotoJoinsItAndStaysOutOfTheLibrary()
  {
    using var library = new Library();
    var folder = library.Folder("deleted");
    var gone = WritePhoto(Path.Combine(folder, "gone.jpg"), "G");
    library.Process(library.Import(folder));
    var deleted = library.CopyAt("gone.jpg");
    library.MinnexItemService.Delete(deleted.MinnexItemId);

    var again = library.Folder("again");
    File.Copy(gone, Path.Combine(again, "gone-again.jpg"));
    var scan = library.Import(again);
    library.Fingerprint(scan);
    var decisions = library.Join(scan);
    Require(decisions["gone-again.jpg"] == (CopyDecisions.Copy, deleted.MinnexItemId), "The copy joins the deleted photo.");
    Require(library.Scalar<string>($"SELECT state FROM minnex_items WHERE id = '{deleted.MinnexItemId}';") == "deleted", "The photo stays deleted.");
    Require(library.Count("minnex_items WHERE state = 'active'") == 0 && library.Queries.ListMinnexItems().Total == 0, "Nothing comes back into the library.");
  }

  /// <summary>
  /// A copy that joined a photo by its bytes has no previews of its own. When the file the photo shows goes missing,
  /// the photo shows the copy, and the previews of the missing file, whose pixels are the copy's, move to it with its
  /// picture hash: nothing is decoded, and the Files list names the copy as the file shown. When the file is found
  /// again, it shows the photo again and the previews move back.
  /// </summary>
  private static void AMissingFileGivesWayToACopyOfItsBytesWithItsPreviews()
  {
    using var library = new Library();
    var folder = library.Folder("moved");
    var original = WritePhoto(Path.Combine(folder, "original.jpg"), "M");
    library.Process(library.Import(folder));
    var photo = library.CopyAt("original.jpg");
    var shown = library.ShownRevision(photo.MinnexItemId);
    string Previews(string revisionId) => string.Join("|", library.Rows($"SELECT size_tier || '=' || file_path FROM thumbnail_artifacts WHERE revision_id = '{revisionId}' ORDER BY size_tier;"));
    var previews = Previews(shown);
    var pictureHash = library.Scalar<long>($"SELECT dhash FROM perceptual_hashes WHERE revision_id = '{shown}';");
    var copyPath = Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "copy")).FullName, "original.jpg");
    File.Copy(original, copyPath);
    var scan = library.Import(folder);
    library.Fingerprint(scan);
    library.Join(scan);
    var copy = library.CopyAt("copy/original.jpg");
    var copyRevision = library.ActiveRevision(copy.FileCopyId);
    Require(copy.MinnexItemId == photo.MinnexItemId && Previews(copyRevision).Length == 0, "The copy joined the photo and has no previews of its own.");

    var moved = Path.Combine(library.Folder("elsewhere"), "original.jpg");
    File.Move(original, moved);
    library.Import(folder);
    Require(library.ShownRevision(photo.MinnexItemId) == copyRevision, "With its file missing, the photo shows the copy of its bytes.");
    Require(
        previews.Length > 0 && Previews(copyRevision) == previews && Previews(shown).Length == 0,
        $"The previews of the missing file move to the copy; got {Previews(copyRevision)}, the missing file keeps {Previews(shown)}.");
    Require(
        library.Scalar<long>($"SELECT dhash FROM perceptual_hashes WHERE revision_id = '{copyRevision}';") == pictureHash
          && library.Scalar<long>($"SELECT COUNT(*) FROM thumbnail_artifacts WHERE revision_id = '{copyRevision}' AND id = '{copyRevision}_' || size_tier;") == previews.Split('|').Length,
        "The copy takes the picture hash, and the previews take its ids.");
    Require(library.Queries.FindShownFile(photo.MinnexItemId).FilePath == copyPath, "Its content comes from the copy of its bytes.");
    Require(library.Queries.ListMinnexItems().Items.Single(item => item.MinnexItemId == photo.MinnexItemId).ShownState == ShownStates.Present, "The photo is shown as present.");
    Require(
        library.Queries.ListFileCopies(photo.MinnexItemId)!.Single(file => file.FileCopyId == copy.FileCopyId).IsShown
          && !library.Queries.ListFileCopies(photo.MinnexItemId)!.Single(file => file.FileCopyId == photo.FileCopyId).IsShown,
        "The Files list names the copy as the file shown.");
    var copies = new CopiesQueries(library.DatabasePath);
    Require(copies.FileCopyTiers(photo.FileCopyId).Tiers.Count > 0, "The missing file still shows its pixels in Compare, through the copy of its bytes.");

    File.Move(moved, original);
    library.Import(folder);
    Require(library.ShownRevision(photo.MinnexItemId) == shown && Previews(shown) == previews && Previews(copyRevision).Length == 0, "Found again, the file shows the photo again and its previews move back.");
  }

  /// <summary>
  /// A byte-identical copy that appears while its original stays where it was is a new file copy,
  /// never a move of the original: whether the scan reaches the copy before the original in its
  /// folder, or a missing file comes back at its path while a copy of it appears elsewhere.
  /// </summary>
  private static void AnIdenticalCopyBesideItsOriginalIsANewFileCopy()
  {
    using var library = new Library();
    var folder = library.Folder("copied-later");
    var original = WritePhoto(Path.Combine(folder, "b.jpg"), "A");
    var returning = WritePhoto(Path.Combine(folder, "z", "back.jpg"), "B");
    library.Fingerprint(library.Import(folder));
    var originalCopy = library.CopyAt("b.jpg");
    var returningCopy = library.CopyAt("z/back.jpg");
    var returningBytes = File.ReadAllBytes(returning);
    File.Delete(returning);
    Require(library.Import(folder).Count("missing") == 1, "The deleted file should become missing.");

    // Copies keep the modification time, so each has the size and time of the stored file copy.
    File.Copy(original, Path.Combine(folder, "a.jpg"));
    File.SetLastWriteTimeUtc(Path.Combine(folder, "a.jpg"), FileTime);
    File.WriteAllBytes(returning, returningBytes);
    File.SetLastWriteTimeUtc(returning, FileTime);
    Directory.CreateDirectory(Path.Combine(folder, "y"));
    File.WriteAllBytes(Path.Combine(folder, "y", "copy.jpg"), returningBytes);
    File.SetLastWriteTimeUtc(Path.Combine(folder, "y", "copy.jpg"), FileTime);
    var scan = library.Import(folder);

    Require(scan.Count("new") == 2 && scan.Count("found_again") == 1 && scan.Count("moved") == 0, $"Two copies should be new and the returning file found again; got {scan}.");
    Require(library.CopyAt("b.jpg") == originalCopy, "The original should keep its file copy.");
    Require(library.CopyAt("z/back.jpg") == returningCopy, "The returning file should keep its file copy.");
    Require(library.CopyAt("a.jpg") != originalCopy && library.CopyAt("y/copy.jpg") != returningCopy, "Each copy should be a file copy of its own.");
    Require(library.Count("file_copies") == 4 && library.Count("file_copies WHERE state = 'present'") == 4, "Every file should be one present file copy.");
  }

  /// <summary>
  /// A folder link back to a folder of the scan, or to one it lists anyway, never makes a file two
  /// file copies: junctions on Windows, symbolic links on Linux and macOS, found by the folder's file id.
  /// </summary>
  private static void FolderLinksToFoldersOfTheScanAreSkipped()
  {
    using var library = new Library();
    var folder = library.Folder("links");
    WritePhoto(Path.Combine(folder, "a.jpg"), "A");
    WritePhoto(Path.Combine(folder, "sub", "b.jpg"), "B");
    CreateJunction(Path.Combine(folder, "sub", "loop"), folder);
    CreateJunction(Path.Combine(folder, "again"), Path.Combine(folder, "sub"));

    var scan = library.Import(folder);

    Require(scan.Count("new") == 2 && library.Count("file_copies") == 2, $"Each file should be one file copy, whatever links lead to it; got {scan}.");
    Require(scan.Warnings.Count(warning => warning == "folder_link_loop") == 2, "Each link to a folder the scan listed should be reported.");
    Require(
        library.Scalar<string>("SELECT group_concat(relative_path, '|') FROM (SELECT relative_path FROM file_copies ORDER BY relative_path);") == "a.jpg|sub/b.jpg",
        "The file copies should keep their paths outside the links.");
    Require(library.Scalar<string>($"SELECT scan_state FROM job_source_folders WHERE job_id = '{scan.JobId}';") == "scanned", "Skipping a link should not leave the scan incomplete.");
  }

  private static void CreateJunction(string link, string target)
  {
    if (!OperatingSystem.IsWindows())
    {
      Directory.CreateSymbolicLink(link, target);
      return;
    }

    using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true,
    }) ?? throw new InvalidOperationException("Could not start cmd.exe to create a junction.");
    process.WaitForExit();
    Require(process.ExitCode == 0, $"Creating the junction {link} should succeed: {process.StandardError.ReadToEnd()}");
  }

  private static void RenamesAndMovesKeepTheFileCopyWithoutReadingTheFile()
  {
    using var library = new Library();
    var folder = library.Folder("moves");
    var a = WritePhoto(Path.Combine(folder, "a.jpg"), "A");
    var b = WritePhoto(Path.Combine(folder, "b.jpg"), "B");
    library.ImportForMoves(folder);
    var renamedCopy = library.CopyAt("a.jpg");
    var movedCopy = library.CopyAt("b.jpg");

    var renamed = Path.Combine(folder, "renamed.jpg");
    var moved = Path.Combine(folder, "moved", "b.jpg");
    File.Move(a, renamed);
    Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
    File.Move(b, moved);
    Scan scan;
    using (library.IdReliability() == "strong" ? new ReadBlock(new[] { renamed, moved }) : null)
    {
      scan = library.Import(folder);
    }

    Require(scan.Count("moved") == 2 && scan.Count("new") + scan.Count("missing") + scan.Count("vanished") == 0, $"A rename and a move should be two moves; got {scan}.");
    Require(library.CopyAt("renamed.jpg") == renamedCopy && library.CopyAt("moved/b.jpg") == movedCopy, "A renamed or moved file should keep its file copy and minnex item.");
    Require(library.Count("file_copies") == 2 && library.Count("minnex_items") == 2, "Moves should create no records.");
    Require(
        library.Scalar<string>($"SELECT group_concat(relative_path || ':' || (left_at IS NOT NULL), '|') FROM (SELECT * FROM file_copy_paths WHERE file_copy_id = '{renamedCopy.FileCopyId}' ORDER BY seq);") == "a.jpg:1|renamed.jpg:0",
        "The path history should keep the earlier path.");
    Require(library.Count($"minnex_item_events WHERE kind = 'moved'") == 2, "Each move should appear in its minnex item's history.");
    Require(
        scan.Items.Count == 2 && library.Count($"discovered_files WHERE job_id = '{scan.JobId}' AND outcome = 'moved'") == 2,
        "A moved file should get work of this job, for what its new path tells.");
  }

  private static void AThousandRenamesAtOnceAreAThousandMoves()
  {
    const int count = 1_000;
    using var library = new Library();
    var folder = library.Folder("bulk");
    // Most of these files have one size, so every new file has same-size file copies to look at.
    var paths = Enumerable.Range(0, count).Select(index => WritePhoto(Path.Combine(folder, $"IMG_{index:D4}.jpg"), $"R{index}")).ToArray();
    var stopwatch = Stopwatch.StartNew();
    library.ImportForMoves(folder);
    var importTime = stopwatch.Elapsed;
    var ids = Enumerable.Range(0, count).Select(index => library.CopyAt($"IMG_{index:D4}.jpg")).ToArray();

    stopwatch.Restart();
    var unchanged = library.Import(folder);
    var rescanTime = stopwatch.Elapsed;
    Require(unchanged.Count("unchanged") == count, "A rescan should find every file unchanged.");

    var renamed = new string[count];
    for (var index = 0; index < count; index++)
    {
      renamed[index] = Path.Combine(folder, $"2026-01-02 {index:D4}.jpg");
      File.Move(paths[index], renamed[index]);
    }

    Scan scan;
    stopwatch.Restart();
    using (library.IdReliability() == "strong" ? new ReadBlock(renamed) : null)
    {
      scan = library.Import(folder);
    }

    var renameTime = stopwatch.Elapsed;
    Require(scan.Count("moved") == count && scan.Count("new") + scan.Count("missing") + scan.Count("changed") == 0, $"1,000 renames should be 1,000 moves; got {scan}.");
    Require(library.Count("file_copies") == count && library.Count("minnex_items") == count, "Renames should create no records.");
    for (var index = 0; index < count; index++)
    {
      Require(library.CopyAt($"2026-01-02 {index:D4}.jpg") == ids[index], $"Renamed file {index} should keep its file copy.");
    }

    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Library identity: first import of {count} files {importTime.TotalMilliseconds:0} ms; rescan unchanged {rescanTime.TotalMilliseconds:0} ms; scan after renaming all {renameTime.TotalMilliseconds:0} ms."));
  }

  /// <summary>Each name of a series now holds its neighbour's file, with equal sizes and times.</summary>
  private static void ARenumberedSeriesIsMovesNotChanges()
  {
    using var library = new Library();
    var folder = library.Folder("series");
    for (var number = 1; number <= 6; number++)
    {
      WritePhoto(Path.Combine(folder, $"IMG_000{number}.jpg"), $"S{number}");
    }

    library.Import(folder);
    if (library.IdReliability() == "unusable")
    {
      Console.WriteLine("Library identity: renumbered series skipped; this file system gives no file ids.");
      return;
    }

    library.Fingerprint(library.LastScan!);
    var ids = Enumerable.Range(1, 6).ToDictionary(number => number, number => library.CopyAt($"IMG_000{number}.jpg"));
    for (var number = 6; number >= 1; number--)
    {
      File.Move(Path.Combine(folder, $"IMG_000{number}.jpg"), Path.Combine(folder, $"IMG_000{number + 1}.jpg"));
    }

    var scan = library.Import(folder);

    Require(scan.Count("moved") == 6 && scan.Count("changed") + scan.Count("new") + scan.Count("missing") == 0, $"A renumbered series should be six moves; got {scan}.");
    for (var number = 1; number <= 6; number++)
    {
      Require(library.CopyAt($"IMG_000{number + 1}.jpg") == ids[number], $"IMG_000{number + 1}.jpg should be the file copy that was IMG_000{number}.jpg.");
    }

    Require(library.Count("file_copy_revisions") == 6, "A renumbered series should create no revisions.");
  }

  private static void AMoveToAnotherSourceFolderWithoutFileIdsKeepsTheFileCopyThroughTheContentHash()
  {
    using var library = new Library();
    var left = library.Folder("left");
    var right = library.Folder("right");
    WritePhoto(Path.Combine(left, "keep.jpg"), "K");
    var moving = WritePhoto(Path.Combine(left, "move.jpg"), "M");
    WritePhoto(Path.Combine(right, "other.jpg"), "O");
    library.Fingerprint(library.Import(left, right));
    // As on exFAT or across volumes: file ids prove nothing.
    library.Execute("UPDATE source_folder_locations SET id_reliability = 'unusable';");
    var copy = library.CopyAt("move.jpg");
    var rightFolderId = library.Scalar<string>("SELECT source_folder_id FROM file_copies WHERE relative_path = 'other.jpg';");

    File.Move(moving, Path.Combine(right, "move.jpg"));
    var scan = library.Import(left, right);

    Require(scan.Count("moved") == 1 && scan.Count("new") == 0, $"A move to another source folder should be a move through the content hash; got {scan}.");
    Require(library.CopyAt("move.jpg") == copy, "The moved file should keep its file copy and minnex item.");
    Require(library.Scalar<string>($"SELECT source_folder_id || ':' || state FROM file_copies WHERE id = '{copy.FileCopyId}';") == rightFolderId + ":present", "The file copy should be present in the other source folder.");
    Require(library.Count("file_copies") == 3 && library.Count("minnex_items") == 3, "The move should create no records.");
  }

  private static void ThreeIdenticalFilesMovedTogetherArePairedByName()
  {
    using var library = new Library();
    var folder = library.Folder("triplets");
    foreach (var name in new[] { "x", "y", "z" })
    {
      WritePhoto(Path.Combine(folder, "from", $"{name}.jpg"), "T");
    }

    library.Fingerprint(library.Import(folder));
    library.Execute("UPDATE source_folder_locations SET id_reliability = 'unusable';");
    var ids = new[] { "x", "y", "z" }.ToDictionary(name => name, name => library.CopyAt($"from/{name}.jpg"));

    for (var round = 0; round < 2; round++)
    {
      var (from, to) = round == 0 ? ("from", "to") : ("to", "from");
      Directory.Move(Path.Combine(folder, from), Path.Combine(folder, to));
      var scan = library.Import(folder);

      Require(scan.Count("moved") == 3 && scan.Count("new") + scan.Count("missing") == 0, $"Three identical files moved together should be three moves; got {scan}.");
      foreach (var (name, copy) in ids)
      {
        Require(library.CopyAt($"{to}/{name}.jpg") == copy, $"{name}.jpg should pair with the file copy of the same name, in every scan.");
      }
    }
  }

  /// <summary>
  /// Without file ids, a file edited and moved at once is a new file copy; it joins the minnex item of
  /// the file copy with its name that went missing in the same scan once the pictures match.
  /// </summary>
  private static void AnEditedFileMovedWithoutFileIdsJoinsTheMinnexItemOfItsMissingCopy()
  {
    using var library = new Library();
    var folder = library.Folder("edited-moves");
    var path = WritePhoto(Path.Combine(folder, "portrait.jpg"), "A");
    WritePhoto(Path.Combine(folder, "keeper.jpg"), "K");
    library.Process(library.Import(folder));
    library.Execute("UPDATE source_folder_locations SET id_reliability = 'unusable';");
    var before = library.CopyAt("portrait.jpg");

    File.Delete(path);
    WritePhoto(Path.Combine(folder, "edited", "portrait.jpg"), "A", extra: 30, modified: FileTime.AddMinutes(20));
    var scan = library.Import(folder);

    Require(scan.Count("new") == 1 && scan.Count("missing") == 1, $"The edited, moved file should be new and its earlier copy missing; got {scan}.");
    var created = library.CopyAt("edited/portrait.jpg");
    Require(
        library.Scalar<string>($"SELECT rename_candidate_file_copy_id FROM discovered_files WHERE file_copy_id = '{created.FileCopyId}';") == before.FileCopyId,
        "The new file copy should name the missing copy with its name as its rename candidate.");

    library.Process(scan);

    Require(library.MinnexItemOf(created.FileCopyId) == before.MinnexItemId, "Once the pictures match, the new file copy should join the minnex item of the missing copy.");
    Require(library.Count("minnex_items") == 2 && library.Count("file_copies") == 3, "The two file copies should stay separate records in one minnex item.");
    Require(library.Scalar<long>($"SELECT all_copies_missing FROM minnex_items WHERE id = '{before.MinnexItemId}';") == 0, "The minnex item should have a present file copy again.");
    Require(library.MinnexItemService.ResolveId(created.MinnexItemId) == before.MinnexItemId, "The new file copy's first minnex item id should resolve to the one it joined.");
  }

  private static void AnEditInPlaceBecomesActiveOnlyAfterBothChecks()
  {
    using var library = new Library();
    var folder = library.Folder("edits");
    var path = WritePhoto(Path.Combine(folder, "edit.jpg"), "A");
    library.Process(library.Import(folder));
    var copy = library.CopyAt("edit.jpg");
    var first = library.ActiveRevision(copy.FileCopyId);
    library.StoreEvidence(first);

    WritePhoto(path, "A", extra: 40, modified: FileTime.AddMinutes(10));
    var scan = library.Import(folder);

    Require(scan.Count("changed") == 1 && scan.Items.Count == 1, $"An edit in place should be one changed file; got {scan}.");
    var second = library.Scalar<string>($"SELECT id FROM file_copy_revisions WHERE file_copy_id = '{copy.FileCopyId}' AND seq = 2;");
    Require(library.RevisionState(second) == "pending" && library.ActiveRevision(copy.FileCopyId) == first, "The new version should wait as a pending revision while the earlier one stays active.");

    library.Fingerprint(scan);
    Require(library.RevisionState(second) == "pending", "After the byte checks alone the new revision should wait for the picture checks.");
    Require(library.Count($"file_copy_revisions WHERE id = '{second}' AND bytes_checked_at IS NOT NULL AND picture_checked_at IS NULL") == 1, "The byte checks should be recorded.");
    Require(library.ShownRevision(copy.MinnexItemId) == first, "The minnex item should keep showing the earlier revision.");

    library.Thumbnails(scan);

    Require(library.RevisionState(second) == "active" && library.RevisionState(first) == "superseded", "Both checks passed: the new revision should be active and the earlier one superseded.");
    Require(library.ActiveRevision(copy.FileCopyId) == second && library.ShownRevision(copy.MinnexItemId) == second, "The file copy and its minnex item should use the new revision.");
    Require(
        library.Count($"fingerprints WHERE revision_id = '{first}'") == 1 && library.Count($"perceptual_hashes WHERE revision_id = '{first}'") == 1
        && library.Count($"file_evidence WHERE revision_id = '{first}'") == 1,
        "The earlier revision should keep its evidence and hashes.");
    Require(library.Count($"thumbnail_artifacts WHERE revision_id = '{first}'") == 0 && library.Count($"thumbnail_artifacts WHERE revision_id = '{second}'") == 3, "Only the active revision should keep thumbnails.");
    Require(library.Count("file_copies") == 1 && library.Count("minnex_items") == 1, "An edit in place should keep the file copy and its minnex item.");
    Require(library.Count($"minnex_item_events WHERE minnex_item_id = '{copy.MinnexItemId}' AND kind = 'changed'") == 1, "The change should appear in the minnex item's history.");
  }

  /// <summary>A new modification time on the same bytes gives a pending revision that the byte checks discard.</summary>
  private static void AnEditThatKeepsTheBytesIsDiscarded()
  {
    using var library = new Library();
    var folder = library.Folder("touched");
    var path = WritePhoto(Path.Combine(folder, "touched.jpg"), "A");
    library.Process(library.Import(folder));
    var copy = library.CopyAt("touched.jpg");
    var first = library.ActiveRevision(copy.FileCopyId);

    File.SetLastWriteTimeUtc(path, FileTime.AddHours(2));
    var scan = library.Import(folder);
    Require(scan.Count("changed") == 1, "A new modification time should be checked as a change.");
    library.Fingerprint(scan);

    Require(library.Count($"file_copy_revisions WHERE file_copy_id = '{copy.FileCopyId}'") == 1 && library.ActiveRevision(copy.FileCopyId) == first, "Equal content should discard the new revision and keep the active one.");
    var again = library.Import(folder);
    Require(again.Count("unchanged") == 1 && again.Items.Count == 0, "The file copy should keep the new facts, so the next scan finds it unchanged.");
  }

  private static void EmptyAndZeroFilledVersionsAreDamagedAndNotReadAgain()
  {
    using var library = new Library();
    var folder = library.Folder("damage");
    var empty = WritePhoto(Path.Combine(folder, "empty.jpg"), "A");
    var zeros = WritePhoto(Path.Combine(folder, "zeros.jpg"), "B");
    library.Process(library.Import(folder));
    var emptyCopy = library.CopyAt("empty.jpg");
    var zerosCopy = library.CopyAt("zeros.jpg");
    var emptyFirst = library.ActiveRevision(emptyCopy.FileCopyId);
    var zerosFirst = library.ActiveRevision(zerosCopy.FileCopyId);

    File.WriteAllBytes(empty, Array.Empty<byte>());
    File.SetLastWriteTimeUtc(empty, FileTime.AddMinutes(5));
    File.WriteAllBytes(zeros, File.ReadAllBytes(zeros).Concat(new byte[70_000]).ToArray());
    File.SetLastWriteTimeUtc(zeros, FileTime.AddMinutes(5));
    var scan = library.Import(folder);
    Require(scan.Count("changed") == 2, $"Both new versions should be changes; got {scan}.");
    library.Process(scan);

    Require(
        library.Scalar<string>($"SELECT state || ':' || problem FROM file_copy_revisions WHERE file_copy_id = '{emptyCopy.FileCopyId}' AND seq = 2;") == "damaged:empty",
        "An empty version should be a damaged revision.");
    Require(
        library.Scalar<string>($"SELECT state || ':' || problem FROM file_copy_revisions WHERE file_copy_id = '{zerosCopy.FileCopyId}' AND seq = 2;") == "damaged:trailing_zeros",
        "A JPEG that ends in more than 64 KB of zero bytes should be a damaged revision.");
    Require(library.ActiveRevision(emptyCopy.FileCopyId) == emptyFirst && library.ActiveRevision(zerosCopy.FileCopyId) == zerosFirst, "The earlier revisions should stay active.");
    Require(library.ShownRevision(emptyCopy.MinnexItemId) == emptyFirst && library.ShownRevision(zerosCopy.MinnexItemId) == zerosFirst, "The minnex items should keep showing the earlier revisions.");
    Require(library.Count($"thumbnail_artifacts WHERE revision_id IN ('{emptyFirst}', '{zerosFirst}')") == 6, "The earlier revisions should keep their thumbnails.");
    Require(library.Count("minnex_item_events WHERE kind = 'damaged'") == 2, "Damage should appear in the minnex items' history.");
    Require(library.Counter(scan, PipelineReferenceStages.FingerprintStageId, "damaged") == 2, "Fingerprint should count the damaged versions.");

    Scan again;
    using (new ReadBlock(new[] { empty, zeros }))
    {
      again = library.Import(folder);
    }

    Require(again.Count("unchanged") == 2 && again.Items.Count == 0 && again.Count("vanished") == 0, $"A rescan with unchanged size and time should not read damaged files again; got {again}.");
    Require(library.Count("file_copy_revisions") == 4, "A rescan should create no revisions for damaged files.");
  }

  /// <summary>
  /// A read of a changed file that an access error stops part-way, as a network interruption does,
  /// is busy: the new revision stays pending, nothing is damaged, and no fingerprint is removed.
  /// </summary>
  private static void AnInterruptedReadOfAChangedFileIsBusyNotDamage()
  {
    using var library = new Library();
    var folder = library.Folder("interrupted");
    var path = WritePhoto(Path.Combine(folder, "edited.jpg"), "A");
    library.Process(library.Import(folder));
    var copy = library.CopyAt("edited.jpg");
    var first = library.ActiveRevision(copy.FileCopyId);
    var firstHash = library.Scalar<string>($"SELECT content_hash_hex FROM fingerprints WHERE revision_id = '{first}';");

    WritePhoto(path, "A", extra: 40, modified: FileTime.AddMinutes(5));
    var scan = library.Import(folder);
    var second = library.Scalar<string>($"SELECT id FROM file_copy_revisions WHERE file_copy_id = '{copy.FileCopyId}' AND seq = 2;");
    var failures = library.Fingerprint(scan, new InterruptedReads());

    Require(failures == 1, "An interrupted read should fail its work item, so it is read again.");
    Require(library.RevisionState(second) == "pending" && library.Count($"fingerprints WHERE revision_id = '{second}'") == 0, "An interrupted read should leave the new revision pending, without a fingerprint.");
    Require(
        library.ActiveRevision(copy.FileCopyId) == first && library.Scalar<string>($"SELECT content_hash_hex FROM fingerprints WHERE revision_id = '{first}';") == firstHash,
        "The active revision should stay active with its fingerprint.");
    Require(
        library.Counter(scan, PipelineReferenceStages.FingerprintStageId, "damaged") == 0 && library.Count("minnex_item_events WHERE kind = 'damaged'") == 0,
        "An interrupted read should never count or record damage.");

    library.Process(scan);
    Require(library.RevisionState(second) == "active" && library.RevisionState(first) == "superseded", "A whole read later should pass the checks.");
  }

  private static void ATruncatedVersionThatNoLongerDecodesIsDamaged()
  {
    using var library = new Library();
    var folder = library.Folder("truncated");
    var path = WritePhoto(Path.Combine(folder, "cut.jpg"), "A", extra: 400);
    library.Process(library.Import(folder));
    var copy = library.CopyAt("cut.jpg");
    var first = library.ActiveRevision(copy.FileCopyId);

    var bytes = File.ReadAllBytes(path);
    File.WriteAllBytes(path, bytes[..(bytes.Length / 2)]);
    File.SetLastWriteTimeUtc(path, FileTime.AddMinutes(5));
    var scan = library.Import(folder);
    library.Fingerprint(scan);
    Require(library.Scalar<string>($"SELECT state FROM file_copy_revisions WHERE file_copy_id = '{copy.FileCopyId}' AND seq = 2;") == "pending", "A truncated file passes the byte checks.");
    library.Thumbnails(scan);

    Require(
        library.Scalar<string>($"SELECT state || ':' || problem FROM file_copy_revisions WHERE file_copy_id = '{copy.FileCopyId}' AND seq = 2;") == "damaged:undecodable",
        "A version that no longer decodes, while the earlier one did, should be a damaged revision.");
    Require(library.ActiveRevision(copy.FileCopyId) == first && library.ShownRevision(copy.MinnexItemId) == first, "The earlier revision should stay active and shown.");
    Require(library.Counter(scan, PipelineReferenceStages.GenerateThumbnailsStageId, "damaged") == 1, "Generate Thumbnails should count the damaged version.");
  }

  /// <summary>A resource failure after the decode, such as a full disk, is no reason to call a changed file undecodable.</summary>
  private static void AFailedTierWriteLeavesAChangedFilePending()
  {
    using var library = new Library();
    var folder = library.Folder("disk-full");
    var path = WritePhoto(Path.Combine(folder, "edited.jpg"), "A");
    library.Process(library.Import(folder));
    var copy = library.CopyAt("edited.jpg");
    var first = library.ActiveRevision(copy.FileCopyId);

    WritePhoto(path, "A", extra: 25, modified: FileTime.AddMinutes(10));
    var scan = library.Import(folder);
    var second = library.Scalar<string>($"SELECT id FROM file_copy_revisions WHERE file_copy_id = '{copy.FileCopyId}' AND seq = 2;");
    library.Fingerprint(scan);
    var failures = library.Thumbnails(scan, new FullDiskEncoder());

    Require(failures == 1, "A failed tier write should fail its work item, so it runs again.");
    Require(library.RevisionState(second) == "pending" && library.ActiveRevision(copy.FileCopyId) == first, "The new revision should stay pending and the earlier one active.");
    Require(
        library.Counter(scan, PipelineReferenceStages.GenerateThumbnailsStageId, "damaged") == 0 && library.Count("minnex_item_events WHERE kind = 'damaged'") == 0,
        "A failed tier write should never count or record damage.");

    library.Thumbnails(scan);
    Require(library.RevisionState(second) == "active", "A later render should pass the picture checks.");
  }

  private static void ADifferentPhotoWithTheSameNameBecomesANewFileCopyInANewMinnexItem()
  {
    using var library = new Library();
    var folder = library.Folder("overwritten");
    var path = WritePhoto(Path.Combine(folder, "same-name.jpg"), "A");
    library.Process(library.Import(folder));
    var before = library.CopyAt("same-name.jpg");
    var first = library.ActiveRevision(before.FileCopyId);
    // A feature stored user intent for the photo, such as a rating.
    library.Execute($"UPDATE minnex_items SET has_user_intent = 1 WHERE id = '{before.MinnexItemId}';");

    WritePhoto(path, "B", extra: 12, modified: FileTime.AddMinutes(30));
    var scan = library.Import(folder);
    library.Process(scan);

    Require(library.Scalar<string>($"SELECT state || ':' || active_revision_id FROM file_copies WHERE id = '{before.FileCopyId}';") == $"replaced:{first}", "The file copy should be closed as replaced, keeping its active revision.");
    var after = library.CopyAt("same-name.jpg");
    Require(after.FileCopyId != before.FileCopyId && after.MinnexItemId != before.MinnexItemId, "The different photo should be a new file copy in a new minnex item.");
    Require(library.Scalar<long>($"SELECT seq FROM file_copy_revisions WHERE id = '{library.ActiveRevision(after.FileCopyId)}';") == 1, "The new version should be the first revision of the new file copy.");
    Require(
        library.Scalar<string>($"SELECT has_user_intent || ':' || all_copies_missing || ':' || canonical_file_copy_id FROM minnex_items WHERE id = '{before.MinnexItemId}';") == $"1:1:{before.FileCopyId}",
        "The old minnex item should keep its user intent and its file copy.");
    Require(library.Count($"minnex_item_events WHERE minnex_item_id = '{before.MinnexItemId}' AND kind = 'replaced'") == 1, "The replacement should appear in the old minnex item's history.");
    Require(library.Counter(scan, PipelineReferenceStages.GenerateThumbnailsStageId, "replaced") == 1, "Generate Thumbnails should count the replaced file copy.");

    var page = library.Queries.ListMinnexItems();
    Require(page.Total == 2, "Both minnex items should stay in the grid: the old one carries user intent.");
    Require(page.Items.Single(item => item.MinnexItemId == before.MinnexItemId).ShownState == ShownStates.OriginalMissing, "The old minnex item should show its quiet missing state.");

    var again = library.Import(folder);
    Require(again.Count("unchanged") == 1 && library.Count("file_copies") == 2, "A rescan should find the new file copy unchanged.");
  }

  private static void ARotatedFileStaysTheSameFileCopy()
  {
    using var library = new Library();
    var folder = library.Folder("rotated");
    var path = WritePhoto(Path.Combine(folder, "turned.jpg"), "A");
    library.Process(library.Import(folder));
    var copy = library.CopyAt("turned.jpg");

    WritePhoto(path, "A", turn: 1, extra: 3, modified: FileTime.AddMinutes(10));
    var scan = library.Import(folder);
    // The picture checks can finish first; the byte checks then activate the revision.
    library.Thumbnails(scan);
    var second = library.Scalar<string>($"SELECT id FROM file_copy_revisions WHERE file_copy_id = '{copy.FileCopyId}' AND seq = 2;");
    Require(library.RevisionState(second) == "pending", "After the picture checks alone the new revision should wait for the byte checks.");
    library.Fingerprint(scan);

    Require(library.RevisionState(second) == "active", "A rotated version of the same photo should become the active revision.");
    Require(library.CopyAt("turned.jpg") == copy && library.Count("minnex_items") == 1, "A rotated file should stay the same file copy in the same minnex item.");
  }

  private static void DeletedFilesLeaveTheGridAndComeBackWithTheirIds()
  {
    const int count = 1_000;
    using var library = new Library();
    var folder = library.Folder("deleted");
    WritePhoto(Path.Combine(folder, "keeper.jpg"), "K");
    var paths = Enumerable.Range(0, count).Select(index => WritePhoto(Path.Combine(folder, "batch", $"{index:D4}.jpg"), $"D{index}")).ToArray();
    library.Import(folder);
    var ids = paths.Select((_, index) => library.CopyAt($"batch/{index:D4}.jpg")).ToArray();
    var contents = paths.Select(File.ReadAllBytes).ToArray();

    foreach (var path in paths)
    {
      File.Delete(path);
    }

    var gone = library.Import(folder);
    Require(gone.Count("missing") == count && gone.Items.Count == 0, $"Deleted files should become missing; got {gone}.");
    Require(library.Queries.ListMinnexItems().Total == count + 1, "A photo whose file went stays in the Library, marked.");
    Require(library.Queries.GetMinnexItem(ids[0].MinnexItemId) is { AllCopiesMissing: true, State: "active" }, "A minnex item without present files should keep its record.");

    for (var index = 0; index < count; index++)
    {
      File.WriteAllBytes(paths[index], contents[index]);
      File.SetLastWriteTimeUtc(paths[index], FileTime);
    }

    var back = library.Import(folder);
    Require(back.Count("found_again") == count && back.Count("new") == 0, $"Restored files should be found again; got {back}.");
    Require(library.Queries.ListMinnexItems().Total == count + 1, "Restored files should bring their minnex items back to the grid.");
    for (var index = 0; index < count; index++)
    {
      Require(library.CopyAt($"batch/{index:D4}.jpg") == ids[index], $"Restored file {index} should keep its file copy and minnex item.");
    }

    Require(library.Count("file_copies") == count + 1 && library.Count("minnex_items") == count + 1, "Missing and found again should create no records.");
  }

  private static void AnUnpluggedOrEmptyRootIsNotConnectedAndNothingGoesMissing()
  {
    using var library = new Library();
    var folder = library.Folder("drive");
    WritePhoto(Path.Combine(folder, "a.jpg"), "A");
    WritePhoto(Path.Combine(folder, "sub", "b.jpg"), "B");
    library.Import(folder);

    // The drive is unplugged after the import job was created.
    var unplugged = folder + "-unplugged";
    var scan = library.Import(() => Directory.Move(folder, unplugged), folder);
    Require(scan.Warnings.Contains("missing_source_folder") && scan.Count("missing") == 0, $"A source folder whose root is gone should be reported, and no file copy should become missing; got {scan}.");
    Require(library.Count("file_copies WHERE state = 'present'") == 2, "Every file copy should stay present.");
    var page = library.Queries.ListMinnexItems();
    Require(page.Total == 2 && page.Items.All(item => item.ShownState == ShownStates.NotConnected), "Minnex items of a source folder that is not connected should stay in the grid, shown as not connected.");
    Require(library.Queries.ListSourceFolders().Single().Connection == "not_connected", "The source folder should be reported as not connected.");

    Directory.Move(unplugged, folder);
    Require(library.Import(folder).Count("unchanged") == 2, "Plugged in again, the files should be unchanged.");

    var holding = library.Folder("holding");
    foreach (var entry in Directory.EnumerateFileSystemEntries(folder).ToArray())
    {
      var target = Path.Combine(holding, Path.GetFileName(entry));
      if (Directory.Exists(entry))
      {
        Directory.Move(entry, target);
      }
      else
      {
        File.Move(entry, target);
      }
    }

    var empty = library.Import(folder);
    Require(empty.Warnings.Contains("source_folder_empty") && empty.Count("not_connected_folders") == 1 && empty.Count("missing") == 0, $"An empty root should make its source folder not connected; got {empty}.");
    Require(library.Scalar<string>($"SELECT scan_state FROM job_source_folders WHERE job_id = '{empty.JobId}';") == "not_connected", "The job should record the source folder as not connected.");
    Require(library.Count("file_copies WHERE state = 'present'") == 2, "No file copy should become missing when the root is empty.");
  }

  private static void AMissingCanonicalCopyShowsAnotherPresentCopy()
  {
    using var library = new Library();
    var folder = library.Folder("canonical");
    var canonicalPath = WritePhoto(Path.Combine(folder, "canonical.jpg"), "A");
    var otherPath = WritePhoto(Path.Combine(folder, "other.jpg"), "A", extra: 5);
    WritePhoto(Path.Combine(folder, "keeper.jpg"), "K");
    library.Process(library.Import(folder));
    var canonical = library.CopyAt("canonical.jpg");
    var other = library.CopyAt("other.jpg");
    // Duplicate detection puts both copies in one minnex item.
    var minnexItemId = library.MinnexItemService.Merge(canonical.MinnexItemId, other.MinnexItemId, "duplicate")!;
    library.MinnexItemService.SetCanonicalCopy(minnexItemId, canonical.FileCopyId);
    var canonicalRevision = library.ActiveRevision(canonical.FileCopyId);
    var otherRevision = library.ActiveRevision(other.FileCopyId);
    Require(library.ShownRevision(minnexItemId) == canonicalRevision, "The minnex item should show its canonical copy.");

    File.Delete(canonicalPath);
    library.Import(folder);

    Require(library.ShownRevision(minnexItemId) == otherRevision, "With its canonical copy missing, the minnex item should show its other present copy.");
    Require(library.Scalar<string>($"SELECT canonical_file_copy_id FROM minnex_items WHERE id = '{minnexItemId}';") == canonical.FileCopyId, "The canonical copy should not change.");
    Require(library.Queries.FindShownFile(minnexItemId).FilePath == otherPath, "The minnex item's content should come from the present copy.");
    Require(library.Queries.ListMinnexItems().Items.Single(item => item.MinnexItemId == minnexItemId).ShownState == ShownStates.Present, "The minnex item should be shown as present.");

    File.Delete(otherPath);
    library.Import(folder);

    Require(library.ShownRevision(minnexItemId) == otherRevision, "With no present copy, the minnex item should keep showing its last shown revision.");
    Require(library.Count($"thumbnail_artifacts WHERE revision_id = '{otherRevision}'") == 3, "The minnex item should keep its thumbnails.");
    Require(library.Queries.ListMinnexItems().Items.Single(item => item.MinnexItemId == minnexItemId).ShownState == ShownStates.OriginalMissing, "A photo with no present copy stays in the grid, marked.");
    var missing = library.Queries.ListMinnexItems(includeMissing: true).Items.Single(item => item.MinnexItemId == minnexItemId);
    Require(missing.ShownState == ShownStates.OriginalMissing, "A library filter should show it as missing.");

    WritePhoto(canonicalPath, "A");
    library.Import(folder);
    Require(library.ShownRevision(minnexItemId) == canonicalRevision, "When the canonical copy is found again, its pixels should return.");
  }

  private static void ADeletedMinnexItemIsNeverBroughtBackByAScan()
  {
    using var library = new Library();
    var folder = library.Folder("recently-deleted");
    var path = WritePhoto(Path.Combine(folder, "gone.jpg"), "A");
    WritePhoto(Path.Combine(folder, "keeper.jpg"), "K");
    library.Fingerprint(library.Import(folder));
    var deleted = library.CopyAt("gone.jpg");
    library.MinnexItemService.Delete(deleted.MinnexItemId);
    Require(library.Queries.ListMinnexItems().Items.All(item => item.MinnexItemId != deleted.MinnexItemId), "A deleted minnex item should leave the grid.");
    Require(File.Exists(path), "Deleting a minnex item should never delete its file.");

    var rescan = library.Import(folder);
    Require(rescan.Count("unchanged") == 2 && library.Count("minnex_items") == 2, "A scan should still recognize the deleted minnex item's file copy.");
    Require(library.Queries.GetMinnexItem(deleted.MinnexItemId)?.State == "deleted", "A scan should not bring the deleted minnex item back.");

    var copyPath = Path.Combine(folder, "elsewhere", "gone.jpg");
    Directory.CreateDirectory(Path.GetDirectoryName(copyPath)!);
    File.Copy(path, copyPath);
    File.SetLastWriteTimeUtc(copyPath, FileTime);
    var copyScan = library.Import(folder);
    library.Process(copyScan);
    var copy = library.CopyAt("elsewhere/gone.jpg");
    Require(copyScan.Count("new") == 1 && copy.MinnexItemId != deleted.MinnexItemId, "A new identical copy should stay in its own minnex item.");
    Require(library.MinnexItemService.Merge(deleted.MinnexItemId, copy.MinnexItemId, "duplicate") is null, "A deleted minnex item should never take part in a merge.");

    library.MinnexItemService.Restore(deleted.MinnexItemId);
    Require(library.Queries.ListMinnexItems().Items.Any(item => item.MinnexItemId == deleted.MinnexItemId), "A restored minnex item should return to the grid.");
  }

  private static void MergeKeepsTheOlderIdAndTheOtherBecomesAnAlias()
  {
    using var library = new Library();
    var folder = library.Folder("merge");
    WritePhoto(Path.Combine(folder, "older.jpg"), "A");
    library.Import(folder);
    var newerPath = WritePhoto(Path.Combine(folder, "newer.jpg"), "A", extra: 9);
    library.ImportForMoves(folder);
    var older = library.CopyAt("older.jpg");
    var newer = library.CopyAt("newer.jpg");
    File.Move(newerPath, Path.Combine(folder, "newer-renamed.jpg"));
    library.Import(folder);
    library.Execute($"UPDATE minnex_items SET has_user_intent = 1 WHERE id = '{newer.MinnexItemId}';");

    var survivor = library.MinnexItemService.Merge(newer.MinnexItemId, older.MinnexItemId, "duplicate");

    Require(survivor == older.MinnexItemId, "The merged minnex item should keep the older id.");
    Require(library.Count("minnex_items") == 1 && library.Count($"minnex_item_aliases WHERE alias_id = '{newer.MinnexItemId}' AND minnex_item_id = '{older.MinnexItemId}'") == 1, "The other id should become an alias.");
    Require(library.MinnexItemService.ResolveId(newer.MinnexItemId) == older.MinnexItemId, "The alias should resolve to the merged minnex item.");
    Require(library.Queries.GetMinnexItem(newer.MinnexItemId) is { HasUserIntent: true } detail && detail.Listing.MinnexItemId == older.MinnexItemId && detail.Listing.FileCopyCount == 2, "Reading the alias should give the merged minnex item, with both file copies and the user intent.");
    Require(library.Count($"minnex_item_events WHERE minnex_item_id = '{older.MinnexItemId}' AND kind = 'moved'") == 1, "The retired minnex item's history should move to the merged one.");
    Require(library.Count($"minnex_item_events WHERE minnex_item_id = '{older.MinnexItemId}' AND kind = 'merged'") == 1, "The merge should appear in the history.");
    Require(library.MinnexItemService.Merge(older.MinnexItemId, newer.MinnexItemId, "duplicate") is null, "An alias and the minnex item it names are one minnex item.");

    var rescan = library.Import(folder);
    Require(rescan.Count("unchanged") == 2 && library.Count("minnex_items") == 1, "A scan after a merge should keep both file copies in the merged minnex item.");
  }

  /// <summary>
  /// A merge leaves no derived row naming the id merged away: its places, weather, people, trip and readings go, its
  /// faces and the photos it placed become the survivor's, and its day stays for the day summaries to take off. The
  /// faces found on the merged file fold into the faces the survivor shows, with their answers. A library merged
  /// before that is cleaned once at startup, and asks for the survivors' days and trips again.
  /// </summary>
  private static void AMergeLeavesNoDerivedRowNamingTheIdMergedAway()
  {
    using var library = new Library();
    var folder = library.Folder("merged-rows");
    WritePhoto(Path.Combine(folder, "older.jpg"), "A");
    WritePhoto(Path.Combine(folder, "newer.jpg"), "A", extra: 9);
    WritePhoto(Path.Combine(folder, "near.jpg"), "N");
    WritePhoto(Path.Combine(folder, "later.jpg"), "L");
    WritePhoto(Path.Combine(folder, "later-copy.jpg"), "L", extra: 9);
    library.Import(folder);
    var older = library.CopyAt("older.jpg").MinnexItemId;
    var newer = library.CopyAt("newer.jpg").MinnexItemId;
    var near = library.CopyAt("near.jpg").MinnexItemId;
    library.Execute($"UPDATE minnex_items SET created_at = '2026-01-01T00:00:00.000Z' WHERE id = '{older}';");
    void Derive(string id, string from)
    {
      library.Execute($"""
          INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, inputs, stage_version, derived_by, derived_at)
          VALUES ('{id}', 59.9, 10.7, 'gps', 1, 0, '[]', 1, 'name_places', '2026-01-01');
          INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('{id}', 'person_anna', 1);
          INSERT INTO item_weather (minnex_item_id, state, stage_version, updated_at) VALUES ('{id}', 'off', 1, '2026-01-01');
          INSERT INTO item_days (minnex_item_id, date, rough, located, video) VALUES ('{id}', '2026-01-01', 0, 1, 0);
          INSERT INTO item_inferred_places (minnex_item_id, latitude, longitude, how, from_minnex_item_id, context_only, stage_version, inferred_at)
          VALUES ('{near}', 59.9, 10.7, 'nearby', '{from}', 0, 1, '2026-01-01') ON CONFLICT (minnex_item_id) DO UPDATE SET from_minnex_item_id = excluded.from_minnex_item_id;
          INSERT INTO faces (id, minnex_item_id, detection_source, state, box_x, box_y, box_w, box_h, created_at, updated_at)
          VALUES ('face_{id}', '{id}', 'manual', 'current', 0.5, 0.5, 0.2, 0.2, '2026-01-01', '2026-01-01');
          """);
    }

    Derive(older, older);
    Derive(newer, newer);

    // The same face found on both files; the survivor's faces were detected on its own file, and the user answered
    // the face found on the other file.
    var olderFile = library.CopyAt("older.jpg").FileCopyId;
    var newerFile = library.CopyAt("newer.jpg").FileCopyId;
    AddDetectedFace(library, "face_shown", older, olderFile, 0.4, 0.4);
    AddDetectedFace(library, "face_found_again", newer, newerFile, 0.4, 0.4);
    library.Execute($"""
        INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detected_at)
        VALUES ('{older}', (SELECT id FROM file_copy_revisions WHERE file_copy_id = '{olderFile}' ORDER BY seq DESC LIMIT 1), 'detected', 1, '2026-01-01');
        INSERT INTO face_answers (face_id, answer, change_id) VALUES ('face_found_again', 'set_aside', 'intent_change_seed');
        """);

    var (_, carrying) = LibraryIdentityIntent.Create(library.DatabasePath, "host_test");
    var survivor = carrying.Merge(newer, older, "duplicate");
    Require(survivor == older, "The older minnex item survives.");
    foreach (var table in new[] { "item_places", "item_people", "item_weather", "faces" })
    {
      Require(library.Count($"{table} WHERE minnex_item_id = '{newer}'") == 0, $"No {table} row names the id merged away.");
    }

    Require(library.Count($"faces WHERE minnex_item_id = '{older}'") == 4 && library.Count($"faces WHERE id = 'face_{newer}' AND minnex_item_id = '{older}'") == 1, "The faces found on its files become the survivor's.");
    Require(
        library.Rows($"SELECT id FROM faces WHERE minnex_item_id = '{older}' AND state = 'current' AND detection_source = 'auto';").SequenceEqual(new[] { "face_shown" }),
        "Of the faces found, only those of the file the survivor shows are current.");
    Require(library.Scalar<string>("SELECT state FROM faces WHERE id = 'face_found_again';") == "lost", "The face found again on the merged file is lost.");
    Require(
        library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = 'face_shown';") == "set_aside" && library.Count("face_answers WHERE face_id = 'face_found_again'") == 0,
        "Its answer moved to the shown face.");
    Require(library.Count($"item_inferred_places WHERE from_minnex_item_id = '{older}'") == 1, "The photos it placed are the survivor's to place.");
    Require(library.Count($"item_days WHERE minnex_item_id = '{newer}'") == 1, "Its day stays for the day summaries to take it off.");
    Require(library.Count($"item_places WHERE minnex_item_id = '{older}'") == 1, "The survivor keeps its own rows.");

    // A library merged before merges removed these rows: the rows of a second merge are put back by hand.
    var laterCopy = library.CopyAt("later-copy.jpg").MinnexItemId;
    var laterOriginal = library.CopyAt("later.jpg").MinnexItemId;
    var later = library.MinnexItemService.Merge(laterOriginal, laterCopy, "duplicate")!;
    var gone = later == laterCopy ? laterOriginal : laterCopy;
    Derive(gone, gone);
    var requests = new EngineDerivationRequests();
    FusionStore.RequestStale(library.DatabasePath, requests);
    foreach (var table in new[] { "item_places", "item_people", "item_weather", "faces" })
    {
      Require(library.Count($"{table} WHERE minnex_item_id = '{gone}'") == 0, $"The startup cleaning leaves no {table} row naming an id merged away.");
    }

    Require(library.Count($"faces WHERE id = 'face_{gone}' AND minnex_item_id = '{later}'") == 1 && library.Count($"item_inferred_places WHERE from_minnex_item_id = '{later}'") == 1, "Its faces and placed photos become the survivor's.");
    var asked = requests.Take(_ => false).ToDictionary(entry => entry.Derivation, entry => entry.MinnexItemIds);
    Require(asked.TryGetValue(EngineDerivationRequests.DaysAndTrips, out var again) && again.Contains(later) && again.Contains(older), "The survivors' days and trips are asked for again, so their days drop the ids merged away.");
    library.Execute($"INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('{gone}', 'person_anna', 1);");
    FusionStore.RequestStale(library.DatabasePath, requests);
    Require(library.Count($"item_people WHERE minnex_item_id = '{gone}'") == 1 && !requests.AnyPending, "The cleaning runs once per library.");
  }

  /// <summary>"Not the same photo": the faces found on the moved file go with it, the others stay.</summary>
  private static void ASplitTakesTheFacesOfTheMovedFile()
  {
    using var library = new Library();
    var folder = library.Folder("split-faces");
    WritePhoto(Path.Combine(folder, "first.jpg"), "A");
    WritePhoto(Path.Combine(folder, "second.jpg"), "B");
    library.Process(library.Import(folder));
    var first = library.CopyAt("first.jpg");
    var second = library.CopyAt("second.jpg");
    var merged = library.MinnexItemService.Merge(first.MinnexItemId, second.MinnexItemId, "duplicate")!;
    AddDetectedFace(library, "face_first", merged, first.FileCopyId, 0.3, 0.4);
    AddDetectedFace(library, "face_second", merged, second.FileCopyId, 0.3, 0.4);
    library.Execute($"""
        INSERT INTO face_answers (face_id, answer, change_id) VALUES ('face_second', 'set_aside', 'intent_change_seed');
        UPDATE faces SET state = 'lost' WHERE id = 'face_second';
        """);

    var split = library.MinnexItemService.Split(merged, second.FileCopyId);

    Require(library.Scalar<string>("SELECT minnex_item_id FROM faces WHERE id = 'face_second';") == split, "The face found on the moved file goes with it.");
    Require(library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = 'face_second';") == "set_aside", "Its answer goes with it.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM faces WHERE id = 'face_first';") == merged, "The faces of the file that stays stay.");
  }

  /// <summary>
  /// "Not the same photo" after a fold: the face found on the file split off is given the answer the photo gave the
  /// same face, so neither photo asks about it again; split off the file the photo shows, its faces take their answers
  /// with them and the same face on the file the photo holds next is given them. A face drawn on the moved file goes
  /// with it as a change in history.
  /// </summary>
  private static void ASplitAfterAFoldKeepsTheAnswersOnBothPhotos()
  {
    using var library = new Library();
    var folder = library.Folder("split-folded");
    WritePhoto(Path.Combine(folder, "first.jpg"), "A");
    WritePhoto(Path.Combine(folder, "second.jpg"), "B");
    WritePhoto(Path.Combine(folder, "third.jpg"), "C");
    library.Process(library.Import(folder));
    var first = library.CopyAt("first.jpg");
    var second = library.CopyAt("second.jpg");
    var third = library.CopyAt("third.jpg");
    var merged = library.MinnexItemService.Merge(first.MinnexItemId, second.MinnexItemId, "duplicate")!;
    merged = library.MinnexItemService.Merge(merged, third.MinnexItemId, "duplicate")!;

    // The photo shows the first file; the same face found on the others folded into its face, with the answer.
    AddDetectedFace(library, "face_first", merged, first.FileCopyId, 0.3, 0.4);
    AddDetectedFace(library, "face_second", merged, second.FileCopyId, 0.3, 0.4);
    AddDetectedFace(library, "face_third", merged, third.FileCopyId, 0.3, 0.4);
    library.Execute($"""
        INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detected_at)
        VALUES ('{merged}', (SELECT id FROM file_copy_revisions WHERE file_copy_id = '{first.FileCopyId}' ORDER BY seq DESC LIMIT 1), 'detected', 1, '2026-01-01');
        INSERT INTO face_answers (face_id, answer, change_id) VALUES ('face_first', 'not_a_face', 'intent_change_seed');
        UPDATE faces SET state = 'lost' WHERE id IN ('face_second', 'face_third');
        INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, created_at, updated_at)
        VALUES ('face_drawn', '{merged}', '{second.FileCopyId}', (SELECT id FROM file_copy_revisions WHERE file_copy_id = '{second.FileCopyId}' ORDER BY seq DESC LIMIT 1),
                'manual', 'current', 0.7, 0.4, 0.1, 0.1, '2026-01-01', '2026-01-01');
        """);

    var (intent, _) = LibraryIdentityIntent.Create(library.DatabasePath, "host_test");
    var split = intent.Execute(IntentTestLibrary.Request("splitFileCopy", new { fileCopyId = second.FileCopyId }, new[] { merged }, surface: "compare_files"));
    var splitOff = split.Created["minnexItemId"]!.GetValue<string>();
    Require(library.Scalar<string>("SELECT minnex_item_id FROM faces WHERE id = 'face_second';") == splitOff, "The face of the file split off goes with it.");
    Require(
        library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = 'face_second';") == "not_a_face"
            && library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = 'face_first';") == "not_a_face",
        "The face of the file split off is given the photo's answer, and the photo keeps it.");
    Require(
        library.Scalar<string>("SELECT c.actor FROM intent_changes AS c WHERE c.target_id = 'face_second' AND c.field = 'answer';") == "engine",
        "The answer is given as an engine change.");
    Require(
        library.Scalar<string>("SELECT minnex_item_id FROM faces WHERE id = 'face_drawn';") == splitOff
            && library.Scalar<string>("SELECT json_extract(after, '$.minnexItemId') FROM intent_changes WHERE target_id = 'face_drawn' AND field = 'drawn' ORDER BY rowid DESC LIMIT 1;") == splitOff,
        "The face drawn on the moved file goes with it, as a change in history.");

    // Split off the file the photo shows: its face takes its answer along.
    var shownSplit = intent.Execute(IntentTestLibrary.Request("splitFileCopy", new { fileCopyId = first.FileCopyId }, new[] { merged }, surface: "compare_files"));
    var shownOff = shownSplit.Created["minnexItemId"]!.GetValue<string>();
    Require(
        library.Scalar<string>("SELECT minnex_item_id FROM faces WHERE id = 'face_first';") == shownOff
            && library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = 'face_first';") == "not_a_face",
        "The face of the shown file goes with it, with its answer.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM faces WHERE id = 'face_third';") == merged, "The faces of the file that stays stay.");
    Require(
        library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = 'face_third';") == "not_a_face",
        "The same face on the file the photo holds now is given the answer, so detecting that file does not ask again.");
  }

  /// <summary>"It is this photo" for a file of a minnex item that keeps other files: its faces come along and fold.</summary>
  private static void JoinFileCopyBringsItsFacesAndFoldsThem()
  {
    using var library = new Library();
    var folder = library.Folder("join-faces");
    WritePhoto(Path.Combine(folder, "a.jpg"), "A");
    WritePhoto(Path.Combine(folder, "d.jpg"), "C");
    WritePhoto(Path.Combine(folder, "e.jpg"), "B");
    library.Process(library.Import(folder));
    var a = library.CopyAt("a.jpg");
    var d = library.CopyAt("d.jpg");
    var e = library.CopyAt("e.jpg");
    var other = library.MinnexItemService.Merge(d.MinnexItemId, e.MinnexItemId, "duplicate")!;
    AddDetectedFace(library, "face_a", a.MinnexItemId, a.FileCopyId, 0.5, 0.5);
    AddDetectedFace(library, "face_d", other, d.FileCopyId, 0.5, 0.5);
    AddDetectedFace(library, "face_e", other, e.FileCopyId, 0.2, 0.2);
    library.Execute($"""
        INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detected_at)
        VALUES ('{a.MinnexItemId}', (SELECT id FROM file_copy_revisions WHERE file_copy_id = '{a.FileCopyId}' ORDER BY seq DESC LIMIT 1), 'detected', 1, '2026-01-01');
        INSERT INTO face_answers (face_id, answer, change_id) VALUES ('face_d', 'not_a_face', 'intent_change_seed');
        """);

    var (intent, _) = LibraryIdentityIntent.Create(library.DatabasePath, "host_test");
    intent.Execute(IntentTestLibrary.Request("joinFileCopy", null, new[] { a.MinnexItemId, d.FileCopyId }, surface: "compare_files"));

    Require(library.MinnexItemOf(d.FileCopyId) == a.MinnexItemId && library.MinnexItemOf(e.FileCopyId) == other, "The file joins the photo; the other photo keeps its other file.");
    Require(library.Scalar<string>("SELECT minnex_item_id || '|' || state FROM faces WHERE id = 'face_d';") == $"{a.MinnexItemId}|lost", "The joined file's face comes along and folds.");
    Require(
        library.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = 'face_a';") == "not_a_face" && library.Count("face_answers WHERE face_id = 'face_d'") == 0,
        "Its answer moves to the face the photo shows.");
    Require(library.Scalar<string>("SELECT minnex_item_id || '|' || state FROM faces WHERE id = 'face_e';") == $"{other}|current", "The faces of the other photo's remaining file stay.");
  }

  /// <summary>A face detected on a file copy's newest revision, recorded under a minnex item.</summary>
  private static void AddDetectedFace(Library library, string faceId, string minnexItemId, string fileCopyId, double x, double y) =>
      library.Execute($"""
          INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, px, score, detector_model, created_at, updated_at)
          VALUES ('{faceId}', '{minnexItemId}', '{fileCopyId}', (SELECT id FROM file_copy_revisions WHERE file_copy_id = '{fileCopyId}' ORDER BY seq DESC LIMIT 1),
                  'auto', 'current', {x.ToString(CultureInfo.InvariantCulture)}, {y.ToString(CultureInfo.InvariantCulture)}, 0.2, 0.2, 100, 0.9, 'test', '2026-01-01', '2026-01-01');
          """);

  private static void SplitMovesAFileCopyToANewMinnexItemAndRecordsTheDecision()
  {
    using var library = new Library();
    var folder = library.Folder("split");
    WritePhoto(Path.Combine(folder, "first.jpg"), "A");
    WritePhoto(Path.Combine(folder, "second.jpg"), "B");
    library.Process(library.Import(folder));
    var first = library.CopyAt("first.jpg");
    var second = library.CopyAt("second.jpg");
    var merged = library.MinnexItemService.Merge(first.MinnexItemId, second.MinnexItemId, "duplicate")!;
    library.Execute($"UPDATE minnex_items SET has_user_intent = 1 WHERE id = '{merged}';");
    library.MinnexItemService.SetCanonicalCopy(merged, second.FileCopyId);
    Require(library.ShownRevision(merged) == library.ActiveRevision(second.FileCopyId), "The minnex item should show its canonical copy.");

    var split = library.MinnexItemService.Split(merged, second.FileCopyId);

    Require(split != merged && library.MinnexItemOf(second.FileCopyId) == split, "The file copy should move to a new minnex item.");
    Require(library.Scalar<long>($"SELECT has_user_intent FROM minnex_items WHERE id = '{split}';") == 1, "The new minnex item should receive the user intent.");
    var pair = string.CompareOrdinal(first.FileCopyId, second.FileCopyId) < 0 ? (first.FileCopyId, second.FileCopyId) : (second.FileCopyId, first.FileCopyId);
    Require(
        library.Count($"file_copy_pair_decisions WHERE file_copy_a_id = '{pair.Item1}' AND file_copy_b_id = '{pair.Item2}' AND decision = 'not_same_photo'") == 1,
        "A not-the-same-photo decision should be recorded for the pair.");
    Require(library.Scalar<string>($"SELECT canonical_file_copy_id FROM minnex_items WHERE id = '{merged}';") == first.FileCopyId, "The remaining copy should become canonical.");
    Require(library.ShownRevision(merged) == library.ActiveRevision(first.FileCopyId) && library.ShownRevision(split) == library.ActiveRevision(second.FileCopyId), "Each minnex item should show its own copy.");
    Require(library.Count("minnex_item_events WHERE kind = 'split'") == 2, "The split should appear in both histories.");
    RequireThrows<PipelineSchedulerException>(() => library.MinnexItemService.Split(split, second.FileCopyId), "A minnex item with one file copy cannot be split.");
    RequireThrows<PipelineSchedulerException>(() => library.MinnexItemService.SetCanonicalCopy(merged, second.FileCopyId), "A file copy of another minnex item cannot be canonical.");
  }

  /// <summary>Writes a test photo: the picture it shows, turned by quarter turns, then padding and the end marker.</summary>
  private static string WritePhoto(string path, string picture, int turn = 0, int extra = 0, DateTime? modified = null)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, string.Create(CultureInfo.InvariantCulture, $"picture {picture} turn {turn}\n{new string('x', 100 + extra)}{EndMarker}"));
    File.SetLastWriteTimeUtc(path, modified ?? FileTime);
    return path;
  }

  /// <summary>The 32 by 32 grid a test picture hashes: two known pictures, and a pattern of its own for any other name.</summary>
  private static byte[] PictureGrid(string picture)
  {
    const int size = PerceptualHash.PhashSize;
    var grid = new byte[size * size];
    var seed = picture.Aggregate(17, (hash, character) => unchecked((hash * 31) + character));
    for (var y = 0; y < size; y++)
    {
      for (var x = 0; x < size; x++)
      {
        grid[(y * size) + x] = picture switch
        {
          "A" => (byte)(x < 10 && y < 10 ? 255 : x * 8),
          "B" => (byte)((((x / 8) + (y / 8)) % 2 * 200) + 20),
          _ => (byte)(unchecked((x * 7) + (y * 13) + seed) % 251),
        };
      }
    }

    return grid;
  }

  /// <summary>A quarter turn clockwise of a hash grid.</summary>
  private static byte[] Turn(byte[] grid)
  {
    const int size = PerceptualHash.PhashSize;
    var turned = new byte[grid.Length];
    for (var y = 0; y < size; y++)
    {
      for (var x = 0; x < size; x++)
      {
        turned[(x * size) + (size - 1 - y)] = grid[(y * size) + x];
      }
    }

    return turned;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static void RequireThrows<TException>(Action action, string message) where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException)
    {
      return;
    }

    throw new InvalidOperationException(message);
  }

  /// <summary>A file copy and the minnex item it belongs to.</summary>
  private sealed record CopyIds(string FileCopyId, string MinnexItemId);

  /// <summary>One import job's scan: its work items, warnings and the Discover Files counters.</summary>
  private sealed record Scan(
      string JobId,
      IReadOnlyList<EmittedItem> Items,
      IReadOnlyList<string> Warnings,
      IReadOnlyDictionary<string, long> Counts,
      IReadOnlyDictionary<(string Counter, string Label), long> Labelled)
  {
    public long Count(string counter) => Counts.TryGetValue(counter, out var value) ? value : 0;

    public long LabelCount(string counter, string label) => Labelled.TryGetValue((counter, label), out var value) ? value : 0;

    public IReadOnlyDictionary<string, long> LabelsOf(string counter) =>
        Labelled.Where(entry => entry.Key.Counter == counter).ToDictionary(entry => entry.Key.Label, entry => entry.Value, StringComparer.Ordinal);

    public override string ToString() =>
        $"{Items.Count} items; " + string.Join(", ", Counts.Where(entry => entry.Value != 0).Select(entry => $"{entry.Key} {entry.Value}")) + $"; warnings: {string.Join(", ", Warnings)}";
  }

  /// <summary>Holds files open without sharing, so a read of their content fails while it lasts.</summary>
  private sealed class ReadBlock : IDisposable
  {
    private readonly List<FileStream> streams;

    public ReadBlock(IEnumerable<string> paths) =>
        streams = paths.Select(path => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None)).ToList();

    public void Dispose()
    {
      foreach (var stream in streams)
      {
        stream.Dispose();
      }
    }
  }

  /// <summary>An encoder whose tier files cannot be written, as on a full disk.</summary>
  private sealed class FullDiskEncoder : IThumbnailArtifactEncoder
  {
    public ThumbnailRender EncodeAll(IReadOnlyList<ThumbnailEncodeRequest> requests, CancellationToken cancellationToken = default) =>
        throw new IOException("There is not enough space on the disk.");
  }

  /// <summary>Opens files whose reads stop part-way with an access error, as a network interruption does.</summary>
  private sealed class InterruptedReads : IContentReadStreamFactory
  {
    public Stream OpenRead(string filePath) => new InterruptedStream(File.ReadAllBytes(filePath));

    private sealed class InterruptedStream(byte[] bytes) : MemoryStream(bytes, writable: false)
    {
      public override int Read(byte[] buffer, int offset, int count) =>
          Position > 0 ? throw new IOException("The network connection was interrupted.") : base.Read(buffer, offset, Math.Min(count, 16));
    }
  }

  /// <summary>Takes the hash pixels from the picture a test photo names, turned as it says, and writes stub tiers.</summary>
  private sealed class PictureEncoder : IThumbnailArtifactEncoder
  {
    private readonly ThumbnailTestSupport.ThumbnailStubEncoder tiers = new();

    public ThumbnailRender EncodeAll(IReadOnlyList<ThumbnailEncodeRequest> requests, CancellationToken cancellationToken = default)
    {
      var header = File.ReadLines(requests[0].SourcePath).First().Split(' ');
      var grid = PictureGrid(header[1]);
      for (var turn = 0; turn < int.Parse(header[3], CultureInfo.InvariantCulture); turn++)
      {
        grid = Turn(grid);
      }

      return new ThumbnailRender(
          requests.Select(tiers.Encode).ToArray(),
          new PerceptualPixelInputs(ThumbnailTestSupport.ThumbnailStubEncoder.HashPixels.DhashPixels, grid));
    }
  }

  /// <summary>A library database with folders of test photos, and the scans and stage runs of its tests.</summary>
  private sealed class Library : IDisposable
  {
    private readonly ThumbnailTestSupport.TestDatabase database = ThumbnailTestSupport.CreateDatabase();
    private int jobs;

    public Library()
    {
      Root = Directory.CreateDirectory(Path.Combine(database.Root, "photos")).FullName;
      Queries = new LibraryIdentityQueries(database.Path);
      MinnexItemService = new MinnexItemService(database.Path);
    }

    public string Root { get; }

    public string DatabasePath => database.Path;

    public LibraryIdentityQueries Queries { get; }

    public MinnexItemService MinnexItemService { get; }

    public Scan? LastScan { get; private set; }

    /// <summary>How the scans read the type of a new or changed file; by default by its name only.</summary>
    public IMediaContentCheck ContentCheck { get; init; } = MediaContentCheck.ByExtensionOnly;

    public string Folder(string name) => Directory.CreateDirectory(Path.Combine(Root, name)).FullName;

    /// <summary>Creates an import job for the folders and runs its scan.</summary>
    public Scan Import(params string[] folders) => Import(null, null, folders);

    /// <summary>Creates an import job for the folders with scan options and runs its scan.</summary>
    public Scan Import(DiscoveryWalkOptions scanOptions, params string[] folders) => Import(null, scanOptions, folders);

    /// <summary>Creates an import job for the folders, runs <paramref name="beforeScan"/>, then the job's scan.</summary>
    public Scan Import(Action? beforeScan, params string[] folders) => Import(beforeScan, null, folders);

    /// <summary>Creates an import job for the folders with optional scan options, runs <paramref name="beforeScan"/>, then the job's scan.</summary>
    public Scan Import(Action? beforeScan, DiscoveryWalkOptions? scanOptions, params string[] folders)
    {
      var jobId = string.Create(CultureInfo.InvariantCulture, $"job_scan_{++jobs}");
      var payload = scanOptions is null
          ? JsonSerializer.Serialize(new { sourceFolders = folders })
          : JsonSerializer.Serialize(new
          {
            sourceFolders = folders,
            scanOptions = new { followSymlinks = scanOptions.FollowSymlinks, includeHidden = scanOptions.IncludeHidden, retryUnfinished = scanOptions.RetryUnfinished },
          });
      using var jobParams = JsonDocument.Parse(payload);
      new PipelineJobCreationService(database.Path, PipelineReferenceStages.CreateRegistry(), () => DateTimeOffset.UtcNow, () => jobId)
          .Create(new PipelineJobCreationRequest(PipelineJobType.Import, $"Scan {jobId}", new[] { PipelineReferenceStages.DiscoveryStageId }, JobParams: jobParams.RootElement.Clone()));
      beforeScan?.Invoke();
      var subtaskId = Scalar<string>($"SELECT id FROM job_subtasks WHERE job_id = '{jobId}' AND stage_id = 'discovery';");
      var run = PipelineEngineTestSupport.RunGenerator(new DiscoveryStageExecutor(database.Path, derivations: new EngineDerivationRequests(database.Path), contentCheck: ContentCheck), database.Path, jobId, subtaskId, PipelineReferenceStages.DiscoveryStageId, jobParams.RootElement.Clone());
      var counts = new Dictionary<string, long>(StringComparer.Ordinal);
      var labelled = new Dictionary<(string Counter, string Label), long>();
      using (var connection = ThumbnailTestSupport.OpenConnection(database.Path))
      using (var command = connection.CreateCommand())
      {
        command.CommandText = "SELECT counter, label, total FROM subtask_counts WHERE subtask_id = $subtaskId;";
        command.Parameters.AddWithValue("$subtaskId", subtaskId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          var counter = reader.GetString(0);
          var label = reader.GetString(1);
          var total = reader.GetInt64(2);
          if (label.Length == 0)
          {
            counts[counter] = total;
          }
          else
          {
            labelled[(counter, label)] = total;
          }
        }
      }

      LastScan = new Scan(jobId, run.Items, run.Warnings.Select(warning => warning.Warning.WarningType).ToArray(), counts, labelled);
      return LastScan;
    }

    /// <summary>
    /// Imports <paramref name="folder"/> so that a later rename or move is recognized: where file ids
    /// are not strong, a move is confirmed by the content hash, so the files are fingerprinted too.
    /// </summary>
    public Scan ImportForMoves(string folder)
    {
      var scan = Import(folder);
      if (IdReliability() != "strong")
      {
        Fingerprint(scan);
      }

      return scan;
    }

    /// <summary>Runs Fingerprint over the scan's discovered files.</summary>
    public void Fingerprint(Scan scan) => RunStage(scan, new FingerprintStageExecutor(database.Path), PipelineReferenceStages.FingerprintStageId);

    /// <summary>Runs Fingerprint over the scan's discovered files, reading through <paramref name="streams"/>; returns the failed items.</summary>
    public int Fingerprint(Scan scan, IContentReadStreamFactory streams) =>
        RunStage(scan, new FingerprintStageExecutor(database.Path, streamFactory: streams), PipelineReferenceStages.FingerprintStageId, requireSuccess: false);

    /// <summary>Runs Generate Thumbnails over the scan's discovered files, with the test photo decoder and encoder.</summary>
    public void Thumbnails(Scan scan) => Thumbnails(scan, new PictureEncoder(), requireSuccess: true);

    /// <summary>Runs Generate Thumbnails with the test photo decoder and <paramref name="encoder"/>; returns the failed items.</summary>
    public int Thumbnails(Scan scan, IThumbnailArtifactEncoder encoder, bool requireSuccess = false) => RunStage(
        scan,
        new GenerateThumbnailsStageExecutor(
            database.Path,
            database.CacheRoot,
            encoder: encoder,
            mediaDecoder: new MediaDecodeFixtureAdapter(request => File.ReadAllText(request.SourcePath).EndsWith(EndMarker, StringComparison.Ordinal)
                ? MediaDecodeResult.Succeeded(FingerprintDecodePath.LibvipsStill, PerceptualInputArtifactClass.SourceDecode, request.SourcePath, width: 64, height: 48)
                : MediaDecodeResult.Failed("The photo ends before its end marker."))),
        PipelineReferenceStages.GenerateThumbnailsStageId,
        requireSuccess);

    /// <summary>The per-file work of an import after its scan: both checks.</summary>
    public void Process(Scan scan)
    {
      Fingerprint(scan);
      Thumbnails(scan);
    }

    /// <summary>
    /// Runs Join Exact Copies over the scan's discovered files, or those at <paramref name="only"/>; returns each file's
    /// copy decision and minnex item, by relative path.
    /// </summary>
    public IReadOnlyDictionary<string, (string Decision, string MinnexItemId)> Join(Scan scan, Func<string, string?>? minnexItemOfPath = null, params string[] only)
    {
      var paths = new Dictionary<string, string>(StringComparer.Ordinal);
      var results = RunStageResults(
          scan,
          new JoinExactCopiesStageExecutor(database.Path),
          CopyStageContracts.JoinExactCopiesStageId,
          (discoveredFileId, relativePath, minnexItemId) =>
          {
            paths[$"item_{discoveredFileId}"] = relativePath;
            return minnexItemOfPath?.Invoke(relativePath) ?? minnexItemId;
          },
          relativePath => only.Length == 0 || only.Contains(relativePath, StringComparer.Ordinal));
      Require(results.All(result => result.Result.Success), $"Join Exact Copies should decide every file; failures: {string.Join("; ", results.Where(result => !result.Result.Success).Select(result => result.Result.ErrorMessage))}");
      return results.ToDictionary(
          result => paths[result.ItemId],
          result => (result.Result.OutputFields![CopyStageContracts.CopyDecisionField.Value], result.Result.MinnexItemId!),
          StringComparer.Ordinal);
    }

    /// <summary>Stores an evidence document for a revision, as extraction would.</summary>
    public void StoreEvidence(string revisionId)
    {
      DiscoveredFileRow file;
      using (var connection = PipelineSqlite.OpenRead(database.Path))
      {
        file = ImportDiscoveryRepository.ReadRevision(connection, revisionId) ?? throw new InvalidOperationException($"Revision '{revisionId}' was not found.");
      }

      EvidenceTestSupport.StoreEvidence(database.Path, file, new Dictionary<string, object> { ["File:FileType"] = "JPEG", ["IFD0:Make"] = "Canon" });
    }

    /// <summary>The present file copy at a relative path, in any source folder.</summary>
    public CopyIds CopyAt(string relativePath)
    {
      using var connection = ThumbnailTestSupport.OpenConnection(database.Path);
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT id, minnex_item_id FROM file_copies WHERE relative_path = $path AND state = 'present';";
      command.Parameters.AddWithValue("$path", relativePath);
      using var reader = command.ExecuteReader();
      if (!reader.Read())
      {
        throw new InvalidOperationException($"No present file copy is at '{relativePath}'.");
      }

      var ids = new CopyIds(reader.GetString(0), reader.GetString(1));
      if (reader.Read())
      {
        throw new InvalidOperationException($"More than one present file copy is at '{relativePath}'.");
      }

      return ids;
    }

    public string MinnexItemOf(string fileCopyId) => Scalar<string>($"SELECT minnex_item_id FROM file_copies WHERE id = '{fileCopyId}';");

    public string ActiveRevision(string fileCopyId) => Scalar<string>($"SELECT active_revision_id FROM file_copies WHERE id = '{fileCopyId}';");

    public string ShownRevision(string minnexItemId) => Scalar<string>($"SELECT shown_revision_id FROM minnex_items WHERE id = '{minnexItemId}';");

    public string RevisionState(string revisionId) => Scalar<string>($"SELECT state FROM file_copy_revisions WHERE id = '{revisionId}';");

    /// <summary>The id reliability of the library's first source folder location.</summary>
    public string IdReliability() => Scalar<string>("SELECT id_reliability FROM source_folder_locations ORDER BY source_folder_id LIMIT 1;");

    public long Count(string tableAndFilter) => Scalar<long>($"SELECT COUNT(*) FROM {tableAndFilter};");

    /// <summary>A counter of a stage's subtask in the scan's job; zero when it was never counted.</summary>
    public long Counter(Scan scan, StageId stageId, string counter) =>
        Scalar<long>($"SELECT COALESCE(SUM(total), 0) FROM subtask_counts WHERE subtask_id = '{LibraryTestRecords.SubtaskId(scan.JobId, stageId.Value)}' AND counter = '{counter}';");

    public T Scalar<T>(string sql) => ThumbnailTestSupport.Scalar<T>(database.Path, sql);

    /// <summary>The first column of every row a query returns, as text.</summary>
    public IReadOnlyList<string> Rows(string sql)
    {
      using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = database.Path, Pooling = false }.ToString());
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = sql;
      using var reader = command.ExecuteReader();
      var rows = new List<string>();
      while (reader.Read())
      {
        rows.Add(reader.IsDBNull(0) ? string.Empty : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
      }

      return rows;
    }

    public void Execute(string sql) => ThumbnailTestSupport.Execute(database.Path, sql);

    /// <summary>Every row of the identity records, as text.</summary>
    public string IdentitySnapshot()
    {
      var text = new StringBuilder();
      using var connection = ThumbnailTestSupport.OpenConnection(database.Path);
      foreach (var table in new[] { "source_folders", "file_copies", "file_copy_revisions", "file_copy_paths", "minnex_items", "minnex_item_events", "minnex_item_aliases" })
      {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM {table} ORDER BY 1;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          text.Append(table);
          for (var index = 0; index < reader.FieldCount; index++)
          {
            text.Append('|').Append(Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture));
          }

          text.Append('\n');
        }
      }

      return text.ToString();
    }

    public void Dispose() => database.Dispose();

    private int RunStage(Scan scan, IBatchStageExecutor executor, StageId stageId, bool requireSuccess = true)
    {
      var results = RunStageResults(scan, executor, stageId, (_, _, minnexItemId) => minnexItemId, _ => true);
      var failed = results.Where(result => !result.Result.Success).Select(result => result.Result.ErrorMessage).ToArray();
      Require(!requireSuccess || failed.Length == 0, $"{stageId.Value} should complete every item; failures: {string.Join("; ", failed)}");
      return failed.Length;
    }

    /// <summary>
    /// Runs a stage over the scan's discovered files at the relative paths <paramref name="takes"/>, each work item naming
    /// the minnex item <paramref name="minnexItemOf"/> gives it (discovered file, relative path, minnex item now).
    /// </summary>
    private IReadOnlyList<StageItemResult> RunStageResults(Scan scan, IBatchStageExecutor executor, StageId stageId, Func<string, string, string, string> minnexItemOf, Func<string, bool> takes)
    {
      var items = new List<PipelineWorkItem>();
      using (var connection = ThumbnailTestSupport.OpenConnection(database.Path))
      using (var command = connection.CreateCommand())
      {
        command.CommandText = "SELECT d.id, c.minnex_item_id, d.relative_path FROM discovered_files AS d JOIN file_copies AS c ON c.id = d.file_copy_id WHERE d.job_id = $jobId ORDER BY d.id;";
        command.Parameters.AddWithValue("$jobId", scan.JobId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          if (takes(reader.GetString(2)))
          {
            items.Add(new PipelineWorkItem($"item_{reader.GetString(0)}", items.Count, FilePath: null, DiscoveredFileId: reader.GetString(0), MinnexItemId: minnexItemOf(reader.GetString(0), reader.GetString(2), reader.GetString(1))));
          }
        }
      }

      if (items.Count == 0)
      {
        return Array.Empty<StageItemResult>();
      }

      LibraryTestRecords.EnsureJob(database.Path, scan.JobId, stageId.Value);
      using var jobParams = JsonDocument.Parse("{}");
      return PipelineEngineTestSupport.RunLaneBatch(executor, database.Path, scan.JobId, LibraryTestRecords.SubtaskId(scan.JobId, stageId.Value), stageId, items, jobParams.RootElement.Clone());
    }
  }
}
