using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The export preview on the engine, of libraries imported from the test corpora without models: its folders one level
/// at a time, the files of one folder, the files found by a part of their path, the kinds and pairs of the files, the
/// photos left out, the files already in the target folder, the space of the target drive, the refusals of its reads,
/// and its index at the size of a large library.
/// </summary>
internal static class ExportPreviewTests
{
  private const string Holidays = "photos/inria_holidays/holidays";
  private const string Raw = "photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.ARW";

  public static async Task RunAsync(string repoRoot)
  {
    foreach (var corpus in new[] { "retrieval", "standard", "realworld", "extended-formats" })
    {
      TestResources.RequireCorpus(repoRoot, corpus);
    }

    ALivePhotoIsAPairAndADamagedPhotoIsLeftOut(repoRoot);
    await Task.WhenAll(
        GoalFolder.UseAsync("preview-retrieval", root => FoldersFilesAndFindAsync(repoRoot, root)),
        GoalFolder.UseAsync("preview-standard", root => KindsPairsSpaceAndFilesAlreadyThereAsync(repoRoot, root)),
        GoalFolder.UseAsync("preview-left-out", root => APhotoWithADamagedFileIsLeftOutAsync(repoRoot, root)));
  }

  /// <summary>
  /// The preview on a library of Standard corpus photos, with no engine: the target folder read only where the write
  /// stage writes, a page with a row for every file it counts, and no staged file left in the temporary folder.
  /// </summary>
  public static void RunTargetChecks(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    var failed = new List<string>();
    foreach (var check in new Action<string>[] { AFolderOutsideTheTargetOrBehindALinkIsNeverCompared, APageHasARowForEveryFileItCounts, AStagedFileThatCouldNotBeDeletedIsDeletedLater, ASidecarAlreadyThereIsComparedByTheRuleOfTheWriteStage, AlreadyThereRespectsEmbedMetadataOption, DerivativeEditedVersionPreviewAndTargetCheckDoNotCrash })
    {
      try
      {
        check(repoRoot);
      }
      catch (InvalidOperationException ex)
      {
        failed.Add($"{check.Method.Name}: {ex.Message}");
      }
    }

    Require(failed.Count == 0, string.Join(" | ", failed));
  }

  /// <summary>
  /// A photo whose folder is outside the target folder and one whose folder is behind a junction in it, each with the
  /// same file already there: neither is already there, as the write stage writes neither; a photo in a plain folder is.
  /// </summary>
  private static void AFolderOutsideTheTargetOrBehindALinkIsNeverCompared(string repoRoot)
  {
    using var setup = new TargetPreview(repoRoot);
    setup.AddPhoto("outside", "a/000000540502.jpg", "outside", "../outside");
    setup.AddPhoto("linked", "b/000000540502.jpg", "linked", "2019/june");
    setup.AddPhoto("plain", "c/000000540502.jpg", "plain", "kept");
    var target = setup.Target();
    var source = Path.Combine(setup.Library.PhotosRoot, "a", "000000540502.jpg");
    var outside = Path.GetFullPath(Path.Combine(target, "..", "outside"));
    Directory.CreateDirectory(outside);
    File.Copy(source, Path.Combine(outside, "outside.jpg"));
    var behind = Path.Combine(Path.GetDirectoryName(target)!, "behind");
    Directory.CreateDirectory(Path.Combine(behind, "june"));
    File.Copy(source, Path.Combine(behind, "june", "linked.jpg"));
    Directory.CreateDirectory(Path.Combine(target, "kept"));
    File.Copy(source, Path.Combine(target, "kept", "plain.jpg"));
    var link = Path.Combine(target, "2019");
    ExportStageTests.CreateJunction(link, behind);
    try
    {
      var preview = setup.Make(new NoExportFileWriter());
      Require(preview["alreadyThere"]!["files"]!.GetValue<long>() == 1 && preview["alreadyThere"]!["bytes"]!.GetValue<long>() == new FileInfo(source).Length,
          $"Only the file in the plain folder is already there: {preview["alreadyThere"]!.ToJsonString()}.");
    }
    finally
    {
      Directory.Delete(link);
    }

    Console.WriteLine("  Export preview target check: a folder outside the target folder and one behind a junction are never compared; a plain folder is.");
  }

  /// <summary>
  /// A file and its sidecar already in the target folder, each with the content the export writes: both are already
  /// there, the sidecar with no bytes; a sidecar with other content beside a file that is the same is not.
  /// </summary>
  private static void ASidecarAlreadyThereIsComparedByTheRuleOfTheWriteStage(string repoRoot)
  {
    using var setup = new TargetPreview(repoRoot);
    setup.AddPhoto("same", "a/000000540502.jpg", "same", "kept");
    setup.AddPhoto("other", "b/000000540502.jpg", "other", "kept");
    var target = setup.Target();
    var source = Path.Combine(setup.Library.PhotosRoot, "a", "000000540502.jpg");
    Directory.CreateDirectory(Path.Combine(target, "kept"));
    File.Copy(source, Path.Combine(target, "kept", "same.jpg"));
    File.WriteAllText(Path.Combine(target, "kept", "same.jpg.xmp"), TextWriter.TextOf("same.jpg"));
    File.Copy(source, Path.Combine(target, "kept", "other.jpg"));
    File.WriteAllText(Path.Combine(target, "kept", "other.jpg.xmp"), "another sidecar");

    var preview = setup.Make(new TextWriter());
    Require(preview["files"]!.GetValue<int>() == 4 && preview["alreadyThere"]!["files"]!.GetValue<long>() == 3 && preview["alreadyThere"]!["bytes"]!.GetValue<long>() == 2 * new FileInfo(source).Length,
        $"Both files and the one sidecar with the content the export writes are already there: {preview["alreadyThere"]!.ToJsonString()}.");
    Require(Kinds(preview) == "JPEG 2, XMP 2", $"The sidecars are files of the kind XMP: {Kinds(preview)}.");
    Console.WriteLine("  Export preview sidecars: a sidecar already there with the content the export writes is kept, one with other content is not.");
  }

  /// <summary>
  /// Preview alreadyThere comparison passes <see cref="ExportWriteOptions.EmbedMetadataInFiles"/> to the writer: a copy
  /// matching raw source bytes is already there when embedMetadataInFiles is false, and is not already there when
  /// embedMetadataInFiles is true and embedding changes bytes (and vice versa).
  /// </summary>
  private static void AlreadyThereRespectsEmbedMetadataOption(string repoRoot)
  {
    using var setup = new TargetPreview(repoRoot);
    setup.AddPhoto("same", "a/000000540502.jpg", "same", "kept");
    var target = setup.Target();
    var source = Path.Combine(setup.Library.PhotosRoot, "a", "000000540502.jpg");
    Directory.CreateDirectory(Path.Combine(target, "kept"));
    var targetFile = Path.Combine(target, "kept", "same.jpg");
    File.Copy(source, targetFile);
    File.WriteAllText(targetFile + ".xmp", TextWriter.TextOf("same.jpg"));

    var writer = new EmbeddingMarkerWriter();
    var untouched = setup.Make(writer, embedMetadataInFiles: false);
    Require(untouched["alreadyThere"]!["files"]!.GetValue<long>() == 2,
        $"With embedMetadataInFiles false, untouched bytes and sidecar are both already there: {untouched["alreadyThere"]!.ToJsonString()}.");

    var embeddedMismatch = setup.Make(writer, embedMetadataInFiles: true);
    Require(embeddedMismatch["alreadyThere"]!["files"]!.GetValue<long>() == 1,
        $"With embedMetadataInFiles true, untouched bytes on disk do not match embedded output (only sidecar matches): {embeddedMismatch["alreadyThere"]!.ToJsonString()}.");

    File.AppendAllBytes(targetFile, EmbeddingMarkerWriter.Marker);
    var embeddedMatch = setup.Make(writer, embedMetadataInFiles: true);
    Require(embeddedMatch["alreadyThere"]!["files"]!.GetValue<long>() == 2,
        $"With embedMetadataInFiles true, embedded bytes on disk match: {embeddedMatch["alreadyThere"]!.ToJsonString()}.");
    Console.WriteLine("  Export preview alreadyThere: respects embedMetadataInFiles false vs true.");
  }

  /// <summary>
  /// An edit made in Photos (null FileCopyId, non-null DerivativeId) is inspected cleanly by ExportPreviews.File and
  /// compared byte-for-byte by ExportTargetCheck.SameFilesThere without crashing or mutating disk.
  /// </summary>
  private static void DerivativeEditedVersionPreviewAndTargetCheckDoNotCrash(string repoRoot)
  {
    using var setup = new TargetPreview(repoRoot);
    setup.AddPhoto("same", "a/000000540502.jpg", "same", "kept");
    var derivativeId = $"derivative_{Guid.NewGuid():N}";
    var relativeDerivative = $"minnex_item_same/{derivativeId}.png";
    var derivativePath = Path.Combine(LibraryFiles.Derivatives(setup.Library.DatabasePath), "minnex_item_same", $"{derivativeId}.png");
    Directory.CreateDirectory(Path.GetDirectoryName(derivativePath)!);
    File.Copy(ExportTestSupport.CorpusFile(repoRoot, "extended-formats", "photos/burkardt_data/png/underwater_bmx.png"), derivativePath);
    var pngBytes = new FileInfo(derivativePath).Length;
    setup.Library.Execute(
        """
        INSERT INTO photo_derivatives (id, minnex_item_id, kind, recipe, generated, file_path, width, height, format, bytes, sha256, state, created_at, updated_at)
        VALUES ($id, 'minnex_item_same', 'edit', '{"ops":[]}', 0, $file, 100, 100, 'png', $bytes, $sha, 'active', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        """,
        ("$id", derivativeId),
        ("$file", relativeDerivative),
        ("$bytes", pngBytes),
        ("$sha", new string('d', 64)));

    var target = setup.Target();
    Directory.CreateDirectory(Path.Combine(target, "kept"));
    File.Copy(derivativePath, Path.Combine(target, "kept", "same.png"));

    var previews = setup.Previews(new NoExportFileWriter());
    var made = setup.Make(previews);
    var preview = previews.Get(made["previewId"]!.GetValue<string>())!;
    Require(made["alreadyThere"]!["files"]!.GetValue<long>() == 1 && made["alreadyThere"]!["bytes"]!.GetValue<long>() == pngBytes,
        $"A matching derivative already in the target folder is counted without crashing on null FileCopyId: {made["alreadyThere"]!.ToJsonString()}.");

    var details = previews.File(preview, "minnex_item_same", 2, CancellationToken.None);
    Require(details["name"]!.GetValue<string>() == "same.png"
        && string.Equals(details["libraryPath"]?.GetValue<string>(), derivativePath, StringComparison.OrdinalIgnoreCase)
        && details["libraryProblem"] is null
        && details["pair"] is null,
        $"Preview file details resolve a Photos edit cleanly with no false pair: {details.ToJsonString()}.");
    Console.WriteLine("  Export preview derivative edit: alreadyThere and File details resolve null FileCopyId cleanly.");
  }

  /// <summary>A photo deleted after the preview: a page still has a row for each file it counts, as the preview planned it.</summary>
  private static void APageHasARowForEveryFileItCounts(string repoRoot)
  {
    using var setup = new TargetPreview(repoRoot);
    foreach (var key in new[] { "one", "two", "three" })
    {
      setup.AddPhoto(key, $"{key}/000000540502.jpg", key, "phone");
    }

    var previews = setup.Previews(new NoExportFileWriter());
    var made = setup.Make(previews);
    var preview = previews.Get(made["previewId"]!.GetValue<string>())!;
    setup.Library.Execute("UPDATE minnex_items SET state = 'deleted' WHERE id = 'minnex_item_two';");
    foreach (var filter in new[] { new ExportFileFilter(null, null, null, false), new ExportFileFilter(preview.Index.FolderOf("phone"), ExportPreviewSort.Name, "phone", false) })
    {
      var page = previews.Files(preview, filter, 0, ExportPreviews.PageLimit, CancellationToken.None);
      var rows = page["rows"]!.AsArray();
      var two = rows.SingleOrDefault(row => row!["name"]!.GetValue<string>() == "two.jpg");
      var twoSidecar = rows.SingleOrDefault(row => row!["name"]!.GetValue<string>() == "two.jpg.xmp");
      Require(page["page"]!["total"]!.GetValue<long>() == 6 && rows.Count == 6
          && two is not null && two["minnexItemId"]!.GetValue<string>() == "minnex_item_two" && two["role"]!.GetValue<string>() == ExportPlanner.VisualRole && two["folder"]!.GetValue<string>() == "phone"
          && twoSidecar is not null && twoSidecar["minnexItemId"]!.GetValue<string>() == "minnex_item_two" && twoSidecar["role"]!.GetValue<string>() == ExportPreviews.SidecarRole && twoSidecar["bytes"] is null,
          $"The page counts 3 files and 3 sidecars and has 6 rows, the deleted photo's as the preview planned them: {page.ToJsonString()}.");
    }

    Console.WriteLine("  Export preview pages: a photo deleted after the preview keeps its row, so a page has a row for each file it counts.");
  }

  /// <summary>
  /// A staged file held open while the check deletes it is left in the temporary folder; once it is no longer held, the
  /// next preview deletes it with its folder. Windows only: elsewhere a file held open can be deleted.
  /// </summary>
  private static void AStagedFileThatCouldNotBeDeletedIsDeletedLater(string repoRoot)
  {
    if (!OperatingSystem.IsWindows())
    {
      TestGroups.Skip("ExportPreviewTests.AStagedFileThatCouldNotBeDeletedIsDeletedLater", "Windows");
      return;
    }

    using var setup = new TargetPreview(repoRoot);
    setup.AddPhoto("held", "a/000000540502.jpg", "held", "kept");
    var target = setup.Target();
    Directory.CreateDirectory(Path.Combine(target, "kept"));
    File.Copy(Path.Combine(setup.Library.PhotosRoot, "a", "000000540502.jpg"), Path.Combine(target, "kept", "held.jpg"));

    string held;
    using (var holding = new HoldingWriter())
    {
      var first = setup.Make(holding);
      held = holding.Path!;
      Require(first["alreadyThere"]!["files"]!.GetValue<long>() == 1 && File.Exists(held), $"The file is compared and its staged copy, held open, is left: {first["alreadyThere"]!.ToJsonString()}, {held}.");
    }

    var second = setup.Make(new NoExportFileWriter());
    Require(second["alreadyThere"]!["files"]!.GetValue<long>() == 1, $"The next preview compares the file too: {second["alreadyThere"]!.ToJsonString()}.");
    var temporary = Path.Combine(Path.GetTempPath(), ExportTargetCheck.TemporaryFolderName);
    var folder = Path.GetDirectoryName(held)!;
    Require(!File.Exists(held) && (string.Equals(folder, temporary, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(folder)),
        $"The next preview deletes the staged file left, with its folder: {held}.");
    Console.WriteLine("  Export preview temporary folder: a staged file that could not be deleted is deleted by the next preview.");
  }

  /// <summary>A library of copies of one Standard photo, previewed by an <see cref="ExportPreviews"/> of its own into a new folder.</summary>
  private sealed class TargetPreview(string repoRoot) : IDisposable
  {
    private readonly string exports = Path.Combine(Path.GetTempPath(), "minnex.photos", "export-preview-tests", Guid.NewGuid().ToString("N"));

    public CopyStageTestLibrary Library { get; } = new();

    /// <summary>Copies the corpus photo into the library's folder as the file of a photo with its resolved name and folder.</summary>
    public void AddPhoto(string key, string relativePath, string fileName, string folder)
    {
      var file = Path.Combine(Library.PhotosRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
      Directory.CreateDirectory(Path.GetDirectoryName(file)!);
      File.Copy(ExportTestSupport.CorpusFile(repoRoot, "standard", "photos/coco_2017/val2017/000000540502.jpg"), file);
      var item = Library.AddFile(key, relativePath);
      Library.Execute(
          """
          UPDATE file_copies SET size = $size WHERE id = $copy;
          UPDATE minnex_items SET file_name = $name, folder = $folder WHERE id = $item;
          """,
          ("$size", new FileInfo(file).Length),
          ("$copy", $"file_copy_{key}"),
          ("$name", fileName),
          ("$folder", folder),
          ("$item", item.MinnexItemId));
    }

    /// <summary>The target folder, made.</summary>
    public string Target()
    {
      var target = Path.Combine(exports, "target");
      Directory.CreateDirectory(target);
      return target;
    }

    public ExportPreviews Previews(IExportFileWriter writer) =>
        new(
            Library.DatabasePath,
            () => DateTimeOffset.UtcNow,
            writer,
            new LibraryIdentityQueries(Library.DatabasePath),
            new DerivativeStore(Library.DatabasePath, new DerivativeEditor(Library.DatabasePath, MediaDecodeComposition.CreateProduction())));

    public JsonObject Make(IExportFileWriter writer, bool embedMetadataInFiles = false) => Make(Previews(writer), embedMetadataInFiles);

    /// <summary>The preview of every active photo into the target folder.</summary>
    public JsonObject Make(ExportPreviews previews, bool embedMetadataInFiles = false)
    {
      var ordinals = Library.Rows("SELECT ordinal FROM minnex_items WHERE state = 'active' ORDER BY ordinal;").Select(int.Parse).ToArray();
      return previews.Make(new ExportSettings(null, null, null, Target(), ExportSettings.SourceFoldersLayout, false, true, false, "{}", EmbedMetadataInFiles: embedMetadataInFiles), ordinals, ExportSourceFolders.Instance, CancellationToken.None);
    }

    public void Dispose()
    {
      Library.Dispose();
      TestFileSystem.DeleteDirectoryWithRetry(exports);
    }
  }

  /// <summary>Writes each file as it is and the text <c>sidecar of &lt;file name&gt;</c> as its sidecar.</summary>
  private sealed class TextWriter : IExportFileWriter
  {
    public static string TextOf(string fileName) => $"sidecar of {fileName}";

    public string? AfterCopy(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken) => null;

    public string? WriteSidecar(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken)
    {
      File.WriteAllText(stagedPath, TextOf(file.FileName));
      return null;
    }
  }

  /// <summary>Appends a deterministic marker when <see cref="ExportWriteOptions.EmbedMetadataInFiles"/> is true.</summary>
  private sealed class EmbeddingMarkerWriter : IExportFileWriter
  {
    public static readonly byte[] Marker = "EMBEDDED"u8.ToArray();

    public string? AfterCopy(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken)
    {
      if (options.EmbedMetadataInFiles)
      {
        File.AppendAllBytes(stagedPath, Marker);
      }

      return null;
    }

    public string? WriteSidecar(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken)
    {
      File.WriteAllText(stagedPath, TextWriter.TextOf(file.FileName));
      return null;
    }
  }

  /// <summary>Holds the staged file open for reading, without letting it be deleted, until it is disposed.</summary>
  private sealed class HoldingWriter : IExportFileWriter, IDisposable
  {
    private FileStream? stream;

    public string? Path { get; private set; }

    public string? AfterCopy(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken)
    {
      Path = stagedPath;
      stream = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
      return null;
    }

    public string? WriteSidecar(string stagedPath, ExportFileRow file, ExportWriteOptions options, CancellationToken cancellationToken) => null;

    public void Dispose() => stream?.Dispose();
  }

  /// <summary>The index of 1,235,100 files under 100 top folders: built, read by folder and by page, and found in.</summary>
  public static void RunScale(string repoRoot)
  {
    using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(repoRoot, "testdata", "manifests", "import-10k.manifest.json")));
    var items = document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement : document.RootElement.GetProperty("items");
    var files = items.EnumerateArray().Select(item => (Path: item.GetProperty("relative_path").GetString()!, Bytes: item.GetProperty("byte_size").GetInt64())).ToArray();

    var build = Stopwatch.StartNew();
    var index = new ExportPreviewIndex();
    var ordinal = 0;
    for (var copy = 0; copy < 100; copy++)
    {
      var top = $"Copy {copy:D3}";
      foreach (var (path, bytes) in files)
      {
        var slash = path.LastIndexOf('/');
        var folder = $"{top}/{path[..slash]}";
        var row = new ExportFileRow(string.Empty, ordinal, 0, string.Empty, ExportPlanner.VisualRole, string.Empty, folder, path[(slash + 1)..], bytes);
        index.Add(new ExportPlannedItem(ordinal, string.Empty, true, new[] { row }, ordinal));
        ordinal++;
      }
    }

    index.Finish();
    var built = build.Elapsed;
    Require(index.Files == files.Length * 200 && index.Tree.Folders == 100, $"The index holds {files.Length * 100} files and their sidecars under 100 top folders: {index.Files}, {index.Tree.Folders}.");

    var preview = new ExportPreview("preview_scale", DateTimeOffset.MaxValue, index, "D:\\Export", ExportSourceFolders.Instance);
    var read = Stopwatch.StartNew();
    var top0 = ExportPreviews.Folder(preview, index.FolderOf(string.Empty)!.Value, ExportPreviewSort.Size, 0, 200);
    var deep = ExportPreviews.Folder(preview, index.FolderOf("Copy 042/photos/coco_2017")!.Value, ExportPreviewSort.Name, 0, 200);
    var folderRead = read.Elapsed;
    Require(top0["folders"]!.AsArray().Count == 100 && deep["folders"]!.AsArray().Count == 1, $"The folder reads give their subfolders: {top0["folders"]!.AsArray().Count}, {deep.ToJsonString()}.");

    var coco = index.FolderOf("Copy 042/photos/coco_2017/val2017")!.Value;
    read.Restart();
    var page = index.FilesIn(coco, ExportPreviewSort.Name).Skip(200).Take(200).Select(index.NameOfFile).ToArray();
    var pageRead = read.Elapsed;
    Require(page.Length == 200 && page.SequenceEqual(page.Order(StringComparer.OrdinalIgnoreCase)), "A page of 200 files of one folder is in name order.");

    read.Restart();
    var found = index.Find("2017");
    var findTook = read.Elapsed;
    var expected = files.Count(file => file.Path.Contains("2017", StringComparison.OrdinalIgnoreCase)) * 200;
    Require(found.Groups.Files == expected, $"Find gives the {expected} files and sidecars whose path holds 2017: {found.Groups.Files}.");

    Console.WriteLine($"  Export preview index of {index.Files} files: built in {built.TotalMilliseconds:F0} ms, two folder reads in {folderRead.TotalMilliseconds:F1} ms, a page of 200 files in {pageRead.TotalMilliseconds:F1} ms, a find in {findTook.TotalMilliseconds:F0} ms.");
    Require(built < TimeSpan.FromSeconds(5), $"The index is built in less than 5 s: {built}.");
    Require(folderRead < TimeSpan.FromMilliseconds(200), $"A folder read takes less than 100 ms: {folderRead} for two.");
    Require(pageRead < TimeSpan.FromMilliseconds(100), $"A page of 200 files takes less than 100 ms: {pageRead}.");
    Require(findTook < TimeSpan.FromSeconds(1), $"A find takes less than 1 s: {findTook}.");
  }

  /// <summary>A photo and its clip with the roles still and motion_clip are a Live Photo pair; a damaged photo with no partner is left out.</summary>
  private static void ALivePhotoIsAPairAndADamagedPhotoIsLeftOut(string repoRoot)
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("live", "phone/IMG_6102.HEIC");
    library.AddFile("clip", "phone/IMG_6102.MOV");
    ExportPlannerTests.Pair(library, "live", ("clip", "motion_clip"));
    library.Execute("UPDATE file_copies SET capture_role = 'still' WHERE id = 'file_copy_live';");
    library.AddFile("broken", "phone/IMG_6103.HEIC");
    library.Execute(
        """
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at, problem)
        SELECT 'file_copy_revision_broken_damaged', id, (SELECT MAX(r.seq) + 1 FROM file_copy_revisions AS r WHERE r.file_copy_id = file_copies.id), 'damaged', 0, 0, '2026-02-01T00:00:00.000Z', 'empty'
        FROM file_copies WHERE id = 'file_copy_broken';
        """);
    foreach (var (key, name) in new[] { ("live", "IMG_6102"), ("broken", "IMG_6103") })
    {
      library.Execute("UPDATE minnex_items SET file_name = $name, folder = 'Phone' WHERE id = $id;", ("$name", name), ("$id", $"minnex_item_{key}"));
    }

    var ordinals = new[] { "live", "broken" }.Select(key => (int)library.OrdinalOf($"minnex_item_{key}")).ToArray();
    using var connection = PipelineSqlite.OpenRead(library.DatabasePath);
    var items = ExportPlanner.Plan(connection, ordinals, 0, ExportSourceFolders.Instance, CancellationToken.None).ToList();
    Require(items[0].Pair == ExportPlanner.LivePair && items[0].LeftOut is null && items[1].Pair is null && items[1].LeftOut is { Name: "IMG_6103.HEIC", Folder: "Phone" },
        $"The plan names the Live Photo pair and the photo left out: {string.Join("; ", items.Select(item => $"{item.Pair}/{item.LeftOut}"))}.");

    var index = new ExportPreviewIndex();
    items.ForEach(index.Add);
    index.Finish();
    var first = index.File(0);
    var second = index.File(2);
    Require(index.Pairs.Live == 1 && index.Pairs.RawJpeg == 0 && index.Photos == 1 && index.Files == 4 && index.LeftOut.Count == 1,
        $"pairs.live is 1, one photo writes two files and their sidecars, one is left out: {index.Pairs}, {index.Photos}, {index.Files}, {index.LeftOut.Count}.");
    Require(first is { Name: "IMG_6102.HEIC", Kind: "HEIC", PairKind: ExportPlanner.LivePair, PartnerName: "IMG_6102.MOV", Sidecar: false } && second is { Name: "IMG_6102.MOV", Kind: "Video", PartnerName: "IMG_6102.HEIC", Sidecar: false },
        $"Each file of the pair names the other: {first}, {second}.");
    Require(index.File(1) is { Name: "IMG_6102.HEIC.xmp", Kind: "XMP", PairKind: null, Sidecar: true, Bytes: 0 } && index.File(3) is { Name: "IMG_6102.MOV.xmp", Sidecar: true },
        $"Each file of the pair is followed by its own sidecar, which counts no bytes: {index.File(1)}, {index.File(3)}.");
  }

  /// <summary>
  /// The Retrieval corpus (4,703 files in 21 folders): the folders one level at a time with the numbers of the rows the
  /// export writes, the files of one folder by pages of 200 in both sorts, find, and the refusals. The corpus files
  /// are seeded into a migrated library with their real paths and byte sizes and served by the real engine, so every
  /// preview route runs against the full Retrieval tree without spending two minutes re-thumbnailing 4,703 JPEGs.
  /// </summary>
  private static async Task<bool> FoldersFilesAndFindAsync(string repoRoot, string root)
  {
    var manifest = ManifestFiles(repoRoot, "retrieval");
    var retrievalRoot = Path.Combine(repoRoot, "testdata", "corpora", "retrieval");
    var databasePath = Path.Combine(root, "library", LibraryLocation.DatabaseFileName);
    Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
    SeedRetrievalLibrary(databasePath, retrievalRoot, manifest);
    await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
    await TestWait.UntilAsync(
        async () =>
        {
          using var response = await engine.Http.PostAsync("/api/app/query", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
          if (!response.IsSuccessStatusCode)
          {
            return false;
          }

          var query = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
          return query["itemCount"]?.GetValue<int>() == manifest.Length;
        },
        $"The seeded Retrieval library view should finish building all {manifest.Length} items.");
    var target = Path.Combine(root, "exports", "Retrieval");
    var preview = await PreviewAsync(engine, new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders" });
    var id = preview["previewId"]!.GetValue<string>();
    var total = preview["files"]!.GetValue<int>();
    var library = engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';");
    Require(preview["photos"]!.GetValue<int>() == library && total == 2 * library && total > 500, $"Every photo of the library writes one file and its sidecar: {preview["photos"]}, {total}, {library}.");

    // Every row without the new parameters, in export order: the first page is the preview's rows.
    var all = new List<JsonNode>();
    for (var offset = 0; offset < total; offset += 500)
    {
      var page = await ExportJobTests.GetAsync(engine, $"/api/app/exports/preview/{id}/files?offset={offset}");
      if (offset == 0)
      {
        Require(JsonNode.DeepEquals(page["rows"], preview["rows"]), "The first page without parameters is the preview's rows.");
      }

      all.AddRange(page["rows"]!.AsArray()!);
    }

    var allRows = new JsonArray(all.Select(row => row.DeepClone()).ToArray());
    Require(all.Count == total && ExportTestSupport.SidecarsFollow(allRows), $"The pages give {total} rows, each file followed by its sidecar: {all.Count}.");
    var rows = ExportTestSupport.MediaRows(allRows).Select(row => (Id: row!["minnexItemId"]!.GetValue<string>(), Folder: row["folder"]!.GetValue<string>(), Name: row["name"]!.GetValue<string>(), Bytes: row["bytes"]!.GetValue<long>())).ToArray();
    var known = manifest.Select(file => file.Path).ToHashSet(StringComparer.Ordinal);
    Require(rows.Length == library && rows.Select(row => row.Id).Distinct().Count() == library && rows.All(row => known.Contains($"{row.Folder}/{row.Name}")),
        $"The pages give one file row per photo, each a file of the manifest in its folder: {rows.Length}.");

    var folders = new SortedSet<string>(StringComparer.Ordinal) { string.Empty };
    foreach (var row in rows)
    {
      for (var folder = row.Folder; folder.Length > 0; folder = folder.Contains('/') ? folder[..folder.LastIndexOf('/')] : string.Empty)
      {
        folders.Add(folder);
      }
    }

    bool Under(string folder, string path) => path.Length == 0 || folder == path || folder.StartsWith(path + "/", StringComparison.Ordinal);
    foreach (var folder in folders)
    {
      var below = rows.Where(row => Under(row.Folder, folder)).ToArray();
      var level = await ExportJobTests.GetAsync(engine, $"/api/app/exports/preview/{id}/folder?path={Uri.EscapeDataString(folder)}");
      Require(level["photos"]!.GetValue<long>() == below.Select(row => row.Id).Distinct().Count() && level["files"]!.GetValue<long>() == 2 * below.Length
          && level["bytes"]!.GetValue<long>() == below.Sum(row => row.Bytes) && level["filesHere"]!.GetValue<int>() == 2 * rows.Count(row => row.Folder == folder),
          $"The folder '{folder}' counts the photos, files and bytes below it: {level.ToJsonString()}.");
      foreach (var sub in level["folders"]!.AsArray())
      {
        var path = sub!["path"]!.GetValue<string>();
        var under = rows.Where(row => Under(row.Folder, path)).ToArray();
        Require(sub["files"]!.GetValue<long>() == 2 * under.Length && sub["bytes"]!.GetValue<long>() == under.Sum(row => row.Bytes) && folders.Contains(path),
            $"The subfolder {path} counts everything below it: {sub.ToJsonString()}.");
      }
    }

    var inHolidays = rows.Count(row => row.Folder == Holidays);
    var holidays = await ExportJobTests.GetAsync(engine, $"/api/app/exports/preview/{id}/folder?path={Uri.EscapeDataString(Holidays)}");
    Require(holidays["filesHere"]!.GetValue<int>() == 2 * inHolidays && inHolidays > 1_000, $"filesHere of {Holidays} is {inHolidays}: {holidays["filesHere"]}.");
    var bySize = (await ExportJobTests.GetAsync(engine, $"/api/app/exports/preview/{id}/folder?path=photos%2Finria_holidays%2Fcopydays&sort=size"))["folders"]!.AsArray().Select(sub => sub!["bytes"]!.GetValue<long>()).ToArray();
    Require(bySize.Length > 2 && bySize.Zip(bySize.Skip(1)).All(pair => pair.First >= pair.Second), $"sort=size orders the subfolders by bytes: {string.Join(", ", bySize)}.");

    // The files of one folder, by pages of 200, in both sorts.
    var names = rows.Where(row => row.Folder == Holidays).SelectMany(row => new[] { row.Name, row.Name + ".xmp" }).ToHashSet(StringComparer.Ordinal);
    foreach (var sort in new[] { "name", "size" })
    {
      var pages = new List<JsonNode>();
      for (var offset = 0; offset < 2 * inHolidays; offset += 200)
      {
        pages.AddRange((await ExportJobTests.GetAsync(engine, $"/api/app/exports/preview/{id}/files?folder={Uri.EscapeDataString(Holidays)}&limit=200&offset={offset}&sort={sort}"))["rows"]!.AsArray()!);
      }

      var read = pages.Select(row => row["name"]!.GetValue<string>()).ToArray();
      Require(read.Length == 2 * inHolidays && read.Distinct().Count() == 2 * inHolidays && read.All(names.Contains), $"The pages give the {inHolidays} names of the folder and their sidecars ({sort}): {read.Length}, {read.Distinct().Count()}.");
      if (sort == "name")
      {
        Require(read.SequenceEqual(read.Order(StringComparer.OrdinalIgnoreCase)), "sort=name gives them by name.");
      }
      else
      {
        // A sidecar has no size yet: it counts no bytes, so the sidecars come last.
        var bytes = pages.Select(row => row["bytes"]?.GetValue<long>() ?? 0).ToArray();
        Require(bytes.Zip(bytes.Skip(1)).All(pair => pair.First >= pair.Second) && pages.TakeLast(inHolidays).All(row => row["role"]!.GetValue<string>() == ExportPreviews.SidecarRole), "sort=size gives them by bytes, largest first.");
      }
    }

    // Find: the files and folders a case-insensitive match over folder/name gives.
    var matched = rows.Where(row => (row.Folder.Length == 0 ? row.Name : $"{row.Folder}/{row.Name}").Contains("100", StringComparison.OrdinalIgnoreCase)).ToArray();
    var groups = await ExportJobTests.GetAsync(engine, $"/api/app/exports/preview/{id}/groups?find=100");
    // The sidecar of each file found has the file's name in its own, so it is found too.
    var expectedGroups = matched.GroupBy(row => row.Folder).ToDictionary(group => group.Key, group => 2 * group.Count(), StringComparer.Ordinal);
    Require(matched.Length > 0 && groups["files"]!.GetValue<long>() == 2 * matched.Length && groups["folders"]!.GetValue<int>() == expectedGroups.Count
        && groups["groups"]!.AsArray().All(group => expectedGroups[group!["path"]!.GetValue<string>()] == group["files"]!.GetValue<long>()),
        $"find=100 gives {matched.Length} files in {expectedGroups.Count} folders: {groups.ToJsonString()[..Math.Min(400, groups.ToJsonString().Length)]}.");
    var (groupFolder, groupFiles) = expectedGroups.First();
    var foundRows = (await ExportJobTests.GetAsync(engine, $"/api/app/exports/preview/{id}/files?find=100&folder={Uri.EscapeDataString(groupFolder)}&sort=name"))["rows"]!.AsArray();
    Require(foundRows.Count == Math.Min(groupFiles, 500) && foundRows.All(row => row!["folder"]!.GetValue<string>() == groupFolder),
        $"files with find and folder gives the {groupFiles} files found in {groupFolder}: {foundRows.Count}.");

    await RefusalsAsync(engine, id);
    Require(!Directory.Exists(target), "The preview makes no target folder.");
    Console.WriteLine($"  Export preview of the Retrieval corpus: {total} photos and files in {folders.Count} folders read one level at a time with the numbers of the rows, {inHolidays} files of one folder by pages in both sorts, find of 100 ({matched.Length} files in {expectedGroups.Count} folders), the refusals.");
    return true;
  }

  /// <summary>An unknown preview is 404 on every read; a value out of range is 400 with its field.</summary>
  private static async Task RefusalsAsync(EngineImportLibrary engine, string id)
  {
    foreach (var route in new[] { "folder", "files", "groups?find=1", "left-out", "file?minnexItemId=minnex_item_x&seq=0" })
    {
      var (status, _) = await GetStatusAsync(engine, $"/api/app/exports/preview/preview_unknown/{route}");
      Require(status == 404, $"An unknown preview is 404 on {route}: {status}.");
    }

    foreach (var (query, field) in new[] { ("folder?limit=501", "limit"), ("folder?sort=date", "sort"), ("folder?path=nowhere", "path"), ("files?folder=nowhere", "folder"), ("groups?set=gone", "set"), ("file?minnexItemId=minnex_item_x&seq=0", "minnexItemId") })
    {
      var (status, body) = await GetStatusAsync(engine, $"/api/app/exports/preview/{id}/{query}");
      Require(status == 400 && body["error"]?["details"]?["field"]?.GetValue<string>() == field, $"{query} is 400 with the field {field}: {status} {body.ToJsonString()}.");
    }
  }

  /// <summary>
  /// The Standard corpus and a RAW+JPEG pair: the kinds, the pair and its details; after an export of the Standard
  /// photos, the files already there, and one changed by a byte; the space of a folder that does not exist yet.
  /// </summary>
  private static async Task<bool> KindsPairsSpaceAndFilesAlreadyThereAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Mixed"), repoRoot);
    foreach (var file in ManifestFiles(repoRoot, "standard"))
    {
      folder.Photo(file.Name, $"standard/{file.Path}", file.Path);
    }

    var raw = folder.Photo("pair", $"extended-formats/{Raw}", "pair/DSC04126.ARW");
    folder.Copy(raw, PlantedKind.CameraJpeg, "pair/DSC04126.JPG");
    await using var engine = await ExportJobTests.ImportAsync(root, folder.Path);

    // Kinds and the pair, of the whole library: visual copy only by default; companion RAW included when opted in.
    var target = Path.Combine(root, "exports", "Mixed");
    var standardCount = engine.Scalar("SELECT COUNT(DISTINCT minnex_item_id) FROM file_copies WHERE relative_path LIKE 'photos/%';");
    var standardJpegs = engine.Scalar("SELECT COUNT(DISTINCT m.id) FROM minnex_items AS m JOIN file_copies AS c ON c.id = m.canonical_file_copy_id WHERE c.relative_path LIKE 'photos/%' AND lower(c.relative_path) LIKE '%.jpg';");
    var defaultPreview = await PreviewAsync(engine, new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders" });
    var expectedDefaultKinds = $"JPEG {standardJpegs + 1}, Video 3, Other 5, XMP {standardCount + 1}";
    Require(Kinds(defaultPreview) == expectedDefaultKinds && defaultPreview["pairs"]!["rawJpeg"]!.GetValue<int>() == 0 && defaultPreview["pairs"]!["live"]!.GetValue<int>() == 0,
        $"By default, the RAW+JPEG pair exports its visual copy only: {Kinds(defaultPreview)}, {defaultPreview["pairs"]!.ToJsonString()}.");

    var everything = await PreviewAsync(engine, new JsonObject { ["view"] = new JsonObject(), ["folder"] = target, ["layout"] = "source_folders", ["includeCompanionRaw"] = true });
    var expectedWithRawKinds = $"JPEG {standardJpegs + 1}, RAW 1, Video 3, Other 5, XMP {standardCount + 2}";
    Require(Kinds(everything) == expectedWithRawKinds && everything["pairs"]!["rawJpeg"]!.GetValue<int>() == 1 && everything["pairs"]!["live"]!.GetValue<int>() == 0,
        $"With includeCompanionRaw true, the library writes {expectedWithRawKinds}, with one RAW+JPEG pair: {Kinds(everything)}, {everything["pairs"]!.ToJsonString()}.");
    var pairRows = ExportTestSupport.MediaRows(everything["rows"]!).Where(row => row!["folder"]!.GetValue<string>() == "pair").ToArray();
    Require(pairRows.Length == 2 && pairRows.All(row => row!["pair"]?["kind"]?.GetValue<string>() == "raw_jpeg")
        && pairRows[0]!["pair"]!["name"]!.GetValue<string>() == pairRows[1]!["name"]!.GetValue<string>() && pairRows[1]!["pair"]!["name"]!.GetValue<string>() == pairRows[0]!["name"]!.GetValue<string>(),
        $"Both rows of the pair name the other: {string.Join(", ", pairRows.Select(row => row!.ToJsonString()))}.");
    var arw = pairRows.Single(row => row!["name"]!.GetValue<string>().EndsWith(".ARW", StringComparison.OrdinalIgnoreCase))!;
    var details = await ExportJobTests.GetAsync(engine, $"/api/app/exports/preview/{everything["previewId"]}/file?minnexItemId={arw["minnexItemId"]}&seq={arw["seq"]}");
    Require(details["kind"]!.GetValue<string>() == "RAW" && details["libraryPath"]!.GetValue<string>() == raw.Path && details["libraryProblem"] is null
        && details["exportPath"]!.GetValue<string>() == Path.Combine(target, "pair", arw["name"]!.GetValue<string>())
        && details["pair"]!["kind"]!.GetValue<string>() == "raw_jpeg" && details["pair"]!["name"]!.GetValue<string>().EndsWith(".JPG", StringComparison.OrdinalIgnoreCase),
        $"The details of the ARW give its file on disk, its place in the export, its kind and its pair: {details.ToJsonString()}.");

    // Space: a target folder that does not exist yet is on the drive of the root.
    var drive = Path.GetPathRoot(root)!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    Require(everything["space"]!["drive"]?.GetValue<string>() is { } named && (named == drive || (drive.Length == 0 && named == "/")) && everything["space"]!["free"]!.GetValue<long>() > 0
        && everything["space"]!["needed"]!.GetValue<long>() == everything["bytes"]!.GetValue<long>(),
        $"The space is that of {drive}: {everything["space"]!.ToJsonString()}.");

    // The Standard photos exported, then previewed again: every file is already there with the same content.
    var standardIds = JsonNode.Parse(engine.Text("SELECT json_group_array(DISTINCT minnex_item_id) FROM file_copies WHERE relative_path LIKE 'photos/%';")!)!.AsArray();
    var body = new JsonObject { ["photos"] = standardIds.DeepClone(), ["folder"] = target, ["layout"] = "source_folders" };
    var started = await ExportJobTests.SendAsync(engine, "/api/app/exports", body);
    Require(started.Status == 201, $"The export of the Standard photos starts: {started.Body.ToJsonString()}.");
    var done = await ExportJobTests.WaitForEndAsync(engine, started.Body["jobId"]!.GetValue<string>());
    Require(done["state"]!.GetValue<string>() == "completed", $"The export completes: {done.ToJsonString()}.");
    var written = Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).ToArray();

    var standard = await PreviewUnchangedAsync(engine, target, body);
    var expectedStandardKinds = $"JPEG {standardJpegs}, Video 3, Other 5, XMP {standardCount}";
    var expectedWritten = (int)(2 * standardCount);
    var expectedFolders = written.Select(Path.GetDirectoryName).Distinct(HostPaths.Comparer).Count();
    Require(Kinds(standard) == expectedStandardKinds, $"The Standard photos write {expectedStandardKinds}: {Kinds(standard)}.");
    Require(written.Length == expectedWritten && standard["alreadyThere"]!["files"]!.GetValue<int>() == expectedWritten && standard["alreadyThere"]!["bytes"]!.GetValue<long>() == written.Where(file => !file.EndsWith(".xmp", StringComparison.Ordinal)).Sum(file => new FileInfo(file).Length)
        && standard["space"]!["needed"]!.GetValue<long>() == standard["bytes"]!.GetValue<long>() - standard["alreadyThere"]!["bytes"]!.GetValue<long>(),
        $"The {standardCount} written files and their sidecars are already there: {standard["alreadyThere"]!.ToJsonString()}, {standard["space"]!.ToJsonString()}, written {written.Length}.");
    Require(standard["space"]!["needed"]!.GetValue<long>() == 0, $"Nothing more is needed: {standard["space"]!.ToJsonString()}.");
    var there = await ExportJobTests.GetAsync(engine, $"/api/app/exports/preview/{standard["previewId"]}/groups?set=alreadyThere");
    Require(there["files"]!.GetValue<long>() == expectedWritten && there["folders"]!.GetValue<int>() == expectedFolders, $"The files already there are in {expectedFolders} folders: {there.ToJsonString()}.");

    // One byte changed: that file is not the same.
    var changed = written.First(file => file.EndsWith(".gif", StringComparison.OrdinalIgnoreCase));
    var bytes = File.ReadAllBytes(changed);
    bytes[^1] ^= 0x01;
    File.WriteAllBytes(changed, bytes);
    var after = await PreviewUnchangedAsync(engine, target, body);
    Require(after["alreadyThere"]!["files"]!.GetValue<int>() == expectedWritten - 1, $"A file changed by one byte is not already there, its sidecar is: {after["alreadyThere"]!.ToJsonString()}.");

    // End-to-end verification on real engine with real ExifTool:
    // 1. Default export of RAW+JPEG pair writes visual JPEG byte-identical with sidecar (no RAW, no in-file tag edit).
    // 2. Opt-in embedMetadataInFiles + includeCompanionRaw writes embedded user title into JPEG while keeping RAW byte-identical.
    // 3. Previewing or starting into the library source folder is refused with 400 VALIDATION_ERROR on folder.
    var pairItemId = arw["minnexItemId"]!.GetValue<string>();
    var setTitle = await ExportJobTests.SendAsync(engine, "/api/app/intent/setTitle", new JsonObject { ["targets"] = new JsonArray(pairItemId), ["payload"] = new JsonObject { ["text"] = "Pair Export Title" }, ["surface"] = "photo_view" });
    Require(setTitle.Status == 200, $"Setting title on pair item succeeds: {setTitle.Body.ToJsonString()}.");
    var pairJpegSource = Path.Combine(folder.Path, "pair", "DSC04126.JPG");
    var pairJpegSha = ExportTestSupport.Sha256(pairJpegSource);
    var pairRawSha = ExportTestSupport.Sha256(raw.Path);

    var pairDefaultTarget = Path.Combine(root, "exports", "PairDefault");
    var pairDefaultStart = await ExportJobTests.SendAsync(engine, "/api/app/exports", new JsonObject { ["photos"] = new JsonArray(pairItemId), ["folder"] = pairDefaultTarget, ["layout"] = "source_folders" });
    Require(pairDefaultStart.Status == 201, $"Default pair export starts: {pairDefaultStart.Body.ToJsonString()}.");
    var pairDefaultDone = await ExportJobTests.WaitForEndAsync(engine, pairDefaultStart.Body["jobId"]!.GetValue<string>());
    Require(pairDefaultDone["state"]!.GetValue<string>() == "completed", $"Default pair export completes: {pairDefaultDone.ToJsonString()}.");
    var pairDefaultMedia = ExportTestSupport.MediaFiles(pairDefaultTarget, "*", SearchOption.AllDirectories).ToArray();
    Require(pairDefaultMedia.Length == 1 && Path.GetExtension(pairDefaultMedia[0]).Equals(".JPG", StringComparison.OrdinalIgnoreCase)
        && ExportTestSupport.Sha256(pairDefaultMedia[0]) == pairJpegSha
        && File.ReadAllText(pairDefaultMedia[0] + ".xmp").Contains("Pair Export Title", StringComparison.Ordinal),
        $"Default pair export writes only the untouched JPEG + sidecar with merged title: {string.Join(", ", pairDefaultMedia)}.");

    var pairOptInTarget = Path.Combine(root, "exports", "PairOptIn");
    var pairOptInStart = await ExportJobTests.SendAsync(engine, "/api/app/exports", new JsonObject { ["photos"] = new JsonArray(pairItemId), ["folder"] = pairOptInTarget, ["layout"] = "source_folders", ["includeCompanionRaw"] = true, ["embedMetadataInFiles"] = true });
    Require(pairOptInStart.Status == 201, $"Opt-in pair export starts: {pairOptInStart.Body.ToJsonString()}.");
    var pairOptInDone = await ExportJobTests.WaitForEndAsync(engine, pairOptInStart.Body["jobId"]!.GetValue<string>());
    Require(pairOptInDone["state"]!.GetValue<string>() == "completed", $"Opt-in pair export completes: {pairOptInDone.ToJsonString()}.");
    var pairOptInMedia = ExportTestSupport.MediaFiles(pairOptInTarget, "*", SearchOption.AllDirectories).ToArray();
    Require(pairOptInMedia.Length == 2, $"Opt-in pair export writes both JPEG and RAW: {string.Join(", ", pairOptInMedia)}.");
    var exportedRaw = pairOptInMedia.Single(file => Path.GetExtension(file).Equals(".ARW", StringComparison.OrdinalIgnoreCase));
    var exportedJpeg = pairOptInMedia.Single(file => Path.GetExtension(file).Equals(".JPG", StringComparison.OrdinalIgnoreCase));
    Require(ExportTestSupport.Sha256(exportedRaw) == pairRawSha && File.ReadAllText(exportedRaw + ".xmp").Contains("Pair Export Title", StringComparison.Ordinal),
        "With embedMetadataInFiles true, companion RAW stays byte-identical with sidecar.");
    Require(ExportTestSupport.Exiftool("-s3", "-XMP-dc:Title", exportedJpeg).Trim() == "Pair Export Title"
        && File.GetLastWriteTimeUtc(exportedJpeg) == File.GetLastWriteTimeUtc(pairJpegSource),
        "With embedMetadataInFiles true, exported JPEG embeds the merged title and preserves modification time.");

    var sourceRefusal = await ExportJobTests.SendAsync(engine, "/api/app/exports/preview", new JsonObject { ["photos"] = new JsonArray(pairItemId), ["folder"] = Path.Combine(folder.Path, "sub"), ["layout"] = "source_folders" });
    Require(sourceRefusal.Status == 400 && sourceRefusal.Body["error"]?["details"]?["field"]?.GetValue<string>() == "folder",
        $"Preview inside source folder is refused: {sourceRefusal.Status} {sourceRefusal.Body.ToJsonString()}.");

    Console.WriteLine("  Export preview of the Standard corpus and a RAW+JPEG pair: kinds, default vs opt-in RAW companion, byte-identical default vs opt-in embed, source-folder refusal, and files already there.");
    return true;
  }

  /// <summary>A preview that leaves the target folder, the tables of jobs and exports and the temporary folder as they were.</summary>
  private static async Task<JsonNode> PreviewUnchangedAsync(EngineImportLibrary engine, string target, JsonObject body)
  {
    var listing = Listing(target);
    var rows = ExportJobTests.Rows(engine);
    var preview = await PreviewAsync(engine, body);
    var temporary = Path.Combine(Path.GetTempPath(), ExportTargetCheck.TemporaryFolderName);
    Require(Listing(target) == listing && ExportJobTests.Rows(engine) == rows, "The preview changes nothing in the target folder and adds no job, export or file row.");
    Require(!Directory.Exists(temporary) || !Directory.EnumerateFiles(temporary, "*", SearchOption.AllDirectories).Any(), $"The preview leaves no file in {temporary}.");
    return preview;
  }

  /// <summary>A photo of the Realworld corpus whose file is emptied on disk: the preview leaves it out and names it.</summary>
  private static async Task<bool> APhotoWithADamagedFileIsLeftOutAsync(string repoRoot, string root)
  {
    const string Coco = "photos/coco_2017/val2017";
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Pictures"), repoRoot);
    var names = Directory.EnumerateFiles(ExportTestSupport.CorpusFile(repoRoot, "realworld", Coco), "*.jpg").Select(Path.GetFileName).Order(StringComparer.Ordinal).Take(8).ToArray();
    foreach (var name in names)
    {
      folder.Photo(Path.GetFileNameWithoutExtension(name!), $"realworld/{Coco}/{name}", $"2020/{name}");
    }

    await using var engine = await ExportJobTests.ImportAsync(root, folder.Path);
    var emptied = folder.Files[^1].Path;
    await File.WriteAllBytesAsync(emptied, Array.Empty<byte>());
    await engine.WatchAsync(await engine.ImportAsync(folder.Path), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(1));

    var preview = await PreviewAsync(engine, new JsonObject { ["view"] = new JsonObject(), ["folder"] = Path.Combine(root, "exports", "Left"), ["layout"] = "source_folders" });
    var id = preview["previewId"]!.GetValue<string>();
    Require(preview["leftOut"]!["photos"]!.GetValue<int>() == 1 && preview["photos"]!.GetValue<int>() == preview["items"]!.GetValue<int>() - 1 && preview["files"]!.GetValue<int>() == 14,
        $"The photo whose file is empty is left out: {preview["leftOut"]!.ToJsonString()}, photos {preview["photos"]}, items {preview["items"]}.");
    var groups = await ExportJobTests.GetAsync(engine, $"/api/app/exports/preview/{id}/groups?set=leftOut");
    Require(groups["photos"]!.GetValue<long>() == 1 && groups["groups"]![0]!["path"]!.GetValue<string>() == "2020" && groups["groups"]![0]!["files"]!.GetValue<long>() == 0,
        $"The left-out group is its folder: {groups.ToJsonString()}.");
    var rows = (await ExportJobTests.GetAsync(engine, $"/api/app/exports/preview/{id}/left-out?folder=2020"))["rows"]!.AsArray();
    Require(rows.Count == 1 && rows[0]!["name"]!.GetValue<string>() == Path.GetFileName(emptied) && rows[0]!["problem"]!.GetValue<string>() == "empty",
        $"The left-out list names the file and its problem: {rows.ToJsonString()}.");

    var seen = new List<string>();
    for (var offset = 0; offset < 14; offset += 2)
    {
      seen.AddRange((await ExportJobTests.GetAsync(engine, $"/api/app/exports/preview/{id}/files?offset={offset}&limit=2"))["rows"]!.AsArray().Select(row => row!["name"]!.GetValue<string>()));
    }

    Require(seen.Count == 14 && seen.Distinct().Count() == 14 && !seen.Contains(Path.GetFileName(emptied)) && !seen.Contains(Path.GetFileName(emptied) + ".xmp"), $"The pages give every row once: {string.Join(", ", seen)}.");
    Console.WriteLine("  Export preview of a photo whose file is empty: left out, grouped by its folder, named with its problem; the pages give every other row once.");
    return true;
  }

  private static async Task<JsonNode> PreviewAsync(EngineImportLibrary engine, JsonObject body)
  {
    var (status, answer) = await ExportJobTests.SendAsync(engine, "/api/app/exports/preview", body);
    Require(status == 200, $"The preview of {body.ToJsonString()} answers: {status} {answer.ToJsonString()}.");
    return answer;
  }

  private static async Task<(int Status, JsonNode Body)> GetStatusAsync(EngineImportLibrary engine, string path)
  {
    using var response = await engine.Http.GetAsync(path);
    return ((int)response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!);
  }

  private static string Kinds(JsonNode preview) =>
      string.Join(", ", preview["kinds"]!.AsArray().Select(kind => $"{kind!["kind"]} {kind["files"]}"));

  /// <summary>The files of a folder with their SHA-256, as one text.</summary>
  private static string Listing(string folder) => !Directory.Exists(folder)
      ? string.Empty
      : string.Join("\n", Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(file => $"{file} {ExportTestSupport.Sha256(file)}"));

  private static (string Path, string Folder, string Name, string Sha256, long Bytes)[] ManifestFiles(string repoRoot, string corpus) =>
      ExportTestSupport.Manifest(repoRoot, corpus)
          .Select(entry =>
          {
            var slash = entry.Key.LastIndexOf('/');
            return (entry.Key, slash < 0 ? string.Empty : entry.Key[..slash], entry.Key[(slash + 1)..], entry.Value.Sha256, entry.Value.Bytes);
          })
          .ToArray();

  private static void SeedRetrievalLibrary(string databasePath, string retrievalRoot, (string Path, string Folder, string Name, string Sha256, long Bytes)[] manifest)
  {
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString()))
    {
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = "PRAGMA journal_mode = WAL;";
      command.ExecuteNonQuery();
      using var transaction = connection.BeginTransaction();
      command.Transaction = transaction;
      command.CommandText = "CREATE TABLE IF NOT EXISTS schema_migrations (migration_id TEXT PRIMARY KEY, applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')), description TEXT NOT NULL);";
      command.ExecuteNonQuery();
      TestLibrarySchema.Apply(command);
      transaction.Commit();
    }

    var placeholderRelative = $"{ThumbnailCacheRoot.FolderName}/placeholder.jpg";
    var placeholderFile = Path.Combine(LibraryFiles.Folder(databasePath), ThumbnailCacheRoot.FolderName, "placeholder.jpg");
    Directory.CreateDirectory(Path.GetDirectoryName(placeholderFile)!);
    File.WriteAllBytes(placeholderFile, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });

    var files = manifest.Select((entry, index) => (string.Create(CultureInfo.InvariantCulture, $"r{index:D5}"), entry.Path, entry.Bytes)).ToArray();
    LibraryTestRecords.SeedFiles(databasePath, "job_retrieval_preview", retrievalRoot, files);
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
    {
      connection.Open();
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = """
          UPDATE jobs SET state = 'completed', completed_at = '2026-01-01T00:01:00.000Z' WHERE id = 'job_retrieval_preview';
          UPDATE minnex_items SET mime_type = 'image/jpeg' WHERE id LIKE 'minnex_item_r%';
          INSERT OR IGNORE INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class, decode_path, encode_path, quality, settings, source_lineage)
          SELECT 'thumb_medium_' || r.id, r.id, 'medium', $thumbPath, 512, 512, 4, 'jpeg', '2026-01-01T00:00:00.000Z', 'derived_thumbnail', 'libvips-still', 'libvips', 82, '{}', '{}'
          FROM file_copy_revisions AS r;
          INSERT OR REPLACE INTO item_sensitivity (
              minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector,
              standard_state, standard_categories, standard_p,
              strict_state, strict_categories, strict_p,
              strictest_state, strictest_categories, strictest_p,
              state, out_of_sight, assessed_at)
          SELECT id, 1, NULL, 'policy', 'no_faces', 'read',
              'not_sensitive', '[]', 0,
              'not_sensitive', '[]', 0,
              'not_sensitive', '[]', 0,
              'not_sensitive', 0, '2026-01-01T00:00:00.000Z'
          FROM minnex_items;
          """;
      command.Parameters.AddWithValue("$thumbPath", placeholderRelative);
      command.ExecuteNonQuery();
      using var updateItem = connection.CreateCommand();
      updateItem.Transaction = transaction;
      updateItem.CommandText = "UPDATE minnex_items SET file_name = $name, folder = $folder WHERE id = $id;";
      var pName = updateItem.Parameters.Add("$name", SqliteType.Text);
      var pFolder = updateItem.Parameters.Add("$folder", SqliteType.Text);
      var pId = updateItem.Parameters.Add("$id", SqliteType.Text);
      for (var index = 0; index < manifest.Length; index++)
      {
        pName.Value = Path.GetFileNameWithoutExtension(manifest[index].Name);
        pFolder.Value = manifest[index].Folder;
        pId.Value = string.Create(CultureInfo.InvariantCulture, $"minnex_item_r{index:D5}");
        updateItem.ExecuteNonQuery();
      }
      transaction.Commit();
    }

    SqliteConnection.ClearAllPools();
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
