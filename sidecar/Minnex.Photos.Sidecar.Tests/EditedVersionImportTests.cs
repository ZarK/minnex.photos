/// <summary>
/// Full-engine imports without models proving that an osxphotos edited export and Apple edited files with all three
/// real <c>.AAE</c> companion naming forms (<c>IMG_E####.AAE</c>, <c>IMG_####.AAE</c>, and <c>IMG_O####.AAE</c>) are
/// recorded as edited versions and kept with their originals in one photo, whether imported together or with the edited
/// files arriving first.
/// </summary>
internal static class EditedVersionImportTests
{
  private const string OsxOriginalCorpus = "standard/photos/coco_2017/val2017/000000540502.jpg";
  private const string AppleOriginalCorpusA = "standard/photos/coco_2017/val2017/000000350148.jpg";
  private const string AppleOriginalCorpusB = "extended-formats/photos/burkardt_data/jpg/underwater_bmx.jpg";
  private const string AppleOriginalCorpusC = "extended-formats/photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.JPG";

  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    TestResources.RequireCorpus(repoRoot, "extended-formats");
    await GoalFolder.UseAsync("edited-versions", root => OneImportPairsBothSourcesAsync(repoRoot, root));
    await GoalFolder.UseAsync("edited-versions-two-imports", root => TwoImportsEditedFirstPairBothSourcesAsync(repoRoot, root));
  }

  private static async Task<bool> OneImportPairsBothSourcesAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    var osxOriginal = folder.Photo("osx", OsxOriginalCorpus, "Export/000000540502.jpg");
    var osxEdited = folder.Copy(osxOriginal, PlantedKind.Cropped, "Export/000000540502_edited.jpeg");
    CopyFixture(repoRoot, "osxphotos", "real-26.1/wedding.jpg.osxphotos.json", Path.Combine(folder.Path, "Export", "000000540502.jpg.osxphotos.json"));
    CopyFixture(repoRoot, "osxphotos", "generated/edited-variant.osxphotos.json", Path.Combine(folder.Path, "Export", "000000540502_edited.jpeg.osxphotos.json"));

    // 1. Edited-stem .AAE (IMG_E1853.AAE)
    var appleOrigSame = folder.Photo("apple-same", AppleOriginalCorpusA, "DCIM/IMG_1853.JPG");
    var appleEditSame = folder.Copy(appleOrigSame, PlantedKind.Cropped, "DCIM/IMG_E1853.JPG");
    CopyFixture(repoRoot, "apple-aae", "IMG_1853.AAE", Path.Combine(folder.Path, "DCIM", "IMG_E1853.AAE"));

    // 2. Original-stem .AAE (IMG_3582.AAE beside IMG_E3582.JPG)
    var appleOrigStem = folder.Photo("apple-orig", AppleOriginalCorpusB, "DCIM/IMG_3582.JPG");
    var appleEditStem = folder.Copy(appleOrigStem, PlantedKind.Cropped, "DCIM/IMG_E3582.JPG");
    CopyFixture(repoRoot, "apple-aae", "IMG_3582.AAE", Path.Combine(folder.Path, "DCIM", "IMG_3582.AAE"));

    // 3. Original O-stem .AAE (IMG_O3583.AAE beside IMG_E3583.JPG)
    var appleOrigO = folder.Photo("apple-o", AppleOriginalCorpusC, "DCIM_O/IMG_3583.JPG");
    var appleEditO = folder.Copy(appleOrigO, PlantedKind.Cropped, "DCIM_O/IMG_E3583.JPG");
    CopyFixture(repoRoot, "apple-aae", "IMG_O3582.AAE", Path.Combine(folder.Path, "DCIM_O", "IMG_O3583.AAE"));

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(folder.Path);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    VerifyPairedLibrary(
        engine,
        engine.Snapshot(job),
        osxOriginal.Path,
        osxEdited.Path,
        new[]
        {
          (appleOrigSame.Path, appleEditSame.Path),
          (appleOrigStem.Path, appleEditStem.Path),
          (appleOrigO.Path, appleEditO.Path),
        });
    Console.WriteLine("  One import: osxphotos and all three Apple .AAE naming forms paired with their originals.");
    return true;
  }

  private static async Task<bool> TwoImportsEditedFirstPairBothSourcesAsync(string repoRoot, string root)
  {
    var staging = new PlantedFolder(Path.Combine(root, "staging"), repoRoot);
    var stagedOsxOriginal = staging.Photo("osx", OsxOriginalCorpus, "Export/000000540502.jpg");
    var stagedAppleSame = staging.Photo("apple-same", AppleOriginalCorpusA, "DCIM/IMG_1853.JPG");
    var stagedAppleStem = staging.Photo("apple-orig", AppleOriginalCorpusB, "DCIM/IMG_3582.JPG");
    var stagedAppleO = staging.Photo("apple-o", AppleOriginalCorpusC, "DCIM_O/IMG_3583.JPG");

    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    var osxEdited = folder.Copy(stagedOsxOriginal, PlantedKind.Cropped, "Export/000000540502_edited.jpeg");
    CopyFixture(repoRoot, "osxphotos", "generated/edited-variant.osxphotos.json", Path.Combine(folder.Path, "Export", "000000540502_edited.jpeg.osxphotos.json"));

    var appleEditSame = folder.Copy(stagedAppleSame, PlantedKind.Cropped, "DCIM/IMG_E1853.JPG");
    CopyFixture(repoRoot, "apple-aae", "IMG_1853.AAE", Path.Combine(folder.Path, "DCIM", "IMG_E1853.AAE"));

    var appleEditStem = folder.Copy(stagedAppleStem, PlantedKind.Cropped, "DCIM/IMG_E3582.JPG");
    CopyFixture(repoRoot, "apple-aae", "IMG_3582.AAE", Path.Combine(folder.Path, "DCIM", "IMG_3582.AAE"));

    var appleEditO = folder.Copy(stagedAppleO, PlantedKind.Cropped, "DCIM_O/IMG_E3583.JPG");
    CopyFixture(repoRoot, "apple-aae", "IMG_O3582.AAE", Path.Combine(folder.Path, "DCIM_O", "IMG_O3583.AAE"));

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    var firstJob = await engine.ImportAsync(folder.Path);
    await engine.WatchAsync(firstJob, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    Require(engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 4, "The four edited files alone make four photos.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE statement = 'edited_version' AND original_file_copy_id IS NULL;") == 4,
        "All four edited files are stated as edited versions before their originals arrive.");

    var osxOriginalPath = Path.Combine(folder.Path, "Export", "000000540502.jpg");
    var appleSameOrigPath = Path.Combine(folder.Path, "DCIM", "IMG_1853.JPG");
    var appleStemOrigPath = Path.Combine(folder.Path, "DCIM", "IMG_3582.JPG");
    var appleOOrigPath = Path.Combine(folder.Path, "DCIM_O", "IMG_3583.JPG");
    File.Copy(stagedOsxOriginal.Path, osxOriginalPath);
    CopyFixture(repoRoot, "osxphotos", "real-26.1/wedding.jpg.osxphotos.json", Path.Combine(folder.Path, "Export", "000000540502.jpg.osxphotos.json"));
    File.Copy(stagedAppleSame.Path, appleSameOrigPath);
    File.Copy(stagedAppleStem.Path, appleStemOrigPath);
    File.Copy(stagedAppleO.Path, appleOOrigPath);

    var secondJob = await engine.ImportAsync(folder.Path);
    await engine.WatchAsync(secondJob, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    VerifyPairedLibrary(
        engine,
        engine.Snapshot(secondJob),
        osxOriginalPath,
        osxEdited.Path,
        new[]
        {
          (appleSameOrigPath, appleEditSame.Path),
          (appleStemOrigPath, appleEditStem.Path),
          (appleOOrigPath, appleEditO.Path),
        });
    Console.WriteLine("  Two imports (edited first, then originals): osxphotos and all three Apple .AAE naming forms paired with their originals.");
    return true;
  }

  private static void VerifyPairedLibrary(
      EngineImportLibrary engine,
      LibrarySnapshot snapshot,
      string osxOriginalPath,
      string osxEditedPath,
      IReadOnlyList<(string OriginalPath, string EditedPath)> applePairs)
  {
    var expectedPhotos = 1 + applePairs.Count;
    Require(engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == expectedPhotos, $"The library holds {expectedPhotos} active photos.");
    var osxOriginalCopy = snapshot.FileOfPath[EngineImportLibrary.PathKey(osxOriginalPath)];
    var osxEditedCopy = snapshot.FileOfPath[EngineImportLibrary.PathKey(osxEditedPath)];
    var osxOriginalPhoto = snapshot.PhotoOfFile[osxOriginalCopy];
    Require(snapshot.PhotoOfFile[osxEditedCopy] == osxOriginalPhoto, "The osxphotos edited file is in the minnex item of its original.");

    var distinctPhotos = new HashSet<string>(StringComparer.Ordinal) { osxOriginalPhoto };
    VerifyPair(engine, osxOriginalCopy, osxEditedCopy, "osxphotos");
    foreach (var (origPath, editPath) in applePairs)
    {
      var origCopy = snapshot.FileOfPath[EngineImportLibrary.PathKey(origPath)];
      var editCopy = snapshot.FileOfPath[EngineImportLibrary.PathKey(editPath)];
      var origPhoto = snapshot.PhotoOfFile[origCopy];
      Require(snapshot.PhotoOfFile[editCopy] == origPhoto, $"Apple edited file '{Path.GetFileName(editPath)}' is in the minnex item of its original.");
      distinctPhotos.Add(origPhoto);
      VerifyPair(engine, origCopy, editCopy, "apple_edited");
    }

    Require(distinctPhotos.Count == expectedPhotos, "Every pair stays its own distinct photo.");
    Require(engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements;") == expectedPhotos * 2, $"{expectedPhotos * 2} version statement rows exist.");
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

  private static void CopyFixture(string repoRoot, string fixtureGroup, string fixtureRelativePath, string destinationPath)
  {
    var sourcePath = Path.Combine(
        repoRoot,
        "sidecar",
        "Minnex.Photos.Sidecar.Tests",
        "Fixtures",
        fixtureGroup,
        fixtureRelativePath.Replace('/', Path.DirectorySeparatorChar));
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
