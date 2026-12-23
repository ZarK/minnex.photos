/// <summary>
/// An import of a folder Picasa edited, on the engine with the installed tools and no models: a photo of the test corpus
/// in the album's <c>.picasaoriginals</c> folder and its cropped edit with the same name in the album are one photo, by
/// the statements import records for both files; another photo of the album stays its own.
/// </summary>
internal static class PicasaOriginalsImportTests
{
  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    await GoalFolder.UseAsync("picasa", root => APicasaOriginalAndItsCroppedEditAreOnePhotoAsync(repoRoot, root));
  }

  private static async Task<bool> APicasaOriginalAndItsCroppedEditAreOnePhotoAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    var original = folder.Photo("album", "standard/photos/coco_2017/val2017/000000540502.jpg", "Album/.picasaoriginals/000000540502.jpg");
    var edited = folder.Copy(original, PlantedKind.Cropped, "Album/000000540502.jpg");
    var other = folder.Photo("other", "standard/photos/coco_2017/val2017/000000350148.jpg", "Album/000000350148.jpg");

    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    var job = await engine.ImportAsync(folder.Path);
    await engine.WatchAsync(job, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var snapshot = engine.Snapshot(job);

    var photo = snapshot.PhotoOf(original);
    Require(photo is not null && snapshot.PhotoOf(edited) == photo, "The original and its cropped edit are one photo.");
    Require(snapshot.PhotoOf(other) is { } otherPhoto && otherPhoto != photo, "The other photo of the album is its own photo.");
    Require(engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';") == 2, "The library holds two photos.");

    var originalCopy = snapshot.FileOfPath[EngineImportLibrary.PathKey(original.Path)];
    var editedCopy = snapshot.FileOfPath[EngineImportLibrary.PathKey(edited.Path)];
    var otherCopy = snapshot.FileOfPath[EngineImportLibrary.PathKey(other.Path)];
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id AND source = 'picasa_originals' AND statement = 'original' AND original_file_copy_id IS NULL;", ("$id", originalCopy)) == 1,
        "The file in .picasaoriginals is stated as an original.");
    Require(
        engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id AND source = 'picasa_originals' AND statement = 'edited_version' AND original_file_copy_id = $original;", ("$id", editedCopy), ("$original", originalCopy)) == 1,
        "The file with its name in the album is stated as its edited version.");
    Require(engine.Scalar("SELECT COUNT(*) FROM file_copy_version_statements WHERE file_copy_id = $id;", ("$id", otherCopy)) == 0, "The other photo has no statement.");
    var (a, b) = string.CompareOrdinal(originalCopy, editedCopy) < 0 ? (originalCopy, editedCopy) : (editedCopy, originalCopy);
    Require(
        engine.Scalar("SELECT COUNT(*) FROM copy_pair_decisions WHERE file_copy_a_id = $a AND file_copy_b_id = $b AND outcome = 'joined' AND source = 'explicit_metadata' AND signal = 'edited_version';", ("$a", a), ("$b", b)) == 1,
        "The pair is joined by explicit metadata.");
    Console.WriteLine("  A Picasa original and its cropped edit: one photo by their statements, the other photo its own.");
    return true;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
