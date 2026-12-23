using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// The scan reads the type of a new or changed file from its first bytes, on copies of files of the test corpora: a JPEG
/// named .dng is stored as a JPEG, a text named .jpg gets no file copy and is not read again until it changes, and a file
/// that is not read keeps its stored format.
/// </summary>
internal static partial class LibraryIdentityTests
{
  public static void RunTypeFromContent(string repoRoot)
  {
    foreach (var corpus in new[] { "import-10k", "standard", "extended-formats", "negative" })
    {
      TestResources.RequireCorpus(repoRoot, corpus);
    }

    TheScanTypesNewAndChangedFilesByTheirFirstBytes(repoRoot);
    AnAbsorbedSourceFolderLeavesItsFilesThatAreNotMediaToTheNewOne(repoRoot);
    AHeaderlessRawFileIsTakenInByItsName(repoRoot);
  }

  /// <summary>
  /// A first scan stores both JPEGs named .dng as JPEGs and takes in no text named .jpg; a second scan reads no file.
  /// A recorded text replaced by a photo is imported, one deleted with its folder is forgotten; a changed file takes the
  /// type of its new content, a moved one keeps its stored format unread, and a changed file whose new content is not
  /// media gets its pending revision with the format of its name.
  /// </summary>
  private static void TheScanTypesNewAndChangedFilesByTheirFirstBytes(string repoRoot)
  {
    var checks = new CountingContentCheck(MediaContentCheck.Of(MediaFormatCatalog.CreateDefault()));
    using var library = new Library { ContentCheck = checks };
    var folder = library.Folder("typed");
    var a = CopyCorpus(repoRoot, "import-10k", "photos/raw_pixls_us/dng/raw_pixls_us_dng_3978.dng", folder, "a.dng");
    var x = CopyCorpus(repoRoot, "import-10k", "photos/raw_pixls_us/dng/raw_pixls_us_dng_3839.dng", folder, "x.dng");
    var b = CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg", folder, "b.jpg");
    CopyCorpus(repoRoot, "negative", PlainText, folder, "y.jpg");
    CopyCorpus(repoRoot, "negative", PlainText, folder, "sub/n.jpg");
    CopyCorpus(repoRoot, "negative", "photos/minnex_fixtures/negative/zero_byte.jpg", folder, "z.jpg");

    var first = library.ImportForMoves(folder);
    var formats = library.Rows("SELECT relative_path || '=' || file_format FROM file_copies ORDER BY relative_path;");
    Require(formats.SequenceEqual(new[] { "a.dng=jpg", "b.jpg=jpg", "x.dng=jpg", "z.jpg=jpg" }, StringComparer.Ordinal),
        $"The JPEGs named .dng are stored as JPEGs and the texts named .jpg get no file copy; got {string.Join(", ", formats)}.");
    Require(library.Scalar<string>($"SELECT file_format FROM discovered_files WHERE job_id = '{first.JobId}' AND relative_path = 'a.dng';") == "jpg"
        && FormatOfItem(first, a) == "jpg",
        "The discovered file and the work item of the JPEG named .dng carry the format jpg.");
    Require(library.Count("minnex_items") == 4 && library.Count($"discovered_files WHERE job_id = '{first.JobId}'") == 4 && first.Items.Count == 4
        && !first.Items.Any(item => item.FilePath!.EndsWith("y.jpg", StringComparison.Ordinal) || item.FilePath.EndsWith("n.jpg", StringComparison.Ordinal)),
        $"The texts get no minnex item, discovered file or work item; got {first}.");
    Require(NotMediaRows(library).SequenceEqual(new[] { "sub/n.jpg", "y.jpg" }, StringComparer.Ordinal), $"Both texts are recorded; got {string.Join(", ", NotMediaRows(library))}.");
    Require(checks.Count == 5, $"The first scan reads the first bytes of every file but the empty one; read {checks.Count}.");
    Require(first.Count("checked") == 6 && first.Count("new") == 4 && first.Warnings.Contains("zero_byte_file"), $"The first scan checks six files, four new, and warns about the empty one; got {first}.");

    checks.Count = 0;
    var second = library.Import(folder);
    Require(checks.Count == 0 && second.Items.Count == 0 && second.Count("checked") == 6 && second.Count("unchanged") == 4,
        $"A second scan of the unchanged folder reads no file, the recorded texts included, and has no work; read {checks.Count}, got {second}.");

    CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000350148.jpg", folder, "y.jpg");
    library.Import(folder);
    Require(library.Rows("SELECT file_format FROM file_copies WHERE relative_path = 'y.jpg';").SequenceEqual(new[] { "jpg" }, StringComparer.Ordinal)
        && NotMediaRows(library).SequenceEqual(new[] { "sub/n.jpg" }, StringComparer.Ordinal),
        $"A recorded text replaced by a photo is a new file copy, and its record is gone; left {string.Join(", ", NotMediaRows(library))}.");

    Directory.Delete(Path.Combine(folder, "sub"), recursive: true);
    library.Import(folder);
    Require(library.Count("not_media_files") == 0, "A recorded text whose folder is deleted leaves no record.");

    var bCopy = library.CopyAt("b.jpg");
    Overwrite(b, Corpus(repoRoot, "extended-formats", OtherMediaType));
    var changed = library.Import(folder);
    Require(changed.Count("changed") == 1
        && library.Scalar<string>($"SELECT file_format FROM file_copies WHERE id = '{bCopy.FileCopyId}';") == "bmp"
        && library.Scalar<string>($"SELECT outcome || '=' || file_format FROM discovered_files WHERE job_id = '{changed.JobId}' AND file_copy_id = '{bCopy.FileCopyId}';") == "changed=bmp",
        $"A changed file whose content is another media type takes that type; got {changed}.");

    var aCopy = library.CopyAt("a.dng");
    var renamed = Path.Combine(folder, "a2.dng");
    File.Move(a, renamed);
    checks.Count = 0;
    var moved = library.Import(folder);
    Require(moved.Count("moved") == 1 && library.CopyAt("a2.dng") == aCopy
        && library.Scalar<string>($"SELECT file_format FROM file_copies WHERE id = '{aCopy.FileCopyId}';") == "jpg"
        && library.Scalar<string>($"SELECT file_format FROM discovered_files WHERE job_id = '{moved.JobId}' AND file_copy_id = '{aCopy.FileCopyId}';") == "jpg"
        && FormatOfItem(moved, renamed) == "jpg"
        && checks.Count == 0,
        $"A moved file keeps its stored format unread, in its file copy, discovered file and work item; read {checks.Count}, got {moved}.");

    var away = Path.Combine(library.Root, "away.dng");
    File.Move(renamed, away);
    library.Import(folder);
    File.Move(away, renamed);
    checks.Count = 0;
    var foundAgain = library.Import(folder);
    Require(foundAgain.Count("found_again") == 1 && checks.Count == 0
        && library.Scalar<string>($"SELECT state || '=' || file_format FROM file_copies WHERE id = '{aCopy.FileCopyId}';") == "present=jpg",
        $"A file found again keeps its stored format unread; read {checks.Count}, got {foundAgain}.");

    var xCopy = library.CopyAt("x.dng");
    Overwrite(x, Corpus(repoRoot, "negative", PlainText));
    var notMedia = library.Import(folder);
    Require(library.Scalar<string>($"SELECT outcome FROM discovered_files WHERE job_id = '{notMedia.JobId}' AND file_copy_id = '{xCopy.FileCopyId}';") == "changed"
        && library.Count($"file_copy_revisions WHERE file_copy_id = '{xCopy.FileCopyId}' AND state = 'pending'") == 1
        && library.Scalar<string>($"SELECT file_format FROM file_copies WHERE id = '{xCopy.FileCopyId}';") == "dng"
        && library.Count("not_media_files") == 0,
        $"A stored file whose new content is not media gets its pending revision and the format of its name, and is not recorded; got {notMedia}.");

    using var byName = new Library();
    var named = byName.Folder("named");
    CopyCorpus(repoRoot, "negative", PlainText, named, "y.jpg");
    byName.Import(named);
    Require(byName.Count("file_copies WHERE relative_path = 'y.jpg'") == 1 && byName.Count("not_media_files") == 0, "A scan that reads no content takes the text named .jpg in by its name.");
  }

  /// <summary>
  /// A folder whose text named .jpg was recorded is absorbed by its parent: the absorbed source folder's record goes, and
  /// the parent's scan records the file again under its own path.
  /// </summary>
  private static void AnAbsorbedSourceFolderLeavesItsFilesThatAreNotMediaToTheNewOne(string repoRoot)
  {
    using var library = new Library { ContentCheck = MediaContentCheck.Of(MediaFormatCatalog.CreateDefault()) };
    var parent = library.Folder("parent");
    var inner = Path.Combine(parent, "inner");
    CopyCorpus(repoRoot, "negative", PlainText, inner, "plain_text.jpg");
    library.Import(inner);
    var absorbed = library.Scalar<string>("SELECT source_folder_id FROM not_media_files;");

    library.Import(parent);

    var rows = library.Rows("SELECT source_folder_id || '|' || relative_path FROM not_media_files;");
    var into = library.Scalar<string>("SELECT id FROM source_folders WHERE retired_into_id IS NULL;");
    Require(rows.SequenceEqual(new[] { $"{into}|inner/plain_text.jpg" }, StringComparer.Ordinal) && into != absorbed,
        $"The absorbed source folder keeps no record and the parent records the text again; got {string.Join(", ", rows)}.");

    File.Delete(Path.Combine(inner, "plain_text.jpg"));
    library.Import(parent);
    Require(library.Count("not_media_files") == 0, "A recorded text that is deleted from a listed folder leaves no record.");
  }

  /// <summary>A RAW file without a header under a RAW name is taken in by its name, with the format of its name.</summary>
  private static void AHeaderlessRawFileIsTakenInByItsName(string repoRoot)
  {
    using var library = new Library { ContentCheck = MediaContentCheck.Of(MediaFormatCatalog.CreateDefault()) };
    var folder = library.Folder("headerless");
    CopyCorpus(repoRoot, "import-10k", "photos/raw_pixls_us/mrw/raw_pixls_us_mrw_373.mrw", folder, "dimage.mrw");
    var scan = library.Import(folder);
    Require(scan.Count("new") == 1 && library.Rows("SELECT file_format FROM file_copies;").SequenceEqual(new[] { "mrw" }, StringComparer.Ordinal) && library.Count("not_media_files") == 0,
        $"A headerless RAW file is a new file copy with its format mrw; got {scan}.");
  }

  private const string PlainText = "photos/minnex_fixtures/negative/plain_text.jpg";

  /// <summary>A real photo of another media type than JPEG that the corpus holds.</summary>
  private const string OtherMediaType = "photos/imagemagick/PerlMagick/t/input.bmp";

  private static string Corpus(string repoRoot, string corpus, string relativePath) =>
      Path.Combine(repoRoot, "testdata", "corpora", corpus, relativePath);

  private static string CopyCorpus(string repoRoot, string corpus, string relativePath, string folder, string name)
  {
    var target = Path.Combine(folder, name);
    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
    File.Copy(Corpus(repoRoot, corpus, relativePath), target, overwrite: true);
    File.SetLastWriteTimeUtc(target, DateTime.UtcNow);
    return target;
  }

  /// <summary>Writes other bytes into a file at its path, with a new modification time, so the scan finds it changed.</summary>
  private static void Overwrite(string path, string source)
  {
    File.WriteAllBytes(path, File.ReadAllBytes(source));
    File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
  }

  private static IReadOnlyList<string> NotMediaRows(Library library) => library.Rows("SELECT relative_path FROM not_media_files ORDER BY relative_path;");

  private static string? FormatOfItem(Scan scan, string path) =>
      scan.Items.SingleOrDefault(item => item.FilePath is { } itemPath && string.Equals(Path.GetFullPath(itemPath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
          ?.OutputFields?[PipelineReferenceStages.FileFormatField.Value];

  /// <summary>Counts the files whose first bytes a scan reads.</summary>
  private sealed class CountingContentCheck(IMediaContentCheck inner) : IMediaContentCheck
  {
    public int Count { get; set; }

    public MediaContentVerdict Check(string absolutePath, string fileFormat)
    {
      Count++;
      return inner.Check(absolutePath, fileFormat);
    }
  }
}
