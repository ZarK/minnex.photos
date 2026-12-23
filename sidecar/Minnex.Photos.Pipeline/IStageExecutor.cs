namespace Minnex.Photos.Pipeline;

using System.Text.Json;

/// <summary>Every stage implementation the pipeline engine can run.</summary>
public interface IPipelineStageExecutor
{
  StageId StageId { get; }
}

/// <summary>
/// Test and on-demand contract for one item. In the pipeline the engine runs it one item per
/// batch and persists its result. It must not write library data.
/// </summary>
public interface IStageExecutor : IPipelineStageExecutor
{
  StageExecutionResult Execute(StageExecutionContext context);
}

public sealed record StageExecutionContext(
    string ItemId,
    string SubtaskId,
    string JobId,
    string? FilePath,
    string? MinnexItemId,
    JsonElement JobParams,
    CancellationToken CancellationToken = default);

public sealed record StageExecutionResult(
    bool Success,
    IReadOnlyDictionary<string, string>? OutputFields = null,
    string? ErrorMessage = null,
    string? ErrorStack = null,
    string? BlockedReason = null,
    IReadOnlyList<StageExecutionWarning>? Warnings = null,
    StageProviderRateLimit? ProviderRateLimit = null,
    string? MinnexItemId = null);

/// <summary>
/// A warning of a stage run. The message must be stable text without paths or item data, so the engine can
/// aggregate warnings by type and message. Paths, offsets and other evidence go into <paramref name="Details"/>.
/// </summary>
/// <param name="Priority">The priority of the warning. A generator warning of high or critical priority
/// means part of the requested work could not be done, and the generator's subtask ends with errors.</param>
public sealed record StageExecutionWarning(string WarningType, string Message, object? Details = null, EventPriority Priority = EventPriority.Normal);

public sealed record StageProviderRateLimit(StageId ProviderId, TimeSpan? RetryAfter = null);
