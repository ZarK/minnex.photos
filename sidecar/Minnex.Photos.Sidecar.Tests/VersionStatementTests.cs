using Minnex.Photos.Sidecar;

/// <summary>
/// The statements of explicit metadata that a file copy is an original or an edited version, as copy detection records
/// them: Picasa <c>.picasaoriginals</c> folders, osxphotos export records (<c>exported_variant</c>), and Apple edited
/// file names with their own <c>.AAE</c> companion, in either order of arrival. Software tags, adjustment flags, or
/// names without their companion state nothing, re-sweeping replaces swept files' statements across all three sources,
/// and undoing the import takes the statements with the files.
/// </summary>
internal static class VersionStatementTests
{
  private const string OriginalPath = "Album/.picasaoriginals/P1010227.jpg";
  private const string EditedPath = "Album/P1010227.jpg";
  private const string WeddingUuid = "E9BC5C36-7CD1-40A1-A72B-8B8FAC227D51";
  private const string OtherUuid = "11111111-2222-3333-4444-555555555555";

  public static void Run()
  {
    AnOriginalAndItsEditedVersionAreStated();
    AnOriginalsFolderInAnotherLetterCaseStatesTheSame();
    AnOriginalsFolderInAnotherLetterCaseOnACaseSensitiveVolumeStatesTheSame();
    AnOriginalAloneIsStated();
    NoOriginalsFileStatesNothing();
    TheOrderOfArrivalDoesNotMatter();
    UndoingTheImportTakesTheStatements();
    AnOsxphotosEditedFileAndItsOriginalAreStated();
    AnOsxphotosEditedClipNamesItsClip();
    AnOsxphotosEditedFileAloneIsStated();
    AnOsxphotosOriginalAloneStatesNothing();
    AnOsxphotosRawStatesNothing();
    AnOsxphotosRecordOfAnotherPhotoStatesNothing();
    AnOsxphotosOriginalInAnotherFolderIsNotItsOriginal();
    AnAppleEditedFileWithItsAaeIsStated();
    AnAppleEditedFileWithOriginalOrOStemAaeIsStated();
    AnAppleEditOfAnotherExtensionNamesItsOriginal();
    AnEditedSuffixWithItsAaeIsStated();
    AnAppleEditedNameWithoutAaeStatesNothing();
    AnAppleEditedFileAloneIsStated();
    AFileWhoseNameOnlyLooksEditedStatesNothing();
    EachSourceIsReplacedWhenItsFileIsSweptAgain();
    UndoingTheImportTakesTheNewStatements();
    ATakeoutEditedFileAndItsOriginalAreStated();
    ATakeoutEditedFileAloneIsStated();
    AFileNamedEditedWithoutATakeoutJsonStatesNothing();
    ATakeoutNameInAnotherFormStatesNothing();
    ADerivedFileAndItsOriginalAreStated();
    ADerivedFileWhoseOriginalHasTheIdInItsSidecarIsStated();
    ADerivedFileAloneIsStated();
    AnOriginalDocumentIdAloneStatesNothing();
    ADerivedFromAloneStatesNothing();
    ADerivedFileWithItsTagsInItsSidecarIsStated();
    APlainTextDarktableDerivedFromWithoutOriginalDocumentIdMatchesSameFolder();
    TheFiveSourcesAreReplacedWhenTheirFilesAreSweptAgain();
    CaseSensitiveTakeoutReverseLookupNormalizesUnicodeNfd();
    RemovingCompanionCleansUpOrphanOriginalsWhilePreservingSharedAndPicasaOriginals();
    CompanionChangeClearsSweptRevisionWhileUnchangedReimportKeepsIt();
    Console.WriteLine("Version statement tests passed.");
  }

  private static FileCopyCapture OriginalCapture() => CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00");

  private static FileCopyCapture EditedCapture() => CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null);

  private static void AnOriginalAndItsEditedVersionAreStated()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", OriginalPath, OriginalCapture());
    var edited = library.AddFile("b", EditedPath, EditedCapture());
    var other = library.AddFile("o", "Other/P1010227.jpg", EditedCapture());
    library.Run(library.DuplicatesStage(), original, edited, other);

    Require(
        Statements(library).SequenceEqual(new[]
        {
          "file_copy_a|picasa_originals|file_copy_revision_a|original|null",
          "file_copy_b|picasa_originals|file_copy_revision_b|edited_version|file_copy_a",
        }),
        $"The original and its edited version are stated with their revisions: {string.Join(", ", Statements(library))}.");
  }

  private static void AnOriginalsFolderInAnotherLetterCaseStatesTheSame()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Album/.PicasaOriginals/P1010227.jpg", OriginalCapture());
    var edited = library.AddFile("b", EditedPath, EditedCapture());
    library.Run(library.DuplicatesStage(), original, edited);

    Require(
        Statements(library).SequenceEqual(new[]
        {
          "file_copy_a|picasa_originals|file_copy_revision_a|original|null",
          "file_copy_b|picasa_originals|file_copy_revision_b|edited_version|file_copy_a",
        }),
        $"A .PicasaOriginals folder states the same: {string.Join(", ", Statements(library))}.");
  }

  private static void AnOriginalsFolderInAnotherLetterCaseOnACaseSensitiveVolumeStatesTheSame()
  {
    // On a volume that tells letter case apart, path keys keep the case of the folder on disk.
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Album/.PicasaOriginals/P1010227.jpg", OriginalCapture());
    library.Execute("""
        UPDATE source_folders SET ignores_case = 0;
        UPDATE file_copies SET folder_key = 'Album/.PicasaOriginals', name_key = 'P1010227.jpg' WHERE id = 'file_copy_a';
        """);
    library.Run(library.DuplicatesStage(), original);
    library.Run(library.DuplicatesStage(), library.AddFile("b", EditedPath, EditedCapture()));

    Require(
        Statements(library).SequenceEqual(new[]
        {
          "file_copy_a|picasa_originals|file_copy_revision_a|original|null",
          "file_copy_b|picasa_originals|file_copy_revision_b|edited_version|file_copy_a",
        }),
        $"The edited version swept after its original in .PicasaOriginals is stated: {string.Join(", ", Statements(library))}.");
    Require(library.Scalar<string>("SELECT folder_key FROM file_copies WHERE id = 'file_copy_b';") == "Album", "The edited file's path key keeps its letter case.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The two files are one minnex item.");
  }

  private static void AnOriginalAloneIsStated()
  {
    using var library = new CopyStageTestLibrary();
    library.Run(library.DuplicatesStage(), library.AddFile("a", OriginalPath, OriginalCapture()));

    Require(
        Statements(library).SequenceEqual(new[] { "file_copy_a|picasa_originals|file_copy_revision_a|original|null" }),
        $"A file in .picasaoriginals is an original without its edited version: {string.Join(", ", Statements(library))}.");
  }

  private static void NoOriginalsFileStatesNothing()
  {
    using (var library = new CopyStageTestLibrary())
    {
      library.Run(library.DuplicatesStage(), library.AddFile("b", EditedPath, EditedCapture()));
      Require(Statements(library).Count == 0, "A file without its original in .picasaoriginals has no statement.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      // A folder named Picasa and a software tag of Picasa state nothing.
      var picasa = EditedCapture();
      picasa = picasa with { Profile = picasa.Profile with { OriginApp = "Picasa 3" } };
      library.Run(library.DuplicatesStage(), library.AddFile("p", "Picasa/P1010227.jpg", picasa));
      Require(Statements(library).Count == 0, "A folder or a software tag that names Picasa states nothing.");
    }
  }

  private static void TheOrderOfArrivalDoesNotMatter()
  {
    using var library = new CopyStageTestLibrary();
    library.Run(library.DuplicatesStage(), library.AddFile("b", EditedPath, EditedCapture()));
    Require(Statements(library).Count == 0, "The edited file alone has no statement.");

    library.Run(library.DuplicatesStage(), library.AddFile("a", OriginalPath, OriginalCapture()));
    Require(
        Statements(library).SequenceEqual(new[]
        {
          "file_copy_a|picasa_originals|file_copy_revision_a|original|null",
          "file_copy_b|picasa_originals|file_copy_revision_b|edited_version|file_copy_a",
        }),
        $"The original swept later states both: {string.Join(", ", Statements(library))}.");
    Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The two files are one minnex item.");
  }

  private static void UndoingTheImportTakesTheStatements()
  {
    using var library = new CopyStageTestLibrary();
    library.Run(library.DuplicatesStage(), library.AddFile("a", OriginalPath, OriginalCapture()), library.AddFile("b", EditedPath, EditedCapture()));
    Require(Statements(library).Count == 2, "Both files are stated before the undo.");

    library.Execute("UPDATE jobs SET state = 'completed' WHERE id = 'job_copies';");
    Require(ImportUndo.Undo(library.DatabasePath, CopyStageTestLibrary.JobId, library.Clock, library.Derivations) is not null, "The import is undone.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copy_version_statements;") == 0, "Undoing the import leaves no statement of the files that went.");
  }

  private static void AnOsxphotosEditedFileAndItsOriginalAreStated()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Export/wedding.jpg", OriginalCapture());
    var edited = library.AddFile("b", "Export/wedding_edited.jpeg", EditedCapture());
    SeedOsxphotos(library, "a", WeddingUuid, "original");
    SeedOsxphotos(library, "b", WeddingUuid, "edited");

    library.Run(library.DuplicatesStage(), original, edited);

    Require(
        Statements(library).SequenceEqual(new[]
        {
          "file_copy_a|osxphotos|file_copy_revision_a|original|null",
          "file_copy_b|osxphotos|file_copy_revision_b|edited_version|file_copy_a",
        }),
        $"The osxphotos original and edited file are stated without an apple_edited row: {string.Join(", ", Statements(library))}.");
  }

  private static void AnOsxphotosEditedClipNamesItsClip()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Export/wedding.jpg", OriginalCapture());
    var edited = library.AddFile("b", "Export/wedding_edited.jpeg", EditedCapture());
    var clip = library.AddFile("c", "Export/wedding.mov", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00", format: "mov", kind: CaptureProfiles.VideoKind));
    var editedClip = library.AddFile("d", "Export/wedding_edited.mov", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", format: "mov", kind: CaptureProfiles.VideoKind, make: null, model: null));
    SeedOsxphotos(library, "a", WeddingUuid, "original");
    SeedOsxphotos(library, "b", WeddingUuid, "edited");
    SeedOsxphotos(library, "c", WeddingUuid, "live");
    SeedOsxphotos(library, "d", WeddingUuid, "edited_live");

    library.Run(library.DuplicatesStage(), original, edited, clip, editedClip);

    Require(
        Statements(library).SequenceEqual(new[]
        {
          "file_copy_a|osxphotos|file_copy_revision_a|original|null",
          "file_copy_b|osxphotos|file_copy_revision_b|edited_version|file_copy_a",
          "file_copy_c|osxphotos|file_copy_revision_c|original|null",
          "file_copy_d|osxphotos|file_copy_revision_d|edited_version|file_copy_c",
        }),
        $"Each osxphotos edited clip names its live clip while the stills keep theirs: {string.Join(", ", Statements(library))}.");
  }

  private static void AnOsxphotosEditedFileAloneIsStated()
  {
    using var library = new CopyStageTestLibrary();
    var edited = library.AddFile("b", "Export/wedding_edited.jpeg", EditedCapture());
    SeedOsxphotos(library, "b", WeddingUuid, "edited");

    library.Run(library.DuplicatesStage(), edited);

    Require(
        Statements(library).SequenceEqual(new[] { "file_copy_b|osxphotos|file_copy_revision_b|edited_version|null" }),
        $"An osxphotos edited file alone is stated with original null: {string.Join(", ", Statements(library))}.");
  }

  private static void AnOsxphotosOriginalAloneStatesNothing()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Export/wedding.jpg", OriginalCapture());
    SeedOsxphotos(library, "a", WeddingUuid, "original", hasAdjustments: true, externalEdit: true, adjustmentType: 1);

    library.Run(library.DuplicatesStage(), original);

    Require(Statements(library).Count == 0, $"A lone osxphotos original with adjustment flags states nothing: {string.Join(", ", Statements(library))}.");
  }

  private static void AnOsxphotosRawStatesNothing()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Export/wedding.jpg", OriginalCapture());
    var raw = library.AddFile("r", "Export/wedding.dng", OriginalCapture());
    var missingVariant = library.AddFile("m", "Export/wedding_missing.jpg", OriginalCapture());
    SeedOsxphotos(library, "a", WeddingUuid, "original");
    SeedOsxphotos(library, "r", WeddingUuid, "raw");
    SeedOsxphotos(library, "m", WeddingUuid, null);

    library.Run(library.DuplicatesStage(), original, raw, missingVariant);

    Require(Statements(library).Count == 0, $"Raw or missing variants state nothing: {string.Join(", ", Statements(library))}.");
  }

  private static void AnOsxphotosRecordOfAnotherPhotoStatesNothing()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Export/wedding.jpg", OriginalCapture());
    var edited = library.AddFile("b", "Export/wedding_edited.jpeg", EditedCapture());
    SeedOsxphotos(library, "a", WeddingUuid, "original");
    SeedOsxphotos(library, "b", OtherUuid, "edited");

    library.Run(library.DuplicatesStage(), original, edited);

    Require(
        Statements(library).SequenceEqual(new[] { "file_copy_b|osxphotos|file_copy_revision_b|edited_version|null" }),
        $"An edited file with another photo's uuid does not name the unrelated original: {string.Join(", ", Statements(library))}.");
  }

  private static void AnOsxphotosOriginalInAnotherFolderIsNotItsOriginal()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Other/wedding.jpg", OriginalCapture());
    var edited = library.AddFile("b", "Export/wedding_edited.jpeg", EditedCapture());
    SeedOsxphotos(library, "a", WeddingUuid, "original");
    SeedOsxphotos(library, "b", WeddingUuid, "edited");

    library.Run(library.DuplicatesStage(), original, edited);

    Require(
        Statements(library).SequenceEqual(new[] { "file_copy_b|osxphotos|file_copy_revision_b|edited_version|null" }),
        $"An original in another folder is not named as the edited file's original: {string.Join(", ", Statements(library))}.");
  }

  private static void AnAppleEditedFileWithItsAaeIsStated()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "DCIM/IMG_1234.JPG", OriginalCapture());
    var edited = library.AddFile("b", "DCIM/IMG_E1234.JPG", EditedCapture());
    SeedCompanionStamp(library, "b", "xmp_stem=120:100;aae=512:987654321");

    library.Run(library.DuplicatesStage(), original, edited);

    Require(
        Statements(library).SequenceEqual(new[]
        {
          "file_copy_a|apple_edited|file_copy_revision_a|original|null",
          "file_copy_b|apple_edited|file_copy_revision_b|edited_version|file_copy_a",
        }),
        $"IMG_E1234 with its .AAE stamp is stated with IMG_1234: {string.Join(", ", Statements(library))}.");
  }

  private static void AnAppleEditedFileWithOriginalOrOStemAaeIsStated()
  {
    // Forward and reverse arrival orders for edited_aae= (IMG_1234.AAE) and edited_aae_o= (IMG_O1234.AAE).
    foreach (var stamp in new[] { "edited_aae=1279:100", "xmp_stem=50:90;edited_aae_o=1163:200" })
    {
      using (var library = new CopyStageTestLibrary())
      {
        var original = library.AddFile("a", "DCIM/IMG_3582.HEIC", OriginalCapture());
        var edited = library.AddFile("b", "DCIM/IMG_E3582.JPG", EditedCapture());
        SeedCompanionStamp(library, "b", stamp);

        library.Run(library.DuplicatesStage(), original, edited);

        Require(
            Statements(library).SequenceEqual(new[]
            {
              "file_copy_a|apple_edited|file_copy_revision_a|original|null",
              "file_copy_b|apple_edited|file_copy_revision_b|edited_version|file_copy_a",
            }),
            $"IMG_E3582 with '{stamp}' must state both original and edited_version: {string.Join(", ", Statements(library))}.");
      }

      // Reverse arrival order: edited arrives alone first, then original arrives later.
      using (var library = new CopyStageTestLibrary())
      {
        var edited = library.AddFile("b", "DCIM/IMG_3582_edited.HEIC", EditedCapture());
        SeedCompanionStamp(library, "b", stamp);

        library.Run(library.DuplicatesStage(), edited);
        Require(
            Statements(library).SequenceEqual(new[] { "file_copy_b|apple_edited|file_copy_revision_b|edited_version|null" }),
            $"Apple edited file with '{stamp}' alone is stated with original null: {string.Join(", ", Statements(library))}.");

        var original = library.AddFile("a", "DCIM/IMG_3582.HEIC", OriginalCapture());
        library.Run(library.DuplicatesStage(), original);
        Require(
            Statements(library).SequenceEqual(new[]
            {
              "file_copy_a|apple_edited|file_copy_revision_a|original|null",
              "file_copy_b|apple_edited|file_copy_revision_b|edited_version|file_copy_a",
            }),
            $"Original swept after edited with '{stamp}' links both: {string.Join(", ", Statements(library))}.");
      }
    }
  }

  private static void AnAppleEditOfAnotherExtensionNamesItsOriginal()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "DCIM/IMG_1235.HEIC", OriginalCapture());
    var edited = library.AddFile("b", "DCIM/IMG_E1235.JPG", EditedCapture());
    SeedCompanionStamp(library, "b", "aae=512:987654321");

    library.Run(library.DuplicatesStage(), original, edited);

    Require(
        Statements(library).SequenceEqual(new[]
        {
          "file_copy_a|apple_edited|file_copy_revision_a|original|null",
          "file_copy_b|apple_edited|file_copy_revision_b|edited_version|file_copy_a",
        }),
        $"IMG_E1235.JPG with its .AAE names IMG_1235.HEIC as its original: {string.Join(", ", Statements(library))}.");
  }

  private static void AnEditedSuffixWithItsAaeIsStated()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("c", "DCIM/IMG_2001.JPG", OriginalCapture());
    var edited = library.AddFile("d", "DCIM/IMG_2001_edited.JPG", EditedCapture());
    SeedCompanionStamp(library, "d", "aae=512:987654321");

    library.Run(library.DuplicatesStage(), original, edited);

    Require(
        Statements(library).SequenceEqual(new[]
        {
          "file_copy_c|apple_edited|file_copy_revision_c|original|null",
          "file_copy_d|apple_edited|file_copy_revision_d|edited_version|file_copy_c",
        }),
        $"An _edited suffix with its .AAE stamp names its original: {string.Join(", ", Statements(library))}.");
  }

  private static void AnAppleEditedNameWithoutAaeStatesNothing()
  {
    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", "DCIM/IMG_1234.JPG", OriginalCapture());
      var editedCapture = EditedCapture();
      editedCapture = editedCapture with { Profile = editedCapture.Profile with { OriginApp = "Apple Photos" } };
      var edited = library.AddFile("b", "DCIM/IMG_E1234.JPG", editedCapture);
      var suffixOriginal = library.AddFile("c", "DCIM/IMG_2001.JPG", OriginalCapture());
      var suffixEdited = library.AddFile("d", "DCIM/IMG_2001_edited.JPG", editedCapture);

      library.Run(library.DuplicatesStage(), original, edited, suffixOriginal, suffixEdited);

      Require(Statements(library).Count == 0, $"Edited names without .AAE stamps state nothing: {string.Join(", ", Statements(library))}.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", "DCIM/IMG_1234.JPG", OriginalCapture());
      var edited = library.AddFile("b", "DCIM/IMG_E1234.JPG", EditedCapture());
      SeedCompanionStamp(library, "a", "aae=512:987654321");

      library.Run(library.DuplicatesStage(), original, edited);

      Require(Statements(library).Count == 0, $"An .AAE stamp on the original alone states nothing: {string.Join(", ", Statements(library))}.");
    }
  }

  private static void AnAppleEditedFileAloneIsStated()
  {
    using var library = new CopyStageTestLibrary();
    var edited = library.AddFile("b", "DCIM/IMG_E1234.JPG", EditedCapture());
    SeedCompanionStamp(library, "b", "aae=512:987654321");

    library.Run(library.DuplicatesStage(), edited);

    Require(
        Statements(library).SequenceEqual(new[] { "file_copy_b|apple_edited|file_copy_revision_b|edited_version|null" }),
        $"An Apple edited file with its .AAE alone is stated with original null: {string.Join(", ", Statements(library))}.");
  }

  private static void AFileWhoseNameOnlyLooksEditedStatesNothing()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "DCIM/IMG_1234.JPG", OriginalCapture());
    var word = library.AddFile("b", "DCIM/IMG_EDIT.JPG", EditedCapture());
    var fiveDigits = library.AddFile("c", "DCIM/IMG_E12345.JPG", EditedCapture());
    var lowerCase = library.AddFile("d", "DCIM/img_e1234.JPG", EditedCapture());
    var bareSuffix = library.AddFile("e", "DCIM/_edited.JPG", EditedCapture());
    foreach (var key in new[] { "b", "c", "d", "e" })
    {
      SeedCompanionStamp(library, key, "aae=512:987654321");
    }

    library.Run(library.DuplicatesStage(), original, word, fiveDigits, lowerCase, bareSuffix);

    Require(Statements(library).Count == 0, $"Files whose names only look edited state nothing: {string.Join(", ", Statements(library))}.");
    Require(VersionStatements.AppleOriginalStem("IMG_E1234") == "IMG_1234", "IMG_E1234 maps to IMG_1234.");
    Require(VersionStatements.AppleOriginalStem("img_e1234") is null, "Lowercase img_e1234 does not match.");
    Require(VersionStatements.AppleOriginalStem("_edited") is null, "Bare _edited has no original stem.");
    Require(VersionStatements.AppleEditedStems("IMG_1234").SequenceEqual(new[] { "IMG_E1234", "IMG_1234_edited" }), "IMG_1234 produces both edited stem forms.");
  }

  private static void EachSourceIsReplacedWhenItsFileIsSweptAgain()
  {
    using var library = new CopyStageTestLibrary();
    var osxOriginal = library.AddFile("a", "Export/wedding.jpg", OriginalCapture());
    var osxEdited = library.AddFile("b", "Export/wedding_edited.jpeg", EditedCapture());
    SeedOsxphotos(library, "a", WeddingUuid, "original");
    SeedOsxphotos(library, "b", WeddingUuid, "edited");
    var picasaOriginal = library.AddFile("p", OriginalPath, OriginalCapture());
    var picasaEdited = library.AddFile("q", EditedPath, EditedCapture());
    library.Run(library.DuplicatesStage(), osxOriginal, osxEdited, picasaOriginal, picasaEdited);
    Require(Statements(library).Count == 4, $"Both pairs are stated before the second sweep: {string.Join(", ", Statements(library))}.");

    library.Execute("UPDATE apple_photos_records SET record = json_set(record, '$.exported_variant', 'original') WHERE revision_id = 'file_copy_revision_b';");
    library.Execute("UPDATE copy_file_facts SET swept_revision_id = NULL WHERE file_copy_id IN ('file_copy_a', 'file_copy_b');");
    library.Run(library.DuplicatesStage(), osxOriginal, osxEdited);

    Require(
        Statements(library).SequenceEqual(new[]
        {
          "file_copy_p|picasa_originals|file_copy_revision_p|original|null",
          "file_copy_q|picasa_originals|file_copy_revision_q|edited_version|file_copy_p",
        }),
        $"Sweeping the osxphotos pair again removes its rows while leaving the unswept Picasa pair intact: {string.Join(", ", Statements(library))}.");
  }

  private static void UndoingTheImportTakesTheNewStatements()
  {
    using var library = new CopyStageTestLibrary();
    var osxOriginal = library.AddFile("a", "Export/wedding.jpg", OriginalCapture());
    var osxEdited = library.AddFile("b", "Export/wedding_edited.jpeg", EditedCapture());
    SeedOsxphotos(library, "a", WeddingUuid, "original");
    SeedOsxphotos(library, "b", WeddingUuid, "edited");
    var appleOriginal = library.AddFile("c", "DCIM/IMG_1234.JPG", OriginalCapture());
    var appleEdited = library.AddFile("d", "DCIM/IMG_E1234.JPG", EditedCapture());
    SeedCompanionStamp(library, "d", "aae=512:987654321");

    library.Run(library.DuplicatesStage(), osxOriginal, osxEdited, appleOriginal, appleEdited);
    Require(Statements(library).Count == 4, $"All four statements exist before undo: {string.Join(", ", Statements(library))}.");

    library.Execute("UPDATE jobs SET state = 'completed' WHERE id = 'job_copies';");
    Require(ImportUndo.Undo(library.DatabasePath, CopyStageTestLibrary.JobId, library.Clock, library.Derivations) is not null, "The import is undone.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copy_version_statements;") == 0, "Undoing the import leaves no osxphotos or apple_edited statement.");
  }

  private static void ATakeoutEditedFileAndItsOriginalAreStated()
  {
    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", "Takeout/000000540502.jpg", OriginalCapture());
      var edited = library.AddFile("b", "Takeout/000000540502-edited.jpg", EditedCapture());
      SeedDerivationFact(library, "a", DerivationFacts.TakeoutJson, "000000540502.jpg.supplemental-metadata.json", DerivationFacts.TakeoutJsonSource);
      SeedDerivationFact(library, "b", DerivationFacts.TakeoutJson, "000000540502.jpg.supplemental-metadata.json", DerivationFacts.TakeoutJsonSource);

      library.Run(library.DuplicatesStage(), original, edited);

      Require(
          Statements(library).SequenceEqual(new[]
          {
            "file_copy_a|google_takeout|file_copy_revision_a|original|null",
            "file_copy_b|google_takeout|file_copy_revision_b|edited_version|file_copy_a",
          }),
          $"The Takeout original and -edited file are stated: {string.Join(", ", Statements(library))}.");
    }

    // Reverse arrival order (edited first, then original) and uppercase -EDITED on a case-sensitive folder.
    using (var library = new CopyStageTestLibrary())
    {
      var edited = library.AddFile("b", "Takeout/000000350148-EDITED.jpg", EditedCapture());
      library.Execute("""
          UPDATE source_folders SET ignores_case = 0;
          UPDATE file_copies SET folder_key = 'Takeout', name_key = '000000350148-EDITED.jpg' WHERE id = 'file_copy_b';
          """);
      SeedDerivationFact(library, "b", DerivationFacts.TakeoutJson, "000000350148.jpg.json", DerivationFacts.TakeoutJsonSource);
      library.Run(library.DuplicatesStage(), edited);
      Require(
          Statements(library).SequenceEqual(new[] { "file_copy_b|google_takeout|file_copy_revision_b|edited_version|null" }),
          $"The edited file alone is stated with original null before the original arrives: {string.Join(", ", Statements(library))}.");

      var original = library.AddFile("a", "Takeout/000000350148.jpg", OriginalCapture());
      library.Run(library.DuplicatesStage(), original);
      Require(
          Statements(library).SequenceEqual(new[]
          {
            "file_copy_a|google_takeout|file_copy_revision_a|original|null",
            "file_copy_b|google_takeout|file_copy_revision_b|edited_version|file_copy_a",
          }),
          $"The original swept later links the uppercase -EDITED file: {string.Join(", ", Statements(library))}.");
    }
  }

  private static void ATakeoutEditedFileAloneIsStated()
  {
    using var library = new CopyStageTestLibrary();
    var edited = library.AddFile("b", "Takeout/000000540502-edited.jpg", EditedCapture());
    SeedDerivationFact(library, "b", DerivationFacts.TakeoutJson, "000000540502.jpg.supplemental-metadata.json", DerivationFacts.TakeoutJsonSource);

    library.Run(library.DuplicatesStage(), edited);

    Require(
        Statements(library).SequenceEqual(new[] { "file_copy_b|google_takeout|file_copy_revision_b|edited_version|null" }),
        $"A Takeout -edited file alone is stated with original null: {string.Join(", ", Statements(library))}.");
  }

  private static void AFileNamedEditedWithoutATakeoutJsonStatesNothing()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Photos/000000540502.jpg", OriginalCapture());
    var editedCapture = EditedCapture();
    editedCapture = editedCapture with { Profile = editedCapture.Profile with { OriginApp = "Google Photos" } };
    var edited = library.AddFile("b", "Photos/000000540502-edited.jpg", editedCapture);

    library.Run(library.DuplicatesStage(), original, edited);

    Require(Statements(library).Count == 0, $"A file named -edited without a Takeout JSON states nothing: {string.Join(", ", Statements(library))}.");
  }

  private static void ATakeoutNameInAnotherFormStatesNothing()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Takeout/000000540502.jpg", OriginalCapture());
    var german = library.AddFile("b", "Takeout/000000540502-bearbeitet.jpg", EditedCapture());
    var truncated = library.AddFile("c", "Takeout/000000540502-edite.jpg", EditedCapture());
    var trailing = library.AddFile("d", "Takeout/000000540502-edited-1.jpg", EditedCapture());
    var bare = library.AddFile("e", "Takeout/-edited.jpg", EditedCapture());
    foreach (var key in new[] { "a", "b", "c", "d", "e" })
    {
      SeedDerivationFact(library, key, DerivationFacts.TakeoutJson, "000000540502.jpg.supplemental-metadata.json", DerivationFacts.TakeoutJsonSource);
    }

    library.Run(library.DuplicatesStage(), original, german, truncated, trailing, bare);

    Require(Statements(library).Count == 0, $"Takeout names in other forms state nothing: {string.Join(", ", Statements(library))}.");
  }

  private static void ADerivedFileAndItsOriginalAreStated()
  {
    const string docId = "xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4";
    const string instId = "xmp.iid:1f9c2a44-5b8e-4d21-8c30-7e4a9b1023d1";
    const string otherInstId = "xmp.iid:99999999-5b8e-4d21-8c30-7e4a9b1023d1";

    // Cross-folder lookup + instance_id takes precedence over document_id when both exist.
    using (var library = new CopyStageTestLibrary())
    {
      var sameDocDifferentInstance = library.AddFile("a", "Archive/photoshop-copy.jpg", OriginalCapture());
      var exactInstanceOriginal = library.AddFile("b", "Originals/photoshop-original.jpg", OriginalCapture());
      var derived = library.AddFile("c", "Exports/photoshop-derived.jpg", EditedCapture());
      SeedDerivationFact(library, "a", DerivationFacts.DocumentId, docId, DerivationFacts.FileSource);
      SeedDerivationFact(library, "a", DerivationFacts.InstanceId, otherInstId, DerivationFacts.FileSource);
      SeedDerivationFact(library, "b", DerivationFacts.DocumentId, docId, DerivationFacts.FileSource);
      SeedDerivationFact(library, "b", DerivationFacts.InstanceId, instId, DerivationFacts.FileSource);
      SeedDerivationFact(library, "b", DerivationFacts.OriginalDocumentId, docId, DerivationFacts.FileSource);
      SeedDerivationFact(library, "c", DerivationFacts.OriginalDocumentId, docId, DerivationFacts.FileSource);
      SeedDerivationFact(library, "c", DerivationFacts.DerivedFromDocumentId, docId, DerivationFacts.FileSource);
      SeedDerivationFact(library, "c", DerivationFacts.DerivedFromInstanceId, instId, DerivationFacts.FileSource);

      library.Run(library.DuplicatesStage(), sameDocDifferentInstance, exactInstanceOriginal, derived);

      Require(
          Statements(library).SequenceEqual(new[]
          {
            "file_copy_b|xmp|file_copy_revision_b|original|null",
            "file_copy_c|xmp|file_copy_revision_c|edited_version|file_copy_b",
          }),
          $"Cross-folder XMP derivation matches InstanceID ahead of DocumentID: {string.Join(", ", Statements(library))}.");
    }

    // Reverse arrival order: derived arrives first, then original in another folder matching by DocumentID.
    using (var library = new CopyStageTestLibrary())
    {
      var derived = library.AddFile("c", "Exports/photoshop-derived.jpg", EditedCapture());
      SeedDerivationFact(library, "c", DerivationFacts.OriginalDocumentId, docId, DerivationFacts.FileSource);
      SeedDerivationFact(library, "c", DerivationFacts.DerivedFromDocumentId, docId, DerivationFacts.FileSource);
      library.Run(library.DuplicatesStage(), derived);
      Require(
          Statements(library).SequenceEqual(new[] { "file_copy_c|xmp|file_copy_revision_c|edited_version|null" }),
          "Derived file alone is stated with original null before the original arrives.");

      var original = library.AddFile("a", "OtherFolder/photoshop-original.jpg", OriginalCapture());
      SeedDerivationFact(library, "a", DerivationFacts.DocumentId, docId, DerivationFacts.FileSource);
      library.Run(library.DuplicatesStage(), original);
      Require(
          Statements(library).SequenceEqual(new[]
          {
            "file_copy_a|xmp|file_copy_revision_a|original|null",
            "file_copy_c|xmp|file_copy_revision_c|edited_version|file_copy_a",
          }),
          $"The original arriving later in another folder states both: {string.Join(", ", Statements(library))}.");
    }
  }

  private static void ADerivedFileWhoseOriginalHasTheIdInItsSidecarIsStated()
  {
    const string docId = "xmp.did:4e8b21a9-6f3c-4a70-9d15-2c8a0e7145f2";
    const string instId = "xmp.iid:9b3e7c14-2d6a-4f88-8e01-5a4c1d9230b6";
    using var library = new CopyStageTestLibrary();
    var raw = library.AddFile("a", "RAW/DSC04126.ARW", OriginalCapture());
    var developed = library.AddFile("b", "Exports/DSC04126-developed.jpg", EditedCapture());
    SeedDerivationFact(library, "a", DerivationFacts.DocumentId, docId, DerivationFacts.XmpSidecarSource);
    SeedDerivationFact(library, "a", DerivationFacts.InstanceId, instId, DerivationFacts.XmpSidecarSource);
    SeedDerivationFact(library, "a", DerivationFacts.OriginalDocumentId, docId, DerivationFacts.XmpSidecarSource);
    SeedDerivationFact(library, "b", DerivationFacts.OriginalDocumentId, docId, DerivationFacts.FileSource);
    SeedDerivationFact(library, "b", DerivationFacts.DerivedFromDocumentId, docId, DerivationFacts.FileSource);
    SeedDerivationFact(library, "b", DerivationFacts.DerivedFromInstanceId, instId, DerivationFacts.FileSource);

    library.Run(library.DuplicatesStage(), raw, developed);

    Require(
        Statements(library).SequenceEqual(new[]
        {
          "file_copy_a|xmp|file_copy_revision_a|original|null",
          "file_copy_b|xmp|file_copy_revision_b|edited_version|file_copy_a",
        }),
        $"A derived file whose original holds its XMP ids in an .xmp sidecar is stated: {string.Join(", ", Statements(library))}.");
  }

  private static void ADerivedFileAloneIsStated()
  {
    using var library = new CopyStageTestLibrary();
    var derived = library.AddFile("b", "Exports/darktable-derived.jpg", EditedCapture());
    SeedDerivationFact(library, "b", DerivationFacts.DocumentId, "xmp.did:5a9f3b81-2c4e-4d17-b802-1e6c9d4503a7", DerivationFacts.FileSource);
    SeedDerivationFact(library, "b", DerivationFacts.InstanceId, "xmp.iid:2b8e6c10-7f5a-4a93-9c14-8d3b0f7261e4", DerivationFacts.FileSource);
    SeedDerivationFact(library, "b", DerivationFacts.OriginalDocumentId, "xmp.did:d47c2e19-9a0b-4e52-8f61-7b3a2c4095e8", DerivationFacts.FileSource);
    SeedDerivationFact(library, "b", DerivationFacts.DerivedFrom, "000000540502.jpg", DerivationFacts.FileSource);

    library.Run(library.DuplicatesStage(), derived);

    Require(
        Statements(library).SequenceEqual(new[] { "file_copy_b|xmp|file_copy_revision_b|edited_version|null" }),
        $"A derived file with plain-text DerivedFrom and no matching original is stated with original null: {string.Join(", ", Statements(library))}.");
  }

  private static void AnOriginalDocumentIdAloneStatesNothing()
  {
    using var library = new CopyStageTestLibrary();
    var capture = EditedCapture();
    capture = capture with { Profile = capture.Profile with { OriginApp = "Adobe Photoshop 25.0" } };
    var savedOriginal = library.AddFile("a", "Originals/photoshop-original.jpg", capture);
    SeedDerivationFact(library, "a", DerivationFacts.DocumentId, "xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4", DerivationFacts.FileSource);
    SeedDerivationFact(library, "a", DerivationFacts.InstanceId, "xmp.iid:1f9c2a44-5b8e-4d21-8c30-7e4a9b1023d1", DerivationFacts.FileSource);
    SeedDerivationFact(library, "a", DerivationFacts.OriginalDocumentId, "xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4", DerivationFacts.FileSource);

    library.Run(library.DuplicatesStage(), savedOriginal);

    Require(Statements(library).Count == 0, $"OriginalDocumentID alone (even with an editor software tag) states nothing: {string.Join(", ", Statements(library))}.");
  }

  private static void ADerivedFromAloneStatesNothing()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Originals/a.jpg", OriginalCapture());
    var missingOriginalDocId = library.AddFile("b", "Exports/b.jpg", EditedCapture());
    SeedDerivationFact(library, "a", DerivationFacts.DocumentId, "uuid:45B6307688C6DF11B2FED3B85F9B51C8", DerivationFacts.FileSource);
    SeedDerivationFact(library, "a", DerivationFacts.InstanceId, "uuid:46B6307688C6DF11B2FED3B85F9B51C8", DerivationFacts.FileSource);
    SeedDerivationFact(library, "b", DerivationFacts.DerivedFromDocumentId, "uuid:45B6307688C6DF11B2FED3B85F9B51C8", DerivationFacts.FileSource);
    SeedDerivationFact(library, "b", DerivationFacts.DerivedFromInstanceId, "uuid:46B6307688C6DF11B2FED3B85F9B51C8", DerivationFacts.FileSource);

    library.Run(library.DuplicatesStage(), original, missingOriginalDocId);

    Require(Statements(library).Count == 0, $"DerivedFrom without OriginalDocumentID states nothing: {string.Join(", ", Statements(library))}.");
  }

  private static void ADerivedFileWithItsTagsInItsSidecarIsStated()
  {
    const string docId = "xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4";
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Originals/photoshop-original.jpg", OriginalCapture());
    var derived = library.AddFile("b", "Exports/sidecar-derived.jpg", EditedCapture());
    SeedDerivationFact(library, "a", DerivationFacts.DocumentId, docId, DerivationFacts.FileSource);
    SeedDerivationFact(library, "b", DerivationFacts.OriginalDocumentId, docId, DerivationFacts.XmpSidecarSource);
    SeedDerivationFact(library, "b", DerivationFacts.DerivedFromDocumentId, docId, DerivationFacts.XmpSidecarSource);

    library.Run(library.DuplicatesStage(), original, derived);

    Require(
        Statements(library).SequenceEqual(new[]
        {
          "file_copy_a|xmp|file_copy_revision_a|original|null",
          "file_copy_b|xmp|file_copy_revision_b|edited_version|file_copy_a",
        }),
        $"A derived file carrying its XMP derivation tags in its .xmp sidecar is stated: {string.Join(", ", Statements(library))}.");
  }

  private static void APlainTextDarktableDerivedFromWithoutOriginalDocumentIdMatchesSameFolder()
  {
    // 1. Same-folder match without OriginalDocumentID (real darktable export shape), forward pass, including case-insensitive filename matching.
    using (var library = new CopyStageTestLibrary())
    {
      var raw = library.AddFile("a", "Darktable/IMGP6628.DNG", OriginalCapture());
      var exported = library.AddFile("b", "Darktable/darktable-2.6-derived.jpg", EditedCapture());
      SeedDerivationFact(library, "b", DerivationFacts.DerivedFrom, "imgp6628.dng", DerivationFacts.FileSource);

      library.Run(library.DuplicatesStage(), raw, exported);

      Require(
          Statements(library).SequenceEqual(new[]
          {
            "file_copy_a|xmp|file_copy_revision_a|original|null",
            "file_copy_b|xmp|file_copy_revision_b|edited_version|file_copy_a",
          }),
          $"Real darktable plain-text DerivedFrom without OriginalDocumentID links same-folder original case-insensitively: {string.Join(", ", Statements(library))}.");
    }

    // 2. Reverse arrival order: darktable export arrives first, then original with ZERO xmpMM facts arrives in the same folder.
    using (var library = new CopyStageTestLibrary())
    {
      var exported = library.AddFile("b", "Darktable/darktable-2.6-derived.jpg", EditedCapture());
      SeedDerivationFact(library, "b", DerivationFacts.DerivedFrom, "IMGP6628.DNG", DerivationFacts.FileSource);

      library.Run(library.DuplicatesStage(), exported);
      Require(
          Statements(library).SequenceEqual(new[] { "file_copy_b|xmp|file_copy_revision_b|edited_version|null" }),
          $"Darktable export alone is stated with original null: {string.Join(", ", Statements(library))}.");

      var raw = library.AddFile("a", "Darktable/IMGP6628.DNG", OriginalCapture());
      library.Run(library.DuplicatesStage(), raw);
      Require(
          Statements(library).SequenceEqual(new[]
          {
            "file_copy_a|xmp|file_copy_revision_a|original|null",
            "file_copy_b|xmp|file_copy_revision_b|edited_version|file_copy_a",
          }),
          $"Original arriving later without any xmpMM facts links same-folder darktable export: {string.Join(", ", Statements(library))}.");
    }

    // 3. Cross-folder darktable export and path-traversal DerivedFrom (forward slash and backslash) do NOT match across folders.
    using (var library = new CopyStageTestLibrary())
    {
      var raw = library.AddFile("a", "Originals/IMGP6628.DNG", OriginalCapture());
      var crossFolder = library.AddFile("b", "Exports/darktable-2.6-derived.jpg", EditedCapture());
      var slashTraversal = library.AddFile("c", "Exports/traversal.jpg", EditedCapture());
      var backslashTraversal = library.AddFile("d", "Exports/backslash-traversal.jpg", EditedCapture());
      SeedDerivationFact(library, "b", DerivationFacts.DerivedFrom, "IMGP6628.DNG", DerivationFacts.FileSource);
      SeedDerivationFact(library, "c", DerivationFacts.DerivedFrom, "../Originals/IMGP6628.DNG", DerivationFacts.FileSource);
      SeedDerivationFact(library, "d", DerivationFacts.DerivedFrom, @"..\Originals\IMGP6628.DNG", DerivationFacts.FileSource);

      library.Run(library.DuplicatesStage(), raw, crossFolder, slashTraversal, backslashTraversal);

      Require(
          Statements(library).SequenceEqual(new[]
          {
            "file_copy_b|xmp|file_copy_revision_b|edited_version|null",
            "file_copy_c|xmp|file_copy_revision_c|edited_version|null",
            "file_copy_d|xmp|file_copy_revision_d|edited_version|null",
          }),
          $"Plain-text DerivedFrom must not match across folders or via path traversal: {string.Join(", ", Statements(library))}.");
    }

    // 4. Negative counterexample: a darktable .xmp sidecar whose DerivedFrom names the media file itself states nothing.
    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", "Work/sqrl_php_logo_draft.png", OriginalCapture());
      SeedDerivationFact(library, "a", DerivationFacts.DerivedFrom, "sqrl_php_logo_draft.png", DerivationFacts.XmpSidecarSource);

      library.Run(library.DuplicatesStage(), original);

      Require(Statements(library).Count == 0, $"Self-referential darktable .xmp sidecar must state nothing: {string.Join(", ", Statements(library))}.");
    }
  }

  private static void TheFiveSourcesAreReplacedWhenTheirFilesAreSweptAgain()
  {
    using var library = new CopyStageTestLibrary();
    // 1. Picasa
    var picasaOrig = library.AddFile("p1", OriginalPath, OriginalCapture());
    var picasaEdit = library.AddFile("p2", EditedPath, EditedCapture());
    // 2. osxphotos
    var osxOrig = library.AddFile("o1", "Export/wedding.jpg", OriginalCapture());
    var osxEdit = library.AddFile("o2", "Export/wedding_edited.jpeg", EditedCapture());
    SeedOsxphotos(library, "o1", WeddingUuid, "original");
    SeedOsxphotos(library, "o2", WeddingUuid, "edited");
    // 3. Apple edited
    var appleOrig = library.AddFile("a1", "DCIM/IMG_1234.JPG", OriginalCapture());
    var appleEdit = library.AddFile("a2", "DCIM/IMG_E1234.JPG", EditedCapture());
    SeedCompanionStamp(library, "a2", "aae=512:987654321");
    // 4. Google Takeout
    var takeoutOrig = library.AddFile("t1", "Takeout/000000540502.jpg", OriginalCapture());
    var takeoutEdit = library.AddFile("t2", "Takeout/000000540502-edited.jpg", EditedCapture());
    SeedDerivationFact(library, "t2", DerivationFacts.TakeoutJson, "000000540502.jpg.supplemental-metadata.json", DerivationFacts.TakeoutJsonSource);
    // 5. XMP
    var xmpOrig = library.AddFile("x1", "Originals/photoshop-original.jpg", OriginalCapture());
    var xmpEdit = library.AddFile("x2", "Exports/photoshop-derived.jpg", EditedCapture());
    SeedDerivationFact(library, "x1", DerivationFacts.DocumentId, "xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4", DerivationFacts.FileSource);
    SeedDerivationFact(library, "x2", DerivationFacts.OriginalDocumentId, "xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4", DerivationFacts.FileSource);
    SeedDerivationFact(library, "x2", DerivationFacts.DerivedFromDocumentId, "xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4", DerivationFacts.FileSource);

    library.Run(library.DuplicatesStage(), picasaOrig, picasaEdit, osxOrig, osxEdit, appleOrig, appleEdit, takeoutOrig, takeoutEdit, xmpOrig, xmpEdit);
    Require(Statements(library).Count == 10, $"All five sources produce ten statement rows before re-sweep: {string.Join(", ", Statements(library))}.");

    // Clear the Takeout and XMP derivation facts of t2 and x2 and re-sweep only those four copies.
    library.Execute("DELETE FROM file_derivation_facts WHERE revision_id IN ('file_copy_revision_t2', 'file_copy_revision_x2');");
    library.Execute("UPDATE copy_file_facts SET swept_revision_id = NULL WHERE file_copy_id IN ('file_copy_t1', 'file_copy_t2', 'file_copy_x1', 'file_copy_x2');");
    library.Run(library.DuplicatesStage(), library.ItemFor("minnex_item_t1"), library.ItemFor("minnex_item_x1"));

    Require(
        Statements(library).SequenceEqual(new[]
        {
          "file_copy_a1|apple_edited|file_copy_revision_a1|original|null",
          "file_copy_a2|apple_edited|file_copy_revision_a2|edited_version|file_copy_a1",
          "file_copy_o1|osxphotos|file_copy_revision_o1|original|null",
          "file_copy_o2|osxphotos|file_copy_revision_o2|edited_version|file_copy_o1",
          "file_copy_p1|picasa_originals|file_copy_revision_p1|original|null",
          "file_copy_p2|picasa_originals|file_copy_revision_p2|edited_version|file_copy_p1",
        }),
        $"Sweeping Takeout and XMP files again removes their statements while leaving unswept Picasa, osxphotos, and Apple statements intact: {string.Join(", ", Statements(library))}.");

    // Undoing the import removes both remaining derivation facts and all version statements.
    library.Execute("UPDATE jobs SET state = 'completed' WHERE id = 'job_copies';");
    Require(ImportUndo.Undo(library.DatabasePath, CopyStageTestLibrary.JobId, library.Clock, library.Derivations) is not null, "The import is undone.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_derivation_facts;") == 0, "Undoing the import removes file_derivation_facts rows of its revisions.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copy_version_statements;") == 0, "Undoing the import removes file_copy_version_statements rows of its file copies.");
  }

  private static void CaseSensitiveTakeoutReverseLookupNormalizesUnicodeNfd()
  {
    const string nfdStem = "Cafe\u0301";
    const string nfcStem = "Caf\u00e9";

    // Both relative paths NFD on a case-sensitive folder, name_key stored NFC as LibraryScan writes it.
    using (var library = new CopyStageTestLibrary())
    {
      var edited = library.AddFile("b", $"Takeout/{nfdStem}-EDITED.jpg", EditedCapture());
      library.Execute(
          """
          UPDATE source_folders SET ignores_case = 0;
          UPDATE file_copies SET folder_key = 'Takeout', name_key = $nameKey WHERE id = 'file_copy_b';
          """,
          ("$nameKey", $"{nfcStem}-EDITED.jpg"));
      SeedDerivationFact(library, "b", DerivationFacts.TakeoutJson, $"{nfdStem}.jpg.json", DerivationFacts.TakeoutJsonSource);
      library.Run(library.DuplicatesStage(), edited);
      Require(
          Statements(library).SequenceEqual(new[] { "file_copy_b|google_takeout|file_copy_revision_b|edited_version|null" }),
          $"The NFD -EDITED file alone is stated with original null before the original arrives: {string.Join(", ", Statements(library))}.");

      var original = library.AddFile("a", $"Takeout/{nfdStem}.jpg", OriginalCapture());
      library.Execute(
          "UPDATE file_copies SET folder_key = 'Takeout', name_key = $nameKey WHERE id = 'file_copy_a';",
          ("$nameKey", $"{nfcStem}.jpg"));
      library.Run(library.DuplicatesStage(), original);

      Require(
          Statements(library).SequenceEqual(new[]
          {
            "file_copy_a|google_takeout|file_copy_revision_a|original|null",
            "file_copy_b|google_takeout|file_copy_revision_b|edited_version|file_copy_a",
          }),
          $"Case-sensitive Takeout reverse lookup matches NFD filenames against NFC name_key rows: {string.Join(", ", Statements(library))}.");
      Require(library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == "minnex_item_a", "The NFD original and edited file share one minnex item.");
    }

    // Cross-normalization (NFC edited, NFD original) matches, while different stem case does not match on case-sensitive folder.
    using (var library = new CopyStageTestLibrary())
    {
      var matchingEdited = library.AddFile("b", $"Takeout/{nfcStem}-edited.jpg", EditedCapture());
      library.Execute(
          """
          UPDATE source_folders SET ignores_case = 0;
          UPDATE file_copies SET folder_key = 'Takeout', name_key = $matchKey WHERE id = 'file_copy_b';
          """,
          ("$matchKey", $"{nfcStem}-edited.jpg"));
      var wrongCaseEdited = library.AddFile("c", $"Takeout/cafe\u0301-edited.jpg", EditedCapture());
      library.Execute(
          "UPDATE file_copies SET folder_key = 'Takeout', name_key = $wrongKey WHERE id = 'file_copy_c';",
          ("$wrongKey", "caf\u00e9-edited.jpg"));
      SeedDerivationFact(library, "b", DerivationFacts.TakeoutJson, $"{nfcStem}.jpg.json", DerivationFacts.TakeoutJsonSource);
      SeedDerivationFact(library, "c", DerivationFacts.TakeoutJson, "cafe\u0301.jpg.json", DerivationFacts.TakeoutJsonSource);
      library.Run(library.DuplicatesStage(), matchingEdited, wrongCaseEdited);

      var original = library.AddFile("a", $"Takeout/{nfdStem}.jpg", OriginalCapture());
      library.Execute(
          "UPDATE file_copies SET folder_key = 'Takeout', name_key = $nameKey WHERE id = 'file_copy_a';",
          ("$nameKey", $"{nfcStem}.jpg"));
      library.Run(library.DuplicatesStage(), original);

      Require(
          Statements(library).SequenceEqual(new[]
          {
            "file_copy_a|google_takeout|file_copy_revision_a|original|null",
            "file_copy_b|google_takeout|file_copy_revision_b|edited_version|file_copy_a",
            "file_copy_c|google_takeout|file_copy_revision_c|edited_version|null",
          }),
          $"Cross-normalized NFD/NFC matches while differing stem case stays unlinked on a case-sensitive folder: {string.Join(", ", Statements(library))}.");
    }
  }

  private static void RemovingCompanionCleansUpOrphanOriginalsWhilePreservingSharedAndPicasaOriginals()
  {
    // 1. Removing the only Apple .AAE companion and sweeping ONLY the edited copy removes the orphaned original row too.
    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", "DCIM/IMG_1234.JPG", OriginalCapture());
      var edited = library.AddFile("b", "DCIM/IMG_E1234.JPG", EditedCapture());
      SeedCompanionStamp(library, "b", "aae=512:987654321");
      library.Run(library.DuplicatesStage(), original, edited);
      Require(Statements(library).Count == 2, "Both Apple statements exist before removing the .AAE companion.");

      library.Execute("DELETE FROM companion_file_stamps WHERE file_copy_id = 'file_copy_b';");
      ClearSwept(library, "file_copy_b");
      library.Run(library.DuplicatesStage(), edited);
      Require(Statements(library).Count == 0, $"Sweeping only the edited copy after removing its .AAE cleans up both rows: {string.Join(", ", Statements(library))}.");
    }

    // 2. When two edited copies point to the same original, removing one companion keeps the original row for the remaining edited copy.
    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", "DCIM/IMG_1234.JPG", OriginalCapture());
      var editedOne = library.AddFile("b", "DCIM/IMG_E1234.JPG", EditedCapture());
      var editedTwo = library.AddFile("c", "DCIM/IMG_1234_edited.JPG", EditedCapture());
      SeedCompanionStamp(library, "b", "aae=512:987654321");
      SeedCompanionStamp(library, "c", "aae=512:987654322");
      library.Run(library.DuplicatesStage(), original, editedOne, editedTwo);
      Require(Statements(library).Count == 3, "Original plus two edited copies produce three statements.");

      library.Execute("DELETE FROM companion_file_stamps WHERE file_copy_id = 'file_copy_b';");
      ClearSwept(library, "file_copy_b");
      library.Run(library.DuplicatesStage(), editedOne);
      Require(
          Statements(library).SequenceEqual(new[]
          {
            "file_copy_a|apple_edited|file_copy_revision_a|original|null",
            "file_copy_c|apple_edited|file_copy_revision_c|edited_version|file_copy_a",
          }),
          $"Removing one edited copy's companion keeps the shared original row for the other edited copy: {string.Join(", ", Statements(library))}.");
    }

    // 3. Removing an original's .xmp companion and sweeping ONLY the original removes the original row and clears the derived copy's original pointer without erasing its standalone edited_version statement.
    using (var library = new CopyStageTestLibrary())
    {
      const string docId = "xmp.did:4e8b21a9-6f3c-4a70-9d15-2c8a0e7145f2";
      var raw = library.AddFile("a", "RAW/DSC04126.ARW", OriginalCapture());
      var developed = library.AddFile("b", "Exports/DSC04126-developed.jpg", EditedCapture());
      SeedDerivationFact(library, "a", DerivationFacts.DocumentId, docId, DerivationFacts.XmpSidecarSource);
      SeedDerivationFact(library, "b", DerivationFacts.OriginalDocumentId, docId, DerivationFacts.FileSource);
      SeedDerivationFact(library, "b", DerivationFacts.DerivedFromDocumentId, docId, DerivationFacts.FileSource);
      library.Run(library.DuplicatesStage(), raw, developed);
      Require(Statements(library).Count == 2, "Both XMP statements exist before removing the original's sidecar.");

      library.Execute("DELETE FROM file_derivation_facts WHERE revision_id = 'file_copy_revision_a';");
      ClearSwept(library, "file_copy_a");
      library.Run(library.DuplicatesStage(), raw);
      Require(
          Statements(library).SequenceEqual(new[]
          {
            "file_copy_b|xmp|file_copy_revision_b|edited_version|null",
          }),
          $"Sweeping only the original after removing its .xmp clears the original row and preserves the derived file's standalone edited_version statement: {string.Join(", ", Statements(library))}.");
    }

    // 4. Picasa .picasaoriginals original row stays stated even if the edited copy no longer links to it.
    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", OriginalPath, OriginalCapture());
      var edited = library.AddFile("b", EditedPath, EditedCapture());
      library.Run(library.DuplicatesStage(), original, edited);
      Require(Statements(library).Count == 2, "Both Picasa statements exist initially.");

      library.Execute("UPDATE file_copies SET relative_path = 'Other/P1010227.jpg', folder_key = 'OTHER' WHERE id = 'file_copy_b';");
      ClearSwept(library, "file_copy_b");
      library.Run(library.DuplicatesStage(), edited);
      Require(
          Statements(library).SequenceEqual(new[]
          {
            "file_copy_a|picasa_originals|file_copy_revision_a|original|null",
          }),
          $"A Picasa original in .picasaoriginals stays stated alone after its edited copy moves away: {string.Join(", ", Statements(library))}.");
    }
  }

  private static void CompanionChangeClearsSweptRevisionWhileUnchangedReimportKeepsIt()
  {
    using var library = new CopyStageTestLibrary();
    var unchanged = library.AddFile("u", "Photos/unchanged.jpg", OriginalCapture());
    var companionChanged = library.AddFile("c", "Photos/companion.jpg", OriginalCapture());
    var movedCompanion = library.AddFile("m", "Photos/moved.jpg", OriginalCapture());
    var foundAgain = library.AddFile("f", "Photos/found.jpg", OriginalCapture());
    var retryPending = library.AddFile("r", "Photos/retry.jpg", OriginalCapture());
    library.Run(library.DuplicatesStage(), unchanged, companionChanged, movedCompanion, foundAgain, retryPending);

    var sourceFolderId = library.Scalar<string>("SELECT source_folder_id FROM file_copies WHERE id = 'file_copy_u';")!;
    var jobSourceFolderId = library.Scalar<string>("SELECT id FROM job_source_folders WHERE job_id = 'job_copies' LIMIT 1;")!;
    library.Execute("""
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, state, created_at)
        VALUES ('subtask_discover', 'job_copies', 'discovery', 'Discover Files', 'running', '2026-01-01T00:00:00Z');
        UPDATE file_copies SET state = 'missing' WHERE id = 'file_copy_f';
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
        VALUES ('file_copy_revision_r_pending', 'file_copy_r', 2, 'pending', 100, 1000, '2026-01-01T00:00:00Z');
        """);

    string? SweptOf(string copyId) => library.Scalar<string>("SELECT swept_revision_id FROM copy_file_facts WHERE file_copy_id = $id;", ("$id", copyId));
    Require(SweptOf("file_copy_u") == "file_copy_revision_u", "Unchanged copy is swept initially.");
    Require(SweptOf("file_copy_c") == "file_copy_revision_c", "Companion-changed copy is swept initially.");
    Require(SweptOf("file_copy_m") == "file_copy_revision_m", "Moved copy is swept initially.");
    Require(SweptOf("file_copy_f") == "file_copy_revision_f", "Found-again copy is swept initially.");
    Require(SweptOf("file_copy_r") == "file_copy_revision_r", "Retry-pending copy is swept initially.");

    ScanCopy CopyOf(string key, string relPath, string? stamp, string state = "present", string? pendingRevisionId = null) => new()
    {
      Id = $"file_copy_{key}",
      SourceFolderId = sourceFolderId,
      RelativePath = relPath,
      FolderKey = "PHOTOS",
      NameKey = Path.GetFileName(relPath).ToUpperInvariant(),
      FileFormat = "jpeg",
      MinnexItemId = $"minnex_item_{key}",
      State = state,
      Size = 100,
      ModifiedTicks = 1000,
      ActiveRevisionId = $"file_copy_revision_{key}",
      PendingRevisionId = pendingRevisionId,
      CompanionStamp = stamp,
    };

    var context = new ScanWriteContext("job_copies", jobSourceFolderId, "subtask_discover", @"C:\Photos", "2026-01-02T00:00:00Z");
    var decisions = new[]
    {
      // Unfinished without companion change: must keep swept_revision_id intact.
      new ScanDecision(
          ScanOutcome.Unchanged,
          new ScanObservation("Photos/unchanged.jpg", "PHOTOS", "UNCHANGED.JPG", @"C:\Photos\Photos\unchanged.jpg", 100, 1000, null, null, null, false, "jpeg", null),
          CopyOf("u", "Photos/unchanged.jpg", null),
          sourceFolderId,
          Unfinished: true,
          CompanionChanged: false),
      // Companion added on unchanged file (even after Copy.CompanionStamp was already mutated to match Observation): must clear swept_revision_id.
      new ScanDecision(
          ScanOutcome.Unchanged,
          new ScanObservation("Photos/companion.jpg", "PHOTOS", "COMPANION.JPG", @"C:\Photos\Photos\companion.jpg", 100, 1000, null, null, null, false, "jpeg", "aae=512:999"),
          CopyOf("c", "Photos/companion.jpg", "aae=512:999"),
          sourceFolderId,
          Unfinished: true,
          CompanionChanged: true),
      // Moved file whose companion changed at the destination: must clear swept_revision_id.
      new ScanDecision(
          ScanOutcome.Moved,
          new ScanObservation("Photos/moved-new.jpg", "PHOTOS", "MOVED-NEW.JPG", @"C:\Photos\Photos\moved-new.jpg", 100, 1000, null, null, null, false, "jpeg", "xmp_stem=200:888"),
          CopyOf("m", "Photos/moved-new.jpg", "xmp_stem=200:888"),
          sourceFolderId,
          Unfinished: true,
          CompanionChanged: true),
      // Found-again file whose companion changed while missing: must clear swept_revision_id.
      new ScanDecision(
          ScanOutcome.FoundAgain,
          new ScanObservation("Photos/found.jpg", "PHOTOS", "FOUND.JPG", @"C:\Photos\Photos\found.jpg", 100, 1000, null, null, null, false, "jpeg", "aae=128:777"),
          CopyOf("f", "Photos/found.jpg", "aae=128:777", state: "present"),
          sourceFolderId,
          FoundAgain: true,
          Unfinished: true,
          CompanionChanged: true),
      // Retry-pending file whose companion changed: must clear swept_revision_id.
      new ScanDecision(
          ScanOutcome.RetryPending,
          new ScanObservation("Photos/retry.jpg", "PHOTOS", "RETRY.JPG", @"C:\Photos\Photos\retry.jpg", 100, 1000, null, null, null, false, "jpeg", "xmp_stem=64:666"),
          CopyOf("r", "Photos/retry.jpg", "xmp_stem=64:666", pendingRevisionId: "file_copy_revision_r_pending"),
          sourceFolderId,
          Unfinished: true,
          CompanionChanged: true),
    };

    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      LibraryScanWriter.Apply(command, context, decisions, new ScanTally());
      transaction.Commit();
    }

    Require(SweptOf("file_copy_u") == "file_copy_revision_u", "Unchanged re-import with no companion change keeps swept_revision_id intact.");
    Require(SweptOf("file_copy_c") is null, "Companion change on an unchanged file clears swept_revision_id.");
    Require(SweptOf("file_copy_m") is null, "Companion change on a moved file clears swept_revision_id.");
    Require(SweptOf("file_copy_f") is null, "Companion change on a found-again file clears swept_revision_id.");
    Require(SweptOf("file_copy_r") is null, "Companion change on a retry-pending file clears swept_revision_id.");
  }

  private static void ClearSwept(CopyStageTestLibrary library, string fileCopyId)
  {
    using var connection = library.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    CopyFileFactsStore.ClearSwept(command, fileCopyId);
    transaction.Commit();
  }

  private static void SeedDerivationFact(CopyStageTestLibrary library, string key, string fact, string value, string source) => library.Execute(
      "INSERT OR REPLACE INTO file_derivation_facts (revision_id, fact, value, source) VALUES ($revision, $fact, $value, $source);",
      ("$revision", $"file_copy_revision_{key}"),
      ("$fact", fact),
      ("$value", value),
      ("$source", source));

  private static void SeedOsxphotos(
      CopyStageTestLibrary library,
      string key,
      string appleUuid,
      string? exportedVariant,
      bool hasAdjustments = false,
      bool externalEdit = false,
      int adjustmentType = 0)
  {
    var variantJson = exportedVariant is null ? "null" : $"\"{exportedVariant}\"";
    var record =
        $"{{\"schema\":\"osxphotos-runner/full-sidecar/v1\",\"uuid\":\"{appleUuid}\",\"exported_variant\":{variantJson}," +
        $"\"hasadjustments\":{(hasAdjustments ? "true" : "false")},\"external_edit\":{(externalEdit ? "true" : "false")},\"adjustment_type\":{adjustmentType}}}";
    library.Execute(
        """
        INSERT INTO apple_photos_records (revision_id, apple_uuid, original_filename, hidden, burst_id, burst_picked, burst_default_pick, favorite, record)
        VALUES ($revision, $uuid, 'wedding.jpg', 0, NULL, 0, 0, 0, $record);
        """,
        ("$revision", $"file_copy_revision_{key}"),
        ("$uuid", appleUuid),
        ("$record", record));
  }

  private static void SeedCompanionStamp(CopyStageTestLibrary library, string key, string stamp) => library.Execute(
      "INSERT OR REPLACE INTO companion_file_stamps (file_copy_id, stamp) VALUES ($id, $stamp);",
      ("$id", $"file_copy_{key}"),
      ("$stamp", stamp));

  private static IReadOnlyList<string> Statements(CopyStageTestLibrary library) => library.Rows("""
      SELECT file_copy_id || '|' || source || '|' || revision_id || '|' || statement || '|' || COALESCE(original_file_copy_id, 'null')
      FROM file_copy_version_statements ORDER BY file_copy_id, source;
      """);

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
