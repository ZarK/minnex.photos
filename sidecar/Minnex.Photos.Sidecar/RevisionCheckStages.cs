using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// A pending revision becomes active only after both its byte checks (Fingerprint) and its picture
/// checks (Generate Thumbnails). When an import leaves either stage out, the job still runs it,
/// together with the stages it needs, for pending revisions only: such a stage takes an item only
/// while the item's revision is pending, and new files pass it by.
/// </summary>
internal static class RevisionCheckStages
{
  /// <summary>The job parameter that names the stages a job runs for pending revisions only.</summary>
  public const string JobParameter = "revisionCheckStages";

  private static readonly StageId[] CheckingStageIds =
  {
    PipelineReferenceStages.FingerprintStageId,
    PipelineReferenceStages.GenerateThumbnailsStageId,
  };

  /// <summary>
  /// The stages an import or rerun with Discovery adds so both checks run: the checking stages it
  /// leaves out, and the registered stages that produce what they require. Empty when the job
  /// has both, has no Discovery, or a checking stage cannot run here.
  /// </summary>
  public static IReadOnlyList<StageId> Missing(
      PipelineJobType jobType,
      IReadOnlyList<StageId> enabledStageIds,
      IStageRegistry registry,
      IStageAvailabilityProvider? availability)
  {
    if (jobType is not (PipelineJobType.Import or PipelineJobType.Rerun)
        || !enabledStageIds.Any(stageId => stageId.Value == PipelineReferenceStages.DiscoveryStageId.Value))
    {
      return Array.Empty<StageId>();
    }

    var included = enabledStageIds.Select(stageId => stageId.Value).ToHashSet(StringComparer.Ordinal);
    var queue = new Queue<StageContract>();
    var added = new List<StageId>();
    foreach (var stageId in CheckingStageIds)
    {
      if (included.Contains(stageId.Value))
      {
        continue;
      }

      if (registry.FindStage(stageId) is not { } stage || !IsAvailable(availability, stageId))
      {
        return Array.Empty<StageId>();
      }

      included.Add(stageId.Value);
      added.Add(stageId);
      queue.Enqueue(stage);
    }

    var rootFields = registry.ListRootInputFields().Select(field => field.Value).ToHashSet(StringComparer.Ordinal);
    var stages = registry.ListStages();
    while (queue.Count > 0)
    {
      var stage = queue.Dequeue();
      foreach (var field in stage.Requires)
      {
        if (rootFields.Contains(field.Value)
            || stages.Any(candidate => included.Contains(candidate.StageId.Value) && candidate.Produces.Contains(field)))
        {
          continue;
        }

        var producer = stages.FirstOrDefault(candidate => candidate.Produces.Contains(field));
        if (producer is null || !IsAvailable(availability, producer.StageId))
        {
          return Array.Empty<StageId>();
        }

        included.Add(producer.StageId.Value);
        added.Add(producer.StageId);
        queue.Enqueue(producer);
      }
    }

    return added;
  }

  /// <summary>The job parameters with <see cref="JobParameter"/> naming <paramref name="stageIds"/>, or without it when there are none.</summary>
  public static string WithCheckStages(string jobParamsJson, IReadOnlyList<StageId> stageIds)
  {
    var node = JsonNode.Parse(jobParamsJson) as JsonObject;
    if (node is null)
    {
      return jobParamsJson;
    }

    if (stageIds.Count == 0)
    {
      return node.Remove(JobParameter) ? node.ToJsonString() : jobParamsJson;
    }

    node[JobParameter] = new JsonArray(stageIds.Select(stageId => (JsonNode?)stageId.Value).ToArray());
    return node.ToJsonString();
  }

  /// <summary>The stages a job runs for pending revisions only, from its parameters.</summary>
  public static IReadOnlySet<string> Of(JsonElement jobParams)
  {
    var stageIds = new HashSet<string>(StringComparer.Ordinal);
    if (jobParams.ValueKind == JsonValueKind.Object
        && jobParams.TryGetProperty(JobParameter, out var list)
        && list.ValueKind == JsonValueKind.Array)
    {
      foreach (var entry in list.EnumerateArray())
      {
        if (entry.ValueKind == JsonValueKind.String && entry.GetString() is { } stageId)
        {
          stageIds.Add(stageId);
        }
      }
    }

    return stageIds;
  }

  private static bool IsAvailable(IStageAvailabilityProvider? availability, StageId stageId) =>
      availability is null || availability.GetAvailability(stageId).Available;
}
