using System.Text.Json.Serialization;

namespace Minnex.Photos.Pipeline;

[JsonConverter(typeof(StrictJsonStringEnumConverter<PipelineDagDependencyType>))]
public enum PipelineDagDependencyType
{
  [JsonStringEnumMemberName("required")]
  Required,

  [JsonStringEnumMemberName("optional-gate")]
  OptionalGate,
}

/// <param name="PresentFields">
/// Fields the job's items already have, for a job over minnex items the library holds: a required
/// field that no enabled stage produces is then read as stored, not refused. A field that an
/// enabled stage produces still orders that stage first.
/// </param>
/// <param name="StageOrder">
/// The order a job asks for between stages its contracts do not order: the later stage waits for each item of the
/// earlier one as for an optional field (<see cref="PipelineStageOrder"/>). An order whose stages the job does not
/// both run adds nothing.
/// </param>
public sealed record PipelineDagResolutionRequest(
    IReadOnlyList<StageId> EnabledStageIds,
    IReadOnlyList<FieldName>? EnabledOptionalGates = null,
    IReadOnlyDictionary<StageId, int>? PeerPriorityOverrides = null,
    IReadOnlyCollection<FieldName>? PresentFields = null,
    IReadOnlyList<PipelineStageOrder>? StageOrder = null);

/// <summary>
/// A stage that reads what another stage of the same job writes, though not through a field of its contract: it runs
/// an item once <paramref name="Before"/> ended it, and still runs the item when <paramref name="Before"/> failed it.
/// </summary>
public sealed record PipelineStageOrder(StageId Before, StageId After);

public sealed record PipelineDag(
    IReadOnlyList<PipelineDagNode> Nodes,
    IReadOnlyList<PipelineDagEdge> Edges,
    IReadOnlyList<PipelineDagTier> Tiers,
    IReadOnlyList<PipelinePeerGroup> PeerGroups);

public sealed record PipelineDagNode(
    StageId StageId,
    string DisplayName,
    StageCategory Category,
    PipelineExecutionClass ExecutionClass,
    int Tier,
    int Priority);

public sealed record PipelineDagEdge(
    StageId FromStageId,
    StageId ToStageId,
    FieldName FieldName,
    PipelineDagDependencyType DependencyType);

public sealed record PipelineDagTier(int Index, IReadOnlyList<StageId> StageIds);

public sealed record PipelinePeerGroup(int Tier, IReadOnlyList<FieldName> ReadinessFields, IReadOnlyList<StageId> StageIds);

public sealed class PipelineDagResolutionException : Exception
{
  public PipelineDagResolutionException(
      PipelineErrorCode code,
      string message,
      string rule,
      StageId? stageId = null,
      FieldName? fieldName = null,
      IReadOnlyList<StageId>? cyclePath = null)
      : base(message)
  {
    Code = code;
    Rule = rule;
    StageId = stageId;
    FieldName = fieldName;
    CyclePath = cyclePath?.ToArray() ?? Array.Empty<StageId>();
  }

  public PipelineErrorCode Code { get; }

  public string Rule { get; }

  public StageId? StageId { get; }

  public FieldName? FieldName { get; }

  public IReadOnlyList<StageId> CyclePath { get; }
}

public sealed class PipelineDagResolver
{
  private readonly IStageRegistry registry;

  public PipelineDagResolver(IStageRegistry registry)
  {
    this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
  }

  public PipelineDag Resolve(PipelineDagResolutionRequest request)
  {
    ArgumentNullException.ThrowIfNull(request);
    ArgumentNullException.ThrowIfNull(request.EnabledStageIds);
    registry.Validate();

    var enabledStageIds = RequireEnabledStageIds(request.EnabledStageIds);
    var enabledGateFields = BuildEnabledGateFields(request.EnabledOptionalGates);
    var rootInputFields = registry.ListRootInputFields().Select(field => field.Value).ToHashSet(StringComparer.Ordinal);
    var presentFields = (request.PresentFields ?? Array.Empty<FieldName>()).Select(field => field.Value).ToHashSet(StringComparer.Ordinal);
    var priorityOverrides = BuildPriorityOverrides(request.PeerPriorityOverrides);
    var selectedStages = enabledStageIds.Select(stageId => registry.GetStage(stageId)).ToArray();
    ValidateEnabledOptionalGates(enabledGateFields, selectedStages);

    // A stage waits for each of its optional fields whose producer runs in the job, and runs an item without the
    // field when the producer cannot give it: the gates asked for add nothing a job does not already wait for.
    enabledGateFields.UnionWith(selectedStages.SelectMany(stage => stage.OptionalGates).Select(field => field.Value));
    var selectedStageIds = selectedStages.Select(stage => stage.StageId.Value).ToHashSet(StringComparer.Ordinal);
    var producersByField = BuildSelectedProducersByField(selectedStages);
    var edges = BuildEdges(selectedStages, selectedStageIds, producersByField, enabledGateFields, rootInputFields, presentFields, request.StageOrder ?? Array.Empty<PipelineStageOrder>());
    var tierStageIds = ComputeTiers(selectedStages, edges);
    var tierByStageId = BuildTierByStageId(tierStageIds);
    var nodes = selectedStages
        .Select(stage => new PipelineDagNode(stage.StageId, stage.DisplayName, stage.Category, stage.ExecutionClass, tierByStageId[stage.StageId.Value], PriorityFor(stage, priorityOverrides)))
        .OrderBy(node => node.Tier)
        .ThenBy(node => node.Priority)
        .ThenBy(node => node.StageId.Value, StringComparer.Ordinal)
        .ToArray();
    var tiers = tierStageIds
        .Select((stageIds, index) => new PipelineDagTier(index, SortStageIdsForTier(stageIds, selectedStages, priorityOverrides)))
        .ToArray();
    var peerGroups = BuildPeerGroups(tiers, selectedStages, enabledGateFields, priorityOverrides);

    return new PipelineDag(nodes, edges, tiers, peerGroups);
  }

  private static StageId[] RequireEnabledStageIds(IReadOnlyList<StageId> enabledStageIds)
  {
    if (enabledStageIds.Count == 0)
    {
      throw ResolutionError(PipelineErrorCode.ValidationError, "no_enabled_stages", null, null, Array.Empty<StageId>(), "At least one stage must be enabled.");
    }

    var seen = new HashSet<string>(StringComparer.Ordinal);
    var result = new List<StageId>();
    foreach (var stageId in enabledStageIds)
    {
      if (!StageId.IsValid(stageId.Value))
      {
        throw ResolutionError(PipelineErrorCode.ValidationError, "invalid_enabled_stage", stageId, null, Array.Empty<StageId>(), $"Enabled stage ID '{stageId.Value}' is invalid.");
      }

      if (!seen.Add(stageId.Value))
      {
        throw ResolutionError(PipelineErrorCode.Conflict, "duplicate_enabled_stage", stageId, null, Array.Empty<StageId>(), $"Enabled stage ID '{stageId.Value}' is duplicated.");
      }

      result.Add(stageId);
    }

    return result.OrderBy(stageId => stageId.Value, StringComparer.Ordinal).ToArray();
  }

  private static HashSet<string> BuildEnabledGateFields(IReadOnlyList<FieldName>? enabledOptionalGates)
  {
    var fields = new HashSet<string>(StringComparer.Ordinal);
    if (enabledOptionalGates is null)
    {
      return fields;
    }

    foreach (var field in enabledOptionalGates)
    {
      if (!FieldName.IsValid(field.Value))
      {
        throw ResolutionError(PipelineErrorCode.ValidationError, "invalid_optional_gate", null, field, Array.Empty<StageId>(), $"Enabled optional gate field '{field.Value}' is invalid.");
      }

      fields.Add(field.Value);
    }

    return fields;
  }

  private static void ValidateEnabledOptionalGates(IReadOnlySet<string> enabledGateFields, IReadOnlyList<StageContract> selectedStages)
  {
    if (enabledGateFields.Count == 0)
    {
      return;
    }

    var declaredGateFields = selectedStages
        .SelectMany(stage => stage.OptionalGates)
        .Select(field => field.Value)
        .ToHashSet(StringComparer.Ordinal);
    foreach (var field in enabledGateFields.Order(StringComparer.Ordinal))
    {
      if (!declaredGateFields.Contains(field))
      {
        throw ResolutionError(PipelineErrorCode.ValidationError, "unknown_optional_gate", null, new FieldName(field), Array.Empty<StageId>(), $"Enabled optional gate field '{field}' is not declared by any enabled stage.");
      }
    }
  }

  private static IReadOnlyDictionary<string, int> BuildPriorityOverrides(IReadOnlyDictionary<StageId, int>? overrides)
  {
    var result = new Dictionary<string, int>(StringComparer.Ordinal);
    if (overrides is null)
    {
      return result;
    }

    foreach (var (stageId, priority) in overrides)
    {
      if (!StageId.IsValid(stageId.Value))
      {
        throw ResolutionError(PipelineErrorCode.ValidationError, "invalid_priority_override", stageId, null, Array.Empty<StageId>(), $"Priority override stage ID '{stageId.Value}' is invalid.");
      }

      if (priority < 0)
      {
        throw ResolutionError(PipelineErrorCode.ValidationError, "invalid_priority_override", stageId, null, Array.Empty<StageId>(), $"Priority override for stage '{stageId.Value}' must be zero or greater.");
      }

      result[stageId.Value] = priority;
    }

    return result;
  }

  private static IReadOnlyDictionary<string, StageContract> BuildSelectedProducersByField(IReadOnlyList<StageContract> selectedStages)
  {
    var producers = new Dictionary<string, StageContract>(StringComparer.Ordinal);
    foreach (var stage in selectedStages)
    {
      foreach (var field in stage.Produces)
      {
        producers[field.Value] = stage;
      }
    }

    return producers;
  }

  private static PipelineDagEdge[] BuildEdges(
      IReadOnlyList<StageContract> selectedStages,
      IReadOnlySet<string> selectedStageIds,
      IReadOnlyDictionary<string, StageContract> producersByField,
      IReadOnlySet<string> enabledGateFields,
      IReadOnlySet<string> rootInputFields,
      IReadOnlySet<string> presentFields,
      IReadOnlyList<PipelineStageOrder> stageOrder)
  {
    var edges = new List<PipelineDagEdge>();
    foreach (var stage in selectedStages.OrderBy(stage => stage.StageId.Value, StringComparer.Ordinal))
    {
      AddEdgesForFields(stage, stage.Requires, PipelineDagDependencyType.Required, selectedStageIds, producersByField, rootInputFields, presentFields, edges);
      // An enabled gate waits for its field from the producer in this job. When the job runs no producer of that
      // field, there is nothing to wait for, so the gate does not apply: a gate never blocks a job on its own.
      var enabledOptionalGateFields = stage.OptionalGates
          .Where(field => enabledGateFields.Contains(field.Value))
          .Where(field => rootInputFields.Contains(field.Value)
              || presentFields.Contains(field.Value)
              || (producersByField.TryGetValue(field.Value, out var producer) && selectedStageIds.Contains(producer.StageId.Value)))
          .ToArray();
      AddEdgesForFields(stage, enabledOptionalGateFields, PipelineDagDependencyType.OptionalGate, selectedStageIds, producersByField, rootInputFields, presentFields, edges);
    }

    // An order the job asks for waits like an optional field of the earlier stage, unless the contracts already order the two.
    var stagesById = selectedStages.ToDictionary(stage => stage.StageId.Value, StringComparer.Ordinal);
    foreach (var order in stageOrder)
    {
      if (!stagesById.TryGetValue(order.Before.Value, out var before)
          || !selectedStageIds.Contains(order.After.Value)
          || edges.Any(edge => edge.FromStageId == order.Before && edge.ToStageId == order.After))
      {
        continue;
      }

      if (before.Produces.Count == 0)
      {
        throw ResolutionError(PipelineErrorCode.ValidationError, "stage_order_without_field", order.Before, null, new[] { order.Before, order.After }, $"Stage '{order.After.Value}' cannot wait for stage '{order.Before.Value}', which produces no field.");
      }

      edges.Add(new PipelineDagEdge(order.Before, order.After, before.Produces.OrderBy(field => field.Value, StringComparer.Ordinal).First(), PipelineDagDependencyType.OptionalGate));
    }

    return edges
        .OrderBy(edge => edge.FromStageId.Value, StringComparer.Ordinal)
        .ThenBy(edge => edge.ToStageId.Value, StringComparer.Ordinal)
        .ThenBy(edge => edge.FieldName.Value, StringComparer.Ordinal)
        .ThenBy(edge => edge.DependencyType)
        .ToArray();
  }

  private static void AddEdgesForFields(
      StageContract stage,
      IEnumerable<FieldName> fields,
      PipelineDagDependencyType dependencyType,
      IReadOnlySet<string> selectedStageIds,
      IReadOnlyDictionary<string, StageContract> producersByField,
      IReadOnlySet<string> rootInputFields,
      IReadOnlySet<string> presentFields,
      List<PipelineDagEdge> edges)
  {
    foreach (var field in fields.OrderBy(field => field.Value, StringComparer.Ordinal))
    {
      if (rootInputFields.Contains(field.Value))
      {
        continue;
      }

      if (!producersByField.TryGetValue(field.Value, out var producer) || !selectedStageIds.Contains(producer.StageId.Value))
      {
        if (presentFields.Contains(field.Value))
        {
          continue;
        }

        throw ResolutionError(PipelineErrorCode.ValidationError, "missing_enabled_producer", stage.StageId, field, Array.Empty<StageId>(), $"Stage '{stage.StageId.Value}' requires field '{field.Value}' but its producer is not enabled.");
      }

      edges.Add(new PipelineDagEdge(producer.StageId, stage.StageId, field, dependencyType));
    }
  }

  private static IReadOnlyList<IReadOnlyList<StageId>> ComputeTiers(IReadOnlyList<StageContract> selectedStages, IReadOnlyList<PipelineDagEdge> edges)
  {
    var outgoingByStageId = selectedStages.ToDictionary(stage => stage.StageId.Value, _ => new List<string>(), StringComparer.Ordinal);
    var incomingCounts = selectedStages.ToDictionary(stage => stage.StageId.Value, _ => 0, StringComparer.Ordinal);
    foreach (var edge in edges)
    {
      outgoingByStageId[edge.FromStageId.Value].Add(edge.ToStageId.Value);
      incomingCounts[edge.ToStageId.Value]++;
    }

    var remaining = selectedStages.Select(stage => stage.StageId.Value).ToHashSet(StringComparer.Ordinal);
    var tiers = new List<IReadOnlyList<StageId>>();
    while (remaining.Count > 0)
    {
      var current = remaining
          .Where(stageId => incomingCounts[stageId] == 0)
          .Order(StringComparer.Ordinal)
          .ToArray();
      if (current.Length == 0)
      {
        var cyclePath = FindCyclePath(remaining, outgoingByStageId);
        throw ResolutionError(PipelineErrorCode.ValidationError, "cycle_detected", cyclePath.FirstOrDefault(), null, cyclePath, $"Pipeline DAG contains a cycle: {string.Join(" -> ", cyclePath.Select(stageId => stageId.Value))}.");
      }

      tiers.Add(current.Select(stageId => new StageId(stageId)).ToArray());
      foreach (var stageId in current)
      {
        remaining.Remove(stageId);
        foreach (var downstreamStageId in outgoingByStageId[stageId].Order(StringComparer.Ordinal))
        {
          incomingCounts[downstreamStageId]--;
        }
      }
    }

    return tiers;
  }

  private static IReadOnlyDictionary<string, int> BuildTierByStageId(IReadOnlyList<IReadOnlyList<StageId>> tiers)
  {
    var tierByStageId = new Dictionary<string, int>(StringComparer.Ordinal);
    for (var index = 0; index < tiers.Count; index++)
    {
      foreach (var stageId in tiers[index])
      {
        tierByStageId[stageId.Value] = index;
      }
    }

    return tierByStageId;
  }

  private static StageId[] SortStageIdsForTier(IReadOnlyList<StageId> stageIds, IReadOnlyList<StageContract> selectedStages, IReadOnlyDictionary<string, int> priorityOverrides)
  {
    var stagesById = selectedStages.ToDictionary(stage => stage.StageId.Value, StringComparer.Ordinal);
    return stageIds
        .OrderBy(stageId => PriorityFor(stagesById[stageId.Value], priorityOverrides))
        .ThenBy(stageId => stageId.Value, StringComparer.Ordinal)
        .ToArray();
  }

  private static PipelinePeerGroup[] BuildPeerGroups(
      IReadOnlyList<PipelineDagTier> tiers,
      IReadOnlyList<StageContract> selectedStages,
      IReadOnlySet<string> enabledGateFields,
      IReadOnlyDictionary<string, int> priorityOverrides)
  {
    var stagesById = selectedStages.ToDictionary(stage => stage.StageId.Value, StringComparer.Ordinal);
    var peerGroups = new List<PipelinePeerGroup>();
    foreach (var tier in tiers)
    {
      var groups = tier.StageIds
          .Select(stageId => stagesById[stageId.Value])
          .GroupBy(stage => ReadinessKey(stage, enabledGateFields), StringComparer.Ordinal)
          .Where(group => group.Count() > 1)
          .OrderBy(group => group.Key, StringComparer.Ordinal);
      foreach (var group in groups)
      {
        var sortedStageIds = group
            .OrderBy(stage => PriorityFor(stage, priorityOverrides))
            .ThenBy(stage => stage.StageId.Value, StringComparer.Ordinal)
            .Select(stage => stage.StageId)
            .ToArray();
        var readinessFields = ReadinessFields(group.First(), enabledGateFields);
        peerGroups.Add(new PipelinePeerGroup(tier.Index, readinessFields, sortedStageIds));
      }
    }

    return peerGroups.ToArray();
  }

  private static string ReadinessKey(StageContract stage, IReadOnlySet<string> enabledGateFields) =>
      string.Join("|", ReadinessFields(stage, enabledGateFields).Select(field => field.Value));

  private static FieldName[] ReadinessFields(StageContract stage, IReadOnlySet<string> enabledGateFields) =>
      stage.Requires
          .Concat(stage.OptionalGates.Where(field => enabledGateFields.Contains(field.Value)))
          .Select(field => field.Value)
          .Distinct(StringComparer.Ordinal)
          .Order(StringComparer.Ordinal)
          .Select(field => new FieldName(field))
          .ToArray();

  private static int PriorityFor(StageContract stage, IReadOnlyDictionary<string, int> priorityOverrides) =>
      priorityOverrides.TryGetValue(stage.StageId.Value, out var priority) ? priority : stage.DefaultPriority;

  private static StageId[] FindCyclePath(IReadOnlySet<string> remaining, IReadOnlyDictionary<string, List<string>> outgoingByStageId)
  {
    var visiting = new HashSet<string>(StringComparer.Ordinal);
    var visited = new HashSet<string>(StringComparer.Ordinal);
    var stack = new List<string>();

    foreach (var stageId in remaining.Order(StringComparer.Ordinal))
    {
      var cycle = Visit(stageId);
      if (cycle is not null)
      {
        return cycle.Select(value => new StageId(value)).ToArray();
      }
    }

    return remaining.Order(StringComparer.Ordinal).Select(stageId => new StageId(stageId)).ToArray();

    string[]? Visit(string stageId)
    {
      if (visited.Contains(stageId))
      {
        return null;
      }

      if (!visiting.Add(stageId))
      {
        var cycleStart = stack.IndexOf(stageId);
        return stack.Skip(cycleStart).Append(stageId).ToArray();
      }

      stack.Add(stageId);
      foreach (var downstream in outgoingByStageId[stageId].Where(remaining.Contains).Order(StringComparer.Ordinal))
      {
        var cycle = Visit(downstream);
        if (cycle is not null)
        {
          return cycle;
        }
      }

      stack.RemoveAt(stack.Count - 1);
      visiting.Remove(stageId);
      visited.Add(stageId);
      return null;
    }
  }

  private static PipelineDagResolutionException ResolutionError(PipelineErrorCode code, string rule, StageId? stageId, FieldName? fieldName, IReadOnlyList<StageId> cyclePath, string message) =>
      new(code, message, rule, stageId, fieldName, cyclePath);
}
