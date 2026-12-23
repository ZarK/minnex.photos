using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The <c>merge_timeline</c> sweep: merges the UTC days whose inputs changed (<see cref="TimelineMerge"/>), a few
/// hundred at most per pass so results appear while a large file is still being read, and the days whose
/// workouts changed since they were merged. The days of a pass are merged in parallel on the cores the engine's
/// other lanes leave idle, each with its own read connection. Its items are only what wakes it: a location reading's commits, or
/// the track files of a track import after <c>merge_workouts</c>. A day another pass wrote in the meantime is
/// left for the next pass, and a day that changed again while it was merged stays dirty. When days remain, one
/// item is given back so another pass follows. The photos around each day whose timeline changed are asked to be
/// placed again.
/// </summary>
internal sealed class MergeTimelineStageExecutor : IBatchStageExecutor
{
  public const int MaxDaysPerPass = 400;

  /// <summary>A pass stops taking days after this much work; the rest wait for the next pass.</summary>
  public static readonly TimeSpan PassBudget = TimeSpan.FromSeconds(3);

  private readonly Func<GeoPoint, DateTime, int?>? zoneOffsetAt;
  private readonly EngineDerivationRequests? derivations;
  private readonly Func<DateTimeOffset> utcNow;

  /// <param name="zoneOffsetAt">
  /// The offset in minutes from UTC of the time zone at a position and UTC time, when the library can look zones up;
  /// without it (or where it knows none) the zone of the job parameter <c>timeZone</c>, else the machine's zone.
  /// Days are merged in parallel, so it is called from several threads at once.
  /// </param>
  /// <param name="derivations">Where the photos around a changed day are asked to be placed again.</param>
  public MergeTimelineStageExecutor(Func<GeoPoint, DateTime, int?>? zoneOffsetAt = null, EngineDerivationRequests? derivations = null, Func<DateTimeOffset>? utcNow = null)
  {
    this.zoneOffsetAt = zoneOffsetAt;
    this.derivations = derivations;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  public StageId StageId => LocationStageContracts.MergeTimelineStageId;

  public StageLaneProfile LaneProfile { get; } = new(1_000, 1);

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new StoryPassLane((items, cancellationToken) => Pass(context.DatabasePath, context.JobId, context.JobParams, items, cancellationToken, context.CpuPermits));
  }

  /// <summary>One day's merge as a pass planned it.</summary>
  private sealed record DayPlan(DateOnly Day, long? DirtyVersion, long StoredVersion, TimelineDay Result, string Content, IReadOnlyCollection<string> ItemsToPlace);

  /// <param name="permits">The engine's CPU budget the days are merged on in parallel; null uses every core.</param>
  public StageBatchCommit Pass(string databasePath, string jobId, JsonElement jobParams, IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken, IStageCpuPermits? permits = null)
  {
    var zone = ReadTracksStageExecutor.ImportZoneOf(jobParams) ?? TimeZoneInfo.Local;
    int? OffsetAt(GeoPoint position, long utc)
    {
      var instant = LocationFiles.FromUnixSeconds(utc);
      return zoneOffsetAt?.Invoke(position, instant) ?? (int)Math.Round(zone.GetUtcOffset(instant).TotalMinutes);
    }

    var remaining = false;
    int visitReach;
    IReadOnlyList<(string MinnexItemId, DateTime Local)> userTimes;
    (DateOnly Day, long? Version)[] days;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      visitReach = TimelineReads.LongestVisitDays(connection);
      userTimes = TimelineReads.UserTimes(connection);
      var dirty = DirtyDays(connection, MaxDaysPerPass + 1);
      remaining = dirty.Count > MaxDaysPerPass;
      var wanted = dirty.Take(MaxDaysPerPass).ToDictionary(entry => entry.Day, entry => (long?)entry.Version);
      foreach (var day in DaysWithChangedWorkouts(connection))
      {
        wanted.TryAdd(day, null);
      }

      days = wanted.OrderBy(entry => entry.Key).Select(entry => (entry.Key, entry.Value)).ToArray();
    }

    // Each day is merged on its own; a day left once the budget is spent stays for the next pass. The first day
    // is always merged, so every pass makes progress.
    var planned = new DayPlan?[days.Length];
    var stopwatch = Stopwatch.StartNew();
    var overBudget = 0;
    using (var connections = new ThreadLocal<SqliteConnection>(() => PipelineSqlite.OpenRead(databasePath), trackAllValues: true))
    {
      try
      {
        SweepParallel.For(permits, days.Length, index =>
        {
          if (index > 0 && stopwatch.Elapsed > PassBudget)
          {
            Volatile.Write(ref overBudget, 1);
            return;
          }

          var (day, version) = days[index];
          var connection = connections.Value!;
          var result = TimelineMerge.Merge(TimelineReads.DayInputs(connection, day, visitReach, cancellationToken), OffsetAt);
          var (storedVersion, storedContent) = Stored(connection, day);
          var content = result.IsEmpty ? string.Empty : result.Content();
          var place = content == storedContent ? [] : TimelineReads.ItemsAround(connection, PlacingDays(connection, day, result), userTimes);
          planned[index] = new DayPlan(day, version, storedVersion, result, content, place);
        }, cancellationToken);
      }
      finally
      {
        foreach (var connection in connections.Values)
        {
          connection.Dispose();
        }
      }
    }

    remaining |= Volatile.Read(ref overBudget) == 1;
    var plans = planned.OfType<DayPlan>().ToArray();

    var mergedAt = utcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    return command =>
    {
      var written = 0;
      var toPlace = new HashSet<string>(StringComparer.Ordinal);
      foreach (var plan in plans)
      {
        if (Stored(command, plan.Day).Version != plan.StoredVersion)
        {
          // Another pass wrote the day since this one read it: the day is merged again later.
          continue;
        }

        Write(command, plan, mergedAt);
        written++;
        toPlace.UnionWith(plan.ItemsToPlace);
      }

      IReadOnlyList<StageItemResult> results = StoryPassLane.Results(items, LocationStageContracts.TimelineDaysField, _ => written.ToString(CultureInfo.InvariantCulture), null, Array.Empty<string>(), string.Empty);
      if (remaining && results.Count > 0)
      {
        // One item goes back to ready, so another pass takes the days still dirty.
        results = results.Take(results.Count - 1).ToArray();
      }

      if (toPlace.Count > 0 && derivations is { } requests)
      {
        var requested = requests.Save(command, EngineDerivationRequests.TimelinePlaces, toPlace, EngineReason.OfJob(command, jobId, EngineDerivationRequests.TimelinePlaces));
        if (results.Count > 0)
        {
          results = [results[0] with { AfterCommit = requested }, .. results.Skip(1)];
        }
        else
        {
          // No result carries an after-commit action: the request is pending now. The placing job it starts
          // waits for the write turn this commit holds, so it reads the merged days and the request's row.
          requested();
        }
      }

      return results;
    };
  }

  /// <summary>
  /// The days whose photos a changed day can place: the day itself and every day its stays span, as merged now
  /// and as stored before, since a stay of days (a week at a cabin) is written by the day it began only.
  /// </summary>
  private static HashSet<DateOnly> PlacingDays(SqliteConnection connection, DateOnly day, TimelineDay result)
  {
    var days = new HashSet<DateOnly> { day };
    foreach (var stay in result.Stays)
    {
      days.UnionWith(SpanDays(stay.ArrivalUtc, stay.DepartureUtc));
    }

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT arrival_utc, departure_utc FROM stays WHERE owner_day = $day;";
    command.Parameters.AddWithValue("$day", StoryTimes.Day(day));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      days.UnionWith(SpanDays(StoryTimes.ParseUtc(reader.GetString(0)), StoryTimes.ParseUtc(reader.GetString(1))));
    }

    return days;
  }

  /// <summary>The UTC days a stay lasts into; one that ends at midnight does not reach the next day.</summary>
  private static IEnumerable<DateOnly> SpanDays(DateTime arrivalUtc, DateTime departureUtc) =>
      TimelineDirtyDays.DaysOf(arrivalUtc, departureUtc > arrivalUtc ? departureUtc.AddTicks(-1) : departureUtc);

  private static List<(DateOnly Day, long Version)> DirtyDays(SqliteConnection connection, int limit)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT day_utc, version FROM timeline_dirty_days ORDER BY day_utc LIMIT $limit;";
    command.Parameters.AddWithValue("$limit", limit);
    var days = new List<(DateOnly, long)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      days.Add((StoryTimes.ParseDay(reader.GetString(0)), reader.GetInt64(1)));
    }

    return days;
  }

  /// <summary>The merged days whose overlapping workouts are not the ones they were merged with any more.</summary>
  private static IReadOnlyList<DateOnly> DaysWithChangedWorkouts(SqliteConnection connection)
  {
    var stored = new Dictionary<DateOnly, string>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT day_utc, workouts FROM timeline_days;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        stored[StoryTimes.ParseDay(reader.GetString(0))] = reader.GetString(1);
      }
    }

    if (stored.Count == 0)
    {
      return [];
    }

    var byDay = new Dictionary<DateOnly, List<TimelineWorkout>>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT id, start_utc, end_utc, updated_at FROM activities;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var workout = new TimelineWorkout(reader.GetString(0), StoryTimes.ParseUtc(reader.GetString(1)), StoryTimes.ParseUtc(reader.GetString(2)), reader.GetString(3), []);
        foreach (var day in TimelineDirtyDays.DaysOf(workout.StartUtc.AddSeconds(-TimelineMerge.WorkoutGraceSeconds), workout.EndUtc.AddSeconds(TimelineMerge.WorkoutGraceSeconds)))
        {
          if (stored.ContainsKey(day))
          {
            if (!byDay.TryGetValue(day, out var list))
            {
              list = new List<TimelineWorkout>();
              byDay[day] = list;
            }

            list.Add(workout);
          }
        }
      }
    }

    var changed = new List<DateOnly>();
    foreach (var (day, signature) in stored)
    {
      var dayStart = LocationFiles.StartOf(day);
      var current = byDay.TryGetValue(day, out var workouts) ? TimelineMerge.WorkoutSignature(workouts, dayStart, dayStart + 86_400) : string.Empty;
      if (current != signature)
      {
        changed.Add(day);
      }
    }

    return changed;
  }

  private static (long Version, string Content) Stored(SqliteConnection connection, DateOnly day)
  {
    using var command = connection.CreateCommand();
    return Stored(command, day);
  }

  private static (long Version, string Content) Stored(SqliteCommand command, DateOnly day)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT version, content FROM timeline_days WHERE day_utc = $day;";
    command.Parameters.AddWithValue("$day", StoryTimes.Day(day));
    using var reader = command.ExecuteReader();
    var stored = reader.Read() ? (reader.GetInt64(0), reader.GetString(1)) : (0L, string.Empty);
    reader.Close();
    command.Parameters.Clear();
    return stored;
  }

  /// <summary>Writes a day's merge: the day's row, the stays it writes and the stay of each of their visits, the moves' links, and clears its dirty mark.</summary>
  private static void Write(SqliteCommand command, DayPlan plan, string mergedAt)
  {
    var result = plan.Result;
    var day = StoryTimes.Day(plan.Day);
    var dayStart = LocationFiles.StartOf(plan.Day);
    command.Parameters.Clear();
    if (result.IsEmpty)
    {
      command.CommandText = "DELETE FROM timeline_days WHERE day_utc = $day;";
      command.Parameters.AddWithValue("$day", day);
      command.ExecuteNonQuery();
    }
    else
    {
      var (codec, data) = result.Points.Count > 0 ? LocationChunkCodec.Encode(result.Points, compress: true) : (LocationChunkCodec.Plain, (byte[]?)null);
      command.CommandText = """
          INSERT INTO timeline_days (day_utc, version, point_count, south, west, north, east, travelled_m, offsets, sources, workouts, content, codec, data, merged_at)
          VALUES ($day, $version, $count, $south, $west, $north, $east, $travelled, $offsets, $sources, $workouts, $content, $codec, $data, $at)
          ON CONFLICT (day_utc) DO UPDATE SET version = excluded.version, point_count = excluded.point_count, south = excluded.south,
              west = excluded.west, north = excluded.north, east = excluded.east, travelled_m = excluded.travelled_m, offsets = excluded.offsets,
              sources = excluded.sources, workouts = excluded.workouts, content = excluded.content, codec = excluded.codec, data = excluded.data,
              merged_at = excluded.merged_at;
          """;
      command.Parameters.AddWithValue("$day", day);
      command.Parameters.AddWithValue("$version", plan.StoredVersion + 1);
      command.Parameters.AddWithValue("$count", result.Points.Count);
      command.Parameters.AddWithValue("$south", (object?)result.Box?.South ?? DBNull.Value);
      command.Parameters.AddWithValue("$west", (object?)result.Box?.West ?? DBNull.Value);
      command.Parameters.AddWithValue("$north", (object?)result.Box?.North ?? DBNull.Value);
      command.Parameters.AddWithValue("$east", (object?)result.Box?.East ?? DBNull.Value);
      command.Parameters.AddWithValue("$travelled", result.TravelledMetres);
      command.Parameters.AddWithValue("$offsets", TimelineReads.OffsetsJson(result.Offsets, dayStart));
      command.Parameters.AddWithValue("$sources", JsonSerializer.Serialize(result.SourcePoints.OrderBy(entry => entry.Key, StringComparer.Ordinal).ToDictionary(entry => entry.Key, entry => entry.Value)));
      command.Parameters.AddWithValue("$workouts", result.WorkoutSignature);
      command.Parameters.AddWithValue("$content", plan.Content);
      command.Parameters.AddWithValue("$codec", codec);
      command.Parameters.AddWithValue("$data", (object?)data ?? DBNull.Value);
      command.Parameters.AddWithValue("$at", mergedAt);
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
    command.CommandText = "DELETE FROM stays WHERE owner_day = $day AND id NOT IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$day", day);
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(result.Stays.Select(stay => stay.Id)));
    command.ExecuteNonQuery();
    foreach (var stay in result.Stays)
    {
      WriteStay(command, stay, mergedAt);
    }

    command.Parameters.Clear();
    command.CommandText = "UPDATE visits SET stay_id = $stay WHERE id = $id AND stay_id IS NOT $stay;";
    var stayParameter = command.Parameters.Add("$stay", SqliteType.Text);
    var visitParameter = command.Parameters.Add("$id", SqliteType.Text);
    foreach (var (visitId, stayId) in result.VisitStays)
    {
      stayParameter.Value = stayId;
      visitParameter.Value = visitId;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
    command.CommandText = "UPDATE moves SET from_stay_id = $from, to_stay_id = $to, activity_id = $activity WHERE id = $id;";
    var from = command.Parameters.Add("$from", SqliteType.Text);
    var to = command.Parameters.Add("$to", SqliteType.Text);
    var activity = command.Parameters.Add("$activity", SqliteType.Text);
    var move = command.Parameters.Add("$id", SqliteType.Text);
    foreach (var links in result.Moves)
    {
      from.Value = (object?)links.FromStayId ?? DBNull.Value;
      to.Value = (object?)links.ToStayId ?? DBNull.Value;
      activity.Value = (object?)links.ActivityId ?? DBNull.Value;
      move.Value = links.MoveId;
      command.ExecuteNonQuery();
    }

    if (plan.DirtyVersion is { } version)
    {
      command.Parameters.Clear();
      command.CommandText = "DELETE FROM timeline_dirty_days WHERE day_utc = $day AND version = $version;";
      command.Parameters.AddWithValue("$day", day);
      command.Parameters.AddWithValue("$version", version);
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
  }

  private static void WriteStay(SqliteCommand command, MergedStay stay, string updatedAt)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO stays (id, owner_day, arrival_utc, departure_utc, latitude, longitude, accuracy_m, radius_m, name, name_source, visit_id, kind,
                           semantic_type, place_key, utc_offset_minutes, zone_name, source_count, sources, found_from_positions, updated_at)
        VALUES ($id, $owner, $arrival, $departure, $lat, $lon, $accuracy, $radius, $name, $nameSource, $visit, $kind, $semantic, $place, $offset, $zone,
                $count, $sources, $found, $at)
        ON CONFLICT (id) DO UPDATE SET owner_day = excluded.owner_day, arrival_utc = excluded.arrival_utc, departure_utc = excluded.departure_utc,
            latitude = excluded.latitude, longitude = excluded.longitude, accuracy_m = excluded.accuracy_m, radius_m = excluded.radius_m,
            name = excluded.name, name_source = excluded.name_source, visit_id = excluded.visit_id, kind = excluded.kind,
            semantic_type = excluded.semantic_type, place_key = excluded.place_key, utc_offset_minutes = excluded.utc_offset_minutes,
            zone_name = excluded.zone_name, source_count = excluded.source_count, sources = excluded.sources,
            found_from_positions = excluded.found_from_positions, updated_at = excluded.updated_at;
        """;
    command.Parameters.AddWithValue("$id", stay.Id);
    command.Parameters.AddWithValue("$owner", StoryTimes.Day(stay.OwnerDay));
    command.Parameters.AddWithValue("$arrival", StoryTimes.Utc(stay.ArrivalUtc));
    command.Parameters.AddWithValue("$departure", StoryTimes.Utc(stay.DepartureUtc));
    command.Parameters.AddWithValue("$lat", Math.Round(stay.Position.Latitude, 6));
    command.Parameters.AddWithValue("$lon", Math.Round(stay.Position.Longitude, 6));
    command.Parameters.AddWithValue("$accuracy", (object?)stay.AccuracyMetres ?? DBNull.Value);
    command.Parameters.AddWithValue("$radius", (object?)stay.RadiusMetres ?? DBNull.Value);
    command.Parameters.AddWithValue("$name", (object?)stay.Name ?? DBNull.Value);
    command.Parameters.AddWithValue("$nameSource", (object?)stay.NameSource ?? DBNull.Value);
    command.Parameters.AddWithValue("$visit", (object?)stay.VisitId ?? DBNull.Value);
    command.Parameters.AddWithValue("$kind", (object?)stay.Kind ?? DBNull.Value);
    command.Parameters.AddWithValue("$semantic", (object?)stay.SemanticType ?? DBNull.Value);
    command.Parameters.AddWithValue("$place", (object?)stay.PlaceKey ?? DBNull.Value);
    command.Parameters.AddWithValue("$offset", (object?)stay.OffsetMinutes ?? DBNull.Value);
    command.Parameters.AddWithValue("$zone", (object?)stay.ZoneName ?? DBNull.Value);
    command.Parameters.AddWithValue("$count", stay.Sources.Count);
    command.Parameters.AddWithValue("$sources", JsonSerializer.Serialize(stay.Sources));
    command.Parameters.AddWithValue("$found", stay.FoundFromPositions ? 1 : 0);
    command.Parameters.AddWithValue("$at", updatedAt);
    command.ExecuteNonQuery();
  }
}
