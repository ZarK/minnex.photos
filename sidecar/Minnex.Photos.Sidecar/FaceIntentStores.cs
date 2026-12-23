using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Where the face intent keys live: a face's answer (<c>answer</c>), the persons it is not
/// (<c>rejection:&lt;person id&gt;</c>), a face the user drew (<c>drawn</c>), and two faces that
/// are not the same person (a <c>face_pair</c> key <c>apart</c>).
/// </summary>
internal static class FaceIntentStores
{
  /// <summary>
  /// <c>face_answers</c>: {answer: person | none | not_a_face | set_aside, personId, askAgain}. A face
  /// asked about again without an answer is {askAgain: true}.
  /// </summary>
  public static IntentRowStore Answer { get; } = new(
      "face_answers",
      new[] { ("face_id", (Func<IntentKey, string>)(key => key.TargetId)) },
      new IntentColumn[]
      {
        new("answer", "answer", IntentColumnKind.Text),
        new("person_id", "personId", IntentColumnKind.Text),
        new("ask_again", "askAgain", IntentColumnKind.Boolean),
      });

  /// <summary><c>face_person_rejections</c>: the face is not the person named after the colon.</summary>
  public static IntentRowStore Rejection { get; } = new(
      "face_person_rejections",
      new[] { ("face_id", (Func<IntentKey, string>)(key => key.TargetId)), ("person_id", key => key.FieldElement) },
      Array.Empty<IntentColumn>());

  /// <summary><c>face_pairs_apart</c>: one row per pair, the smaller face id first.</summary>
  public static IntentRowStore Apart { get; } = new(
      "face_pairs_apart",
      new[]
      {
        ("face_a_id", (Func<IntentKey, string>)(key => key.TargetId)),
        ("face_b_id", key => key.TargetId2 ?? throw new InvalidOperationException("A kept-apart key needs two faces.")),
      },
      Array.Empty<IntentColumn>());

  /// <summary>A face the user drew: a <c>faces</c> row with <c>detection_source = 'manual'</c>.</summary>
  public static IIntentValueStore DrawnFace { get; } = new DrawnFaceStore();

  /// <summary>The canonical value of a drawn face.</summary>
  public static JsonObject DrawnValue(string minnexItemId, string? revisionId, string? fileCopyId, FaceBox box)
  {
    var value = new JsonObject { ["minnexItemId"] = minnexItemId };
    if (revisionId is not null)
    {
      value["revisionId"] = revisionId;
    }

    if (fileCopyId is not null)
    {
      value["fileCopyId"] = fileCopyId;
    }

    value["box"] = new JsonArray(Round(box.CenterX), Round(box.CenterY), Round(box.Width), Round(box.Height));
    return value;
  }

  private static JsonNode Round(double value) => JsonValue.Create(Math.Round(value, 6, MidpointRounding.ToEven))!;

  /// <summary>
  /// A drawn face lives in <c>faces</c> with the box and nothing else. When a later detection finds
  /// a face on it, the detected face takes its id and the row stops being a drawn one; removing the
  /// drawn value then leaves the detected face.
  /// </summary>
  private sealed class DrawnFaceStore : IIntentValueStore
  {
    public string? Read(IntentSqlContext ctx, IntentKey key)
    {
      var command = ctx.Command("""
          SELECT minnex_item_id, revision_id, file_copy_id, box_x, box_y, box_w, box_h
          FROM faces WHERE id = $id AND detection_source = 'manual';
          """);
      command.Parameters.AddWithValue("$id", key.TargetId);
      using var reader = command.ExecuteReader();
      if (!reader.Read())
      {
        return null;
      }

      return IntentJson.Text(DrawnValue(
          reader.GetString(0),
          reader.IsDBNull(1) ? null : reader.GetString(1),
          reader.IsDBNull(2) ? null : reader.GetString(2),
          new FaceBox(reader.GetDouble(3), reader.GetDouble(4), reader.GetDouble(5), reader.GetDouble(6))));
    }

    public void Write(IntentWriteContext ctx, IntentKey key, string? value, string? setterChangeId, bool exists)
    {
      if (value is null)
      {
        var delete = ctx.Command("DELETE FROM faces WHERE id = $id AND detection_source = 'manual';");
        delete.Parameters.AddWithValue("$id", key.TargetId);
        delete.ExecuteNonQuery();
        return;
      }

      var node = JsonNode.Parse(value)!;
      var box = node["box"]!.AsArray().Select(entry => entry!.GetValue<double>()).ToArray();
      // A detected face that took the drawn face's id stays as it is.
      var upsert = ctx.Command("""
          INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, change_id, created_at, updated_at)
          VALUES ($id, $minnexItemId, $fileCopyId, $revisionId, 'manual', 'current', $x, $y, $w, $h, $changeId, $now, $now)
          ON CONFLICT (id) DO UPDATE SET
              minnex_item_id = excluded.minnex_item_id, file_copy_id = excluded.file_copy_id, revision_id = excluded.revision_id,
              box_x = excluded.box_x, box_y = excluded.box_y, box_w = excluded.box_w, box_h = excluded.box_h,
              change_id = excluded.change_id, updated_at = excluded.updated_at
          WHERE faces.detection_source = 'manual';
          """);
      upsert.Parameters.AddWithValue("$id", key.TargetId);
      upsert.Parameters.AddWithValue("$minnexItemId", node["minnexItemId"]!.GetValue<string>());
      upsert.Parameters.AddWithValue("$fileCopyId", (object?)node["fileCopyId"]?.GetValue<string>() ?? DBNull.Value);
      upsert.Parameters.AddWithValue("$revisionId", (object?)node["revisionId"]?.GetValue<string>() ?? DBNull.Value);
      upsert.Parameters.AddWithValue("$x", box[0]);
      upsert.Parameters.AddWithValue("$y", box[1]);
      upsert.Parameters.AddWithValue("$w", box[2]);
      upsert.Parameters.AddWithValue("$h", box[3]);
      upsert.Parameters.AddWithValue("$changeId", (object?)setterChangeId ?? DBNull.Value);
      upsert.Parameters.AddWithValue("$now", ctx.Now);
      upsert.ExecuteNonQuery();
    }

    public string? Canonical(JsonNode? value)
    {
      if (value is null)
      {
        return null;
      }

      var box = value["box"]!.AsArray().Select(entry => entry!.GetValue<double>()).ToArray();
      return IntentJson.Text(DrawnValue(
          value["minnexItemId"]!.GetValue<string>(),
          value["revisionId"]?.GetValue<string>(),
          value["fileCopyId"]?.GetValue<string>(),
          new FaceBox(box[0], box[1], box[2], box[3])));
    }
  }
}
