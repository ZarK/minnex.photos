using System.Text.Json;
using Minnex.Photos.Pipeline;

internal static class PipelineDomainContractTests
{
  public static void Run()
  {
    ValidatesStageIdsAndFieldNames();
    SerializesEnumsToAm2WireStrings();
    ValidatesStageContracts();
    ValidatesCorrelationIds();
  }

  private static void ValidatesStageIdsAndFieldNames()
  {
    Require(StageId.IsValid("library_intake"), "library_intake should be a valid stage ID.");
    Require(FieldName.IsValid("raw_metadata_record"), "raw_metadata_record should be a valid field name.");
    RequireThrows<ArgumentException>(() => new StageId("Echo-Test"), "Stage IDs should reject uppercase and hyphenated values.");
    RequireThrows<ArgumentException>(() => new StageId("library_intake\n"), "Stage IDs should reject trailing newlines.");
    RequireThrows<ArgumentException>(() => new FieldName("thumbnail.path"), "Field names should reject dotted values.");
    RequireThrows<ArgumentException>(() => new FieldName("raw_metadata_record\n"), "Field names should reject trailing newlines.");
    RequireThrows<ArgumentException>(() => new StageId("1_discovery"), "Stage IDs should start with a letter.");
  }

  private static void SerializesEnumsToAm2WireStrings()
  {
    RequireEnumWireString(PipelineExecutionClass.StreamingItemWorker, "streaming-item-worker");
    RequireEnumWireString(PipelineExecutionClass.ConvergenceSweep, "convergence-sweep");
    RequireEnumWireString(PipelineExecutionClass.ProviderBound, "provider-bound");
    RequireEnumWireString(PipelineExecutionClass.ModelBoundBatch, "model-bound-batch");
    RequireEnumWireString(ScopePolicy.ImportScope, "import-scope");
    RequireEnumWireString(ScopePolicy.LibraryWide, "library-wide");
    RequireEnumWireString(ScopePolicy.SelectedPlusNeighbors, "selected-plus-neighbors");
    RequireEnumWireString(StageCategory.Core, "core");
    RequireEnumWireString(StageCategory.LocalEnrichment, "local-enrichment");
    RequireEnumWireString(StageCategory.ExternalEnrichment, "external-enrichment");
    RequireEnumWireString(StageCategory.Ai, "ai");
    RequireEnumWireString(PipelineJobType.Import, "import");
    RequireEnumWireString(PipelineJobType.Enrichment, "enrichment");
    RequireEnumWireString(PipelineJobType.Rerun, "rerun");
    RequireEnumWireString(RerunScope.All, "all");
    RequireEnumWireString(RerunScope.Failed, "failed");
    RequireEnumWireString(RerunScope.Pending, "pending");
    RequireEnumWireString(JobState.Creating, "creating");
    RequireEnumWireString(JobState.Pending, "pending");
    RequireEnumWireString(JobState.Running, "running");
    RequireEnumWireString(JobState.Paused, "paused");
    RequireEnumWireString(JobState.Resuming, "resuming");
    RequireEnumWireString(JobState.Cancelling, "cancelling");
    RequireEnumWireString(JobState.Completed, "completed");
    RequireEnumWireString(JobState.CompletedWithErrors, "completed_with_errors");
    RequireEnumWireString(JobState.Failed, "failed");
    RequireEnumWireString(JobState.Cancelled, "cancelled");
    RequireEnumWireString(SubtaskState.Pending, "pending");
    RequireEnumWireString(SubtaskState.Running, "running");
    RequireEnumWireString(SubtaskState.Paused, "paused");
    RequireEnumWireString(SubtaskState.Completed, "completed");
    RequireEnumWireString(SubtaskState.CompletedWithErrors, "completed_with_errors");
    RequireEnumWireString(SubtaskState.Failed, "failed");
    RequireEnumWireString(SubtaskState.Cancelled, "cancelled");
    RequireEnumWireString(SubtaskState.Skipped, "skipped");
    RequireEnumWireString(ItemState.Ready, "ready");
    RequireEnumWireString(ItemState.Queued, "queued");
    RequireEnumWireString(ItemState.Active, "active");
    RequireEnumWireString(ItemState.Completed, "completed");
    RequireEnumWireString(ItemState.Failed, "failed");
    RequireEnumWireString(ItemState.Blocked, "blocked");
    RequireEnumWireString(EventPriority.Critical, "CRITICAL");
    RequireEnumWireString(EventPriority.High, "HIGH");
    RequireEnumWireString(EventPriority.Normal, "NORMAL");
    RequireEnumWireString(EventPriority.Low, "LOW");
    RequireEnumWireString(PipelineErrorCode.ValidationError, "VALIDATION_ERROR");
    RequireEnumWireString(PipelineErrorCode.NotFound, "NOT_FOUND");
    RequireEnumWireString(PipelineErrorCode.InvalidStateTransition, "INVALID_STATE_TRANSITION");
    RequireEnumWireString(PipelineErrorCode.Conflict, "CONFLICT");
    RequireEnumWireString(PipelineErrorCode.ServerBusy, "SERVER_BUSY");
    RequireEnumWireString(PipelineErrorCode.RateLimited, "RATE_LIMITED");
    RequireEnumWireString(PipelineErrorCode.ResourcePressure, "RESOURCE_PRESSURE");
    RequireEnumWireString(PipelineErrorCode.InternalError, "INTERNAL_ERROR");
    RequireThrows<JsonException>(() => JsonSerializer.Deserialize<PipelineExecutionClass>("0"), "Execution classes should reject numeric JSON values.");
    RequireThrows<JsonException>(() => JsonSerializer.Serialize((PipelineExecutionClass)999), "Execution classes should reject undefined enum values.");
  }

  private static void ValidatesStageContracts()
  {
    StageContractValidator.Validate(new StageContract(
        new StageId("library_intake"),
        Array.Empty<FieldName>(),
        new[] { new FieldName("library_item") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.StreamingItemWorker,
        null,
        "Library Intake",
        "Test-only stage used by pipeline contracts.",
        StageCategory.Core,
        100,
        Retryable: true,
        Idempotent: true));

    StageContractValidator.Validate(new StageContract(
        new StageId("duplicate_detection"),
        new[] { new FieldName("content_hash") },
        new[] { new FieldName("duplicate_group_id") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.ConvergenceSweep,
        ScopePolicy.LibraryWide,
        "Duplicate Detection",
        "Groups files that are duplicate candidates.",
        StageCategory.LocalEnrichment,
        20,
        Retryable: true,
        Idempotent: true));

    RequireThrows<StageContractValidationException>(() => StageContractValidator.Validate(new StageContract(
        new StageId("bad_scope"),
        Array.Empty<FieldName>(),
        new[] { new FieldName("library_item") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.StreamingItemWorker,
        ScopePolicy.ImportScope,
        "Bad Scope",
        "Invalid non-convergence scope.",
        StageCategory.Core,
        1,
        Retryable: true,
        Idempotent: true)), "Non-convergence stages should reject scope policies.");

    RequireThrows<StageContractValidationException>(() => StageContractValidator.Validate(new StageContract(
        new StageId("missing_scope"),
        Array.Empty<FieldName>(),
        new[] { new FieldName("duplicate_group_id") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.ConvergenceSweep,
        null,
        "Missing Scope",
        "Invalid convergence scope.",
        StageCategory.LocalEnrichment,
        1,
        Retryable: true,
        Idempotent: true)), "Convergence stages should require scope policies.");

    RequireThrows<StageContractValidationException>(() => StageContractValidator.Validate(new StageContract(
        new StageId("invalid_execution_class"),
        Array.Empty<FieldName>(),
        new[] { new FieldName("library_item") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        (PipelineExecutionClass)999,
        null,
        "Invalid Execution Class",
        "Invalid undefined execution class.",
        StageCategory.Core,
        1,
        Retryable: true,
        Idempotent: true)), "Stage contracts should reject undefined execution classes.");

    RequireThrows<StageContractValidationException>(() => StageContractValidator.Validate(new StageContract(
        new StageId("invalid_scope_policy"),
        Array.Empty<FieldName>(),
        new[] { new FieldName("duplicate_group_id") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.ConvergenceSweep,
        (ScopePolicy)999,
        "Invalid Scope Policy",
        "Invalid undefined convergence scope policy.",
        StageCategory.LocalEnrichment,
        1,
        Retryable: true,
        Idempotent: true)), "Stage contracts should reject undefined scope policies.");

    RequireThrows<StageContractValidationException>(() => StageContractValidator.Validate(new StageContract(
        new StageId("invalid_stage_category"),
        Array.Empty<FieldName>(),
        new[] { new FieldName("library_item") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.StreamingItemWorker,
        null,
        "Invalid Stage Category",
        "Invalid undefined stage category.",
        (StageCategory)999,
        1,
        Retryable: true,
        Idempotent: true)), "Stage contracts should reject undefined stage categories.");

    RequireThrows<StageContractValidationException>(() => StageContractValidator.Validate(new StageContract(
        new StageId("not_idempotent"),
        Array.Empty<FieldName>(),
        new[] { new FieldName("unstable_output") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.StreamingItemWorker,
        null,
        "Not Idempotent",
        "Invalid idempotency.",
        StageCategory.Core,
        1,
        Retryable: true,
        Idempotent: false)), "Stage contracts should require idempotency.");

    RequireThrows<StageContractValidationException>(() => StageContractValidator.Validate(new StageContract(
        new StageId("duplicate_fields"),
        Array.Empty<FieldName>(),
        new[] { new FieldName("library_item"), new FieldName("library_item") },
        Array.Empty<FieldName>(),
        Array.Empty<FieldName>(),
        PipelineExecutionClass.StreamingItemWorker,
        null,
        "Duplicate Fields",
        "Invalid duplicate output fields.",
        StageCategory.Core,
        1,
        Retryable: true,
        Idempotent: true)), "Stage contracts should reject duplicate field names.");
  }

  private static void ValidatesCorrelationIds()
  {
    var correlation = new CorrelationIds(new CorrelationId("trace-abc-123"), new CorrelationId("span:stage.echo"));
    Require(correlation.TraceId.Value == "trace-abc-123", "Trace ID should preserve the supplied token.");
    Require(correlation.SpanId.Value == "span:stage.echo", "Span ID should preserve the supplied token.");
    RequireThrows<ArgumentException>(() => new CorrelationId(" "), "Correlation IDs should reject blanks.");
    RequireThrows<ArgumentException>(() => new CorrelationId("trace with spaces"), "Correlation IDs should reject whitespace.");
    RequireThrows<ArgumentException>(() => new CorrelationId("trace\n"), "Correlation IDs should reject trailing newlines.");
  }

  private static void RequireEnumWireString<TEnum>(TEnum value, string wireName) where TEnum : struct, Enum
  {
    var json = $"\"{wireName}\"";
    Require(JsonSerializer.Serialize(value) == json, $"{typeof(TEnum).Name}.{value} should serialize to {wireName}.");
    Require(JsonSerializer.Deserialize<TEnum>(json).Equals(value), $"{typeof(TEnum).Name}.{value} should deserialize from {wireName}.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private static void RequireThrows<TException>(Action action, string message) where TException : Exception
  {
    try
    {
      action();
    }
    catch (TException)
    {
      return;
    }

    throw new InvalidOperationException(message);
  }
}
