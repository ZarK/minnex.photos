using System.Diagnostics;
using Minnex.Photos.Sidecar;

/// <summary>
/// The copies import, run once per test run by the sidecar with the installed tools and models: a library of six
/// photos, then an import of fourteen new photos with fifteen copies planted among them: the same bytes in other
/// folders and under other names (of new photos and of photos already in the library), and photos made smaller, saved
/// again and turned a quarter, two such copies of one new photo and two of a library photo side by side. The Library
/// and the library database are read every 150 ms while the import runs. The exact copies import plants only the
/// copies with the same bytes.
/// </summary>
internal sealed class CopiesImport
{
  private static Task<CopiesImport>? run;
  private static Task<CopiesImport>? exact;
  private readonly string photosRoot;

  private CopiesImport(string photosRoot, IReadOnlyList<PlantedFile> library, IReadOnlyList<PlantedFile> import, int photosBefore, IReadOnlyList<string> stages, IReadOnlyList<LibrarySample> samples, LibrarySnapshot final)
  {
    this.photosRoot = photosRoot;
    Library = library;
    Import = import;
    PhotosBefore = photosBefore;
    Stages = stages;
    Samples = samples;
    Final = final;
  }

  /// <summary>The files of the library before the import.</summary>
  public IReadOnlyList<PlantedFile> Library { get; }

  /// <summary>The files of the import, photos and planted copies.</summary>
  public IReadOnlyList<PlantedFile> Import { get; }

  public int PhotosBefore { get; }

  /// <summary>The steps of the import's job.</summary>
  public IReadOnlyList<string> Stages { get; }

  /// <summary>The Library and the library database, read every 150 ms while the import ran.</summary>
  public IReadOnlyList<LibrarySample> Samples { get; }

  /// <summary>The library database once the engine finished all its work.</summary>
  public LibrarySnapshot Final { get; }

  /// <summary>The photos the import brings in: its files that are photos of their own.</summary>
  public IReadOnlyList<PlantedFile> NewPhotos => Import.Where(file => !file.IsCopy).ToArray();

  public IReadOnlyList<PlantedFile> Copies => Import.Where(file => file.IsCopy).ToArray();

  /// <summary>The photos with a file in the import: its new photos and the library photos it holds copies of.</summary>
  public IReadOnlyList<string> PhotosOfImport => Import.Select(file => file.Photo).Distinct(StringComparer.Ordinal).ToArray();

  /// <summary>The photos the library holds once the import is done: its photos before and the new ones, never a copy.</summary>
  public int PhotosAfter => PhotosBefore + NewPhotos.Count;

  public bool IsNew(string photo) => NewPhotos.Any(file => file.Photo == photo);

  /// <summary>The file that is the photo a planted file is or belongs to.</summary>
  public PlantedFile PhotoFile(string photo) => Library.Concat(Import).Single(file => file.Photo == photo && !file.IsCopy);

  /// <summary>Every file of a photo, in the library and in the import.</summary>
  public IReadOnlyList<PlantedFile> FilesOf(string photo) => Library.Concat(Import).Where(file => file.Photo == photo).ToArray();

  /// <summary>A file by its path under the folders imported, as the user sees it.</summary>
  public string Name(PlantedFile file) => Path.GetRelativePath(photosRoot, file.Path).Replace('\\', '/');

  public static Task<CopiesImport> RunAsync(string repoRoot) => run ??= Task.Run(() => GoalFolder.UseAsync("copies", root => MakeAsync(repoRoot, root, nearDuplicates: true)));

  /// <summary>The import with only the copies of the same bytes planted, run once per test run.</summary>
  public static Task<CopiesImport> RunExactAsync(string repoRoot) => exact ??= Task.Run(() => GoalFolder.UseAsync("exact", root => MakeAsync(repoRoot, root, nearDuplicates: false)));

  private static async Task<CopiesImport> MakeAsync(string repoRoot, string root, bool nearDuplicates)
  {
    var photos = EngineImportLibrary.PhotosOf(root);
    var library = new PlantedFolder(Path.Combine(photos, "Pictures"), repoRoot);
    var a1 = library.Photo("a1", "realworld/photos/coco_2017/val2017/000000001675.jpg", "2021/IMG_2104.jpg");
    library.Photo("a2", "realworld/photos/coco_2017/val2017/000000001761.jpg", "2021/IMG_2105.jpg");
    library.Photo("a3", "realworld/photos/coco_2017/val2017/000000001818.jpg", "2021/IMG_2106.jpg");
    var a4 = library.Photo("a4", "realworld/photos/coco_2017/val2017/000000000139.jpg", "2020/000000000139.jpg");
    var a5 = library.Photo("a5", "import-10k/photos/wikimedia_commons/geodata/wikimedia_geodata_018_file_stockholms_innerstad_kmb_16001000311884_jpg.jpg", "Travel/stockholm.jpg");
    var a6 = library.Photo("a6", "import-10k/photos/wikimedia_commons/geodata/wikimedia_geodata_021_file_big_ben_geograph_org_uk_3927687_jpg.jpg", "Travel/big_ben.jpg");

    var import = new PlantedFolder(Path.Combine(photos, "Card"), repoRoot);
    var b1 = import.Photo("b1", "realworld/photos/coco_2017/val2017/000000001993.jpg", "Camera/IMG_3001.jpg");
    var b2 = import.Photo("b2", "realworld/photos/coco_2017/val2017/000000002006.jpg", "Camera/IMG_3002.jpg");
    import.Photo("b3", "realworld/photos/coco_2017/val2017/000000002149.jpg", "Camera/IMG_3003.jpg");
    import.Photo("b4", "extended-formats/photos/libheif/examples/example.heic", "Camera/IMG_3004.heic");
    import.Photo("b5", "extended-formats/photos/libheif/tests/data/lightning_mini.heif", "Camera/IMG_3005.heic");
    var b6 = import.Photo("b6", "realworld/photos/coco_2017/val2017/000000000785.jpg", "Camera/000000000785.jpg");
    import.Photo("b7", "realworld/photos/coco_2017/val2017/000000000872.jpg", "Camera/000000000872.jpg");
    var b8 = import.Photo("b8", "realworld/photos/coco_2017/val2017/000000001000.jpg", "Camera/000000001000.jpg");
    import.Photo("b9", "realworld/photos/coco_2017/val2017/000000000632.jpg", "Camera/000000000632.jpg");
    var b10 = import.Photo("b10", "realworld/photos/coco_2017/val2017/000000001296.jpg", "Camera/000000001296.jpg");
    var b11 = import.Photo("b11", "realworld/photos/coco_2017/val2017/000000001425.jpg", "Camera/000000001425.jpg");
    var b12 = import.Photo("b12", "import-10k/photos/wikimedia_commons/geodata/wikimedia_geodata_020_file_entrance_to_tokyo_tower_panoramio_jpg.jpg", "Camera/tokyo_tower.jpg");
    var b13 = import.Photo("b13", "import-10k/photos/wikimedia_commons/geodata/wikimedia_geodata_024_file_statue_de_la_libert_from_the_eiffel_tower_15_august_2008_jpg.jpg", "Camera/statue_of_liberty.jpg");
    import.Photo("b14", "import-10k/photos/wikimedia_commons/geodata/wikimedia_geodata_028_file_houses_of_parliament_2_geograph_org_uk_2301374_jpg.jpg", "Camera/houses_of_parliament.jpg");
    // The same bytes inside the import: one photo three times, under its own name and another one.
    import.Copy(b6, PlantedKind.SameBytes, "Backup/2019/000000000785.jpg");
    import.Copy(b6, PlantedKind.SameBytes, "Backup/old/skiing.jpg");
    import.Copy(b12, PlantedKind.SameBytes, "Backup/2019/tokyo_tower.jpg");
    import.Copy(b1, PlantedKind.SameBytes, "Backup/2019/IMG_3001.jpg");
    // The same bytes as photos already in the library.
    import.Copy(a1, PlantedKind.SameBytes, "Phone/IMG_2104.jpg");
    import.Copy(a5, PlantedKind.SameBytes, "Phone/DCIM/stockholm copy.jpg");
    import.Copy(a4, PlantedKind.SameBytes, "Phone/DCIM/000000000139.jpg");
    if (nearDuplicates)
    {
      // The same photos made smaller, saved again and turned, of new photos and of a photo already in the library; one
      // new photo and the library photo twice each, in one folder, so their two copies are decided side by side.
      import.Copy(b10, PlantedKind.Resized, "Shared/000000001296_small.jpg");
      import.Copy(b10, PlantedKind.Resaved, "Shared/000000001296_sent.jpg");
      import.Copy(a6, PlantedKind.Resized, "Shared/big_ben_small.jpg");
      import.Copy(a6, PlantedKind.Resaved, "Shared/big_ben_sent.jpg");
      import.Copy(b8, PlantedKind.Resaved, "Shared/000000001000_sent.jpg");
      import.Copy(b2, PlantedKind.Resaved, "Shared/IMG_3002_edited.jpg");
      import.Copy(b11, PlantedKind.Turned, "Shared/000000001425_turned.jpg");
      import.Copy(b13, PlantedKind.Turned, "Shared/statue_of_liberty_turned.jpg");
    }

    await using var engine = await EngineImportLibrary.StartAsync(root);
    var first = await engine.ImportAsync(library.Path);
    await engine.WatchAsync(first, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));
    var photosBefore = (int)engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active';");
    if (photosBefore != library.Files.Count)
    {
      throw new InvalidOperationException($"The library before the import holds its {library.Files.Count} photos; it holds {photosBefore}.");
    }

    var clock = Stopwatch.StartNew();
    var jobId = await engine.ImportAsync(import.Path);
    var samples = await engine.WatchAsync(jobId, TimeSpan.FromMinutes(15));
    Console.WriteLine($"  The {(nearDuplicates ? "copies" : "exact copies")} import of {import.Files.Count} files ran {clock.Elapsed.TotalSeconds:F0} s; the Library was read {samples.Count} times.");
    return new CopiesImport(photos, library.Files, import.Files, photosBefore, engine.StagesOf(jobId), samples, engine.Snapshot(jobId));
  }
}

/// <summary>
/// An import whose text reading fails for every photo, run once per test run: the sidecar runs with models whose text
/// reading files are damaged (their sizes right, their bytes not), so the step runs and fails on each photo while every
/// other step works.
/// </summary>
internal sealed class TextFailsImport
{
  private static Task<TextFailsImport>? run;

  private TextFailsImport(IReadOnlyList<PlantedFile> files, IReadOnlyList<string> stages, IReadOnlyList<LibrarySample> samples, LibrarySnapshot final)
  {
    Files = files;
    Stages = stages;
    Samples = samples;
    Final = final;
  }

  public IReadOnlyList<PlantedFile> Files { get; }

  public IReadOnlyList<string> Stages { get; }

  public IReadOnlyList<LibrarySample> Samples { get; }

  public LibrarySnapshot Final { get; }

  public static Task<TextFailsImport> RunAsync(string repoRoot) => run ??= Task.Run(() => GoalFolder.UseAsync("text", root => MakeAsync(repoRoot, root)));

  private static async Task<TextFailsImport> MakeAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Scans"), repoRoot);
    folder.Photo("t1", "realworld/photos/coco_2017/val2017/000000001268.jpg", "000000001268.jpg");
    folder.Photo("t2", "realworld/photos/coco_2017/val2017/000000001353.jpg", "000000001353.jpg");
    folder.Photo("t3", "realworld/photos/coco_2017/val2017/000000001490.jpg", "000000001490.jpg");
    folder.Photo("t4", "realworld/photos/coco_2017/val2017/000000001503.jpg", "000000001503.jpg");
    folder.Photo("t5", "import-10k/photos/wikimedia_commons/geodata/wikimedia_geodata_026_file_victoria_tower_geograph_org_uk_3927685_jpg.jpg", "victoria_tower.jpg");
    folder.Photo("t6", "realworld/photos/coco_2017/val2017/000000002153.jpg", "IMG_4001.jpg");
    var models = DamagedTextModels.Make(Path.Combine(root, GoalFolder.Models));
    await using var engine = await EngineImportLibrary.StartAsync(root, new Dictionary<string, string> { [PackStoreRoot.EnvironmentName] = models });
    var jobId = await engine.ImportAsync(folder.Path);
    var samples = await engine.WatchAsync(jobId, TimeSpan.FromMinutes(10));
    return new TextFailsImport(folder.Files, engine.StagesOf(jobId), samples, engine.Snapshot(jobId));
  }
}

/// <summary>The folder of one goal run, deleted when the run ended, its links to the installed models first.</summary>
internal static class GoalFolder
{
  /// <summary>The run's own models folder, when it has one.</summary>
  public const string Models = "models";

  public static async Task<T> UseAsync<T>(string name, Func<string, Task<T>> run)
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "goals", $"{name}-{Guid.NewGuid():N}"[..(name.Length + 9)]);
    try
    {
      return await run(root);
    }
    finally
    {
      DamagedTextModels.Unlink(Path.Combine(root, Models));
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }
}

/// <summary>
/// A models folder for the sidecar: every model of this computer's models folder, linked, and the text reading models
/// as files of their pinned sizes whose bytes are zero, so the text reading step is offered and fails when it reads.
/// </summary>
internal static class DamagedTextModels
{
  private const string TextPacks = "pp-";

  public static string Make(string folder)
  {
    var installed = new DirectoryInfo(PackStoreRoot.Resolve());
    var real = installed.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? installed.FullName;
    Directory.CreateDirectory(folder);
    foreach (var model in Directory.EnumerateDirectories(real).Where(directory => !Path.GetFileName(directory).StartsWith(TextPacks, StringComparison.OrdinalIgnoreCase)))
    {
      Link(Path.Combine(folder, Path.GetFileName(model)), model);
    }

    foreach (var model in ModelCatalog.Models.Where(model => model.Id.StartsWith(TextPacks, StringComparison.Ordinal)))
    {
      foreach (var file in model.Files)
      {
        var path = Path.Combine(folder, model.Folder, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write);
        stream.SetLength(file.ByteSize);
      }
    }

    return folder;
  }

  /// <summary>Removes the links, never what they link to.</summary>
  public static void Unlink(string folder)
  {
    if (!Directory.Exists(folder))
    {
      return;
    }

    foreach (var link in Directory.EnumerateDirectories(folder).Where(directory => new DirectoryInfo(directory).LinkTarget is not null))
    {
      Directory.Delete(link, recursive: false);
    }
  }

  private static void Link(string link, string target)
  {
    if (!OperatingSystem.IsWindows())
    {
      Directory.CreateSymbolicLink(link, target);
      return;
    }

    // A junction needs no rights a symbolic link needs on Windows.
    using var process = Process.Start(new ProcessStartInfo("cmd", ["/c", "mklink", "/J", link, target]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
    process.WaitForExit();
    if (process.ExitCode != 0)
    {
      throw new InvalidOperationException($"The models folder could not link {target}: {process.StandardError.ReadToEnd()}");
    }
  }
}

/// <summary>
/// The user confirms the undo of a running import and the page closes while the undo works: the request is aborted as
/// soon as the engine acted on it (the import stops). Run once per test run; the outcome is read until the library
/// settled or a minute passed.
/// </summary>
internal sealed record ClosedUndo(int PhotosOfImport, bool ClosedWhileOpen, double AnsweredAfterMs, string StateWhenClosed, int PhotosLeft, bool Undone, string ImportState, double WaitedSeconds)
{
  private static Task<ClosedUndo>? run;

  public static Task<ClosedUndo> RunAsync(string repoRoot) => run ??= Task.Run(() => GoalFolder.UseAsync("undo", root => MakeAsync(repoRoot, root)));

  private static async Task<ClosedUndo> MakeAsync(string repoRoot, string root)
  {
    var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Holiday"), repoRoot);
    var sources = new[]
    {
      "extended-formats/photos/libheif/examples/example.heic",
      "extended-formats/photos/libheif/tests/data/lightning_mini.heif",
      "realworld/photos/coco_2017/val2017/000000002157.jpg",
      "realworld/photos/coco_2017/val2017/000000002261.jpg",
      "realworld/photos/coco_2017/val2017/000000002299.jpg",
      "realworld/photos/coco_2017/val2017/000000000285.jpg",
      "realworld/photos/coco_2017/val2017/000000000724.jpg",
      "realworld/photos/coco_2017/val2017/000000000776.jpg",
      "realworld/photos/coco_2017/val2017/000000000802.jpg",
      "realworld/photos/coco_2017/val2017/000000000885.jpg",
      "realworld/photos/coco_2017/val2017/000000001532.jpg",
      "realworld/photos/coco_2017/val2017/000000001584.jpg",
    };
    for (var index = 0; index < sources.Length; index++)
    {
      folder.Photo($"u{index + 1}", sources[index], $"IMG_{5001 + index}{Path.GetExtension(sources[index])}");
    }

    await using var engine = await EngineImportLibrary.StartAsync(root);
    var jobId = await engine.ImportAsync(folder.Path);
    var clock = Stopwatch.StartNew();
    // The undo comes while the import still works: once its first photo has a preview.
    while (engine.Scalar("SELECT COUNT(*) FROM thumbnail_artifacts AS t JOIN discovered_files AS d ON d.revision_id = t.revision_id WHERE d.job_id = $job;", ("$job", jobId)) == 0)
    {
      if (clock.Elapsed > TimeSpan.FromMinutes(3))
      {
        throw new InvalidOperationException($"The import made its first preview within three minutes. Engine output:\n{EngineImportLibrary.Tail(engine.Output)}");
      }

      await Task.Delay(25);
    }

    var keys = folder.Files.Select(file => EngineImportLibrary.PathKey(file.Path)).ToHashSet(StringComparer.Ordinal);
    int PhotosLeft()
    {
      var snapshot = engine.Snapshot(jobId);
      return snapshot.FileOfPath.Where(entry => keys.Contains(entry.Key))
          .Select(entry => snapshot.PhotoOfFile[entry.Value]).Distinct(StringComparer.Ordinal).Count(snapshot.Photos.ContainsKey);
    }

    var photosOfImport = PhotosLeft();
    if (engine.Text("SELECT state FROM jobs WHERE id = $job;", ("$job", jobId)) != "running")
    {
      throw new InvalidOperationException("The import still runs when the undo comes; it ended first.");
    }

    using var page = new CancellationTokenSource();
    var asked = Stopwatch.StartNew();
    var undo = engine.Http.PostAsync($"/api/app/imports/{jobId}/undo", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"), page.Token);
    var stateWhenClosed = "running";
    var closedWhileOpen = false;
    while (!undo.IsCompleted && asked.Elapsed < TimeSpan.FromSeconds(60))
    {
      stateWhenClosed = engine.Text("SELECT state FROM jobs WHERE id = $job;", ("$job", jobId)) ?? "gone";
      if (stateWhenClosed != "running")
      {
        // The engine acted on the confirmed undo: the page closes now.
        closedWhileOpen = !undo.IsCompleted;
        page.Cancel();
        break;
      }

      await Task.Delay(5);
    }

    var answeredAfter = asked.Elapsed.TotalMilliseconds;
    try
    {
      using var response = await undo;
    }
    catch (Exception exception) when (exception is OperationCanceledException or HttpRequestException)
    {
      // The page closed: no answer comes.
    }

    var waited = Stopwatch.StartNew();
    int left;
    bool undone;
    do
    {
      await Task.Delay(500);
      left = PhotosLeft();
      undone = engine.Snapshot(jobId).Undone;
    }
    while ((left > 0 || !undone) && waited.Elapsed < TimeSpan.FromSeconds(60));

    var importState = engine.Text("SELECT COALESCE((SELECT state FROM jobs WHERE id = $job), 'gone');", ("$job", jobId))!;
    return new ClosedUndo(photosOfImport, closedWhileOpen, answeredAfter, stateWhenClosed, left, undone, importState, waited.Elapsed.TotalSeconds);
  }
}
