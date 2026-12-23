using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Minnex.Photos.Pipeline;

public readonly record struct StageId
{
  private const string Pattern = "\\A[a-z][a-z0-9]*(?:_[a-z0-9]+)*\\z";
  private static readonly Regex Validator = new(Pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);

  public StageId(string value)
  {
    if (!IsValid(value))
    {
      throw new ArgumentException("Stage IDs must be lower snake_case identifiers starting with a letter.", nameof(value));
    }

    Value = value;
  }

  public string Value { get; }

  public static bool IsValid(string? value) => !string.IsNullOrWhiteSpace(value) && Validator.IsMatch(value);

  public override string ToString() => Value;
}

public readonly record struct FieldName
{
  private const string Pattern = "\\A[a-z][a-z0-9]*(?:_[a-z0-9]+)*\\z";
  private static readonly Regex Validator = new(Pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);

  public FieldName(string value)
  {
    if (!IsValid(value))
    {
      throw new ArgumentException("Field names must be lower snake_case identifiers starting with a letter.", nameof(value));
    }

    Value = value;
  }

  public string Value { get; }

  public static bool IsValid(string? value) => !string.IsNullOrWhiteSpace(value) && Validator.IsMatch(value);

  public override string ToString() => Value;
}

public readonly record struct CorrelationId
{
  private const string Pattern = "\\A[A-Za-z0-9][A-Za-z0-9._:-]{0,127}\\z";
  private static readonly Regex Validator = new(Pattern, RegexOptions.Compiled | RegexOptions.CultureInvariant);

  public CorrelationId(string value)
  {
    if (!IsValid(value))
    {
      throw new ArgumentException("Correlation IDs must be non-empty trace/span tokens without whitespace.", nameof(value));
    }

    Value = value;
  }

  public string Value { get; }

  public static bool IsValid(string? value) => !string.IsNullOrWhiteSpace(value) && Validator.IsMatch(value);

  public override string ToString() => Value;
}

public sealed record CorrelationIds(CorrelationId TraceId, CorrelationId SpanId);

[JsonConverter(typeof(StrictJsonStringEnumConverter<PipelineExecutionClass>))]
public enum PipelineExecutionClass
{
  [JsonStringEnumMemberName("streaming-item-worker")]
  StreamingItemWorker,

  [JsonStringEnumMemberName("convergence-sweep")]
  ConvergenceSweep,

  [JsonStringEnumMemberName("provider-bound")]
  ProviderBound,

  [JsonStringEnumMemberName("model-bound-batch")]
  ModelBoundBatch,
}

[JsonConverter(typeof(StrictJsonStringEnumConverter<ScopePolicy>))]
public enum ScopePolicy
{
  [JsonStringEnumMemberName("import-scope")]
  ImportScope,

  [JsonStringEnumMemberName("library-wide")]
  LibraryWide,

  [JsonStringEnumMemberName("selected-plus-neighbors")]
  SelectedPlusNeighbors,
}

[JsonConverter(typeof(StrictJsonStringEnumConverter<StageCategory>))]
public enum StageCategory
{
  [JsonStringEnumMemberName("core")]
  Core,

  [JsonStringEnumMemberName("local-enrichment")]
  LocalEnrichment,

  [JsonStringEnumMemberName("external-enrichment")]
  ExternalEnrichment,

  [JsonStringEnumMemberName("ai")]
  Ai,
}

[JsonConverter(typeof(StrictJsonStringEnumConverter<PipelineJobType>))]
public enum PipelineJobType
{
  [JsonStringEnumMemberName("import")]
  Import,

  [JsonStringEnumMemberName("enrichment")]
  Enrichment,

  [JsonStringEnumMemberName("rerun")]
  Rerun,
}

[JsonConverter(typeof(StrictJsonStringEnumConverter<RerunScope>))]
public enum RerunScope
{
  [JsonStringEnumMemberName("all")]
  All,

  [JsonStringEnumMemberName("failed")]
  Failed,

  [JsonStringEnumMemberName("pending")]
  Pending,
}

[JsonConverter(typeof(StrictJsonStringEnumConverter<JobState>))]
public enum JobState
{
  [JsonStringEnumMemberName("creating")]
  Creating,

  [JsonStringEnumMemberName("pending")]
  Pending,

  [JsonStringEnumMemberName("running")]
  Running,

  [JsonStringEnumMemberName("paused")]
  Paused,

  [JsonStringEnumMemberName("resuming")]
  Resuming,

  [JsonStringEnumMemberName("cancelling")]
  Cancelling,

  [JsonStringEnumMemberName("completed")]
  Completed,

  [JsonStringEnumMemberName("completed_with_errors")]
  CompletedWithErrors,

  [JsonStringEnumMemberName("failed")]
  Failed,

  [JsonStringEnumMemberName("cancelled")]
  Cancelled,
}

[JsonConverter(typeof(StrictJsonStringEnumConverter<SubtaskState>))]
public enum SubtaskState
{
  [JsonStringEnumMemberName("pending")]
  Pending,

  [JsonStringEnumMemberName("running")]
  Running,

  [JsonStringEnumMemberName("paused")]
  Paused,

  [JsonStringEnumMemberName("completed")]
  Completed,

  [JsonStringEnumMemberName("completed_with_errors")]
  CompletedWithErrors,

  [JsonStringEnumMemberName("failed")]
  Failed,

  [JsonStringEnumMemberName("cancelled")]
  Cancelled,

  [JsonStringEnumMemberName("skipped")]
  Skipped,
}

[JsonConverter(typeof(StrictJsonStringEnumConverter<ItemState>))]
public enum ItemState
{
  [JsonStringEnumMemberName("ready")]
  Ready,

  [JsonStringEnumMemberName("queued")]
  Queued,

  [JsonStringEnumMemberName("active")]
  Active,

  [JsonStringEnumMemberName("completed")]
  Completed,

  [JsonStringEnumMemberName("failed")]
  Failed,

  [JsonStringEnumMemberName("blocked")]
  Blocked,
}

[JsonConverter(typeof(StrictJsonStringEnumConverter<EventPriority>))]
public enum EventPriority
{
  [JsonStringEnumMemberName("CRITICAL")]
  Critical,

  [JsonStringEnumMemberName("HIGH")]
  High,

  [JsonStringEnumMemberName("NORMAL")]
  Normal,

  [JsonStringEnumMemberName("LOW")]
  Low,
}

[JsonConverter(typeof(StrictJsonStringEnumConverter<PipelineErrorCode>))]
public enum PipelineErrorCode
{
  [JsonStringEnumMemberName("VALIDATION_ERROR")]
  ValidationError,

  [JsonStringEnumMemberName("NOT_FOUND")]
  NotFound,

  [JsonStringEnumMemberName("INVALID_STATE_TRANSITION")]
  InvalidStateTransition,

  [JsonStringEnumMemberName("CONFLICT")]
  Conflict,

  [JsonStringEnumMemberName("SERVER_BUSY")]
  ServerBusy,

  [JsonStringEnumMemberName("RATE_LIMITED")]
  RateLimited,

  [JsonStringEnumMemberName("RESOURCE_PRESSURE")]
  ResourcePressure,

  [JsonStringEnumMemberName("INTERNAL_ERROR")]
  InternalError,
}

public sealed class StrictJsonStringEnumConverter<TEnum> : JsonConverter<TEnum> where TEnum : struct, Enum
{
  private static readonly IReadOnlyDictionary<string, TEnum> ValuesByWireName = BuildValuesByWireName();
  private static readonly IReadOnlyDictionary<TEnum, string> WireNamesByValue = ValuesByWireName.ToDictionary(pair => pair.Value, pair => pair.Key);

  public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
  {
    if (reader.TokenType != JsonTokenType.String)
    {
      throw new JsonException($"{typeof(TEnum).Name} must be encoded as a string.");
    }

    var wireName = reader.GetString();
    if (wireName is null || !ValuesByWireName.TryGetValue(wireName, out var value))
    {
      throw new JsonException($"Unknown {typeof(TEnum).Name} value '{wireName}'.");
    }

    return value;
  }

  public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
  {
    if (!WireNamesByValue.TryGetValue(value, out var wireName))
    {
      throw new JsonException($"Undefined {typeof(TEnum).Name} value '{value}'.");
    }

    writer.WriteStringValue(wireName);
  }

  private static IReadOnlyDictionary<string, TEnum> BuildValuesByWireName()
  {
    var values = new Dictionary<string, TEnum>(StringComparer.Ordinal);
    foreach (var value in Enum.GetValues<TEnum>())
    {
      var member = typeof(TEnum).GetMember(value.ToString()).First();
      var attribute = member.GetCustomAttribute<JsonStringEnumMemberNameAttribute>();
      values.Add(attribute?.Name ?? value.ToString(), value);
    }

    return values;
  }
}

public sealed record StageContract(
    StageId StageId,
    IReadOnlyList<FieldName> Requires,
    IReadOnlyList<FieldName> Produces,
    IReadOnlyList<FieldName> Optional,
    IReadOnlyList<FieldName> OptionalGates,
    PipelineExecutionClass ExecutionClass,
    ScopePolicy? ScopePolicy,
    string DisplayName,
    string Description,
    StageCategory Category,
    int EstimatedCostPerItem,
    bool Retryable,
    bool Idempotent,
    int DefaultPriority = 0);

public sealed class StageContractValidationException : Exception
{
  public StageContractValidationException(PipelineErrorCode code, string message)
      : base(message)
  {
    Code = code;
  }

  public PipelineErrorCode Code { get; }
}

public static class StageContractValidator
{
  public static void Validate(StageContract contract)
  {
    ArgumentNullException.ThrowIfNull(contract);
    RequireNonDefault(contract.StageId, nameof(contract.StageId));
    RequireNonBlank(contract.DisplayName, nameof(contract.DisplayName));
    RequireNonBlank(contract.Description, nameof(contract.Description));
    RequireNonNegative(contract.EstimatedCostPerItem, nameof(contract.EstimatedCostPerItem));
    RequireNonNegative(contract.DefaultPriority, nameof(contract.DefaultPriority));
    RequireIdempotent(contract.Idempotent);
    RequireDefinedEnum(contract.ExecutionClass, nameof(contract.ExecutionClass));
    RequireDefinedEnum(contract.Category, nameof(contract.Category));
    RequireUnique(contract.Requires, nameof(contract.Requires));
    RequireUnique(contract.Produces, nameof(contract.Produces));
    RequireUnique(contract.Optional, nameof(contract.Optional));
    RequireUnique(contract.OptionalGates, nameof(contract.OptionalGates));
    RequireDistinctFieldSections(contract);
    RequireScopePolicy(contract.ExecutionClass, contract.ScopePolicy);
  }

  private static void RequireNonDefault(StageId stageId, string name)
  {
    if (!StageId.IsValid(stageId.Value))
    {
      throw ValidationError($"{name} must be a valid stage ID.");
    }
  }

  private static void RequireNonBlank(string value, string name)
  {
    if (string.IsNullOrWhiteSpace(value))
    {
      throw ValidationError($"{name} must be non-empty.");
    }
  }

  private static void RequireNonNegative(int value, string name)
  {
    if (value < 0)
    {
      throw ValidationError($"{name} must be zero or greater.");
    }
  }

  private static void RequireIdempotent(bool idempotent)
  {
    if (!idempotent)
    {
      throw ValidationError("Stage contracts must be idempotent.");
    }
  }

  private static void RequireDefinedEnum<TEnum>(TEnum value, string name) where TEnum : struct, Enum
  {
    if (!Enum.IsDefined(value))
    {
      throw ValidationError($"{name} must be a defined {typeof(TEnum).Name} value.");
    }
  }

  private static void RequireUnique(IReadOnlyList<FieldName> fields, string name)
  {
    var duplicateField = fields
        .GroupBy(field => field.Value, StringComparer.Ordinal)
        .Where(group => group.Count() > 1)
        .Select(group => group.Key)
        .Order(StringComparer.Ordinal)
        .FirstOrDefault();
    if (duplicateField is not null)
    {
      throw ValidationError($"{name} must not contain duplicate field name '{duplicateField}'.");
    }

    foreach (var field in fields)
    {
      if (!FieldName.IsValid(field.Value))
      {
        throw ValidationError($"{name} contains invalid field name '{field.Value}'.");
      }
    }
  }

  private static void RequireDistinctFieldSections(StageContract contract)
  {
    var sectionsByField = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var (sectionName, fields) in new[]
    {
            (nameof(contract.Requires), contract.Requires),
            (nameof(contract.Produces), contract.Produces),
            (nameof(contract.Optional), contract.Optional),
            (nameof(contract.OptionalGates), contract.OptionalGates),
        })
    {
      foreach (var field in fields)
      {
        if (!sectionsByField.TryAdd(field.Value, sectionName))
        {
          throw ValidationError($"Field '{field.Value}' appears in both {sectionsByField[field.Value]} and {sectionName} for stage '{contract.StageId.Value}'.");
        }
      }
    }
  }

  private static void RequireScopePolicy(PipelineExecutionClass executionClass, ScopePolicy? scopePolicy)
  {
    if (scopePolicy is { } definedScopePolicy)
    {
      RequireDefinedEnum(definedScopePolicy, nameof(StageContract.ScopePolicy));
    }

    if (executionClass == PipelineExecutionClass.ConvergenceSweep && scopePolicy is null)
    {
      throw ValidationError("convergence-sweep stages must declare a scope policy.");
    }

    if (executionClass != PipelineExecutionClass.ConvergenceSweep && scopePolicy is not null)
    {
      throw ValidationError("Only convergence-sweep stages may declare a scope policy.");
    }
  }

  private static StageContractValidationException ValidationError(string message) => new(PipelineErrorCode.ValidationError, message);
}
