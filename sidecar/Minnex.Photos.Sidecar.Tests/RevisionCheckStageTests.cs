using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// An import that leaves out Fingerprint or Generate Thumbnails still runs both checks for the
/// pending revisions of changed files, through the real engine, scan, byte checks and picture
/// checks. Extraction and resolution stand in with their output fields only, because the test
/// photos are text files the metadata tools cannot read.
/// </summary>
internal static class RevisionCheckStageTests
{
  private static readonly DateTime FileTime = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

  public static void Run()
  {
    AnImportWithoutTheCheckingStagesStillChecksChangedFiles();
    ASelectedStageNeverTakesItsFieldsFromAnAddedCheckingStage();
    Console.WriteLine("Revision check stage tests passed.");
  }

  private static void AnImportWithoutTheCheckingStagesStillChecksChangedFiles()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var folder = Directory.CreateDirectory(Path.Combine(database.Root, "photos", "edits")).FullName;
    WritePhoto(Path.Combine(folder, "kept.jpg"), extra: 0, FileTime);
    var edited = WritePhoto(Path.Combine(folder, "edited.jpg"), extra: 0, FileTime);
    var scheduler = new PipelineSchedulerService(
        database.Path,
        new PipelineSchedulerOptions(8, LaneBudget: 8),
        executorRegistry: new StageExecutorRegistry(new IPipelineStageExecutor[]
        {
          new DiscoveryStageExecutor(database.Path, contentCheck: MediaContentCheck.ByExtensionOnly),
          new OutputOnlyStage(PipelineReferenceStages.MetadataExtractionStageId, PipelineReferenceStages.RawMetadataRecordField),
          new OutputOnlyStage(PipelineReferenceStages.ResolveMetadataStageId, PipelineReferenceStages.FileCopyResolutionField),
          new FingerprintStageExecutor(database.Path),
          ThumbnailTestSupport.CreateExecutor(database, utcNow: () => DateTimeOffset.UtcNow, decoder: new MediaDecodeFixtureAdapter(request =>
              MediaDecodeResult.Succeeded(FingerprintDecodePath.LibvipsStill, PerceptualInputArtifactClass.SourceDecode, request.SourcePath, width: 64, height: 48))),
        }));

    Import(database.Path, "job_first", folder);
    Require(
        Rows(database.Path, "SELECT value FROM jobs, json_each(jobs.enabled_stages) WHERE jobs.id = 'job_first';").SequenceEqual(new[] { "discovery" }),
        "The job keeps the user's stage selection.");
    Require(
        Rows(database.Path, "SELECT value FROM jobs, json_each(json_extract(jobs.job_params, '$.revisionCheckStages')) WHERE jobs.id = 'job_first' ORDER BY value;")
            .SequenceEqual(new[] { "fingerprint", "generate_thumbnails", "metadata_extraction", "resolve_metadata" }),
        "The checking stages and the stages they need are added for pending revisions.");
    scheduler.Tick();
    Require(Scalar(database.Path, "SELECT state FROM jobs WHERE id = 'job_first';") == "completed", "The first import completes.");
    Require(
        Scalar(database.Path, "SELECT SUM(total_items) FROM job_subtasks WHERE job_id = 'job_first' AND stage_id <> 'discovery';") == "0"
        && Scalar(database.Path, "SELECT COUNT(*) FROM fingerprints;") == "0",
        "New files pass the added stages by: the import reads nothing it was not asked to.");
    Require(Counter(database.Path, "job_first", "new") == 2, "The first scan finds two new files.");

    var copyId = Scalar(database.Path, "SELECT id FROM file_copies WHERE relative_path = 'edited.jpg';");
    var earlier = Scalar(database.Path, $"SELECT active_revision_id FROM file_copies WHERE id = '{copyId}';");
    WritePhoto(edited, extra: 40, FileTime.AddMinutes(10));
    Import(database.Path, "job_second", folder);
    scheduler.Tick();
    Require(Counter(database.Path, "job_second", "changed") == 1, "The edit is one changed file.");

    var later = Scalar(database.Path, $"SELECT id FROM file_copy_revisions WHERE file_copy_id = '{copyId}' AND seq = 2;");
    Require(
        Scalar(database.Path, "SELECT total_items FROM job_subtasks WHERE job_id = 'job_second' AND stage_id = 'fingerprint';") == "1"
        && Scalar(database.Path, "SELECT total_items FROM job_subtasks WHERE job_id = 'job_second' AND stage_id = 'generate_thumbnails';") == "1",
        "Both checks run for the pending revision.");
    Require(
        Scalar(database.Path, $"SELECT state FROM file_copy_revisions WHERE id = '{later}';") == "active"
        && Scalar(database.Path, $"SELECT state FROM file_copy_revisions WHERE id = '{earlier}';") == "superseded"
        && Scalar(database.Path, $"SELECT active_revision_id FROM file_copies WHERE id = '{copyId}';") == later,
        "Both checks passed, so the changed file's new revision is active.");

    Import(database.Path, "job_third", folder);
    scheduler.Tick();
    Require(Counter(database.Path, "job_third", "changed") == 0 && Counter(database.Path, "job_third", "unchanged") == 2, "A rescan finds the file unchanged instead of changed again.");
  }

  /// <summary>
  /// A checking stage the job adds passes only pending revisions on, so a selected stage that
  /// needs its fields is refused as before, instead of silently seeing changed files only.
  /// </summary>
  private static void ASelectedStageNeverTakesItsFieldsFromAnAddedCheckingStage()
  {
    using var database = ThumbnailTestSupport.CreateDatabase();
    var production = PipelineReferenceStages.CreateProductionRegistry();
    var needsHashes = new StageContract(
        new StageId("compare_hashes"),
        new[] { PipelineReferenceStages.ContentHashField },
        new[] { new FieldName("hash_comparison") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.StreamingItemWorker,
        null,
        "Compare hashes",
        "Reads the content hash of each file.",
        StageCategory.Core,
        EstimatedCostPerItem: 1,
        Retryable: true,
        Idempotent: true);
    var registry = new InMemoryStageRegistry(production.ListStages().Append(needsHashes), production.ListRootInputFields());
    using var jobParams = JsonDocument.Parse(JsonSerializer.Serialize(new { sourceFolders = new[] { database.Root } }));
    var service = new PipelineJobCreationService(database.Path, registry, jobIdFactory: () => "job_hashes");
    PipelineJobCreationException? refused = null;
    try
    {
      service.Create(new PipelineJobCreationRequest(
          PipelineJobType.Import,
          "Hashes without fingerprints",
          new[] { PipelineReferenceStages.DiscoveryStageId, needsHashes.StageId },
          JobParams: jobParams.RootElement.Clone()));
    }
    catch (PipelineJobCreationException ex)
    {
      refused = ex;
    }

    Require(refused is { Rule: "missing_enabled_producer" }, $"A selected stage whose producer is only an added checking stage is refused; got {refused?.Rule ?? "a created job"}.");
    Require(Scalar(database.Path, "SELECT COUNT(*) FROM jobs;") == "0", "Nothing is created.");
  }

  /// <summary>Creates a discovery-only import with the production registry and runs its scan through the engine.</summary>
  private static void Import(string databasePath, string jobId, string folder)
  {
    using var jobParams = JsonDocument.Parse(JsonSerializer.Serialize(new { sourceFolders = new[] { folder } }));
    new PipelineJobCreationService(databasePath, PipelineReferenceStages.CreateProductionRegistry(), jobIdFactory: () => jobId)
        .Create(new PipelineJobCreationRequest(PipelineJobType.Import, jobId, new[] { PipelineReferenceStages.DiscoveryStageId }, JobParams: jobParams.RootElement.Clone()));
  }

  private static long Counter(string databasePath, string jobId, string counter) =>
      long.Parse(Scalar(databasePath, $"SELECT COALESCE(SUM(c.total), 0) FROM subtask_counts AS c JOIN job_subtasks AS s ON s.id = c.subtask_id WHERE s.job_id = '{jobId}' AND s.stage_id = 'discovery' AND c.counter = '{counter}' AND c.label = '';"), CultureInfo.InvariantCulture);

  private static string WritePhoto(string path, int extra, DateTime modified)
  {
    File.WriteAllText(path, "picture A turn 0\n" + new string('x', 100 + extra) + "end");
    File.SetLastWriteTimeUtc(path, modified);
    return path;
  }

  private static string Scalar(string databasePath, string sql) =>
      Convert.ToString(ThumbnailTestSupport.Scalar<object>(databasePath, sql), CultureInfo.InvariantCulture) ?? string.Empty;

  private static IReadOnlyList<string> Rows(string databasePath, string sql)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    var rows = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
    }

    return rows;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>Completes each item with the field its downstream stage requires, and nothing else.</summary>
  private sealed class OutputOnlyStage(StageId stageId, FieldName output) : ItemStageExecutor
  {
    public override StageId StageId => stageId;

    protected internal override ItemOutcome ExecuteItem(PipelineWorkItem item, StageLaneContext context, CancellationToken cancellationToken) =>
        new(new StageExecutionResult(true, new Dictionary<string, string> { [output.Value] = item.DiscoveredFileId ?? string.Empty }));
  }
}
