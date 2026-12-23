namespace Minnex.Photos.Pipeline;

public interface IStageRegistry
{
  void Register(StageContract stage);

  void Validate();

  IReadOnlyList<FieldName> ListRootInputFields();

  IReadOnlyList<StageContract> ListStages();

  StageContract GetStage(StageId stageId);

  StageContract? FindStage(StageId stageId);

  IReadOnlyList<StageContract> ListStagesByCategory(StageCategory category);

  IReadOnlyList<StageContract> ListStagesByExecutionClass(PipelineExecutionClass executionClass);
}

public sealed class InMemoryStageRegistry : IStageRegistry
{
  private readonly object syncRoot = new();
  private readonly Dictionary<string, StageContract> stagesById = new(StringComparer.Ordinal);
  private readonly HashSet<string> rootInputFields;

  public InMemoryStageRegistry()
      : this(rootInputFields: null)
  {
  }

  public InMemoryStageRegistry(IEnumerable<FieldName>? rootInputFields)
  {
    this.rootInputFields = BuildRootInputFields(rootInputFields);
  }

  public InMemoryStageRegistry(IEnumerable<StageContract> stages, IEnumerable<FieldName>? rootInputFields = null)
      : this(rootInputFields)
  {
    ArgumentNullException.ThrowIfNull(stages);

    foreach (var stage in stages)
    {
      Register(stage);
    }

    Validate();
  }

  public void Register(StageContract stage)
  {
    ArgumentNullException.ThrowIfNull(stage);
    ValidateStageShape(stage);

    lock (syncRoot)
    {
      if (stagesById.ContainsKey(stage.StageId.Value))
      {
        throw StageRegistryError(PipelineErrorCode.Conflict, "duplicate_stage_id", stage.StageId, null, new[] { stage.StageId }, $"Stage ID '{stage.StageId.Value}' is already registered.");
      }

      stagesById.Add(stage.StageId.Value, stage);
    }
  }

  public void Validate()
  {
    StageContract[] stages;
    lock (syncRoot)
    {
      stages = ListStagesInDeterministicOrder(stagesById.Values);
    }

    ValidateFieldContracts(stages, rootInputFields);
  }

  public IReadOnlyList<StageContract> ListStages()
  {
    lock (syncRoot)
    {
      return ListStagesInDeterministicOrder(stagesById.Values);
    }
  }

  public IReadOnlyList<FieldName> ListRootInputFields() =>
      rootInputFields.Order(StringComparer.Ordinal).Select(field => new FieldName(field)).ToArray();

  public StageContract GetStage(StageId stageId)
  {
    var stage = FindStage(stageId);
    if (stage is null)
    {
      throw StageRegistryError(PipelineErrorCode.NotFound, "stage_not_found", stageId, null, Array.Empty<StageId>(), $"Stage ID '{stageId.Value}' is not registered.");
    }

    return stage;
  }

  public StageContract? FindStage(StageId stageId)
  {
    RequireValidStageId(stageId);

    lock (syncRoot)
    {
      return stagesById.GetValueOrDefault(stageId.Value);
    }
  }

  public IReadOnlyList<StageContract> ListStagesByCategory(StageCategory category)
  {
    RequireDefinedEnum(category, nameof(category));

    lock (syncRoot)
    {
      return ListStagesInDeterministicOrder(stagesById.Values.Where(stage => stage.Category == category));
    }
  }

  public IReadOnlyList<StageContract> ListStagesByExecutionClass(PipelineExecutionClass executionClass)
  {
    RequireDefinedEnum(executionClass, nameof(executionClass));

    lock (syncRoot)
    {
      return ListStagesInDeterministicOrder(stagesById.Values.Where(stage => stage.ExecutionClass == executionClass));
    }
  }

  private static StageContract[] ListStagesInDeterministicOrder(IEnumerable<StageContract> stages) =>
      stages.OrderBy(stage => stage.StageId.Value, StringComparer.Ordinal).ToArray();

  private static HashSet<string> BuildRootInputFields(IEnumerable<FieldName>? fields)
  {
    var rootFields = new HashSet<string>(StringComparer.Ordinal);
    if (fields is null)
    {
      return rootFields;
    }

    foreach (var field in fields)
    {
      if (!FieldName.IsValid(field.Value))
      {
        throw StageRegistryError(PipelineErrorCode.ValidationError, "invalid_root_field", null, field, Array.Empty<StageId>(), $"Root input field '{field.Value}' is not a valid field name.");
      }

      rootFields.Add(field.Value);
    }

    return rootFields;
  }

  private static void ValidateStageShape(StageContract stage)
  {
    try
    {
      StageContractValidator.Validate(stage);
    }
    catch (StageContractValidationException ex)
    {
      throw StageRegistryError(ex.Code, "invalid_stage_contract", stage.StageId, null, Array.Empty<StageId>(), $"Stage '{DescribeStageId(stage.StageId)}' has invalid contract: {ex.Message}");
    }
  }

  private static void ValidateFieldContracts(IReadOnlyList<StageContract> stages, IReadOnlySet<string> rootInputFields)
  {
    var producersByField = BuildProducersByField(stages);
    ValidateUniqueProducers(producersByField);
    ValidateInputFieldsHaveProducers(stages, producersByField, rootInputFields);
  }

  private static IReadOnlyDictionary<string, IReadOnlyList<StageContract>> BuildProducersByField(IReadOnlyList<StageContract> stages)
  {
    var producersByField = new Dictionary<string, List<StageContract>>(StringComparer.Ordinal);
    foreach (var stage in stages)
    {
      ValidateStageShape(stage);
      foreach (var field in stage.Produces)
      {
        if (!producersByField.TryGetValue(field.Value, out var producers))
        {
          producers = new List<StageContract>();
          producersByField.Add(field.Value, producers);
        }

        producers.Add(stage);
      }
    }

    return producersByField.ToDictionary(
        pair => pair.Key,
        pair => (IReadOnlyList<StageContract>)ListStagesInDeterministicOrder(pair.Value),
        StringComparer.Ordinal);
  }

  private static void ValidateUniqueProducers(IReadOnlyDictionary<string, IReadOnlyList<StageContract>> producersByField)
  {
    var duplicateProducer = producersByField
        .Where(pair => pair.Value.Count > 1)
        .OrderBy(pair => pair.Key, StringComparer.Ordinal)
        .FirstOrDefault();
    if (duplicateProducer.Value is null)
    {
      return;
    }

    var producingStageIds = duplicateProducer.Value.Select(stage => stage.StageId).ToArray();
    throw StageRegistryError(
        PipelineErrorCode.Conflict,
        "duplicate_producer",
        producingStageIds[0],
        new FieldName(duplicateProducer.Key),
        producingStageIds,
        $"Field '{duplicateProducer.Key}' is produced by multiple stages: {string.Join(", ", producingStageIds.Select(stageId => $"'{stageId.Value}'"))}.");
  }

  private static void ValidateInputFieldsHaveProducers(
      IReadOnlyList<StageContract> stages,
      IReadOnlyDictionary<string, IReadOnlyList<StageContract>> producersByField,
      IReadOnlySet<string> rootInputFields)
  {
    foreach (var stage in stages)
    {
      ValidateInputFieldList(stage, stage.Requires, "missing_required_producer", producersByField, rootInputFields);
      ValidateInputFieldList(stage, stage.Optional, "missing_optional_producer", producersByField, rootInputFields);
      ValidateInputFieldList(stage, stage.OptionalGates, "missing_optional_gate_producer", producersByField, rootInputFields);
    }
  }

  private static void ValidateInputFieldList(
      StageContract stage,
      IReadOnlyList<FieldName> fields,
      string rule,
      IReadOnlyDictionary<string, IReadOnlyList<StageContract>> producersByField,
      IReadOnlySet<string> rootInputFields)
  {
    foreach (var field in fields.OrderBy(field => field.Value, StringComparer.Ordinal))
    {
      if (producersByField.ContainsKey(field.Value) || rootInputFields.Contains(field.Value))
      {
        continue;
      }

      throw StageRegistryError(
          PipelineErrorCode.ValidationError,
          rule,
          stage.StageId,
          field,
          Array.Empty<StageId>(),
          $"Stage '{stage.StageId.Value}' references field '{field.Value}' but no registered stage produces it and it is not a root input field.");
    }
  }

  private static void RequireValidStageId(StageId stageId)
  {
    if (!StageId.IsValid(stageId.Value))
    {
      throw StageRegistryError(PipelineErrorCode.ValidationError, "invalid_stage_id", null, null, Array.Empty<StageId>(), "stageId must be a valid stage ID.");
    }
  }

  private static void RequireDefinedEnum<TEnum>(TEnum value, string name) where TEnum : struct, Enum
  {
    if (!Enum.IsDefined(value))
    {
      throw StageRegistryError(PipelineErrorCode.ValidationError, "invalid_filter", null, null, Array.Empty<StageId>(), $"{name} must be a defined {typeof(TEnum).Name} value.");
    }
  }

  private static string DescribeStageId(StageId stageId) => StageId.IsValid(stageId.Value) ? stageId.Value : "<invalid>";

  private static StageRegistryException StageRegistryError(PipelineErrorCode code, string rule, StageId? stageId, FieldName? fieldName, IReadOnlyList<StageId> relatedStageIds, string message) =>
      new(code, message, rule, stageId, fieldName, relatedStageIds);
}

public sealed class StageRegistryException : Exception
{
  public StageRegistryException(
      PipelineErrorCode code,
      string message,
      string rule = "registry_error",
      StageId? stageId = null,
      FieldName? fieldName = null,
      IReadOnlyList<StageId>? relatedStageIds = null)
      : base(message)
  {
    Code = code;
    Rule = rule;
    StageId = stageId;
    FieldName = fieldName;
    RelatedStageIds = relatedStageIds?.ToArray() ?? Array.Empty<StageId>();
  }

  public PipelineErrorCode Code { get; }

  public string Rule { get; }

  public StageId? StageId { get; }

  public FieldName? FieldName { get; }

  public IReadOnlyList<StageId> RelatedStageIds { get; }
}
