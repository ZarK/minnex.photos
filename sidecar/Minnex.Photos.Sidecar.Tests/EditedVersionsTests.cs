using Minnex.Photos.Sidecar;

/// <summary>
/// The edited versions of a minnex item: the file copies explicit metadata states are edited versions, the file copies
/// the user marked as edits, and the active edits made in Photos, each once and never a removed edit; a file copy split
/// off takes its entry to the minnex item the split made, and back when it is joined again.
/// </summary>
internal static class EditedVersionsTests
{
  public static void Run()
  {
    APhotoListsItsStatedMarkedAndPhotosEditsOnce();
    Console.WriteLine("Edited versions tests passed.");
  }

  private static void APhotoListsItsStatedMarkedAndPhotosEditsOnce()
  {
    using var library = new CopyStageTestLibrary();
    var hash = new string('5', 64);
    var original = library.AddFile("a", "Album/.picasaoriginals/P1010227.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"), contentHash: hash);
    var edited = library.AddFile("b", "Album/P1010227.jpg", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
    var marked = library.AddFile("c", "Backup/P1010227.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"), contentHash: hash);
    var plain = library.AddFile("x", "Other/IMG_0001.jpg", CopyStageTestLibrary.Capture(time: "2019-01-01T10:00:00"));
    library.Run(library.DuplicatesStage(), original, edited, marked, plain);
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = 'minnex_item_a';") == 3, "The original, its copy and its edited version are one photo.");
    library.Execute("""
        INSERT INTO file_copy_intent (file_copy_id, marked_edit) VALUES ('file_copy_c', 1);
        INSERT INTO photo_derivatives (id, minnex_item_id, kind, state, created_at, updated_at)
        VALUES ('derivative_active', 'minnex_item_a', 'edit', 'active', '2026-01-01', '2026-01-01'),
               ('derivative_removed', 'minnex_item_a', 'edit', 'deleted', '2026-01-01', '2026-01-01');
        """);

    Require(
        Of(library, "minnex_item_a").SequenceEqual(new[] { "file_copy|file_copy_b|metadata", "file_copy|file_copy_c|user", "derivative|derivative_active|photos" }),
        $"The photo lists its stated file, its marked file and its active edit, and no removed edit: {string.Join(", ", Of(library, "minnex_item_a"))}.");

    library.Execute("INSERT INTO file_copy_intent (file_copy_id, marked_edit) VALUES ('file_copy_b', 1);");
    Require(
        Of(library, "minnex_item_a").SequenceEqual(new[] { "file_copy|file_copy_b|metadata", "file_copy|file_copy_c|user", "derivative|derivative_active|photos" }),
        $"A stated file that is also marked is listed once, from its metadata: {string.Join(", ", Of(library, "minnex_item_a"))}.");

    using (var connection = library.Open())
    {
      Require(!EditedVersions.Of(connection, new[] { "minnex_item_a", "minnex_item_x" }).ContainsKey("minnex_item_x"), "A photo without an edited version has no entry.");
    }

    library.Command("splitFileCopy", new { fileCopyId = "file_copy_b" }, "minnex_item_a");
    var splitItem = library.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';")!;
    Require(splitItem != "minnex_item_a", "The split takes the stated file out.");
    Require(Of(library, splitItem).SequenceEqual(new[] { "file_copy|file_copy_b|metadata" }), $"Its entry is under the minnex item the split made: {string.Join(", ", Of(library, splitItem))}.");
    Require(
        Of(library, "minnex_item_a").SequenceEqual(new[] { "file_copy|file_copy_c|user", "derivative|derivative_active|photos" }),
        $"The photo keeps its marked file and its edit: {string.Join(", ", Of(library, "minnex_item_a"))}.");

    library.Command("joinFileCopy", null, "minnex_item_a", "file_copy_b");
    Require(
        Of(library, "minnex_item_a").SequenceEqual(new[] { "file_copy|file_copy_b|metadata", "file_copy|file_copy_c|user", "derivative|derivative_active|photos" }),
        $"Joined again, the stated file's entry is under the photo again: {string.Join(", ", Of(library, "minnex_item_a"))}.");
  }

  private static IReadOnlyList<string> Of(CopyStageTestLibrary library, string minnexItemId)
  {
    using var connection = library.Open();
    return (EditedVersions.Of(connection, new[] { minnexItemId }).GetValueOrDefault(minnexItemId) ?? Array.Empty<EditedVersion>())
        .Select(version => $"{version.Kind}|{version.FileCopyId ?? version.DerivativeId}|{version.From}")
        .ToArray();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
