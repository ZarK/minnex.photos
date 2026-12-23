using System.Globalization;
using Minnex.Photos.Sidecar;

/// <summary>
/// The scan and the folders and files beside a photo, on real photos of the test corpora: Picasa's originals are read,
/// Lightroom's previews are not, and a photo runs again when a file beside it that the metadata reader takes values from
/// was added, changed or removed, also when the photo moved or was found again.
/// </summary>
internal static partial class LibraryIdentityTests
{
  /// <summary>Each file beside a photo that the metadata reader takes values from: its tag in the stamp, its name, its test file.</summary>
  private static readonly (string Tag, string Name, Func<string, string> Source)[] CompanionCases =
  {
    ("xmp_stem", "photo.xmp", CompanionCorpus.Xmp),
    ("xmp_name", "photo.jpg.xmp", CompanionCorpus.Xmp),
    ("json_stem", "photo.json", CompanionCorpus.TakeoutJson),
    ("json_name", "photo.jpg.json", CompanionCorpus.TakeoutJson),
    ("supplemental_stem", "photo.supplemental-metadata.json", CompanionCorpus.TakeoutJson),
    ("supplemental_name", "photo.jpg.supplemental-metadata.json", CompanionCorpus.TakeoutJson),
    ("osxphotos", "photo.jpg.osxphotos.json", CompanionCorpus.OsxphotosRecord),
    ("plist", "photo.plist", CompanionCorpus.ApplePlist),
    ("aae", "photo.aae", CompanionCorpus.ApplePlist),
    ("meta", "meta/photo.json", CompanionCorpus.TakeoutJson),
  };

  /// <summary>The original-name Takeout JSON files detected beside an <c>-edited</c> media file.</summary>
  private static readonly (string Tag, string Name, Func<string, string> Source)[] EditedCompanionCases =
  {
    ("edited_json_stem", "photo.json", CompanionCorpus.TakeoutJson),
    ("edited_json_name", "photo.jpg.json", CompanionCorpus.TakeoutJson),
    ("edited_supplemental_stem", "photo.supplemental-metadata.json", CompanionCorpus.TakeoutJson),
    ("edited_supplemental_name", "photo.jpg.supplemental-metadata.json", CompanionCorpus.TakeoutJson),
  };

  /// <summary>The real Apple <c>.AAE</c> naming variants detected beside an <c>IMG_E####</c> edited file.</summary>
  private static readonly (string Tag, string Name, string Fixture)[] AppleEditedCompanionCases =
  {
    ("aae", "IMG_E3582.AAE", "IMG_1853.AAE"),
    ("edited_aae", "IMG_3582.AAE", "IMG_3582.AAE"),
    ("edited_aae_o", "IMG_O3582.AAE", "IMG_O3582.AAE"),
  };

  public static void RunCompanionFiles(string repoRoot)
  {
    CompanionCorpus.Require(repoRoot);
    AScanReadsPicasaOriginalsAndLeavesOutPreviewStores(repoRoot);
    AChangedSidecarBesideAnUnchangedPhotoRunsThePhotoAgain(repoRoot);
    AChangedOriginalTakeoutJsonBesideAnEditedPhotoRunsItAgain(repoRoot);
    AChangedAppleAaeBesideAnEditedPhotoRunsItAgain(repoRoot);
    AMovedPhotoWithAnotherSidecarIsReadAgain(repoRoot);
    AFoundAgainPhotoWithAChangedSidecarIsReadAgain(repoRoot);
    APendingPhotoWithAChangedSidecarIsReadAgain(repoRoot);
  }

  /// <summary>
  /// A scan takes in the photos of Picasa's originals, in any letter case and with the folder hidden, and leaves out the
  /// other hidden folder and Lightroom's preview folders; a second scan runs nothing.
  /// </summary>
  private static void AScanReadsPicasaOriginalsAndLeavesOutPreviewStores(string repoRoot)
  {
    using var library = new Library();
    var folder = library.Folder("stores");
    CompanionCorpus.PlantStores(repoRoot, folder);

    library.Import(folder);

    var paths = library.Rows("SELECT relative_path FROM file_copies ORDER BY relative_path;");
    Require(paths.SequenceEqual(new[] { "Album/.picasaoriginals/a.jpg", "Other/.PicasaOriginals/c.jpg", "root.jpg" }, StringComparer.Ordinal),
        $"The scan takes in Picasa's originals and leaves out the other hidden folder and the preview folders; got {string.Join(", ", paths)}.");
    Require(library.Count("file_copies WHERE relative_path LIKE '.other/%' OR relative_path LIKE '%.lrdata/%'") == 0, "No file copy is in the other hidden folder or in a preview folder.");
    Require(library.Import(folder).Items.Count == 0, "A second import runs nothing.");
  }

  /// <summary>
  /// For each of the ten files beside a photo: a changed one runs only its photo again, once, with the photo's file copy,
  /// minnex item and active revision; a removed one runs it again once; the stamp names the file while it is there.
  /// </summary>
  private static void AChangedSidecarBesideAnUnchangedPhotoRunsThePhotoAgain(string repoRoot)
  {
    foreach (var (tag, name, source) in CompanionCases)
    {
      using var library = new Library();
      var folder = library.Folder("companion");
      var photo = CompanionCorpus.PlantCameraJpeg(repoRoot, folder, "photo.jpg");
      CompanionCorpus.Copy(CompanionCorpus.JpegA(repoRoot), folder, "plain.jpg");
      var companion = CompanionCorpus.Copy(source(repoRoot), folder, name);

      library.Import(folder);
      var ids = library.CopyAt("photo.jpg");
      var revision = library.ActiveRevision(ids.FileCopyId);
      Require(StampOf(library, ids.FileCopyId) is { } first && first.StartsWith(tag + "=", StringComparison.Ordinal) && !first.Contains(';', StringComparison.Ordinal),
          $"{tag}: the stamp names the file beside the photo; got {StampOf(library, ids.FileCopyId)}.");
      Require(library.Import(folder).Items.Count == 0, $"{tag}: an import of the same files runs nothing.");

      CompanionCorpus.Touch(companion);
      var changed = library.Import(folder);
      Require(changed.Items.Select(item => item.FilePath).SequenceEqual(new[] { photo }) && changed.Count("unchanged") == 2,
          $"{tag}: a changed file beside the photo runs only the photo again; got {string.Join(", ", changed.Items.Select(item => item.FilePath))}, {changed}.");
      Require(library.Count($"discovered_files WHERE job_id = '{changed.JobId}'") == 1
          && library.Count($"discovered_files WHERE job_id = '{changed.JobId}' AND outcome = 'unfinished' AND revision_id = '{revision}'") == 1,
          $"{tag}: it is recorded as run again, with the photo's active revision.");
      Require(library.CopyAt("photo.jpg") == ids && library.ActiveRevision(ids.FileCopyId) == revision, $"{tag}: the photo keeps its file copy, minnex item and active revision.");
      Require(library.Import(folder).Items.Count == 0, $"{tag}: once read, it is not run again.");

      File.Delete(companion);
      var removed = library.Import(folder);
      Require(removed.Items.Select(item => item.FilePath).SequenceEqual(new[] { photo }), $"{tag}: a photo whose file beside it is gone runs again once; got {removed}.");
      Require(StampOf(library, ids.FileCopyId) is null, $"{tag}: no stamp is kept when no file is beside the photo.");
      Require(library.Import(folder).Items.Count == 0, $"{tag}: and then not.");
    }
  }

  /// <summary>
  /// For each of the four Takeout JSON name forms of an <c>-edited</c> photo's original name: a changed or removed file
  /// runs the edited photo again, the stamp carries the <c>edited_*</c> tag, and an ordinary <c>photo.jpg</c> receives
  /// none of the four <c>edited_*</c> tags.
  /// </summary>
  private static void AChangedOriginalTakeoutJsonBesideAnEditedPhotoRunsItAgain(string repoRoot)
  {
    foreach (var (tag, name, source) in EditedCompanionCases)
    {
      using var library = new Library();
      var folder = library.Folder("edited-companion");
      var edited = CompanionCorpus.PlantCameraJpeg(repoRoot, folder, "photo-edited.jpg");
      CompanionCorpus.Copy(CompanionCorpus.JpegA(repoRoot), folder, "photo.jpg");
      var companion = CompanionCorpus.Copy(source(repoRoot), folder, name);

      library.Import(folder);
      var editedIds = library.CopyAt("photo-edited.jpg");
      var plainIds = library.CopyAt("photo.jpg");
      var revision = library.ActiveRevision(editedIds.FileCopyId);
      Require(StampOf(library, editedIds.FileCopyId) is { } editedStamp && editedStamp.StartsWith(tag + "=", StringComparison.Ordinal) && !editedStamp.Contains(';', StringComparison.Ordinal),
          $"{tag}: the edited photo's stamp names the original's Takeout JSON; got {StampOf(library, editedIds.FileCopyId)}.");
      var plainStamp = StampOf(library, plainIds.FileCopyId) ?? string.Empty;
      Require(!plainStamp.Contains("edited_", StringComparison.Ordinal), $"{tag}: photo.jpg must not receive any edited_* tag; got {plainStamp}.");
      Require(library.Import(folder).Items.Count == 0, $"{tag}: an import of the same files runs nothing.");

      CompanionCorpus.Touch(companion);
      var changed = library.Import(folder);
      Require(changed.Items.Select(item => item.FilePath).Contains(edited, StringComparer.Ordinal),
          $"{tag}: changing the original's Takeout JSON runs photo-edited.jpg again; got {string.Join(", ", changed.Items.Select(item => item.FilePath))}.");
      Require(library.CopyAt("photo-edited.jpg") == editedIds && library.ActiveRevision(editedIds.FileCopyId) == revision,
          $"{tag}: photo-edited.jpg keeps its file copy, minnex item and active revision.");
      Require(library.Import(folder).Items.Count == 0, $"{tag}: once read, it is not run again.");

      File.Delete(companion);
      var removed = library.Import(folder);
      Require(removed.Items.Select(item => item.FilePath).Contains(edited, StringComparer.Ordinal),
          $"{tag}: removing the original's Takeout JSON runs photo-edited.jpg again.");
      Require(StampOf(library, editedIds.FileCopyId) is null, $"{tag}: no stamp is kept on photo-edited.jpg once the JSON is gone.");
      Require(library.Import(folder).Items.Count == 0, $"{tag}: and then not.");
    }
  }

  /// <summary>
  /// For each of the three Apple <c>.AAE</c> naming forms beside <c>IMG_E3582.JPG</c> (<c>IMG_E3582.AAE</c>,
  /// <c>IMG_3582.AAE</c>, <c>IMG_O3582.AAE</c>): adding, touching, or removing the file runs <c>IMG_E3582.JPG</c> again
  /// with its stamp carrying the matching tag while <c>IMG_3582.JPG</c> never receives any <c>edited_*</c> tag.
  /// </summary>
  private static void AChangedAppleAaeBesideAnEditedPhotoRunsItAgain(string repoRoot)
  {
    var aaeDir = Path.Combine(repoRoot, "sidecar", "Minnex.Photos.Sidecar.Tests", "Fixtures", "apple-aae");
    foreach (var (tag, name, fixture) in AppleEditedCompanionCases)
    {
      using var library = new Library();
      var folder = library.Folder("apple-edited-companion");
      var edited = CompanionCorpus.PlantCameraJpeg(repoRoot, folder, "IMG_E3582.JPG");
      CompanionCorpus.Copy(CompanionCorpus.JpegA(repoRoot), folder, "IMG_3582.JPG");
      var companion = CompanionCorpus.Copy(Path.Combine(aaeDir, fixture), folder, name);

      library.Import(folder);
      var editedIds = library.CopyAt("IMG_E3582.JPG");
      var plainIds = library.CopyAt("IMG_3582.JPG");
      var revision = library.ActiveRevision(editedIds.FileCopyId);
      Require(StampOf(library, editedIds.FileCopyId) is { } editedStamp && editedStamp.StartsWith(tag + "=", StringComparison.Ordinal) && !editedStamp.Contains(';', StringComparison.Ordinal),
          $"{tag}: IMG_E3582.JPG stamp must carry {tag}=; got {StampOf(library, editedIds.FileCopyId)}.");
      var plainStamp = StampOf(library, plainIds.FileCopyId) ?? string.Empty;
      Require(!plainStamp.Contains("edited_", StringComparison.Ordinal), $"{tag}: IMG_3582.JPG must not receive any edited_* tag; got {plainStamp}.");
      Require(library.Import(folder).Items.Count == 0, $"{tag}: an import of the same files runs nothing.");

      CompanionCorpus.Touch(companion);
      var changed = library.Import(folder);
      Require(changed.Items.Select(item => item.FilePath).Contains(edited, StringComparer.Ordinal),
          $"{tag}: changing {name} runs IMG_E3582.JPG again; got {string.Join(", ", changed.Items.Select(item => item.FilePath))}.");
      Require(library.CopyAt("IMG_E3582.JPG") == editedIds && library.ActiveRevision(editedIds.FileCopyId) == revision,
          $"{tag}: IMG_E3582.JPG keeps its file copy, minnex item and active revision.");
      Require(library.Import(folder).Items.Count == 0, $"{tag}: once read, it is not run again.");

      File.Delete(companion);
      var removed = library.Import(folder);
      Require(removed.Items.Select(item => item.FilePath).Contains(edited, StringComparer.Ordinal),
          $"{tag}: removing {name} runs IMG_E3582.JPG again.");
      Require(StampOf(library, editedIds.FileCopyId) is null, $"{tag}: no stamp is kept on IMG_E3582.JPG once {name} is gone.");
      Require(library.Import(folder).Items.Count == 0, $"{tag}: and then not.");
    }

    // Verify CompanionStamps matches uppercase .AAE on case-sensitive volumes for both IMG_E#### and _edited forms.
    var entries = new[]
    {
      new FileSystemEntry("IMG_E3582.JPG", false, 100, 10, null, FileAttributes.Normal, 0, null),
      new FileSystemEntry("IMG_3582_edited.HEIC", false, 100, 10, null, FileAttributes.Normal, 0, null),
      new FileSystemEntry("IMG_3582.JPG", false, 100, 10, null, FileAttributes.Normal, 0, null),
      new FileSystemEntry("IMG_3582.AAE", false, 1279, 20, null, FileAttributes.Normal, 0, null),
      new FileSystemEntry("IMG_O3582.AAE", false, 1163, 30, null, FileAttributes.Normal, 0, null),
    };
    var caseSensitiveStamps = CompanionStamps.Of(entries, null, ignoresCase: false);
    Require(
        caseSensitiveStamps.For("IMG_E3582.JPG") == "edited_aae=1279:20;edited_aae_o=1163:30",
        $"Case-sensitive CompanionStamps must stamp both uppercase original and O-stem .AAE files; got {caseSensitiveStamps.For("IMG_E3582.JPG")}.");
    Require(
        caseSensitiveStamps.For("IMG_3582_edited.HEIC") == "edited_aae=1279:20;edited_aae_o=1163:30",
        $"Case-sensitive CompanionStamps must stamp both uppercase original and O-stem .AAE files on _edited names; got {caseSensitiveStamps.For("IMG_3582_edited.HEIC")}.");
    Require(
        caseSensitiveStamps.For("IMG_3582.JPG") == "aae=1279:20",
        $"Case-sensitive CompanionStamps must stamp only aae= on IMG_3582.JPG; got {caseSensitiveStamps.For("IMG_3582.JPG")}.");
  }

  /// <summary>
  /// A photo moved to a folder where another XMP file is beside it is read again; a photo moved with its XMP file is a
  /// move only. Either way it keeps its file copy.
  /// </summary>
  private static void AMovedPhotoWithAnotherSidecarIsReadAgain(string repoRoot)
  {
    using (var library = new Library())
    {
      var folder = library.Folder("moved");
      CompanionCorpus.PlantCameraJpeg(repoRoot, folder, "a/photo.jpg");
      CompanionCorpus.Copy(CompanionCorpus.Xmp(repoRoot), folder, "a/photo.xmp");
      CompanionCorpus.Touch(CompanionCorpus.Copy(CompanionCorpus.Xmp(repoRoot), folder, "b/photo.xmp"));
      library.ImportForMoves(folder);
      var ids = library.CopyAt("a/photo.jpg");

      File.Move(Path.Combine(folder, "a", "photo.jpg"), Path.Combine(folder, "b", "photo.jpg"));
      var moved = library.Import(folder);

      Require(moved.Count("moved") == 1 && library.Count($"discovered_files WHERE job_id = '{moved.JobId}'") == 1
          && library.Count($"discovered_files WHERE job_id = '{moved.JobId}' AND outcome = 'unfinished'") == 1,
          $"A photo moved beside another XMP file is a move that is read again; got {moved}.");
      Require(library.CopyAt("b/photo.jpg") == ids, "The moved photo keeps its file copy.");
      Require(StampOf(library, ids.FileCopyId) == ListedStamp(Path.Combine(folder, "b"), "photo.xmp", "xmp_stem"), "The stamp is the one of the XMP file at the new place.");
      Require(library.Import(folder).Items.Count == 0, "The next import runs nothing.");
    }

    using (var library = new Library())
    {
      var folder = library.Folder("moved-together");
      CompanionCorpus.PlantCameraJpeg(repoRoot, folder, "c/photo.jpg");
      CompanionCorpus.Copy(CompanionCorpus.Xmp(repoRoot), folder, "c/photo.xmp");
      library.ImportForMoves(folder);
      var ids = library.CopyAt("c/photo.jpg");

      Directory.CreateDirectory(Path.Combine(folder, "d"));
      File.Move(Path.Combine(folder, "c", "photo.jpg"), Path.Combine(folder, "d", "photo.jpg"));
      File.Move(Path.Combine(folder, "c", "photo.xmp"), Path.Combine(folder, "d", "photo.xmp"));
      var moved = library.Import(folder);

      Require(moved.Count("moved") == 1 && library.Count($"discovered_files WHERE job_id = '{moved.JobId}' AND outcome = 'moved'") == 1
          && library.Count($"discovered_files WHERE job_id = '{moved.JobId}' AND outcome = 'unfinished'") == 0,
          $"A photo moved with its XMP file is a move only; got {moved}.");
      Require(library.CopyAt("d/photo.jpg") == ids, "The moved photo keeps its file copy.");
    }
  }

  /// <summary>
  /// A photo that was missing and is found again is read again when its XMP file changed while it was gone, and is not
  /// read again when the XMP file is as it was.
  /// </summary>
  private static void AFoundAgainPhotoWithAChangedSidecarIsReadAgain(string repoRoot)
  {
    foreach (var xmpChanged in new[] { true, false })
    {
      using var library = new Library();
      var folder = library.Folder("again");
      var photo = CompanionCorpus.PlantCameraJpeg(repoRoot, folder, "photo.jpg");
      var xmp = CompanionCorpus.Copy(CompanionCorpus.Xmp(repoRoot), folder, "photo.xmp");
      library.Import(folder);
      var ids = library.CopyAt("photo.jpg");

      var away = Path.Combine(Directory.CreateDirectory(Path.Combine(library.Root, "away")).FullName, "photo.jpg");
      File.Move(photo, away);
      var gone = library.Import(folder);
      Require(gone.Count("missing") == 1, $"The photo that left the folder is missing; got {gone}.");

      File.Move(away, photo);
      if (xmpChanged)
      {
        CompanionCorpus.Touch(xmp);
      }

      var back = library.Import(folder);
      Require(back.Count("found_again") == 1, $"The photo is found again; got {back}.");
      if (xmpChanged)
      {
        Require(library.Count($"discovered_files WHERE job_id = '{back.JobId}'") == 1
            && library.Count($"discovered_files WHERE job_id = '{back.JobId}' AND outcome = 'unfinished' AND revision_id = '{library.ActiveRevision(ids.FileCopyId)}'") == 1,
            "A photo found again beside a changed XMP file is read again, with its active revision.");
        Require(StampOf(library, ids.FileCopyId) == ListedStamp(folder, "photo.xmp", "xmp_stem"), "The stamp is the one of the changed XMP file.");
      }
      else
      {
        Require(library.Count($"discovered_files WHERE job_id = '{back.JobId}'") == 0, "A photo found again beside the same XMP file is not read again.");
      }

      Require(library.CopyAt("photo.jpg") == ids, "The photo keeps its file copy.");
      Require(library.Import(folder).Items.Count == 0, "The next import runs nothing.");
    }
  }

  /// <summary>
  /// A photo whose new bytes wait as a pending revision runs again with that revision at each import; when its XMP file
  /// changed, it is recorded as run again so that the metadata reader reads the XMP file, and the stamp is the new one.
  /// </summary>
  private static void APendingPhotoWithAChangedSidecarIsReadAgain(string repoRoot)
  {
    using var library = new Library();
    var folder = library.Folder("pending");
    var path = WritePhoto(Path.Combine(folder, "photo.jpg"), "A");
    var xmp = CompanionCorpus.Copy(CompanionCorpus.Xmp(repoRoot), folder, "photo.xmp");
    library.Process(library.Import(folder));
    var ids = library.CopyAt("photo.jpg");

    WritePhoto(path, "A", extra: 40, modified: FileTime.AddMinutes(10));
    var changed = library.Import(folder);
    var pending = library.Scalar<string>($"SELECT id FROM file_copy_revisions WHERE file_copy_id = '{ids.FileCopyId}' AND seq = 2;");
    Require(changed.Count("changed") == 1 && library.RevisionState(pending) == "pending", $"The edited photo waits as a pending revision; got {changed}.");

    var same = library.Import(folder);
    Require(library.Count($"discovered_files WHERE job_id = '{same.JobId}' AND outcome = 'changed' AND revision_id = '{pending}'") == 1,
        "With the same XMP file, the pending revision runs again as a changed file.");

    CompanionCorpus.Touch(xmp);
    var read = library.Import(folder);
    Require(library.Count($"discovered_files WHERE job_id = '{read.JobId}'") == 1
        && library.Count($"discovered_files WHERE job_id = '{read.JobId}' AND outcome = 'unfinished' AND revision_id = '{pending}'") == 1,
        $"A pending photo beside a changed XMP file is run again with its pending revision, so that the XMP file is read; got {read}.");
    Require(StampOf(library, ids.FileCopyId) == ListedStamp(folder, "photo.xmp", "xmp_stem"), "The stamp is the one of the changed XMP file.");

    var next = library.Import(folder);
    Require(library.Count($"discovered_files WHERE job_id = '{next.JobId}' AND outcome = 'changed' AND revision_id = '{pending}'") == 1,
        "Once the changed XMP file was taken in, the pending revision runs again as a changed file only.");
  }

  /// <summary>The stored stamp of the files beside a file copy, or null when none is stored.</summary>
  private static string? StampOf(Library library, string fileCopyId) =>
      library.Rows($"SELECT stamp FROM companion_file_stamps WHERE file_copy_id = '{fileCopyId}';").SingleOrDefault();

  /// <summary>The stamp part of one file of a folder as a listing of the folder sees it.</summary>
  private static string ListedStamp(string folder, string name, string tag)
  {
    var entry = FileSystemListing.List(folder).Entries.Single(entry => entry.Name == name);
    return string.Create(CultureInfo.InvariantCulture, $"{tag}={entry.Size}:{entry.ModifiedTicks}");
  }
}
