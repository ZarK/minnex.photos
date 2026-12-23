using System.Globalization;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The <c>place_in_time</c> sweep: an inferred place for minnex items without a position of their
/// own, from a workout route at their time, a near-identical copy with GPS, the location history
/// (its positions around the moment, its stays), a photo with GPS taken within 15 minutes, or the
/// location history's nearest position where it shows the person staying (<see cref="PlaceInTime"/>). Each pass takes the claimed
/// items and their neighbours: the items without a position within 15 minutes of a claimed item
/// with GPS, the items it placed before, and its near-identical copies, so a photo with GPS that
/// arrives later still places the photos around it. It reads only the items within 30 minutes of the
/// pass, the look-alikes, the stays and the days of the location history it needs, never the whole library. An inferred place never
/// becomes GPS; "Not here" removes it for good; a saved image keeps it as context only. The place
/// row of an inferred item takes the name of the GPS photos it came from and whose place follows.
/// </summary>
internal sealed class PlaceInTimeStageExecutor : IBatchStageExecutor
{
  /// <summary>The subtask counter of inferred places by source; <c>none</c> counts items that got none.</summary>
  public const string InferredCounter = "inferred_place";

  /// <summary>Items within this span of a pass's items are read, so every neighbour sees all of its candidates.</summary>
  private static readonly TimeSpan ReadWindow = TimeSpan.FromMinutes(2 * PlaceInTime.NearbyMinutes);

  private static readonly TimeSpan NearbyWindow = TimeSpan.FromMinutes(PlaceInTime.NearbyMinutes);

  private readonly string databasePath;
  private readonly Func<IPlaceInferenceSources?> sources;
  private readonly Func<ILibraryChangeSink?> changes;
  private readonly Func<DateTimeOffset> clock;

  public PlaceInTimeStageExecutor(string databasePath, Func<IPlaceInferenceSources?>? sources = null, Func<ILibraryChangeSink?>? changes = null, Func<DateTimeOffset>? utcNow = null, int batchSize = 2_000)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.sources = sources ?? (() => null);
    this.changes = changes ?? (() => null);
    clock = utcNow ?? (() => DateTimeOffset.UtcNow);
    LaneProfile = new StageLaneProfile(batchSize, 1);
  }

  public StageId StageId => PipelineReferenceStages.PlaceInTimeStageId;

  /// <summary>
  /// Where a pass asks for the place names, weather and day captions of the photos around its items that it placed
  /// again (<see cref="EngineDerivationRequests.NeighbourPlaces"/>): the job that claimed the items runs those
  /// stages for them only.
  /// </summary>
  public EngineDerivationRequests? Derivations { get; init; }

  /// <summary>One pass at a time, over up to a few thousand claimed items.</summary>
  public StageLaneProfile LaneProfile { get; }

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    return new Lane(this, context.JobId, context.SubtaskId, PlaceStageJobs.CauseOf(databasePath, context.JobId, LibraryChangeCause.Sweep));
  }

  private sealed class Lane : IStageLane
  {
    private readonly PlaceInTimeStageExecutor executor;
    private readonly string jobId;
    private readonly string subtaskId;
    private readonly LibraryChangeCause cause;

    public Lane(PlaceInTimeStageExecutor executor, string jobId, string subtaskId, LibraryChangeCause cause)
    {
      this.executor = executor;
      this.jobId = jobId;
      this.subtaskId = subtaskId;
      this.cause = cause;
    }

    public StageBatchCommit ExecuteBatch(IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken)
    {
      ArgumentNullException.ThrowIfNull(items);
      cancellationToken.ThrowIfCancellationRequested();
      Dictionary<string, string> resolved;
      using (var connection = PipelineSqlite.OpenRead(executor.databasePath))
      {
        resolved = PlaceStageJobs.ResolveMinnexItems(connection, items);
      }

      var pass = executor.Plan(resolved.Values.Distinct(StringComparer.Ordinal).ToArray(), cancellationToken);
      return command =>
      {
        var changed = executor.Write(command, pass, out var written);
        var results = new List<StageItemResult>(items.Count);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var item in items)
        {
          if (!resolved.TryGetValue(item.ItemId, out var minnexItemId))
          {
            results.Add(new StageItemResult(item.ItemId, Completed("none", null)));
            continue;
          }

          if (!written.Contains(minnexItemId))
          {
            // Its inputs changed since the pass read them: a later pass takes it again.
            continue;
          }

          var how = pass.Found.TryGetValue(minnexItemId, out var found) ? found.How : "none";
          counts[how] = counts.GetValueOrDefault(how) + 1;
          results.Add(new StageItemResult(item.ItemId, Completed(how, minnexItemId)));
        }

        SubtaskCounts.Add(command, subtaskId, counts.Select(count => new SubtaskCount(InferredCounter, count.Key, count.Value)));
        if (changed.Count > 0 && results.Count > 0)
        {
          var sink = executor.changes();
          results[0] = results[0] with { AfterCommit = () => sink?.Publish(new LibraryChange(changed, cause, PlaceFacetSources.Dimensions)) };

          // The photos around the claimed items that this pass placed again are in no job that names their place,
          // fetches their weather or sums up their day; they are asked for with the pass's commit.
          var claimed = resolved.Values.ToHashSet(StringComparer.Ordinal);
          var neighbours = changed.Where(id => !claimed.Contains(id)).ToArray();
          if (neighbours.Length > 0 && executor.Derivations is { } derivations)
          {
            var requested = derivations.Save(command, EngineDerivationRequests.NeighbourPlaces, neighbours, EngineReason.OfJob(command, jobId, EngineDerivationRequests.NeighbourPlaces));
            results[0] = results[0] with { AfterCommit = CopyStageSupport.Then(results[0].AfterCommit, requested) };
          }
        }

        return results;
      };
    }

    private static StageExecutionResult Completed(string how, string? minnexItemId) => new(
        Success: true,
        OutputFields: new Dictionary<string, string>(StringComparer.Ordinal) { [PipelineReferenceStages.InferredLocationField.Value] = how },
        MinnexItemId: minnexItemId);

    public void Dispose()
    {
    }
  }

  /// <summary>What one pass found: the items it decides (the claimed items and their neighbours) with their inputs, and the inferred places.</summary>
  private sealed record PassPlan(
      IReadOnlyDictionary<string, PlaceItemInputs> Targets,
      IReadOnlyDictionary<string, StoredInferredPlace> Found,
      PlaceRecords Records);

  private PassPlan Plan(IReadOnlyCollection<string> dirty, CancellationToken cancellationToken)
  {
    var sources = this.sources();
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var universe = PlaceInputReader.Read(connection, dirty, sources);
    var dirtyInputs = universe.Values.ToArray();

    // Items that a claimed item placed before: a new time or a new position of it changes them.
    var placedFrom = PlaceInputReader.Read(connection, ItemsPlacedFrom(connection, universe.Keys).Where(id => !universe.ContainsKey(id)).ToArray(), sources);
    Merge(universe, placedFrom);

    // Everything within 30 minutes of a claimed item or of an item it placed: the candidates of
    // the claimed items and of their neighbours, also where a claimed item's new time took it far
    // from the items it placed.
    var moments = dirtyInputs.Concat(placedFrom.Values).Where(item => item.Time.IsReal).Select(item => item.Time.Local!.Value).ToArray();
    var around = ItemsAround(connection, moments);
    Merge(universe, PlaceInputReader.Read(connection, around.Where(id => !universe.ContainsKey(id)).ToArray(), sources));
    cancellationToken.ThrowIfCancellationRequested();

    var targets = new Dictionary<string, PlaceItemInputs>(StringComparer.Ordinal);
    foreach (var item in dirtyInputs)
    {
      targets[item.MinnexItemId] = item;
    }

    var gpsClocks = dirtyInputs
        .Where(item => item.Gps is { IsNullIsland: false } && item.Time.IsReal)
        .Select(item => item.Time.Local!.Value.Ticks)
        .Order()
        .ToArray();
    foreach (var item in universe.Values)
    {
      if (targets.ContainsKey(item.MinnexItemId) || item.HasPositionOfItsOwn)
      {
        continue;
      }

      if ((item.Inferred?.FromMinnexItemId is { } from && targets.ContainsKey(from))
          || (item.Time.IsReal && NearAny(gpsClocks, item.Time.Local!.Value.Ticks)))
      {
        targets[item.MinnexItemId] = item;
      }
    }

    // Near-identical copies: a claimed item with GPS places its copies, and each target reads its own.
    var lookAlikes = new Dictionary<string, IReadOnlyList<(string MinnexItemId, float Cosine)>>(StringComparer.Ordinal);
    if (sources is not null)
    {
      foreach (var (id, list) in sources.LookAlikes(connection, targets.Keys.ToArray(), PlaceInTime.CopyCosine))
      {
        lookAlikes[id] = list;
      }

      var copies = lookAlikes
          .Where(entry => universe.TryGetValue(entry.Key, out var item) && item.Gps is { IsNullIsland: false })
          .SelectMany(entry => entry.Value.Select(alike => alike.MinnexItemId))
          .Where(id => !targets.ContainsKey(id))
          .Distinct(StringComparer.Ordinal)
          .ToArray();
      Merge(universe, PlaceInputReader.Read(connection, copies.Where(id => !universe.ContainsKey(id)).ToArray(), sources));
      var added = new List<string>();
      foreach (var id in copies)
      {
        if (universe.TryGetValue(id, out var copy) && !copy.HasPositionOfItsOwn)
        {
          targets[id] = copy;
          added.Add(id);
        }
      }

      foreach (var (id, list) in sources.LookAlikes(connection, added, PlaceInTime.CopyCosine))
      {
        lookAlikes[id] = list;
      }

      Merge(universe, PlaceInputReader.Read(
          connection,
          lookAlikes.Values.SelectMany(list => list.Select(alike => alike.MinnexItemId)).Where(id => !universe.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToArray(),
          sources));
    }

    cancellationToken.ThrowIfCancellationRequested();
    var targetIds = targets.Keys.ToArray();
    var routes = sources?.RouteLinks(connection, targetIds) ?? new Dictionary<string, (string, GeoPoint)>();
    var contentTypes = sources?.ContentTypes(connection, targetIds) ?? new Dictionary<string, string>();
    var real = targets.Values.Where(item => item.Time.IsReal).Select(item => item.Time.Local!.Value).ToArray();
    IReadOnlyList<Stay> stays = sources is not null && real.Length > 0
        ? sources.Stays(connection, real.Min().AddHours(-PlaceInTime.VisitWindowHours - 14), real.Max().AddHours(PlaceInTime.VisitWindowHours + 14))
        : [];

    // The location history of the UTC days around each target's local day (a local clock is at most 14 hours off UTC).
    var timeline = sources is not null && real.Length > 0
        ? sources.Timeline(connection, real.Select(DateOnly.FromDateTime).Distinct().SelectMany(day => new[] { day.AddDays(-1), day, day.AddDays(1) }).ToHashSet())
        : TimelineWindow.Empty;
    var namingItems = stays.Count == 0 ? [] : GpsPlacesNear(connection, stays.Select(stay => stay.Position));

    // The inference over the items read, in minnex item order, so that GPS photos taken at the same
    // second place their neighbours the same way in every pass. Each minnex item gets a number for
    // the stories library.
    var numbers = new Dictionary<string, long>(StringComparer.Ordinal);
    var ids = new List<string>();
    var items = new List<PlaceInTimeItem>();
    foreach (var item in universe.Values.OrderBy(item => item.Ordinal))
    {
      numbers[item.MinnexItemId] = ids.Count;
      ids.Add(item.MinnexItemId);
      items.Add(new PlaceInTimeItem(
          numbers[item.MinnexItemId],
          item.Time,
          item.Gps,
          item.UserPlace is not null || item.RoutePosition is not null,
          item.NotHere,
          contentTypes.GetValueOrDefault(item.MinnexItemId),
          item.StoredSource == PlaceSources.Gps ? item.StoredPlaceId : null));
    }

    foreach (var (position, placeId) in namingItems)
    {
      items.Add(new PlaceInTimeItem(-1 - items.Count, StoryCaptureTime.None, position, PlaceId: placeId));
    }

    var links = routes
        .Where(entry => numbers.ContainsKey(entry.Key))
        .Select(entry => new WorkoutLink(numbers[entry.Key], entry.Value.Item1, 0, entry.Value.Item2, null, null, false, 0, null, false))
        .ToArray();
    IReadOnlyList<LookAlike> LookAlikesOf(long number)
    {
      if (number < 0 || !lookAlikes.TryGetValue(ids[(int)number], out var list))
      {
        return [];
      }

      return list.Where(alike => numbers.ContainsKey(alike.MinnexItemId)).Select(alike => new LookAlike(numbers[alike.MinnexItemId], alike.Cosine)).ToArray();
    }

    var inferred = PlaceInTime.Infer(items, links, LookAlikesOf, stays, timeline);

    // A place from the location history takes the name the GPS photos around it have, like a stay's.
    var fromTimeline = inferred.Where(place => place.How is InferredPlaceSource.Timeline or InferredPlaceSource.CoarseTimeline).ToArray();
    var timelineNames = fromTimeline.Length == 0
        ? null
        : PlaceInTime.NamingCells.From(GpsPlacesNear(connection, fromTimeline.Select(place => place.Position)).Select((entry, index) => new PlaceInTimeItem(-1 - index, StoryCaptureTime.None, entry.Position, PlaceId: entry.PlaceId)));
    var found = new Dictionary<string, StoredInferredPlace>(StringComparer.Ordinal);
    foreach (var place in inferred)
    {
      if (place.ItemId < 0 || !targets.ContainsKey(ids[(int)place.ItemId]))
      {
        continue;
      }

      var name = place.How switch
      {
        InferredPlaceSource.Route => null,
        InferredPlaceSource.Timeline or InferredPlaceSource.CoarseTimeline => place.NamePlaceId ?? timelineNames?.PlaceNear(place.Position),
        _ => place.NamePlaceId,
      };
      found[ids[(int)place.ItemId]] = new StoredInferredPlace(
          place.Position,
          PlaceSources.Of(place.How),
          place.FromItemId is { } from ? ids[(int)from] : null,
          place.FromWorkoutId,
          place.FromVisitId,
          place.VisitName,
          place.MinutesApart,
          name,
          place.ContextOnly,
          place.FromStayId,
          place.ErrorMetres,
          place.OffsetMinutes);
    }

    return new PassPlan(targets, found, PlaceRecords.Load(connection));
  }

  /// <summary>
  /// Writes the pass inside the caller's transaction and returns the minnex items whose place
  /// changed; <paramref name="written"/> holds the items it decided. An item whose position, time or
  /// "Not here" changed since the pass read it is left for a later pass.
  /// </summary>
  private List<string> Write(SqliteCommand command, PassPlan pass, out HashSet<string> written)
  {
    var now = MinnexItems.FormatTimestamp(clock());
    var fresh = PlaceInputReader.Read(command.Connection!, pass.Targets.Keys.ToArray(), sources(), command.Transaction);
    var changed = new List<string>();
    written = new HashSet<string>(StringComparer.Ordinal);
    foreach (var (id, read) in pass.Targets)
    {
      if (!fresh.TryGetValue(id, out var current))
      {
        written.Add(id);
        continue;
      }

      if (current.HasPositionOfItsOwn != read.HasPositionOfItsOwn || current.NotHere != read.NotHere || current.Time != read.Time || current.Gps != read.Gps)
      {
        continue;
      }

      written.Add(id);
      var inferred = current.HasPositionOfItsOwn ? null : pass.Found.GetValueOrDefault(id);
      var itemChanged = WriteInferred(command, id, inferred, now);
      if (!current.HasPositionOfItsOwn)
      {
        var derivation = PlaceDerivation.Derive(current with { Inferred = inferred }, pass.Records, null, null, PlaceDerivation.PlaceInTime);
        itemChanged |= PlaceStore.Apply(command, derivation, now);
      }

      if (itemChanged)
      {
        changed.Add(id);
      }
    }

    return changed;
  }

  private static bool WriteInferred(SqliteCommand command, string minnexItemId, StoredInferredPlace? place, string now)
  {
    command.Parameters.Clear();
    command.Parameters.AddWithValue("$id", minnexItemId);
    if (place is null)
    {
      command.CommandText = "DELETE FROM item_inferred_places WHERE minnex_item_id = $id;";
      var removed = command.ExecuteNonQuery() > 0;
      command.Parameters.Clear();
      return removed;
    }

    command.CommandText = """
        INSERT INTO item_inferred_places (minnex_item_id, latitude, longitude, how, from_minnex_item_id, activity_id, visit_id, visit_name, stay_id,
                                          minutes_apart, error_m, utc_offset_minutes, place_id, context_only, stage_version, inferred_at)
        VALUES ($id, $lat, $lon, $how, $from, $activity, $visit, $visitName, $stay, $minutes, $error, $offset, $place, $context, $version, $now)
        ON CONFLICT(minnex_item_id) DO UPDATE SET
            latitude = excluded.latitude, longitude = excluded.longitude, how = excluded.how, from_minnex_item_id = excluded.from_minnex_item_id,
            activity_id = excluded.activity_id, visit_id = excluded.visit_id, visit_name = excluded.visit_name, stay_id = excluded.stay_id,
            minutes_apart = excluded.minutes_apart, error_m = excluded.error_m, utc_offset_minutes = excluded.utc_offset_minutes,
            place_id = excluded.place_id, context_only = excluded.context_only,
            stage_version = excluded.stage_version, inferred_at = excluded.inferred_at
        WHERE (item_inferred_places.latitude, item_inferred_places.longitude, item_inferred_places.how, item_inferred_places.from_minnex_item_id,
               item_inferred_places.activity_id, item_inferred_places.visit_id, item_inferred_places.minutes_apart, item_inferred_places.place_id,
               item_inferred_places.context_only, item_inferred_places.stay_id, item_inferred_places.error_m, item_inferred_places.utc_offset_minutes)
            IS NOT (excluded.latitude, excluded.longitude, excluded.how, excluded.from_minnex_item_id, excluded.activity_id, excluded.visit_id,
               excluded.minutes_apart, excluded.place_id, excluded.context_only, excluded.stay_id, excluded.error_m, excluded.utc_offset_minutes);
        """;
    command.Parameters.AddWithValue("$lat", place.Position.Latitude);
    command.Parameters.AddWithValue("$lon", place.Position.Longitude);
    command.Parameters.AddWithValue("$how", place.How);
    command.Parameters.AddWithValue("$from", (object?)place.FromMinnexItemId ?? DBNull.Value);
    command.Parameters.AddWithValue("$activity", (object?)place.ActivityId ?? DBNull.Value);
    command.Parameters.AddWithValue("$visit", (object?)place.VisitId ?? DBNull.Value);
    command.Parameters.AddWithValue("$visitName", (object?)place.VisitName ?? DBNull.Value);
    command.Parameters.AddWithValue("$stay", (object?)place.StayId ?? DBNull.Value);
    command.Parameters.AddWithValue("$minutes", (object?)place.MinutesApart ?? DBNull.Value);
    command.Parameters.AddWithValue("$error", (object?)place.ErrorMetres ?? DBNull.Value);
    command.Parameters.AddWithValue("$offset", (object?)place.OffsetMinutes ?? DBNull.Value);
    command.Parameters.AddWithValue("$place", (object?)place.PlaceId ?? DBNull.Value);
    command.Parameters.AddWithValue("$context", place.ContextOnly ? 1 : 0);
    command.Parameters.AddWithValue("$version", PlaceStore.PlaceInTimeVersion);
    command.Parameters.AddWithValue("$now", now);
    var written = command.ExecuteNonQuery() > 0;
    command.Parameters.Clear();
    return written;
  }

  private static void Merge(Dictionary<string, PlaceItemInputs> target, Dictionary<string, PlaceItemInputs> more)
  {
    foreach (var (id, item) in more)
    {
      target.TryAdd(id, item);
    }
  }

  private static bool NearAny(long[] sortedClocks, long clock)
  {
    var index = PlaceInTime.LowerBound(sortedClocks, clock - NearbyWindow.Ticks);
    return index < sortedClocks.Length && sortedClocks[index] <= clock + NearbyWindow.Ticks;
  }

  /// <summary>
  /// The minnex items whose merged or user capture time lies within <see cref="ReadWindow"/> of any
  /// of the moments, found through the capture time index in merged windows.
  /// </summary>
  private static HashSet<string> ItemsAround(SqliteConnection connection, IReadOnlyList<DateTime> moments)
  {
    var result = new HashSet<string>(StringComparer.Ordinal);
    if (moments.Count == 0)
    {
      return result;
    }

    var windows = new List<(DateTime From, DateTime To)>();
    foreach (var moment in moments.Order())
    {
      var from = moment - ReadWindow;
      var to = moment + ReadWindow;
      if (windows.Count > 0 && from <= windows[^1].To)
      {
        windows[^1] = (windows[^1].From, to);
      }
      else
      {
        windows.Add((from, to));
      }
    }

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id FROM minnex_items WHERE captured_at >= $from AND captured_at < $to AND state = 'active';";
    var fromParameter = command.Parameters.Add("$from", SqliteType.Text);
    var toParameter = command.Parameters.Add("$to", SqliteType.Text);
    foreach (var (from, to) in windows)
    {
      fromParameter.Value = Local(from);
      toParameter.Value = Local(to.AddSeconds(1));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        result.Add(reader.GetString(0));
      }
    }

    // The merged time is the files' clock; the effective time is the wall clock where the photo was taken, with
    // the user's time, a time lent by a copy and the place's time zone. Both are read, each through its index.
    command.Parameters.Clear();
    command.CommandText = """
        SELECT e.minnex_item_id FROM effective_values AS e
        JOIN minnex_items AS m ON m.id = e.minnex_item_id AND m.state = 'active'
        WHERE e.captured_at_sort_key >= $from AND e.captured_at_sort_key < $to;
        """;
    var fromKey = command.Parameters.Add("$from", SqliteType.Integer);
    var toKey = command.Parameters.Add("$to", SqliteType.Integer);
    foreach (var (from, to) in windows)
    {
      fromKey.Value = CaptureSortKey.From(from);
      toKey.Value = CaptureSortKey.From(to.AddSeconds(1));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        result.Add(reader.GetString(0));
      }
    }

    // Times the user set are few; they are checked against the windows in memory, for items not fused since.
    command.Parameters.Clear();
    command.CommandText = "SELECT minnex_item_id, local_datetime FROM item_capture_time_intent WHERE kind = 'datetime';";
    using (var reader = command.ExecuteReader())
    {
      var starts = windows.Select(window => window.From.Ticks).ToArray();
      while (reader.Read())
      {
        if (PlaceInputReader.ParseLocal(reader.GetString(1), out _) is not { } local)
        {
          continue;
        }

        var index = PlaceInTime.LowerBound(starts, local.Ticks + 1) - 1;
        if (index >= 0 && local <= windows[index].To)
        {
          result.Add(reader.GetString(0));
        }
      }
    }

    return result;
  }

  private static HashSet<string> ItemsPlacedFrom(SqliteConnection connection, IEnumerable<string> minnexItemIds)
  {
    var result = new HashSet<string>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id FROM item_inferred_places WHERE from_minnex_item_id = $id;";
    var id = command.Parameters.Add("$id", SqliteType.Text);
    foreach (var minnexItemId in minnexItemIds)
    {
      id.Value = minnexItemId;
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        result.Add(reader.GetString(0));
      }
    }

    return result;
  }

  /// <summary>
  /// The named GPS photos in the naming cells around the positions (<see cref="PlaceInTime.NamingCells"/>): one
  /// read of the nine cells around each distinct cell, however many positions share it, over the index of the
  /// named GPS positions, so the places inferred before never slow the read down.
  /// </summary>
  private static List<(GeoPoint Position, string PlaceId)> GpsPlacesNear(SqliteConnection connection, IEnumerable<GeoPoint> positions)
  {
    var result = new List<(GeoPoint, string)>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT minnex_item_id, latitude, longitude, place_id FROM item_places INDEXED BY idx_item_places_named_gps
        WHERE latitude BETWEEN $south AND $north AND longitude BETWEEN $west AND $east
          AND place_source = 'gps' AND place_id IS NOT NULL;
        """;
    var south = command.Parameters.Add("$south", SqliteType.Real);
    var north = command.Parameters.Add("$north", SqliteType.Real);
    var west = command.Parameters.Add("$west", SqliteType.Real);
    var east = command.Parameters.Add("$east", SqliteType.Real);
    foreach (var (row, column) in positions.Select(PlaceInTime.NamingCells.Cell).Distinct())
    {
      south.Value = (row - 1.5) / PlaceInTime.NamingCells.RowsPerDegree;
      north.Value = (row + 1.5) / PlaceInTime.NamingCells.RowsPerDegree;
      west.Value = (column - 1.5) / PlaceInTime.NamingCells.ColumnsPerDegree;
      east.Value = (column + 1.5) / PlaceInTime.NamingCells.ColumnsPerDegree;
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        if (seen.Add(reader.GetString(0)))
        {
          result.Add((new GeoPoint(reader.GetDouble(1), reader.GetDouble(2)), reader.GetString(3)));
        }
      }
    }

    return result;
  }

  private static string Local(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
}
