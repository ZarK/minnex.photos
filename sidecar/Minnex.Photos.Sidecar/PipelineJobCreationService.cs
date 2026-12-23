using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

public sealed record PipelineStageParallelismOverride(int? ItemWorkers = null);

public sealed record PipelineParallelismConfig(
    int? SubtaskSlots = null,
    IReadOnlyDictionary<StageId, PipelineStageParallelismOverride>? StageOverrides = null,
    int? ConvergenceBudget = null);

public sealed record PipelineSeedItem(string? FilePath = null, string? MinnexItemId = null);

public sealed record PipelineJobCreationRequest(
    PipelineJobType Type,
    string Name,
    IReadOnlyList<StageId> EnabledStageIds,
    IReadOnlyList<FieldName>? EnabledGates = null,
    string Profile = "standard",
    PipelineParallelismConfig? ParallelismConfig = null,
    JsonElement? JobParams = null,
    IReadOnlyList<PipelineSeedItem>? SeedItems = null,
    string? SourceJobId = null,
    RerunScope? RerunScope = null,
    IReadOnlyDictionary<StageId, int>? PeerPriorityOverrides = null,
    StageId? RerunStage = null);

public sealed record CreatedPipelineJob(
    string JobId,
    PipelineJobType Type,
    string Name,
    JobState State,
    PipelineDag Dag,
    IReadOnlyList<CreatedPipelineSubtask> Subtasks,
    DateTimeOffset CreatedAt);

public sealed record CreatedPipelineSubtask(
    string SubtaskId,
    StageId StageId,
    string DisplayName,
    PipelineExecutionClass ExecutionClass,
    SubtaskState State);

public sealed class PipelineJobCreationException : Exception
{
  public PipelineJobCreationException(
      PipelineErrorCode code,
      string rule,
      string message,
      StageId? stageId = null,
      FieldName? fieldName = null,
      Exception? innerException = null)
      : base(message, innerException)
  {
    Code = code;
    Rule = rule;
    StageId = stageId;
    FieldName = fieldName;
  }

  public PipelineErrorCode Code { get; }

  public string Rule { get; }

  public StageId? StageId { get; }

  public FieldName? FieldName { get; }
}

public sealed class PipelineJobCreationService
{
  private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

  /// <summary>Seed rows written per creation transaction, so a large job never holds the write lock long.</summary>
  private const int SeedRowsPerTransaction = 5_000;

  // Promotion at creation writes only item rows and counters; leases and checkpoints do not apply.
  private static readonly PipelineStoreSettings SeedPromotionSettings = new("job-creation", _ => TimeSpan.Zero, 1, 0, _ => 1);
  private readonly string databasePath;
  private readonly IStageRegistry stageRegistry;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly Func<string> jobIdFactory;
  private readonly Func<string, StageId, string> subtaskIdFactory;
  private readonly Func<string, string, int, string>? itemIdFactory;
  private readonly PipelineParallelismProfileResolver parallelismProfileResolver;
  private readonly IStageAvailabilityProvider? stageAvailabilityProvider;

  public PipelineJobCreationService(
      string databasePath,
      IStageRegistry stageRegistry,
      Func<DateTimeOffset>? utcNow = null,
      Func<string>? jobIdFactory = null,
      Func<string, StageId, string>? subtaskIdFactory = null,
      Func<string, string, int, string>? itemIdFactory = null,
      PipelineParallelismProfileResolver? parallelismProfileResolver = null,
      IStageAvailabilityProvider? stageAvailabilityProvider = null)
  {
    if (string.IsNullOrWhiteSpace(databasePath))
    {
      throw new ArgumentException("Database path must be non-empty.", nameof(databasePath));
    }

    this.databasePath = databasePath;
    this.stageRegistry = stageRegistry ?? throw new ArgumentNullException(nameof(stageRegistry));
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.jobIdFactory = jobIdFactory ?? (() => $"job_{Guid.NewGuid():N}");
    this.subtaskIdFactory = subtaskIdFactory ?? ((jobId, stageId) => $"subtask_{jobId}_{stageId.Value}");
    this.itemIdFactory = itemIdFactory;
    this.parallelismProfileResolver = parallelismProfileResolver ?? new PipelineParallelismProfileResolver();
    this.stageAvailabilityProvider = stageAvailabilityProvider;
  }

  public CreatedPipelineJob Create(PipelineJobCreationRequest request)
  {
    ArgumentNullException.ThrowIfNull(request);
    ValidateBasicRequest(request);
    ValidateStageAvailability(request);
    ValidateStageParameters(request);

    // An import that leaves out a checking stage still runs it for pending revisions.
    var checkStageIds = RevisionCheckStages.Missing(request.Type, request.EnabledStageIds, stageRegistry, stageAvailabilityProvider);
    var stageOrder = PipelineJobStageOrder.Of(request.JobParams);
    var peerPriorityOverrides = request.PeerPriorityOverrides ?? LibraryOrder(request.EnabledStageIds.Concat(checkStageIds));
    PipelineDag dag;
    try
    {
      if (checkStageIds.Count > 0)
      {
        // The selection must stand on its own: a selected stage never takes its fields from a
        // checking stage that passes only pending revisions on.
        new PipelineDagResolver(stageRegistry).Resolve(new PipelineDagResolutionRequest(request.EnabledStageIds, request.EnabledGates, StageOrder: stageOrder));
      }

      dag = new PipelineDagResolver(stageRegistry).Resolve(new PipelineDagResolutionRequest(
          request.EnabledStageIds.Concat(checkStageIds).ToArray(),
          request.EnabledGates,
          peerPriorityOverrides,
          request.Type == PipelineJobType.Enrichment ? PresentFieldsOfLibraryItems() : null,
          stageOrder));
    }
    catch (PipelineDagResolutionException ex)
    {
      throw new PipelineJobCreationException(ex.Code, ex.Rule, ex.Message, ex.StageId, ex.FieldName, ex);
    }
    catch (StageRegistryException ex)
    {
      throw new PipelineJobCreationException(ex.Code, ex.Rule, ex.Message, ex.StageId, ex.FieldName, ex);
    }

    var normalizedParallelism = ResolveParallelismConfig(WithoutAbsentCheckStageOverrides(request, dag), dag);

    // An import's folders are resolved to source folders when its scan starts; creation checks them.
    ValidateImportSourceFolders(request);

    var jobId = jobIdFactory();
    if (string.IsNullOrWhiteSpace(jobId))
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_job_id", "Generated job ID must be non-empty.");
    }

    var createdAt = utcNow();
    var createdAtText = createdAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    var subtasks = dag.Nodes.Select(node => new CreatedPipelineSubtask(
        subtaskIdFactory(jobId, node.StageId),
        node.StageId,
        node.DisplayName,
        node.ExecutionClass,
        SubtaskState.Pending)).ToArray();
    var enabledStagesJson = SerializeStringArray(request.EnabledStageIds.Select(stageId => stageId.Value));
    var enabledGatesJson = SerializeStringArray((request.EnabledGates ?? Array.Empty<FieldName>()).Select(field => field.Value));
    var resolvedDagJson = SerializeDag(dag);
    var parallelismJson = SerializeParallelismConfig(normalizedParallelism);
    var peerPriorityOverridesJson = SerializePeerPriorityOverrides(peerPriorityOverrides);
    var jobParamsJson = RevisionCheckStages.WithCheckStages(SerializeJobParams(request.JobParams), checkStageIds);
    var jobType = SerializeEnumValue(request.Type);
    var rerunScope = request.RerunScope is null ? null : SerializeEnumValue(request.RerunScope.Value);

    IReadOnlyList<ResolvedSeedItem> seedItems;
    try
    {
      seedItems = ResolveSeedItems(request);
    }
    catch (SqliteException ex)
    {
      throw PersistenceFailed(ex);
    }

    var subtaskSeedPlans = BuildSubtaskSeedPlans(dag, subtasks, seedItems, RerunGeneratorStageId(request, dag));
    var chunkCount = Math.Max(1, (seedItems.Count + SeedRowsPerTransaction - 1) / SeedRowsPerTransaction);
    var plans = new PipelineJobPlanCache(_ => false, parallelismProfileResolver);
    var jobCreated = false;
    var finalState = "pending";
    SqliteConnection? connection = null;
    try
    {
      connection = OpenConnection();
      // Every write transaction stays short: the first one creates the job with its first seed
      // rows, each further one writes the next seed rows. A job whose seeds need more than one
      // transaction stays 'creating', which the dispatcher does not start, until its last rows.
      WriteInTransaction(connection, (transaction, command) =>
      {
        InsertJob(command, jobId, jobType, chunkCount > 1 ? "creating" : "pending", request, enabledStagesJson, enabledGatesJson, resolvedDagJson, parallelismJson, peerPriorityOverridesJson, jobParamsJson, rerunScope, createdAtText, seedItems.Count);
        PipelineJobEventStore.InsertInfo(command, jobId, null, $"Job '{request.Name}' was created.", new
        {
          jobType,
          stageIds = request.EnabledStageIds.Select(stageId => stageId.Value).Order(StringComparer.Ordinal).ToArray(),
          totalItems = seedItems.Count,
          sourceJobId = request.SourceJobId,
          rerunScope,
          rerunStage = request.RerunStage?.Value,
        }, createdAtText);
        foreach (var plan in subtaskSeedPlans)
        {
          InsertSubtask(command, jobId, plan, createdAtText);
        }

        WriteSeedChunk(transaction, command, plans, jobId, seedItems, subtaskSeedPlans, 0, createdAt, createdAtText);
        if (chunkCount == 1)
        {
          finalState = FinishCreation(command, jobId, createdAtText);
        }
      });
      jobCreated = true;
      for (var chunk = 1; chunk < chunkCount; chunk++)
      {
        var chunkIndex = chunk;
        WriteInTransaction(connection, (transaction, command) =>
        {
          WriteSeedChunk(transaction, command, plans, jobId, seedItems, subtaskSeedPlans, chunkIndex, createdAt, createdAtText);
          if (chunkIndex == chunkCount - 1)
          {
            finalState = FinishCreation(command, jobId, createdAtText);
          }
        });
      }
    }
    catch (SqliteException ex)
    {
      if (jobCreated && connection is not null)
      {
        TryFailUnfinishedCreation(connection, jobId);
      }

      throw PersistenceFailed(ex);
    }
    catch (Exception) when (jobCreated && connection is not null)
    {
      // A job row that exists must not stay 'creating', whatever stopped its seed rows.
      TryFailUnfinishedCreation(connection, jobId);
      throw;
    }
    finally
    {
      connection?.Dispose();
    }

    var state = Enum.GetValues<JobState>().First(value => PipelineStateSerialization.SerializeJobState(value) == finalState);
    return new CreatedPipelineJob(jobId, request.Type, request.Name, state, dag, subtasks, createdAt);
  }

  /// <summary>
  /// A rerun carries its source job's resolved stage overrides, which name the checking stages the
  /// source job added; overrides of added stages this job does not run are dropped.
  /// </summary>
  private PipelineJobCreationRequest WithoutAbsentCheckStageOverrides(PipelineJobCreationRequest request, PipelineDag dag)
  {
    if (request.ParallelismConfig?.StageOverrides is not { } overrides)
    {
      return request;
    }

    // Only the checking stages the source job names are dropped; any other override of a stage
    // the job does not run still fails validation.
    IReadOnlySet<string> added = request.JobParams is { } jobParams ? RevisionCheckStages.Of(jobParams) : new HashSet<string>();
    var kept = overrides
        .Where(pair => !added.Contains(pair.Key.Value) || dag.Nodes.Any(node => node.StageId == pair.Key))
        .ToDictionary(pair => pair.Key, pair => pair.Value);
    return kept.Count == overrides.Count
        ? request
        : request with { ParallelismConfig = request.ParallelismConfig with { StageOverrides = kept } };
  }

  /// <summary>How job creation takes the write turn: a job the user's write caused goes before waiting pipeline writes.</summary>
  internal WriteTurnPriority WriteTurn { get; init; } = WriteTurnPriority.Pipeline;

  /// <summary>
  /// An enrichment job runs over minnex items the library holds, so every field a registered stage
  /// produces is one its items already have; an enabled producer still runs first.
  /// </summary>
  private IReadOnlyCollection<FieldName> PresentFieldsOfLibraryItems() =>
      stageRegistry.ListStages().SelectMany(stage => stage.Produces).Distinct().ToArray();

  /// <summary>
  /// The library's step order (<see cref="LibraryStepOrder"/>) as the priorities of the job's stages, which the job
  /// keeps as its peer priority overrides while it runs; null when the library has no order of its own, so the job's
  /// steps keep their standard priorities.
  /// </summary>
  private IReadOnlyDictionary<StageId, int>? LibraryOrder(IEnumerable<StageId> jobStageIds)
  {
    IReadOnlyList<StageId> order;
    try
    {
      order = LibraryStepOrder.Read(databasePath);
    }
    catch (SqliteException ex)
    {
      throw PersistenceFailed(ex);
    }

    if (order.Count == 0)
    {
      return null;
    }

    var priorities = LibraryStepOrder.Priorities(order, stageRegistry);
    return jobStageIds.Distinct()
        .Where(priorities.ContainsKey)
        .ToDictionary(stageId => stageId, stageId => priorities[stageId]);
  }

  private static PipelineJobCreationException PersistenceFailed(SqliteException exception) =>
      new(PipelineErrorCode.Conflict, "job_persistence_failed", "Job creation failed while persisting the job execution plan.", innerException: exception);

  private void WriteInTransaction(SqliteConnection connection, Action<SqliteTransaction, SqliteCommand> write)
  {
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurn);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "PRAGMA defer_foreign_keys = ON;";
    command.ExecuteNonQuery();
    write(transaction, command);
    transaction.Commit();
  }

  /// <summary>
  /// Writes one chunk of seed rows into every seeded subtask and promotes a rerun's generator seeds. An import, or a
  /// rerun that goes on with one, numbers the seeded items of each photo (<see cref="ImportPhotoItems"/>).
  /// </summary>
  private void WriteSeedChunk(
      SqliteTransaction transaction,
      SqliteCommand command,
      PipelineJobPlanCache plans,
      string jobId,
      IReadOnlyList<ResolvedSeedItem> seedItems,
      IReadOnlyList<SubtaskSeedPlan> subtaskSeedPlans,
      int chunkIndex,
      DateTimeOffset createdAt,
      string createdAtText)
  {
    var start = chunkIndex * SeedRowsPerTransaction;
    if (start < seedItems.Count && plans.Get(command, jobId).Import)
    {
      ImportPhotoItems.Add(command, jobId, seedItems
          .Skip(start)
          .Take(SeedRowsPerTransaction)
          .Where(seed => seed.MinnexItemId is not null)
          .Select(seed => (seed.Index, seed.MinnexItemId!)));
    }

    foreach (var plan in subtaskSeedPlans)
    {
      var count = Math.Min(SeedRowsPerTransaction, plan.SeedItems.Count - start);
      if (count <= 0)
      {
        continue;
      }

      InsertSeedItems(command, jobId, plan, start, count, createdAtText);
      if (plan.CompletedGenerator)
      {
        PromoteGeneratorSeeds(transaction, plans, jobId, plan, start, count, createdAt);
      }
    }
  }

  /// <summary>
  /// Makes a job that is still being created dispatchable, and derives the state of a job whose
  /// subtasks are all terminal already (a rerun of a Discovery-only import). Returns the job state.
  /// </summary>
  private static string FinishCreation(SqliteCommand command, string jobId, string changedAt)
  {
    command.Parameters.Clear();
    command.CommandText = "UPDATE jobs SET state = 'pending' WHERE id = $jobId AND state = 'creating';";
    command.Parameters.AddWithValue("$jobId", jobId);
    command.ExecuteNonQuery();
    command.CommandText = """
        SELECT COUNT(*) FROM job_subtasks
        WHERE job_id = $jobId AND state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled', 'skipped');
        """;
    var openSubtasks = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    return openSubtasks == 0
        ? PipelineItemStore.ApplyDerivedJobState(command, jobId, changedAt) ?? "pending"
        : "pending";
  }

  private void TryFailUnfinishedCreation(SqliteConnection connection, string jobId)
  {
    try
    {
      WriteInTransaction(connection, (_, command) => FailUnfinishedCreations(command, jobId, FormatUtc(utcNow())));
    }
    catch (Exception)
    {
      // Restart recovery fails the job when this write cannot; the caller throws the original failure.
    }
  }

  /// <summary>
  /// Fails jobs whose creation did not finish (all of them when <paramref name="jobId"/> is null):
  /// each job and its open subtasks become failed, and the job gets one error event.
  /// </summary>
  internal static int FailUnfinishedCreations(SqliteCommand command, string? jobId, string now)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT id FROM jobs WHERE state = 'creating' AND ($jobId IS NULL OR id = $jobId);";
    command.Parameters.AddWithValue("$jobId", jobId is null ? DBNull.Value : jobId);
    var jobIds = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        jobIds.Add(reader.GetString(0));
      }
    }

    foreach (var unfinished in jobIds)
    {
      command.Parameters.Clear();
      command.CommandText = """
          UPDATE job_subtasks SET state = 'failed', completed_at = $now
          WHERE job_id = $jobId AND state NOT IN ('completed', 'completed_with_errors', 'failed', 'cancelled', 'skipped');
          UPDATE jobs SET state = 'failed', completed_at = $now WHERE id = $jobId AND state = 'creating';
          """;
      command.Parameters.AddWithValue("$jobId", unfinished);
      command.Parameters.AddWithValue("$now", now);
      command.ExecuteNonQuery();
      PipelineJobEventStore.InsertError(command, unfinished, null, "Job creation did not finish; create the job again.", null, now);
    }

    return jobIds.Count;
  }

  private static string FormatUtc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

  private void ValidateStageAvailability(PipelineJobCreationRequest request)
  {
    if (stageAvailabilityProvider is null)
    {
      return;
    }

    foreach (var stageId in request.EnabledStageIds)
    {
      var availability = stageAvailabilityProvider.GetAvailability(stageId);
      if (!availability.Available)
      {
        throw JobCreationError(
                PipelineErrorCode.ValidationError,
                "stage_unavailable",
                availability.Reason ?? $"Stage '{stageId.Value}' is unavailable on this system.",
                stageId);
      }
    }
  }

  /// <summary>Stage parameters the engine reads while a job runs are checked when the job is created.</summary>
  private static void ValidateStageParameters(PipelineJobCreationRequest request)
  {
    if (request.JobParams is not { ValueKind: JsonValueKind.Object } jobParams)
    {
      return;
    }

    try
    {
      FingerprintStageSettings.FromJobParams(jobParams);
    }
    catch (ArgumentException ex)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_fingerprint_params", ex.Message, PipelineReferenceStages.FingerprintStageId);
    }
  }

  internal SqliteConnection OpenConnection() =>
      PipelineSqlite.Open(databasePath, LibraryConnectionMode.ReadWrite, "PRAGMA foreign_keys = ON; PRAGMA synchronous = NORMAL; PRAGMA busy_timeout = 5000;");

  private static void ValidateBasicRequest(PipelineJobCreationRequest request)
  {
    RequireDefinedEnum(request.Type, nameof(request.Type));
    ArgumentNullException.ThrowIfNull(request.EnabledStageIds);
    if (string.IsNullOrWhiteSpace(request.Name))
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_job_name", "Job name must be non-empty.");
    }

    if (string.IsNullOrWhiteSpace(request.Profile))
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_profile", "Job profile must be non-empty.");
    }

    if (request.Type == PipelineJobType.Rerun)
    {
      if (string.IsNullOrWhiteSpace(request.SourceJobId))
      {
        throw JobCreationError(PipelineErrorCode.ValidationError, "missing_rerun_source", "Rerun jobs require a source job ID.");
      }

      if (request.RerunScope is null)
      {
        throw JobCreationError(PipelineErrorCode.ValidationError, "missing_rerun_scope", "Rerun jobs require a rerun scope.");
      }

      RequireDefinedEnum(request.RerunScope.Value, nameof(request.RerunScope));
      if (request.RerunStage is { } rerunStage && request.RerunScope == RerunScope.All)
      {
        throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_rerun_stage", "A rerun stage may only be specified with failed or pending scope.", rerunStage);
      }

      if (request.SeedItems is not null)
      {
        throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_rerun_seed_items", "Rerun jobs derive seed items from the source job and rerun scope.");
      }

      return;
    }

    if (request.Type == PipelineJobType.Import && request.EnabledStageIds.Any(PipelineReferenceStages.MakesItsOwnItems) && request.SeedItems is not null)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "seed_items_with_generator", "Import jobs with Discovery or location reading create their items from their sources and take no seed items.");
    }

    if (request.Type == PipelineJobType.Import
        && HasDiscoveryStage(request)
        && !HasSourceFolders(request.JobParams))
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "missing_source_folders", "Import jobs with Discovery require at least one source folder.");
    }

    if (!string.IsNullOrWhiteSpace(request.SourceJobId) || request.RerunScope is not null || request.RerunStage is not null)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_rerun_reference", "Only rerun jobs may include source job references.");
    }
  }

  private static void ValidateImportSourceFolders(PipelineJobCreationRequest request)
  {
    if (request.Type != PipelineJobType.Import || !HasDiscoveryStage(request))
    {
      return;
    }

    if (request.JobParams is null || request.JobParams.Value.ValueKind != JsonValueKind.Object)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "missing_source_folders", "Import jobs with Discovery require at least one source folder.");
    }

    var jobParams = request.JobParams.Value;
    ValidateImportFileFilters(jobParams);
    ValidateDiscoveryScanOptions(jobParams);
    if (!jobParams.TryGetProperty("sourceFolders", out var sourceFolders) || sourceFolders.ValueKind != JsonValueKind.Array)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "missing_source_folders", "Import jobs with Discovery require at least one source folder.");
    }

    var folders = sourceFolders.EnumerateArray().ToArray();
    if (folders.Length == 0)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "missing_source_folders", "Import jobs with Discovery require at least one source folder.");
    }

    foreach (var folder in folders)
    {
      if (folder.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(folder.GetString()))
      {
        throw JobCreationError(PipelineErrorCode.ValidationError, "missing_source_folders", "Discovery source folders must be non-empty strings.");
      }

      _ = NormalizeImportSourceFolder(folder.GetString()!);
    }
  }

  private static string NormalizeImportSourceFolder(string selectedPath)
  {
    if (!Path.IsPathFullyQualified(selectedPath))
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_source_folder", $"Discovery source folder '{selectedPath}' must be an absolute path.");
    }

    string normalizedPath;
    try
    {
      normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selectedPath));
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_source_folder", $"Discovery source folder '{selectedPath}' is not a valid path.");
    }

    if (File.Exists(normalizedPath))
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "non_folder_path", $"Discovery source path '{normalizedPath}' is a file, not a folder.");
    }

    if (!Directory.Exists(normalizedPath))
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "source_folder_not_found", $"Discovery source folder '{normalizedPath}' was not found.");
    }

    return normalizedPath;
  }

  private static void ValidateImportFileFilters(JsonElement jobParams)
  {
    if (!jobParams.TryGetProperty("fileFilters", out var filters) || filters.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
    {
      return;
    }

    if (filters.ValueKind != JsonValueKind.Object)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_file_filters", "Import fileFilters must be an object when provided.");
    }

    var minSize = ReadOptionalNonNegativeInteger(filters, "minSize", "invalid_file_filters");
    var maxSize = ReadOptionalNullableNonNegativeInteger(filters, "maxSize", "invalid_file_filters");
    if (minSize is not null && maxSize is not null && maxSize.Value < minSize.Value)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_file_filters", "Import fileFilters.maxSize must be greater than or equal to minSize.");
    }

    if (filters.TryGetProperty("excludePatterns", out var excludePatterns))
    {
      if (excludePatterns.ValueKind != JsonValueKind.Array
          || excludePatterns.EnumerateArray().Any(pattern => pattern.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(pattern.GetString())))
      {
        throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_file_filters", "Import fileFilters.excludePatterns must be an array of non-empty strings.");
      }
    }
  }

  private static void ValidateDiscoveryScanOptions(JsonElement jobParams)
  {
    if (!jobParams.TryGetProperty("scanOptions", out var scanOptions) || scanOptions.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
    {
      return;
    }

    if (scanOptions.ValueKind != JsonValueKind.Object)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_scan_options", "Discovery scanOptions must be an object when provided.");
    }

    ReadOptionalBoolean(scanOptions, "followSymlinks", "invalid_scan_options");
    ReadOptionalBoolean(scanOptions, "includeHidden", "invalid_scan_options");
  }

  private static long? ReadOptionalNonNegativeInteger(JsonElement source, string propertyName, string rule)
  {
    if (!source.TryGetProperty(propertyName, out var property) || property.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
    {
      return null;
    }

    if (!property.TryGetInt64(out var value) || value < 0)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, rule, $"Import {propertyName} must be a non-negative integer.");
    }

    return value;
  }

  private static long? ReadOptionalNullableNonNegativeInteger(JsonElement source, string propertyName, string rule) =>
      ReadOptionalNonNegativeInteger(source, propertyName, rule);

  private static bool? ReadOptionalBoolean(JsonElement source, string propertyName, string rule)
  {
    if (!source.TryGetProperty(propertyName, out var property) || property.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
    {
      return null;
    }

    if (property.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, rule, $"Discovery scanOptions.{propertyName} must be a boolean.");
    }

    return property.GetBoolean();
  }

  private PipelineParallelismConfig ResolveParallelismConfig(PipelineJobCreationRequest request, PipelineDag dag)
  {
    try
    {
      return NormalizeParallelismConfig(parallelismProfileResolver.ResolveForJob(request.Profile, request.ParallelismConfig, dag.Nodes));
    }
    catch (ArgumentException ex) when (string.Equals(ex.ParamName, "overrides", StringComparison.Ordinal))
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "unknown_stage_override", ex.Message);
    }
    catch (ArgumentException ex) when (string.Equals(ex.ParamName, "profile", StringComparison.Ordinal))
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_profile", ex.Message);
    }
  }

  private static PipelineParallelismConfig NormalizeParallelismConfig(PipelineParallelismConfig? config)
  {
    ArgumentNullException.ThrowIfNull(config);

    if (config.SubtaskSlots is null or <= 0)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_parallelism", "subtaskSlots must be greater than zero.");
    }

    if (config.ConvergenceBudget is null or <= 0)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_parallelism", "convergenceBudget must be greater than zero.");
    }

    if (config.StageOverrides is null)
    {
      return config with { StageOverrides = new Dictionary<StageId, PipelineStageParallelismOverride>() };
    }

    foreach (var (stageId, stageOverride) in config.StageOverrides)
    {
      if (!StageId.IsValid(stageId.Value))
      {
        throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_stage_override", "Stage override IDs must be valid stage IDs.", stageId);
      }

      if (stageOverride is null)
      {
        throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_stage_override", $"Stage override for '{stageId.Value}' must be a non-null object.", stageId);
      }

      if (stageOverride.ItemWorkers is <= 0)
      {
        throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_stage_override", $"itemWorkers for stage '{stageId.Value}' must be greater than zero.", stageId);
      }
    }

    return config;
  }

  private static void ValidateRerunSource(SqliteCommand command, PipelineJobCreationRequest request)
  {
    if (request.Type != PipelineJobType.Rerun)
    {
      return;
    }

    command.Parameters.Clear();
    command.CommandText = "SELECT state FROM jobs WHERE id = $sourceJobId;";
    command.Parameters.AddWithValue("$sourceJobId", request.SourceJobId);
    var sourceState = Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    if (string.IsNullOrWhiteSpace(sourceState))
    {
      throw JobCreationError(PipelineErrorCode.NotFound, "rerun_source_not_found", $"Rerun source job '{request.SourceJobId}' does not exist.");
    }

    if (!PipelineJobStateValues.IsTerminal(sourceState))
    {
      throw JobCreationError(PipelineErrorCode.Conflict, "non_terminal_rerun_source", $"Rerun source job '{request.SourceJobId}' must be terminal before rerun creation.");
    }
  }

  private static void InsertJob(
      SqliteCommand command,
      string jobId,
      string jobType,
      string state,
      PipelineJobCreationRequest request,
      string enabledStagesJson,
      string enabledGatesJson,
      string resolvedDagJson,
      string parallelismJson,
      string? peerPriorityOverridesJson,
      string jobParamsJson,
      string? rerunScope,
      string createdAtText,
      int totalItems)
  {
    command.Parameters.Clear();
    command.CommandText = """
            INSERT INTO jobs (id, type, name, state, enabled_stages, enabled_gates, resolved_dag, profile, parallelism_config, peer_priority_overrides, job_params, source_job_id, rerun_scope, created_at, total_items)
            VALUES ($id, $type, $name, $state, $enabledStages, $enabledGates, $resolvedDag, $profile, $parallelismConfig, $peerPriorityOverrides, $jobParams, $sourceJobId, $rerunScope, $createdAt, $totalItems);
            """;
    command.Parameters.AddWithValue("$id", jobId);
    command.Parameters.AddWithValue("$state", state);
    command.Parameters.AddWithValue("$type", jobType);
    command.Parameters.AddWithValue("$name", request.Name);
    command.Parameters.AddWithValue("$enabledStages", enabledStagesJson);
    command.Parameters.AddWithValue("$enabledGates", enabledGatesJson);
    command.Parameters.AddWithValue("$resolvedDag", resolvedDagJson);
    command.Parameters.AddWithValue("$profile", request.Profile);
    command.Parameters.AddWithValue("$parallelismConfig", parallelismJson);
    command.Parameters.AddWithValue("$peerPriorityOverrides", peerPriorityOverridesJson is null ? DBNull.Value : peerPriorityOverridesJson);
    command.Parameters.AddWithValue("$jobParams", jobParamsJson);
    command.Parameters.AddWithValue("$sourceJobId", string.IsNullOrWhiteSpace(request.SourceJobId) ? DBNull.Value : request.SourceJobId);
    command.Parameters.AddWithValue("$rerunScope", rerunScope is null ? DBNull.Value : rerunScope);
    command.Parameters.AddWithValue("$createdAt", createdAtText);
    command.Parameters.AddWithValue("$totalItems", totalItems);
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// A subtask starts pending with its seed rows ready. The seeded generator subtask of a rerun
  /// starts completed with its seed rows completed.
  /// </summary>
  private static void InsertSubtask(SqliteCommand command, string jobId, SubtaskSeedPlan plan, string createdAtText)
  {
    command.Parameters.Clear();
    command.CommandText = """
            INSERT INTO job_subtasks (id, job_id, stage_id, display_name, execution_class, state, total_items, ready_items, completed_items, blocked_items, blocked_reasons, created_at, started_at, completed_at)
            VALUES ($id, $jobId, $stageId, $displayName, $executionClass, $state, $totalItems, $readyItems, $completedItems, 0, '{}', $createdAt, $finishedAt, $finishedAt);
            """;
    command.Parameters.AddWithValue("$id", plan.Subtask.SubtaskId);
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$stageId", plan.Subtask.StageId.Value);
    command.Parameters.AddWithValue("$displayName", plan.Subtask.DisplayName);
    command.Parameters.AddWithValue("$executionClass", SerializeEnumValue(plan.Subtask.ExecutionClass));
    command.Parameters.AddWithValue("$state", plan.CompletedGenerator ? "completed" : "pending");
    command.Parameters.AddWithValue("$totalItems", plan.SeedItems.Count);
    command.Parameters.AddWithValue("$readyItems", plan.CompletedGenerator ? 0 : plan.SeedItems.Count);
    command.Parameters.AddWithValue("$completedItems", plan.CompletedGenerator ? plan.SeedItems.Count : 0);
    command.Parameters.AddWithValue("$createdAt", createdAtText);
    command.Parameters.AddWithValue("$finishedAt", plan.CompletedGenerator ? createdAtText : DBNull.Value);
    command.ExecuteNonQuery();
  }

  /// <summary>Inserts the seed rows <paramref name="start"/> to <paramref name="start"/> + <paramref name="count"/> of a subtask.</summary>
  private void InsertSeedItems(SqliteCommand command, string jobId, SubtaskSeedPlan plan, int start, int count, string createdAtText)
  {
    const int BatchSize = 100;
    var end = start + count;
    for (var batchStart = start; batchStart < end; batchStart += BatchSize)
    {
      var batchCount = Math.Min(BatchSize, end - batchStart);
      var values = new List<string>(batchCount);
      command.Parameters.Clear();
      command.Parameters.AddWithValue("$subtaskId", plan.Subtask.SubtaskId);
      command.Parameters.AddWithValue("$jobId", jobId);
      command.Parameters.AddWithValue("$state", plan.CompletedGenerator ? "completed" : "ready");
      command.Parameters.AddWithValue("$createdAt", createdAtText);
      command.Parameters.AddWithValue("$finishedAt", plan.CompletedGenerator ? createdAtText : DBNull.Value);

      for (var batchIndex = 0; batchIndex < batchCount; batchIndex++)
      {
        var seedItem = plan.SeedItems[batchStart + batchIndex];
        var itemIndex = seedItem.Index;
        var idParameter = $"$id{batchIndex.ToString(CultureInfo.InvariantCulture)}";
        var filePathParameter = $"$filePath{batchIndex.ToString(CultureInfo.InvariantCulture)}";
        var discoveredFileIdParameter = $"$discoveredFileId{batchIndex.ToString(CultureInfo.InvariantCulture)}";
        var minnexItemIdParameter = $"$minnexItemId{batchIndex.ToString(CultureInfo.InvariantCulture)}";
        var itemIndexParameter = $"$itemIndex{batchIndex.ToString(CultureInfo.InvariantCulture)}";
        values.Add($"({idParameter}, $subtaskId, $jobId, {filePathParameter}, {discoveredFileIdParameter}, {minnexItemIdParameter}, {itemIndexParameter}, $state, $createdAt, $finishedAt, $finishedAt)");
        command.Parameters.AddWithValue(idParameter, itemIdFactory?.Invoke(jobId, plan.Subtask.SubtaskId, itemIndex) ?? PipelineItemIds.For(plan.Subtask.SubtaskId, itemIndex));
        command.Parameters.AddWithValue(filePathParameter, seedItem.FilePath is null ? DBNull.Value : seedItem.FilePath);
        command.Parameters.AddWithValue(discoveredFileIdParameter, seedItem.DiscoveredFileId is null ? DBNull.Value : seedItem.DiscoveredFileId);
        command.Parameters.AddWithValue(minnexItemIdParameter, seedItem.MinnexItemId is null ? DBNull.Value : seedItem.MinnexItemId);
        command.Parameters.AddWithValue(itemIndexParameter, itemIndex);
      }

      command.CommandText = $"""
                INSERT INTO job_subtask_items (id, subtask_id, job_id, file_path, discovered_file_id, minnex_item_id, item_index, state, created_at, started_at, completed_at)
                VALUES {string.Join(", ", values)};
                """;
      command.ExecuteNonQuery();
    }
  }

  private IReadOnlyList<ResolvedSeedItem> ResolveSeedItems(PipelineJobCreationRequest request)
  {
    if (request.Type == PipelineJobType.Rerun)
    {
      return ReadRerunSeedItems(request);
    }

    if (request.SeedItems is not null)
    {
      return ValidateExplicitSeedItems(request.SeedItems);
    }

    if (request.Type == PipelineJobType.Import && request.EnabledStageIds.Any(PipelineReferenceStages.MakesItsOwnItems))
    {
      return Array.Empty<ResolvedSeedItem>();
    }

    var itemCount = ReadItemCount(request.JobParams) ?? ReferenceStageParameters.DefaultItemCount;
    return Enumerable.Range(1, itemCount)
        .Select(index => new ResolvedSeedItem(index - 1, null, null, $"library_item_{index:000000}"))
        .ToArray();
  }

  /// <summary>
  /// One seed per source item of the terminal source job, in source item order, read outside any
  /// write transaction. Every source item has a row in the job's root subtask (seeded or
  /// generated), which carries its identity. The scope selects the items with a failed row
  /// (failed), with a row that did not finish (pending), or all of them; both scopes are index
  /// range reads of each subtask's rows in those states. The scoped rows name their items by
  /// item index when the job's subtasks share item indexes, and by identity otherwise.
  /// </summary>
  private IReadOnlyList<ResolvedSeedItem> ReadRerunSeedItems(PipelineJobCreationRequest request)
  {
    var scopeStates = request.RerunScope switch
    {
      RerunScope.All => null,
      RerunScope.Failed => new[] { "failed" },
      RerunScope.Pending => new[] { "ready", "queued", "active", "blocked" },
      _ => throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_rerun_scope", "Rerun scope must be all, failed, or pending."),
    };

    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    ValidateRerunSource(command, request);
    var sourcePlan = new PipelineJobPlanCache(_ => false, parallelismProfileResolver).Get(command, request.SourceJobId!);
    var rootSubtaskId = sourcePlan.SubtaskIds.FirstOrDefault(subtaskId => sourcePlan.For(subtaskId).UpstreamSubtaskIds.Count == 0);
    if (rootSubtaskId is null)
    {
      return Array.Empty<ResolvedSeedItem>();
    }

    IReadOnlyList<string> targetSubtaskIds = sourcePlan.SubtaskIds;
    if (request.RerunStage is { } rerunStage)
    {
      var matchingSubtasks = sourcePlan.SubtaskIds
          .Where(subtaskId => sourcePlan.For(subtaskId).StageId == rerunStage)
          .ToArray();
      if (matchingSubtasks.Length == 0)
      {
        throw JobCreationError(
            PipelineErrorCode.ValidationError,
            "invalid_rerun_stage",
            $"Stage '{rerunStage.Value}' is not part of source job '{request.SourceJobId}'.",
            rerunStage);
      }

      targetSubtaskIds = matchingSubtasks;
    }

    HashSet<int>? scopedIndexes = null;
    HashSet<string>? scopedIdentities = null;
    if (scopeStates is not null)
    {
      var byIndex = SharesItemIndexes(command, sourcePlan);
      scopedIndexes = byIndex ? new HashSet<int>() : null;
      scopedIdentities = byIndex ? null : new HashSet<string>(StringComparer.Ordinal);
      command.Parameters.Clear();
      command.CommandText = byIndex
          ? "SELECT item_index FROM job_subtask_items WHERE subtask_id = $subtaskId AND state = $state;"
          : "SELECT COALESCE(discovered_file_id, file_path, minnex_item_id) FROM job_subtask_items WHERE subtask_id = $subtaskId AND state = $state;";
      var subtaskParameter = command.Parameters.Add("$subtaskId", SqliteType.Text);
      var stateParameter = command.Parameters.Add("$state", SqliteType.Text);
      foreach (var subtaskId in targetSubtaskIds)
      {
        foreach (var state in scopeStates)
        {
          subtaskParameter.Value = subtaskId;
          stateParameter.Value = state;
          using var scopeReader = command.ExecuteReader();
          while (scopeReader.Read())
          {
            if (scopedIndexes is not null)
            {
              scopedIndexes.Add(scopeReader.GetInt32(0));
            }
            else if (!scopeReader.IsDBNull(0))
            {
              scopedIdentities!.Add(scopeReader.GetString(0));
            }
          }
        }
      }
    }

    command.Parameters.Clear();
    command.CommandText = """
        SELECT item_index, file_path, discovered_file_id, minnex_item_id
        FROM job_subtask_items
        WHERE subtask_id = $subtaskId
        ORDER BY item_index;
        """;
    command.Parameters.AddWithValue("$subtaskId", rootSubtaskId);
    using var reader = command.ExecuteReader();
    var seedItems = new List<ResolvedSeedItem>();
    while (reader.Read())
    {
      if (scopedIndexes is not null && !scopedIndexes.Contains(reader.GetInt32(0)))
      {
        continue;
      }

      var filePath = reader.IsDBNull(1) ? null : reader.GetString(1);
      var discoveredFileId = reader.IsDBNull(2) ? null : reader.GetString(2);
      var minnexItemId = reader.IsDBNull(3) ? null : reader.GetString(3);
      var identity = discoveredFileId ?? filePath ?? minnexItemId;
      if (identity is null || (scopedIdentities is not null && !scopedIdentities.Contains(identity)))
      {
        continue;
      }

      // A rerun keeps each item's number from its source job: a retry of some files, or a resume after the first ones
      // were done, is read against its import by that number (its progress, its arrivals, its problems).
      seedItems.Add(new ResolvedSeedItem(reader.GetInt32(0), filePath, discoveredFileId, minnexItemId));
    }

    if (request.RerunStage is { } stage && seedItems.Count == 0)
    {
      throw JobCreationError(
          PipelineErrorCode.Conflict,
          "no_rerun_stage_items",
          $"Stage '{stage.Value}' has no {SerializeEnumValue(request.RerunScope!.Value)} items to rerun in source job '{request.SourceJobId}'.",
          stage);
    }

    return seedItems;
  }

  /// <summary>
  /// Whether a source item keeps its item index in every subtask of the job. A row downstream of
  /// the root then has the id its subtask and index give it (<see cref="PipelineItemIds.For"/>).
  /// Rows of jobs from before the item queue number item_index per subtask and have other ids;
  /// such a job is homogeneous, so the first row of any downstream subtask decides.
  /// </summary>
  private static bool SharesItemIndexes(SqliteCommand command, PipelineJobPlan plan)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT id, item_index FROM job_subtask_items WHERE subtask_id = $subtaskId LIMIT 1;";
    var subtaskParameter = command.Parameters.Add("$subtaskId", SqliteType.Text);
    foreach (var subtaskId in plan.SubtaskIds.Where(subtaskId => plan.For(subtaskId).UpstreamSubtaskIds.Count > 0))
    {
      subtaskParameter.Value = subtaskId;
      using var reader = command.ExecuteReader();
      if (reader.Read())
      {
        return string.Equals(reader.GetString(0), PipelineItemIds.For(subtaskId, reader.GetInt32(1)), StringComparison.Ordinal);
      }
    }

    // Only the root has rows, and its rows are numbered in one sequence.
    return true;
  }

  private static ResolvedSeedItem[] ValidateExplicitSeedItems(IReadOnlyList<PipelineSeedItem> seedItems)
  {
    if (seedItems.Count == 0)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "missing_seed_items", "At least one seed item is required.");
    }

    return seedItems.Select((seedItem, index) =>
    {
      var hasFilePath = !string.IsNullOrWhiteSpace(seedItem.FilePath);
      var hasMinnexItemId = !string.IsNullOrWhiteSpace(seedItem.MinnexItemId);
      if (hasFilePath == hasMinnexItemId)
      {
        throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_seed_item", "Each seed item must provide exactly one file path or minnex item ID.");
      }

      return new ResolvedSeedItem(index, hasFilePath ? seedItem.FilePath : null, null, hasMinnexItemId ? seedItem.MinnexItemId : null);
    }).ToArray();
  }

  private static int? ReadItemCount(JsonElement? jobParams)
  {
    if (jobParams is null || jobParams.Value.ValueKind == JsonValueKind.Undefined || jobParams.Value.ValueKind == JsonValueKind.Null)
    {
      return null;
    }

    if (jobParams.Value.ValueKind != JsonValueKind.Object || !jobParams.Value.TryGetProperty("itemCount", out var itemCountElement))
    {
      return null;
    }

    if (!itemCountElement.TryGetInt32(out var itemCount) || itemCount <= 0)
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_item_count", "itemCount must be a positive integer.");
    }

    return itemCount;
  }

  private static bool HasDiscoveryStage(PipelineJobCreationRequest request) =>
      request.EnabledStageIds.Any(stageId => string.Equals(stageId.Value, PipelineReferenceStages.DiscoveryStageId.Value, StringComparison.Ordinal));

  private static bool HasSourceFolders(JsonElement? jobParams)
  {
    if (jobParams is null || jobParams.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
    {
      return false;
    }

    if (jobParams.Value.ValueKind != JsonValueKind.Object
        || !jobParams.Value.TryGetProperty("sourceFolders", out var sourceFolders)
        || sourceFolders.ValueKind != JsonValueKind.Array)
    {
      return false;
    }

    var folders = sourceFolders.EnumerateArray().ToArray();
    return folders.Length > 0
        && folders.All(folder => folder.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(folder.GetString()));
  }

  /// <summary>
  /// Seed rows exist only at root stages. Downstream rows are created when an upstream stage
  /// finishes an item, so downstream subtasks start empty. The generator stage of a rerun takes
  /// the seeds as completed rows.
  /// </summary>
  private static SubtaskSeedPlan[] BuildSubtaskSeedPlans(PipelineDag dag, IReadOnlyList<CreatedPipelineSubtask> subtasks, IReadOnlyList<ResolvedSeedItem> seedItems, string? generatorStageId)
  {
    var stagesWithUpstream = dag.Edges.Select(edge => edge.ToStageId.Value).ToHashSet(StringComparer.Ordinal);
    return subtasks
        .Select(subtask => stagesWithUpstream.Contains(subtask.StageId.Value)
            ? new SubtaskSeedPlan(subtask, Array.Empty<ResolvedSeedItem>(), CompletedGenerator: false)
            : new SubtaskSeedPlan(subtask, seedItems, CompletedGenerator: subtask.StageId.Value == generatorStageId))
        .ToArray();
  }

  /// <summary>
  /// The generator stage of a rerun job: its root that makes its own items, such as Discovery. A
  /// rerun does not walk the sources again; the source items become completed generator rows at
  /// creation.
  /// </summary>
  private static string? RerunGeneratorStageId(PipelineJobCreationRequest request, PipelineDag dag)
  {
    if (request.Type != PipelineJobType.Rerun)
    {
      return null;
    }

    return dag.Nodes
        .Select(node => node.StageId)
        .Where(stageId => PipelineReferenceStages.MakesItsOwnItems(stageId) && dag.Edges.All(edge => edge.ToStageId != stageId))
        .Select(stageId => stageId.Value)
        .FirstOrDefault();
  }

  /// <summary>
  /// Promotes completed generator rows of a rerun to the downstream stages in the transaction that
  /// writes them, as if the generator had just emitted them. An item that no downstream stage
  /// takes is counted as finished.
  /// </summary>
  private static void PromoteGeneratorSeeds(SqliteTransaction transaction, PipelineJobPlanCache plans, string jobId, SubtaskSeedPlan generator, int start, int count, DateTimeOffset createdAt)
  {
    using var ctx = new PipelineWriteContext(transaction.Connection!, transaction, plans, SeedPromotionSettings, createdAt);
    var plan = ctx.Plan(jobId);
    var stage = plan.For(generator.Subtask.SubtaskId);
    foreach (var seed in generator.SeedItems.Skip(start).Take(count))
    {
      var identity = new PipelineItemIdentity(seed.Index, seed.FilePath, seed.DiscoveredFileId, seed.MinnexItemId);
      var result = new StageExecutionResult(Success: true, MinnexItemId: seed.MinnexItemId);
      if (PipelineItemStore.Promote(ctx, plan, stage, identity, ItemOutcomeKind.Completed, result) == PromotedRows.None)
      {
        PipelineItemStore.CountFinishedSourceItem(ctx, plan, seed.Index);
      }
    }

    ctx.FlushRequest();
  }

  private static string SerializeDag(PipelineDag dag) => JsonSerializer.Serialize(new
  {
    nodes = dag.Nodes.Select(node => new
    {
      stageId = node.StageId.Value,
      displayName = node.DisplayName,
      category = node.Category,
      executionClass = node.ExecutionClass,
      tier = node.Tier,
      priority = node.Priority,
    }),
    edges = dag.Edges.Select(edge => new
    {
      fromStageId = edge.FromStageId.Value,
      toStageId = edge.ToStageId.Value,
      fieldName = edge.FieldName.Value,
      dependencyType = edge.DependencyType,
    }),
    tiers = dag.Tiers.Select(tier => new
    {
      index = tier.Index,
      stageIds = tier.StageIds.Select(stageId => stageId.Value),
    }),
    peerGroups = dag.PeerGroups.Select(group => new
    {
      tier = group.Tier,
      readinessFields = group.ReadinessFields.Select(field => field.Value),
      stageIds = group.StageIds.Select(stageId => stageId.Value),
    }),
  }, JsonOptions);

  internal static string SerializeParallelismConfig(PipelineParallelismConfig config) => JsonSerializer.Serialize(new
  {
    subtaskSlots = config.SubtaskSlots,
    convergenceBudget = config.ConvergenceBudget,
    stageOverrides = (config.StageOverrides ?? new Dictionary<StageId, PipelineStageParallelismOverride>())
          .OrderBy(pair => pair.Key.Value, StringComparer.Ordinal)
          .ToDictionary(
              pair => pair.Key.Value,
              pair => new { itemWorkers = pair.Value.ItemWorkers },
              StringComparer.Ordinal),
  }, JsonOptions);

  private static string? SerializePeerPriorityOverrides(IReadOnlyDictionary<StageId, int>? overrides)
  {
    if (overrides is null || overrides.Count == 0)
    {
      return null;
    }

    var serialized = overrides
        .OrderBy(pair => pair.Key.Value, StringComparer.Ordinal)
        .ToDictionary(pair => pair.Key.Value, pair => pair.Value, StringComparer.Ordinal);
    return JsonSerializer.Serialize(serialized, JsonOptions);
  }

  private static string SerializeStringArray(IEnumerable<string> values) => JsonSerializer.Serialize(values.Order(StringComparer.Ordinal).ToArray(), JsonOptions);

  private static string SerializeJobParams(JsonElement? jobParams)
  {
    if (jobParams is null || jobParams.Value.ValueKind == JsonValueKind.Undefined)
    {
      return "{}";
    }

    return jobParams.Value.GetRawText();
  }

  private static string SerializeEnumValue<TEnum>(TEnum value) where TEnum : struct, Enum => JsonSerializer.Deserialize<string>(JsonSerializer.Serialize(value)) ?? value.ToString();

  private static void RequireDefinedEnum<TEnum>(TEnum value, string name) where TEnum : struct, Enum
  {
    if (!Enum.IsDefined(value))
    {
      throw JobCreationError(PipelineErrorCode.ValidationError, "invalid_enum", $"{name} must be a defined {typeof(TEnum).Name} value.");
    }
  }

  private static PipelineJobCreationException JobCreationError(PipelineErrorCode code, string rule, string message, StageId? stageId = null, FieldName? fieldName = null) =>
      new(code, rule, message, stageId, fieldName);

  private sealed record ResolvedSeedItem(int Index, string? FilePath, string? DiscoveredFileId, string? MinnexItemId);


  private sealed record SubtaskSeedPlan(CreatedPipelineSubtask Subtask, IReadOnlyList<ResolvedSeedItem> SeedItems, bool CompletedGenerator);
}
