using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The library's step order (library setting <see cref="IntentSettings.StageOrder"/>): stage ids in the order the user
/// wants the steps that can run at the same time, one column of the pipeline, to go. Every new job that brings no
/// order of its own takes it as its peer priority overrides when it is created (<see cref="PipelineJobCreationService"/>),
/// so a running job keeps the order it started with. An empty order leaves every step its standard priority.
/// </summary>
internal static class LibraryStepOrder
{
  /// <summary>The most stage ids an order holds.</summary>
  private const int MostStages = 200;

  /// <summary>The most steps the history names of an order; it counts the rest.</summary>
  private const int NamedInHistory = 3;

  /// <summary>The stages of the engine an order may name, by id; an order names no other.</summary>
  private static readonly Dictionary<string, StageContract> EngineStages = PipelineReferenceStages.CreateProductionRegistry().ListStages()
      .ToDictionary(stage => stage.StageId.Value, StringComparer.Ordinal);

  /// <summary>
  /// The setting's value check: a list of stage ids, each once, in the order given. Ids of no stage of the engine are
  /// left out, so an order saved by another build keeps the stages this one knows.
  /// </summary>
  public static JsonNode Check(JsonElement value, string field)
  {
    if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MostStages)
    {
      throw new IntentValidationException(field, $"value must be a list of at most {MostStages} step ids.");
    }

    var order = new List<string>();
    foreach (var item in value.EnumerateArray())
    {
      var stageId = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
      if (!StageId.IsValid(stageId))
      {
        throw new IntentValidationException(field, "value must be a list of step ids, such as embed_image.");
      }

      if (EngineStages.ContainsKey(stageId!) && !order.Contains(stageId!, StringComparer.Ordinal))
      {
        order.Add(stageId!);
      }
    }

    return new JsonArray(order.Select(stageId => (JsonNode?)JsonValue.Create(stageId)).ToArray());
  }

  /// <summary>
  /// A stored order as the history shows it: its steps by name, first to last, the first few named and the rest
  /// counted ("Detect Sensitivity, Embed Images, Read Text and 4 more"), or "standard" when the library has no order of its own.
  /// </summary>
  public static string Describe(JsonNode? value)
  {
    var names = value is JsonArray order
        ? order.Select(item => item is JsonValue entry && entry.TryGetValue<string>(out var stageId) && EngineStages.TryGetValue(stageId, out var stage) ? stage.DisplayName : null)
            .OfType<string>()
            .ToList()
        : new List<string>();
    return names.Count switch
    {
      0 => "standard",
      <= NamedInHistory => string.Join(", ", names),
      _ => $"{string.Join(", ", names.Take(NamedInHistory))} and {names.Count - NamedInHistory} more",
    };
  }

  /// <summary>
  /// The library's stored order; empty when it has none. The stored value is read leniently, since another build or
  /// another host may have written it: an entry that is no step id is left out, and a value that is no list counts as
  /// no order (the engine reports it on its error output), so a bad setting never stops a job from being made.
  /// </summary>
  public static IReadOnlyList<StageId> Read(string databasePath)
  {
    string? stored;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT value FROM library_settings WHERE key = $key;";
      command.Parameters.AddWithValue("$key", IntentSettings.StageOrder);
      stored = command.ExecuteScalar() as string;
    }

    if (stored is null)
    {
      return Array.Empty<StageId>();
    }

    // The table holds only text SQLite took for JSON, which on some SQLite versions includes JSON5 that the reader
    // here refuses.
    JsonNode? value;
    try
    {
      value = JsonNode.Parse(stored);
    }
    catch (JsonException ex)
    {
      Console.Error.WriteLine($"The library's step order could not be read, so new jobs keep the standard order: {ex.Message}");
      return Array.Empty<StageId>();
    }

    if (value is not JsonArray order)
    {
      if (value is not null)
      {
        Console.Error.WriteLine("The library's step order is not a list of step ids, so new jobs keep the standard order.");
      }

      return Array.Empty<StageId>();
    }

    return order
        .Select(item => item is JsonValue entry && entry.TryGetValue<string>(out var stageId) ? stageId : null)
        .Where(StageId.IsValid)
        .Select(stageId => new StageId(stageId!))
        .ToArray();
  }

  /// <summary>
  /// The priority of every stage of <paramref name="registry"/> in <paramref name="order"/>; empty for an empty order.
  /// The stages the order names keep its order; a stage it does not name (one the registry has that it does not
  /// know, say a stage added since it was saved) is slotted in by its standard priority, before the first named stage
  /// whose standard priority is higher. The priorities are the stages' standard priorities, lowest first, given out
  /// in that order and raised where needed so that each is higher than the one before: an order sets which step
  /// goes first and keeps the scale of the standard priorities, which the model lane and the CPU permits compare
  /// between jobs.
  /// </summary>
  public static IReadOnlyDictionary<StageId, int> Priorities(IReadOnlyList<StageId> order, IStageRegistry registry)
  {
    ArgumentNullException.ThrowIfNull(order);
    ArgumentNullException.ThrowIfNull(registry);
    var stages = registry.ListStages().ToDictionary(stage => stage.StageId);
    var named = order.Where(stages.ContainsKey).Distinct().ToList();
    if (named.Count == 0)
    {
      return new Dictionary<StageId, int>();
    }

    var unnamed = new Queue<StageContract>(stages.Values
        .Where(stage => !named.Contains(stage.StageId))
        .OrderBy(stage => stage.DefaultPriority)
        .ThenBy(stage => stage.StageId.Value, StringComparer.Ordinal));
    var merged = new List<StageId>(stages.Count);
    var next = 0;
    while (next < named.Count || unnamed.Count > 0)
    {
      merged.Add(unnamed.Count > 0 && (next == named.Count || unnamed.Peek().DefaultPriority < stages[named[next]].DefaultPriority)
          ? unnamed.Dequeue().StageId
          : named[next++]);
    }

    var standard = stages.Values.Select(stage => stage.DefaultPriority).Order().ToArray();
    var priorities = new Dictionary<StageId, int>(merged.Count);
    var previous = -1;
    for (var index = 0; index < merged.Count; index++)
    {
      previous = Math.Max(standard[index], previous + 1);
      priorities[merged[index]] = previous;
    }

    return priorities;
  }
}
