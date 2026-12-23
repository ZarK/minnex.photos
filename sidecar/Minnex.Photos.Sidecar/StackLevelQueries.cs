using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The stack a minnex item is in at a level of the stack slider, in the shape of the burst view
/// (<see cref="CopiesQueries.StackView"/>) with its level: the members in time order with their cover scores at that
/// level and face tallies, the cover and who chose it, and the minnex item's own main faces. Bursts are the burst view;
/// an item in no stack of a level above bursts keeps its burst. Frames the library does not show are left out of the
/// members, the count and the cover; the minnex item itself always stays.
/// </summary>
internal static class StackLevelQueries
{
  public static JsonObject View(SqliteConnection connection, string minnexItemId, StackLevel level)
  {
    ArgumentNullException.ThrowIfNull(connection);
    if (level == StackLevel.Photos)
    {
      return new JsonObject { ["state"] = "none", ["level"] = StackLevels.Name(level) };
    }

    if (level == StackLevel.Bursts || StackLevelStore.StackAt(connection, null, level, minnexItemId) is not { } stackId)
    {
      var burst = CopiesQueries.StackView(connection, minnexItemId);
      burst["level"] = StackLevels.Name(level);
      return burst;
    }

    var all = StackLevelStore.MembersAt(connection, null, level, stackId);
    var shown = ShownItems.Of(connection, all);
    var ids = all.Where(id => id == minnexItemId || shown.Contains(id)).ToArray();
    var rows = MemberRows(connection, ids, level);
    var faces = StoredItemReadings.FacesOf(connection, ids);
    var picks = ReadPickScores(connection, ids);
    var chosen = StackStore.CoverChoices(connection, ids);
    var frames = ids.Select(id => new StackFrame(
            id,
            null,
            picks.TryGetValue(id, out var pick) ? pick : PickScores.WithoutReadings,
            chosen.Contains(id),
            faces.TryGetValue(id, out var found) ? found : Array.Empty<StackFace>(),
            FacesKnown: faces.ContainsKey(id)))
        .ToArray();
    var userChoice = frames.Where(frame => frame.ChosenByUser).MaxBy(frame => frame.PickScore)?.MinnexItemId;
    frames = frames.Select(frame => frame.ChosenByUser && frame.MinnexItemId != userChoice ? frame with { ChosenByUser = false } : frame).ToArray();
    var choice = StackCovers.Choose(frames);
    var tallies = choice.Tallies.ToDictionary(tally => tally.MinnexItemId, StringComparer.Ordinal);

    // The cover is the one the grid shows: the highest stored cover score of the members shown.
    string? cover = null;
    var best = float.NegativeInfinity;
    foreach (var id in ids.Where(shown.Contains))
    {
      var score = rows.TryGetValue(id, out var row) ? row.Cover : 0f;
      if (score > best)
      {
        cover = id;
        best = score;
      }
    }

    var members = new JsonArray();
    for (var position = 0; position < ids.Length; position++)
    {
      var id = ids[position];
      var row = rows.GetValueOrDefault(id);
      var tally = tallies.GetValueOrDefault(id);
      var mains = faces.TryGetValue(id, out var memberFaces) ? StackCovers.MainFaces(new StackFrame(id, null, 0, false, memberFaces)) : Array.Empty<StackFace>();
      members.Add(new JsonObject
      {
        ["minnexItemId"] = id,
        ["ordinal"] = row.Ordinal,
        ["position"] = position,
        ["coverScore"] = row.Cover,
        ["capturedAt"] = row.CapturedAt,
        ["tally"] = new JsonObject
        {
          ["processed"] = faces.ContainsKey(id) && mains.All(face => face.State != ExpressionReadingState.NotProcessed),
          ["mainFaces"] = tally?.MainFaces ?? 0,
          ["readFaces"] = tally?.Read ?? 0,
          ["closedEyes"] = tally?.Closed ?? 0,
          ["smiling"] = tally?.Smiling ?? 0,
          ["atCamera"] = tally?.AtCamera ?? 0,
        },
      });
    }

    var own = faces.TryGetValue(minnexItemId, out var ownFaces) ? ownFaces : Array.Empty<StackFace>();
    var times = ids.Select(id => rows.GetValueOrDefault(id).CapturedAt).OfType<string>().ToArray();
    return new JsonObject
    {
      ["state"] = "stacked",
      ["level"] = StackLevels.Name(level),
      ["stackId"] = StackLevels.Text(level, stackId),
      ["coverMinnexItemId"] = cover,
      ["coverBy"] = cover == userChoice ? "user" : choice.ChosenBy == CoverChooser.Faces ? "faces" : "look",
      ["memberCount"] = ids.Length,
      ["deviceLabel"] = string.Empty,
      ["firstCapturedAt"] = times.FirstOrDefault() ?? string.Empty,
      ["lastCapturedAt"] = times.LastOrDefault() ?? string.Empty,
      ["position"] = Array.IndexOf(ids, minnexItemId),
      ["isCover"] = cover == minnexItemId,
      ["userChoice"] = userChoice,
      ["members"] = members,
      ["mainFaces"] = new JsonArray(StackCovers.MainFaces(new StackFrame(minnexItemId, null, 0, false, own))
          .Where(face => face.FaceId is not null)
          .Select(face => (JsonNode)face.FaceId!)
          .ToArray()),
    };
  }

  private readonly record struct MemberRow(long Ordinal, float Cover, string? CapturedAt);

  private static Dictionary<string, MemberRow> MemberRows(SqliteConnection connection, IReadOnlyCollection<string> ids, StackLevel level)
  {
    using var command = connection.CreateCommand();
    var cover = level switch
    {
      StackLevel.Moments => "l.moment_cover",
      StackLevel.LookAlikes => "l.look_alike_cover",
      _ => "l.scene_cover",
    };
    command.CommandText = $"""
        SELECT m.id, m.ordinal, {cover}, e.captured_at_local
        FROM minnex_items AS m
        LEFT JOIN stack_levels AS l ON l.minnex_item_id = m.id
        LEFT JOIN effective_values AS e ON e.minnex_item_id = m.id
        WHERE m.id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    var rows = new Dictionary<string, MemberRow>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows[reader.GetString(0)] = new MemberRow(reader.GetInt64(1), reader.IsDBNull(2) ? 0f : (float)reader.GetDouble(2), reader.IsDBNull(3) ? null : reader.GetString(3));
    }

    return rows;
  }

  private static Dictionary<string, double> ReadPickScores(SqliteConnection connection, IReadOnlyCollection<string> ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id, pick_score FROM pick_scores WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    var scores = new Dictionary<string, double>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      scores[reader.GetString(0)] = reader.GetDouble(1);
    }

    return scores;
  }
}
