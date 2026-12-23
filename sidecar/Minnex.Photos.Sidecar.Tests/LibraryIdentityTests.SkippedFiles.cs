using System.Text;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// The scan counts every file it skips by normalized extension (number and total bytes) and counts
/// all files below skipped folders at every depth without reading file content or emitting warnings.
/// </summary>
internal static partial class LibraryIdentityTests
{
  public static void RunSkippedFiles(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    TestResources.RequireCorpus(repoRoot, "negative");

    TheScanCountsTheFilesItSkippedByKindAndTheFilesInSkippedFolders(repoRoot);
    CompanionBackedDotPrefixedMediaAndMatchedSidecars(repoRoot);
    MediaContentCheckDescribesNonMediaReasons();
    TheKindOfANameIgnoresLetterCase();
    LinksAndNonSkippedExcludedFoldersFollowSkipBoundaries(repoRoot);
    Console.WriteLine("Skipped files identity tests passed.");
  }

  private static void TheScanCountsTheFilesItSkippedByKindAndTheFilesInSkippedFolders(string repoRoot)
  {
    var checks = new CountingContentCheck(MediaContentCheck.Of(MediaFormatCatalog.CreateDefault()));
    using var library = new Library { ContentCheck = checks };
    var folder = library.Folder("skipped");

    var aPath = CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg", folder, "a.jpg");
    var yPath = CopyCorpus(repoRoot, "negative", PlainText, folder, "y.jpg");
    var aSize = new FileInfo(aPath).Length;
    var ySize = new FileInfo(yPath).Length;

    WriteBytes(folder, "notes.txt", Encoding.UTF8.GetBytes("not media"));
    WriteBytes(folder, "sub/READ.TXT", Encoding.UTF8.GetBytes("hello"));
    WriteBytes(folder, "photo.xmp", new byte[20]);
    WriteBytes(folder, "README", new byte[7]);
    CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg", folder, ".hidden.jpg");
    WriteBytes(folder, ".cache/x/1.bin", new byte[3]);
    WriteBytes(folder, ".cache/x/2.bin", new byte[3]);
    CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg", folder, "Catalog Previews.lrdata/0/p.jpg");
    CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg", folder, "@eaDir/a.jpg/SYNOPHOTO_THUMB_S.jpg");
    CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg", folder, ".picasaoriginals/b.jpg");

    var first = library.Import(folder);

    RequireMap(
        first.LabelsOf("skipped_files"),
        new Dictionary<string, long>(StringComparer.Ordinal) { ["txt"] = 2, ["xmp"] = 1, ["."] = 1 },
        "First scan skipped_files");
    RequireMap(
        first.LabelsOf("skipped_bytes"),
        new Dictionary<string, long>(StringComparer.Ordinal) { ["txt"] = 14, ["xmp"] = 20, ["."] = 7 },
        "First scan skipped_bytes");
    Require(first.Count("hidden_files") == 1 && first.Count("hidden_bytes") == aSize,
        $"First scan counts .hidden.jpg in hidden_files ({aSize} bytes); got {first.Count("hidden_files")} / {first.Count("hidden_bytes")}.");
    Require(first.Count("not_media_files") == 1 && first.Count("not_media_bytes") == ySize,
        $"First scan counts y.jpg in not_media_files ({ySize} bytes); got {first.Count("not_media_files")} / {first.Count("not_media_bytes")}.");
    Require(first.Count("companion_sidecars") == 0, $"Unmatched photo.xmp does not count as companion_sidecars; got {first.Count("companion_sidecars")}.");
    Require(first.Count("in_skipped_folders") == 4, $"First scan counts 4 files in skipped folders; got {first.Count("in_skipped_folders")}.");

    var notMediaReasons = library.Rows("SELECT relative_path || '|' || reason FROM not_media_files ORDER BY relative_path;");
    Require(notMediaReasons.SequenceEqual(new[] { "y.jpg|Plain text" }, StringComparer.Ordinal),
        $"not_media_files stores plain-language reason for y.jpg; got {string.Join(", ", notMediaReasons)}.");

    var copies = library.Rows("SELECT relative_path FROM file_copies ORDER BY relative_path;");
    Require(copies.SequenceEqual(new[] { ".picasaoriginals/b.jpg", "a.jpg" }, StringComparer.Ordinal),
        $"Only a.jpg and .picasaoriginals/b.jpg get file copies; got {string.Join(", ", copies)}.");
    Require(library.Count($"discovered_files WHERE job_id = '{first.JobId}'") == 2 && first.Items.Count == 2,
        $"No skipped file gets a discovered file or work item; got {first}.");
    Require(first.Warnings.Count == 0, $"Skipped files and skipped folders emit no warning; got {string.Join(", ", first.Warnings)}.");

    // Second scan of unchanged folder reads no file content and gives the same grouped counts.
    checks.Count = 0;
    var second = library.Import(folder);
    Require(checks.Count == 0, $"Second scan of unchanged folder reads no file content; read {checks.Count}.");
    RequireMap(
        second.LabelsOf("skipped_files"),
        new Dictionary<string, long>(StringComparer.Ordinal) { ["txt"] = 2, ["xmp"] = 1, ["."] = 1 },
        "Second scan skipped_files");
    RequireMap(
        second.LabelsOf("skipped_bytes"),
        new Dictionary<string, long>(StringComparer.Ordinal) { ["txt"] = 14, ["xmp"] = 20, ["."] = 7 },
        "Second scan skipped_bytes");
    Require(second.Count("hidden_files") == 1 && second.Count("hidden_bytes") == aSize,
        $"Second scan preserves hidden_files; got {second.Count("hidden_files")} / {second.Count("hidden_bytes")}.");
    Require(second.Count("not_media_files") == 1 && second.Count("not_media_bytes") == ySize,
        $"Second scan preserves not_media_files; got {second.Count("not_media_files")} / {second.Count("not_media_bytes")}.");
    Require(second.Count("in_skipped_folders") == 4, $"Second scan keeps in_skipped_folders = 4; got {second.Count("in_skipped_folders")}.");
    Require(second.Items.Count == 0 && second.Warnings.Count == 0, $"Second scan emits no items and no warnings; got {second}.");

    // Scan with includeHidden: true takes .hidden.jpg in, walks .cache (counting 2 .bin files as skipped), leaves 2 files in system/preview folders.
    var withHidden = library.Import(new DiscoveryWalkOptions(FollowSymlinks: true, IncludeHidden: true), folder);
    var copiesAfterHidden = library.Rows("SELECT relative_path FROM file_copies ORDER BY relative_path;");
    Require(copiesAfterHidden.SequenceEqual(new[] { ".hidden.jpg", ".picasaoriginals/b.jpg", "a.jpg" }, StringComparer.Ordinal),
        $"With includeHidden true, .hidden.jpg gets a file copy; got {string.Join(", ", copiesAfterHidden)}.");
    RequireMap(
        withHidden.LabelsOf("skipped_files"),
        new Dictionary<string, long>(StringComparer.Ordinal) { ["txt"] = 2, ["bin"] = 2, ["xmp"] = 1, ["."] = 1 },
        "includeHidden skipped_files");
    Require(withHidden.Count("hidden_files") == 0, $"With includeHidden true, hidden_files is 0; got {withHidden.Count("hidden_files")}.");
    Require(withHidden.Count("not_media_files") == 1, $"With includeHidden true, y.jpg stays in not_media_files; got {withHidden.Count("not_media_files")}.");
    Require(withHidden.Count("in_skipped_folders") == 2, $"With includeHidden true, only preview store and system folder files stay in in_skipped_folders; got {withHidden.Count("in_skipped_folders")}.");
  }

  private static void CompanionBackedDotPrefixedMediaAndMatchedSidecars(string repoRoot)
  {
    using var library = new Library { ContentCheck = MediaContentCheck.Of(MediaFormatCatalog.CreateDefault()) };
    var folder = library.Folder("companions");

    // Companion-backed dot-prefixed media (e.g. osxphotos / Photos exports) imported even when IncludeHidden is false.
    CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg", folder, ".filtered-abc.jpg");
    WriteBytes(folder, ".filtered-abc.jpg.osxphotos.json", Encoding.UTF8.GetBytes("{\"uuid\":\"1\"}"));
    CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg", folder, ".albumtemp.jpg");
    WriteBytes(folder, ".albumtemp.jpg.xmp", Encoding.UTF8.GetBytes("<x:xmpmeta/>"));

    // Regular photo with same-folder sidecars and meta/<stem>.json sidecar.
    CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg", folder, "IMG_0001.JPG");
    WriteBytes(folder, "IMG_0001.JPG.xmp", Encoding.UTF8.GetBytes("<x:xmpmeta/>"));
    WriteBytes(folder, "IMG_0001.AAE", Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><plist/>"));
    WriteBytes(folder, "meta/IMG_0001.json", Encoding.UTF8.GetBytes("{\"id\":\"1\"}"));

    // Unmatched sidecar stays in skipped_files.
    WriteBytes(folder, "stray.json", Encoding.UTF8.GetBytes("{\"stray\":true}"));

    // Negative cases: AppleDouble ._*, dot-prefixed file without sidecar, hidden folder.
    var appleDoubleBytes = new byte[] { 0x00, 0x05, 0x16, 0x07, 0x00, 0x02, 0x00, 0x00 };
    WriteBytes(folder, "._IMG_0001.JPG", appleDoubleBytes);
    WriteBytes(folder, "._IMG_0001.JPG.xmp", Encoding.UTF8.GetBytes("<x:xmpmeta/>"));
    CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg", folder, ".orphan-dot.jpg");
    CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg", folder, ".hidden-dir/inside.jpg");
    WriteBytes(folder, ".hidden-dir/inside.jpg.xmp", Encoding.UTF8.GetBytes("<x:xmpmeta/>"));

    // XML plist saved with .HEIC extension goes to not_media_files with plain-language reason.
    var plistBytes = Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\"><dict/></plist>");
    WriteBytes(folder, "IMG_0080-edited.HEIC", plistBytes);

    var scan = library.Import(folder);
    var copies = library.Rows("SELECT relative_path FROM file_copies ORDER BY relative_path;");
    Require(copies.SequenceEqual(new[] { ".albumtemp.jpg", ".filtered-abc.jpg", "IMG_0001.JPG" }, StringComparer.Ordinal),
        $"Companion-backed dot-prefixed media are imported while ._*, orphan dot-files, hidden folders, and plist HEIC are excluded; got {string.Join(", ", copies)}.");

    // 5 matched companion sidecars: .filtered-abc.jpg.osxphotos.json, .albumtemp.jpg.xmp, IMG_0001.JPG.xmp, IMG_0001.AAE, meta/IMG_0001.json.
    Require(scan.Count("companion_sidecars") == 5,
        $"Expected 5 matched companion sidecars; got {scan.Count("companion_sidecars")}.");
    // Only stray.json counts in skipped_files (matched sidecars, hidden files, and not-media files stay out).
    RequireMap(
        scan.LabelsOf("skipped_files"),
        new Dictionary<string, long>(StringComparer.Ordinal) { ["json"] = 1 },
        "Companion scan skipped_files");
    // Hidden files: ._IMG_0001.JPG, ._IMG_0001.JPG.xmp, .orphan-dot.jpg = 3.
    Require(scan.Count("hidden_files") == 3,
        $"Expected 3 skipped hidden files (._IMG_0001.JPG, ._IMG_0001.JPG.xmp, .orphan-dot.jpg); got {scan.Count("hidden_files")}.");
    Require(scan.Count("in_skipped_folders") == 2,
        $"Expected 2 files in .hidden-dir; got {scan.Count("in_skipped_folders")}.");
    Require(scan.Count("not_media_files") == 1 && scan.Count("not_media_bytes") == plistBytes.Length,
        $"Expected 1 not_media file ({plistBytes.Length} bytes); got {scan.Count("not_media_files")} / {scan.Count("not_media_bytes")}.");

    // Verify digest surfaces companionSidecars, notMedia items with reason, hiddenFiles, and other kinds.
    var digest = new ImportDigestService(library.DatabasePath).Tallies(scan.JobId)!;
    var skippedFiles = digest["skippedFiles"]!.AsObject();
    Require(skippedFiles["companionSidecars"]!.GetValue<long>() == 5, "digest.skippedFiles.companionSidecars should be 5.");
    Require(skippedFiles["hiddenFiles"]!["count"]!.GetValue<long>() == 3, "digest.skippedFiles.hiddenFiles.count should be 3.");
    var notMedia = skippedFiles["notMedia"]!.AsObject();
    Require(notMedia["count"]!.GetValue<long>() == 1, "digest.skippedFiles.notMedia.count should be 1.");
    var notMediaItems = notMedia["items"]!.AsArray();
    Require(notMediaItems.Count == 1
        && notMediaItems[0]!["relativePath"]!.GetValue<string>() == "IMG_0080-edited.HEIC"
        && notMediaItems[0]!["reason"]!.GetValue<string>() == "XML / plist text",
        $"digest.skippedFiles.notMedia.items should include IMG_0080-edited.HEIC with XML / plist text; got {notMediaItems.ToJsonString()}.");

    // DiscoveryFileWalker agrees on companion-backed dot-prefixed media.
    var walked = new DiscoveryFileWalker().Walk(folder, new DiscoveryWalkOptions(FollowSymlinks: true, IncludeHidden: false))
        .Where(ev => ev.File is not null)
        .Select(ev => ev.File!.RelativePath)
        .OrderBy(path => path, StringComparer.Ordinal)
        .ToArray();
    Require(walked.SequenceEqual(new[] { ".albumtemp.jpg", ".filtered-abc.jpg", "IMG_0001.JPG", "IMG_0080-edited.HEIC" }, StringComparer.Ordinal),
        $"DiscoveryFileWalker includes companion-backed dot-prefixed media and skips ._* / orphan dot files; got {string.Join(", ", walked)}.");
  }

  private static void MediaContentCheckDescribesNonMediaReasons()
  {
    Require(MediaContentCheck.DescribeNonMedia(ReadOnlySpan<byte>.Empty, 0) == "Empty file", "Empty file reason.");
    Require(MediaContentCheck.DescribeNonMedia(new byte[] { 0x00, 0x05, 0x16, 0x07, 0x00 }, 5) == "AppleDouble metadata stub", "AppleDouble reason.");
    Require(MediaContentCheck.DescribeNonMedia("bplist00\x01\x02"u8, 10) == "Binary plist data", "Binary plist reason.");
    Require(MediaContentCheck.DescribeNonMedia("<?xml version=\"1.0\"?><plist/>"u8, 29) == "XML / plist text", "XML plist reason.");
    Require(MediaContentCheck.DescribeNonMedia("<!DOCTYPE html><html></html>"u8, 28) == "HTML document", "HTML document reason.");
    Require(MediaContentCheck.DescribeNonMedia("{\"error\":true}"u8, 14) == "JSON text", "JSON text reason.");
    Require(MediaContentCheck.DescribeNonMedia("hello world\n"u8, 12) == "Plain text", "Plain text reason.");
    Require(MediaContentCheck.DescribeNonMedia(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x00, 0x01 }, 6) == MediaContentCheck.DefaultNonMediaReason, "Binary fallback reason.");
  }

  private static void TheKindOfANameIgnoresLetterCase()
  {
    var cases = new[]
    {
      ("notes.TXT", "txt"),
      (".DS_Store", "."),
      (".hidden.jpg", "jpg"),
      ("README", "."),
      ("archive.tar.gz", "gz"),
      ("foo.", "."),
      ("..", "."),
      ("foo. ", "."),
    };
    foreach (var (name, expected) in cases)
    {
      var actual = ScanTally.KindOf(name);
      Require(actual == expected, $"ScanTally.KindOf(\"{name}\") expected \"{expected}\", got \"{actual}\".");
    }
  }

  private static void LinksAndNonSkippedExcludedFoldersFollowSkipBoundaries(string repoRoot)
  {
    using var library = new Library { ContentCheck = MediaContentCheck.Of(MediaFormatCatalog.CreateDefault()) };
    var folder = library.Folder("boundaries");
    var outside = library.Folder("outside");

    CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg", folder, "a.jpg");
    WriteBytes(folder, "empty.log", Array.Empty<byte>());
    var outsidePhoto = CopyCorpus(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg", outside, "target.jpg");
    WriteBytes(outside, "deep/file.txt", Encoding.UTF8.GetBytes("outside"));

    // Unfollowed directory link (junction) is NOT a skipped folder and must NOT increment in_skipped_folders.
    CreateJunction(Path.Combine(folder, "linked-dir"), outside);

    // Optional file symlinks (supported on POSIX and Windows with Developer Mode / symlink privileges).
    var linkedPhoto = Path.Combine(folder, "linked.jpg");
    var brokenPhoto = Path.Combine(folder, "broken.jpg");
    var createdFileLinks = TryCreateFileSymbolicLink(linkedPhoto, outsidePhoto)
        && TryCreateFileSymbolicLink(brokenPhoto, Path.Combine(outside, "does-not-exist.jpg"));

    var noLinks = library.Import(new DiscoveryWalkOptions(FollowSymlinks: false, IncludeHidden: false), folder);
    Require(noLinks.Count("in_skipped_folders") == 0,
        $"An unfollowed folder link is not a skipped folder and contributes 0 to in_skipped_folders; got {noLinks.Count("in_skipped_folders")}.");
    Require(noLinks.LabelCount("skipped_files", "log") == 1 && noLinks.LabelCount("skipped_bytes", "log") == 0,
        "A zero-byte skipped file records skipped_files without a non-zero skipped_bytes row.");
    Require(noLinks.Warnings.Count == 0, $"Unfollowed links emit no warning; got {string.Join(", ", noLinks.Warnings)}.");
    if (createdFileLinks)
    {
      Require(noLinks.LabelCount("skipped_files", "jpg") == 2,
          $"With followSymlinks off, both unfollowed file links count as skipped .jpg files; got {noLinks.LabelCount("skipped_files", "jpg")}.");

      var withLinks = library.Import(new DiscoveryWalkOptions(FollowSymlinks: true, IncludeHidden: false), folder);
      Require(withLinks.Warnings.Contains("broken_symlink"), "A broken symlink with followSymlinks on emits broken_symlink.");
      Require(withLinks.LabelCount("skipped_files", "jpg") == 0,
          $"A broken symlink emits a warning and is NOT counted as a skipped file; got {withLinks.LabelCount("skipped_files", "jpg")}.");
    }
  }

  private static bool TryCreateFileSymbolicLink(string linkPath, string targetPath)
  {
    try
    {
      File.CreateSymbolicLink(linkPath, targetPath);
      return true;
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
    {
      return false;
    }
  }

  private static void WriteBytes(string folder, string relativePath, byte[] bytes)
  {
    var full = Path.Combine(folder, relativePath);
    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
    File.WriteAllBytes(full, bytes);
  }

  private static void RequireMap(IReadOnlyDictionary<string, long> actual, IReadOnlyDictionary<string, long> expected, string label)
  {
    var actualSorted = actual.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}").ToArray();
    var expectedSorted = expected.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}").ToArray();
    Require(actualSorted.SequenceEqual(expectedSorted, StringComparer.Ordinal),
        $"{label}: expected [{string.Join(", ", expectedSorted)}], got [{string.Join(", ", actualSorted)}].");
  }
}
