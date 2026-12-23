using Minnex.Photos.Sidecar;

/// <summary>
/// Full-engine imports without models proving that real Google Takeout <c>-edited</c> files, real Adobe Photoshop /
/// Lightroom Classic structured XMP <c>DerivedFrom</c> files, and real darktable plain-text <c>DerivedFrom</c> files
/// (without <c>OriginalDocumentID</c>) are recorded as edited versions and kept with their originals in one photo
/// regardless of import order, that negative real-tool shapes state nothing, that original-name Takeout JSON gives the
/// edited file no person name, that late Apple <c>.AAE</c> original-stem and <c>O</c>-stem companions re-sweep cleanly,
/// and that undoing the import removes all derivation facts and version statements.
/// </summary>
internal static class DerivedVersionImportTests
{
  private const string TakeoutSupplementalOriginal = "standard/photos/coco_2017/val2017/000000540502.jpg";
  private const string TakeoutClassicOriginal = "standard/photos/coco_2017/val2017/000000350148.jpg";
  private const string TakeoutPeopleOriginal = "extended-formats/photos/burkardt_data/jpg/underwater_bmx.jpg";
  private const string TakeoutUneditedOriginal = "extended-formats/photos/twelvemonkeys/imageio/imageio-jpeg/src/test/resources/jpeg/exif-rgb-thumbnail-sony-d700.jpg";
  private const string PhotoshopOriginalCorpus = "extended-formats/photos/twelvemonkeys/imageio/imageio-jpeg/src/test/resources/jpeg/gray-sample.jpg";
  private const string SonyRawOriginal = "extended-formats/photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.ARW";
  private const string RawDevelopedCorpus = "extended-formats/photos/wikimedia_commons/webp/barrier_guard_railing.webp";
  private const string DarktableRawOriginal = "extended-formats/photos/raw_pixls_us/Apple/iPhone 12 Pro/IMG_1361.DNG";
  private const string Lightroom91OriginalCorpus = "extended-formats/photos/wikimedia_commons/webp/salemilese.webp";
  private const string DarktableSidecarOriginalCorpus = "extended-formats/photos/burkardt_data/png/underwater_bmx.png";
  private const string SonyCameraJpegCorpus = "extended-formats/photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.JPG";

  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    TestResources.RequireCorpus(repoRoot, "extended-formats");
    await GoalFolder.UseAsync("derived-versions", root => OneImportPairsTakeoutAndXmpAsync(repoRoot, root));
    await GoalFolder.UseAsync("derived-versions-two-imports", root => TwoImportsDerivedFirstPairTakeoutAndXmpAsync(repoRoot, root));
    await GoalFolder.UseAsync("derived-versions-real-xmp-edges", root => RealEditorEdgeCasesAndNegativeOraclesAsync(repoRoot, root));
    await GoalFolder.UseAsync("derived-versions-takeout-only", root => TakeoutEditedWithoutOriginalsStatedAloneAsync(repoRoot, root));
    await GoalFolder.UseAsync("derived-versions-late-companions", root => LateCompanionArrivalAndRemovalResweepsVersionStatementsAsync(repoRoot, root));
    await GoalFolder.UseAsync("derived-versions-malformed-takeout", root => MalformedOriginalTakeoutSupplementalJsonWarnsWithoutFailingEditedAsync(repoRoot, root));
  }

  private static async Task<bool> OneImportPairsTakeoutAndXmpAsync(string repoRoot, string root)
  {
    var photosRoot = EngineImportLibrary.PhotosOf(root);
    var takeoutFolder = Path.Combine(photosRoot, "Takeout");
    var xmpFolder = Path.Combine(photosRoot, "Xmp");
    var paths = PlantBothFolders(repoRoot, takeoutFolder, xmpFolder, includeOriginals: true);

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(photosRoot);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var snapshot = engine.Snapshot(job);

    VerifyPairedLibrary(engine, snapshot, paths);

    // Real Takeout JSON with people tag: wedding.jpg reads Maria, while wedding-edited.jpg gets zero person names.
    var weddingOriginalCopy = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.TakeoutWeddingOriginal)];
    var weddingEditedCopy = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.TakeoutWeddingEdited)];
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_person_names AS n JOIN file_copies AS c ON c.active_revision_id = n.revision_id WHERE c.id = $id AND n.name = 'Maria';", ("$id", weddingOriginalCopy)) == 1,
        "The Takeout original reads the person name Maria from its own real JSON.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_person_names AS n JOIN file_copies AS c ON c.active_revision_id = n.revision_id WHERE c.id = $id;", ("$id", weddingEditedCopy)) == 0,
        "The Takeout -edited file receives zero person names from its original's JSON.");

    // Undoing the import removes file_derivation_facts and file_copy_version_statements.
    Require(engine.Scalar("SELECT COUNT(*) FROM file_derivation_facts;") > 0, "file_derivation_facts rows exist before undo.");
    using var undoResponse = await engine.Http.PostAsync($"/api/app/imports/{Uri.EscapeDataString(job)}/undo", null);
    Require(undoResponse.IsSuccessStatusCode, $"Undo endpoint should succeed; got {(int)undoResponse.StatusCode}: {await undoResponse.Content.ReadAsStringAsync()}");
    Require(engine.Scalar("SELECT COUNT(*) FROM file_derivation_facts;") == 0, "Undoing the import removes all file_derivation_facts rows.");
    Require(engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements;") == 0, "Undoing the import removes all file_copy_version_statements rows.");

    Console.WriteLine("  One import: real Google Takeout, Adobe Photoshop/Lightroom, and darktable derived files paired with originals and cleaned on undo.");
    return true;
  }

  private static async Task<bool> TwoImportsDerivedFirstPairTakeoutAndXmpAsync(string repoRoot, string root)
  {
    var photosRoot = EngineImportLibrary.PhotosOf(root);
    var takeoutFolder = Path.Combine(photosRoot, "Takeout");
    var xmpFolder = Path.Combine(photosRoot, "Xmp");
    var paths = PlantBothFolders(repoRoot, takeoutFolder, xmpFolder, includeOriginals: false);

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    var firstJob = await engine.ImportAsync(photosRoot);
    await engine.WatchAsync(firstJob, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    Require(engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 6, "Six edited/derived files alone make six active photos.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE statement = 'edited_version' AND original_file_copy_id IS NULL;") == 6,
        "All six edited/derived files (including real darktable without OriginalDocumentID) are stated as edited versions before originals arrive.");

    // Add the originals (including Darktable/IMGP6628.DNG with zero xmpMM tags) and unedited photo, then run a second import.
    PlantOriginalsOnly(repoRoot, takeoutFolder, xmpFolder);
    var secondJob = await engine.ImportAsync(photosRoot);
    await engine.WatchAsync(secondJob, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    VerifyPairedLibrary(engine, engine.Snapshot(secondJob), paths);

    Console.WriteLine("  Two imports (edited/derived first, then originals): Takeout, Photoshop/Lightroom, and darktable pairs linked.");
    return true;
  }

  private static async Task<bool> RealEditorEdgeCasesAndNegativeOraclesAsync(string repoRoot, string root)
  {
    var photosRoot = EngineImportLibrary.PhotosOf(root);

    // 1. Real darktable 2.6.0 export in Exports/ while IMGP6628.DNG sits in Originals/ (cross-folder: stated alone, NOT linked).
    var crossRawPath = Path.Combine(photosRoot, "Originals", "IMGP6628.DNG");
    var crossDarktablePath = Path.Combine(photosRoot, "Exports", "darktable-2.6-derived.jpg");
    CopyCorpus(repoRoot, DarktableRawOriginal, crossRawPath);
    CopyXmpFixture(repoRoot, "darktable-2.6-derived.jpg", crossDarktablePath);

    // 2. Real Lightroom Classic 9.1 derived XMP (has DerivedFromDocumentID, omits DerivedFromInstanceID) matched cross-folder by DocumentID.
    var lr91OrigPath = Path.Combine(photosRoot, "Originals", "IMG_9499.webp");
    var lr91OrigXmpPath = Path.Combine(photosRoot, "Originals", "IMG_9499.xmp");
    var lr91DerivedPath = Path.Combine(photosRoot, "Exports", "IMG_9499-lr91.jpg");
    var lr91DerivedXmpPath = Path.Combine(photosRoot, "Exports", "IMG_9499-lr91.xmp");
    CopyCorpus(repoRoot, Lightroom91OriginalCorpus, lr91OrigPath);
    WriteStagedOriginalXmpFromLightroomFixture(repoRoot, lr91OrigXmpPath, "D749B1BD13ECB96B04E98B6E2C04E2ED", "xmp.iid:11111111-1111-4111-8111-111111111111");
    CopyCorpus(repoRoot, TakeoutSupplementalOriginal, lr91DerivedPath);
    CopyXmpFixture(repoRoot, "lightroom-classic-9.1-derived.xmp", lr91DerivedXmpPath);

    // 3. Negative oracle: real Adobe Photoshop CS6 derived JPEG lacking OriginalDocumentID states nothing.
    var cs6NoOrigIdPath = Path.Combine(photosRoot, "Negative", "photoshop-cs6-derived-no-origid.jpg");
    CopyXmpFixture(repoRoot, "photoshop-cs6-derived-no-origid.jpg", cs6NoOrigIdPath);

    // 4. Negative oracle: real darktable .xmp sidecar whose DerivedFrom names the media file itself states nothing.
    var dtSelfOrigPath = Path.Combine(photosRoot, "DarktableSidecar", "sqrl_php_logo_draft.png");
    var dtSelfXmpPath = Path.Combine(photosRoot, "DarktableSidecar", "sqrl_php_logo_draft.png.xmp");
    CopyCorpus(repoRoot, DarktableSidecarOriginalCorpus, dtSelfOrigPath);
    CopyXmpFixture(repoRoot, "darktable-sidecar.xmp", dtSelfXmpPath);

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(photosRoot);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var snapshot = engine.Snapshot(job);

    var crossRaw = snapshot.FileOfPath[EngineImportLibrary.PathKey(crossRawPath)];
    var crossDarktable = snapshot.FileOfPath[EngineImportLibrary.PathKey(crossDarktablePath)];
    var lr91Orig = snapshot.FileOfPath[EngineImportLibrary.PathKey(lr91OrigPath)];
    var lr91Derived = snapshot.FileOfPath[EngineImportLibrary.PathKey(lr91DerivedPath)];
    var cs6NoOrigId = snapshot.FileOfPath[EngineImportLibrary.PathKey(cs6NoOrigIdPath)];
    var dtSelfOrig = snapshot.FileOfPath[EngineImportLibrary.PathKey(dtSelfOrigPath)];

    Require(snapshot.PhotoOfFile[crossRaw] != snapshot.PhotoOfFile[crossDarktable], "Cross-folder darktable export does not merge with Originals/IMGP6628.DNG.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id AND source = 'xmp' AND statement = 'edited_version' AND original_file_copy_id IS NULL;", ("$id", crossDarktable)) == 1,
        "Cross-folder real darktable export is stated as edited_version with original null.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id;", ("$id", crossRaw)) == 0,
        "Original in another folder has no XMP statement from cross-folder darktable plain-text DerivedFrom.");

    Require(snapshot.PhotoOfFile[lr91Derived] == snapshot.PhotoOfFile[lr91Orig], "Real Lightroom Classic 9.1 derived XMP (without stRef:instanceID) pairs across folders by DocumentID.");
    VerifyPair(engine, lr91Orig, lr91Derived, VersionStatements.Xmp);

    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id;", ("$id", cs6NoOrigId)) == 0,
        "Real Photoshop CS6 derived JPEG without OriginalDocumentID produces zero version statements.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id;", ("$id", dtSelfOrig)) == 0,
        "Real darktable .xmp sidecar naming its own media file produces zero version statements.");
    Require(engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements;") == 3, "Exactly three version statements exist across the edge-case library.");

    Console.WriteLine("  Real editor edge cases and negative oracles: cross-folder darktable, Lightroom 9.1 DocumentID-only, Photoshop CS6 without OriginalDocumentID, and self-referential darktable sidecar verified.");
    return true;
  }

  private static async Task<bool> TakeoutEditedWithoutOriginalsStatedAloneAsync(string repoRoot, string root)
  {
    var takeoutFolder = Path.Combine(EngineImportLibrary.PhotosOf(root), "TakeoutOnly");
    CopyTakeoutFixture(repoRoot, "IMG_4547-edited.jpg", Path.Combine(takeoutFolder, "IMG_4547-edited.jpg"));
    CopyTakeoutFixture(repoRoot, "IMG_4547.jpg.supplemental-metadata.json", Path.Combine(takeoutFolder, "IMG_4547.jpg.supplemental-metadata.json"));
    CopyTakeoutFixture(repoRoot, "IMG_3984-edited.jpeg", Path.Combine(takeoutFolder, "IMG_3984-edited.jpeg"));
    CopyTakeoutFixture(repoRoot, "IMG_3984.jpeg.json", Path.Combine(takeoutFolder, "IMG_3984.jpeg.json"));

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(takeoutFolder);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    Require(engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 2, "Two Takeout -edited files without originals make two photos.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE source = 'google_takeout' AND statement = 'edited_version' AND original_file_copy_id IS NULL;") == 2,
        "Each Takeout -edited file without its original has a google_takeout edited_version statement with original null.");
    Console.WriteLine("  Takeout -edited without originals: both stated as edited_version with original null.");
    return true;
  }

  private static async Task<bool> LateCompanionArrivalAndRemovalResweepsVersionStatementsAsync(string repoRoot, string root)
  {
    var photosRoot = EngineImportLibrary.PhotosOf(root);
    var takeoutFolder = Path.Combine(photosRoot, "Takeout");
    var appleOrigStemFolder = Path.Combine(photosRoot, "AppleOrig");
    var appleOStemFolder = Path.Combine(photosRoot, "AppleO");
    var osxphotosFolder = Path.Combine(photosRoot, "Osxphotos");
    var xmpFolder = Path.Combine(photosRoot, "Xmp");

    // 1. Google Takeout pair (initially without JSON)
    var takeoutOrigPath = Path.Combine(takeoutFolder, "IMG_4547.jpg");
    var takeoutEditPath = Path.Combine(takeoutFolder, "IMG_4547-edited.jpg");
    var takeoutJsonPath = Path.Combine(takeoutFolder, "IMG_4547.jpg.supplemental-metadata.json");
    CopyCorpus(repoRoot, TakeoutSupplementalOriginal, takeoutOrigPath);
    CopyTakeoutFixture(repoRoot, "IMG_4547-edited.jpg", takeoutEditPath);

    // 2. Apple edited pair using original-stem IMG_3582.AAE (initially without .AAE)
    var appleOrigPath = Path.Combine(appleOrigStemFolder, "IMG_3582.JPG");
    var appleEditPath = Path.Combine(appleOrigStemFolder, "IMG_E3582.JPG");
    var appleAaePath = Path.Combine(appleOrigStemFolder, "IMG_3582.AAE");
    CopyCorpus(repoRoot, TakeoutClassicOriginal, appleOrigPath);
    CopyCorpus(repoRoot, TakeoutPeopleOriginal, appleEditPath);

    // 3. Apple edited pair using O-stem IMG_O3583.AAE (initially without .AAE)
    var appleOOrigPath = Path.Combine(appleOStemFolder, "IMG_3583.JPG");
    var appleOEditPath = Path.Combine(appleOStemFolder, "IMG_E3583.JPG");
    var appleOAaePath = Path.Combine(appleOStemFolder, "IMG_O3583.AAE");
    CopyCorpus(repoRoot, TakeoutUneditedOriginal, appleOOrigPath);
    CopyCorpus(repoRoot, PhotoshopOriginalCorpus, appleOEditPath);

    // 4. osxphotos pair using visually distinct real photos (initially without .osxphotos.json)
    var osxOrigPath = Path.Combine(osxphotosFolder, "wedding.jpg");
    var osxEditPath = Path.Combine(osxphotosFolder, "wedding_edited.jpeg");
    var osxOrigRecordPath = Path.Combine(osxphotosFolder, "wedding.jpg.osxphotos.json");
    var osxEditRecordPath = Path.Combine(osxphotosFolder, "wedding_edited.jpeg.osxphotos.json");
    CopyCorpus(repoRoot, SonyCameraJpegCorpus, osxOrigPath);
    CopyCorpus(repoRoot, Lightroom91OriginalCorpus, osxEditPath);

    // 5. XMP pair across folders (initially without RAW's real lightroom-9.4-original.xmp sidecar)
    var rawOrigPath = Path.Combine(xmpFolder, "RAW", "DSC04126.ARW");
    var rawXmpPath = Path.Combine(xmpFolder, "RAW", "DSC04126.xmp");
    var rawDevPath = Path.Combine(xmpFolder, "Exports", "DSC04126-developed.webp");
    var rawDevXmpPath = Path.Combine(xmpFolder, "Exports", "DSC04126-developed.xmp");
    CopyCorpus(repoRoot, SonyRawOriginal, rawOrigPath);
    CopyCorpus(repoRoot, RawDevelopedCorpus, rawDevPath);
    WriteStagedDerivedXmpFromLightroomFixture(repoRoot, rawDevXmpPath, "73605D6B60E984EF771391D98CE4DA0D", "xmp.iid:fe83ff6e-f7cf-064e-9a6f-e71bc32a6c39");

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);

    // Scan 1: media files arrive without companions.
    var firstJob = await engine.ImportAsync(photosRoot);
    await engine.WatchAsync(firstJob, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var firstSnapshot = engine.Snapshot(firstJob);

    var takeoutOrig = firstSnapshot.FileOfPath[EngineImportLibrary.PathKey(takeoutOrigPath)];
    var takeoutEdit = firstSnapshot.FileOfPath[EngineImportLibrary.PathKey(takeoutEditPath)];
    var appleOrig = firstSnapshot.FileOfPath[EngineImportLibrary.PathKey(appleOrigPath)];
    var appleEdit = firstSnapshot.FileOfPath[EngineImportLibrary.PathKey(appleEditPath)];
    var appleOOrig = firstSnapshot.FileOfPath[EngineImportLibrary.PathKey(appleOOrigPath)];
    var appleOEdit = firstSnapshot.FileOfPath[EngineImportLibrary.PathKey(appleOEditPath)];
    var osxOrig = firstSnapshot.FileOfPath[EngineImportLibrary.PathKey(osxOrigPath)];
    var osxEdit = firstSnapshot.FileOfPath[EngineImportLibrary.PathKey(osxEditPath)];
    var rawOrig = firstSnapshot.FileOfPath[EngineImportLibrary.PathKey(rawOrigPath)];
    var rawDev = firstSnapshot.FileOfPath[EngineImportLibrary.PathKey(rawDevPath)];

    string RevisionOf(string copyId) => engine.Text("SELECT active_revision_id FROM file_copies WHERE id = $id;", ("$id", copyId))!;
    string ItemOf(string copyId) => engine.Text("SELECT minnex_item_id FROM file_copies WHERE id = $id;", ("$id", copyId))!;

    var revisionsBefore = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      [takeoutOrig] = RevisionOf(takeoutOrig),
      [takeoutEdit] = RevisionOf(takeoutEdit),
      [appleOrig] = RevisionOf(appleOrig),
      [appleEdit] = RevisionOf(appleEdit),
      [appleOOrig] = RevisionOf(appleOOrig),
      [appleOEdit] = RevisionOf(appleOEdit),
      [osxOrig] = RevisionOf(osxOrig),
      [osxEdit] = RevisionOf(osxEdit),
      [rawOrig] = RevisionOf(rawOrig),
      [rawDev] = RevisionOf(rawDev),
    };

    Require(ItemOf(takeoutOrig) != ItemOf(takeoutEdit), "Takeout original and -edited are separate photos before the Takeout JSON arrives.");
    Require(ItemOf(appleOrig) != ItemOf(appleEdit), "Apple original and edited file are separate photos before IMG_3582.AAE arrives.");
    Require(ItemOf(appleOOrig) != ItemOf(appleOEdit), "Apple original and edited file are separate photos before IMG_O3583.AAE arrives.");
    Require(ItemOf(osxOrig) != ItemOf(osxEdit), "osxphotos original and edited file are separate photos before their records arrive.");
    Require(ItemOf(rawOrig) != ItemOf(rawDev), "RAW original and developed file are separate photos before the .xmp arrives.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE source IN ('google_takeout', 'apple_edited', 'osxphotos');") == 0,
        "No Takeout, Apple, or osxphotos version statements exist before companions arrive.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id AND source = 'xmp' AND statement = 'edited_version' AND original_file_copy_id IS NULL;", ("$id", rawDev)) == 1,
        "The XMP-developed file is stated alone before the RAW's .xmp arrives.");

    // Scan 2: add all five companions without touching any media bytes.
    CopyTakeoutFixture(repoRoot, "IMG_4547.jpg.supplemental-metadata.json", takeoutJsonPath);
    CopyAppleAaeFixture(repoRoot, "IMG_3582.AAE", appleAaePath);
    CopyAppleAaeFixture(repoRoot, "IMG_O3582.AAE", appleOAaePath);
    WriteOsxphotosVariant(repoRoot, osxOrigRecordPath, "C1111111-0000-4000-8000-000000000001", "wedding.jpg", "original");
    WriteOsxphotosVariant(repoRoot, osxEditRecordPath, "C1111111-0000-4000-8000-000000000001", "wedding.jpg", "edited");
    CopyXmpFixture(repoRoot, "lightroom-9.4-original.xmp", rawXmpPath);

    var secondJob = await engine.ImportAsync(photosRoot);
    await engine.WatchAsync(secondJob, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));

    foreach (var (copyId, expectedRevision) in revisionsBefore)
    {
      Require(RevisionOf(copyId) == expectedRevision, $"Adding companions must not change active_revision_id for {copyId}.");
    }

    Require(ItemOf(takeoutOrig) == ItemOf(takeoutEdit), "Adding Takeout JSON on a second scan joins the Takeout pair.");
    Require(ItemOf(appleOrig) == ItemOf(appleEdit), "Adding original-stem IMG_3582.AAE on a second scan joins the Apple edited pair.");
    Require(ItemOf(appleOOrig) == ItemOf(appleOEdit), "Adding O-stem IMG_O3583.AAE on a second scan joins the Apple edited pair.");
    Require(ItemOf(osxOrig) == ItemOf(osxEdit), "Adding .osxphotos.json records on a second scan joins the osxphotos pair.");
    Require(ItemOf(rawOrig) == ItemOf(rawDev), "Adding real lightroom-9.4-original.xmp on a second scan joins the XMP pair.");

    VerifyPair(engine, takeoutOrig, takeoutEdit, VersionStatements.GoogleTakeout);
    VerifyPair(engine, appleOrig, appleEdit, VersionStatements.AppleEdited);
    VerifyPair(engine, appleOOrig, appleOEdit, VersionStatements.AppleEdited);
    VerifyPair(engine, osxOrig, osxEdit, VersionStatements.Osxphotos);
    VerifyPair(engine, rawOrig, rawDev, VersionStatements.Xmp);

    // Scan 3: remove companions without touching media bytes.
    File.Delete(takeoutJsonPath);
    File.Delete(appleAaePath);
    File.Delete(appleOAaePath);
    File.Delete(osxEditRecordPath);
    File.Delete(rawXmpPath);

    var thirdJob = await engine.ImportAsync(photosRoot);
    await engine.WatchAsync(thirdJob, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));

    foreach (var (copyId, expectedRevision) in revisionsBefore)
    {
      Require(RevisionOf(copyId) == expectedRevision, $"Removing companions must not change active_revision_id for {copyId}.");
    }

    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE source IN ('google_takeout', 'apple_edited', 'osxphotos');") == 0,
        "Removing Takeout JSON, Apple .AAE companions, and osxphotos edited record cleans up all stale original and edited version statements.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id AND source = 'xmp';", ("$id", rawOrig)) == 0,
        "Removing the RAW .xmp sidecar removes the RAW original's XMP statement.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id AND source = 'xmp' AND statement = 'edited_version' AND original_file_copy_id IS NULL;", ("$id", rawDev)) == 1,
        "Removing the RAW .xmp sidecar clears original_file_copy_id while preserving the developed file's XMP edited_version statement.");

    Console.WriteLine("  Late companion arrival and removal: Takeout, original/O-stem Apple .AAE, osxphotos, and XMP re-sweep version statements cleanly.");
    return true;
  }

  private static async Task<bool> MalformedOriginalTakeoutSupplementalJsonWarnsWithoutFailingEditedAsync(string repoRoot, string root)
  {
    var takeoutFolder = Path.Combine(EngineImportLibrary.PhotosOf(root), "MalformedTakeout");
    var editedPath = Path.Combine(takeoutFolder, "IMG_4547-edited.jpg");
    var malformedOriginalJsonPath = Path.Combine(takeoutFolder, "IMG_4547.jpg.supplemental-metadata.json");
    CopyTakeoutFixture(repoRoot, "IMG_4547-edited.jpg", editedPath);
    File.WriteAllText(malformedOriginalJsonPath, "{not-valid-json");

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(takeoutFolder);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var snapshot = engine.Snapshot(job);

    var editedCopy = snapshot.FileOfPath[EngineImportLibrary.PathKey(editedPath)];
    var revisionId = engine.Text("SELECT active_revision_id FROM file_copies WHERE id = $id;", ("$id", editedCopy))!;
    Require(
        engine.Scalar("SELECT COALESCE(SUM(failed_items), 0) FROM job_subtasks WHERE job_id = $job AND stage_id = 'metadata_extraction';", ("$job", job)) == 0
        && engine.Scalar("SELECT COALESCE(SUM(completed_items), 0) FROM job_subtasks WHERE job_id = $job AND stage_id = 'metadata_extraction';", ("$job", job)) == 1,
        "A malformed original-name Takeout supplemental-metadata.json must complete metadata extraction for the -edited file without failing.");
    var docJson = engine.Text("SELECT json(doc) FROM file_evidence WHERE revision_id = $rev;", ("$rev", revisionId));
    Require(!string.IsNullOrEmpty(docJson), "Metadata extraction stores an evidence document for the -edited file.");

    using var doc = System.Text.Json.JsonDocument.Parse(docJson!);
    var sidecars = doc.RootElement.GetProperty("sidecars").EnumerateArray().ToArray();
    Require(
        sidecars.Any(sidecar =>
            sidecar.GetProperty("type").GetString() == MetadataSidecarDetector.TakeoutOriginalJsonSidecarType
            && sidecar.GetProperty("status").GetString() == "warning"),
        $"The evidence document records status warning on the malformed original Takeout sidecar: {docJson}");
    var notes = doc.RootElement.GetProperty("notes").EnumerateArray().ToArray();
    Require(
        notes.Any(note =>
            note.GetProperty("type").GetString() == "sidecar_signature_mismatch"
            && note.GetProperty("severity").GetString() == "warning"),
        $"The evidence document records a warning note for the malformed original Takeout sidecar: {docJson}");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_derivation_facts WHERE revision_id = $rev;", ("$rev", revisionId)) == 0,
        "The malformed original Takeout JSON yields zero derivation facts.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id;", ("$id", editedCopy)) == 0,
        "The malformed original Takeout JSON yields zero version statements.");

    Console.WriteLine("  Malformed original Takeout supplemental JSON: warns and completes metadata extraction for -edited.");
    return true;
  }

  private static void WriteOsxphotosVariant(string repoRoot, string destinationPath, string uuid, string originalFilename, string variant)
  {
    var record = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(CompanionCorpus.OsxphotosRecord(repoRoot)))!.AsObject();
    record["uuid"] = uuid;
    record["original_filename"] = originalFilename;
    record["exported_variant"] = variant;
    record["hidden"] = false;
    record["visible"] = true;
    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
    File.WriteAllText(destinationPath, record.ToJsonString());
  }

  /// <summary>
  /// Stages a temporary original <c>.xmp</c> sidecar in the test scratch folder from the real Lightroom 9.4 sidecar
  /// fixture so cross-folder <c>DocumentID</c>/<c>InstanceID</c> linkage can be proven against unmodified real derived
  /// fixtures without modifying any tracked fixture file.
  /// </summary>
  private static void WriteStagedOriginalXmpFromLightroomFixture(string repoRoot, string destinationPath, string documentId, string instanceId)
  {
    var template = File.ReadAllText(Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "xmp-derived", "lightroom-9.4-original.xmp"));
    var updated = template
        .Replace("73605D6B60E984EF771391D98CE4DA0D", documentId, StringComparison.Ordinal)
        .Replace("xmp.iid:fe83ff6e-f7cf-064e-9a6f-e71bc32a6c39", instanceId, StringComparison.Ordinal);
    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
    File.WriteAllText(destinationPath, updated);
  }

  /// <summary>
  /// Stages a temporary derived <c>.xmp</c> sidecar in the test scratch folder from the real Lightroom Classic 8.3.1
  /// derived sidecar fixture pointing to the real <c>lightroom-9.4-original.xmp</c> ids.
  /// </summary>
  private static void WriteStagedDerivedXmpFromLightroomFixture(string repoRoot, string destinationPath, string parentDocumentId, string parentInstanceId)
  {
    var template = File.ReadAllText(Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "xmp-derived", "lightroom-classic-8.3.1-derived.xmp"));
    var updated = template
        .Replace("F44F7718D2EE77F231D30D6F8BD43643", parentDocumentId, StringComparison.Ordinal)
        .Replace("adobe:docid:photoshop:402c59b6-9b47-284c-bf69-c29ff9849814", parentDocumentId, StringComparison.Ordinal)
        .Replace("xmp.iid:5ed51343-dc41-7a4d-bbc9-d779a5a42cf5", parentInstanceId, StringComparison.Ordinal);
    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
    File.WriteAllText(destinationPath, updated);
  }

  private sealed record PlantedPaths(
      string TakeoutSupplementalOriginal,
      string TakeoutSupplementalEdited,
      string TakeoutClassicOriginal,
      string TakeoutClassicEdited,
      string TakeoutWeddingOriginal,
      string TakeoutWeddingEdited,
      string TakeoutUnedited,
      string PhotoshopOriginal,
      string PhotoshopDerived,
      string RawOriginal,
      string RawDeveloped,
      string DarktableOriginal,
      string DarktableDerived);

  private static PlantedPaths PlantBothFolders(string repoRoot, string takeoutFolder, string xmpFolder, bool includeOriginals)
  {
    Directory.CreateDirectory(takeoutFolder);
    Directory.CreateDirectory(xmpFolder);

    // Takeout edited files + verbatim real Takeout JSONs (always planted first)
    var suppEdited = Path.Combine(takeoutFolder, "IMG_4547-edited.jpg");
    var classicEdited = Path.Combine(takeoutFolder, "IMG_3984-edited.jpeg");
    var weddingEdited = Path.Combine(takeoutFolder, "wedding-edited.jpg");
    CopyTakeoutFixture(repoRoot, "IMG_4547-edited.jpg", suppEdited);
    CopyTakeoutFixture(repoRoot, "IMG_4547.jpg.supplemental-metadata.json", Path.Combine(takeoutFolder, "IMG_4547.jpg.supplemental-metadata.json"));
    CopyTakeoutFixture(repoRoot, "IMG_3984-edited.jpeg", classicEdited);
    CopyTakeoutFixture(repoRoot, "IMG_3984.jpeg.json", Path.Combine(takeoutFolder, "IMG_3984.jpeg.json"));
    CopyTakeoutFixture(repoRoot, "wedding-edited.jpg", weddingEdited);
    CopyTakeoutFixture(repoRoot, "wedding.jpg.json", Path.Combine(takeoutFolder, "wedding.jpg.json"));
    CopyTakeoutFixture(repoRoot, "Tulips.jpg.json", Path.Combine(takeoutFolder, "Tulips.jpg.json"));

    // Real XMP derived files: cross-folder Adobe Photoshop CS5 + Lightroom RAW export, plus same-folder darktable 2.6.0 export
    var psDerived = Path.Combine(xmpFolder, "Exports", "photoshop-cs5-derived.jpg");
    var rawDeveloped = Path.Combine(xmpFolder, "Exports", "DSC04126-developed.webp");
    var rawDevelopedXmp = Path.Combine(xmpFolder, "Exports", "DSC04126-developed.xmp");
    var dtDerived = Path.Combine(xmpFolder, "Darktable", "darktable-2.6-derived.jpg");
    CopyXmpFixture(repoRoot, "photoshop-cs5-derived.jpg", psDerived);
    CopyCorpus(repoRoot, RawDevelopedCorpus, rawDeveloped);
    WriteStagedDerivedXmpFromLightroomFixture(repoRoot, rawDevelopedXmp, "73605D6B60E984EF771391D98CE4DA0D", "xmp.iid:fe83ff6e-f7cf-064e-9a6f-e71bc32a6c39");
    CopyXmpFixture(repoRoot, "darktable-2.6-derived.jpg", dtDerived);

    if (includeOriginals)
    {
      PlantOriginalsOnly(repoRoot, takeoutFolder, xmpFolder);
    }

    return new PlantedPaths(
        Path.Combine(takeoutFolder, "IMG_4547.jpg"),
        suppEdited,
        Path.Combine(takeoutFolder, "IMG_3984.jpeg"),
        classicEdited,
        Path.Combine(takeoutFolder, "wedding.jpg"),
        weddingEdited,
        Path.Combine(takeoutFolder, "Tulips.jpg"),
        Path.Combine(xmpFolder, "Originals", "photoshop-cs5-original.jpg"),
        psDerived,
        Path.Combine(xmpFolder, "RAW", "DSC04126.ARW"),
        rawDeveloped,
        Path.Combine(xmpFolder, "Darktable", "IMGP6628.DNG"),
        dtDerived);
  }

  private static void PlantOriginalsOnly(string repoRoot, string takeoutFolder, string xmpFolder)
  {
    CopyCorpus(repoRoot, TakeoutSupplementalOriginal, Path.Combine(takeoutFolder, "IMG_4547.jpg"));
    CopyCorpus(repoRoot, TakeoutClassicOriginal, Path.Combine(takeoutFolder, "IMG_3984.jpeg"));
    CopyCorpus(repoRoot, TakeoutPeopleOriginal, Path.Combine(takeoutFolder, "wedding.jpg"));
    CopyCorpus(repoRoot, TakeoutUneditedOriginal, Path.Combine(takeoutFolder, "Tulips.jpg"));

    CopyCorpus(repoRoot, PhotoshopOriginalCorpus, Path.Combine(xmpFolder, "Originals", "photoshop-cs5-original.jpg"));
    WriteStagedOriginalXmpFromLightroomFixture(
        repoRoot,
        Path.Combine(xmpFolder, "Originals", "photoshop-cs5-original.xmp"),
        "xmp.did:01801174072068118F62F5D4009E84F4",
        "xmp.iid:01801174072068118F62F5D4009E84F4");

    CopyCorpus(repoRoot, SonyRawOriginal, Path.Combine(xmpFolder, "RAW", "DSC04126.ARW"));
    CopyXmpFixture(repoRoot, "lightroom-9.4-original.xmp", Path.Combine(xmpFolder, "RAW", "DSC04126.xmp"));

    CopyCorpus(repoRoot, DarktableRawOriginal, Path.Combine(xmpFolder, "Darktable", "IMGP6628.DNG"));
  }

  private static void VerifyPairedLibrary(EngineImportLibrary engine, LibrarySnapshot snapshot, PlantedPaths paths)
  {
    Require(
        engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 7,
        "The library holds seven active photos (three Takeout pairs, one unedited Takeout photo, two cross-folder Adobe XMP pairs, one same-folder darktable pair).");

    var suppOrig = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.TakeoutSupplementalOriginal)];
    var suppEdit = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.TakeoutSupplementalEdited)];
    var classicOrig = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.TakeoutClassicOriginal)];
    var classicEdit = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.TakeoutClassicEdited)];
    var weddingOrig = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.TakeoutWeddingOriginal)];
    var weddingEdit = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.TakeoutWeddingEdited)];
    var unedited = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.TakeoutUnedited)];
    var psOrig = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.PhotoshopOriginal)];
    var psDerived = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.PhotoshopDerived)];
    var rawOrig = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.RawOriginal)];
    var rawDev = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.RawDeveloped)];
    var dtOrig = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.DarktableOriginal)];
    var dtDerived = snapshot.FileOfPath[EngineImportLibrary.PathKey(paths.DarktableDerived)];

    var photoIds = new[]
    {
      snapshot.PhotoOfFile[suppOrig],
      snapshot.PhotoOfFile[classicOrig],
      snapshot.PhotoOfFile[weddingOrig],
      snapshot.PhotoOfFile[unedited],
      snapshot.PhotoOfFile[psOrig],
      snapshot.PhotoOfFile[rawOrig],
      snapshot.PhotoOfFile[dtOrig],
    };
    Require(photoIds.Distinct(StringComparer.Ordinal).Count() == 7, "All seven photos are distinct minnex items.");
    Require(snapshot.PhotoOfFile[suppEdit] == snapshot.PhotoOfFile[suppOrig], "Takeout supplemental -edited file is in its original's minnex item.");
    Require(snapshot.PhotoOfFile[classicEdit] == snapshot.PhotoOfFile[classicOrig], "Takeout classic -edited file is in its original's minnex item.");
    Require(snapshot.PhotoOfFile[weddingEdit] == snapshot.PhotoOfFile[weddingOrig], "Takeout wedding -edited file is in its original's minnex item.");
    Require(snapshot.PhotoOfFile[psDerived] == snapshot.PhotoOfFile[psOrig], "Real Photoshop CS5 derived file is in its original's minnex item across folders.");
    Require(snapshot.PhotoOfFile[rawDev] == snapshot.PhotoOfFile[rawOrig], "Real Lightroom RAW developed file is in its RAW original's minnex item across folders.");
    Require(snapshot.PhotoOfFile[dtDerived] == snapshot.PhotoOfFile[dtOrig], "Real darktable 2.6.0 derived file (without OriginalDocumentID) is in its same-folder DNG original's minnex item.");

    VerifyPair(engine, suppOrig, suppEdit, VersionStatements.GoogleTakeout);
    VerifyPair(engine, classicOrig, classicEdit, VersionStatements.GoogleTakeout);
    VerifyPair(engine, weddingOrig, weddingEdit, VersionStatements.GoogleTakeout);
    VerifyPair(engine, psOrig, psDerived, VersionStatements.Xmp);
    VerifyPair(engine, rawOrig, rawDev, VersionStatements.Xmp);
    VerifyPair(engine, dtOrig, dtDerived, VersionStatements.Xmp);

    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id;", ("$id", unedited)) == 0,
        "The unedited Takeout photo has no version statement.");
    Require(engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements;") == 12, "Twelve version statement rows exist in total.");
  }

  private static void VerifyPair(EngineImportLibrary engine, string originalCopy, string editedCopy, string source)
  {
    Require(
        engine.Scalar(
            "SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id AND source = $source AND statement = 'original' AND original_file_copy_id IS NULL;",
            ("$id", originalCopy),
            ("$source", source)) == 1,
        $"The original carries statement original for source {source}.");
    Require(
        engine.Scalar(
            "SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id AND source = $source AND statement = 'edited_version' AND original_file_copy_id = $original;",
            ("$id", editedCopy),
            ("$source", source),
            ("$original", originalCopy)) == 1,
        $"The edited file carries statement edited_version naming its original for source {source}.");
    var (a, b) = string.CompareOrdinal(originalCopy, editedCopy) < 0 ? (originalCopy, editedCopy) : (editedCopy, originalCopy);
    Require(
        engine.Scalar(
            "SELECT COUNT(*) FROM copy_pair_decisions WHERE file_copy_a_id = $a AND file_copy_b_id = $b AND outcome = 'joined' AND source = 'explicit_metadata' AND signal = 'edited_version' AND compared = 0;",
            ("$a", a),
            ("$b", b)) == 1,
        $"The {source} pair is joined by explicit_metadata edited_version without pixel comparison.");
  }

  private static void CopyTakeoutFixture(string repoRoot, string name, string destinationPath)
  {
    var sourcePath = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "takeout-edited", name);
    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
    File.Copy(sourcePath, destinationPath);
  }

  private static void CopyXmpFixture(string repoRoot, string name, string destinationPath)
  {
    var sourcePath = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "xmp-derived", name);
    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
    File.Copy(sourcePath, destinationPath);
  }

  private static void CopyAppleAaeFixture(string repoRoot, string name, string destinationPath)
  {
    var sourcePath = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "apple-aae", name);
    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
    File.Copy(sourcePath, destinationPath);
  }

  private static void CopyCorpus(string repoRoot, string corpusRelativePath, string destinationPath)
  {
    var sourcePath = Path.Combine(repoRoot, "testdata", "corpora", corpusRelativePath.Replace('/', Path.DirectorySeparatorChar));
    Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
    File.Copy(sourcePath, destinationPath);
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
