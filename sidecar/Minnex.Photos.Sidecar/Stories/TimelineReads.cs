using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// Reads of the location history's tables: what the merge of a UTC day needs, the merged timeline and the stays
/// that place photos, and the photos around a day. Sources that gave way to others (a duplicate, an older
/// backup) have no rows left; sources still being read or cut short by a failure count with what they gave.
/// </summary>
internal static class TimelineReads
{
  /// <summary>
  /// The inputs of a day's merge: every source's positions from the day before to the day after, the visits
  /// around it (two days before to three after, so every stay the day writes sees all its visits), the workouts
  /// that overlap the positions' span with their routes, and the moves that start on the day.
  /// </summary>
  /// <param name="visitReachDays">How long the longest visit lasts (<see cref="LongestVisitDays"/>).</param>
  public static TimelineDayInputs DayInputs(SqliteConnection connection, DateOnly day, int visitReachDays = DefaultVisitReachDays, CancellationToken cancellationToken = default)
  {
    var dayStart = LocationFiles.StartOf(day);
    var windowStart = dayStart - TimelineMerge.ContextSeconds;
    var windowEnd = dayStart + 86_400 + TimelineMerge.ContextSeconds;
    var sources = new Dictionary<string, (string Format, List<LocationPoint> Points, List<UtcOffsetChange> Offsets)>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT c.source_id, s.format, c.codec, c.data
          FROM location_chunks AS c
          INNER JOIN location_sources AS s ON s.id = c.source_id
          WHERE c.day_utc IN ($before, $day, $after) AND c.end_utc >= $from AND c.start_utc < $to
          ORDER BY c.source_id, c.day_utc, c.seq;
          """;
      command.Parameters.AddWithValue("$before", StoryTimes.Day(day.AddDays(-1)));
      command.Parameters.AddWithValue("$day", StoryTimes.Day(day));
      command.Parameters.AddWithValue("$after", StoryTimes.Day(day.AddDays(1)));
      command.Parameters.AddWithValue("$from", windowStart);
      command.Parameters.AddWithValue("$to", windowEnd);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceId = reader.GetString(0);
        if (!sources.TryGetValue(sourceId, out var source))
        {
          source = (reader.GetString(1), new List<LocationPoint>(), new List<UtcOffsetChange>());
          sources[sourceId] = source;
        }

        LocationChunk chunk;
        try
        {
          chunk = LocationChunkCodec.Decode(reader.GetInt32(2), (byte[])reader[3]);
        }
        catch (FormatException)
        {
          // A damaged chunk is left out; the rest of the source still counts.
          continue;
        }

        source.Points.AddRange(chunk.Points);
        source.Offsets.AddRange(chunk.Offsets);
      }
    }

    var visits = Visits(connection, LocationFiles.FromUnixSeconds(dayStart).AddDays(-2), LocationFiles.FromUnixSeconds(dayStart).AddDays(3), visitReachDays);
    var workouts = Workouts(connection, LocationFiles.FromUnixSeconds(windowStart), LocationFiles.FromUnixSeconds(windowEnd));
    var moves = new List<TimelineMove>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT id, start_utc, end_utc, from_visit_id, to_visit_id, start_latitude, start_longitude, end_latitude, end_longitude
          FROM moves WHERE start_utc >= $from AND start_utc < $to ORDER BY start_utc, id;
          """;
      command.Parameters.AddWithValue("$from", StoryTimes.Utc(LocationFiles.FromUnixSeconds(dayStart)));
      command.Parameters.AddWithValue("$to", StoryTimes.Utc(LocationFiles.FromUnixSeconds(dayStart + 86_400)));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        moves.Add(new TimelineMove(
            reader.GetString(0),
            StoryTimes.ParseUtc(reader.GetString(1)),
            StoryTimes.ParseUtc(reader.GetString(2)),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) || reader.IsDBNull(6) ? null : new GeoPoint(reader.GetDouble(5), reader.GetDouble(6)),
            reader.IsDBNull(7) || reader.IsDBNull(8) ? null : new GeoPoint(reader.GetDouble(7), reader.GetDouble(8))));
      }
    }

    return new TimelineDayInputs(
        day,
        sources.Select(entry => new SourcePoints(entry.Key, entry.Value.Format, entry.Value.Points, entry.Value.Offsets)).ToArray(),
        visits,
        workouts,
        moves);
  }

  /// <summary>How far back a read of visits looks for one still going on when it knows no longer visit: a year.</summary>
  public const int DefaultVisitReachDays = 366;

  /// <summary>
  /// The whole days the longest visit of the library lasts, and one more (at least one): a visit that overlaps a
  /// time arrived no longer before it, so the arrival index bounds a read of the visits around a time.
  /// </summary>
  public static int LongestVisitDays(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT MAX(julianday(departure_utc) - julianday(arrival_utc)) FROM visits;";
    return command.ExecuteScalar() is double days && days > 0 ? (int)Math.Ceiling(days) + 1 : 1;
  }

  /// <summary>The visits that overlap a UTC span, of track files and of location sources.</summary>
  /// <param name="reachDays">How long the longest visit lasts in days; a visit that arrived longer before is not looked for.</param>
  public static IReadOnlyList<TimelineVisit> Visits(SqliteConnection connection, DateTime fromUtc, DateTime toUtc, int reachDays = DefaultVisitReachDays)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, source_id, name, kind, arrival_utc, departure_utc, utc_offset_minutes, zone_name, latitude, longitude,
               accuracy_m, radius_m, place_key, semantic_type, user_confirmed, source_app
        FROM visits
        WHERE arrival_utc < $to AND arrival_utc >= $earliest AND departure_utc > $from
        ORDER BY arrival_utc, id;
        """;
    command.Parameters.AddWithValue("$from", StoryTimes.Utc(fromUtc));
    command.Parameters.AddWithValue("$to", StoryTimes.Utc(toUtc));

    // No visit lasts longer than the reach, so the arrival index bounds the search from both sides.
    command.Parameters.AddWithValue("$earliest", StoryTimes.Utc(fromUtc.AddDays(-reachDays)));
    var visits = new List<TimelineVisit>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      visits.Add(new TimelineVisit(
          reader.GetString(0),
          reader.IsDBNull(1) ? null : reader.GetString(1),
          reader.IsDBNull(2) ? null : reader.GetString(2),
          reader.IsDBNull(3) ? null : reader.GetString(3),
          StoryTimes.ParseUtc(reader.GetString(4)),
          StoryTimes.ParseUtc(reader.GetString(5)),
          reader.IsDBNull(6) ? null : reader.GetInt32(6),
          reader.IsDBNull(7) ? null : reader.GetString(7),
          new GeoPoint(reader.GetDouble(8), reader.GetDouble(9)),
          reader.IsDBNull(10) ? null : reader.GetInt32(10),
          reader.IsDBNull(11) ? null : reader.GetInt32(11),
          reader.IsDBNull(12) ? null : reader.GetString(12),
          reader.IsDBNull(13) ? null : reader.GetString(13),
          reader.GetInt64(14) == 1,
          reader.GetString(15)));
    }

    return visits;
  }

  /// <summary>The workouts that overlap a UTC span, with their full routes in UTC.</summary>
  public static IReadOnlyList<TimelineWorkout> Workouts(SqliteConnection connection, DateTime fromUtc, DateTime toUtc)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, start_utc, end_utc, updated_at, route_full
        FROM activities
        WHERE start_utc < $to AND end_utc > $from AND start_utc >= $earliest
        ORDER BY start_utc, id;
        """;
    command.Parameters.AddWithValue("$from", StoryTimes.Utc(fromUtc));
    command.Parameters.AddWithValue("$to", StoryTimes.Utc(toUtc));
    command.Parameters.AddWithValue("$earliest", StoryTimes.Utc(fromUtc.AddDays(-30)));
    var workouts = new List<TimelineWorkout>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var start = StoryTimes.ParseUtc(reader.GetString(1));
      var route = new List<LocationPoint>();
      if (!reader.IsDBNull(4))
      {
        try
        {
          var startSeconds = LocationFiles.UnixSeconds(start);
          foreach (var point in WorkoutRouteBlob.Decode((byte[])reader[4]))
          {
            if (LocationPoint.From(startSeconds + point.Seconds, point.Latitude, point.Longitude, null, point.Elevation, LocationPointKind.Route) is { } located)
            {
              route.Add(located);
            }
          }
        }
        catch (FormatException)
        {
          route.Clear();
        }
      }

      workouts.Add(new TimelineWorkout(reader.GetString(0), start, StoryTimes.ParseUtc(reader.GetString(2)), reader.GetString(3), route));
    }

    return workouts;
  }

  /// <summary>
  /// The merged timeline of the UTC days: their positions in time order and the offsets from UTC in effect,
  /// for placing photos.
  /// </summary>
  public static TimelineWindow Window(SqliteConnection connection, IEnumerable<DateOnly> days)
  {
    var wanted = days.Distinct().Order().ToArray();
    if (wanted.Length == 0)
    {
      return TimelineWindow.Empty;
    }

    var points = new List<LocationPoint>();
    var offsets = new List<UtcOffsetChange>();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT day_utc, offsets, codec, data FROM timeline_days WHERE day_utc IN (SELECT value FROM json_each($days)) ORDER BY day_utc;";
    command.Parameters.AddWithValue("$days", JsonSerializer.Serialize(wanted.Select(StoryTimes.Day)));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var dayStart = LocationFiles.StartOf(StoryTimes.ParseDay(reader.GetString(0)));
      offsets.AddRange(ParseOffsets(reader.GetString(1), dayStart));
      if (!reader.IsDBNull(3))
      {
        try
        {
          points.AddRange(LocationChunkCodec.Decode(reader.GetInt32(2), (byte[])reader[3]).Points);
        }
        catch (FormatException)
        {
        }
      }
    }

    return new TimelineWindow(points, offsets);
  }

  /// <summary>
  /// The stays that overlap a UTC span, with the visits merge_timeline has not made a stay of yet (as stays of
  /// their own), for placing photos.
  /// </summary>
  public static IReadOnlyList<Stay> Stays(SqliteConnection connection, DateTime fromUtc, DateTime toUtc)
  {
    var stays = new List<Stay>();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, visit_id, name, arrival_utc, departure_utc, utc_offset_minutes, latitude, longitude, accuracy_m
        FROM stays
        WHERE arrival_utc <= $to AND arrival_utc >= $earliest AND departure_utc >= $from
        UNION ALL
        SELECT NULL, id, name, arrival_utc, departure_utc, utc_offset_minutes, latitude, longitude, accuracy_m
        FROM visits
        WHERE stay_id IS NULL AND arrival_utc <= $to AND arrival_utc >= $earliest AND departure_utc >= $from
        ORDER BY 4, 2;
        """;
    command.Parameters.AddWithValue("$from", StoryTimes.Utc(fromUtc));
    command.Parameters.AddWithValue("$to", StoryTimes.Utc(toUtc));
    command.Parameters.AddWithValue("$earliest", StoryTimes.Utc(fromUtc.AddDays(-366)));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      stays.Add(new Stay(
          reader.IsDBNull(0) ? null : reader.GetString(0),
          reader.IsDBNull(1) ? null : reader.GetString(1),
          reader.IsDBNull(2) ? null : reader.GetString(2),
          StoryTimes.ParseUtc(reader.GetString(3)),
          StoryTimes.ParseUtc(reader.GetString(4)),
          reader.IsDBNull(5) ? null : reader.GetInt32(5),
          new GeoPoint(reader.GetDouble(6), reader.GetDouble(7)),
          reader.IsDBNull(8) ? null : reader.GetInt32(8)));
    }

    return stays;
  }

  /// <summary>The stored offsets of a day: [[seconds from 00:00 UTC, minutes], ...].</summary>
  public static IEnumerable<UtcOffsetChange> ParseOffsets(string json, long dayStart)
  {
    using var document = JsonDocument.Parse(json);
    foreach (var pair in document.RootElement.EnumerateArray())
    {
      if (pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() == 2 && pair[0].TryGetInt64(out var seconds) && pair[1].TryGetInt32(out var minutes))
      {
        yield return new UtcOffsetChange(dayStart + seconds, minutes);
      }
    }
  }

  public static string OffsetsJson(IEnumerable<UtcOffsetChange> offsets, long dayStart) =>
      JsonSerializer.Serialize(offsets.Select(offset => new[] { offset.Utc - dayStart, offset.Minutes }));

  /// <summary>The capture times the user set (local wall-clock times), read once for many days.</summary>
  public static IReadOnlyList<(string MinnexItemId, DateTime Local)> UserTimes(SqliteConnection connection)
  {
    var times = new List<(string, DateTime)>();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id, local_datetime FROM item_capture_time_intent WHERE kind = 'datetime';";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (!reader.IsDBNull(1) && DateTime.TryParse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
      {
        times.Add((reader.GetString(0), local));
      }
    }

    return times;
  }

  /// <summary>
  /// The minnex items without a position of their own whose capture time (merged, effective, or set by the user) lies
  /// within 15 hours of a UTC day on the local clock: the photos a change of that day can place. A photo the user
  /// placed, by GPS of its own or by hand, is never one of them.
  /// </summary>
  /// <param name="userTimes">The times the user set (<see cref="UserTimes"/>); read here when not given.</param>
  public static HashSet<string> ItemsAround(SqliteConnection connection, IReadOnlyCollection<DateOnly> days, IReadOnlyList<(string MinnexItemId, DateTime Local)>? userTimes = null)
  {
    var result = new HashSet<string>(StringComparer.Ordinal);
    if (days.Count == 0)
    {
      return result;
    }

    var windows = new List<(DateTime From, DateTime To)>();
    foreach (var day in days.Order())
    {
      var from = day.ToDateTime(TimeOnly.MinValue).AddHours(-15);
      var to = day.ToDateTime(TimeOnly.MinValue).AddHours(24 + 15);
      if (windows.Count > 0 && from <= windows[^1].To)
      {
        windows[^1] = (windows[^1].From, to);
      }
      else
      {
        windows.Add((from, to));
      }
    }

    // The merged values are the files' own; a place the user gave lives in the intent and the effective values.
    using var command = connection.CreateCommand();
    // A rough sort's area is no spot: a photo in one is placed from the location history like one without a place.
    command.CommandText = $"""
        SELECT m.id FROM minnex_items AS m
        WHERE m.captured_at >= $from AND m.captured_at < $to AND m.state = 'active'
          AND (m.latitude IS NULL OR m.longitude IS NULL OR (m.latitude = 0 AND m.longitude = 0))
          AND NOT EXISTS (SELECT 1 FROM item_place_intent AS p WHERE p.minnex_item_id = m.id AND {OwnEvidence.Spot("p")})
          AND NOT EXISTS (SELECT 1 FROM effective_values AS e WHERE e.minnex_item_id = m.id AND e.latitude IS NOT NULL AND e.location_stand_in = 0);
        """;
    var fromParameter = command.Parameters.Add("$from", SqliteType.Text);
    var toParameter = command.Parameters.Add("$to", SqliteType.Text);
    foreach (var (from, to) in windows)
    {
      fromParameter.Value = StoryTimes.Local(from);
      toParameter.Value = StoryTimes.Local(to);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        result.Add(reader.GetString(0));
      }
    }

    // The effective time: the wall clock where the photo was taken, with the user's time, a time a copy lent and
    // the place's time zone, through its own index.
    command.Parameters.Clear();
    command.CommandText = $"""
        SELECT e.minnex_item_id FROM effective_values AS e
        JOIN minnex_items AS m ON m.id = e.minnex_item_id AND m.state = 'active'
        WHERE e.captured_at_sort_key >= $from AND e.captured_at_sort_key < $to
          AND (e.latitude IS NULL OR e.longitude IS NULL OR e.location_stand_in = 1)
          AND NOT EXISTS (SELECT 1 FROM item_place_intent AS p WHERE p.minnex_item_id = e.minnex_item_id AND {OwnEvidence.Spot("p")});
        """;
    var fromKey = command.Parameters.Add("$from", SqliteType.Integer);
    var toKey = command.Parameters.Add("$to", SqliteType.Integer);
    foreach (var (from, to) in windows)
    {
      fromKey.Value = CaptureSortKey.From(from);
      toKey.Value = CaptureSortKey.From(to);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        result.Add(reader.GetString(0));
      }
    }

    // The times the user set are checked against the windows in memory, for items not fused since.
    var placedByHand = PlacedByHand(connection);
    foreach (var (minnexItemId, local) in userTimes ?? UserTimes(connection))
    {
      if (!placedByHand.Contains(minnexItemId) && windows.Any(window => local >= window.From && local < window.To))
      {
        result.Add(minnexItemId);
      }
    }

    return result;
  }

  /// <summary>The minnex items the user gave a spot (the area of a rough sort is none): few, read once.</summary>
  private static HashSet<string> PlacedByHand(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT p.minnex_item_id FROM item_place_intent AS p WHERE {OwnEvidence.Spot("p")};";
    var ids = new HashSet<string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }
}
