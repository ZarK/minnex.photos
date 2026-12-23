using System.Text.Json;
using Microsoft.Data.Sqlite;
using Minnex.Photos.Sidecar.People;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Canonical life stages shared across Person page life-stage chips, Library age facets, and person-scoped
/// life-stage queries. For any person in a photo, exact age (<c>takenDate - born</c>) takes precedence when
/// both the photo's taken date and the person's birth date are known; otherwise falls back to continuous
/// <c>face_attributes.age_est</c> or coarse <c>face_attributes.age</c>.
/// </summary>
internal static class FaceLifeStages
{
  public sealed record StageDefinition(string Key, string Label, double MinYears, double? MaxYears);

  public static readonly IReadOnlyList<StageDefinition> Ordered = new StageDefinition[]
  {
    new("baby", "Baby", 0.0, 1.0),
    new("toddler", "Toddler", 1.0, 3.0),
    new("child", "Child", 3.0, 12.0),
    new("teen", "Teen", 12.0, 18.0),
    new("young_adult", "Young adult", 18.0, 35.0),
    new("adult", "Adult", 35.0, 65.0),
    new("senior", "65+", 65.0, null),
  };

  private static readonly HashSet<string> ValidKeys = new(Ordered.Select(stage => stage.Key), StringComparer.Ordinal);

  public static bool IsValid(string? key) => key is not null && ValidKeys.Contains(key);

  public static string? LabelOf(string? key) =>
      Ordered.FirstOrDefault(stage => string.Equals(stage.Key, key, StringComparison.Ordinal))?.Label;

  /// <summary>Maps a continuous age in years to one of the seven canonical life stages, or null if out of range.</summary>
  public static string? StageForAge(double ageYears)
  {
    if (!double.IsFinite(ageYears) || ageYears < -0.25)
    {
      return null;
    }

    if (ageYears < 1.0) return "baby";
    if (ageYears < 3.0) return "toddler";
    if (ageYears < 12.0) return "child";
    if (ageYears < 18.0) return "teen";
    if (ageYears < 35.0) return "young_adult";
    if (ageYears < 65.0) return "adult";
    return "senior";
  }

  /// <summary>Maps a stored coarse <c>face_attributes.age</c> class to one of the seven canonical life stages.</summary>
  public static string? StageForCoarse(string? coarseAge) => coarseAge switch
  {
    "baby" => "baby",
    "toddler" => "toddler",
    "child" => "child",
    "teen" => "teen",
    "adult" => "young_adult",
    "middle" => "adult",
    "senior" => "senior",
    _ => null,
  };

  /// <summary>
  /// Resolves the unified life stage for one person occurrence in a photo: exact age from taken date minus birth date
  /// when both are known (month-aware), falling back to continuous <paramref name="ageEst"/>, then coarse
  /// <paramref name="coarseAge"/>.
  /// </summary>
  public static string? ResolveStage(double? takenYearFrac, LifeDate? born, double? ageEst, string? coarseAge)
  {
    if (takenYearFrac is { } taken && born is { } b)
    {
      var bornFrac = b.IsYearOnly ? b.Year + 0.5 : b.Year + ((b.Month - 0.5) / 12.0);
      var exactAge = taken - bornFrac;
      if (exactAge >= -0.25 && exactAge <= 130.0)
      {
        return StageForAge(exactAge);
      }
    }

    if (ageEst is { } est && double.IsFinite(est) && est >= 0.0)
    {
      return StageForAge(est);
    }

    return StageForCoarse(coarseAge);
  }

  /// <summary>Indexed SQL that reads one person's active items and capture times without face-table fan-out.</summary>
  internal static string ReadPersonDatedItemsSql(bool hasTimeIntent) => $"""
      SELECT ip.minnex_item_id, m.ordinal, m.captured_at, m.captured_at_precision,
             {(hasTimeIntent ? "t.kind, t.local_datetime, t.date, t.precision, t.year, t.month" : "NULL, NULL, NULL, NULL, NULL, NULL")}
      FROM item_people AS ip INDEXED BY idx_item_people_person
      CROSS JOIN minnex_items AS m ON m.id = ip.minnex_item_id AND m.state = 'active'
      {(hasTimeIntent ? "LEFT JOIN item_capture_time_intent AS t ON t.minnex_item_id = m.id" : string.Empty)}
      WHERE ip.person_id = $personId;
      """;

  /// <summary>Indexed SQL that reads face age estimates owned exclusively by one person via <c>idx_face_people_owner</c>.</summary>
  internal const string ReadPersonFaceAttributesSql = """
      SELECT f.minnex_item_id, a.age_est, a.age, a.age_sd
      FROM face_people AS fp INDEXED BY idx_face_people_owner
      CROSS JOIN faces AS f ON f.id = fp.face_id AND f.state = 'current' AND f.kind = 'person'
      CROSS JOIN face_attributes AS a ON a.face_id = f.id
      WHERE fp.owner_person_id = $personId;
      """;

  /// <summary>
  /// Resolves the active non-veiled life stage per photo for a single person, using indexed lookups on
  /// <c>idx_item_people_person</c> and (only when needed) <c>idx_face_people_owner</c> with zero face-table fan-out.
  /// Returns a map from <c>minnex_item_id</c> to canonical stage key.
  /// </summary>
  public static Dictionary<string, string> ReadPersonItemStages(
      SqliteConnection connection,
      string personId,
      LifeDate? born,
      Func<string, bool>? isAllowedItem = null,
      CancellationToken cancellationToken = default)
  {
    var entries = ReadPersonItemStageEntries(connection, personId, born, isAllowedItem, cancellationToken);
    var result = new Dictionary<string, string>(entries.Count, StringComparer.Ordinal);
    foreach (var (itemId, entry) in entries)
    {
      result[itemId] = entry.Stage;
    }

    return result;
  }

  /// <summary>
  /// Resolves active <c>minnex_items.ordinal</c> sets grouped by canonical life stage for one active non-pet person
  /// in a single pass, honoring <paramref name="cancellationToken"/> and avoiding any extra ordinal lookup query.
  /// </summary>
  public static Dictionary<string, OrdinalBitmap> ReadPersonStageOrdinals(
      SqliteConnection connection,
      string personId,
      CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested();
    LifeDate? born = null;
    try
    {
      using (var cmd = connection.CreateCommand())
      {
        cmd.CommandText = "SELECT born FROM persons WHERE id = $id AND state = 'active' AND merged_into_person_id IS NULL AND COALESCE(kind, 'person') <> 'pet';";
        cmd.Parameters.AddWithValue("$id", personId);
        using var reg = cancellationToken.Register(() => CancelQuietly(cmd));
        using var r = cmd.ExecuteReader();
        if (!r.Read())
        {
          return new Dictionary<string, OrdinalBitmap>(StringComparer.Ordinal);
        }

        if (!r.IsDBNull(0))
        {
          born = LifeDate.Parse(r.GetString(0));
        }
      }
    }
    catch (SqliteException) when (cancellationToken.IsCancellationRequested)
    {
      cancellationToken.ThrowIfCancellationRequested();
      throw;
    }

    var entries = ReadPersonItemStageEntries(connection, personId, born, isAllowedItem: null, cancellationToken);
    var buckets = new Dictionary<string, List<int>>(StringComparer.Ordinal);
    foreach (var (_, entry) in entries)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (!buckets.TryGetValue(entry.Stage, out var list))
      {
        list = new List<int>();
        buckets[entry.Stage] = list;
      }

      list.Add(entry.Ordinal);
    }

    var bitmaps = new Dictionary<string, OrdinalBitmap>(buckets.Count, StringComparer.Ordinal);
    foreach (var (stage, ordinals) in buckets)
    {
      bitmaps[stage] = OrdinalBitmap.FromUnsorted(ordinals);
    }

    return bitmaps;
  }

  private static Dictionary<string, (string Stage, int Ordinal)> ReadPersonItemStageEntries(
      SqliteConnection connection,
      string personId,
      LifeDate? born,
      Func<string, bool>? isAllowedItem,
      CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    if (!TableExists(connection, "item_people"))
    {
      return new Dictionary<string, (string, int)>(StringComparer.Ordinal);
    }

    var resolved = new Dictionary<string, (string Stage, int Ordinal)>(StringComparer.Ordinal);
    var unresolved = new Dictionary<string, (int Ordinal, double? TakenYear)>(StringComparer.Ordinal);
    var hasTimeIntent = TableExists(connection, "item_capture_time_intent");

    try
    {
      using (var command = connection.CreateCommand())
      {
        command.CommandText = ReadPersonDatedItemsSql(hasTimeIntent);
        command.Parameters.AddWithValue("$personId", personId);
        using var reg = cancellationToken.Register(() => CancelQuietly(command));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          cancellationToken.ThrowIfCancellationRequested();
          var itemId = reader.GetString(0);
          if (isAllowedItem is not null && !isAllowedItem(itemId))
          {
            continue;
          }

          var ordinal = reader.GetInt32(1);
          var takenYear = EmpiricalAgeCalibration.ResolveDatedYear(
              reader.IsDBNull(2) ? null : reader.GetString(2),
              reader.IsDBNull(3) ? null : reader.GetString(3),
              reader.IsDBNull(4) ? null : reader.GetString(4),
              reader.IsDBNull(5) ? null : reader.GetString(5),
              reader.IsDBNull(6) ? null : reader.GetString(6),
              reader.IsDBNull(7) ? null : reader.GetString(7),
              reader.IsDBNull(8) ? null : reader.GetInt32(8),
              reader.IsDBNull(9) ? null : reader.GetInt32(9));

          if (born is not null && takenYear is not null)
          {
            var exactStage = ResolveStage(takenYear, born, null, null);
            if (exactStage is not null)
            {
              resolved[itemId] = (exactStage, ordinal);
              continue;
            }
          }

          unresolved[itemId] = (ordinal, takenYear);
        }
      }

      // Only read this person's own face_attributes when at least one item could not be resolved from exact (taken - born).
      if (unresolved.Count > 0 && TableExists(connection, "face_people") && TableExists(connection, "faces") && TableExists(connection, "face_attributes"))
      {
        var bestFallback = new Dictionary<string, (string Stage, int Ordinal, double QualityRank)>(StringComparer.Ordinal);
        using var command = connection.CreateCommand();
        command.CommandText = ReadPersonFaceAttributesSql;
        command.Parameters.AddWithValue("$personId", personId);
        using var reg = cancellationToken.Register(() => CancelQuietly(command));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          cancellationToken.ThrowIfCancellationRequested();
          var itemId = reader.GetString(0);
          if (!unresolved.TryGetValue(itemId, out var pending))
          {
            continue;
          }

          double? ageEst = reader.IsDBNull(1) ? null : reader.GetDouble(1);
          var coarseAge = reader.IsDBNull(2) ? null : reader.GetString(2);
          double? ageSd = reader.IsDBNull(3) ? null : reader.GetDouble(3);
          var stage = ResolveStage(pending.TakenYear, born, ageEst, coarseAge);
          if (stage is null)
          {
            continue;
          }

          var rank = ageEst is not null
              ? 500.0 - Math.Min(100.0, ageSd ?? 20.0)
              : 100.0;
          if (!bestFallback.TryGetValue(itemId, out var prev) || rank > prev.QualityRank)
          {
            bestFallback[itemId] = (stage, pending.Ordinal, rank);
          }
        }

        foreach (var (itemId, entry) in bestFallback)
        {
          resolved[itemId] = (entry.Stage, entry.Ordinal);
        }
      }
    }
    catch (SqliteException) when (cancellationToken.IsCancellationRequested)
    {
      cancellationToken.ThrowIfCancellationRequested();
      throw;
    }

    return resolved;
  }

  private static void CancelQuietly(SqliteCommand command)
  {
    try
    {
      command.Cancel();
    }
    catch (ObjectDisposedException)
    {
    }
    catch (InvalidOperationException)
    {
    }
  }

  private static bool TableExists(SqliteConnection connection, string table)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
    command.Parameters.AddWithValue("$name", table);
    return command.ExecuteScalar() is long found && found == 1;
  }
}
