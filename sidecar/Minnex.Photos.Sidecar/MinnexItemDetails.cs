// minnexItems.get with include=...: the library identity's values, provenance, file copies and
// history, the user's intent with the change that set each value, and every part a feature
// registers (IMinnexItemDetailPart), such as ai, faces, weather or similar. A registered part with
// the name of a built-in include takes its place.

using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

internal static class MinnexItemDetails
{
  /// <summary>The includes the library identity answers itself.</summary>
  public static IReadOnlyList<string> BuiltInIncludes { get; } = new[] { "values", "fileCopies", "provenance", "history", "intent" };

  /// <summary>How many history entries the detail read carries; the history route pages through the rest.</summary>
  public const int HistoryEntries = 50;

  /// <summary>The detail parts registered in the application, by include name.</summary>
  public static IReadOnlyDictionary<string, IMinnexItemDetailPart> Parts(IServiceProvider services) =>
      services.GetServices<IMinnexItemDetailPart>()
          .GroupBy(part => part.Include, StringComparer.Ordinal)
          .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);

  /// <summary>Every include a request may name.</summary>
  public static IReadOnlyList<string> KnownIncludes(IReadOnlyDictionary<string, IMinnexItemDetailPart> parts) =>
      BuiltInIncludes.Concat(parts.Keys).Distinct(StringComparer.Ordinal).ToArray();

  /// <summary>
  /// Adds the requested registered parts to the minnex item's JSON, each written by its feature with
  /// one read connection, and the intent service's parts (history and intent) when the service runs.
  /// </summary>
  public static void AddParts(
      JsonObject minnexItem,
      IReadOnlySet<string> include,
      IReadOnlyDictionary<string, IMinnexItemDetailPart> parts,
      IntentService? intent,
      string databasePath,
      string minnexItemId,
      CancellationToken cancellationToken)
  {
    if (intent is not null)
    {
      if (include.Contains("history") && !parts.ContainsKey("history"))
      {
        var page = intent.MinnexItemHistory(minnexItemId, 0, HistoryEntries);
        minnexItem["history"] = new JsonArray(page.Entries.Select(entry => (JsonNode?)new JsonObject
        {
          ["kind"] = entry.Kind,
          ["id"] = entry.Id,
          ["at"] = entry.At,
          ["text"] = entry.Text,
          ["action"] = entry.Action,
          ["actor"] = entry.Actor,
          ["changeSetId"] = entry.ChangeSetId,
          ["field"] = entry.Field,
          ["before"] = entry.Before?.DeepClone(),
          ["after"] = entry.After?.DeepClone(),
          ["canPutBack"] = entry.CanPutBack,
          ["reverted"] = entry.Reverted,
        }).ToArray());
        minnexItem["historyTotal"] = page.Total;
      }

      if (include.Contains("intent") && !parts.ContainsKey("intent"))
      {
        minnexItem["intent"] = intent.MinnexItemIntent(minnexItemId);
      }
    }

    var requested = parts.Where(pair => include.Contains(pair.Key)).Select(pair => pair.Value).ToArray();
    if (requested.Length == 0)
    {
      return;
    }

    using var connection = PipelineSqlite.OpenRead(databasePath);
    foreach (var part in requested)
    {
      var buffer = new ArrayBufferWriter<byte>();
      using (var writer = new Utf8JsonWriter(buffer))
      {
        part.Write(writer, connection, minnexItemId, cancellationToken);
      }

      minnexItem[part.Include] = buffer.WrittenCount == 0 ? null : JsonNode.Parse(buffer.WrittenSpan);
    }
  }
}
