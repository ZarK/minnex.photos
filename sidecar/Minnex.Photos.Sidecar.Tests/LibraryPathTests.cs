using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using static ThumbnailTestSupport;

/// <summary>
/// The paths a library stores for the previews in its folder (<see cref="LibraryFiles"/>), the sweep that stores those
/// of a library made before relative to its folder (<see cref="StoreLibraryPathsStageExecutor"/>), and the startup
/// check that asks for it (<see cref="LibraryPathRules"/>).
/// </summary>
internal static class LibraryPathTests
{
  private static readonly JsonElement NoJobParams = JsonDocument.Parse("{}").RootElement.Clone();

  private static void Require(bool condition, string message) =>
          ThumbnailTestSupport.Require(condition, message);

  public static void Run()
  {
    APathInTheLibraryFolderIsStoredRelativeToIt();
    TheSweepStoresEveryPathOnceAndEndsTheSameAfterAStop();
    AWriteTheEngineDidNotKeepIsFoundAgainBeforeTheSweepEnds();
    TheStartupCheckAsksForTheSweepOnlyForALibraryMadeBefore();
  }

  /// <summary>
  /// The scale measurement: a library made before with as many previews as a large library has, stored by the sweep
  /// pass by pass the way the engine runs it.
  /// </summary>
  public static void MeasureScale(int revisions = 137_341, int displays = 192)
  {
    using var database = CreateDatabase();
    var clock = Stopwatch.StartNew();
    SeedScaleLibrary(database, revisions, displays);
    var seeded = clock.Elapsed;
    var rows = Scalar<long>(database.Path, "SELECT COUNT(*) FROM thumbnail_artifacts;");
    var bytes = new FileInfo(database.Path).Length;
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Scale library: {rows} previews stored by full paths, database {bytes / 1_048_576.0:F0} MB, seeded in {seeded.TotalSeconds:F1} s."));

    var derivations = new EngineDerivationRequests();
    clock.Restart();
    LibraryPathRules.RequestStale(database.Path, derivations);
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Startup check of the library made before: {clock.Elapsed.TotalMilliseconds:F0} ms; asked for {string.Join(", ", derivations.PendingDerivations)}."));
    Require(derivations.PendingDerivations.SequenceEqual(new[] { EngineDerivationRequests.LibraryPaths }), "The startup check of a library made before asks for the sweep.");

    // Each pass as the engine runs it: the lane reads outside any write, then the write commits on its own.
    var executor = new StoreLibraryPathsStageExecutor(database.Path);
    var reads = new List<double>();
    var writes = new List<double>();
    StageItemResult? result = null;
    clock.Restart();
    while (result is null)
    {
      Require(reads.Count < 200, "The sweep ends.");
      var read = Stopwatch.StartNew();
      using var lane = executor.OpenLane(LaneContext(database));
      var commit = lane.ExecuteBatch(new[] { WorkItem() }, CancellationToken.None);
      reads.Add(read.Elapsed.TotalMilliseconds);
      var write = Stopwatch.StartNew();
      using var connection = PipelineSqlite.OpenReadWrite(database.Path);
      using var transaction = connection.BeginTransaction(deferred: false);
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      result = commit(command).SingleOrDefault();
      transaction.Commit();
      writes.Add(write.Elapsed.TotalMilliseconds);
    }

    var total = clock.Elapsed;
    Require(result.Result.Success, "The sweep completes its item.");
    Require(Scalar<long>(database.Path, $"SELECT COUNT(*) FROM thumbnail_artifacts WHERE {LibraryPathRules.FullPathSql};") == 0, "No preview is left stored by a full path.");
    static string Spread(List<double> times) => string.Create(CultureInfo.InvariantCulture, $"median {times.Order().ElementAt(times.Count / 2):F0} ms, longest {times.Max():F0} ms");
    Console.WriteLine(string.Create(
        CultureInfo.InvariantCulture,
        $"Sweep: {result.Result.OutputFields![LibraryPathStageContracts.LibraryPathsField.Value]} previews stored in {total.TotalSeconds:F1} s over {reads.Count} passes of up to {StoreLibraryPathsStageExecutor.RowsPerPass}; reads {Spread(reads)}; writes {Spread(writes)}."));

    clock.Restart();
    LibraryPathRules.RequestStale(database.Path, derivations = new EngineDerivationRequests());
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Startup check of the repaired library: {clock.Elapsed.TotalMilliseconds:F0} ms."));
    Require(!derivations.AnyPending, "A repaired library asks for nothing.");

    Execute(database.Path, "DROP TABLE library_path_rules;");
    clock.Restart();
    LibraryPathRules.RequestStale(database.Path, derivations);
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Startup check of a library that stores every path relative to its folder, without the version: {clock.Elapsed.TotalMilliseconds:F0} ms (reads every preview once)."));
    Require(!derivations.AnyPending, "A library whose previews are all stored relative to its folder asks for nothing.");

    var libraryFolder = LibraryFiles.Folder(database.Path);
    var paths = Strings(database.Path, "SELECT file_path FROM thumbnail_artifacts;");
    clock.Restart();
    var resolved = paths.Select(path => LibraryFiles.FullPath(libraryFolder, path)).Count(path => path.Length > 0);
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Reading: {resolved} stored previews turned into full paths in {clock.Elapsed.TotalMilliseconds:F0} ms ({clock.Elapsed.TotalMilliseconds * 1000 / resolved:F2} µs each)."));
  }

  /// <summary>
  /// A file in the library folder is stored relative to it with '/' between the names, and read back as its full path
  /// in the folder the library is in now; a file outside it, a folder that only starts with the library folder's name
  /// among them, keeps its full path. A full path of another computer is never read as one relative to the library.
  /// </summary>
  private static void APathInTheLibraryFolderIsStoredRelativeToIt()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "library-path-tests", Guid.NewGuid().ToString("N"));
    var library = Path.Combine(root, "Library");
    var tier = Path.Combine(library, "thumbnails", "ab", "file_copy_revision_ab12_small.jpg");
    Require(LibraryFiles.Stored(library, tier) == "thumbnails/ab/file_copy_revision_ab12_small.jpg", "A preview in the library folder is stored relative to it, with '/' between the names.");
    Require(LibraryFiles.FullPath(library, "thumbnails/ab/file_copy_revision_ab12_small.jpg") == tier, "A stored preview reads as its full path in the library folder.");
    var moved = Path.Combine(root, "Elsewhere", "Library");
    Require(LibraryFiles.FullPath(moved, LibraryFiles.Stored(library, tier)) == Path.Combine(moved, "thumbnails", "ab", "file_copy_revision_ab12_small.jpg"), "A moved library reads its previews in its new folder.");
    if (OperatingSystem.IsWindows())
    {
      Require(LibraryFiles.Stored(library.ToUpperInvariant(), tier) == "thumbnails/ab/file_copy_revision_ab12_small.jpg", "Windows paths ignore letter case, so another case of the folder is the same folder.");
    }

    var outside = Path.Combine(root, "Library2", "thumbnails", "ab", "x_small.jpg");
    Require(LibraryFiles.Stored(library, outside) == Path.GetFullPath(outside), "A folder that only starts with the library folder's name is outside it.");
    Require(LibraryFiles.FullPath(library, outside) == outside, "A full path reads as itself.");
    Require(LibraryFiles.Stored(library, library) == Path.GetFullPath(library), "The library folder itself is no file in it.");
    foreach (var full in new[] { "C:\\Pictures\\x.jpg", "c:/Pictures/x.jpg", "\\\\nas\\share\\x.jpg", "/Users/me/x.jpg" })
    {
      Require(LibraryFiles.IsFullPath(full) && LibraryFiles.FullPath(library, full) == full, $"'{full}' is a full path on any computer.");
    }

    Require(!LibraryFiles.IsFullPath("thumbnails/ab/x.jpg"), "A path relative to the library folder is no full path.");
  }

  /// <summary>
  /// The sweep stores every preview in the library folder relative to it, and the preview of one copied from another
  /// folder by the place of the library's own thumbnail cache where it holds the same file; a preview outside the
  /// library keeps its full path and is reported. Stopped after one pass and run again by a new executor, as after a
  /// restart, it ends the same, records the version once, and a sweep over the repaired library writes nothing.
  /// </summary>
  private static void TheSweepStoresEveryPathOnceAndEndsTheSameAfterAStop()
  {
    using var database = CreateDatabase();
    var root = Path.GetDirectoryName(database.Root)!;
    var earlier = Path.Combine(root, Guid.NewGuid().ToString("N"));
    var outside = Path.Combine(root, Guid.NewGuid().ToString("N"));
    try
    {
      var photos = Enumerable.Range(0, 5).Select(index => SeedPreviews(database, $"sweep_{index}")).ToArray();
      var copied = SeedPreviews(database, "sweep_copied");
      var away = SeedPreviews(database, "sweep_outside");
      StoreFullPaths(database);
      // A photo the library had in an earlier folder of its own, and one whose previews are in a cache elsewhere.
      Execute(database.Path, "UPDATE thumbnail_artifacts SET file_path = replace(file_path, $library, $earlier) WHERE revision_id = $id;", ("$library", database.Root), ("$earlier", earlier), ("$id", copied));
      Execute(database.Path, "UPDATE thumbnail_artifacts SET file_path = replace(file_path, $library, $outside) WHERE revision_id = $id;", ("$library", database.Root), ("$outside", outside), ("$id", away));
      foreach (var tier in ThumbnailTiers.DefaultEnabled)
      {
        File.Delete(ThumbnailPaths.AbsoluteFile(database.CacheRoot, away, tier, ThumbnailTiers.JpegFormat));
      }
      var outsideRows = Strings(database.Path, $"SELECT file_path FROM thumbnail_artifacts WHERE revision_id = '{away}' ORDER BY size_tier;");
      Require(Scalar<long>(database.Path, $"SELECT COUNT(*) FROM thumbnail_artifacts WHERE {LibraryPathRules.FullPathSql};") == 21, "Every preview of the library made before is stored by its full path.");

      var first = Pass(new StoreLibraryPathsStageExecutor(database.Path, rowsPerPass: 4), database);
      Require(first.Count == 0, "A pass that leaves previews to read returns its item to the queue.");
      Require(Scalar<long>(database.Path, $"SELECT COUNT(*) FROM thumbnail_artifacts WHERE {LibraryPathRules.FullPathSql};") == 17, "The first pass stores the four previews it read.");
      Require(ScalarOrNull(database.Path, "SELECT name FROM sqlite_master WHERE name = 'library_path_rules';") is null || ScalarOrNull(database.Path, "SELECT version FROM library_path_rules;") is null, "A sweep that stopped part-way records no version.");

      // The engine stopped: a new executor starts the sweep again.
      var executor = new StoreLibraryPathsStageExecutor(database.Path, rowsPerPass: 4);
      var (result, passes) = RunToEnd(executor, database);
      Require(result.Success, "The sweep completes its item.");
      Require(passes == 6, $"Four passes store the 17 previews left, and two passes over the three outside the library find nothing to store; took {passes}.");
      Require(result.OutputFields![LibraryPathStageContracts.LibraryPathsField.Value] == "14", $"The sweep reports the previews it stored; got {result.OutputFields[LibraryPathStageContracts.LibraryPathsField.Value]}.");
      var warning = result.Warnings?.SingleOrDefault();
      Require(warning is { WarningType: "previews_outside_library" } && JsonSerializer.Serialize(warning.Details).Contains("sweep_outside_large.jpg", StringComparison.Ordinal), "The previews outside the library are reported with their paths.");
      Require(Scalar<long>(database.Path, "SELECT version FROM library_path_rules;") == LibraryPathRules.Version, "The sweep records the version when it ends.");

      foreach (var revision in photos.Append(copied))
      {
        foreach (var (tier, path) in Rows(database, revision))
        {
          Require(path == ThumbnailPaths.RelativeFile(revision, tier, ThumbnailTiers.JpegFormat), $"The {tier} preview of {revision} is stored relative to the library folder; got '{path}'.");
        }
      }

      Require(Strings(database.Path, $"SELECT file_path FROM thumbnail_artifacts WHERE revision_id = '{away}' ORDER BY size_tier;").SequenceEqual(outsideRows), "The previews outside the library keep their full paths.");

      var before = Strings(database.Path, "SELECT file_path FROM thumbnail_artifacts ORDER BY rowid;");
      var again = RunToEnd(new StoreLibraryPathsStageExecutor(database.Path, rowsPerPass: 4), database);
      Require(again.Passes == 1 && again.Result.OutputFields![LibraryPathStageContracts.LibraryPathsField.Value] == "0", "A sweep over the repaired library ends in one pass and stores nothing.");
      Require(Strings(database.Path, "SELECT file_path FROM thumbnail_artifacts ORDER BY rowid;").SequenceEqual(before), "A second sweep changes no preview.");
    }
    finally
    {
      TestFileSystem.DeleteDirectoryWithRetry(earlier);
      TestFileSystem.DeleteDirectoryWithRetry(outside);
    }
  }

  /// <summary>
  /// A pass whose write the engine did not keep (a lease lost before the commit) leaves its previews stored by full
  /// paths; the sweep reads every preview once more before it ends, so it stores them and records the version only then.
  /// </summary>
  private static void AWriteTheEngineDidNotKeepIsFoundAgainBeforeTheSweepEnds()
  {
    using var database = CreateDatabase();
    foreach (var index in Enumerable.Range(0, 3))
    {
      SeedPreviews(database, $"lost_{index}");
    }

    StoreFullPaths(database);
    var executor = new StoreLibraryPathsStageExecutor(database.Path, rowsPerPass: 4);
    using (var lane = executor.OpenLane(LaneContext(database)))
    {
      // The commit of the first pass is dropped, as the engine drops a batch whose lease it lost.
      _ = lane.ExecuteBatch(new[] { WorkItem() }, CancellationToken.None);
    }

    var (result, _) = RunToEnd(executor, database);
    Require(result.Success, "The sweep completes its item.");
    Require(Scalar<long>(database.Path, $"SELECT COUNT(*) FROM thumbnail_artifacts WHERE {LibraryPathRules.FullPathSql};") == 0, "The previews of the dropped pass are stored relative to the library before the sweep ends.");
  }

  /// <summary>
  /// The startup check asks for the sweep, as work over the whole library, only while previews are stored by full paths
  /// and the version is not recorded; a library whose previews all are stored relative to its folder records the
  /// version at once.
  /// </summary>
  private static void TheStartupCheckAsksForTheSweepOnlyForALibraryMadeBefore()
  {
    using var database = CreateDatabase();
    SeedPreviews(database, "check_a");
    var derivations = new EngineDerivationRequests();
    LibraryPathRules.RequestStale(database.Path, derivations);
    Require(!derivations.AnyPending && Scalar<long>(database.Path, "SELECT version FROM library_path_rules;") == LibraryPathRules.Version, "A library made with relative paths records the version at once and asks for nothing.");

    StoreFullPaths(database);
    LibraryPathRules.RequestStale(database.Path, derivations);
    var asked = derivations.Take(_ => false);
    Require(asked.Count == 1 && asked[0].Derivation == EngineDerivationRequests.LibraryPaths && asked[0].WholeLibrary && asked[0].MinnexItemIds.Count == 0 && asked[0].Reason.RulesName == "library_paths", "A library made before asks for the sweep as work over the whole library, by the rules for its paths.");
    Require(ScalarOrNull(database.Path, "SELECT version FROM library_path_rules;") is null, "The version waits for the sweep to end.");

    RunToEnd(new StoreLibraryPathsStageExecutor(database.Path), database);
    LibraryPathRules.RequestStale(database.Path, derivations);
    Require(!derivations.AnyPending, "Once the sweep ended, the library asks for nothing at the next start.");
  }

  /// <summary>A photo with its three previews made in the library's thumbnail cache; returns its revision.</summary>
  private static string SeedPreviews(TestDatabase database, string id)
  {
    var item = SeedLibraryItem(database.Path, id, Path.Combine(database.Root, "photos", $"{id}.jpg"), 400, 300);
    new ThumbnailRepository(database.Path).ReplaceArtifactSet(database, item.RevisionId, CompleteSet(item.RevisionId, database.CacheRoot, 400, 300), ThumbnailTiers.DefaultEnabled);
    return item.RevisionId;
  }

  /// <summary>Stores every preview by its full path, as a library made before did, without the version.</summary>
  private static void StoreFullPaths(TestDatabase database)
  {
    var libraryFolder = LibraryFiles.Folder(database.Path);
    using var connection = OpenConnection(database.Path);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "SELECT rowid, file_path FROM thumbnail_artifacts;";
    var rows = new List<(long RowId, string Path)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        rows.Add((reader.GetInt64(0), reader.GetString(1)));
      }
    }

    command.CommandText = "UPDATE thumbnail_artifacts SET file_path = $path WHERE rowid = $rowId;";
    foreach (var (rowId, path) in rows)
    {
      command.Parameters.Clear();
      command.Parameters.AddWithValue("$path", LibraryFiles.FullPath(libraryFolder, path));
      command.Parameters.AddWithValue("$rowId", rowId);
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
    command.CommandText = "DROP TABLE IF EXISTS library_path_rules;";
    command.ExecuteNonQuery();
    transaction.Commit();
  }

  /// <summary>
  /// A library made before with <paramref name="revisions"/> photos of three previews each and
  /// <paramref name="displays"/> display images, every one stored by its full path, with paths and settings as long as
  /// a real library's.
  /// </summary>
  private static void SeedScaleLibrary(TestDatabase database, int revisions, int displays)
  {
    using var connection = OpenConnection(database.Path);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        INSERT INTO source_folders (id, name, root_name, ignores_case, created_at) VALUES ('source_folder_scale', 'Scale', 'Scale', 1, '2026-01-01T00:00:00.000Z');
        CREATE TEMP TABLE scale_photos AS
          WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < $revisions)
          SELECT i, lower(hex(randomblob(16))) AS g FROM n;
        INSERT INTO minnex_items (id, canonical_file_copy_id, shown_revision_id, display_name, created_at, updated_at)
          SELECT 'minnex_item_' || g, 'file_copy_' || g, 'file_copy_revision_' || g, 'photo', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z' FROM scale_photos;
        INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
          SELECT 'file_copy_' || g, 'source_folder_scale', 'camera/events/' || i || '.jpg', 'CAMERA/EVENTS', i || '.JPG', 'jpg', 'minnex_item_' || g, 'present', 3808967, 0,
                 'file_copy_revision_' || g, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z' FROM scale_photos;
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
          SELECT 'file_copy_revision_' || g, 'file_copy_' || g, 1, 'active', 3808967, 0, '2026-01-01T00:00:00.000Z' FROM scale_photos;
        INSERT INTO thumbnail_artifacts (id, revision_id, size_tier, file_path, width, height, file_size_bytes, format, generated_at, artifact_class,
                                         decode_path, encode_path, quality, settings, source_lineage, content_sha256)
          SELECT 'file_copy_revision_' || p.g || '_' || t.tier, 'file_copy_revision_' || p.g, t.tier,
                 $cache || substr(p.g, 1, 2) || $separator || 'file_copy_revision_' || p.g || '_' || t.tier || '.jpg',
                 1024, 768, 150000, 'jpeg', '2026-01-01T00:00:00.000Z', 'derived_thumbnail', 'libvips-still', 'libvips-jpeg', 88,
                 '{"max_dimension":1024,"quality":88,"format":"jpeg"}',
                 json_object('item_id', 'file_copy_revision_' || p.g, 'relative_path', 'camera/events/2012-07-25 18.00.00 ' || p.i || '.jpg', 'byte_size', 3808967, 'sha256', NULL),
                 lower(hex(randomblob(32)))
          FROM scale_photos AS p
          JOIN (SELECT 'small' AS tier UNION ALL SELECT 'medium' UNION ALL SELECT 'large') AS t
          UNION ALL
          SELECT 'file_copy_revision_' || p.g || '_display', 'file_copy_revision_' || p.g, 'display',
                 $cache || substr(p.g, 1, 2) || $separator || 'file_copy_revision_' || p.g || '_display.jpg',
                 2048, 1536, 400000, 'jpeg', '2026-01-01T00:00:00.000Z', 'derived_thumbnail', 'libvips-still', 'libvips-jpeg', 85,
                 '{"max_dimension":2048,"quality":85,"format":"jpeg"}',
                 json_object('item_id', 'file_copy_revision_' || p.g, 'relative_path', 'camera/events/' || p.i || '.jpg', 'byte_size', 3808967, 'sha256', NULL),
                 lower(hex(randomblob(32)))
          FROM scale_photos AS p WHERE p.i <= $displays;
        DROP TABLE temp.scale_photos;
        """;
    command.Parameters.AddWithValue("$revisions", revisions);
    command.Parameters.AddWithValue("$displays", displays);
    command.Parameters.AddWithValue("$cache", Path.Combine(LibraryFiles.Folder(database.Path), "thumbnails") + Path.DirectorySeparatorChar);
    command.Parameters.AddWithValue("$separator", Path.DirectorySeparatorChar.ToString());
    command.ExecuteNonQuery();
    transaction.Commit();
  }

  private static (StageExecutionResult Result, int Passes) RunToEnd(StoreLibraryPathsStageExecutor executor, TestDatabase database)
  {
    for (var passes = 1; passes <= 100; passes++)
    {
      if (Pass(executor, database).SingleOrDefault() is { } done)
      {
        return (done.Result, passes);
      }
    }

    throw new InvalidOperationException("The sweep never ended.");
  }

  private static IReadOnlyList<StageItemResult> Pass(StoreLibraryPathsStageExecutor executor, TestDatabase database) =>
      PipelineEngineTestSupport.RunLaneBatch(executor, database.Path, "job_library_paths", "subtask_library_paths", LibraryPathStageContracts.StoreLibraryPathsStageId, new[] { WorkItem() }, NoJobParams);

  private static StageLaneContext LaneContext(TestDatabase database) => new(
      database.Path,
      "job_library_paths",
      "subtask_library_paths",
      LibraryPathStageContracts.StoreLibraryPathsStageId,
      PipelineExecutionClass.ConvergenceSweep,
      NoJobParams,
      LaneIndex: 0,
      ReportIoSample: (_, _) => { });

  private static PipelineWorkItem WorkItem() => new("item_library_paths", 0, FilePath: null, DiscoveredFileId: null, MinnexItemId: "minnex_item_seed");

  private static IReadOnlyList<(string Tier, string Path)> Rows(TestDatabase database, string revisionId)
  {
    using var connection = OpenConnection(database.Path);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT size_tier, file_path FROM thumbnail_artifacts WHERE revision_id = $id ORDER BY size_tier;";
    command.Parameters.AddWithValue("$id", revisionId);
    using var reader = command.ExecuteReader();
    var rows = new List<(string, string)>();
    while (reader.Read())
    {
      rows.Add((reader.GetString(0), reader.GetString(1)));
    }

    return rows;
  }

  private static IReadOnlyList<string> Strings(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    var values = new List<string>();
    while (reader.Read())
    {
      values.Add(reader.GetString(0));
    }

    return values;
  }
}
