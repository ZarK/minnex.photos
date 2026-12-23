using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A face of a minnex item as a new detection sees it: its id, box and the revision it was found or drawn on.</summary>
/// <remarks>The kind is <c>person</c> or <c>animal</c>; an animal face has its species.</remarks>
internal sealed record StoredFace(long Ordinal, string Id, string MinnexItemId, string DetectionSource, string State, FaceBox Box, string? RevisionId, string Kind = FaceSchema.KindPerson, string? Species = null);

/// <summary>
/// Reads and writes the face rows the face stages share: the faces of a minnex item and its
/// aliases, the intent that keeps a face that detection no longer finds, and the removal of a face
/// with everything derived from it. Statements run on the caller's command, inside its transaction.
/// </summary>
internal static class FaceRecords
{
  /// <summary>The embedding size of the recognizer, in bytes of int8.</summary>
  public const int EmbeddingBytes = FaceEmbedder.Dimensions;

  /// <summary>
  /// The faces of one kind (<c>person</c> or <c>animal</c>) of a minnex item, including faces still recorded under a
  /// minnex item that was merged into it, detected and drawn, current and lost, in face order.
  /// </summary>
  public static IReadOnlyList<StoredFace> FacesOf(SqliteConnection connection, string minnexItemId, SqliteTransaction? transaction = null, string kind = FaceSchema.KindPerson)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT ordinal, id, minnex_item_id, detection_source, state, box_x, box_y, box_w, box_h, revision_id, kind, species
        FROM faces
        WHERE (minnex_item_id = $id OR minnex_item_id IN (SELECT alias_id FROM minnex_item_aliases WHERE minnex_item_id = $id))
          AND kind = $kind
        ORDER BY ordinal;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    command.Parameters.AddWithValue("$kind", kind);
    var faces = new List<StoredFace>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      faces.Add(new StoredFace(
          reader.GetInt64(0),
          reader.GetString(1),
          reader.GetString(2),
          reader.GetString(3),
          reader.GetString(4),
          new FaceBox(reader.GetDouble(5), reader.GetDouble(6), reader.GetDouble(7), reader.GetDouble(8)),
          reader.IsDBNull(9) ? null : reader.GetString(9),
          reader.GetString(10),
          reader.IsDBNull(11) ? null : reader.GetString(11)));
    }

    return faces;
  }

  /// <summary>The faces among these that user intent names (<see cref="HasIntent"/>), in one read.</summary>
  public static HashSet<string> WithIntent(SqliteConnection connection, IEnumerable<string> faceIds, SqliteTransaction? transaction = null)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        WITH ids(id) AS (SELECT value FROM json_each($ids))
        SELECT id FROM ids
        WHERE EXISTS (SELECT 1 FROM face_answers WHERE face_id = ids.id)
           OR EXISTS (SELECT 1 FROM face_person_rejections WHERE face_id = ids.id)
           OR EXISTS (SELECT 1 FROM face_pairs_apart WHERE face_a_id = ids.id)
           OR EXISTS (SELECT 1 FROM face_pairs_apart WHERE face_b_id = ids.id)
           OR EXISTS (SELECT 1 FROM persons WHERE portrait_face_id = ids.id);
        """;
    command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(faceIds.Distinct(StringComparer.Ordinal).ToArray()));
    var named = new HashSet<string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      named.Add(reader.GetString(0));
    }

    return named;
  }

  /// <summary>
  /// True when user intent names the face: an answer, a person it is not, a face it is kept apart
  /// from, or a person's portrait. Such a face stays when detection no longer finds it.
  /// </summary>
  public static bool HasIntent(SqliteCommand command, string faceId)
  {
    command.Parameters.Clear();
    command.CommandText = """
        SELECT EXISTS (SELECT 1 FROM face_answers WHERE face_id = $id)
            OR EXISTS (SELECT 1 FROM face_person_rejections WHERE face_id = $id)
            OR EXISTS (SELECT 1 FROM face_pairs_apart WHERE face_a_id = $id)
            OR EXISTS (SELECT 1 FROM face_pairs_apart WHERE face_b_id = $id)
            OR EXISTS (SELECT 1 FROM persons WHERE portrait_face_id = $id);
        """;
    command.Parameters.AddWithValue("$id", faceId);
    var result = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    command.Parameters.Clear();
    return result;
  }

  /// <summary>
  /// Removes a face and everything derived from it: its embedding, nearest faces, learning results,
  /// attributes and automatic name. The intent that names it is kept.
  /// </summary>
  public static void Delete(SqliteCommand command, long ordinal, string faceId)
  {
    Execute(command, "DELETE FROM faces WHERE ordinal = $ordinal;", ("$ordinal", ordinal));
    ForgetDerived(command, ordinal, faceId);
  }

  /// <summary>Removes what the engine derived from a face: embedding, nearest faces, learning results, readings, automatic name.</summary>
  public static void ForgetDerived(SqliteCommand command, long ordinal, string faceId)
  {
    Execute(command, "DELETE FROM face_embeddings WHERE face_ordinal = $ordinal;", ("$ordinal", ordinal));
    Execute(command, "DELETE FROM face_neighbors WHERE face_ordinal = $ordinal;", ("$ordinal", ordinal));
    Execute(command, "DELETE FROM face_people WHERE face_id = $id;", ("$id", faceId));
    Execute(command, "DELETE FROM face_attributes WHERE face_id = $id;", ("$id", faceId));
    Execute(command, "DELETE FROM face_expressions WHERE face_id = $id;", ("$id", faceId));
    Execute(command, "DELETE FROM face_automatic_names WHERE face_id = $id;", ("$id", faceId));
  }

  /// <summary>Ten float32 values, little endian: the landmarks as fractions of the picture.</summary>
  public static byte[] LandmarkBlob(ReadOnlySpan<float> landmarks)
  {
    var blob = new byte[landmarks.Length * sizeof(float)];
    for (var index = 0; index < landmarks.Length; index++)
    {
      BitConverter.TryWriteBytes(blob.AsSpan(index * sizeof(float)), landmarks[index]);
    }

    return blob;
  }

  public static float[] Landmarks(byte[] blob)
  {
    var values = new float[blob.Length / sizeof(float)];
    for (var index = 0; index < values.Length; index++)
    {
      values[index] = BitConverter.ToSingle(blob, index * sizeof(float));
    }

    return values;
  }

  /// <summary>An int8 embedding as the BLOB stores it.</summary>
  public static byte[] EmbeddingBlob(ReadOnlySpan<sbyte> embedding)
  {
    var blob = new byte[embedding.Length];
    for (var index = 0; index < embedding.Length; index++)
    {
      blob[index] = unchecked((byte)embedding[index]);
    }

    return blob;
  }

  public static void Execute(SqliteCommand command, string sql, params (string Name, object? Value)[] parameters)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }

  public static object? Scalar(SqliteCommand command, string sql, params (string Name, object? Value)[] parameters)
  {
    command.Parameters.Clear();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    var result = command.ExecuteScalar();
    command.Parameters.Clear();
    return result is DBNull ? null : result;
  }
}
