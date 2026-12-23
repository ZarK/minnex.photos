namespace Minnex.Photos.Sidecar;

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

internal static class PipelineItemIds
{
  /// <summary>Deterministic item id: a source item keeps its index in every subtask of the job.</summary>
  public static string For(string subtaskId, int itemIndex) =>
      $"{subtaskId}:{itemIndex.ToString(CultureInfo.InvariantCulture)}";
}

/// <summary>A downstream stage of a subtask and the fields it takes from that subtask.</summary>
/// <param name="FieldsFromUpstream">The fields the downstream stage cannot run without.</param>
/// <param name="OtherProducerSubtaskIds">The other subtasks that give the downstream stage a field it cannot run without.</param>
/// <param name="GateFieldsFromUpstream">
/// The optional fields the downstream stage waits for: when this subtask ends an item without them, the downstream
/// stage runs the item without them.
/// </param>
/// <param name="OtherGateProducerSubtaskIds">The other subtasks that give the downstream stage only optional fields.</param>
internal sealed record PipelineDownstreamEdge(
    string SubtaskId,
    StageId StageId,
    IReadOnlyList<string> FieldsFromUpstream,
    IReadOnlyList<string> OtherProducerSubtaskIds,
    IReadOnlyList<string> GateFieldsFromUpstream,
    IReadOnlyList<string> OtherGateProducerSubtaskIds);

/// <param name="ItemWorkers">The job's stageOverrides itemWorkers, else the profile's default for the execution class.</param>
/// <param name="CompletedByRunner">The generator stage of an import job: its runner, not its item rows, completes it.</param>
/// <param name="PendingRevisionsOnly">A checking stage the job runs only for pending revisions (<see cref="RevisionCheckStages"/>).</param>
/// <param name="OncePerPhoto">
/// A stage that runs once per photo: it waits for the job's copy decision, or takes every field from such stages. A
/// file that joined a photo as its copy completes it as skipped, without running it.
/// </param>
internal sealed record PipelineStagePlan(
    string SubtaskId,
    StageId StageId,
    PipelineExecutionClass ExecutionClass,
    int Tier,
    int Priority,
    int ItemWorkers,
    bool CompletedByRunner,
    IReadOnlyList<string> UpstreamSubtaskIds,
    IReadOnlyList<PipelineDownstreamEdge> Downstream,
    bool PendingRevisionsOnly = false,
    bool OncePerPhoto = false);

/// <summary>The resolved DAG of one job, mapped onto its subtasks. Built once per job.</summary>
internal sealed class PipelineJobPlan
{
  /// <summary>The whole-library steps a photo is not whole without: the copy decision and its merged values.</summary>
  private static readonly HashSet<StageId> PhotoSweeps = new() { CopyStageContracts.DetectDuplicatesStageId, CopyStageContracts.FuseMetadataStageId };

  private readonly IReadOnlyDictionary<string, PipelineStagePlan> stagesBySubtaskId;

  public PipelineJobPlan(
      string jobId,
      bool import,
      JsonElement jobParams,
      string createdAt,
      IReadOnlyList<PipelineStagePlan> stages,
      string? copyDecisionSubtaskId = null,
      string profile = "standard")
  {
    JobId = jobId;
    Import = import;
    JobParams = jobParams;
    CreatedAt = createdAt;
    CopyDecisionSubtaskId = copyDecisionSubtaskId;
    Profile = string.IsNullOrWhiteSpace(profile) ? "standard" : profile;
    HighPriority = IsHighPriority(jobParams);
    FollowUp = IsFollowUp(jobParams);
    SubtaskIds = stages.Select(stage => stage.SubtaskId).ToArray();
    PhotoSubtaskIds = stages
        .Where(stage => IsPhotoStep(stage.StageId, stage.ExecutionClass))
        .Select(stage => stage.SubtaskId)
        .ToHashSet(StringComparer.Ordinal);
    stagesBySubtaskId = stages.ToDictionary(stage => stage.SubtaskId, StringComparer.Ordinal);
  }

  public string JobId { get; }

  /// <summary>The job imports photos: an import, or a rerun that goes on with one.</summary>
  public bool Import { get; }

  /// <summary>The job's parallelism profile (<c>safe</c>, <c>standard</c>, <c>full</c>, or <c>max</c>).</summary>
  public string Profile { get; }

  public JsonElement JobParams { get; }

  /// <summary>The job parameter that asks for high priority; its value is <c>"high"</c>.</summary>
  public const string HighPriorityParameter = "priority";

  public string CreatedAt { get; }

  /// <summary>The subtask that decides whether each file is a photo of its own or a copy of one; null when the job decides none.</summary>
  public string? CopyDecisionSubtaskId { get; }

  /// <summary>A job the user's writes caused: its lanes get CPU permits before those of other jobs.</summary>
  public bool HighPriority { get; }

  /// <summary>Whether job parameters are those of a job the user's writes caused (<see cref="HighPriorityParameter"/>).</summary>
  public static bool IsHighPriority(JsonElement jobParams) =>
      jobParams.ValueKind == JsonValueKind.Object
      && jobParams.TryGetProperty(HighPriorityParameter, out var priority)
      && priority.ValueKind == JsonValueKind.String
      && priority.GetString() == "high";

  /// <summary>
  /// A job the engine made for its own request (<see cref="IntentDerivationDispatcher.EngineParameter"/>): its steps
  /// run on the turns and CPU permits no other job waits for.
  /// </summary>
  public bool FollowUp { get; }

  /// <summary>Whose work the job is, for its turns.</summary>
  public TurnClass TurnClass => HighPriority ? TurnClass.UserWrite : FollowUp ? TurnClass.FollowUp : TurnClass.Regular;

  /// <summary>Whether job parameters are those of a job the engine made for its own request.</summary>
  private static bool IsFollowUp(JsonElement jobParams) =>
      jobParams.ValueKind == JsonValueKind.Object
      && jobParams.TryGetProperty(IntentDerivationDispatcher.JobParameter, out var derivations)
      && derivations.ValueKind == JsonValueKind.Object
      && derivations.TryGetProperty(IntentDerivationDispatcher.EngineParameter, out var engine)
      && engine.ValueKind == JsonValueKind.True;

  public IReadOnlyList<string> SubtaskIds { get; }

  /// <summary>
  /// The subtasks of the photo's own steps: every step that works photo by photo, and the whole-library steps of its
  /// copy decision and merged values. The other whole-library steps learn from the photos (who a face is, trips, days,
  /// stack levels) and are not among them.
  /// </summary>
  public IReadOnlySet<string> PhotoSubtaskIds { get; }

  /// <summary>Whether a step is one of the photo's own (<see cref="PhotoSubtaskIds"/>).</summary>
  public static bool IsPhotoStep(StageId stageId, PipelineExecutionClass executionClass) =>
      executionClass != PipelineExecutionClass.ConvergenceSweep || PhotoSweeps.Contains(stageId);

  public PipelineStagePlan For(string subtaskId) =>
      stagesBySubtaskId.TryGetValue(subtaskId, out var stage)
          ? stage
          : throw new KeyNotFoundException($"Job '{JobId}' has no subtask '{subtaskId}'.");
}

/// <summary>Job plans by job id. The resolved DAG of a job is parsed once.</summary>
internal sealed class PipelineJobPlanCache
{
  private readonly ConcurrentDictionary<string, PipelineJobPlan> plansByJobId = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, PipelineParallelismProfileDefinition> profilesByName = new(StringComparer.OrdinalIgnoreCase);
  private readonly Func<string, bool> isGeneratorStage;
  private readonly PipelineParallelismProfileResolver profileResolver;

  /// <summary>Generator stages come from the executor registry.</summary>
  public PipelineJobPlanCache(
      Func<string, bool> isGeneratorStage,
      PipelineParallelismProfileResolver? profileResolver = null)
  {
    this.isGeneratorStage = isGeneratorStage ?? throw new ArgumentNullException(nameof(isGeneratorStage));
    this.profileResolver = profileResolver ?? new PipelineParallelismProfileResolver();
  }

  public PipelineJobPlan Get(SqliteCommand command, string jobId)
  {
    ArgumentNullException.ThrowIfNull(command);
    ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
    if (plansByJobId.TryGetValue(jobId, out var cached))
    {
      return cached;
    }

    var plan = Build(command, jobId);
    return plansByJobId.GetOrAdd(jobId, plan);
  }

  /// <summary>Drops the plan of a terminal job.</summary>
  public void Evict(string jobId) => plansByJobId.TryRemove(jobId, out _);

  private PipelineJobPlan Build(SqliteCommand command, string jobId)
  {
    command.Parameters.Clear();
    command.CommandText = """
            SELECT type, job_params, parallelism_config, profile, created_at, resolved_dag,
                   (SELECT source.type FROM jobs AS source WHERE source.id = jobs.source_job_id)
            FROM jobs
            WHERE id = $jobId;
            """;
    command.Parameters.AddWithValue("$jobId", jobId);
    string jobTypeText;
    string? jobParamsJson;
    string parallelismConfigJson;
    string profile;
    string createdAt;
    string resolvedDagJson;
    string? sourceJobType;
    using (var reader = command.ExecuteReader())
    {
      if (!reader.Read())
      {
        throw new PipelineSchedulerException(PipelineErrorCode.NotFound, "job_not_found", $"Job '{jobId}' was not found.");
      }

      jobTypeText = reader.GetString(0);
      jobParamsJson = reader.IsDBNull(1) ? null : reader.GetString(1);
      parallelismConfigJson = reader.GetString(2);
      profile = reader.GetString(3);
      createdAt = reader.GetString(4);
      resolvedDagJson = reader.GetString(5);
      sourceJobType = reader.IsDBNull(6) ? null : reader.GetString(6);
    }

    command.Parameters.Clear();
    command.CommandText = """
            SELECT id, stage_id, execution_class
            FROM job_subtasks
            WHERE job_id = $jobId
            ORDER BY created_at, id;
            """;
    command.Parameters.AddWithValue("$jobId", jobId);
    var subtasks = new List<(string Id, string StageId, PipelineExecutionClass ExecutionClass)>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        subtasks.Add((reader.GetString(0), reader.GetString(1), PipelineStateSerialization.DeserializeExecutionClass(reader.GetString(2))));
      }
    }

    var jobType = jobTypeText switch
    {
      "import" => PipelineJobType.Import,
      "enrichment" => PipelineJobType.Enrichment,
      "rerun" => PipelineJobType.Rerun,
      _ => throw new PipelineSchedulerException(PipelineErrorCode.ValidationError, "invalid_job_type", $"Job '{jobId}' has an unsupported type '{jobTypeText}'."),
    };

    ResolvedDag dag;
    try
    {
      dag = ParseDag(resolvedDagJson);
    }
    catch (JsonException ex)
    {
      throw InvalidResolvedDag(ex);
    }

    var subtaskIdByStageId = subtasks.ToDictionary(subtask => subtask.StageId, subtask => subtask.Id, StringComparer.Ordinal);
    foreach (var subtask in subtasks)
    {
      if (!dag.NodesByStageId.ContainsKey(subtask.StageId))
      {
        throw InvalidResolvedDag(new JsonException($"Resolved DAG has no node for subtask stage '{subtask.StageId}'."));
      }
    }

    // Edges between stages that have subtasks. A DAG node without a subtask has no items.
    var edges = dag.Edges
        .Where(edge => subtaskIdByStageId.ContainsKey(edge.FromStageId) && subtaskIdByStageId.ContainsKey(edge.ToStageId))
        .ToArray();
    var itemWorkerOverrides = ReadItemWorkerOverrides(parallelismConfigJson);
    var jobParams = ParseJobParams(jobParamsJson);
    var checkStageIds = RevisionCheckStages.Of(jobParams);
    var copyDecisionStageId = edges.FirstOrDefault(edge => edge.FieldName == CopyStageContracts.CopyDecisionField.Value)?.FromStageId;
    var oncePerPhoto = OncePerPhoto(edges);
    var stages = new List<PipelineStagePlan>(subtasks.Count);
    foreach (var subtask in subtasks)
    {
      var node = dag.NodesByStageId[subtask.StageId];
      var upstreamSubtaskIds = edges
          .Where(edge => edge.ToStageId == subtask.StageId)
          .Select(edge => subtaskIdByStageId[edge.FromStageId])
          .Distinct(StringComparer.Ordinal)
          .Order(StringComparer.Ordinal)
          .ToArray();
      var downstream = edges
          .Where(edge => edge.FromStageId == subtask.StageId)
          .GroupBy(edge => edge.ToStageId, StringComparer.Ordinal)
          .OrderBy(group => group.Key, StringComparer.Ordinal)
          .Select(group => new PipelineDownstreamEdge(
              subtaskIdByStageId[group.Key],
              new StageId(group.Key),
              group.Where(edge => !edge.Gate).Select(edge => edge.FieldName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
              OtherProducers(edges, group.Key, subtask.StageId, subtaskIdByStageId, gateOnly: false),
              group.Where(edge => edge.Gate).Select(edge => edge.FieldName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
              OtherProducers(edges, group.Key, subtask.StageId, subtaskIdByStageId, gateOnly: true)))
          .ToArray();
      var isGenerator = jobType == PipelineJobType.Import
          && upstreamSubtaskIds.Length == 0
          && isGeneratorStage(subtask.StageId);
      stages.Add(new PipelineStagePlan(
          subtask.Id,
          new StageId(subtask.StageId),
          subtask.ExecutionClass,
          node.Tier,
          node.Priority,
          itemWorkerOverrides.TryGetValue(subtask.StageId, out var itemWorkers)
              ? Math.Max(1, itemWorkers)
              : ProfileItemWorkers(profile, subtask.ExecutionClass),
          isGenerator,
          upstreamSubtaskIds,
          downstream,
          checkStageIds.Contains(subtask.StageId),
          oncePerPhoto.Contains(subtask.StageId)));
    }

    var import = jobType == PipelineJobType.Import || (jobType == PipelineJobType.Rerun && sourceJobType == "import");
    return new PipelineJobPlan(jobId, import, jobParams, createdAt, stages, copyDecisionStageId is null ? null : subtaskIdByStageId[copyDecisionStageId], profile);
  }

  /// <summary>
  /// The stages that run once per photo: those that wait for the copy decision, and those whose every field comes
  /// from such stages, as the stages that wait for the near-duplicate decision after the previews do. A stage that
  /// also takes a field from a stage that runs for every file, such as the copy sweep after the fingerprint, runs for
  /// every file too.
  /// </summary>
  private static HashSet<string> OncePerPhoto(IReadOnlyList<ResolvedDagEdge> edges)
  {
    var stages = edges.Where(edge => edge.FieldName == CopyStageContracts.CopyDecisionField.Value).Select(edge => edge.ToStageId).ToHashSet(StringComparer.Ordinal);
    var incoming = edges.GroupBy(edge => edge.ToStageId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Select(edge => edge.FromStageId).ToArray(), StringComparer.Ordinal);
    var grown = stages.Count > 0;
    while (grown)
    {
      grown = false;
      foreach (var (stageId, producers) in incoming)
      {
        if (!stages.Contains(stageId) && producers.All(stages.Contains))
        {
          stages.Add(stageId);
          grown = true;
        }
      }
    }

    return stages;
  }

  /// <summary>
  /// The other subtasks with an edge into a downstream stage: those that give it a field it cannot run without, or
  /// (<paramref name="gateOnly"/>) those that give it only optional fields.
  /// </summary>
  private static string[] OtherProducers(IReadOnlyList<ResolvedDagEdge> edges, string downstreamStageId, string upstreamStageId, IReadOnlyDictionary<string, string> subtaskIdByStageId, bool gateOnly) =>
      edges
          .Where(edge => edge.ToStageId == downstreamStageId && edge.FromStageId != upstreamStageId)
          .GroupBy(edge => edge.FromStageId, StringComparer.Ordinal)
          .Where(producer => producer.All(edge => edge.Gate) == gateOnly)
          .Select(producer => subtaskIdByStageId[producer.Key])
          .Order(StringComparer.Ordinal)
          .ToArray();

  private int ProfileItemWorkers(string profile, PipelineExecutionClass executionClass)
  {
    var definition = profilesByName.GetOrAdd(profile, profileResolver.ResolveProfile);
    return definition.ItemWorkersByExecutionClass.TryGetValue(executionClass, out var itemWorkers)
        ? Math.Max(1, itemWorkers)
        : 1;
  }

  private static Dictionary<string, int> ReadItemWorkerOverrides(string parallelismConfigJson)
  {
    var overrides = new Dictionary<string, int>(StringComparer.Ordinal);
    using var document = JsonDocument.Parse(parallelismConfigJson);
    if (document.RootElement.ValueKind != JsonValueKind.Object
        || !document.RootElement.TryGetProperty("stageOverrides", out var stageOverrides)
        || stageOverrides.ValueKind != JsonValueKind.Object)
    {
      return overrides;
    }

    foreach (var stageOverride in stageOverrides.EnumerateObject())
    {
      if (stageOverride.Value.ValueKind == JsonValueKind.Object
          && stageOverride.Value.TryGetProperty("itemWorkers", out var itemWorkers)
          && itemWorkers.ValueKind == JsonValueKind.Number
          && itemWorkers.TryGetInt32(out var value))
      {
        overrides[stageOverride.Name] = value;
      }
    }

    return overrides;
  }

  private static JsonElement ParseJobParams(string? jobParamsJson)
  {
    try
    {
      using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(jobParamsJson) ? "{}" : jobParamsJson);
      return document.RootElement.Clone();
    }
    catch (JsonException)
    {
      using var empty = JsonDocument.Parse("{}");
      return empty.RootElement.Clone();
    }
  }

  private static ResolvedDag ParseDag(string resolvedDagJson)
  {
    using var document = JsonDocument.Parse(resolvedDagJson);
    var root = document.RootElement;
    if (root.ValueKind != JsonValueKind.Object
        || !root.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array
        || !root.TryGetProperty("edges", out var edges) || edges.ValueKind != JsonValueKind.Array)
    {
      throw new JsonException("Resolved DAG must include 'nodes' and 'edges' arrays.");
    }

    var nodesByStageId = new Dictionary<string, ResolvedDagNode>(StringComparer.Ordinal);
    foreach (var node in nodes.EnumerateArray())
    {
      var stageId = ReadStageId(node, "stageId");
      nodesByStageId[stageId] = new ResolvedDagNode(ReadOptionalInt(node, "tier"), ReadOptionalInt(node, "priority"));
    }

    var parsedEdges = new List<ResolvedDagEdge>();
    foreach (var edge in edges.EnumerateArray())
    {
      var fromStageId = ReadStageId(edge, "fromStageId");
      var toStageId = ReadStageId(edge, "toStageId");
      var fieldName = ReadString(edge, "fieldName");
      if (!FieldName.IsValid(fieldName))
      {
        throw new JsonException("Resolved DAG edge property 'fieldName' must be a valid field name.");
      }

      if (!nodesByStageId.ContainsKey(fromStageId) || !nodesByStageId.ContainsKey(toStageId))
      {
        throw new JsonException($"Resolved DAG edge '{fromStageId}' -> '{toStageId}' references an unknown stage.");
      }

      var gate = edge.TryGetProperty("dependencyType", out var dependencyType)
          && dependencyType.ValueKind == JsonValueKind.String
          && dependencyType.GetString() == "optional-gate";
      parsedEdges.Add(new ResolvedDagEdge(fromStageId, toStageId, fieldName, gate));
    }

    return new ResolvedDag(nodesByStageId, parsedEdges);
  }

  private static string ReadStageId(JsonElement element, string propertyName)
  {
    var value = ReadString(element, propertyName);
    if (!StageId.IsValid(value))
    {
      throw new JsonException($"Resolved DAG property '{propertyName}' must be a valid stage ID.");
    }

    return value;
  }

  private static string ReadString(JsonElement element, string propertyName)
  {
    if (element.ValueKind != JsonValueKind.Object
        || !element.TryGetProperty(propertyName, out var property)
        || property.ValueKind != JsonValueKind.String
        || string.IsNullOrWhiteSpace(property.GetString()))
    {
      throw new JsonException($"Resolved DAG entry is missing required string property '{propertyName}'.");
    }

    return property.GetString()!;
  }

  private static int ReadOptionalInt(JsonElement element, string propertyName) =>
      element.TryGetProperty(propertyName, out var property)
      && property.ValueKind == JsonValueKind.Number
      && property.TryGetInt32(out var value)
          ? value
          : 0;

  private static PipelineSchedulerException InvalidResolvedDag(Exception innerException) =>
      new(PipelineErrorCode.ValidationError, "invalid_resolved_dag", "Scheduler could not read a persisted resolved DAG.", innerException);

  private sealed record ResolvedDagNode(int Tier, int Priority);

  /// <param name="Gate">An optional field the downstream stage waits for but can run without.</param>
  private sealed record ResolvedDagEdge(string FromStageId, string ToStageId, string FieldName, bool Gate);

  private sealed record ResolvedDag(IReadOnlyDictionary<string, ResolvedDagNode> NodesByStageId, IReadOnlyList<ResolvedDagEdge> Edges);
}
