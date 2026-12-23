using System.Globalization;
using Minnex.Photos.Sidecar.People;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A person of the registry as learning and the people queries read it.</summary>
internal sealed record PersonRecord(
    string Id,
    string? Name,
    string? State,
    string? MergedInto,
    string? Born,
    string? Died,
    bool Hidden,
    bool Favourite,
    string? Sex,
    string? PortraitFaceId,
    string CreatedBy,
    string? Kind = null,
    string? Species = null)
{
  /// <summary>A pet: it owns animal faces of every detected species; its species ranks it for faces of that species.</summary>
  public bool IsPet => Kind == "pet";

  /// <summary>
  /// A person of the person kind, not merged into another and not removed; a row whose creation was undone has no
  /// state. The people lists, the family, the circles and "Which one is you?" read only active persons.
  /// </summary>
  public bool Active => Exists && !IsPet;

  /// <summary>Not merged into another and not removed, pet or person.</summary>
  public bool Exists => State == "active" && MergedInto is null;

  /// <summary>
  /// The person as learning sees them: learnable when they exist, a person for people's faces and a pet, with or
  /// without a species, for animal faces; a pet's species is the set of a cat or a dog, or null.
  /// </summary>
  public LearningPerson Learning => new(Exists, LifeDate.Parse(Born), LifeDate.Parse(Died), IsPet, IsPet ? FaceSets.OfSpecies(Species) : null);
}

/// <summary>The user's answer about one face, as stored.</summary>
internal sealed record FaceAnswerRow(string? Answer, string? PersonId, bool AskAgain);

/// <summary>A face the user drew: its minnex item (aliases resolved) and box.</summary>
internal sealed record DrawnFaceRow(string FaceId, string MinnexItemId, FaceBox Box);

/// <summary>
/// What learning needs of a minnex item: its capture time as local wall-clock time, its capture second, its shape,
/// whether the user marked it as a collage, its resolved capture surface (collage, print, screen, or none), whether
/// its resolved minnex item is active, the active id it resolves to, and whether its shown revision already has a
/// stored thumbnail that portraits and face review can show.
/// </summary>
internal sealed record ItemFacts(
    DateTime? CaptureTime,
    long? CaptureSecond,
    double? AspectRatio,
    bool Collage = false,
    bool Active = true,
    string? ResolvedId = null,
    bool HasThumbnail = true,
    CaptureSurface Surface = CaptureSurface.None,
    bool ReliableCaptureTime = true,
    float Lightness = float.NaN,
    float PickScore = float.NaN);

/// <summary>A name the engine gave a face, as stored.</summary>
internal sealed record AutomaticNameRow(string FaceId, string PersonId, string Rule, float Likeness, float Margin, int Pass);

/// <summary>Reads what face learning starts from: persons, face intent, drawn faces, minnex item facts, calibration and automatic names.</summary>
internal static class PeopleInputs
{
  /// <summary>How many merges a person reference follows before it counts as broken.</summary>
  public const int MaxMergeSteps = 20;

  public static Dictionary<string, PersonRecord> ReadPersons(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, name, state, merged_into_person_id, born, died, hidden, favourite, sex, portrait_face_id, created_by, kind, species
        FROM persons ORDER BY created_at, id;
        """;
    var persons = new Dictionary<string, PersonRecord>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var person = ReadPerson(reader);
      persons[person.Id] = person;
    }

    return persons;
  }

  public static PersonRecord? ReadPerson(SqliteConnection connection, string personId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, name, state, merged_into_person_id, born, died, hidden, favourite, sex, portrait_face_id, created_by, kind, species
        FROM persons WHERE id = $id;
        """;
    command.Parameters.AddWithValue("$id", personId);
    using var reader = command.ExecuteReader();
    return reader.Read() ? ReadPerson(reader) : null;
  }

  /// <summary>The person an id stands for now, through merges; null for an unknown id or a chain too long.</summary>
  public static string? Resolve(IReadOnlyDictionary<string, PersonRecord> persons, string? personId)
  {
    var current = personId;
    for (var step = 0; current is not null && step <= MaxMergeSteps; step++)
    {
      if (!persons.TryGetValue(current, out var person))
      {
        return null;
      }

      if (person.MergedInto is null)
      {
        return current;
      }

      current = person.MergedInto;
    }

    return null;
  }

  public static Dictionary<string, FaceAnswerRow> ReadAnswers(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT face_id, answer, person_id, ask_again FROM face_answers;";
    var answers = new Dictionary<string, FaceAnswerRow>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      answers[reader.GetString(0)] = new FaceAnswerRow(
          reader.IsDBNull(1) ? null : reader.GetString(1),
          reader.IsDBNull(2) ? null : reader.GetString(2),
          !reader.IsDBNull(3) && reader.GetInt64(3) == 1);
    }

    return answers;
  }

  public static FaceAnswerRow? ReadAnswer(SqliteConnection connection, string faceId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT answer, person_id, ask_again FROM face_answers WHERE face_id = $id;";
    command.Parameters.AddWithValue("$id", faceId);
    using var reader = command.ExecuteReader();
    return reader.Read()
        ? new FaceAnswerRow(reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), !reader.IsDBNull(2) && reader.GetInt64(2) == 1)
        : null;
  }

  /// <summary>The photos the user put with pets, with the photo each is now through merges, of photos in the library.</summary>
  public static List<(string PetId, string MinnexItemId)> ReadPetPhotos(SqliteConnection connection, string? minnexItemId = null)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT pp.pet_id, m.id
        FROM pet_photos AS pp
        JOIN minnex_items AS m ON m.id = COALESCE((SELECT a.minnex_item_id FROM minnex_item_aliases AS a WHERE a.alias_id = pp.minnex_item_id), pp.minnex_item_id)
        WHERE m.state = 'active' {(minnexItemId is null ? string.Empty : "AND m.id = $item")}
        ORDER BY pp.pet_id, m.id;
        """;
    if (minnexItemId is not null)
    {
      command.Parameters.AddWithValue("$item", minnexItemId);
    }

    return Pairs(command);
  }

  /// <summary>
  /// The photos the user took out of a pet (the newest change of the photo's place with the pet took it out), with
  /// aliases resolved; of one minnex item when one is given.
  /// </summary>
  public static List<(string PetId, string MinnexItemId)> ReadPhotosTakenOutOfPets(SqliteConnection connection, string? minnexItemId = null)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT c.target_id, COALESCE((SELECT a.minnex_item_id FROM minnex_item_aliases AS a WHERE a.alias_id = c.target_id2), c.target_id2) AS item
        FROM intent_changes AS c
        WHERE c.target_kind = 'person' AND c.field = 'photo' AND c.target_id2 IS NOT NULL AND c.after IS NULL
          AND c.rowid = (SELECT MAX(n.rowid) FROM intent_changes AS n
                         WHERE n.target_kind = 'person' AND n.target_id = c.target_id AND n.field = 'photo' AND n.target_id2 = c.target_id2)
          {(minnexItemId is null ? string.Empty : "AND item = $item")}
        ORDER BY c.target_id, item;
        """;
    if (minnexItemId is not null)
    {
      command.Parameters.AddWithValue("$item", minnexItemId);
    }

    return Pairs(command);
  }

  public static List<(string FaceId, string PersonId)> ReadRejections(SqliteConnection connection) =>
      Pairs(connection, "SELECT face_id, person_id FROM face_person_rejections;");

  public static List<(string A, string B)> ReadPairsApart(SqliteConnection connection) =>
      Pairs(connection, "SELECT face_a_id, face_b_id FROM face_pairs_apart;");

  public static bool Exists(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    return command.ExecuteScalar() is not null and not DBNull;
  }

  /// <summary>
  /// Every face the user drew, in the minnex item it is in now; a face in a photo taken out of the library (removed, or
  /// an import undone) is left out, so the photo no longer counts for anyone.
  /// </summary>
  public static List<DrawnFaceRow> ReadDrawnFaces(SqliteConnection connection, string? faceId = null)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT f.id, m.id, f.box_x, f.box_y, f.box_w, f.box_h
        FROM faces AS f
        JOIN minnex_items AS m ON m.id = COALESCE((SELECT a.minnex_item_id FROM minnex_item_aliases AS a WHERE a.alias_id = f.minnex_item_id), f.minnex_item_id)
        WHERE f.detection_source = 'manual' AND m.state = 'active' {(faceId is null ? string.Empty : "AND f.id = $id")}
        ORDER BY f.ordinal;
        """;
    if (faceId is not null)
    {
      command.Parameters.AddWithValue("$id", faceId);
    }

    var faces = new List<DrawnFaceRow>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      faces.Add(new DrawnFaceRow(reader.GetString(0), reader.GetString(1), new FaceBox(reader.GetDouble(2), reader.GetDouble(3), reader.GetDouble(4), reader.GetDouble(5))));
    }

    return faces;
  }

  /// <summary>Whether automatic naming is on: the library setting, on unless the user turned it off.</summary>
  public static bool ReadAutomaticNaming(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT value FROM library_settings WHERE key = $key;";
    command.Parameters.AddWithValue("$key", IntentSettings.AutoNaming);
    return command.ExecuteScalar() is not string value || System.Text.Json.JsonDocument.Parse(value).RootElement.GetString() != "off";
  }

  /// <summary>The person who is the user, when the library says so.</summary>
  public static string? ReadMe(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT value FROM library_settings WHERE key = $key;";
    command.Parameters.AddWithValue("$key", IntentSettings.Me);
    return command.ExecuteScalar() is string value ? System.Text.Json.JsonDocument.Parse(value).RootElement.GetString() : null;
  }

  /// <summary>
  /// The facts of minnex items: the capture time the user gave, else the merged one, as local
  /// wall-clock time when it is known to the day; the capture second when the time is a real moment
  /// (not a stand-in); the aspect ratio; and the capture surface (collage, detected print/screen,
  /// or print for undated scans so lifespan checks never block deceased relatives on scanned prints).
  /// </summary>
  public static Dictionary<string, ItemFacts> ReadItemFacts(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    var facts = new Dictionary<string, ItemFacts>(minnexItemIds.Count, StringComparer.Ordinal);
    if (minnexItemIds.Count == 0)
    {
      return facts;
    }

    var hasImageReadings = TableExists(connection, "image_readings");
    var hasCaptureProfiles = TableExists(connection, "capture_profiles");
    var hasScanIntent = TableExists(connection, "item_scan_intent");
    var hasScanRejections = TableExists(connection, "item_scan_rejections");
    var hasColorProfiles = TableExists(connection, "color_profiles");
    var hasPickScores = TableExists(connection, "pick_scores");

    var scanExpr = (hasCaptureProfiles, hasScanIntent) switch
    {
      (true, true) => "((cp.origin_kind = 'scan' OR cp.source_kind = 'scan' OR si.minnex_item_id IS NOT NULL)" + (hasScanRejections ? " AND sr.minnex_item_id IS NULL)" : ")"),
      (true, false) => "((cp.origin_kind = 'scan' OR cp.source_kind = 'scan')" + (hasScanRejections ? " AND sr.minnex_item_id IS NULL)" : ")"),
      (false, true) => "(si.minnex_item_id IS NOT NULL" + (hasScanRejections ? " AND sr.minnex_item_id IS NULL)" : ")"),
      (false, false) => "0",
    };

    var sql = $"""
        WITH wanted(id) AS (SELECT DISTINCT value FROM json_each($ids))
        SELECT w.id, m.captured_at, m.captured_at_precision, m.aspect_ratio, t.kind, t.local_datetime, t.date, k.minnex_item_id IS NOT NULL, m.state, m.id,
               EXISTS (
                 SELECT 1 FROM thumbnail_artifacts AS ta
                 WHERE ta.revision_id = m.shown_revision_id AND ta.size_tier IN ('large', 'medium')
               )
               OR EXISTS (
                 SELECT 1 FROM faces AS f
                 JOIN thumbnail_artifacts AS fta ON fta.revision_id = f.revision_id AND fta.size_tier IN ('large', 'medium')
                 WHERE f.minnex_item_id IN (w.id, m.id) AND f.state = 'current'
               ),
               {(hasImageReadings ? "ir.surface_kind" : "NULL")},
               {scanExpr},
               m.camera_make,
               m.camera_model,
               {(hasCaptureProfiles ? "COALESCE(cp.camera_data, 0)" : "0")},
               {(hasColorProfiles ? "col.brightness" : "NULL")},
               {(hasPickScores ? "ps.pick_score" : "NULL")}
        FROM wanted AS w
        LEFT JOIN minnex_item_aliases AS a ON a.alias_id = w.id
        JOIN minnex_items AS m ON m.id = COALESCE(a.minnex_item_id, w.id)
        LEFT JOIN item_capture_time_intent AS t ON t.minnex_item_id = m.id
        LEFT JOIN item_collage_intent AS k ON k.minnex_item_id = m.id
        {(hasImageReadings ? "LEFT JOIN image_readings AS ir ON ir.minnex_item_id = m.id" : string.Empty)}
        {(hasCaptureProfiles ? "LEFT JOIN capture_profiles AS cp ON cp.revision_id = m.shown_revision_id" : string.Empty)}
        {(hasScanIntent ? "LEFT JOIN item_scan_intent AS si ON si.minnex_item_id = m.id" : string.Empty)}
        {(hasScanRejections ? "LEFT JOIN item_scan_rejections AS sr ON sr.minnex_item_id = m.id" : string.Empty)}
        {(hasColorProfiles ? "LEFT JOIN color_profiles AS col ON col.minnex_item_id = m.id" : string.Empty)}
        {(hasPickScores ? "LEFT JOIN pick_scores AS ps ON ps.minnex_item_id = m.id" : string.Empty)};
        """;

    foreach (var chunk in minnexItemIds.Chunk(20_000))
    {
      using var command = connection.CreateCommand();
      command.CommandText = sql;
      command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(chunk));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var captured = reader.IsDBNull(1) ? null : reader.GetString(1);
        var precision = reader.IsDBNull(2) ? null : reader.GetString(2);
        var intent = reader.IsDBNull(4) ? null : reader.GetString(4);
        var collage = reader.GetBoolean(7);
        var surfaceKind = reader.IsDBNull(11) ? null : reader.GetString(11);
        var isScan = !reader.IsDBNull(12) && reader.GetInt64(12) != 0;
        var hasExplicitExactDate = intent is "datetime" or "date" or "date_kept";
        var isUndatedScan = isScan && !hasExplicitExactDate;

        DateTime? time;
        long? second = null;
        if (isUndatedScan)
        {
          // An undated scan's file timestamp records when it was scanned, not when the picture was taken.
          time = null;
        }
        else
        {
          switch (intent)
          {
            case "datetime":
              time = ParseLocal(reader.GetString(5));
              second = time?.Ticks / TimeSpan.TicksPerSecond;
              break;
            case "date":
              time = ParseLocal(reader.GetString(6));
              break;
            case "date_kept":
              time = ParseLocal(captured) is { } kept ? kept.Date : null;
              break;
            case "rough":
              time = null;
              break;
            default:
              time = precision is "datetime" or "date" ? ParseLocal(captured) : null;
              if (precision == "datetime" && time is { } moment && !StandInTimes.IsStandIn(captured, captured))
              {
                second = moment.Ticks / TimeSpan.TicksPerSecond;
              }

              if (precision == "date" && time is { } day)
              {
                time = day.Date;
              }

              break;
          }
        }

        var surface = collage ? CaptureSurface.Collage
            : surfaceKind == "print" ? CaptureSurface.Print
            : surfaceKind == "screen" ? CaptureSurface.Screen
            : isUndatedScan ? CaptureSurface.Print
            : CaptureSurface.None;
        var hasCameraMake = !reader.IsDBNull(13) && !string.IsNullOrWhiteSpace(reader.GetString(13));
        var hasCameraModel = !reader.IsDBNull(14) && !string.IsNullOrWhiteSpace(reader.GetString(14));
        var hasCameraData = !reader.IsDBNull(15) && reader.GetInt64(15) != 0;
        var reliableCaptureTime = surface == CaptureSurface.None
            && time is not null
            && (hasExplicitExactDate || (precision == "datetime" && second is not null && (hasCameraData || hasCameraMake || hasCameraModel)));

        facts[reader.GetString(0)] = new ItemFacts(
            time,
            second,
            reader.IsDBNull(3) ? null : reader.GetDouble(3),
            collage,
            Active: reader.GetString(8) == "active",
            ResolvedId: reader.GetString(9),
            HasThumbnail: reader.GetBoolean(10),
            Surface: surface,
            ReliableCaptureTime: reliableCaptureTime,
            Lightness: reader.IsDBNull(16) ? float.NaN : (float)reader.GetDouble(16),
            PickScore: reader.IsDBNull(17) ? float.NaN : (float)reader.GetDouble(17));
      }
    }

    return facts;
  }

  /// <summary>Reads stored continuous face age estimates and Tier 2 model flags for <paramref name="faceIds"/> via PK lookups.</summary>
  public static Dictionary<string, (float AgeEst, float AgeSd, bool IsTier2)> ReadFaceAges(
      SqliteConnection connection,
      IReadOnlyCollection<string> faceIds)
  {
    var result = new Dictionary<string, (float AgeEst, float AgeSd, bool IsTier2)>(StringComparer.Ordinal);
    if (faceIds.Count == 0 || !TableExists(connection, "face_attributes"))
    {
      return result;
    }

    const string sql = """
        SELECT a.face_id, a.model, a.age_est, a.age_sd
        FROM json_each($ids) AS wanted
        CROSS JOIN face_attributes AS a ON a.face_id = wanted.value
        WHERE a.age_est IS NOT NULL AND a.age_sd IS NOT NULL;
        """;

    foreach (var chunk in faceIds.Chunk(20_000))
    {
      using var command = connection.CreateCommand();
      command.CommandText = sql;
      command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(chunk));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var est = (float)reader.GetDouble(2);
        var sd = (float)reader.GetDouble(3);
        if (float.IsFinite(est) && est >= 0f && float.IsFinite(sd) && sd > 0f)
        {
          var model = reader.IsDBNull(1) ? null : reader.GetString(1);
          result[reader.GetString(0)] = (est, sd, EmpiricalAgeCalibration.IsTier2AgeModel(model));
        }
      }
    }

    return result;
  }

  internal const string ReadFaceExpressionsQualitySql = """
      SELECT e.face_id, e.state, e.blink_left, e.blink_right, e.smile, e.sideways, e.up, e.turn, e.tilt
      FROM json_each($ids) AS wanted
      CROSS JOIN face_expressions AS e ON e.face_id = wanted.value;
      """;

  internal const string ReadFaceEyewearQualitySql = """
      SELECT a.face_id, a.eyewear
      FROM json_each($ids) AS wanted
      CROSS JOIN face_attributes AS a ON a.face_id = wanted.value
      WHERE a.eyewear IS NOT NULL;
      """;

  /// <summary>Reads stored expression and eyewear visual quality signals for <paramref name="faceIds"/> via PK lookups.</summary>
  public static Dictionary<string, FaceVisualQuality> ReadFaceVisualQuality(
      SqliteConnection connection,
      IReadOnlyCollection<string> faceIds)
  {
    var result = new Dictionary<string, FaceVisualQuality>(StringComparer.Ordinal);
    if (faceIds.Count == 0)
    {
      return result;
    }

    if (TableExists(connection, "face_expressions"))
    {
      foreach (var chunk in faceIds.Chunk(20_000))
      {
        using var command = connection.CreateCommand();
        command.CommandText = ReadFaceExpressionsQualitySql;
        command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(chunk));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          var faceId = reader.GetString(0);
          var state = reader.GetString(1);
          if (state == ReadFacesStageExecutor.FaceRead
              && !reader.IsDBNull(2) && !reader.IsDBNull(3) && !reader.IsDBNull(4)
              && !reader.IsDBNull(5) && !reader.IsDBNull(6) && !reader.IsDBNull(7) && !reader.IsDBNull(8))
          {
            var look = ExpressionLook.From(new ExpressionReading(
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                reader.GetInt32(8)));
            result[faceId] = new FaceVisualQuality(true, false, (float)look.Eyes, (float)look.Smile, (float)look.Look, false);
          }
          else
          {
            result[faceId] = new FaceVisualQuality(true, true, 0f, 0f, 0f, false);
          }
        }
      }
    }

    if (TableExists(connection, "face_attributes"))
    {
      foreach (var chunk in faceIds.Chunk(20_000))
      {
        using var command = connection.CreateCommand();
        command.CommandText = ReadFaceEyewearQualitySql;
        command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(chunk));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          if (!string.Equals(reader.GetString(1), "sunglasses", StringComparison.OrdinalIgnoreCase))
          {
            continue;
          }

          var faceId = reader.GetString(0);
          result[faceId] = result.TryGetValue(faceId, out var existing)
              ? existing with { Sunglasses = true }
              : new FaceVisualQuality(false, false, 0f, 0f, 0f, true);
        }
      }
    }

    return result;
  }

  private static bool TableExists(SqliteConnection connection, string table)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
    command.Parameters.AddWithValue("$name", table);
    return command.ExecuteScalar() is long found && found == 1;
  }

  /// <summary>The newest rowid written to <c>thumbnail_artifacts</c>, or 0 when none are stored.</summary>
  public static long ReadThumbnailStamp(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE(MAX(rowid), 0) FROM thumbnail_artifacts;";
    return command.ExecuteScalar() is long stamp ? stamp : 0;
  }

  /// <summary>The minnex item ids in <paramref name="chunk"/> whose shown revision now has a large or medium thumbnail.</summary>
  public static HashSet<string> ReadItemsWithThumbnails(SqliteConnection connection, IReadOnlyList<string> chunk)
  {
    var found = new HashSet<string>(StringComparer.Ordinal);
    if (chunk.Count == 0)
    {
      return found;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        WITH wanted(id) AS (SELECT DISTINCT value FROM json_each($ids))
        SELECT w.id
        FROM wanted AS w
        LEFT JOIN minnex_item_aliases AS a ON a.alias_id = w.id
        JOIN minnex_items AS m ON m.id = COALESCE(a.minnex_item_id, w.id)
        WHERE EXISTS (
          SELECT 1 FROM thumbnail_artifacts AS ta
          WHERE ta.revision_id = m.shown_revision_id AND ta.size_tier IN ('large', 'medium')
        )
        OR EXISTS (
          SELECT 1 FROM faces AS f
          JOIN thumbnail_artifacts AS fta ON fta.revision_id = f.revision_id AND fta.size_tier IN ('large', 'medium')
          WHERE f.minnex_item_id IN (w.id, m.id) AND f.state = 'current'
        );
        """;
    command.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(chunk));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      found.Add(reader.GetString(0));
    }

    return found;
  }

  /// <summary>The calibration stored for an embedding model, or null.</summary>
  public static (FaceCalibrationResult Result, int ReferenceFaces)? ReadCalibration(SqliteConnection connection, string model)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT link, average, same_person_pairs, different_person_pairs, reference_faces FROM face_calibration WHERE model = $model;";
    command.Parameters.AddWithValue("$model", model);
    using var reader = command.ExecuteReader();
    return reader.Read()
        ? (new FaceCalibrationResult((float)reader.GetDouble(0), (float)reader.GetDouble(1), reader.GetInt64(2), reader.GetInt64(3)), reader.GetInt32(4))
        : null;
  }

  public static List<AutomaticNameRow> ReadAutomaticNames(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT face_id, person_id, rule, likeness, margin, pass FROM face_automatic_names;";
    var names = new List<AutomaticNameRow>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      names.Add(new AutomaticNameRow(reader.GetString(0), reader.GetString(1), reader.GetString(2), (float)reader.GetDouble(3), (float)reader.GetDouble(4), reader.GetInt32(5)));
    }

    return names;
  }

  /// <summary>The newest intent change set, where following the change feed starts.</summary>
  public static long ReadIntentCursor(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE(MAX(rowid), 0) FROM intent_change_sets;";
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  /// <summary>Local wall-clock time from an ISO value: the date and time as written, without the offset.</summary>
  public static DateTime? ParseLocal(string? value)
  {
    if (string.IsNullOrEmpty(value) || value.Length < 10)
    {
      return null;
    }

    var text = value.Length >= 19 ? value[..19] : value[..10];
    return DateTime.TryParseExact(text, text.Length == 19 ? "yyyy-MM-dd'T'HH:mm:ss" : "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
        ? parsed
        : null;
  }

  private static PersonRecord ReadPerson(SqliteDataReader reader) => new(
      reader.GetString(0),
      reader.IsDBNull(1) ? null : reader.GetString(1),
      reader.IsDBNull(2) ? null : reader.GetString(2),
      reader.IsDBNull(3) ? null : reader.GetString(3),
      reader.IsDBNull(4) ? null : reader.GetString(4),
      reader.IsDBNull(5) ? null : reader.GetString(5),
      !reader.IsDBNull(6) && reader.GetInt64(6) == 1,
      !reader.IsDBNull(7) && reader.GetInt64(7) == 1,
      reader.IsDBNull(8) ? null : reader.GetString(8),
      reader.IsDBNull(9) ? null : reader.GetString(9),
      reader.GetString(10),
      reader.IsDBNull(11) ? null : reader.GetString(11),
      reader.IsDBNull(12) ? null : reader.GetString(12));

  private static List<(string, string)> Pairs(SqliteConnection connection, string sql)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    return Pairs(command);
  }

  private static List<(string, string)> Pairs(SqliteCommand command)
  {
    var pairs = new List<(string, string)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      pairs.Add((reader.GetString(0), reader.GetString(1)));
    }

    return pairs;
  }
}
