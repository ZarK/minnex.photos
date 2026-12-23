using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The sharpness percentile of the revision a minnex item shows, as the image readings measured it.</summary>
/// <param name="RevisionId">The revision whose picture was read.</param>
/// <param name="Percentile">Its sharpness against the library, 0 to 100.</param>
internal readonly record struct ItemSharpness(string RevisionId, double Percentile);

/// <summary>
/// What stack covers, look-alike evidence and the compare view read of minnex items besides their
/// times: the pick score, the sharpness of the shown revision, and its main faces with their
/// readings. The stages that compute them implement it; without it every item has the pick score of
/// an item with no readings (40), no sharpness and no faces.
/// </summary>
internal interface IItemReadings
{
  /// <summary>The pick scores of the minnex items that have one, read inside <paramref name="transaction"/> when one is given.</summary>
  IReadOnlyDictionary<string, double> PickScores(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null);

  /// <summary>The sharpness percentiles of the minnex items whose shown revision has one; of every minnex item when <paramref name="minnexItemIds"/> is null.</summary>
  IReadOnlyDictionary<string, ItemSharpness> Sharpness(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds);

  /// <summary>
  /// The detected faces of each minnex item's shown revision with their reading state, for the minnex items whose faces
  /// are known (possibly none); a minnex item whose shown revision has no face detection yet is left out.
  /// </summary>
  IReadOnlyDictionary<string, IReadOnlyList<StackFace>> Faces(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null);
}

/// <summary>
/// The readings the image and face stages stored: the pick score, the sharpness percentile of the
/// shown revision against the current library statistics of its image model, and the current
/// detected faces of the shown revision with their expression readings. A face is not processed
/// until the reading stage read the faces of its detection, so it counts in the tally but does not
/// choose a cover.
/// </summary>
internal sealed class StoredItemReadings : IItemReadings
{
  private readonly ReferenceStatisticsStore statistics;

  public StoredItemReadings(ReferenceStatisticsStore statistics)
  {
    this.statistics = statistics ?? throw new ArgumentNullException(nameof(statistics));
  }

  public IReadOnlyDictionary<string, double> PickScores(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var scores = new Dictionary<string, double>(StringComparer.Ordinal);
    using var command = Select(connection, "SELECT minnex_item_id, pick_score FROM pick_scores WHERE minnex_item_id IN (SELECT value FROM json_each($ids));", minnexItemIds, transaction);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      scores[reader.GetString(0)] = reader.GetDouble(1);
    }

    return scores;
  }

  public IReadOnlyDictionary<string, ItemSharpness> Sharpness(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var rows = new List<(string MinnexItemId, string RevisionId, string ModelId, double Raw)>();
    using (var command = Select(connection, $"""
        SELECT reading.minnex_item_id, reading.source_revision_id, reading.model_id, reading.sharpness_raw
        FROM image_readings AS reading
        JOIN minnex_items AS item ON item.id = reading.minnex_item_id
        WHERE {(minnexItemIds is null ? "1" : "reading.minnex_item_id IN (SELECT value FROM json_each($ids))")}
          AND reading.sharpness_raw IS NOT NULL
          AND reading.source_revision_id = item.shown_revision_id;
        """, minnexItemIds))
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetDouble(3)));
      }
    }

    var snapshots = rows.Select(row => row.ModelId).Distinct(StringComparer.Ordinal)
        .ToDictionary(modelId => modelId, modelId => statistics.Current(connection, modelId)?.Snapshot, StringComparer.Ordinal);
    var sharpness = new Dictionary<string, ItemSharpness>(StringComparer.Ordinal);
    foreach (var row in rows)
    {
      if (snapshots[row.ModelId]?.SharpnessPercentile(row.Raw) is { } percentile)
      {
        sharpness[row.MinnexItemId] = new ItemSharpness(row.RevisionId, percentile);
      }
    }

    return sharpness;
  }

  public IReadOnlyDictionary<string, IReadOnlyList<StackFace>> Faces(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null) =>
      FacesOf(connection, minnexItemIds, transaction);

  /// <summary>
  /// The detected faces of the minnex items' shown revisions with their expression readings, for the minnex items whose
  /// shown revision was detected; a face is not processed until the reading stage read the faces of its detection.
  /// </summary>
  public static IReadOnlyDictionary<string, IReadOnlyList<StackFace>> FacesOf(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);

    // The minnex items whose shown revision was detected, and whether the reading stage read that detection's faces.
    var known = new Dictionary<string, bool>(StringComparer.Ordinal);
    using (var command = Select(connection, """
        SELECT detection.minnex_item_id,
               reading.detected_at IS detection.detected_at AND reading.expression_state = $read
        FROM face_detections AS detection
        JOIN minnex_items AS item ON item.id = detection.minnex_item_id AND item.shown_revision_id = detection.revision_id
        LEFT JOIN face_readings AS reading ON reading.minnex_item_id = detection.minnex_item_id
        WHERE detection.minnex_item_id IN (SELECT value FROM json_each($ids)) AND detection.state IN ('detected', 'no_faces', 'failed');
        """, minnexItemIds, transaction))
    {
      command.Parameters.AddWithValue("$read", ReadFacesStageExecutor.ExpressionRead);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        known[reader.GetString(0)] = !reader.IsDBNull(1) && reader.GetInt64(1) == 1;
      }
    }

    var hasAttributes = PipelineSqlite.TableExists(connection, "face_attributes", transaction);
    var faces = known.Keys.ToDictionary(id => id, _ => new List<StackFace>(), StringComparer.Ordinal);
    using (var command = Select(connection, $"""
        SELECT face.minnex_item_id, face.box_w, face.box_h, face.box_x, face.picture_width, face.picture_height, face.sharpness,
               face.px, COALESCE(face.pixel_scale, 1), expression.state,
               expression.blink_left, expression.blink_right, expression.smile, expression.sideways, expression.up, expression.turn, expression.tilt,
               face.id, {(hasAttributes ? "attr.eyewear" : "NULL")}, face.yaw
        FROM faces AS face
        JOIN minnex_items AS item ON item.id = face.minnex_item_id
        LEFT JOIN face_expressions AS expression ON expression.face_id = face.id
        {(hasAttributes ? "LEFT JOIN face_attributes AS attr ON attr.face_id = face.id" : string.Empty)}
        WHERE face.minnex_item_id IN (SELECT value FROM json_each($ids))
          AND face.state = 'current'
          AND face.detection_source = 'auto'
          AND face.kind = 'person'
          AND face.revision_id = item.shown_revision_id
          AND face.picture_width IS NOT NULL AND face.picture_height IS NOT NULL AND face.px IS NOT NULL
        ORDER BY face.minnex_item_id, face.ordinal;
        """, minnexItemIds, transaction))
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var minnexItemId = reader.GetString(0);
        if (!known.TryGetValue(minnexItemId, out var read))
        {
          continue;
        }

        var width = reader.GetInt32(4);
        var height = reader.GetInt32(5);
        var size = Math.Min(reader.GetDouble(1) * width, reader.GetDouble(2) * height);
        var readable = reader.GetInt32(7) >= FaceAttributeReader.MinimumPixels * reader.GetDouble(8);
        var state = !read || reader.IsDBNull(9)
            ? ExpressionReadingState.NotProcessed
            : reader.GetString(9) == ReadFacesStageExecutor.FaceRead ? ExpressionReadingState.Read : ExpressionReadingState.NotFitted;
        ExpressionReading? expression = state == ExpressionReadingState.Read
            ? new ExpressionReading(reader.GetInt32(10), reader.GetInt32(11), reader.GetInt32(12), reader.GetInt32(13), reader.GetInt32(14), reader.GetInt32(15), reader.GetInt32(16))
            : null;
        var eyewear = reader.IsDBNull(18) ? null : reader.GetString(18);
        double? yaw = reader.IsDBNull(19) ? null : reader.GetDouble(19);
        faces[minnexItemId].Add(new StackFace(size, Math.Max(width, height), reader.GetDouble(3), state, expression, reader.IsDBNull(6) ? null : reader.GetInt64(6), readable, reader.GetString(17), eyewear, yaw));
      }
    }

    return faces.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<StackFace>)pair.Value, StringComparer.Ordinal);
  }

  /// <summary>A command over the minnex items; without them (null), the query reads every minnex item.</summary>
  private static SqliteCommand Select(SqliteConnection connection, string sql, IReadOnlyCollection<string>? minnexItemIds, SqliteTransaction? transaction = null)
  {
    var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;
    if (minnexItemIds is not null)
    {
      command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(minnexItemIds));
    }

    return command;
  }
}
