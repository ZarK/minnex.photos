using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The order a job asks for between stages its contracts do not order (<see cref="PipelineStageOrder"/>), kept in its
/// parameters as pairs of stage ids, so the job and a rerun of it resolve the same graph.
/// </summary>
internal static class PipelineJobStageOrder
{
  /// <summary>The job parameter: <c>[[before, after], ...]</c>.</summary>
  public const string JobParameter = "stageOrder";

  /// <summary>The parameters with <see cref="JobParameter"/> naming <paramref name="order"/>, or without it when there is none.</summary>
  public static JsonObject With(JsonObject parameters, IReadOnlyCollection<PipelineStageOrder> order)
  {
    if (order.Count == 0)
    {
      parameters.Remove(JobParameter);
      return parameters;
    }

    parameters[JobParameter] = new JsonArray(order.Select(pair => (JsonNode?)new JsonArray(pair.Before.Value, pair.After.Value)).ToArray());
    return parameters;
  }

  /// <summary>The order a job's parameters ask for; empty when they ask for none.</summary>
  public static IReadOnlyList<PipelineStageOrder> Of(JsonElement? jobParams)
  {
    if (jobParams is not { ValueKind: JsonValueKind.Object } parameters
        || !parameters.TryGetProperty(JobParameter, out var pairs)
        || pairs.ValueKind != JsonValueKind.Array)
    {
      return Array.Empty<PipelineStageOrder>();
    }

    var order = new List<PipelineStageOrder>();
    foreach (var pair in pairs.EnumerateArray())
    {
      if (pair.ValueKind == JsonValueKind.Array
          && pair.GetArrayLength() == 2
          && pair[0].ValueKind == JsonValueKind.String && pair[0].GetString() is { } before && StageId.IsValid(before)
          && pair[1].ValueKind == JsonValueKind.String && pair[1].GetString() is { } after && StageId.IsValid(after))
      {
        order.Add(new PipelineStageOrder(new StageId(before), new StageId(after)));
      }
    }

    return order;
  }
}
