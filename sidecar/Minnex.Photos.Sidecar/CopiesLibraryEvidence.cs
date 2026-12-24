using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The near-duplicate group of each representative candidate, from the stored look-alikes.
/// </summary>
internal sealed class CopiesRepresentativeSource : IRepresentativeSource
{
  public void Fill(SqliteConnection connection, IReadOnlyList<FacetItem> items, Span<RepresentativeInput> inputs, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);
    var groups = SimilarItemsStore.NearDuplicateGroups(connection, items.Select(item => item.MinnexItemId).ToArray());
    for (var index = 0; index < groups.Length && index < inputs.Length; index++)
    {
      inputs[index].NearDuplicateGroup = groups[index];
    }
  }
}

/// <summary>
/// What Tidy reads from the stages: the 12 most similar items of each item, the time the look-alike
/// time rule lent it, the sharpness of its shown revision, its content type, its capture origin,
/// whether the sensitive assessment keeps it veiled, and the place the place stage inferred for it.
/// </summary>
internal sealed class CopiesTidyEvidence : ITidyEvidence
{
  private readonly IItemReadings? readings;

  public CopiesTidyEvidence(IItemReadings? readings = null)
  {
    this.readings = readings;
  }

  public IReadOnlyDictionary<string, TidyReading> Readings(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var copyTimes = new Dictionary<string, string>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = $"""
          SELECT minnex_item_id, captured_at_local FROM effective_values
          WHERE {Wanted("minnex_item_id", minnexItemIds)}
            AND captured_at_source = 'copy' AND captured_at_from IS NOT NULL AND length(captured_at_local) >= 19;
          """;
      Bind(command, minnexItemIds);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        copyTimes[reader.GetString(0)] = reader.GetString(1)[..19];
      }
    }

    // What the image reading, the capture profile and the sensitive assessment say of each item; each is
    // unknown for a library whose import left its stage out.
    var contentTypes = Column(connection, minnexItemIds, "image_readings", $"""
        SELECT r.minnex_item_id, r.content_type FROM image_readings AS r
        WHERE {Wanted("r.minnex_item_id", minnexItemIds)} AND r.content_type IS NOT NULL;
        """);
    var origins = new Dictionary<string, (string? Kind, string? App)>(StringComparer.Ordinal);
    using (var exists = connection.CreateCommand())
    {
      exists.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'capture_profiles');";
      if (exists.ExecuteScalar() is long found && found == 1)
      {
        using var originCommand = connection.CreateCommand();
        originCommand.CommandText = $"""
            SELECT m.id, p.origin_kind, p.origin_app FROM minnex_items AS m JOIN capture_profiles AS p ON p.revision_id = m.shown_revision_id
            WHERE {Wanted("m.id", minnexItemIds)} AND (p.origin_kind IS NOT NULL OR p.origin_app IS NOT NULL);
            """;
        Bind(originCommand, minnexItemIds);
        using var originReader = originCommand.ExecuteReader();
        while (originReader.Read())
        {
          origins[originReader.GetString(0)] = (
              originReader.IsDBNull(1) ? null : originReader.GetString(1),
              originReader.IsDBNull(2) ? null : originReader.GetString(2));
        }
      }
    }
    // Veiled: sensitive or unchecked when sensitivity detection is on and flagged photos are blurred or hidden, or showing a hidden person/pet or Apple-hidden.
    var sensitivity = SensitivitySettingsStore.Read(connection);
    var veiled = !sensitivity.Checking || sensitivity.Flagged == FlaggedDisplay.Show
        ? new Dictionary<string, string>(StringComparer.Ordinal)
        : Column(connection, minnexItemIds, "item_sensitivity", $"""
            SELECT s.minnex_item_id, 'veiled' FROM item_sensitivity AS s
            WHERE {Wanted("s.minnex_item_id", minnexItemIds)} AND (s.out_of_sight = 1 OR s.assessed = 0 OR s.state IN ('blurred', 'needs_review'));
            """);
    var wantedSet = minnexItemIds?.ToHashSet(StringComparer.Ordinal);
    foreach (var minnexItemId in Column(connection, null, "item_people", $"""
        SELECT ip.minnex_item_id, 'veiled'
        FROM persons AS p INDEXED BY idx_persons_hidden
        CROSS JOIN item_people AS ip ON ip.person_id = p.id
        WHERE p.hidden = 1 AND p.state = 'active' AND p.merged_into_person_id IS NULL
        UNION
        SELECT hidden.minnex_item_id, 'veiled' FROM ({ShownItems.HiddenPetPhotos}) AS hidden
        UNION
        SELECT c.minnex_item_id, 'veiled'
        FROM apple_photos_records AS a INDEXED BY idx_apple_photos_records_hidden
        CROSS JOIN file_copies AS c ON c.active_revision_id = a.revision_id AND c.active_revision_id IS NOT NULL AND c.state <> 'replaced'
        WHERE a.hidden = 1 AND {ShownItems.AppleHiddenOn};
        """).Keys)
    {
      if (wantedSet is null || wantedSet.Contains(minnexItemId))
      {
        veiled[minnexItemId] = "veiled";
      }
    }

    var sharpness = readings?.Sharpness(connection, minnexItemIds) ?? new Dictionary<string, ItemSharpness>();
    var result = new Dictionary<string, TidyReading>(StringComparer.Ordinal);
    foreach (var minnexItemId in copyTimes.Keys.Concat(sharpness.Keys).Concat(contentTypes.Keys).Concat(origins.Keys).Concat(veiled.Keys).Distinct(StringComparer.Ordinal))
    {
      origins.TryGetValue(minnexItemId, out var origin);
      result[minnexItemId] = new TidyReading(
          contentTypes.GetValueOrDefault(minnexItemId),
          origin.Kind,
          veiled.ContainsKey(minnexItemId),
          sharpness.TryGetValue(minnexItemId, out var reading) ? reading.Percentile : null,
          copyTimes.GetValueOrDefault(minnexItemId),
          origin.App);
    }

    return result;
  }

  /// <summary>The condition that keeps the rows of the wanted minnex items; every row when every item is wanted.</summary>
  private static string Wanted(string column, IReadOnlyCollection<string>? minnexItemIds) =>
      minnexItemIds is null ? "1" : $"{column} IN (SELECT value FROM json_each($ids))";

  private static void Bind(SqliteCommand command, IReadOnlyCollection<string>? minnexItemIds)
  {
    if (minnexItemIds is not null)
    {
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    }
  }

  /// <summary>One text value per minnex item from a table of another feature; empty while the table does not exist.</summary>
  private static Dictionary<string, string> Column(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds, string table, string sql)
  {
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    using (var exists = connection.CreateCommand())
    {
      exists.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
      exists.Parameters.AddWithValue("$name", table);
      if (exists.ExecuteScalar() is not long found || found != 1)
      {
        return values;
      }
    }

    using var command = connection.CreateCommand();
    command.CommandText = sql;
    Bind(command, minnexItemIds);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      values[reader.GetString(0)] = reader.GetString(1);
    }

    return values;
  }

  public IReadOnlyCollection<string> CopyTimedOn(SqliteConnection connection, IReadOnlyCollection<string> days)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(days);
    var ids = new HashSet<string>(StringComparer.Ordinal);
    if (days.Count == 0)
    {
      return ids;
    }

    // The capture order key of a time starts with its day, so each day is one stretch of the key's index.
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT e.minnex_item_id FROM json_each($days) AS d
        JOIN effective_values AS e ON e.captured_at_sort_key >= d.value * $span AND e.captured_at_sort_key < (d.value + 1) * $span
        WHERE e.captured_at_source = 'copy' AND e.captured_at_from IS NOT NULL AND length(e.captured_at_local) >= 19;
        """;
    command.Parameters.AddWithValue("$days", JsonSerializer.Serialize(days.Select(day => DateOnly.ParseExact(day, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture).DayNumber)));
    command.Parameters.AddWithValue("$span", CaptureSortKey.DaySpan);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  public IReadOnlyDictionary<string, IReadOnlyList<TidyLookAlike>> LookAlikes(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    return SimilarItemsStore.Read(connection, minnexItemIds).ToDictionary(
        pair => pair.Key,
        pair => (IReadOnlyList<TidyLookAlike>)pair.Value.Neighbors
            .Select(neighbor => new TidyLookAlike(neighbor.MinnexItemId, Math.Round(neighbor.Cosine, 2)))
            .ToArray(),
        StringComparer.Ordinal);
  }

  /// <summary>The named local place of the items that have a position of their own, and where the place stage put the items it could place from a route, a copy, a visit or a photo minutes apart.</summary>
  public IReadOnlyDictionary<string, TidyPlace> Places(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var places = new Dictionary<string, TidyPlace>(StringComparer.Ordinal);
    bool Has(string table)
    {
      using var exists = connection.CreateCommand();
      exists.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
      exists.Parameters.AddWithValue("$name", table);
      return exists.ExecuteScalar() is long found && found == 1;
    }

    // A photo with a position of its own, at a named local place: the place is what photos taken there share,
    // however far apart within it they were taken.
    if (Has("item_places") && Has("places"))
    {
      using var named = connection.CreateCommand();
      named.CommandText = $"""
          SELECT i.minnex_item_id, i.place_id FROM item_places AS i
          INNER JOIN places AS p ON p.id = i.place_id AND p.level = 'local'
          WHERE i.own_position = 1 AND {Wanted("i.minnex_item_id", minnexItemIds)};
          """;
      Bind(named, minnexItemIds);
      using var namedReader = named.ExecuteReader();
      while (namedReader.Read())
      {
        places[namedReader.GetString(0)] = new TidyPlace(null, null, null, false, namedReader.GetString(1), null);
      }
    }

    if (!Has("item_inferred_places"))
    {
      return places;
    }

    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT minnex_item_id, latitude, longitude, how, context_only, place_id, visit_name FROM item_inferred_places
        WHERE {Wanted("minnex_item_id", minnexItemIds)};
        """;
    Bind(command, minnexItemIds);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      places[reader.GetString(0)] = new TidyPlace(
          reader.IsDBNull(1) ? null : reader.GetDouble(1),
          reader.IsDBNull(2) ? null : reader.GetDouble(2),
          reader.IsDBNull(3) ? null : reader.GetString(3),
          !reader.IsDBNull(4) && reader.GetInt64(4) == 1,
          reader.IsDBNull(5) ? null : reader.GetString(5),
          reader.IsDBNull(6) ? null : reader.GetString(6));
    }

    return places;
  }
}

/// <summary>
/// What the readings learn of each minnex item from its faces, people, colour, favourites and look-alikes: the face
/// detection of the revision it shows (the sensitive assessment's person signal), whether it is in a near-duplicate
/// group, its colour lightness, distinct named people count, favourite flag, and main-face expression quality.
/// </summary>
/// <remarks>
/// Face detection counts as enabled for the library while its models are installed. Then a minnex item
/// whose shown revision was not detected yet has pending faces, which the assessment reads as someone
/// present until detection runs; without the models the person signal is the keywords alone, so
/// scenery is not hidden for faces that can never be found.
/// </remarks>
internal sealed class CopiesAiItemSignals : IAiItemSignals
{
  private readonly Func<bool> faceDetectionEnabled;

  /// <param name="faceDetectionEnabled">Whether face detection runs for the library; not enabled when not given.</param>
  public CopiesAiItemSignals(Func<bool>? faceDetectionEnabled = null)
  {
    this.faceDetectionEnabled = faceDetectionEnabled ?? (() => false);
  }

  internal const string ReadLightnessSql = """
      SELECT cp.minnex_item_id, cp.brightness
      FROM json_each($ids) AS wanted
      CROSS JOIN color_profiles AS cp ON cp.minnex_item_id = wanted.value
      WHERE cp.brightness IS NOT NULL;
      """;

  internal const string ReadNamedPeopleSql = """
      SELECT ip.minnex_item_id, COUNT(DISTINCT ip.person_id)
      FROM json_each($ids) AS wanted
      CROSS JOIN item_people AS ip ON ip.minnex_item_id = wanted.value
      CROSS JOIN persons AS p ON p.id = ip.person_id
      WHERE p.state = 'active' AND p.merged_into_person_id IS NULL AND COALESCE(p.hidden, 0) = 0 AND COALESCE(p.kind, 'person') <> 'pet'
      GROUP BY ip.minnex_item_id;
      """;

  internal const string ReadFavoritesSql = """
      SELECT fav.minnex_item_id
      FROM json_each($ids) AS wanted
      CROSS JOIN item_favorite_intent AS fav ON fav.minnex_item_id = wanted.value;
      """;

  internal const string ReadFaceExpressionsSql = """
      SELECT f.minnex_item_id, f.box_w, f.box_h, f.picture_width, f.picture_height, f.px, COALESCE(f.pixel_scale, 1),
             fe.state, fe.blink_left, fe.blink_right
      FROM json_each($ids) AS wanted
      CROSS JOIN minnex_items AS m ON m.id = wanted.value
      CROSS JOIN faces AS f INDEXED BY idx_faces_item ON f.minnex_item_id = m.id
      CROSS JOIN face_expressions AS fe ON fe.face_id = f.id
      WHERE f.state = 'current' AND f.detection_source = 'auto' AND f.kind = 'person'
        AND f.revision_id = m.shown_revision_id
        AND f.picture_width IS NOT NULL AND f.picture_height IS NOT NULL AND f.px IS NOT NULL;
      """;

  public IReadOnlyDictionary<string, AiItemSignal> Read(SqliteConnection connection, SqliteTransaction? transaction, IReadOnlyCollection<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var distinctIds = minnexItemIds.Distinct(StringComparer.Ordinal).ToArray();
    if (distinctIds.Length == 0)
    {
      return new Dictionary<string, AiItemSignal>(StringComparer.Ordinal);
    }

    var idsJson = JsonSerializer.Serialize(distinctIds);
    var faces = FaceStates(connection, transaction, idsJson);
    var grouped = new Dictionary<string, bool>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = "SELECT minnex_item_id, near_duplicate_group IS NOT NULL FROM similar_items WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
      command.Parameters.AddWithValue("$ids", idsJson);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        grouped[reader.GetString(0)] = reader.GetInt64(1) == 1;
      }
    }

    var lightness = ReadLightness(connection, transaction, idsJson);
    var namedPeople = ReadNamedPeople(connection, transaction, idsJson);
    var favorites = ReadFavorites(connection, transaction, idsJson);
    var expressionAdjustments = ReadFaceExpressionAdjustments(connection, transaction, idsJson);

    return distinctIds.ToDictionary(
        id => id,
        id => new AiItemSignal(
            faces.GetValueOrDefault(id, FaceDetectionState.NotEnabled),
            namedPeople.GetValueOrDefault(id),
            lightness.TryGetValue(id, out var lum) ? lum : null,
            grouped.TryGetValue(id, out var inGroup) ? inGroup : null,
            favorites.Contains(id),
            expressionAdjustments.GetValueOrDefault(id)),
        StringComparer.Ordinal);
  }

  private static Dictionary<string, double> ReadLightness(SqliteConnection connection, SqliteTransaction? transaction, string idsJson)
  {
    var result = new Dictionary<string, double>(StringComparer.Ordinal);
    if (!PipelineSqlite.TableExists(connection, "color_profiles", transaction))
    {
      return result;
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = ReadLightnessSql;
    command.Parameters.AddWithValue("$ids", idsJson);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      result[reader.GetString(0)] = reader.GetDouble(1);
    }

    return result;
  }

  private static Dictionary<string, int> ReadNamedPeople(SqliteConnection connection, SqliteTransaction? transaction, string idsJson)
  {
    var result = new Dictionary<string, int>(StringComparer.Ordinal);
    if (!PipelineSqlite.TableExists(connection, "item_people", transaction) || !PipelineSqlite.TableExists(connection, "persons", transaction))
    {
      return result;
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = ReadNamedPeopleSql;
    command.Parameters.AddWithValue("$ids", idsJson);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      result[reader.GetString(0)] = reader.GetInt32(1);
    }

    return result;
  }

  private static HashSet<string> ReadFavorites(SqliteConnection connection, SqliteTransaction? transaction, string idsJson)
  {
    var result = new HashSet<string>(StringComparer.Ordinal);
    if (!PipelineSqlite.TableExists(connection, "item_favorite_intent", transaction))
    {
      return result;
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = ReadFavoritesSql;
    command.Parameters.AddWithValue("$ids", idsJson);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      result.Add(reader.GetString(0));
    }

    return result;
  }

  private static Dictionary<string, double> ReadFaceExpressionAdjustments(SqliteConnection connection, SqliteTransaction? transaction, string idsJson)
  {
    var result = new Dictionary<string, double>(StringComparer.Ordinal);
    if (!PipelineSqlite.TableExists(connection, "faces", transaction) || !PipelineSqlite.TableExists(connection, "face_expressions", transaction))
    {
      return result;
    }

    var perItem = new Dictionary<string, List<(double Size, bool Closed, bool NotFitted)>>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText = ReadFaceExpressionsSql;
      command.Parameters.AddWithValue("$ids", idsJson);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var px = reader.GetInt32(5);
        var scale = reader.GetDouble(6);
        if (px < FaceAttributeReader.MinimumPixels * scale)
        {
          continue;
        }

        var size = Math.Min(reader.GetDouble(1) * reader.GetInt32(3), reader.GetDouble(2) * reader.GetInt32(4));
        var state = reader.GetString(7);
        var closed = state == ReadFacesStageExecutor.FaceRead
            && !reader.IsDBNull(8) && !reader.IsDBNull(9)
            && Math.Min(reader.GetInt32(8), reader.GetInt32(9)) >= 50;
        var notFitted = state != ReadFacesStageExecutor.FaceRead;
        var itemId = reader.GetString(0);
        if (!perItem.TryGetValue(itemId, out var list))
        {
          list = new List<(double, bool, bool)>();
          perItem[itemId] = list;
        }

        list.Add((size, closed, notFitted));
      }
    }

    foreach (var (itemId, faces) in perItem)
    {
      var largest = faces.Max(face => face.Size);
      var threshold = largest * StackCovers.MainFaceShare;
      var hasClosed = false;
      var hasUnfitted = false;
      foreach (var face in faces)
      {
        if (face.Size < threshold)
        {
          continue;
        }

        hasClosed |= face.Closed;
        hasUnfitted |= face.NotFitted;
      }

      if (hasClosed)
      {
        result[itemId] = -PickScores.ClosedEyesPenalty;
      }
      else if (hasUnfitted)
      {
        result[itemId] = -PickScores.UnfittedMainFacePenalty;
      }
    }

    return result;
  }

  /// <summary>
  /// The face detection state of each minnex item's shown revision: faces found, none, failed, or
  /// pending while it has not been detected; not enabled for every item while face detection is not.
  /// </summary>
  private Dictionary<string, FaceDetectionState> FaceStates(SqliteConnection connection, SqliteTransaction? transaction, string idsJson)
  {
    var states = new Dictionary<string, FaceDetectionState>(StringComparer.Ordinal);
    if (!faceDetectionEnabled())
    {
      return states;
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        SELECT item.id, detection.state, detection.face_count
        FROM minnex_items AS item
        LEFT JOIN face_detections AS detection ON detection.minnex_item_id = item.id AND detection.revision_id IS item.shown_revision_id
        WHERE item.id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", idsJson);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      states[reader.GetString(0)] = reader.IsDBNull(1)
          ? FaceDetectionState.Pending
          : reader.GetString(1) switch
          {
            "detected" when reader.GetInt32(2) > 0 => FaceDetectionState.Faces,
            "detected" or "no_faces" => FaceDetectionState.NoFaces,
            _ => FaceDetectionState.Failed,
          };
    }

    return states;
  }
}
