using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>A stub of <c>food.recognize</c>: every meal gets the result of a job fixture of the Node contract.</summary>
internal sealed class FixtureMealReader(string fixture) : IMealReader
{
  public Task<MealRead> ReadAsync(IReadOnlyList<byte[]> jpegs, DateTimeOffset takenAt, string batchKey, CancellationToken cancellationToken)
  {
    var job = JsonNode.Parse(File.ReadAllText(fixture))!["job"]!;
    var models = job["record"]?["models"] as JsonArray;
    var reader = models?.Count > 1 ? models[1] : models?.FirstOrDefault();
    return Task.FromResult(MealRead.Of(MealReading.Of(job["result"]!.AsObject(), reader?["fingerprint"]?.GetValue<string>() ?? reader?["sha256"]?.GetValue<string>())));
  }
}
