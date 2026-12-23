using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

internal static class DiscoveryStageExecutorTests
{
  public static void Run()
  {
    EmitsDiscoveredMediaInBatches();
    ContinuesAfterMissingSourceFolderWarning();
    EmitsNothingWhenTheSameJobIsWalkedAgain();
    ResumesAJobOfAFolderAndItsParent();
    IncludesHiddenFilesWhenJobRequestsThem();
    ThrowsWithoutWritingRowsWhenTokenIsCancelled();
    WalkGoesOnWhileASlowEmitCommits();
    RunsDiscoveryThroughTheEngine();
    EndsWithErrorsThroughTheEngineWhenASourceFolderIsMissing();
    CompletesThroughTheEngineDespiteAResourceWarningOnItsSubtask();
  }

  private static void IncludesHiddenFilesWhenJobRequestsThem()
  {
    using var root = CreateRoot();
    Write(Path.Combine(root.Path, ".hidden", "hidden.jpg"), "hidden");
    using var database = CreateDatabase();
    var created = CreateDiscoveryJob(database.Path, "job_hidden", JobParams(new[] { root.Path }, includeHidden: true));

    var run = RunDiscovery(database.Path, created.JobId);

    Require(run.Items.Count == 1, "Discovery should include hidden media when the job asks for it.");
    Require(Scalar<string>(database.Path, "SELECT relative_path FROM discovered_files WHERE job_id = 'job_hidden';").Replace('\\', '/') == ".hidden/hidden.jpg", "Hidden media should keep its source-relative path.");
  }

  private static void ThrowsWithoutWritingRowsWhenTokenIsCancelled()
  {
    using var root = CreateRoot();
    Write(Path.Combine(root.Path, "photo.jpg"), "media");
    using var database = CreateDatabase();
    var created = CreateDiscoveryJob(database.Path, "job_cancelled", JobParams(new[] { root.Path }));
    var subtaskId = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_cancelled' AND stage_id = 'discovery';");
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();

    var cancelled = false;
    try
    {
      PipelineEngineTestSupport.RunGenerator(new DiscoveryStageExecutor(database.Path, contentCheck: MediaContentCheck.ByExtensionOnly), database.Path, created.JobId, subtaskId, PipelineReferenceStages.DiscoveryStageId, JobParams(new[] { root.Path }), cancellation.Token);
    }
    catch (OperationCanceledException)
    {
      cancelled = true;
    }

    Require(cancelled, "A cancelled walk should end with OperationCanceledException.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM discovered_files WHERE job_id = 'job_cancelled';") == 0, "A cancelled walk should write no discovered files.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_cancelled';") == 0, "A cancelled walk should write no item rows.");
  }

  /// <summary>
  /// Every emit of a slow sink waits before it commits. The walk goes on meanwhile, so the emit
  /// after the first takes the many files the walk found during the first one, and every file is
  /// still emitted once, in walk order.
  /// </summary>
  private static void WalkGoesOnWhileASlowEmitCommits()
  {
    const int fileCount = 1_000;
    using var root = CreateRoot();
    var paths = Enumerable.Range(0, fileCount)
        .Select(index => Path.GetFullPath(Write(Path.Combine(root.Path, $"IMG_{index:D4}.jpg"), $"photo {index}")))
        .ToArray();
    using var database = CreateDatabase();
    var created = CreateDiscoveryJob(database.Path, "job_slow_emit", JobParams(new[] { root.Path }));
    var subtaskId = Scalar<string>(database.Path, "SELECT id FROM job_subtasks WHERE job_id = 'job_slow_emit' AND stage_id = 'discovery';");
    var sink = new DelayingItemSink(database.Path, TimeSpan.FromMilliseconds(300));

    new DiscoveryStageExecutor(database.Path, contentCheck: MediaContentCheck.ByExtensionOnly).Generate(
        new ItemSourceContext(database.Path, created.JobId, subtaskId, PipelineReferenceStages.DiscoveryStageId, JobParams(new[] { root.Path })),
        sink,
        CancellationToken.None);

    // The emits without items record the job's source folders before the walk and its outcome after it.
    var itemBatches = sink.BatchSizes.Where(size => size > 0).ToArray();
    var batches = string.Join(", ", sink.BatchSizes);
    Require(itemBatches[0] == 32, $"The first emit of files should take 32 files, so downstream stages start early; batches: {batches}.");
    Require(itemBatches.Length > 1 && itemBatches[1] >= fileCount / 2, $"The walk should go on while the first emit waits, so the next emit takes far more files; batches: {batches}.");
    Require(sink.Items.Select(item => item.FilePath!).Order(StringComparer.Ordinal).SequenceEqual(paths.Order(StringComparer.Ordinal), StringComparer.Ordinal) && sink.Items.Count == paths.Length, "Every file should be emitted once.");
    Require(!sink.Items.Select(item => item.FilePath!).SequenceEqual(paths), "Files are emitted in a mixed order, not in name order, so photos arrive from all over the folder.");
  }

  private static void RunsDiscoveryThroughTheEngine()
  {
    using var root = CreateRoot();
    var photo = Write(Path.Combine(root.Path, "IMG_0001.JPG"), "not really a jpeg");
    var video = Write(Path.Combine(root.Path, "nested", "CLIP_0001.MP4"), "not really a video");
    var zero = Write(Path.Combine(root.Path, "empty.PNG"), string.Empty);
    Write(Path.Combine(root.Path, "IMG_0001.xmp"), "sidecar");
    Write(Path.Combine(root.Path, "notes.txt"), "unsupported");
    Write(Path.Combine(root.Path, ".hidden", "hidden.jpg"), "hidden");
    var before = Snapshot(photo, video, zero);
    using var database = CreateDatabase();
    var created = CreateDiscoveryJob(database.Path, "job_discovery_engine", JobParams(new[] { root.Path }));
    var engine = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { new DiscoveryStageExecutor(database.Path, contentCheck: MediaContentCheck.ByExtensionOnly) }));

    engine.Tick();

    var state = new PipelineJobStateService(database.Path).GetJobState(created.JobId);
    var discovery = state.Subtasks.Single(subtask => subtask.StageId == PipelineReferenceStages.DiscoveryStageId);
    Require(discovery.PersistedState == SubtaskState.Completed, $"A zero-byte warning should leave Discovery completed, since warnings do not make it an error; got {discovery.PersistedState}.");
    Require(discovery.Counts.TotalItems == 3 && discovery.Counts.CompletedItems == 3, "Discovery counts should track the discovered media.");
    Require(state.DerivedState == JobState.Completed, $"The Discovery-only job should complete; got {state.DerivedState}.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM discovered_files WHERE job_id = 'job_discovery_engine' AND file_format IN ('jpg', 'mp4', 'png');") == 3, "Discovery should store the supported media with normalized formats.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM discovered_files WHERE relative_path LIKE '%.xmp' OR relative_path LIKE '%.txt' OR relative_path LIKE '%hidden%';") == 0, "Discovery should skip sidecars, unsupported files and hidden folders by default.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_subtask_items WHERE job_id = 'job_discovery_engine' AND state = 'completed';") == 3, "Discovery should create completed item rows.");
    Require(
        Scalar<int>(database.Path, """
            SELECT COUNT(*)
            FROM job_subtask_items AS item
            JOIN discovered_files AS file ON file.id = item.discovered_file_id
            JOIN file_copies AS copy ON copy.id = file.file_copy_id
            WHERE item.job_id = 'job_discovery_engine'
              AND json_extract(item.output_fields, '$.discovered_file_path') = item.file_path
              AND json_extract(item.output_fields, '$.relative_path') = file.relative_path
              AND json_extract(item.output_fields, '$.source_folder_id') = copy.source_folder_id
              AND json_extract(item.output_fields, '$.file_copy_id') = file.file_copy_id
              AND json_extract(item.output_fields, '$.revision_id') = file.revision_id
              AND json_extract(item.output_fields, '$.minnex_item_id') = copy.minnex_item_id
              AND item.minnex_item_id = copy.minnex_item_id
              AND json_extract(item.output_fields, '$.file_format') = file.file_format;
            """) == 3,
        "Each discovery item should carry the output fields of its discovered file.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_warnings WHERE job_id = 'job_discovery_engine' AND warning_type = 'zero_byte_file';") == 1, "The zero-byte media file should give one warning.");
    Require(Snapshot(photo, video, zero).SequenceEqual(before), "Discovery must not change source file contents or timestamps.");
  }

  /// <summary>
  /// A source folder that is gone when discovery walks it is an error of the import: the other
  /// folders are still discovered, and Discovery and the job end with errors.
  /// </summary>
  private static void EndsWithErrorsThroughTheEngineWhenASourceFolderIsMissing()
  {
    using var root = CreateRoot();
    Write(Path.Combine(root.Path, "IMG_0001.JPG"), "not really a jpeg");
    var removedRoot = Directory.CreateDirectory(Path.Combine(root.Path, "removed")).FullName;
    using var database = CreateDatabase();
    var created = CreateDiscoveryJob(database.Path, "job_discovery_missing", JobParams(new[] { root.Path, removedRoot }));
    TestFileSystem.DeleteDirectoryWithRetry(removedRoot);
    var engine = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { new DiscoveryStageExecutor(database.Path, contentCheck: MediaContentCheck.ByExtensionOnly) }));

    engine.Tick();

    var state = new PipelineJobStateService(database.Path).GetJobState(created.JobId);
    var discovery = state.Subtasks.Single(subtask => subtask.StageId == PipelineReferenceStages.DiscoveryStageId);
    Require(discovery.PersistedState == SubtaskState.CompletedWithErrors, $"A missing source folder should end Discovery with errors; got {discovery.PersistedState}.");
    Require(discovery.Counts.TotalItems == 1 && discovery.Counts.CompletedItems == 1, "The readable source folder should still be discovered.");
    Require(state.DerivedState == JobState.CompletedWithErrors, $"The job should end with errors; got {state.DerivedState}.");
    Require(Scalar<string>(database.Path, "SELECT priority FROM job_warnings WHERE job_id = 'job_discovery_missing' AND warning_type = 'missing_source_folder';") == "HIGH", "The missing source folder should be a high-priority warning.");
  }

  /// <summary>
  /// A high-priority warning that the resource governor recorded on the waiting Discovery subtask,
  /// such as memory pressure, is not a failure of the walk: Discovery and the job end completed.
  /// </summary>
  private static void CompletesThroughTheEngineDespiteAResourceWarningOnItsSubtask()
  {
    using var root = CreateRoot();
    Write(Path.Combine(root.Path, "IMG_0001.JPG"), "not really a jpeg");
    using var database = CreateDatabase();
    var created = CreateDiscoveryJob(database.Path, "job_discovery_pressure", JobParams(new[] { root.Path }));
    var discoveryId = created.Subtasks.Single(subtask => subtask.StageId == PipelineReferenceStages.DiscoveryStageId).SubtaskId;
    using (var connection = new SqliteConnection($"Data Source={database.Path}"))
    {
      connection.Open();
      using var command = connection.CreateCommand();
      command.CommandText = """
          INSERT INTO job_warnings (job_id, subtask_id, warning_type, priority, message, item_count, created_at)
          VALUES ('job_discovery_pressure', $subtaskId, 'memory_pressure', 'HIGH', 'Memory pressure is high.', 1, '2026-01-01T00:00:00.000Z');
          """;
      command.Parameters.AddWithValue("$subtaskId", discoveryId);
      command.ExecuteNonQuery();
    }

    var engine = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(1),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[] { new DiscoveryStageExecutor(database.Path, contentCheck: MediaContentCheck.ByExtensionOnly) }));

    engine.Tick();

    var state = new PipelineJobStateService(database.Path).GetJobState(created.JobId);
    var discovery = state.Subtasks.Single(subtask => subtask.StageId == PipelineReferenceStages.DiscoveryStageId);
    Require(discovery.PersistedState == SubtaskState.Completed, $"A resource warning should leave Discovery completed; got {discovery.PersistedState}.");
    Require(state.DerivedState == JobState.Completed, $"The job should end completed; got {state.DerivedState}.");
  }

  private static void EmitsDiscoveredMediaInBatches()
  {
    using var root = CreateRoot();
    var photo = Write(Path.Combine(root.Path, "IMG_0001.JPG"), "not really a jpeg");
    var video = Write(Path.Combine(root.Path, "nested", "CLIP_0001.MP4"), "not really a video");
    var zero = Write(Path.Combine(root.Path, "empty.PNG"), string.Empty);
    Write(Path.Combine(root.Path, "IMG_0001.xmp"), "sidecar");
    Write(Path.Combine(root.Path, "notes.txt"), "unsupported");
    Write(Path.Combine(root.Path, ".hidden", "hidden.jpg"), "hidden");
    var bulk = Enumerable.Range(0, 300)
        .Select(index => Write(Path.Combine(root.Path, "bulk", $"IMG_{index:D4}.jpg"), $"photo {index}"))
        .ToArray();
    var media = bulk.Concat(new[] { photo, video, zero }).ToArray();
    var expectedPaths = media.Select(Path.GetFullPath).ToHashSet(StringComparer.Ordinal);
    var before = Snapshot(media);
    using var database = CreateDatabase();
    var created = CreateDiscoveryJob(database.Path, "job_discovery", JobParams(new[] { root.Path }));

    var run = RunDiscovery(database.Path, created.JobId);

    Require(run.Items.Count == expectedPaths.Count, $"Discovery should emit one item per supported media file, but emitted {run.Items.Count}.");
    Require(run.Items.Select(item => item.FilePath!).ToHashSet(StringComparer.Ordinal).SetEquals(expectedPaths), "Discovery should emit exactly the supported, visible media files.");
    var discoveredIds = DiscoveredFileIdsByPath(database.Path, created.JobId);
    Require(discoveredIds.Count == expectedPaths.Count, "Discovery should persist one discovered file row per emitted item.");
    Require(run.Items.All(item => item.DiscoveredFileId is not null && discoveredIds[item.FilePath!] == item.DiscoveredFileId), "Every emitted item should carry the id of its discovered file row.");
    Require(Scalar<int>(database.Path, "SELECT new_files FROM job_source_folders WHERE job_id = 'job_discovery';") == expectedPaths.Count, "The job's source folder should count its new files.");
    Require(Scalar<string>(database.Path, "SELECT file_format FROM discovered_files WHERE relative_path LIKE '%CLIP_0001.MP4';") == "mp4", "Discovery should store normalized file formats.");
    Require(Scalar<string>(database.Path, "SELECT location.root_path FROM job_source_folders AS job JOIN source_folder_locations AS location ON location.source_folder_id = job.source_folder_id WHERE job.job_id = 'job_discovery';") == Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Path)), "The source folder should record its root on this host.");

    var zeroByteWarning = run.Warnings.Single(warning => warning.Warning.WarningType == "zero_byte_file");
    Require(zeroByteWarning.Warning.Message == "Discovered a zero-byte media file.", "The zero-byte warning should use a stable message.");
    Require(JsonSerializer.Serialize(zeroByteWarning.Details).Contains("empty.PNG", StringComparison.Ordinal), "The zero-byte warning details should name the file.");
    Require(run.Warnings.Count == 1 && zeroByteWarning.Warning.Priority == EventPriority.Normal, "Only the zero-byte file should produce a warning, of normal priority.");
    Require(Snapshot(media).SequenceEqual(before), "Discovery must not modify source file contents or timestamps.");
  }

  private static void ContinuesAfterMissingSourceFolderWarning()
  {
    using var root = CreateRoot();
    var photo = Write(Path.Combine(root.Path, "photo.jpg"), "media");
    var removedRoot = Directory.CreateDirectory(Path.Combine(root.Path, "removed")).FullName;
    using var database = CreateDatabase();
    var created = CreateDiscoveryJob(database.Path, "job_missing", JobParams(new[] { removedRoot, root.Path }));
    TestFileSystem.DeleteDirectoryWithRetry(removedRoot);

    var run = RunDiscovery(database.Path, created.JobId);

    Require(run.Items.Count == 1 && run.Items[0].FilePath == Path.GetFullPath(photo), "Discovery should emit the files of readable source folders after a missing folder.");
    var warning = run.Warnings.Single();
    Require(warning.Warning.WarningType == "missing_source_folder" && warning.Warning.Priority == EventPriority.High, "A missing source folder should produce a high-priority missing_source_folder warning.");
    Require(!warning.Warning.Message.Contains("removed", StringComparison.OrdinalIgnoreCase), "Walker warning messages should be stable and leave the path out.");
    Require(JsonSerializer.Serialize(warning.Details).Contains("removed", StringComparison.Ordinal), "Walker warning details should carry the path.");
  }

  private static void EmitsNothingWhenTheSameJobIsWalkedAgain()
  {
    using var root = CreateRoot();
    Write(Path.Combine(root.Path, "photo.jpg"), "media");
    Write(Path.Combine(root.Path, "empty.jpg"), string.Empty);
    using var database = CreateDatabase();
    var created = CreateDiscoveryJob(database.Path, "job_retry", JobParams(new[] { root.Path }));

    var firstRun = RunDiscovery(database.Path, created.JobId);
    var secondRun = RunDiscovery(database.Path, created.JobId);

    Require(firstRun.Items.Count == 2, "The first walk should emit both files.");
    Require(secondRun.Items.Count == 0, "A second walk of the same job should emit no items.");
    Require(secondRun.Warnings.Count == 0, "A second walk should not repeat warnings for files it already discovered.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM discovered_files WHERE job_id = 'job_retry';") == 2, "A second walk should keep one discovered file row per source file.");
    Require(Scalar<int>(database.Path, "SELECT new_files FROM job_source_folders WHERE job_id = 'job_retry';") == 2, "A second walk should not double-count new files.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM file_copies;") == 2 && Scalar<int>(database.Path, "SELECT COUNT(*) FROM minnex_items;") == 2, "A second walk should create no file copies or minnex items.");
  }

  /// <summary>
  /// An import of a folder and the folder that holds it: the parent absorbs the child's source folder. A resumed walk
  /// finds the child recorded as part of the parent, records nothing twice, and emits nothing new.
  /// </summary>
  private static void ResumesAJobOfAFolderAndItsParent()
  {
    using var root = CreateRoot();
    var child = Path.Combine(root.Path, "Health", "Exports");
    Write(Path.Combine(child, "workout.jpg"), "media");
    Write(Path.Combine(root.Path, "Health", "photo.jpg"), "media");
    using var database = CreateDatabase();
    var created = CreateDiscoveryJob(database.Path, "job_nested", JobParams(new[] { child, Path.Combine(root.Path, "Health") }));

    var firstRun = RunDiscovery(database.Path, created.JobId);
    var secondRun = RunDiscovery(database.Path, created.JobId);

    Require(firstRun.Items.Count == 2, $"The first walk should emit both files once; got {firstRun.Items.Count}.");
    Require(secondRun.Items.Count == 0, "A resumed walk of a folder and its parent should emit nothing new.");
    Require(Scalar<int>(database.Path, "SELECT COUNT(*) FROM job_source_folders WHERE job_id = 'job_nested';") == 2, "Each selected folder is recorded once.");
  }

  private static PipelineEngineTestSupport.GeneratorRun RunDiscovery(string databasePath, string jobId)
  {
    var subtaskId = Scalar<string>(databasePath, $"SELECT id FROM job_subtasks WHERE job_id = '{jobId}' AND stage_id = 'discovery';");
    using var jobParams = JsonDocument.Parse(Scalar<string>(databasePath, $"SELECT job_params FROM jobs WHERE id = '{jobId}';"));
    var executor = new DiscoveryStageExecutor(databasePath, utcNow: () => DateTimeOffset.Parse("2026-01-01T00:00:01.000Z", System.Globalization.CultureInfo.InvariantCulture), contentCheck: MediaContentCheck.ByExtensionOnly);
    return PipelineEngineTestSupport.RunGenerator(executor, databasePath, jobId, subtaskId, PipelineReferenceStages.DiscoveryStageId, jobParams.RootElement.Clone());
  }

  private static Dictionary<string, string> DiscoveredFileIdsByPath(string databasePath, string jobId)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT location.root_path, file.relative_path, file.id
        FROM discovered_files AS file
        JOIN job_source_folders AS job ON job.id = file.job_source_folder_id
        JOIN source_folder_locations AS location ON location.source_folder_id = job.source_folder_id
        WHERE file.job_id = $jobId;
        """;
    command.Parameters.AddWithValue("$jobId", jobId);
    using var reader = command.ExecuteReader();
    var ids = new Dictionary<string, string>(StringComparer.Ordinal);
    while (reader.Read())
    {
      ids.Add(PathKeys.ToAbsolute(reader.GetString(0), reader.GetString(1)), reader.GetString(2));
    }

    return ids;
  }

  private static CreatedPipelineJob CreateDiscoveryJob(string databasePath, string jobId, JsonElement jobParams)
  {
    var service = new PipelineJobCreationService(
        databasePath,
        PipelineReferenceStages.CreateRegistry(),
        () => DateTimeOffset.Parse("2026-01-01T00:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture),
        () => jobId);
    return service.Create(new PipelineJobCreationRequest(
        PipelineJobType.Import,
        $"Discovery fixture {jobId}",
        new[] { PipelineReferenceStages.DiscoveryStageId },
        JobParams: jobParams));
  }

  private static JsonElement JobParams(IReadOnlyList<string> sourceFolders, bool includeHidden = false)
  {
    using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
    {
      sourceFolders,
      scanOptions = new
      {
        followSymlinks = true,
        includeHidden,
      },
    }));
    return document.RootElement.Clone();
  }

  private static TestRoot CreateRoot()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "discovery-stage-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    return new TestRoot(root);
  }

  private static string Write(string path, string content)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new InvalidOperationException($"Missing directory for {path}."));
    File.WriteAllText(path, content);
    File.SetLastWriteTimeUtc(path, DateTime.Parse("2026-01-02T03:04:05.000Z", null, System.Globalization.DateTimeStyles.AdjustToUniversal));
    return path;
  }

  private static string[] Snapshot(params string[] paths) =>
      paths.Select(path => $"{path}|{File.ReadAllText(path)}|{File.GetLastWriteTimeUtc(path):O}").ToArray();

  private static TestDatabase CreateDatabase()
  {
    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "discovery-stage-db-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    var databasePath = Path.Combine(root, "minnex-discovery.sqlite");
    var connectionString = new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWriteCreate,
      Pooling = false,
    }.ToString();

    using var connection = new SqliteConnection(connectionString);
    connection.Open();
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                migration_id TEXT PRIMARY KEY,
                applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
                description TEXT NOT NULL
            );
            """;
    command.ExecuteNonQuery();
    TestLibrarySchema.Apply(command);
    transaction.Commit();

    return new TestDatabase(root, databasePath);
  }

  private static T Scalar<T>(string databasePath, string sql)
  {
    using var connection = OpenConnection(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var value = command.ExecuteScalar();
    if (value is null || value is DBNull)
    {
      throw new InvalidOperationException($"Expected scalar value for query: {sql}");
    }

    return (T)Convert.ChangeType(value, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static SqliteConnection OpenConnection(string databasePath)
  {
    var connectionString = new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWrite,
      Pooling = false,
    }.ToString();
    var connection = new SqliteConnection(connectionString);
    connection.Open();
    return connection;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>Waits before each emit, then commits it in one transaction, and records each emit's size.</summary>
  private sealed class DelayingItemSink : IItemSink
  {
    private readonly string databasePath;
    private readonly TimeSpan delay;

    public DelayingItemSink(string databasePath, TimeSpan delay)
    {
      this.databasePath = databasePath;
      this.delay = delay;
    }

    public List<int> BatchSizes { get; } = new();

    public List<EmittedItem> Items { get; } = new();

    public void Emit(Func<SqliteCommand, IReadOnlyList<EmittedItem>> commit)
    {
      Thread.Sleep(delay);
      using var connection = PipelineSqlite.OpenReadWrite(databasePath);
      using var transaction = connection.BeginTransaction(deferred: false);
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      var emitted = commit(command);
      transaction.Commit();
      BatchSizes.Add(emitted.Count);
      Items.AddRange(emitted);
    }

    public void Warn(StageExecutionWarning warning, object? details = null)
    {
    }
  }

  private sealed record TestRoot(string Path) : IDisposable
  {
    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Path);
  }

  private sealed record TestDatabase(string Root, string Path) : IDisposable
  {
    public void Dispose() => TestFileSystem.DeleteDirectoryWithRetry(Root);
  }
}
