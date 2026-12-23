using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The lane of a story stage that works on a batch at once (a sweep pass, a weather batch): the work
/// runs outside any write transaction on short-lived read connections and returns the commit the
/// engine writer runs.
/// </summary>
internal sealed class StoryPassLane : IStageLane
{
  private readonly Func<IReadOnlyList<PipelineWorkItem>, CancellationToken, StageBatchCommit> pass;

  public StoryPassLane(Func<IReadOnlyList<PipelineWorkItem>, CancellationToken, StageBatchCommit> pass)
  {
    this.pass = pass;
  }

  public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken) => pass(items, cancellationToken);

  public void Dispose()
  {
  }

  /// <summary>
  /// The results of a pass: every item of the batch succeeded with the output field, and the
  /// changed minnex items are published once the commit is durable.
  /// </summary>
  public static IReadOnlyList<StageItemResult> Results(
      IReadOnlyList<PipelineWorkItem> items,
      FieldName field,
      Func<PipelineWorkItem, string> value,
      ILibraryChangeSink? changes,
      IReadOnlyCollection<string> changedMinnexItems,
      params string[] dimensions)
  {
    var results = new List<StageItemResult>(items.Count);
    for (var index = 0; index < items.Count; index++)
    {
      var item = items[index];
      Action? afterCommit = null;
      if (index == 0 && changes is not null && changedMinnexItems.Count > 0)
      {
        var published = changedMinnexItems.ToArray();
        afterCommit = () => changes.Publish(new LibraryChange(published, LibraryChangeCause.Sweep, dimensions));
      }

      results.Add(new StageItemResult(
          item.ItemId,
          new StageExecutionResult(true, new Dictionary<string, string>(StringComparer.Ordinal) { [field.Value] = value(item) }),
          afterCommit));
    }

    return results;
  }
}

/// <summary>A stored workout link of one minnex item.</summary>
internal sealed record StoredLink(
    string MinnexItemId,
    string ActivityId,
    double SecondsFromStart,
    double? RouteLatitude,
    double? RouteLongitude,
    int? Elevation,
    double? KmAlong,
    bool Edge,
    int ClockShiftMinutes,
    int? OffMetres,
    bool LeftOut,
    bool PlacesItem)
{
  public static StoredLink From(string minnexItemId, WorkoutLink link) => new(
      minnexItemId,
      link.WorkoutId,
      Math.Round(link.SecondsFromStart, 1),
      link.RoutePosition?.Latitude,
      link.RoutePosition?.Longitude,
      link.Elevation,
      link.KmAlong,
      link.Edge,
      link.ClockShiftMinutes,
      link.OffMetres,
      link.LeftOut,
      link.PlacesItem);
}

/// <summary>
/// Links minnex items to workouts (<see cref="WorkoutLinker"/>) and writes what changed: the links of
/// the items in scope, and the clock corrections of the workouts in scope.
/// </summary>
internal static class WorkoutLinking
{
  public static LinkItem ToLinkItem(StoryItem item) =>
      new(item.Ordinal, item.Time, item.Gps, item.CameraModel, item.HasPlacementOfItsOwn, item.LeftOutOf);

  /// <summary>The links and corrections of the items against the workouts, keyed by minnex item id.</summary>
  public static (Dictionary<string, StoredLink> Links, IReadOnlyList<ClockCorrection> Corrections) Link(IReadOnlyList<StoryItem> items, IReadOnlyList<LinkWorkout> workouts)
  {
    var result = WorkoutLinker.Link(items.Select(ToLinkItem).ToArray(), workouts);
    var idOf = new Dictionary<long, string>(items.Count);
    foreach (var item in items)
    {
      idOf[item.Ordinal] = item.Id;
    }

    var links = new Dictionary<string, StoredLink>(result.Links.Count, StringComparer.Ordinal);
    foreach (var link in result.Links)
    {
      var id = idOf[link.ItemId];
      links[id] = StoredLink.From(id, link);
    }

    return (links, result.Corrections);
  }

  /// <summary>The stored links of the given minnex items, or of every item when <paramref name="minnexItemIds"/> is null.</summary>
  public static Dictionary<string, StoredLink> LoadLinks(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT minnex_item_id, activity_id, seconds_from_start, route_latitude, route_longitude, elevation_m, km_along, edge,
               clock_shift_minutes, off_m, left_out, places_item
        FROM activity_links
        """ + (minnexItemIds is null ? ";" : " WHERE minnex_item_id IN (SELECT value FROM json_each($ids));");
    if (minnexItemIds is not null)
    {
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    }

    var links = new Dictionary<string, StoredLink>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      links[reader.GetString(0)] = new StoredLink(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetDouble(2),
          reader.IsDBNull(3) ? null : reader.GetDouble(3),
          reader.IsDBNull(4) ? null : reader.GetDouble(4),
          reader.IsDBNull(5) ? null : reader.GetInt32(5),
          reader.IsDBNull(6) ? null : reader.GetDouble(6),
          reader.GetInt64(7) == 1,
          reader.GetInt32(8),
          reader.IsDBNull(9) ? null : reader.GetInt32(9),
          reader.GetInt64(10) == 1,
          reader.GetInt64(11) == 1);
    }

    return links;
  }

  /// <summary>The minnex items linked to any of the workouts.</summary>
  public static IReadOnlyList<string> ItemsLinkedTo(SqliteConnection connection, IReadOnlyCollection<string> activityIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id FROM activity_links WHERE activity_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(activityIds));
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>The minnex items whose link differs between <paramref name="before"/> and <paramref name="after"/> within the scope.</summary>
  public static IReadOnlyList<string> Changed(IEnumerable<string> scope, IReadOnlyDictionary<string, StoredLink> before, IReadOnlyDictionary<string, StoredLink> after) =>
      scope.Where(id => !Equals(before.GetValueOrDefault(id), after.GetValueOrDefault(id))).Distinct(StringComparer.Ordinal).ToArray();

  /// <summary>
  /// Links the dirty minnex items again, with the neighbours that share a workout with them: clock corrections are
  /// worked out per workout and camera model over every item of the workout. Returns the items whose link changed,
  /// the links of the scope, the corrections, and the workouts whose corrections the scope decides.
  /// </summary>
  public static (IReadOnlyList<string> Changed, Dictionary<string, StoredLink> After, IReadOnlyList<ClockCorrection> Corrections, HashSet<string> Affected) Relink(
      SqliteConnection connection,
      IReadOnlyCollection<string> dirtyIds,
      IReadOnlyList<LinkWorkout> workouts,
      IReadOnlyCollection<string> alsoAffected,
      CancellationToken cancellationToken)
  {
    var affected = new HashSet<string>(alsoAffected, StringComparer.Ordinal);
    if (dirtyIds.Count == 0)
    {
      return (Array.Empty<string>(), new Dictionary<string, StoredLink>(StringComparer.Ordinal), Array.Empty<ClockCorrection>(), affected);
    }

    var dirtySet = dirtyIds.ToHashSet(StringComparer.Ordinal);
    var dirty = StoryItems.Load(connection, dirtyIds, cancellationToken);
    var first = Link(dirty, workouts).Links;
    var stored = LoadLinks(connection, dirtyIds);
    affected.UnionWith(first.Values.Select(link => link.ActivityId));
    affected.UnionWith(stored.Values.Select(link => link.ActivityId));
    var neighbourIds = affected.Count == 0 ? Array.Empty<string>() : ItemsLinkedTo(connection, affected).Where(id => !dirtySet.Contains(id)).ToArray();
    var scope = neighbourIds.Length == 0 ? dirty : dirty.Concat(StoryItems.Load(connection, neighbourIds, cancellationToken)).ToArray();
    var scopeIds = dirtyIds.Concat(neighbourIds).ToArray();
    var before = LoadLinks(connection, scopeIds);
    var (after, corrections) = Link(scope, workouts);
    return (Changed(scopeIds, before, after), after, corrections, affected);
  }

  /// <summary>Writes the links of the changed items (removing the ones without a link now) and replaces the corrections of the workouts in scope.</summary>
  public static void Write(
      SqliteCommand command,
      IReadOnlyList<string> changed,
      IReadOnlyDictionary<string, StoredLink> links,
      IReadOnlyCollection<string>? correctionScope,
      IReadOnlyList<ClockCorrection> corrections,
      string updatedAt)
  {
    foreach (var id in changed)
    {
      command.Parameters.Clear();
      if (!links.TryGetValue(id, out var link))
      {
        command.CommandText = "DELETE FROM activity_links WHERE minnex_item_id = $id;";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
        continue;
      }

      command.CommandText = """
          INSERT INTO activity_links (minnex_item_id, activity_id, seconds_from_start, route_latitude, route_longitude, elevation_m, km_along, edge,
              clock_shift_minutes, off_m, left_out, places_item, updated_at)
          VALUES ($id, $activity, $seconds, $lat, $lon, $elevation, $km, $edge, $shift, $off, $leftOut, $places, $updatedAt)
          ON CONFLICT (minnex_item_id) DO UPDATE SET activity_id = excluded.activity_id, seconds_from_start = excluded.seconds_from_start,
              route_latitude = excluded.route_latitude, route_longitude = excluded.route_longitude, elevation_m = excluded.elevation_m,
              km_along = excluded.km_along, edge = excluded.edge, clock_shift_minutes = excluded.clock_shift_minutes, off_m = excluded.off_m,
              left_out = excluded.left_out, places_item = excluded.places_item, updated_at = excluded.updated_at;
          """;
      command.Parameters.AddWithValue("$id", id);
      command.Parameters.AddWithValue("$activity", link.ActivityId);
      command.Parameters.AddWithValue("$seconds", link.SecondsFromStart);
      command.Parameters.AddWithValue("$lat", (object?)link.RouteLatitude ?? DBNull.Value);
      command.Parameters.AddWithValue("$lon", (object?)link.RouteLongitude ?? DBNull.Value);
      command.Parameters.AddWithValue("$elevation", (object?)link.Elevation ?? DBNull.Value);
      command.Parameters.AddWithValue("$km", (object?)link.KmAlong ?? DBNull.Value);
      command.Parameters.AddWithValue("$edge", link.Edge ? 1 : 0);
      command.Parameters.AddWithValue("$shift", link.ClockShiftMinutes);
      command.Parameters.AddWithValue("$off", (object?)link.OffMetres ?? DBNull.Value);
      command.Parameters.AddWithValue("$leftOut", link.LeftOut ? 1 : 0);
      command.Parameters.AddWithValue("$places", link.PlacesItem ? 1 : 0);
      command.Parameters.AddWithValue("$updatedAt", updatedAt);
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
    if (correctionScope is null)
    {
      command.CommandText = "DELETE FROM clock_corrections;";
    }
    else
    {
      command.CommandText = "DELETE FROM clock_corrections WHERE activity_id IN (SELECT value FROM json_each($ids));";
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(correctionScope));
    }

    command.ExecuteNonQuery();
    foreach (var correction in corrections.Where(correction => correctionScope is null || correctionScope.Contains(correction.WorkoutId)))
    {
      command.Parameters.Clear();
      command.CommandText = """
          INSERT INTO clock_corrections (activity_id, camera_model, shift_minutes, median_at_zero_m, median_at_shift_m, gps_items, placed_items)
          VALUES ($activity, $model, $shift, $zero, $atShift, $gps, $placed);
          """;
      command.Parameters.AddWithValue("$activity", correction.WorkoutId);
      command.Parameters.AddWithValue("$model", correction.CameraModel);
      command.Parameters.AddWithValue("$shift", correction.ShiftMinutes);
      command.Parameters.AddWithValue("$zero", Math.Round(correction.MedianMetresAtZero, 1));
      command.Parameters.AddWithValue("$atShift", Math.Round(correction.MedianMetresAtShift, 1));
      command.Parameters.AddWithValue("$gps", correction.GpsItems);
      command.Parameters.AddWithValue("$placed", correction.PlacedItems);
      command.ExecuteNonQuery();
    }
  }
}

/// <summary>
/// The <c>merge_workouts</c> sweep of a track import: one workout per session (<see cref="WorkoutSessions.Merge"/>)
/// over the sources that start within a day of the sources that changed (those of the pass's track files, sources
/// no merge placed yet, and workouts that lost a source), keeping each workout's permanent id through its sources,
/// the ids of other exports its sources carry, or the same session read anew; then the photo links and clock
/// corrections around the workouts that changed. Nothing outside those days is read. The days and trips of the
/// photos whose link changed, and of the trips on the changed workouts' days, are asked to be made again: a trip
/// lists the workouts of its days.
/// </summary>
internal sealed class MergeWorkoutsStageExecutor : IBatchStageExecutor
{
  /// <summary>Track files per pass.</summary>
  public const int FilesPerPass = 2_000;

  /// <summary>Sources this far before and after a changed one are merged again with it.</summary>
  public static readonly TimeSpan Margin = TimeSpan.FromDays(1);

  private readonly Func<DateTimeOffset> utcNow;
  private readonly Func<string> newId;
  private readonly ILibraryChangeSink? changes;
  private readonly EngineDerivationRequests? derivations;

  /// <param name="derivations">Where the days and trips around the changed workouts are asked to be made again.</param>
  public MergeWorkoutsStageExecutor(ILibraryChangeSink? changes = null, Func<DateTimeOffset>? utcNow = null, Func<string>? newId = null, EngineDerivationRequests? derivations = null)
  {
    this.changes = changes;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.newId = newId ?? (() => $"activity_{Guid.CreateVersion7():N}");
    this.derivations = derivations;
  }

  public StageId StageId => StoryStageContracts.MergeWorkoutsStageId;

  public StageLaneProfile LaneProfile { get; } = new(FilesPerPass, 1);

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new StoryPassLane((items, cancellationToken) => Pass(context.DatabasePath, context.JobId, items, cancellationToken));
  }

  /// <summary>
  /// The days to merge again: each changed span widened by a day on both sides, overlapping ones joined, in time order.
  /// </summary>
  public static IReadOnlyList<(DateTime From, DateTime To)> Windows(IEnumerable<(DateTime Start, DateTime End)> spans)
  {
    var windows = new List<(DateTime From, DateTime To)>();
    foreach (var (start, end) in spans.Select(span => (span.Start - Margin, (span.End > span.Start ? span.End : span.Start) + Margin)).OrderBy(span => span.Item1))
    {
      if (windows.Count > 0 && start <= windows[^1].To)
      {
        windows[^1] = (windows[^1].From, end > windows[^1].To ? end : windows[^1].To);
      }
      else
      {
        windows.Add((start, end));
      }
    }

    return windows;
  }

  public StageBatchCommit Pass(string databasePath, string jobId, IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
  {
    IReadOnlyList<Workout> workouts = Array.Empty<Workout>();
    IReadOnlyList<StoredWorkoutSource> sources = Array.Empty<StoredWorkoutSource>();
    Workout[] changedWorkouts = Array.Empty<Workout>();
    string[] removed = Array.Empty<string>();
    IReadOnlyList<string> changedItems = Array.Empty<string>();
    Dictionary<string, StoredLink> after = new(StringComparer.Ordinal);
    IReadOnlyList<ClockCorrection> corrections = Array.Empty<ClockCorrection>();
    HashSet<string> affected = new(StringComparer.Ordinal);
    IReadOnlyList<string> tripMembers = Array.Empty<string>();
    long version;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      // Merging and linking both write the workout links: they share one version.
      version = StorySweepVersions.Read(connection, StoryStageContracts.LinkWorkoutsStageId);
      var windows = Windows(WorkoutSourceRows.ChangedSpans(connection, FileKeysOf(connection, jobId, items)));
      if (windows.Count > 0)
      {
        var inWindows = WorkoutSourceRows.LoadStartingIn(connection, windows, cancellationToken);
        var stored = windows.SelectMany(window => ActivityRows.LoadStartingIn(connection, window.From, window.To, cancellationToken))
            .Select(activity => activity.Id)
            .Concat(inWindows.Select(source => source.ActivityId).OfType<string>())
            .ToHashSet(StringComparer.Ordinal);
        // A workout of these days may hold a source that starts outside them: its sources are loaded too.
        var storedActivities = ActivityRows.LoadSpans(connection, stored, cancellationToken);
        var loadedPerWorkout = inWindows.Where(source => source.ActivityId is not null).GroupBy(source => source.ActivityId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var incomplete = storedActivities.Where(activity => loadedPerWorkout.GetValueOrDefault(activity.Id) < activity.SourceCount).Select(activity => activity.Id).ToArray();
        var loaded = inWindows.Select(source => source.Source.SourceKey).ToHashSet(StringComparer.Ordinal);
        sources = inWindows
            .Concat(WorkoutSourceRows.LoadOf(connection, incomplete, cancellationToken).Where(source => !loaded.Contains(source.Source.SourceKey)))
            .ToArray();
        var storedWorkouts = storedActivities
            .Select(activity => new StoredWorkoutSpan(activity.Id, activity.StartUtc, activity.EndUtc, activity.Sport))
            .ToArray();
        var prior = sources.Where(source => source.ActivityId is not null).ToDictionary(source => source.Source.SourceKey, source => source.ActivityId!, StringComparer.Ordinal);
        // An id of another export may name a workout outside these days that keeps its own sources: that workout
        // keeps its id, so only the ids of the workouts loaded here, or of workouts that are gone, may be claimed.
        var externalIds = ExternalIdRows.Load(connection, sources.SelectMany(source => source.Source.Traits.ExternalIds));
        var elsewhere = ActivityRows.LoadSpans(connection, [.. externalIds.Values.Where(id => !stored.Contains(id)).Distinct(StringComparer.Ordinal)], cancellationToken)
            .Select(activity => activity.Id)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var (externalId, _) in externalIds.Where(pair => elsewhere.Contains(pair.Value)).ToArray())
        {
          externalIds.Remove(externalId);
        }

        workouts = WorkoutSessions.Merge(sources.Select(source => source.Source), prior, newId, externalIds, storedWorkouts);
        var kept = workouts.Select(workout => workout.Id).ToHashSet(StringComparer.Ordinal);
        var storedSignatures = ActivityRows.StoredSignatures(connection, [.. stored.Concat(kept).Distinct(StringComparer.Ordinal)]);
        removed = stored.Where(id => !kept.Contains(id)).Order(StringComparer.Ordinal).ToArray();
        changedWorkouts = workouts.Where(workout => storedSignatures.GetValueOrDefault(workout.Id) != ActivityRows.Signature(workout)).ToArray();

        // Links around the workouts that changed or went: items taken on their days, and items linked to them.
        var touched = changedWorkouts.Select(workout => (workout.StartUtc, workout.EndUtc))
            .Concat(storedWorkouts.Where(workout => removed.Contains(workout.Id) || changedWorkouts.Any(changed => changed.Id == workout.Id)).Select(workout => (workout.StartUtc, workout.EndUtc)))
            .ToArray();
        if (touched.Length > 0)
        {
          var dirty = new HashSet<string>(StringComparer.Ordinal);
          foreach (var (from, to) in Windows(touched))
          {
            dirty.UnionWith(StoryItems.IdsCapturedBetween(connection, DateOnly.FromDateTime(from), DateOnly.FromDateTime(to).AddDays(1)));
          }

          var goneOrChanged = removed.Concat(changedWorkouts.Select(workout => workout.Id)).ToArray();
          dirty.UnionWith(WorkoutLinking.ItemsLinkedTo(connection, goneOrChanged));
          var near = Windows(touched).SelectMany(window => ActivityRows.LoadStartingIn(connection, window.From - Margin, window.To + Margin, cancellationToken))
              .Where(activity => !kept.Contains(activity.Id) && !removed.Contains(activity.Id))
              .GroupBy(activity => activity.Id, StringComparer.Ordinal)
              .Select(group => group.First().ToLinkWorkout());
          var linkWorkouts = workouts.Select(ToLinkWorkout).Concat(near).ToArray();
          (changedItems, after, corrections, affected) = WorkoutLinking.Relink(connection, dirty, linkWorkouts, goneOrChanged, cancellationToken);
          tripMembers = TripMembersOn(connection, Windows(touched));
        }
      }
    }

    var assignments = workouts.SelectMany(workout => workout.Sources.Select(source => (source.SourceKey, workout.Id))).ToDictionary(entry => entry.SourceKey, entry => entry.Id, StringComparer.Ordinal);
    var moved = sources.Where(source => source.ActivityId != assignments.GetValueOrDefault(source.Source.SourceKey)).Select(source => source.Source.SourceKey).ToArray();
    var updatedAt = utcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    var count = workouts.Count.ToString(CultureInfo.InvariantCulture);
    return command =>
    {
      if (!StorySweepVersions.TryAdvance(command, StoryStageContracts.LinkWorkoutsStageId, version))
      {
        return Array.Empty<StageItemResult>();
      }

      foreach (var workout in changedWorkouts)
      {
        ActivityRows.Upsert(command, workout, updatedAt);
      }

      foreach (var sourceKey in moved)
      {
        command.Parameters.Clear();
        command.CommandText = "UPDATE activity_sources SET activity_id = $activity WHERE source_key = $key;";
        command.Parameters.AddWithValue("$activity", (object?)assignments.GetValueOrDefault(sourceKey) ?? DBNull.Value);
        command.Parameters.AddWithValue("$key", sourceKey);
        command.ExecuteNonQuery();
      }

      foreach (var id in removed)
      {
        command.Parameters.Clear();
        command.CommandText = "DELETE FROM activities WHERE id = $id; DELETE FROM activity_weather WHERE activity_id = $id;";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
      }

      ExternalIdRows.Write(command, changedWorkouts);
      if (changedItems.Count > 0 || affected.Count > 0)
      {
        WorkoutLinking.Write(command, changedItems, after, affected, corrections, updatedAt);
      }

      var results = StoryPassLane.Results(items, StoryStageContracts.ActivitiesField, _ => count, changes, changedItems, StoryFacets.WorkoutDimension);
      var stories = changedItems.Concat(tripMembers).Distinct(StringComparer.Ordinal).ToArray();
      if (stories.Length == 0 || derivations is not { } requests)
      {
        return results;
      }

      // For the import that read the workouts: the job's own, or the photo import that started it.
      var requested = requests.Save(command, EngineDerivationRequests.WorkoutStories, stories, EngineReason.OfJob(command, jobId, EngineDerivationRequests.WorkoutStories, changedWorkouts.Length));
      if (results.Count == 0)
      {
        // No result carries an after-commit action: the request is pending now. The job it starts waits for the
        // write turn this commit holds, so it reads the merged workouts.
        requested();
        return results;
      }

      var publish = results[0].AfterCommit;
      return [results[0] with { AfterCommit = () => { publish?.Invoke(); requested(); } }, .. results.Skip(1)];
    };
  }

  /// <summary>
  /// One member of each stored trip whose days meet the windows: find_trips finds a trip again around its members'
  /// days, so one member is enough for it to list the workouts of its days anew. Reads the trips, never the photos.
  /// </summary>
  private static IReadOnlyList<string> TripMembersOn(SqliteConnection connection, IReadOnlyList<(DateTime From, DateTime To)> windows)
  {
    if (windows.Count == 0)
    {
      return Array.Empty<string>();
    }

    var trips = new List<string>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT id, first_day, last_day FROM trips;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var first = StoryTimes.ParseDay(reader.GetString(1));
        var last = StoryTimes.ParseDay(reader.GetString(2));
        if (windows.Any(window => first <= DateOnly.FromDateTime(window.To) && last >= DateOnly.FromDateTime(window.From)))
        {
          trips.Add(reader.GetString(0));
        }
      }
    }

    if (trips.Count == 0)
    {
      return Array.Empty<string>();
    }

    using var members = connection.CreateCommand();
    members.CommandText = "SELECT (SELECT minnex_item_id FROM trip_items WHERE trip_id = t.value LIMIT 1) FROM json_each($trips) AS t;";
    members.Parameters.AddWithValue("$trips", JsonSerializer.Serialize(trips));
    var ids = new List<string>(trips.Count);
    using var rows = members.ExecuteReader();
    while (rows.Read())
    {
      if (!rows.IsDBNull(0))
      {
        ids.Add(rows.GetString(0));
      }
    }

    return ids;
  }

  /// <summary>
  /// The content keys of the pass's track files (a track import's items are the files it reads) that this job read. A
  /// file whose content was read before is no change.
  /// </summary>
  private static IReadOnlyList<string> FileKeysOf(SqliteConnection connection, string jobId, IReadOnlyList<PipelineWorkItem> items)
  {
    var pathKeys = items.Select(item => item.FilePath).OfType<string>().Where(path => path.Length > 0)
        .Select(ReadTracksStageExecutor.PathKey)
        .Distinct(StringComparer.Ordinal)
        .ToArray();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT DISTINCT p.file_key FROM track_file_paths p JOIN track_files f ON f.file_key = p.file_key
        WHERE p.path_key IN (SELECT value FROM json_each($paths)) AND f.read_job = $job;
        """;
    command.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(pathKeys));
    command.Parameters.AddWithValue("$job", jobId);
    var files = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      files.Add(reader.GetString(0));
    }

    return files;
  }

  private static LinkWorkout ToLinkWorkout(Workout workout) =>
      new(workout.Id, workout.StartUtc, workout.EndUtc, workout.OffsetMinutes, workout.Numbers.FullRoute.Count > 0 ? new WorkoutRoute(workout.Numbers.FullRoute) : null);
}

/// <summary>
/// The <c>link_workouts</c> sweep: links the minnex items of the pass to the workouts they were taken
/// during, with the neighbours that share a workout with them (clock corrections are worked out per
/// workout and camera model over every item of the workout).
/// </summary>
internal sealed class LinkWorkoutsStageExecutor : IBatchStageExecutor
{
  /// <summary>The most minnex items one pass takes: results appear during an import.</summary>
  public const int ItemsPerPass = 5_000;

  private readonly Func<DateTimeOffset> utcNow;
  private readonly ILibraryChangeSink? changes;
  private readonly object cacheGate = new();
  private (string Key, IReadOnlyList<LinkWorkout> Workouts)? cache;

  public LinkWorkoutsStageExecutor(ILibraryChangeSink? changes = null, Func<DateTimeOffset>? utcNow = null)
  {
    this.changes = changes;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
  }

  public StageId StageId => StoryStageContracts.LinkWorkoutsStageId;

  public StageLaneProfile LaneProfile { get; } = new(ItemsPerPass, 1);

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new StoryPassLane((items, cancellationToken) => Pass(context.DatabasePath, items, cancellationToken));
  }

  public StageBatchCommit Pass(string databasePath, IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
  {
    var ids = items.Select(item => item.MinnexItemId).Where(id => id is not null).Select(id => id!).Distinct(StringComparer.Ordinal).ToArray();
    IReadOnlyList<string> changed = Array.Empty<string>();
    Dictionary<string, StoredLink> after = new(StringComparer.Ordinal);
    IReadOnlyList<ClockCorrection> corrections = Array.Empty<ClockCorrection>();
    HashSet<string> affected = new(StringComparer.Ordinal);
    long version;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      version = StorySweepVersions.Read(connection, StoryStageContracts.LinkWorkoutsStageId);
      var workouts = Workouts(connection, cancellationToken);
      if (ids.Length > 0 && (workouts.Count > 0 || HasLinks(connection, ids)))
      {
        (changed, after, corrections, affected) = WorkoutLinking.Relink(connection, ids, workouts, [], cancellationToken);
      }
    }

    var updatedAt = utcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    return command =>
    {
      if (!StorySweepVersions.TryAdvance(command, StoryStageContracts.LinkWorkoutsStageId, version))
      {
        return Array.Empty<StageItemResult>();
      }

      if (changed.Count > 0 || affected.Count > 0)
      {
        WorkoutLinking.Write(command, changed, after, affected, corrections, updatedAt);
      }

      return StoryPassLane.Results(
          items,
          StoryStageContracts.ActivityLinkField,
          item => item.MinnexItemId is { } id && after.TryGetValue(id, out var link) ? link.ActivityId : "none",
          changes,
          changed,
          StoryFacets.WorkoutDimension);
    };
  }

  private static bool HasLinks(SqliteConnection connection, IReadOnlyCollection<string> ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM activity_links WHERE minnex_item_id IN (SELECT value FROM json_each($ids)));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
  }

  /// <summary>Every workout with its full route; kept while no workout changed.</summary>
  private IReadOnlyList<LinkWorkout> Workouts(SqliteConnection connection, CancellationToken cancellationToken)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COUNT(*) || '|' || COALESCE(MAX(updated_at), '') FROM activities;";
    var key = (string)command.ExecuteScalar()!;
    lock (cacheGate)
    {
      if (cache is { } cached && cached.Key == key)
      {
        return cached.Workouts;
      }
    }

    var workouts = ActivityRows.LoadAll(connection, withRoutes: true, cancellationToken).Select(activity => activity.ToLinkWorkout()).ToArray();
    lock (cacheGate)
    {
      cache = (key, workouts);
    }

    return workouts;
  }
}

/// <summary>
/// The version of a story sweep's results. A pass reads it before it reads anything else and
/// raises it in its commit only when no other pass committed in between; otherwise the pass commits
/// nothing and returns no results, so the engine gives its items back to run again on fresh data.
/// </summary>
internal static class StorySweepVersions
{
  public static long Read(SqliteConnection connection, StageId stage)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT version FROM story_sweep_versions WHERE stage_id = $stage;";
    command.Parameters.AddWithValue("$stage", stage.Value);
    return command.ExecuteScalar() is long version ? version : 0;
  }

  /// <summary>Raises the version from <paramref name="seen"/>; false when another pass committed since.</summary>
  public static bool TryAdvance(SqliteCommand command, StageId stage, long seen)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO story_sweep_versions (stage_id, version) VALUES ($stage, 1)
        ON CONFLICT (stage_id) DO UPDATE SET version = version + 1 WHERE version = $seen
        RETURNING version;
        """;
    command.Parameters.AddWithValue("$stage", stage.Value);
    command.Parameters.AddWithValue("$seen", seen);
    return command.ExecuteScalar() is long version && version == seen + 1;
  }
}
