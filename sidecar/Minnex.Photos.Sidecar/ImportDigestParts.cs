using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Whether a minnex item that has its preview shows in the Incoming view (14-incoming-and-import 3.3): every
/// item that still exists and is not kept out of sight (<see cref="ShownItems.KeptOut"/>), whether its check has
/// run or not. The veil blurs the others by the library's settings, exactly as the Library will.
/// </summary>
internal sealed class SensitivityArrivalAssessments : IArrivalAssessments
{
  /// <summary>The pick score of an item without an AI reading.</summary>
  public const int PickScoreWithoutReading = 40;

  public IReadOnlyDictionary<string, ArrivalReading> Read(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    var readings = new Dictionary<string, ArrivalReading>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0)
    {
      return readings;
    }

    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT e.value, {ShownItems.KeptOut("e.value")}, r.content_type, p.pick_score
        FROM json_each($ids) AS e
        LEFT JOIN image_readings AS r ON r.minnex_item_id = e.value
        LEFT JOIN pick_scores AS p ON p.minnex_item_id = e.value;
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var contentType = reader.IsDBNull(2) ? ImageVocabulary.PhotoContentType : reader.GetString(2);
      var pickScore = reader.IsDBNull(2) || reader.IsDBNull(3)
          ? PickScoreWithoutReading
          : (int)Math.Clamp(Math.Round(reader.GetDouble(3)), -60, 80);
      readings[reader.GetString(0)] = new ArrivalReading(reader.GetInt64(1) == 0, contentType, pickScore);
    }

    return readings;
  }
}

/// <summary>The minnex items of an import digest, as the digest parts query them.</summary>
internal static class ImportDigestItems
{
  /// <summary>
  /// A statement prefix that names the job's minnex items as <c>ids(source_id, id)</c>: the id the
  /// job knows and the minnex item it is now (aliases resolved). Bind <c>$ids</c> with <see cref="Json"/>.
  /// </summary>
  public const string Ids = """
      WITH ids AS (
          SELECT DISTINCT e.value AS source_id, COALESCE(alias.minnex_item_id, e.value) AS id
          FROM json_each($ids) AS e LEFT JOIN minnex_item_aliases AS alias ON alias.alias_id = e.value)
      """;

  /// <summary>
  /// How many minnex items one statement reads at most. A statement over all items of a large import is one read that
  /// lasts for seconds while the import writes, and a read keeps the write-ahead file from starting over until it ends.
  /// </summary>
  public const int IdsPerRead = 2_000;

  public static string Json(ImportDigestContext context) =>
      JsonSerializer.Serialize(context.Items.Select(item => item.MinnexItemId).Distinct(StringComparer.Ordinal));

  /// <summary>
  /// The job's minnex items for <c>$ids</c>, in parts of <see cref="ImportDigestContext.IdsPerRead"/>: a statement that
  /// gives rows or sums per item of <c>ids</c> gives the same over the parts as over all, because each item is in one
  /// part. One empty part when there are no items, so the statement still runs once.
  /// </summary>
  public static IEnumerable<string> JsonParts(ImportDigestContext context) =>
      Parts(context.Items.Select(item => item.MinnexItemId), context.IdsPerRead);

  /// <summary><see cref="JsonParts"/> of the job's minnex items that reach the Incoming view or still may.</summary>
  public static IEnumerable<string> ArrivingJsonParts(ImportDigestContext context) =>
      Parts(context.Items.Select(item => item.MinnexItemId).Where(context.Arrives), context.IdsPerRead);

  private static IEnumerable<string> Parts(IEnumerable<string> minnexItemIds, int size)
  {
    var ids = minnexItemIds.Distinct(StringComparer.Ordinal).ToArray();
    if (ids.Length == 0)
    {
      yield return "[]";
      yield break;
    }

    foreach (var part in ids.Chunk(size))
    {
      yield return JsonSerializer.Serialize(part);
    }
  }

  /// <summary>The job's minnex items that reach the Incoming view or still may, for <c>$ids</c>.</summary>
  public static string ArrivingJson(ImportDigestContext context) =>
      JsonSerializer.Serialize(context.Items.Select(item => item.MinnexItemId).Where(context.Arrives).Distinct(StringComparer.Ordinal));

  /// <summary>Preloaded visibility state for fast in-memory filtering of veiled items across chunks.</summary>
  internal sealed record KeptOutSnapshot(bool FlaggedHidden, HashSet<string> CheckedKeptOut);

  /// <summary>Loads <see cref="ShownItems.FlaggedHidden"/> and <see cref="ShownItems.CheckedKeptOutSet"/> once per digest pass.</summary>
  public static KeptOutSnapshot ReadKeptOutSnapshot(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    bool flaggedHidden;
    using (var flagCommand = connection.CreateCommand())
    {
      flagCommand.CommandText = $"SELECT {ShownItems.FlaggedHidden};";
      flaggedHidden = Convert.ToInt64(flagCommand.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    var checkedKeptOut = new HashSet<string>(StringComparer.Ordinal);
    using (var keptCommand = connection.CreateCommand())
    {
      keptCommand.CommandText = ShownItems.CheckedKeptOutSet + ";";
      using var reader = keptCommand.ExecuteReader();
      while (reader.Read())
      {
        checkedKeptOut.Add(reader.GetString(0));
      }
    }

    return new KeptOutSnapshot(flaggedHidden, checkedKeptOut);
  }

  /// <summary>
  /// The minnex items, as the job knows them and as they are now, that never reach the Incoming view:
  /// deleted, or kept out of sight (<see cref="ShownItems.KeptOut"/>), evaluated against a preloaded
  /// <see cref="KeptOutSnapshot"/> instead of per-row correlated visibility subqueries.
  /// </summary>
  public static HashSet<string> NeverArriving(SqliteConnection connection, IEnumerable<string> minnexItemIds, int idsPerRead = IdsPerRead)
  {
    var ids = minnexItemIds.Distinct(StringComparer.Ordinal).ToArray();
    if (ids.Length == 0)
    {
      return new HashSet<string>(StringComparer.Ordinal);
    }

    var snapshot = ReadKeptOutSnapshot(connection);
    var never = new HashSet<string>(StringComparer.Ordinal);
    foreach (var part in ids.Chunk(idsPerRead))
    {
      CollectNeverArrivingChunk(connection, part, snapshot, never);
    }

    return never;
  }

  /// <summary>
  /// <see cref="NeverArriving(SqliteConnection, IEnumerable{string}, int)"/> opening a short-lived read connection per chunk.
  /// </summary>
  public static HashSet<string> NeverArriving(string databasePath, IEnumerable<string> minnexItemIds, KeptOutSnapshot snapshot, int idsPerRead = IdsPerRead, CancellationToken cancellationToken = default)
  {
    var never = new HashSet<string>(StringComparer.Ordinal);
    var ids = minnexItemIds.Distinct(StringComparer.Ordinal).ToArray();
    if (ids.Length == 0)
    {
      return never;
    }

    foreach (var part in ids.Chunk(idsPerRead))
    {
      cancellationToken.ThrowIfCancellationRequested();
      using var connection = PipelineSqlite.OpenRead(databasePath);
      CollectNeverArrivingChunk(connection, part, snapshot, never);
    }

    return never;
  }

  private static void CollectNeverArrivingChunk(SqliteConnection connection, string[] part, KeptOutSnapshot snapshot, HashSet<string> never)
  {
    using var command = connection.CreateCommand();
    command.CommandText = snapshot.FlaggedHidden
        ? Ids + """
            SELECT ids.source_id, ids.id, m.state, COALESCE(s.assessed, 0), o.override_state
            FROM ids
            LEFT JOIN minnex_items AS m ON m.id = ids.id
            LEFT JOIN item_sensitivity AS s ON s.minnex_item_id = ids.id
            LEFT JOIN sensitive_content_overrides AS o ON o.minnex_item_id = ids.id;
            """
        : Ids + """
            SELECT ids.source_id, ids.id, m.state
            FROM ids
            LEFT JOIN minnex_items AS m ON m.id = ids.id;
            """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(part));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var sourceId = reader.GetString(0);
      var id = reader.GetString(1);
      var active = !reader.IsDBNull(2) && string.Equals(reader.GetString(2), "active", StringComparison.Ordinal);
      var uncheckedKeptOut = snapshot.FlaggedHidden
          && reader.GetInt64(3) == 0
          && (reader.IsDBNull(4) || string.Equals(reader.GetString(4), "sensitive", StringComparison.Ordinal));
      if (!active || snapshot.CheckedKeptOut.Contains(id) || uncheckedKeptOut)
      {
        never.Add(sourceId);
        never.Add(id);
      }
    }
  }

  /// <summary>The name keys of the people the user hid: their names and their other names, and those of people merged into them.</summary>
  public static HashSet<string> HiddenNames(SqliteConnection connection)
  {
    var keys = new HashSet<string>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = """
        WITH hidden AS (
            SELECT p.id FROM persons AS p WHERE p.hidden = 1
            UNION SELECT merged.id FROM persons AS p JOIN persons AS merged ON merged.merged_into_person_id = p.id WHERE p.hidden = 1)
        SELECT p.name, 0 FROM persons AS p JOIN hidden ON hidden.id = p.id WHERE p.name IS NOT NULL
        UNION ALL SELECT a.alias_key, 1 FROM person_aliases AS a JOIN hidden ON hidden.id = a.person_id;
        """;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      keys.Add(reader.GetInt64(1) == 1 ? reader.GetString(0) : EmbeddedPersonNames.Key(reader.GetString(0)));
    }

    return keys;
  }

  public static JsonArray Ranked(IEnumerable<KeyValuePair<string, long>> counts, int take, string key = "name") =>
      new(counts
          .OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
          .Take(take)
          .Select(pair => (JsonNode?)new JsonObject { [key] = pair.Key, ["count"] = pair.Value })
          .ToArray());
}

/// <summary>
/// The AI reading of an import's items (14-incoming-and-import 4.1, engine contract 1.28):
/// <c>analyzed</c>, <c>contentTypes</c>, <c>flagged</c> with <c>blurred</c> and
/// <c>needsReview</c> at the library's current level with the user's overrides, the 24 most
/// frequent <c>keywords</c>, and <c>facesRead</c> with <c>facesByAge</c> from the face readings.
/// </summary>
internal sealed class AiImportDigestPart(ImageReadingVocabularies vocabularies) : IImportDigestPart
{
  public const int TopKeywords = 24;
  private const int KeywordBytes = 6;

  public void Fill(ImportDigestContext context, CancellationToken cancellationToken)
  {
    long analyzed = 0, flagged = 0, blurred = 0, needsReview = 0;
    var contentTypes = new Dictionary<string, long>(StringComparer.Ordinal);
    var keywords = new Dictionary<int, long>();
    var concepts = vocabularies.Vocabulary.Concepts;
    const string readingsSql = ImportDigestItems.Ids + """
        SELECT r.content_type, r.keywords, s.state, ids.source_id
        FROM ids
        LEFT JOIN image_readings AS r ON r.minnex_item_id = ids.id
        LEFT JOIN item_sensitivity AS s ON s.minnex_item_id = ids.id AND s.assessed = 1;
        """;
    foreach (var part in ImportDigestItems.JsonParts(context))
    {
      cancellationToken.ThrowIfCancellationRequested();
      context.Read(connection =>
      {
        var sensitivityOn = SensitivitySettingsStore.Read(connection).Checking;
        using var command = connection.CreateCommand();
        command.CommandText = readingsSql;
        command.Parameters.AddWithValue("$ids", part);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          // A photo that never arrives counts as analyzed and as flagged, and says nothing of what it shows.
          var arrives = context.Arrives(reader.GetString(3));
          if (!reader.IsDBNull(0))
          {
            analyzed++;
            var contentType = reader.GetString(0);
            if (arrives)
            {
              contentTypes[contentType] = contentTypes.GetValueOrDefault(contentType) + 1;
            }
          }

          if (!reader.IsDBNull(1) && arrives)
          {
            var bytes = (byte[])reader.GetValue(1);
            for (var offset = 0; offset + KeywordBytes <= bytes.Length; offset += KeywordBytes)
            {
              var index = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2));
              if (index < concepts.Count)
              {
                keywords[index] = keywords.GetValueOrDefault(index) + 1;
              }
            }
          }

          if (sensitivityOn)
          {
            switch (reader.IsDBNull(2) ? null : reader.GetString(2))
            {
              case "blurred":
                flagged++;
                blurred++;
                break;
              case "needs_review":
                flagged++;
                needsReview++;
                break;
            }
          }
        }
      });
    }

    var ages = new Dictionary<string, long>(StringComparer.Ordinal);
    const string agesSql = ImportDigestItems.Ids + """
        SELECT a.age, COUNT(*)
        FROM ids
        JOIN faces AS f ON f.minnex_item_id = ids.id AND f.state = 'current'
        JOIN face_attributes AS a ON a.face_id = f.id
        GROUP BY a.age;
        """;
    foreach (var part in ImportDigestItems.ArrivingJsonParts(context))
    {
      cancellationToken.ThrowIfCancellationRequested();
      context.Read(connection =>
      {
        using var command = connection.CreateCommand();
        command.CommandText = agesSql;
        command.Parameters.AddWithValue("$ids", part);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          ages[reader.GetString(0)] = ages.GetValueOrDefault(reader.GetString(0)) + reader.GetInt64(1);
        }
      });
    }

    var digest = context.Digest;
    digest["analyzed"] = analyzed;
    digest["contentTypes"] = new JsonObject(contentTypes.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
        .Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value)));
    digest["flagged"] = flagged;
    digest["blurred"] = blurred;
    digest["needsReview"] = needsReview;
    digest["keywords"] = ImportDigestItems.Ranked(keywords.Select(pair => KeyValuePair.Create(concepts[pair.Key].Id, pair.Value)), TopKeywords, "id");
    digest["facesRead"] = ages.Values.Sum();
    digest["facesByAge"] = new JsonObject(ages.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
        .Select(pair => KeyValuePair.Create(pair.Key, (JsonNode?)pair.Value)));
  }
}

/// <summary>
/// The places of an import's items (14-incoming-and-import 3.6, 4.1): <c>placed</c>,
/// <c>placeDone</c> (the place step finished the item: placed, or no position to place),
/// the 40 largest <c>places</c>, <c>placeCount</c>, <c>countries</c>, and per year, month and day the 4
/// towns with the most photos. Inferred places that are context only do not count.
/// </summary>
internal sealed class PlacesImportDigestPart : IImportDigestPart
{
  public const int TopPlaces = 40;
  public const int TopTowns = 4;

  public void Fill(ImportDigestContext context, CancellationToken cancellationToken)
  {
    var periodsOf = context.Items.GroupBy(item => item.MinnexItemId, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
    long placed = 0;
    var places = new Dictionary<string, (string Name, long Count)>(StringComparer.Ordinal);
    var countries = new Dictionary<string, long>(StringComparer.Ordinal);
    var towns = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
    const string placesSql = ImportDigestItems.Ids + """
        SELECT ids.source_id, place.id, place.name, COALESCE(place.town, place.label), place.country
        FROM ids
        JOIN item_places AS located ON located.minnex_item_id = ids.id AND located.context_only = 0 AND located.place_id IS NOT NULL
        JOIN places AS place ON place.id = located.place_id;
        """;
    // Where a photo that never arrives was taken is not told.
    foreach (var part in ImportDigestItems.ArrivingJsonParts(context))
    {
      cancellationToken.ThrowIfCancellationRequested();
      context.Read(connection =>
      {
        using var command = connection.CreateCommand();
        command.CommandText = placesSql;
        command.Parameters.AddWithValue("$ids", part);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          placed++;
          var placeId = reader.GetString(1);
          places[placeId] = (reader.GetString(2), places.GetValueOrDefault(placeId).Count + 1);
          var country = reader.GetString(4);
          countries[country] = countries.GetValueOrDefault(country) + 1;
          var item = periodsOf.GetValueOrDefault(reader.GetString(0));
          var town = reader.GetString(3);
          // A year, a month and a day are told apart by their length, so one table holds the towns of all three.
          foreach (var period in new[] { item?.Year ?? "none", item?.Month, item?.Day })
          {
            if (period is null)
            {
              continue;
            }

            if (!towns.TryGetValue(period, out var periodTowns))
            {
              towns[period] = periodTowns = new Dictionary<string, long>(StringComparer.Ordinal);
            }

            periodTowns[town] = periodTowns.GetValueOrDefault(town) + 1;
          }
        }
      });
    }

    var digest = context.Digest;
    digest["placed"] = placed;
    digest["placeDone"] = context.Read(connection => PlaceDone(connection, context.JobId));
    digest["places"] = new JsonArray(places
        .OrderByDescending(pair => pair.Value.Count).ThenBy(pair => pair.Key, StringComparer.Ordinal)
        .Take(TopPlaces)
        .Select(pair => (JsonNode?)new JsonObject { ["placeId"] = pair.Key, ["name"] = pair.Value.Name, ["count"] = pair.Value.Count })
        .ToArray());
    digest["placeCount"] = (long)places.Count;
    digest["countries"] = ImportDigestItems.Ranked(countries, int.MaxValue);
    foreach (var level in new[] { "years", "months", "days" })
    {
      if (digest[level] is not JsonObject periods)
      {
        continue;
      }

      foreach (var (period, node) in periods)
      {
        if (node is JsonObject row && towns.TryGetValue(period, out var periodTowns))
        {
          row["towns"] = ImportDigestItems.Ranked(periodTowns, TopTowns);
        }
      }
    }
  }

  /// <summary>Items the job's place naming finished, from the claim index; null when the job does not name places.</summary>
  private static long? PlaceDone(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT s.id, (SELECT COUNT(*) FROM job_subtask_items AS i WHERE i.subtask_id = s.id AND i.state IN ('completed', 'failed', 'blocked'))
        FROM job_subtasks AS s WHERE s.job_id = $jobId AND s.stage_id = $stageId;
        """;
    command.Parameters.AddWithValue("$jobId", jobId);
    command.Parameters.AddWithValue("$stageId", PipelineReferenceStages.NamePlacesStageId.Value);
    using var reader = command.ExecuteReader();
    return reader.Read() ? reader.GetInt64(1) : null;
  }
}

/// <summary>
/// The faces of an import's items (14-incoming-and-import 3.6, 4.1): photos looked at (hidden ones too), photos
/// with faces, faces, faces set aside as look-alikes of strangers, the named people recognised
/// (owner, else suggestion) with their faces and photos, and the unknown groups; new people are
/// groups seen in 3 or more photos. Hidden people are left out, and people and groups count only
/// faces in items that are arrivals. The face shown is the one of the highest quality: face size
/// times detection score times one minus the head turn.
/// </summary>
internal sealed class FacesImportDigestPart(IArrivalAssessments? assessments) : IImportDigestPart
{
  public const int TopGroups = 16;

  /// <summary>The most recognized people the digest lists; how many there are is told apart, as <c>recognizedCount</c>.</summary>
  public const int TopRecognized = 24;
  public const int NewGroupPhotos = 3;

  public void Fill(ImportDigestContext context, CancellationToken cancellationToken)
  {
    long photosLooked = 0, photosWithFaces = 0;
    // How far the face step got counts every photo it looked at, hidden ones too, so it reaches all the photos
    // previewed; what it found is told only of the photos that arrive.
    const string lookedSql = ImportDigestItems.Ids + """
        SELECT COUNT(*) FROM ids JOIN face_detections AS d ON d.minnex_item_id = ids.id AND d.state IN ('detected', 'no_faces');
        """;
    foreach (var part in ImportDigestItems.JsonParts(context))
    {
      cancellationToken.ThrowIfCancellationRequested();
      photosLooked += context.Read(connection =>
      {
        using var command = connection.CreateCommand();
        command.CommandText = lookedSql;
        command.Parameters.AddWithValue("$ids", part);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
      });
    }

    const string withFacesSql = ImportDigestItems.Ids + """
        SELECT COUNT(*), COALESCE(SUM(d.face_count > 0), 0)
        FROM ids JOIN face_detections AS d ON d.minnex_item_id = ids.id AND d.state IN ('detected', 'no_faces');
        """;
    foreach (var part in ImportDigestItems.ArrivingJsonParts(context))
    {
      cancellationToken.ThrowIfCancellationRequested();
      photosWithFaces += context.Read(connection =>
      {
        using var command = connection.CreateCommand();
        command.CommandText = withFacesSql;
        command.Parameters.AddWithValue("$ids", part);
        using var reader = command.ExecuteReader();
        return reader.Read() ? reader.GetInt64(1) : 0L;
      });
    }

    long faceCount = 0, setAside = 0;
    var faces = new List<FaceRow>();
    const string facesSql = ImportDigestItems.Ids + """
        SELECT f.minnex_item_id, COALESCE(f.px, 0), COALESCE(f.score, 0), COALESCE(f.yaw, 0), f.box_x, f.box_y, f.box_w, f.box_h,
               COALESCE(f.picture_width, 0), COALESCE(f.picture_height, 0),
               COALESCE(p.owner_person_id, p.suggestion_person_id), p.stranger_score IS NOT NULL AND p.owner_person_id IS NULL,
               CASE WHEN p.owner_person_id IS NULL THEN p.group_face_id END
        FROM ids
        JOIN faces AS f ON f.minnex_item_id = ids.id AND f.state = 'current' AND f.kind = 'person'
        LEFT JOIN face_people AS p ON p.face_id = f.id;
        """;
    foreach (var part in ImportDigestItems.ArrivingJsonParts(context))
    {
      cancellationToken.ThrowIfCancellationRequested();
      context.Read(connection =>
      {
        using var command = connection.CreateCommand();
        command.CommandText = facesSql;
        command.Parameters.AddWithValue("$ids", part);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          faceCount++;
          var strange = reader.GetInt64(11) != 0;
          if (strange)
          {
            setAside++;
            continue;
          }

          var person = reader.IsDBNull(10) ? null : reader.GetString(10);
          var group = reader.IsDBNull(12) ? null : reader.GetString(12);
          if (person is null && group is null)
          {
            continue;
          }

          faces.Add(new FaceRow(
              reader.GetString(0),
              reader.GetInt64(1) * reader.GetDouble(2) * (1 - Math.Min(1, Math.Abs(reader.GetDouble(3)))),
              new[] { reader.GetDouble(4), reader.GetDouble(5), reader.GetDouble(6), reader.GetDouble(7) },
              reader.GetInt32(8),
              reader.GetInt32(9),
              person,
              group));
        }
      });
    }

    var arrived = new HashSet<string>(StringComparer.Ordinal);
    if (faces.Count > 0 && assessments is not null)
    {
      foreach (var chunk in faces.Select(face => face.MinnexItemId).Distinct(StringComparer.Ordinal).Chunk(context.IdsPerRead))
      {
        cancellationToken.ThrowIfCancellationRequested();
        context.Read(connection =>
        {
          foreach (var pair in assessments.Read(connection, chunk))
          {
            if (pair.Value.Shown)
            {
              arrived.Add(pair.Key);
            }
          }
        });
      }
    }

    var shownFaces = faces.Where(face => arrived.Contains(face.MinnexItemId)).ToArray();
    var persons = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var chunk in shownFaces.Where(face => face.PersonId is not null).Select(face => face.PersonId!).Distinct(StringComparer.Ordinal).Chunk(context.IdsPerRead))
    {
      cancellationToken.ThrowIfCancellationRequested();
      context.Read(connection =>
      {
        foreach (var (id, name) in Persons(connection, chunk))
        {
          persons[id] = name;
        }
      });
    }
    var recognized = shownFaces
        .Where(face => face.PersonId is { } id && persons.ContainsKey(id))
        .GroupBy(face => face.PersonId!, StringComparer.Ordinal)
        .Select(group => (Id: group.Key, Faces: group.LongCount(), Photos: group.Select(face => face.MinnexItemId).Distinct(StringComparer.Ordinal).LongCount(), Best: Best(group)))
        .OrderByDescending(row => row.Photos).ThenBy(row => row.Id, StringComparer.Ordinal)
        .ToArray();
    var groups = shownFaces
        .Where(face => face.PersonId is null && face.GroupId is not null)
        .GroupBy(face => face.GroupId!, StringComparer.Ordinal)
        .Select(group => (Id: group.Key, Faces: group.LongCount(), Photos: group.Select(face => face.MinnexItemId).Distinct(StringComparer.Ordinal).LongCount(), Best: Best(group)))
        .OrderByDescending(row => row.Photos).ThenByDescending(row => row.Faces).ThenBy(row => row.Id, StringComparer.Ordinal)
        .ToArray();

    context.Digest["faces"] = new JsonObject
    {
      ["photosLooked"] = photosLooked,
      ["photosWithFaces"] = photosWithFaces,
      ["faces"] = faceCount,
      ["setAside"] = setAside,
      ["newGroupCount"] = (long)groups.Count(group => group.Photos >= NewGroupPhotos),
      ["recognizedCount"] = (long)recognized.Length,
      ["recognized"] = new JsonArray(recognized.Take(TopRecognized).Select(row => (JsonNode?)new JsonObject
      {
        ["personId"] = row.Id,
        ["name"] = persons[row.Id],
        ["faces"] = row.Faces,
        ["photos"] = row.Photos,
        ["face"] = ToJson(row.Best),
      }).ToArray()),
      ["groups"] = new JsonArray(groups.Take(TopGroups).Select(row => (JsonNode?)new JsonObject
      {
        ["groupId"] = row.Id,
        ["faces"] = row.Faces,
        ["photos"] = row.Photos,
        ["face"] = ToJson(row.Best),
      }).ToArray()),
    };
  }

  private static FaceRow Best(IEnumerable<FaceRow> faces) => faces.MaxBy(face => face.Quality)!;

  private static JsonObject ToJson(FaceRow face) => new()
  {
    ["minnexItemId"] = face.MinnexItemId,
    ["width"] = face.Width,
    ["height"] = face.Height,
    ["box"] = new JsonArray(face.Box.Select(value => (JsonNode?)Math.Round(value, 4)).ToArray()),
  };

  /// <summary>The named, active people that are not hidden, with their names.</summary>
  private static Dictionary<string, string> Persons(SqliteConnection connection, IReadOnlyCollection<string> personIds)
  {
    var persons = new Dictionary<string, string>(StringComparer.Ordinal);
    if (personIds.Count == 0)
    {
      return persons;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT p.id, p.name FROM json_each($ids) AS e JOIN persons AS p ON p.id = e.value
        WHERE COALESCE(p.hidden, 0) = 0 AND COALESCE(p.state, 'active') = 'active' AND p.merged_into_person_id IS NULL
          AND p.name IS NOT NULL AND trim(p.name) <> '';
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(personIds));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      persons[reader.GetString(0)] = reader.GetString(1);
    }

    return persons;
  }

  private sealed record FaceRow(string MinnexItemId, double Quality, double[] Box, int Width, int Height, string? PersonId, string? GroupId);
}

/// <summary>
/// The weather of an import's photos: <c>done</c> with an hour's or a day's weather, <c>waiting</c> for the weather
/// service (not looked up yet, or the service did not answer and it is tried again), and <c>without</c> a place or a
/// date to look up. Only when weather is on.
/// </summary>
internal sealed class WeatherImportDigestPart : IImportDigestPart
{
  /// <summary>Subtask counter written by <c>weather_from_cache</c> for photos settled with hour or day weather from cache.</summary>
  public const string FromCacheCounter = "weather_from_cache_hits";

  /// <summary>
  /// O(1) counter lookup for how many of the import's photos got hour or day weather from the cache stage,
  /// across the import and any resume/retry jobs. Reads <c>subtask_counts</c> without touching <c>job_subtask_items</c>.
  /// Binds <c>$counter</c>, <c>$stage</c>, and <c>$jobId</c>.
  /// </summary>
  internal const string FromCacheCount = """
      WITH target_jobs(id) AS (
        SELECT $jobId
        UNION
        SELECT id FROM jobs WHERE source_job_id = $jobId
      )
      SELECT COALESCE(SUM(c.total), 0)
      FROM target_jobs AS j
      CROSS JOIN job_subtasks AS s ON s.job_id = j.id AND s.stage_id = $stage
      CROSS JOIN subtask_counts AS c ON c.subtask_id = s.id AND c.counter = $counter AND c.label = '';
      """;

  public void Fill(ImportDigestContext context, CancellationToken cancellationToken)
  {
    var enabled = context.Read(connection =>
    {
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT EXISTS (SELECT 1 FROM library_settings WHERE key = 'weather.enabled' AND value = 'true');";
      return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    });
    if (!enabled)
    {
      return;
    }

    long done = 0, waiting = 0, without = 0;
    const string statesSql = ImportDigestItems.Ids + """
        SELECT
          COALESCE(SUM(w.state IN ('hour', 'day')), 0),
          COALESCE(SUM(w.state IN ('pending', 'unreachable')), 0),
          COALESCE(SUM(w.state IN ('no_date', 'rough_date', 'no_location', 'no_data')), 0)
        FROM ids LEFT JOIN item_weather AS w ON w.minnex_item_id = ids.id;
        """;
    foreach (var part in ImportDigestItems.JsonParts(context))
    {
      cancellationToken.ThrowIfCancellationRequested();
      context.Read(connection =>
      {
        using var command = connection.CreateCommand();
        command.CommandText = statesSql;
        command.Parameters.AddWithValue("$ids", part);
        using var reader = command.ExecuteReader();
        if (reader.Read())
        {
          done += reader.GetInt64(0);
          waiting += reader.GetInt64(1);
          without += reader.GetInt64(2);
        }
      });
    }

    var fromCache = context.Read(connection =>
    {
      using var command = connection.CreateCommand();
      command.CommandText = FromCacheCount;
      command.Parameters.AddWithValue("$counter", FromCacheCounter);
      command.Parameters.AddWithValue("$stage", StoryStageContracts.WeatherFromCacheStageId.Value);
      command.Parameters.AddWithValue("$jobId", context.JobId);
      return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    });
    context.Digest["weather"] = new JsonObject
    {
      ["done"] = done,
      ["waiting"] = waiting,
      ["without"] = without,
      ["fromCache"] = Math.Min(done, fromCache),
    };
  }
}
