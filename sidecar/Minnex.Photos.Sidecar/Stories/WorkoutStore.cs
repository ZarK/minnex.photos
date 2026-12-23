using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>A stored workout source with the workout it was placed in.</summary>
internal sealed record StoredWorkoutSource(WorkoutSource Source, string? ActivityId);

/// <summary>The rows of <c>activity_sources</c>: one per workout export, with both route tiers as BLOBs.</summary>
internal static class WorkoutSourceRows
{
  private const string SelectColumns = """
      SELECT source_key, format, name, app_label, sport, start_utc, end_utc, utc_offset_minutes, numbers, energy_kcal, point_count,
             route_full, route_simplified, activity_id, file_key, origin, offset_source, external_ids, device, recording, stated
      FROM activity_sources
      """;

  /// <summary>Inserts or replaces a source; the workout it was placed in stays.</summary>
  public static void Upsert(SqliteCommand command, WorkoutSource source)
  {
    var numbers = source.Numbers;
    var traits = source.Traits;
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO activity_sources (source_key, file_key, format, origin, name, app_label, sport, start_utc, end_utc, utc_offset_minutes, offset_source,
            external_ids, device, recording, numbers, stated, energy_kcal, point_count, route_full, route_simplified)
        VALUES ($key, $file, $format, $origin, $name, $app, $sport, $start, $end, $offset, $offsetSource, $externalIds, $device, $recording, $numbers,
            $stated, $energy, $points, $full, $simplified)
        ON CONFLICT (source_key) DO UPDATE SET file_key = excluded.file_key, format = excluded.format, origin = excluded.origin, name = excluded.name,
            app_label = excluded.app_label, sport = excluded.sport, start_utc = excluded.start_utc, end_utc = excluded.end_utc,
            utc_offset_minutes = excluded.utc_offset_minutes, offset_source = excluded.offset_source, external_ids = excluded.external_ids,
            device = excluded.device, recording = excluded.recording, numbers = excluded.numbers, stated = excluded.stated,
            energy_kcal = excluded.energy_kcal, point_count = excluded.point_count, route_full = excluded.route_full,
            route_simplified = excluded.route_simplified;
        """;
    command.Parameters.AddWithValue("$key", source.SourceKey);
    command.Parameters.AddWithValue("$file", traits.FileKey);
    command.Parameters.AddWithValue("$format", TrackFiles.NameOf(source.Format));
    command.Parameters.AddWithValue("$origin", OriginName(traits.Origin));
    command.Parameters.AddWithValue("$name", source.Name);
    command.Parameters.AddWithValue("$app", source.AppLabel);
    command.Parameters.AddWithValue("$sport", numbers.Sport);
    command.Parameters.AddWithValue("$start", StoryTimes.Utc(numbers.StartUtc));
    command.Parameters.AddWithValue("$end", StoryTimes.Utc(numbers.EndUtc));
    command.Parameters.AddWithValue("$offset", source.OffsetMinutes);
    command.Parameters.AddWithValue("$offsetSource", OffsetName(traits.OffsetSource));
    command.Parameters.AddWithValue("$externalIds", JsonSerializer.Serialize(traits.ExternalIds));
    command.Parameters.AddWithValue("$device", (object?)traits.Device ?? DBNull.Value);
    command.Parameters.AddWithValue("$recording", (object?)traits.Recording ?? DBNull.Value);
    command.Parameters.AddWithValue("$numbers", NumbersJson(numbers));
    command.Parameters.AddWithValue("$stated", StatedJson(traits));
    command.Parameters.AddWithValue("$energy", (object?)source.EnergyKcal ?? DBNull.Value);
    command.Parameters.AddWithValue("$points", numbers.PointCount);
    command.Parameters.AddWithValue("$full", numbers.FullRoute.Count > 0 ? WorkoutRouteBlob.Encode(numbers.FullRoute) : DBNull.Value);
    command.Parameters.AddWithValue("$simplified", numbers.SimplifiedRoute.Count > 0 ? WorkoutRouteBlob.Encode(numbers.SimplifiedRoute) : DBNull.Value);
    command.ExecuteNonQuery();
  }

  /// <summary>Every stored source with its routes decoded.</summary>
  public static IReadOnlyList<StoredWorkoutSource> LoadAll(SqliteConnection connection, CancellationToken cancellationToken) =>
      Read(connection, $"{SelectColumns} ORDER BY source_key;", null, cancellationToken);

  /// <summary>The sources that start within one of the spans (UTC, both ends included).</summary>
  public static IReadOnlyList<StoredWorkoutSource> LoadStartingIn(SqliteConnection connection, IReadOnlyList<(DateTime From, DateTime To)> spans, CancellationToken cancellationToken)
  {
    var sources = new List<StoredWorkoutSource>();
    foreach (var (from, to) in spans)
    {
      sources.AddRange(Read(
          connection,
          $"{SelectColumns} WHERE start_utc >= $from AND start_utc <= $to;",
          command =>
          {
            command.Parameters.AddWithValue("$from", StoryTimes.Utc(from));
            command.Parameters.AddWithValue("$to", StoryTimes.Utc(to));
          },
          cancellationToken));
    }

    return sources;
  }

  /// <summary>The sources placed in any of the workouts.</summary>
  public static IReadOnlyList<StoredWorkoutSource> LoadOf(SqliteConnection connection, IReadOnlyCollection<string> activityIds, CancellationToken cancellationToken) =>
      activityIds.Count == 0
          ? []
          : Read(
              connection,
              $"{SelectColumns} WHERE activity_id IN (SELECT value FROM json_each($ids));",
              command => command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(activityIds)),
              cancellationToken);

  /// <summary>
  /// The spans that a merge must look at again: those of the sources of the track files, of the sources no merge
  /// placed yet, and of the stored workouts whose number of sources changed (a source went with its file).
  /// </summary>
  public static IReadOnlyList<(DateTime Start, DateTime End)> ChangedSpans(SqliteConnection connection, IReadOnlyCollection<string> fileKeys)
  {
    var spans = new List<(DateTime, DateTime)>();
    void Add(string sql, Action<SqliteCommand>? parameters = null)
    {
      using var command = connection.CreateCommand();
      command.CommandText = sql;
      parameters?.Invoke(command);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        spans.Add((StoryTimes.ParseUtc(reader.GetString(0)), StoryTimes.ParseUtc(reader.GetString(1))));
      }
    }

    Add(
        "SELECT start_utc, end_utc FROM activity_sources WHERE file_key IN (SELECT value FROM json_each($files));",
        command => command.Parameters.AddWithValue("$files", JsonSerializer.Serialize(fileKeys)));

    Add("SELECT start_utc, end_utc FROM activity_sources WHERE activity_id IS NULL;");
    Add("""
        SELECT a.start_utc, a.end_utc FROM activities a
        WHERE a.source_count <> (SELECT COUNT(*) FROM activity_sources s WHERE s.activity_id = a.id);
        """);
    return spans;
  }

  public static string OriginName(SourceOrigin origin) => origin switch
  {
    SourceOrigin.Device => "device",
    SourceOrigin.Converted => "converted",
    SourceOrigin.Record => "record",
    _ => "summary",
  };

  public static string OffsetName(OffsetSource source) => source switch
  {
    OffsetSource.Recorded => "recorded",
    OffsetSource.Named => "named",
    _ => "estimated",
  };

  private static IReadOnlyList<StoredWorkoutSource> Read(SqliteConnection connection, string sql, Action<SqliteCommand>? parameters, CancellationToken cancellationToken)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    parameters?.Invoke(command);
    var sources = new List<StoredWorkoutSource>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      cancellationToken.ThrowIfCancellationRequested();
      var json = JsonNode.Parse(reader.GetString(8))!.AsObject();
      var stated = JsonNode.Parse(reader.GetString(20))!.AsObject();
      // Routes decode when a merge compares or keeps them; most sources' routes are only counted.
      var full = reader.IsDBNull(11) ? Array.Empty<RoutePoint>() : WorkoutRouteBlob.Stored((byte[])reader[11]);
      var simplified = reader.IsDBNull(12) ? Array.Empty<RoutePoint>() : WorkoutRouteBlob.Stored((byte[])reader[12]);
      var samples = json["heartRateSamples"] is JsonObject heart
          ? new HeartRateSamples((int)heart["coveredSeconds"]!, (int)heart["average"]!, (int)heart["maximum"]!)
          : null;
      var numbers = new WorkoutNumbers(
          reader.GetString(4),
          StoryTimes.ParseUtc(reader.GetString(5)),
          StoryTimes.ParseUtc(reader.GetString(6)),
          (int)json["durationSeconds"]!,
          (int)json["distanceMetres"]!,
          (int?)json["ascentMetres"],
          (int?)json["descentMetres"],
          (int?)json["movingSeconds"],
          (double?)json["bestSpeed"],
          (int?)json["groundLow"],
          (int?)json["groundHigh"],
          (int?)json["heartRateAverage"],
          (int?)json["heartRateMaximum"],
          reader.GetInt32(10),
          full,
          simplified,
          (int?)json["routeDistanceMetres"],
          (int?)json["routeAscentMetres"],
          samples);
      var traits = new SourceTraits(reader.GetString(14), reader.GetString(15) switch
      {
        "device" => SourceOrigin.Device,
        "converted" => SourceOrigin.Converted,
        "record" => SourceOrigin.Record,
        _ => SourceOrigin.Summary,
      })
      {
        OffsetSource = reader.GetString(16) switch
        {
          "recorded" => OffsetSource.Recorded,
          "named" => OffsetSource.Named,
          _ => OffsetSource.Estimated,
        },
        ExternalIds = JsonSerializer.Deserialize<string[]>(reader.GetString(17)) ?? [],
        Device = reader.IsDBNull(18) ? null : reader.GetString(18),
        Recording = reader.IsDBNull(19) ? null : reader.GetString(19),
        SportStructured = (bool?)stated["sportStructured"] ?? false,
        NameKind = (string?)stated["nameKind"] switch
        {
          "authored" => NameKind.Authored,
          "generated" => NameKind.Generated,
          _ => NameKind.FileName,
        },
        Indoor = (bool?)stated["indoor"],
        Stated = new StatedNumbers((int?)stated["distanceMetres"], (int?)stated["ascentMetres"], (int?)stated["heartRateAverage"], (int?)stated["heartRateMaximum"]),
      };
      var source = new WorkoutSource(
          reader.GetString(0),
          TrackFiles.FormatNamed(reader.GetString(1)),
          reader.GetString(2),
          reader.GetString(3),
          numbers,
          reader.GetInt32(7),
          reader.IsDBNull(9) ? null : reader.GetInt32(9))
      {
        Traits = traits,
      };
      sources.Add(new StoredWorkoutSource(source, reader.IsDBNull(13) ? null : reader.GetString(13)));
    }

    return sources;
  }

  private static string NumbersJson(WorkoutNumbers numbers) => new JsonObject
  {
    ["durationSeconds"] = numbers.DurationSeconds,
    ["distanceMetres"] = numbers.DistanceMetres,
    ["ascentMetres"] = numbers.AscentMetres,
    ["descentMetres"] = numbers.DescentMetres,
    ["movingSeconds"] = numbers.MovingSeconds,
    ["bestSpeed"] = numbers.BestSpeedMetresPerSecond,
    ["groundLow"] = numbers.GroundLowMetres,
    ["groundHigh"] = numbers.GroundHighMetres,
    ["heartRateAverage"] = numbers.HeartRateAverage,
    ["heartRateMaximum"] = numbers.HeartRateMaximum,
    ["routeDistanceMetres"] = numbers.RouteDistanceMetres,
    ["routeAscentMetres"] = numbers.RouteAscentMetres,
    ["heartRateSamples"] = numbers.HeartRateSamples is { } samples
        ? new JsonObject { ["coveredSeconds"] = samples.CoveredSeconds, ["average"] = samples.Average, ["maximum"] = samples.Maximum }
        : null,
  }.ToJsonString();

  private static string StatedJson(SourceTraits traits) => new JsonObject
  {
    ["distanceMetres"] = traits.Stated.DistanceMetres,
    ["ascentMetres"] = traits.Stated.AscentMetres,
    ["heartRateAverage"] = traits.Stated.HeartRateAverage,
    ["heartRateMaximum"] = traits.Stated.HeartRateMaximum,
    ["sportStructured"] = traits.SportStructured,
    ["nameKind"] = traits.NameKind switch
    {
      NameKind.Authored => "authored",
      NameKind.Generated => "generated",
      _ => "file",
    },
    ["indoor"] = traits.Indoor,
  }.ToJsonString();
}

/// <summary>A stored workout as the linking and weather read it.</summary>
internal sealed record StoredActivity(
    string Id,
    string Sport,
    string Name,
    DateTime StartUtc,
    DateTime EndUtc,
    int OffsetMinutes,
    DateOnly LocalDate,
    int? DistanceMetres,
    int DurationSeconds,
    IReadOnlyList<RoutePoint> FullRoute,
    IReadOnlyList<RoutePoint> SimplifiedRoute,
    string RichestSourceKey,
    string UpdatedAt,
    int SourceCount = 1)
{
  public LinkWorkout ToLinkWorkout() => new(Id, StartUtc, EndUtc, OffsetMinutes, FullRoute.Count > 0 ? new WorkoutRoute(FullRoute) : null);
}

/// <summary>The rows of <c>activities</c>: one workout per session, each field from the source the merge chose.</summary>
internal static class ActivityRows
{
  private const string SelectColumns = """
      SELECT id, sport, name, start_utc, end_utc, utc_offset_minutes, local_date, distance_m, duration_s,
             {0}, richest_source_key, updated_at, source_count
      FROM activities
      """;

  /// <summary>Every workout; routes are decoded only when asked for.</summary>
  public static IReadOnlyList<StoredActivity> LoadAll(SqliteConnection connection, bool withRoutes, CancellationToken cancellationToken = default) =>
      Read(connection, string.Format(CultureInfo.InvariantCulture, SelectColumns, withRoutes ? "route_full, route_simplified" : "NULL, NULL") + " ORDER BY start_utc, id;", null, cancellationToken);

  /// <summary>The workouts that start from <paramref name="from"/> to <paramref name="to"/> (UTC), with their routes.</summary>
  public static IReadOnlyList<StoredActivity> LoadStartingIn(SqliteConnection connection, DateTime from, DateTime to, CancellationToken cancellationToken = default) =>
      Read(
          connection,
          string.Format(CultureInfo.InvariantCulture, SelectColumns, "route_full, route_simplified") + " WHERE start_utc >= $from AND start_utc <= $to ORDER BY start_utc, id;",
          command =>
          {
            command.Parameters.AddWithValue("$from", StoryTimes.Utc(from));
            command.Parameters.AddWithValue("$to", StoryTimes.Utc(to));
          },
          cancellationToken);

  /// <summary>The workouts with these ids, without their routes.</summary>
  public static IReadOnlyList<StoredActivity> LoadSpans(SqliteConnection connection, IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default) =>
      ids.Count == 0
          ? []
          : Read(
              connection,
              string.Format(CultureInfo.InvariantCulture, SelectColumns, "NULL, NULL") + " WHERE id IN (SELECT value FROM json_each($ids));",
              command => command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids)),
              cancellationToken);

  private static IReadOnlyList<StoredActivity> Read(SqliteConnection connection, string sql, Action<SqliteCommand>? parameters, CancellationToken cancellationToken)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    parameters?.Invoke(command);
    var activities = new List<StoredActivity>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      cancellationToken.ThrowIfCancellationRequested();
      activities.Add(new StoredActivity(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          StoryTimes.ParseUtc(reader.GetString(3)),
          StoryTimes.ParseUtc(reader.GetString(4)),
          reader.GetInt32(5),
          StoryTimes.ParseDay(reader.GetString(6)),
          reader.IsDBNull(7) ? null : reader.GetInt32(7),
          reader.GetInt32(8),
          reader.IsDBNull(9) ? Array.Empty<RoutePoint>() : WorkoutRouteBlob.Decode((byte[])reader[9]),
          reader.IsDBNull(10) ? Array.Empty<RoutePoint>() : WorkoutRouteBlob.Decode((byte[])reader[10]),
          reader.GetString(11),
          reader.GetString(12),
          reader.GetInt32(13)));
    }

    return activities;
  }

  /// <summary>Inserts or replaces a workout from its merged sources.</summary>
  public static void Upsert(SqliteCommand command, Workout workout, string updatedAt)
  {
    var numbers = workout.Numbers;
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO activities (id, sport, name, app_label, start_utc, end_utc, utc_offset_minutes, local_date, duration_s, distance_m, ascent_m, descent_m,
            moving_s, best_speed_mps, ground_low_m, ground_high_m, heart_rate_avg, heart_rate_max, energy_kcal, point_count, has_route, route_full,
            route_simplified, source_count, richest_source_key, provenance, updated_at)
        VALUES ($id, $sport, $name, $app, $start, $end, $offset, $localDate, $duration, $distance, $ascent, $descent, $moving, $best, $low, $high,
            $hrAvg, $hrMax, $energy, $points, $hasRoute, $full, $simplified, $sources, $richest, $provenance, $updatedAt)
        ON CONFLICT (id) DO UPDATE SET sport = excluded.sport, name = excluded.name, app_label = excluded.app_label, start_utc = excluded.start_utc,
            end_utc = excluded.end_utc, utc_offset_minutes = excluded.utc_offset_minutes, local_date = excluded.local_date, duration_s = excluded.duration_s,
            distance_m = excluded.distance_m, ascent_m = excluded.ascent_m, descent_m = excluded.descent_m, moving_s = excluded.moving_s,
            best_speed_mps = excluded.best_speed_mps, ground_low_m = excluded.ground_low_m, ground_high_m = excluded.ground_high_m,
            heart_rate_avg = excluded.heart_rate_avg, heart_rate_max = excluded.heart_rate_max, energy_kcal = excluded.energy_kcal,
            point_count = excluded.point_count, has_route = excluded.has_route, route_full = excluded.route_full,
            route_simplified = excluded.route_simplified, source_count = excluded.source_count, richest_source_key = excluded.richest_source_key,
            provenance = excluded.provenance, updated_at = excluded.updated_at;
        """;
    command.Parameters.AddWithValue("$id", workout.Id);
    command.Parameters.AddWithValue("$sport", numbers.Sport);
    command.Parameters.AddWithValue("$name", workout.Name);
    command.Parameters.AddWithValue("$app", workout.Richest.AppLabel);
    command.Parameters.AddWithValue("$start", StoryTimes.Utc(numbers.StartUtc));
    command.Parameters.AddWithValue("$end", StoryTimes.Utc(numbers.EndUtc));
    command.Parameters.AddWithValue("$offset", workout.OffsetMinutes);
    command.Parameters.AddWithValue("$localDate", StoryTimes.Day(workout.LocalDate));
    command.Parameters.AddWithValue("$duration", numbers.DurationSeconds);
    command.Parameters.AddWithValue("$distance", numbers.DistanceMetres > 0 || numbers.HasRoute ? numbers.DistanceMetres : DBNull.Value);
    command.Parameters.AddWithValue("$ascent", (object?)numbers.AscentMetres ?? DBNull.Value);
    command.Parameters.AddWithValue("$descent", (object?)numbers.DescentMetres ?? DBNull.Value);
    command.Parameters.AddWithValue("$moving", (object?)numbers.MovingSeconds ?? DBNull.Value);
    command.Parameters.AddWithValue("$best", numbers.BestSpeedMetresPerSecond is { } best ? Math.Round(best, 1) : DBNull.Value);
    command.Parameters.AddWithValue("$low", (object?)numbers.GroundLowMetres ?? DBNull.Value);
    command.Parameters.AddWithValue("$high", (object?)numbers.GroundHighMetres ?? DBNull.Value);
    command.Parameters.AddWithValue("$hrAvg", (object?)numbers.HeartRateAverage ?? DBNull.Value);
    command.Parameters.AddWithValue("$hrMax", (object?)numbers.HeartRateMaximum ?? DBNull.Value);
    command.Parameters.AddWithValue("$energy", (object?)workout.EnergyKcal ?? DBNull.Value);
    command.Parameters.AddWithValue("$points", numbers.PointCount);
    command.Parameters.AddWithValue("$hasRoute", numbers.HasRoute ? 1 : 0);
    command.Parameters.AddWithValue("$full", numbers.FullRoute.Count > 0 ? WorkoutRouteBlob.Encode(numbers.FullRoute) : DBNull.Value);
    command.Parameters.AddWithValue("$simplified", numbers.SimplifiedRoute.Count > 0 ? WorkoutRouteBlob.Encode(numbers.SimplifiedRoute) : DBNull.Value);
    command.Parameters.AddWithValue("$sources", workout.Sources.Count);
    command.Parameters.AddWithValue("$richest", workout.Richest.SourceKey);
    command.Parameters.AddWithValue("$provenance", ProvenanceJson(workout));
    command.Parameters.AddWithValue("$updatedAt", updatedAt);
    command.ExecuteNonQuery();
  }

  public static string ProvenanceJson(Workout workout)
  {
    var provenance = new JsonObject();
    foreach (var (field, choice) in workout.Provenance.OrderBy(pair => pair.Key, StringComparer.Ordinal))
    {
      provenance[field] = new JsonObject { ["source"] = choice.SourceKey, ["rule"] = choice.Rule };
    }

    return provenance.ToJsonString();
  }

  /// <summary>
  /// What decides whether a stored workout changed: its sources, the source of its times and route, and every
  /// value it stores, with the number of its sources (a stored workout whose source went with its file counts one
  /// too many).
  /// </summary>
  public static string Signature(Workout workout) => string.Join(
      "|",
      workout.Richest.SourceKey,
      string.Join(",", workout.Sources.Select(source => source.SourceKey).Order(StringComparer.Ordinal)),
      StoryTimes.Utc(workout.StartUtc),
      StoryTimes.Utc(workout.EndUtc),
      workout.OffsetMinutes.ToString(CultureInfo.InvariantCulture),
      workout.Numbers.Sport,
      workout.Numbers.DistanceMetres.ToString(CultureInfo.InvariantCulture),
      workout.Numbers.PointCount.ToString(CultureInfo.InvariantCulture),
      workout.Name,
      workout.EnergyKcal?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
      workout.Numbers.HeartRateAverage?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
      workout.Numbers.HeartRateMaximum?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
      workout.Numbers.AscentMetres?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
      ProvenanceJson(workout),
      workout.Sources.Count.ToString(CultureInfo.InvariantCulture));

  /// <summary>The signature of each of the stored workouts, in the form of <see cref="Signature"/>.</summary>
  public static Dictionary<string, string> StoredSignatures(SqliteConnection connection, IReadOnlyCollection<string> ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT a.id, a.richest_source_key,
               COALESCE((SELECT group_concat(s.source_key, ',' ORDER BY s.source_key) FROM activity_sources s WHERE s.activity_id = a.id), ''),
               a.start_utc, a.end_utc, a.utc_offset_minutes, a.sport, COALESCE(a.distance_m, 0), a.point_count, a.name, a.energy_kcal,
               a.heart_rate_avg, a.heart_rate_max, a.ascent_m, a.provenance, a.source_count
        FROM activities a WHERE a.id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    var signatures = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      string Optional(int ordinal) => reader.IsDBNull(ordinal) ? string.Empty : reader.GetInt32(ordinal).ToString(CultureInfo.InvariantCulture);
      signatures[reader.GetString(0)] = string.Join(
          "|",
          reader.GetString(1),
          reader.GetString(2),
          reader.GetString(3),
          reader.GetString(4),
          reader.GetInt32(5).ToString(CultureInfo.InvariantCulture),
          reader.GetString(6),
          reader.GetInt32(7).ToString(CultureInfo.InvariantCulture),
          reader.GetInt32(8).ToString(CultureInfo.InvariantCulture),
          reader.GetString(9),
          Optional(10),
          Optional(11),
          Optional(12),
          Optional(13),
          reader.GetString(14),
          reader.GetInt32(15).ToString(CultureInfo.InvariantCulture));
    }

    return signatures;
  }
}

/// <summary>The rows of <c>activity_external_ids</c>: the workout each id of another export names.</summary>
internal static class ExternalIdRows
{
  /// <summary>The workouts the ids name.</summary>
  public static Dictionary<string, string> Load(SqliteConnection connection, IEnumerable<string> externalIds)
  {
    var ids = externalIds.Distinct(StringComparer.Ordinal).ToArray();
    var map = new Dictionary<string, string>(StringComparer.Ordinal);
    if (ids.Length == 0)
    {
      return map;
    }

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT external_id, activity_id FROM activity_external_ids WHERE external_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      map[reader.GetString(0)] = reader.GetString(1);
    }

    return map;
  }

  /// <summary>Names each workout for every external id of its sources.</summary>
  public static void Write(SqliteCommand command, IEnumerable<Workout> workouts)
  {
    foreach (var workout in workouts)
    {
      foreach (var externalId in workout.Sources.SelectMany(source => source.Traits.ExternalIds).Distinct(StringComparer.Ordinal))
      {
        command.Parameters.Clear();
        command.CommandText = """
            INSERT INTO activity_external_ids (external_id, activity_id) VALUES ($external, $activity)
            ON CONFLICT (external_id) DO UPDATE SET activity_id = excluded.activity_id WHERE activity_id <> excluded.activity_id;
            """;
        command.Parameters.AddWithValue("$external", externalId);
        command.Parameters.AddWithValue("$activity", workout.Id);
        command.ExecuteNonQuery();
      }
    }
  }
}
