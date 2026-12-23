using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The <c>find_trips</c> sweep (<see cref="TripFinder"/>): a trip keeps its id while it shares at least half its items
/// with the trip found before. An item's position is the place the user gave, else its own GPS, else a hand placement
/// along a route, else the route position its workout gives it. Only trips and memberships that changed are written.
/// Items an import found and has not fused yet take no part, so a stopped import never leaves a trip made of them.
/// </summary>
/// <remarks>
/// A pass finds the trips again only where what changed reaches, and comes out as a pass over the whole library would:
/// around the days of its photos whose position or time changed, of the trips they were in, of the trips whose days
/// they were dated on, of the photos that left the library (<c>trip_gone_items</c>), and over the months whose home
/// changed. What a pass found the trips with is kept for the next one: each located photo's position, day and time
/// (<c>trip_points</c>), and the user's own person, the home country, the home records and the home found from the
/// photos (<c>trip_sweep_state</c>). A pass over a few photos never reads the rest of the library.
/// </remarks>
internal sealed class FindTripsStageExecutor : IBatchStageExecutor
{
  /// <summary>
  /// The most photos one pass takes. A pass over many photos spread over the years reads the whole library once,
  /// whatever their number, so a job of many photos runs in few passes rather than one for each few thousand.
  /// </summary>
  public const int ItemsPerPass = 20_000;

  private readonly IStoryItemFacts? facts;
  private readonly ILibraryChangeSink? changes;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly Func<string> newId;

  public FindTripsStageExecutor(IStoryItemFacts? facts = null, ILibraryChangeSink? changes = null, Func<DateTimeOffset>? utcNow = null, Func<string>? newId = null)
  {
    this.facts = facts;
    this.changes = changes;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    this.newId = newId ?? (() => $"trip_{Guid.CreateVersion7():N}");
  }

  public StageId StageId => StoryStageContracts.FindTripsStageId;

  public StageLaneProfile LaneProfile { get; } = new(ItemsPerPass, 1);

  /// <summary>Whether the last pass read every item of the library rather than windows of days.</summary>
  internal bool LastPassReadTheWholeLibrary { get; private set; }

  /// <summary>The windows of days the last pass found the trips again in; empty after a pass over the whole library.</summary>
  internal IReadOnlyList<(DateOnly From, DateOnly To)> LastPassWindows { get; private set; } = [];

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    var everyTrip = RemakesEveryTrip(context.JobParams);
    var standIn = SeedsStandForTheLibrary(context.JobParams);
    var usersWrite = PipelineJobPlan.IsHighPriority(context.JobParams);
    return new StoryPassLane((items, cancellationToken) => Pass(context.DatabasePath, items, cancellationToken, everyTrip, standIn, usersWrite));
  }

  /// <summary>Whether a job brings the whole library up to date (a change about homes, places or settings, or an engine request about the library).</summary>
  internal static bool IsWholeLibraryJob(JsonElement jobParams) =>
      Derivations(jobParams) is { } derivations
      && derivations.TryGetProperty("wholeLibrary", out var whole)
      && whole.ValueKind == JsonValueKind.True;

  /// <summary>
  /// Whether a job makes every trip again: an engine request about the whole library (photos an undone import took
  /// out). A change of the owner's about the library finds the trips again only where what it changed reaches.
  /// </summary>
  internal static bool RemakesEveryTrip(JsonElement jobParams) =>
      IsWholeLibraryJob(jobParams)
      && Derivations(jobParams)!.Value.TryGetProperty("engine", out var engine)
      && engine.ValueKind == JsonValueKind.True;

  /// <summary>Whether the job's minnex item stands for the library (<c>work.marker</c>), so it is no photo of its own to find trips around.</summary>
  internal static bool SeedsStandForTheLibrary(JsonElement jobParams) =>
      jobParams.ValueKind == JsonValueKind.Object
      && jobParams.TryGetProperty(IntentDerivationDispatcher.WorkParameter, out var work)
      && work.ValueKind == JsonValueKind.Object
      && work.TryGetProperty("marker", out var marker)
      && marker.ValueKind == JsonValueKind.True;

  private static JsonElement? Derivations(JsonElement jobParams) =>
      jobParams.ValueKind == JsonValueKind.Object
      && jobParams.TryGetProperty(IntentDerivationDispatcher.JobParameter, out var derivations)
      && derivations.ValueKind == JsonValueKind.Object
          ? derivations
          : null;

  /// <summary>
  /// One pass. The trips are found again in windows of days around what changed (<see cref="Windowed"/>), and only the
  /// trips, memberships and points there are written. A pass that makes every trip again, whose windows reach over much
  /// of the library, the first pass of a library, or one after the user's own person or the home country changed reads
  /// every item once instead.
  /// </summary>
  /// <param name="everyTrip">Make every trip again from every item (<see cref="RemakesEveryTrip"/>).</param>
  /// <param name="seedsStandForTheLibrary">The items stand for the library: the trips are found again only where the homes changed.</param>
  /// <param name="usersWrite">The pass is of a job the user's writes caused: it takes the library's turn before the passes of other jobs.</param>
  public StageBatchCommit Pass(string databasePath, IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken, bool everyTrip = false, bool seedsStandForTheLibrary = false, bool usersWrite = false)
  {
    var seeds = seedsStandForTheLibrary
        ? Array.Empty<string>()
        : items.Select(item => item.MinnexItemId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
    PassResult? pass;
    long version;

    // One pass of the library at a time, from its read to its commit, so passes of two jobs never refuse each other.
    var turn = StorySweepTurns.Take(databasePath, StageId, usersWrite, cancellationToken);
    try
    {
      Dictionary<string, string?> gone;
      StoryLibraryContext context;
      TripSweepState? stored;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        using var snapshot = PipelineSqlite.ReadSnapshot(connection);

        // The library is read as one moment for the short windowed pass, the version first: a photo that leaves
        // later raises it, and this pass commits nothing; a change of homes committed later is found against what
        // this pass keeps.
        version = StorySweepVersions.Read(connection, StageId);
        gone = TripGoneItems.Read(connection);
        context = StoryLibraryContext.Load(connection);
        stored = TripSweepState.Read(connection);
        pass = everyTrip || stored is null || !stored.FindsLike(context) ? null : Windowed(connection, context, stored, seeds, gone, cancellationToken);
      }

      LastPassReadTheWholeLibrary = pass is null;
      pass ??= Whole(databasePath, context, stored, gone.Keys, cancellationToken);
    }
    catch
    {
      turn.Dispose();
      throw;
    }

    LastPassWindows = pass.Windows;
    var membership = pass.Membership;
    var storedMembership = pass.StoredMembership;
    var changedItems = storedMembership.Keys.Concat(membership.Keys)
        .Distinct(StringComparer.Ordinal)
        .Where(id => storedMembership.GetValueOrDefault(id) != membership.GetValueOrDefault(id))
        .ToArray();
    var changedTrips = pass.Trips.Where(trip => pass.StoredRows.GetValueOrDefault(trip.Id) != Signature(trip)).ToArray();
    var publishedItems = changedItems;
    if (changedTrips.Length > 0)
    {
      var changedTripIds = changedTrips.Select(trip => trip.Id).ToHashSet(StringComparer.Ordinal);
      publishedItems = changedItems
          .Concat(membership.Where(entry => changedTripIds.Contains(entry.Value)).Select(entry => entry.Key))
          .Distinct(StringComparer.Ordinal)
          .ToArray();
    }

    var kept = pass.Trips.Select(trip => trip.Id).ToHashSet(StringComparer.Ordinal);
    var removed = pass.Replaced.Where(id => !kept.Contains(id)).ToArray();
    var updatedAt = utcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    StageBatchCommit commit = command =>
    {
      if (!StorySweepVersions.TryAdvance(command, StageId, version))
      {
        return Array.Empty<StageItemResult>();
      }

      foreach (var trip in changedTrips)
      {
        Upsert(command, trip, updatedAt);
      }

      foreach (var id in removed)
      {
        command.Parameters.Clear();
        command.CommandText = "DELETE FROM trips WHERE id = $id; DELETE FROM trip_examined WHERE trip_id = $id;";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
      }

      command.Parameters.Clear();
      command.CommandText = """
          INSERT INTO trip_examined (trip_id, pass) SELECT value, $pass FROM json_each($trips) WHERE true
          ON CONFLICT (trip_id) DO UPDATE SET pass = excluded.pass;
          """;
      command.Parameters.AddWithValue("$pass", version + 1);
      command.Parameters.AddWithValue("$trips", JsonSerializer.Serialize(kept));
      command.ExecuteNonQuery();

      foreach (var id in changedItems)
      {
        command.Parameters.Clear();
        if (membership.TryGetValue(id, out var tripId))
        {
          command.CommandText = "INSERT INTO trip_items (minnex_item_id, trip_id) VALUES ($id, $trip) ON CONFLICT (minnex_item_id) DO UPDATE SET trip_id = excluded.trip_id;";
          command.Parameters.AddWithValue("$trip", tripId);
        }
        else
        {
          command.CommandText = "DELETE FROM trip_items WHERE minnex_item_id = $id;";
        }

        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
      }

      TripPoints.Write(command, pass.PointChanges);
      TripGoneItems.Forget(command, pass.Gone);
      if (!pass.State.Equals(pass.StoredState))
      {
        pass.State.Write(command);
      }

      return StoryPassLane.Results(
          items,
          StoryStageContracts.TripIdField,
          item => item.MinnexItemId is { } id && membership.TryGetValue(id, out var trip) ? trip : "none",
          changes,
          publishedItems,
          StoryFacets.TripDimension,
          StoryFacets.EventDimension);
    };
    return StorySweepTurns.GivenBackAfterCommit(commit, turn);
  }

  /// <summary>
  /// What a pass found, with the stored rows it compares against, the stored trips it replaces, the points that changed,
  /// what it found the trips with, and the photos noted as gone it found them again around.
  /// </summary>
  private sealed record PassResult(
      IReadOnlyList<Trip> Trips,
      Dictionary<string, string> Membership,
      Dictionary<string, string> StoredMembership,
      Dictionary<string, string> StoredRows,
      IReadOnlyCollection<string> Replaced,
      IReadOnlyList<(string MinnexItemId, TripPoint? Point)> PointChanges,
      TripSweepState State,
      TripSweepState? StoredState,
      IReadOnlyList<(DateOnly From, DateOnly To)> Windows,
      IReadOnlyCollection<string> Gone);

  /// <summary>How many items one bounded read connection loads in a whole-library trip sweep.</summary>
  private const int WholeBatchSize = 5_000;

  /// <summary>Every whole item of the library, every trip, every membership and every point, read across short bounded-batch connections.</summary>
  private PassResult Whole(string databasePath, StoryLibraryContext context, TripSweepState? stored, IReadOnlyCollection<string> gone, CancellationToken cancellationToken)
  {
    var library = StoryItems.LoadAll(databasePath, cancellationToken, wholeOnly: true, timeSource: false);
    Dictionary<string, GeoPoint> routePositions;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      routePositions = RoutePositions(connection, null);
    }

    var tripItems = TripItemsOfChunked(databasePath, library, routePositions, cancellationToken);
    var points = new Dictionary<string, TripPoint>(library.Count, StringComparer.Ordinal);
    for (var index = 0; index < library.Count; index++)
    {
      if (TripPoint.Of(tripItems[index]) is { } point)
      {
        points[library[index].Id] = point;
      }
    }

    var fallback = TripFinder.FallbackHomeOf(points.Values.Select(point => point.Home));
    IReadOnlyList<PriorTrip> priorTrips;
    TripWorkout[] workouts;
    var placeCache = new Dictionary<string, TripPlace?>(StringComparer.Ordinal);
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      priorTrips = PriorTrips(connection, null);
      workouts = Workouts(connection, null);
      if (facts is not null)
      {
        foreach (var item in tripItems)
        {
          if (item.PlaceIds is null)
          {
            continue;
          }

          foreach (var placeId in item.PlaceIds)
          {
            if (!placeCache.ContainsKey(placeId))
            {
              placeCache[placeId] = facts.Place(connection, placeId);
            }
          }
        }
      }
    }

    var tripContext = new TripContext(
        context.Homes,
        context.Calendar.HomeCountry,
        context.MePersonId,
        place =>
        {
          if (placeCache.TryGetValue(place, out var found))
          {
            return found;
          }

          if (facts is null)
          {
            return null;
          }

          using var placeConnection = PipelineSqlite.OpenRead(databasePath);
          return placeCache[place] = facts.Place(placeConnection, place);
        },
        StoryLibraryContext.CountryName,
        Array.Empty<TripEvent>(),
        workouts,
        priorTrips);
    var result = TripFinder.Find([tripItems], tripContext, newId, () => fallback);
    var storedPoints = TripPoints.ReadChunked(databasePath, cancellationToken);
    var pointChanges = storedPoints.Keys.Where(id => !points.ContainsKey(id)).Select(id => (id, (TripPoint?)null))
        .Concat(points.Where(entry => !storedPoints.TryGetValue(entry.Key, out var was) || was != entry.Value).Select(entry => (entry.Key, (TripPoint?)entry.Value)))
        .ToArray();
    Dictionary<string, string> storedRows;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      storedRows = StoredSignatures(connection, null);
    }

    var storedMembership = StoredMembershipChunked(databasePath, cancellationToken);
    return new PassResult(
        result.Trips,
        Membership(library, result),
        storedMembership,
        storedRows,
        storedRows.Keys.ToArray(),
        pointChanges,
        TripSweepState.Of(context, fallback),
        stored,
        [],
        gone);
  }

  /// <summary>Builds <see cref="TripItem"/> rows across short per-batch read connections so WAL checkpoints are never pinned.</summary>
  private TripItem[] TripItemsOfChunked(
      string databasePath,
      IReadOnlyList<StoryItem> items,
      IReadOnlyDictionary<string, GeoPoint> routePositions,
      CancellationToken cancellationToken)
  {
    var tripItems = new TripItem[items.Count];
    for (var start = 0; start < items.Count; start += WholeBatchSize)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var count = Math.Min(WholeBatchSize, items.Count - start);
      var slice = new StoryItem[count];
      for (var offset = 0; offset < count; offset++)
      {
        slice[offset] = items[start + offset];
      }

      var known = new StoryItemFacts?[count];
      Dictionary<string, double> temperatures;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        facts?.Load(connection, slice, known, cancellationToken);
        temperatures = StoryWeatherRows.CaptionWeather(connection, slice.Select(item => item.Id).ToArray())
            .Where(entry => entry.Value.Temperature is not null)
            .ToDictionary(entry => entry.Key, entry => entry.Value.Temperature!.Value, StringComparer.Ordinal);
      }

      for (var offset = 0; offset < count; offset++)
      {
        var item = slice[offset];
        var fact = known[offset];
        tripItems[start + offset] = new TripItem(
            item.Ordinal,
            item.Time,
            PositionOf(item, routePositions),
            fact?.CountryCode,
            fact?.PlaceIds,
            fact?.PersonIds,
            temperatures.TryGetValue(item.Id, out var temperature) ? temperature : null);
      }
    }

    return tripItems;
  }

  /// <summary>
  /// The trips found again in windows of days: around the days of the seeds whose position, day or time changed (their
  /// old and new days), of the trips the seeds were in and of the trips whose days a seed is dated on now; and over the
  /// months whose home changed, by the home records or by the home found from the photos. The photos noted as gone are
  /// seeds whose point is no more, with the trip they were in. Each window is widened over every stored trip that
  /// overlaps it, and at each edge for as long as a photo away from home just outside could continue a trip inside. At
  /// an edge where the nearest located photo outside is at home, or none lies within reach, no trip crosses, so each
  /// window is found on its own exactly as a pass over the whole library finds it, with the ids kept over all of them as
  /// one pass keeps them. Null when the windows reach over much of the library.
  /// </summary>
  private PassResult? Windowed(
      SqliteConnection connection,
      StoryLibraryContext context,
      TripSweepState stored,
      IReadOnlyCollection<string> itemSeeds,
      IReadOnlyDictionary<string, string?> gone,
      CancellationToken cancellationToken)
  {
    var reader = new WindowReader(connection, cancellationToken);
    var storedTrips = reader.StoredTrips();
    var seeds = itemSeeds.Concat(gone.Keys).Distinct(StringComparer.Ordinal).ToArray();

    // The seeds as they are now, the points they had and the trips they were in.
    var seedItems = reader.Load(seeds);
    var nowPoints = new Dictionary<string, TripPoint>(StringComparer.Ordinal);
    var nowDays = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
    foreach (var item in seedItems)
    {
      var tripItem = reader.TripItemOf(item);
      if (TripPoint.Of(tripItem) is { } point)
      {
        nowPoints[item.Id] = point;
      }

      if (item.Time.Day is { } day)
      {
        nowDays[item.Id] = day;
      }
    }

    var storedPoints = TripPoints.Read(connection, seeds);
    var pointChanges = new List<(string MinnexItemId, TripPoint? Point)>();
    foreach (var id in seeds)
    {
      var now = nowPoints.TryGetValue(id, out var point) ? point : (TripPoint?)null;
      var was = storedPoints.TryGetValue(id, out var storedPoint) ? storedPoint : (TripPoint?)null;
      if (now != was)
      {
        pointChanges.Add((id, now));
      }
    }

    var fallback = pointChanges.Count == 0 ? stored.Fallback : TripPoints.FallbackHome(connection, pointChanges);
    var homes = context.Homes;

    // The days around which the trips are found again.
    var tripDays = new HashSet<int>();
    var tripsById = storedTrips.ToDictionary(trip => trip.Id, StringComparer.Ordinal);
    foreach (var (_, first, last) in storedTrips)
    {
      for (var day = first.DayNumber; day <= last.DayNumber; day++)
      {
        tripDays.Add(day);
      }
    }

    var seedTrips = reader.TripsOfItems(seeds);
    var days = new List<DateOnly>();
    var moved = pointChanges.Select(change => change.MinnexItemId).ToHashSet(StringComparer.Ordinal);
    foreach (var id in seeds)
    {
      var inTrip = false;
      foreach (var tripId in new[] { seedTrips.GetValueOrDefault(id), gone.GetValueOrDefault(id) })
      {
        if (tripId is not null && tripsById.TryGetValue(tripId, out var trip))
        {
          days.Add(trip.First);
          days.Add(trip.Last);
          inTrip = true;
        }
      }

      var day = nowDays.TryGetValue(id, out var now) ? now : (DateOnly?)null;
      if (moved.Contains(id) && storedPoints.TryGetValue(id, out var was))
      {
        days.Add(DateOnly.FromDayNumber(was.Day));
      }

      if (day is { } dated && (inTrip || moved.Contains(id) || tripDays.Contains(dated.DayNumber)))
      {
        days.Add(dated);
      }
    }

    var initial = days.Select(day => (day.AddDays(-ReachDays), day.AddDays(ReachDays)))
        .Concat(ChangedHomeMonths(reader.LibraryMonths(), stored.Homes, stored.Fallback, homes, fallback))
        .ToList();
    var windows = Widen(reader, MergeWindows(initial), homes, fallback);
    if (windows is null)
    {
      return null;
    }

    // The items of each window, found again with the trips stored there.
    var spans = new List<IReadOnlyList<StoryItem>>(windows.Count);
    var replaced = new List<string>();
    foreach (var (from, to) in windows)
    {
      spans.Add(reader.ItemsOn(from, to));
      replaced.AddRange(storedTrips.Where(trip => trip.First <= to && trip.Last >= from).Select(trip => trip.Id));
    }

    var all = spans.SelectMany(span => span).ToArray();
    var ids = all.Select(item => item.Id).ToArray();
    var temperatures = StoryWeatherRows.CaptionWeather(connection, ids)
        .Where(entry => entry.Value.Temperature is not null)
        .ToDictionary(entry => entry.Key, entry => entry.Value.Temperature!.Value, StringComparer.Ordinal);
    var tripItems = TripItemsOf(connection, all, reader.RoutePositions, temperatures, cancellationToken);
    var tripSpans = new List<IReadOnlyList<TripItem>>(spans.Count);
    var at = 0;
    foreach (var span in spans)
    {
      tripSpans.Add(new ArraySegment<TripItem>(tripItems, at, span.Count));
      at += span.Count;
    }

    var workouts = windows.Count == 0 ? Array.Empty<TripWorkout>() : Workouts(connection, windows);
    var result = TripFinder.Find(tripSpans, TripContextOf(connection, context, PriorTrips(connection, replaced), workouts), newId, () => fallback);
    return new PassResult(
        result.Trips,
        Membership(all, result),
        StoredMembership(connection, ids, replaced),
        StoredSignatures(connection, replaced),
        replaced,
        pointChanges,
        TripSweepState.Of(context, fallback),
        stored,
        windows,
        gone.Keys.ToArray());
  }

  /// <summary>
  /// The months whose home is not the one the trips were found with: by the home records, or by the home found from the
  /// photos where no record covers a month, each as a window of its days.
  /// </summary>
  private static IEnumerable<(DateOnly From, DateOnly To)> ChangedHomeMonths(
      (DateOnly First, DateOnly Last)? months,
      IReadOnlyList<HomePeriod> homesBefore,
      GeoPoint? fallbackBefore,
      IReadOnlyList<HomePeriod> homesNow,
      GeoPoint? fallbackNow)
  {
    if (months is not { } span)
    {
      yield break;
    }

    var before = new Lazy<GeoPoint?>(() => fallbackBefore);
    var now = new Lazy<GeoPoint?>(() => fallbackNow);
    for (var month = span.First; month <= span.Last; month = month.AddMonths(1))
    {
      if (TripFinder.HomeOf(homesBefore, month.Year, month.Month, before) != TripFinder.HomeOf(homesNow, month.Year, month.Month, now))
      {
        yield return (month, month.AddMonths(1).AddDays(-1));
      }
    }
  }

  /// <summary>
  /// The windows widened over every stored trip that overlaps them, and at each edge where a photo away from home just
  /// outside could continue a trip inside, until they no longer change. Null when they reach over much of the library.
  /// </summary>
  private static List<(DateOnly From, DateOnly To)>? Widen(WindowReader reader, List<(DateOnly From, DateOnly To)> windows, IReadOnlyList<HomePeriod> homes, GeoPoint? fallback)
  {
    if (windows.Count == 0)
    {
      return windows;
    }

    var home = new Lazy<GeoPoint?>(() => fallback);
    while (true)
    {
      var next = new List<(DateOnly From, DateOnly To)>(windows.Count);
      foreach (var window in windows)
      {
        var (from, to) = reader.OverStoredTrips(window);
        if (reader.ContinuesBefore(from, homes, home))
        {
          from = from.AddDays(-ReachDays);
        }

        if (reader.ContinuesAfter(to, homes, home))
        {
          to = to.AddDays(ReachDays);
        }

        next.Add((from, to));
      }

      var merged = MergeWindows(next);
      if (!reader.LibraryHoldsAtLeast(reader.ItemsAbout(merged) * WindowsHoldAtMostOneIn))
      {
        return null;
      }

      if (merged.SequenceEqual(windows))
      {
        return merged;
      }

      windows = merged;
    }
  }

  /// <summary>Trip detection's items, with their facts, route positions and temperatures, in the order of <paramref name="items"/>.</summary>
  private TripItem[] TripItemsOf(
      SqliteConnection connection,
      IReadOnlyList<StoryItem> items,
      IReadOnlyDictionary<string, GeoPoint> routePositions,
      IReadOnlyDictionary<string, double> temperatures,
      CancellationToken cancellationToken) => TripItemsOf(connection, facts, items, routePositions, temperatures, cancellationToken);

  /// <summary>Trip detection's items, as <paramref name="facts"/> tell them.</summary>
  internal static TripItem[] TripItemsOf(
      SqliteConnection connection,
      IStoryItemFacts? facts,
      IReadOnlyList<StoryItem> items,
      IReadOnlyDictionary<string, GeoPoint> routePositions,
      IReadOnlyDictionary<string, double> temperatures,
      CancellationToken cancellationToken)
  {
    var known = new StoryItemFacts?[items.Count];
    facts?.Load(connection, items, known, cancellationToken);
    var tripItems = new TripItem[items.Count];
    for (var index = 0; index < items.Count; index++)
    {
      var item = items[index];
      var fact = known[index];
      tripItems[index] = new TripItem(
          item.Ordinal,
          item.Time,
          PositionOf(item, routePositions),
          fact?.CountryCode,
          fact?.PlaceIds,
          fact?.PersonIds,
          temperatures.TryGetValue(item.Id, out var temperature) ? temperature : null);
    }

    return tripItems;
  }

  /// <summary>What trip detection knows beyond the items: the homes, the home country, the user, the places, the workouts and the trips found before.</summary>
  private TripContext TripContextOf(SqliteConnection connection, StoryLibraryContext context, IReadOnlyList<PriorTrip> prior, IReadOnlyList<TripWorkout> workouts) =>
      TripContextOf(connection, facts, context, prior, workouts);

  /// <summary>What trip detection knows beyond the items, as <paramref name="facts"/> tell the places.</summary>
  internal static TripContext TripContextOf(SqliteConnection connection, IStoryItemFacts? facts, StoryLibraryContext context, IReadOnlyList<PriorTrip> prior, IReadOnlyList<TripWorkout> workouts)
  {
    // A place is read once however many photos were taken there.
    var placeCache = new Dictionary<string, TripPlace?>(StringComparer.Ordinal);
    return new TripContext(
        context.Homes,
        context.Calendar.HomeCountry,
        context.MePersonId,
        place => placeCache.TryGetValue(place, out var found) ? found : placeCache[place] = facts?.Place(connection, place),
        StoryLibraryContext.CountryName,
        Array.Empty<TripEvent>(),
        workouts,
        prior);
  }

  /// <summary>The place the user gave, else its own GPS, else a hand placement along a route, else the route position its workout gives it.</summary>
  private static GeoPoint? PositionOf(StoryItem item, IReadOnlyDictionary<string, GeoPoint> routePositions) =>
      item.OwnPosition ?? (routePositions.TryGetValue(item.Id, out var route) ? route : null);

  private static Dictionary<string, string> Membership(IReadOnlyList<StoryItem> items, TripResult result)
  {
    var idOf = items.ToDictionary(item => (long)item.Ordinal, item => item.Id);
    return result.TripOfItem.ToDictionary(entry => idOf[entry.Key], entry => entry.Value, StringComparer.Ordinal);
  }

  /// <summary>Every workout, or those whose local start date lies in the windows.</summary>
  private static TripWorkout[] Workouts(SqliteConnection connection, IReadOnlyList<(DateOnly From, DateOnly To)>? windows)
  {
    using var command = connection.CreateCommand();
    command.CommandText = windows is null
        ? "SELECT id, local_date, start_utc FROM activities;"
        : """
          SELECT a.id, a.local_date, a.start_utc FROM json_each($windows) AS w
          JOIN activities AS a ON a.local_date >= json_extract(w.value, '$[0]') AND a.local_date <= json_extract(w.value, '$[1]');
          """;
    if (windows is not null)
    {
      command.Parameters.AddWithValue("$windows", JsonSerializer.Serialize(windows.Select(window => new[] { StoryTimes.Day(window.From), StoryTimes.Day(window.To) })));
    }

    var workouts = new List<TripWorkout>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      workouts.Add(new TripWorkout(reader.GetString(0), StoryTimes.ParseDay(reader.GetString(1)), StoryTimes.ParseUtc(reader.GetString(2))));
    }

    return workouts.ToArray();
  }

  /// <summary>The days a trip reaches past its last photo: it continues across a quiet gap of up to 7 days.</summary>
  private static readonly int ReachDays = (int)Math.Ceiling(TripFinder.LongGapDays) + 1;

  /// <summary>
  /// A pass whose windows hold more than one in this many of the library's items reads the whole library once instead:
  /// an item read by its day costs a few times what it costs in one read of every item.
  /// </summary>
  private const int WindowsHoldAtMostOneIn = 3;

  private static List<(DateOnly From, DateOnly To)> MergeWindows(IEnumerable<(DateOnly From, DateOnly To)> windows)
  {
    var merged = new List<(DateOnly From, DateOnly To)>();
    foreach (var (from, to) in windows.OrderBy(window => window.From))
    {
      if (merged.Count > 0 && from.DayNumber <= merged[^1].To.DayNumber + 1)
      {
        merged[^1] = (merged[^1].From, to > merged[^1].To ? to : merged[^1].To);
      }
      else
      {
        merged.Add((from, to));
      }
    }

    return merged;
  }

  /// <summary>
  /// Reads of a pass by windows of days: the items on days, each day read once however often the windows grow over it,
  /// with their route positions; the stored trips; and the span of the library.
  /// </summary>
  private sealed class WindowReader
  {
    private readonly SqliteConnection connection;
    private readonly CancellationToken cancellationToken;
    private readonly Dictionary<int, List<StoryItem>> itemsByDay = new();
    private readonly HashSet<int> daysRead = new();
    private readonly Dictionary<string, GeoPoint> routePositions = new(StringComparer.Ordinal);
    private List<(string Id, DateOnly First, DateOnly Last)>? storedTrips;

    public WindowReader(SqliteConnection connection, CancellationToken cancellationToken)
    {
      this.connection = connection;
      this.cancellationToken = cancellationToken;
    }

    /// <summary>The route positions of the items read so far.</summary>
    public IReadOnlyDictionary<string, GeoPoint> RoutePositions => routePositions;

    /// <summary>The whole active minnex items with these ids, with their route positions.</summary>
    public IReadOnlyList<StoryItem> Load(IReadOnlyCollection<string> minnexItemIds)
    {
      var items = StoryItems.Load(connection, minnexItemIds, cancellationToken, wholeOnly: true, timeSource: false);
      foreach (var (id, position) in FindTripsStageExecutor.RoutePositions(connection, items.Select(item => item.Id).ToArray()))
      {
        routePositions[id] = position;
      }

      return items;
    }

    /// <summary>An item read by this reader as trip detection reads its time and position.</summary>
    public TripItem TripItemOf(StoryItem item) => new(item.Ordinal, item.Time, PositionOf(item, routePositions));

    /// <summary>The stored trip of each of these minnex items that is in one.</summary>
    public Dictionary<string, string> TripsOfItems(IReadOnlyCollection<string> minnexItemIds)
    {
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT minnex_item_id, trip_id FROM trip_items WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
      var trips = new Dictionary<string, string>(StringComparer.Ordinal);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        trips[reader.GetString(0)] = reader.GetString(1);
      }

      return trips;
    }

    /// <summary>
    /// Whether at least <paramref name="items"/> minnex items have a merged capture time: a count of the capture time
    /// index, which the windows are measured by too, that stops there, so a pass over a few days never counts the library.
    /// </summary>
    public bool LibraryHoldsAtLeast(long items)
    {
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT COUNT(*) FROM (SELECT 1 FROM minnex_items WHERE captured_at IS NOT NULL LIMIT $items);";
      command.Parameters.AddWithValue("$items", items);
      return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) >= items;
    }

    /// <summary>About how many items the windows hold, by their merged capture times: a count of the capture time index for each.</summary>
    public long ItemsAbout(IReadOnlyList<(DateOnly From, DateOnly To)> windows)
    {
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT COUNT(*) FROM minnex_items WHERE captured_at >= $from AND captured_at < $to;";
      var from = command.Parameters.Add("$from", SqliteType.Text);
      var to = command.Parameters.Add("$to", SqliteType.Text);
      var items = 0L;
      foreach (var window in windows)
      {
        // A merged time written in UTC can fall on the day before or after its local day.
        from.Value = StoryTimes.Day(window.From.AddDays(-1));
        to.Value = StoryTimes.Day(window.To.AddDays(2));
        items += Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
      }

      return items;
    }

    /// <summary>
    /// The first days of the first and the last month any item can be dated in: the merged capture times by their index,
    /// and the times the user set, a month wider on each side for a time read in another zone.
    /// </summary>
    public (DateOnly First, DateOnly Last)? LibraryMonths()
    {
      if (Bounds() is not { } bounds)
      {
        return null;
      }

      using var command = connection.CreateCommand();
      command.CommandText = "SELECT MIN(COALESCE(local_datetime, date)), MAX(COALESCE(local_datetime, date)) FROM item_capture_time_intent WHERE kind IN ('datetime', 'date');";
      var (first, last) = bounds;
      using (var reader = command.ExecuteReader())
      {
        if (reader.Read() && !reader.IsDBNull(0) && !reader.IsDBNull(1) && TryDay(reader.GetString(0), out var userFirst) && TryDay(reader.GetString(1), out var userLast))
        {
          first = userFirst < first ? userFirst : first;
          last = userLast > last ? userLast : last;
        }
      }

      return (new DateOnly(first.Year, first.Month, 1).AddMonths(-1), new DateOnly(last.Year, last.Month, 1).AddMonths(1));
    }

    private (DateOnly First, DateOnly Last)? Bounds()
    {
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT (SELECT MIN(captured_at) FROM minnex_items), (SELECT MAX(captured_at) FROM minnex_items);";
      using var reader = command.ExecuteReader();
      if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1)
          || !TryDay(reader.GetString(0), out var first) || !TryDay(reader.GetString(1), out var last))
      {
        return null;
      }

      return (first, last);
    }

    /// <summary>A window widened over every stored trip that overlaps it.</summary>
    public (DateOnly From, DateOnly To) OverStoredTrips((DateOnly From, DateOnly To) window)
    {
      var (from, to) = window;
      var changed = true;
      while (changed)
      {
        changed = false;
        foreach (var (_, first, last) in StoredTrips())
        {
          if (first <= to && last >= from && (first < from || last > to))
          {
            from = first < from ? first : from;
            to = last > to ? last : to;
            changed = true;
          }
        }
      }

      return (from, to);
    }

    /// <summary>Whether the nearest located photo before the day, within reach, is away from home: a trip could continue from it.</summary>
    public bool ContinuesBefore(DateOnly from, IReadOnlyList<HomePeriod> homes, Lazy<GeoPoint?> fallback)
    {
      var before = ItemsOn(from.AddDays(-ReachDays), from.AddDays(-1)).Select(TripItemOf).Where(TripFinder.IsLocated)
          .OrderByDescending(item => item.Time.Local!.Value).ThenByDescending(item => item.ItemId).FirstOrDefault();
      return before is not null && !TripFinder.EndsRun(before, homes, fallback);
    }

    /// <summary>Whether the nearest located photo after the day, within reach, is away from home: a trip could continue to it.</summary>
    public bool ContinuesAfter(DateOnly to, IReadOnlyList<HomePeriod> homes, Lazy<GeoPoint?> fallback)
    {
      var after = ItemsOn(to.AddDays(1), to.AddDays(ReachDays)).Select(TripItemOf).Where(TripFinder.IsLocated)
          .OrderBy(item => item.Time.Local!.Value).ThenBy(item => item.ItemId).FirstOrDefault();
      return after is not null && !TripFinder.EndsRun(after, homes, fallback);
    }

    /// <summary>
    /// The whole active minnex items whose day is from <paramref name="from"/> to <paramref name="to"/>, in the order of
    /// their days and ordinals. The days not read yet are read in runs, each through the merged and the effective
    /// capture time indexes and the times the user set, and told by their day as trip detection reads it.
    /// </summary>
    public IReadOnlyList<StoryItem> ItemsOn(DateOnly from, DateOnly to)
    {
      var day = from.DayNumber;
      while (day <= to.DayNumber)
      {
        if (daysRead.Contains(day))
        {
          day++;
          continue;
        }

        var end = day;
        while (end + 1 <= to.DayNumber && !daysRead.Contains(end + 1))
        {
          end++;
        }

        Read(DateOnly.FromDayNumber(day), DateOnly.FromDayNumber(end));
        day = end + 1;
      }

      var items = new List<StoryItem>();
      for (day = from.DayNumber; day <= to.DayNumber; day++)
      {
        if (itemsByDay.TryGetValue(day, out var onDay))
        {
          items.AddRange(onDay);
        }
      }

      return items;
    }

    private void Read(DateOnly from, DateOnly to)
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT id FROM minnex_items WHERE captured_at >= $rawFrom AND captured_at < $rawTo AND state = 'active'
          UNION
          SELECT minnex_item_id FROM effective_values WHERE captured_at_sort_key >= $keyFrom AND captured_at_sort_key < $keyTo
          UNION
          SELECT minnex_item_id FROM item_capture_time_intent
          WHERE (kind = 'datetime' AND local_datetime >= $from AND local_datetime < $end) OR (kind = 'date' AND date >= $from AND date < $end);
          """;
      // A merged time written in UTC can fall on the day before or after its local day.
      command.Parameters.AddWithValue("$rawFrom", StoryTimes.Day(from.AddDays(-1)));
      command.Parameters.AddWithValue("$rawTo", StoryTimes.Day(to.AddDays(2)));
      command.Parameters.AddWithValue("$keyFrom", CaptureSortKey.From(from, TimeOnly.MinValue));
      command.Parameters.AddWithValue("$keyTo", CaptureSortKey.From(to.AddDays(1), TimeOnly.MinValue));
      command.Parameters.AddWithValue("$from", StoryTimes.Day(from));
      command.Parameters.AddWithValue("$end", StoryTimes.Day(to.AddDays(1)));
      var ids = new List<string>();
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          ids.Add(reader.GetString(0));
        }
      }

      foreach (var item in Load(ids))
      {
        if (item.Time.Day is { } day && day >= from && day <= to)
        {
          if (!itemsByDay.TryGetValue(day.DayNumber, out var onDay))
          {
            onDay = new List<StoryItem>();
            itemsByDay[day.DayNumber] = onDay;
          }

          onDay.Add(item);
        }
      }

      for (var day = from.DayNumber; day <= to.DayNumber; day++)
      {
        daysRead.Add(day);
        if (itemsByDay.TryGetValue(day, out var onDay))
        {
          onDay.Sort((left, right) => left.Ordinal.CompareTo(right.Ordinal));
        }
      }
    }

    /// <summary>Every stored trip with its first and last day.</summary>
    public List<(string Id, DateOnly First, DateOnly Last)> StoredTrips()
    {
      if (storedTrips is not null)
      {
        return storedTrips;
      }

      storedTrips = new List<(string, DateOnly, DateOnly)>();
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT id, first_day, last_day FROM trips;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        storedTrips.Add((reader.GetString(0), StoryTimes.ParseDay(reader.GetString(1)), StoryTimes.ParseDay(reader.GetString(2))));
      }

      return storedTrips;
    }

    private static bool TryDay(string text, out DateOnly day) =>
        DateOnly.TryParseExact(text.Length >= 10 ? text[..10] : text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
  }

  /// <summary>The route positions that place minnex items: inside the recording, not left out; of every item, or of these.</summary>
  internal static Dictionary<string, GeoPoint> RoutePositions(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = minnexItemIds is null
        ? "SELECT minnex_item_id, route_latitude, route_longitude FROM activity_links WHERE places_item = 1;"
        : "SELECT minnex_item_id, route_latitude, route_longitude FROM activity_links WHERE places_item = 1 AND minnex_item_id IN (SELECT value FROM json_each($ids));";
    if (minnexItemIds is not null)
    {
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    }

    var positions = new Dictionary<string, GeoPoint>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      positions[reader.GetString(0)] = new GeoPoint(reader.GetDouble(1), reader.GetDouble(2));
    }

    return positions;
  }

  /// <summary>
  /// The trips found before with their days and the ordinals of the items they held: every trip, or the trips
  /// <paramref name="tripIds"/> names; a trip a later one of the same days took every item from holds none.
  /// </summary>
  private static IReadOnlyList<PriorTrip> PriorTrips(SqliteConnection connection, IReadOnlyCollection<string>? tripIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT t.id, t.first_day, t.last_day, m.ordinal FROM trips AS t
        LEFT JOIN trip_items AS i ON i.trip_id = t.id
        LEFT JOIN minnex_items AS m ON m.id = i.minnex_item_id
        {(tripIds is null ? string.Empty : "WHERE t.id IN (SELECT value FROM json_each($trips))")}
        ORDER BY t.id;
        """;
    if (tripIds is not null)
    {
      command.Parameters.AddWithValue("$trips", JsonSerializer.Serialize(tripIds));
    }

    var trips = new Dictionary<string, (DateOnly First, DateOnly Last, List<long> Held)>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (!trips.TryGetValue(reader.GetString(0), out var trip))
      {
        trip = (StoryTimes.ParseDay(reader.GetString(1)), StoryTimes.ParseDay(reader.GetString(2)), new List<long>());
        trips[reader.GetString(0)] = trip;
      }

      if (!reader.IsDBNull(3))
      {
        trip.Held.Add(reader.GetInt64(3));
      }
    }

    return trips.Select(entry => new PriorTrip(entry.Key, entry.Value.Held, entry.Value.First, entry.Value.Last)).ToArray();
  }

  /// <summary>Reads all rows of <c>trip_items</c> across short paginated read connections.</summary>
  private static Dictionary<string, string> StoredMembershipChunked(string databasePath, CancellationToken cancellationToken)
  {
    const int PageSize = 10_000;
    var membership = new Dictionary<string, string>(StringComparer.Ordinal);
    string? after = null;
    while (true)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var count = 0;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      using (var command = connection.CreateCommand())
      {
        command.CommandText = after is null
            ? "SELECT minnex_item_id, trip_id FROM trip_items ORDER BY minnex_item_id LIMIT $limit;"
            : "SELECT minnex_item_id, trip_id FROM trip_items WHERE minnex_item_id > $after ORDER BY minnex_item_id LIMIT $limit;";
        if (after is not null)
        {
          command.Parameters.AddWithValue("$after", after);
        }

        command.Parameters.AddWithValue("$limit", PageSize);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          after = reader.GetString(0);
          membership[after] = reader.GetString(1);
          count++;
        }
      }

      if (count < PageSize)
      {
        return membership;
      }
    }
  }

  /// <summary>The stored trip of every member, or of these minnex items and the members of these trips.</summary>
  private static Dictionary<string, string> StoredMembership(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds = null, IReadOnlyCollection<string>? tripIds = null)
  {
    using var command = connection.CreateCommand();
    if (minnexItemIds is null || tripIds is null)
    {
      command.CommandText = "SELECT minnex_item_id, trip_id FROM trip_items;";
    }
    else
    {
      command.CommandText = """
          SELECT minnex_item_id, trip_id FROM trip_items WHERE minnex_item_id IN (SELECT value FROM json_each($items))
          UNION
          SELECT minnex_item_id, trip_id FROM trip_items WHERE trip_id IN (SELECT value FROM json_each($trips));
          """;
      command.Parameters.AddWithValue("$items", JsonSerializer.Serialize(minnexItemIds));
      command.Parameters.AddWithValue("$trips", JsonSerializer.Serialize(tripIds));
    }

    var membership = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      membership[reader.GetString(0)] = reader.GetString(1);
    }

    return membership;
  }

  /// <summary>What decides whether a stored trip changed: every value it stores, of every trip or of these.</summary>
  private static Dictionary<string, string> StoredSignatures(SqliteConnection connection, IReadOnlyCollection<string>? tripIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT id, title, first_day, last_day, days, photo_days, home_latitude, home_longitude, home_from_record, path, path_m, farthest_m,
               farthest_latitude, farthest_longitude, countries, places, people, temperature_min, temperature_max, workout_ids, event_id, item_count
        FROM trips {(tripIds is null ? string.Empty : "WHERE id IN (SELECT value FROM json_each($trips))")};
        """;
    if (tripIds is not null)
    {
      command.Parameters.AddWithValue("$trips", JsonSerializer.Serialize(tripIds));
    }

    var signatures = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var values = new object?[reader.FieldCount];
      for (var index = 1; index < reader.FieldCount; index++)
      {
        values[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
      }

      signatures[reader.GetString(0)] = SignatureOf(values.Skip(1).ToArray());
    }

    return signatures;
  }

  private static object?[] Row(Trip trip) => new object?[]
  {
    trip.Title,
    StoryTimes.Day(trip.FirstDay),
    StoryTimes.Day(trip.LastDay),
    (long)trip.Days,
    (long)trip.PhotoDays,
    trip.Home.Latitude,
    trip.Home.Longitude,
    trip.HomeFromRecord ? 1L : 0L,
    PathBlob(trip.Path),
    Math.Round(trip.PathMetres, 1),
    Math.Round(trip.FarthestMetres, 1),
    trip.FarthestPoint.Latitude,
    trip.FarthestPoint.Longitude,
    JsonSerializer.Serialize(trip.Countries),
    JsonSerializer.Serialize(trip.Places),
    JsonSerializer.Serialize(trip.People),
    trip.TemperatureMin,
    trip.TemperatureMax,
    JsonSerializer.Serialize(trip.WorkoutIds),
    trip.EventId,
    (long)trip.ItemIds.Count,
  };

  private static string Signature(Trip trip) => SignatureOf(Row(trip));

  private static string SignatureOf(object?[] values) => string.Join('\u001f', values.Select(value => value switch
  {
    null => "∅",
    byte[] bytes => Convert.ToBase64String(bytes),
    double number => number.ToString("R", CultureInfo.InvariantCulture),
    IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
    _ => value.ToString(),
  }));

  private static void Upsert(SqliteCommand command, Trip trip, string updatedAt)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO trips (id, title, first_day, last_day, days, photo_days, home_latitude, home_longitude, home_from_record, path, path_m, farthest_m,
            farthest_latitude, farthest_longitude, countries, places, people, temperature_min, temperature_max, workout_ids, event_id, item_count, updated_at)
        VALUES ($id, $p0, $p1, $p2, $p3, $p4, $p5, $p6, $p7, $p8, $p9, $p10, $p11, $p12, $p13, $p14, $p15, $p16, $p17, $p18, $p19, $p20, $updatedAt)
        ON CONFLICT (id) DO UPDATE SET title = excluded.title, first_day = excluded.first_day, last_day = excluded.last_day, days = excluded.days,
            photo_days = excluded.photo_days, home_latitude = excluded.home_latitude, home_longitude = excluded.home_longitude,
            home_from_record = excluded.home_from_record, path = excluded.path, path_m = excluded.path_m, farthest_m = excluded.farthest_m,
            farthest_latitude = excluded.farthest_latitude, farthest_longitude = excluded.farthest_longitude, countries = excluded.countries,
            places = excluded.places, people = excluded.people, temperature_min = excluded.temperature_min, temperature_max = excluded.temperature_max,
            workout_ids = excluded.workout_ids, event_id = excluded.event_id, item_count = excluded.item_count, updated_at = excluded.updated_at;
        """;
    command.Parameters.AddWithValue("$id", trip.Id);
    var row = Row(trip);
    for (var index = 0; index < row.Length; index++)
    {
      command.Parameters.AddWithValue($"$p{index.ToString(CultureInfo.InvariantCulture)}", row[index] ?? DBNull.Value);
    }

    command.Parameters.AddWithValue("$updatedAt", updatedAt);
    command.ExecuteNonQuery();
  }

  /// <summary>A trip path as int32 latitude and longitude pairs in 1e-7 degrees, little-endian.</summary>
  public static byte[] PathBlob(IReadOnlyList<GeoPoint> path)
  {
    var bytes = new byte[path.Count * 8];
    for (var index = 0; index < path.Count; index++)
    {
      BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(index * 8), checked((int)Math.Round(path[index].Latitude * 1e7)));
      BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan((index * 8) + 4), checked((int)Math.Round(path[index].Longitude * 1e7)));
    }

    return bytes;
  }

  public static IReadOnlyList<GeoPoint> ReadPath(ReadOnlySpan<byte> bytes)
  {
    var path = new GeoPoint[bytes.Length / 8];
    for (var index = 0; index < path.Length; index++)
    {
      path[index] = new GeoPoint(
          BinaryPrimitives.ReadInt32LittleEndian(bytes[(index * 8)..]) / 1e7,
          BinaryPrimitives.ReadInt32LittleEndian(bytes[((index * 8) + 4)..]) / 1e7);
    }

    return path;
  }
}

/// <summary>
/// A located photo with a day as find_trips last read it: its position, its day number, and its local time in ticks when
/// it has a time of day. A photo whose point is the same takes part in the runs of trips as it did.
/// </summary>
internal readonly record struct TripPoint(GeoPoint Position, int Day, long? Ticks)
{
  /// <summary>The point the home found from the photos counts.</summary>
  public HomePoint Home => new(Position, Day);

  /// <summary>The point of a trip item: a position other than 0, 0 on a day; null otherwise.</summary>
  public static TripPoint? Of(TripItem item) =>
      TripFinder.HomePointOf(item) is { } home ? new TripPoint(home.Position, home.Day, item.Time.HasTimeOfDay ? item.Time.Local!.Value.Ticks : null) : null;
}

/// <summary>The points find_trips last read (<c>trip_points</c>), and the home found from them.</summary>
internal static class TripPoints
{
  /// <summary>Reads all stored points across short paginated read connections so WAL checkpoints are never pinned.</summary>
  public static Dictionary<string, TripPoint> ReadChunked(string databasePath, CancellationToken cancellationToken)
  {
    const int PageSize = 10_000;
    var points = new Dictionary<string, TripPoint>(StringComparer.Ordinal);
    string? after = null;
    while (true)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var count = 0;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      using (var command = connection.CreateCommand())
      {
        command.CommandText = after is null
            ? "SELECT minnex_item_id, latitude, longitude, day, ticks FROM trip_points ORDER BY minnex_item_id LIMIT $limit;"
            : "SELECT minnex_item_id, latitude, longitude, day, ticks FROM trip_points WHERE minnex_item_id > $after ORDER BY minnex_item_id LIMIT $limit;";
        if (after is not null)
        {
          command.Parameters.AddWithValue("$after", after);
        }

        command.Parameters.AddWithValue("$limit", PageSize);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          after = reader.GetString(0);
          points[after] = new TripPoint(new GeoPoint(reader.GetDouble(1), reader.GetDouble(2)), reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetInt64(4));
          count++;
        }
      }

      if (count < PageSize)
      {
        return points;
      }
    }
  }

  /// <summary>The stored points of every item, or of these minnex items.</summary>
  public static Dictionary<string, TripPoint> Read(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = minnexItemIds is null
        ? "SELECT minnex_item_id, latitude, longitude, day, ticks FROM trip_points;"
        : "SELECT minnex_item_id, latitude, longitude, day, ticks FROM trip_points WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    if (minnexItemIds is not null)
    {
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    }

    var points = new Dictionary<string, TripPoint>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      points[reader.GetString(0)] = new TripPoint(new GeoPoint(reader.GetDouble(1), reader.GetDouble(2)), reader.GetInt32(3), reader.IsDBNull(4) ? null : reader.GetInt64(4));
    }

    return points;
  }

  /// <summary>Writes the points that changed; a minnex item without a point any more loses its row.</summary>
  public static void Write(SqliteCommand command, IReadOnlyList<(string MinnexItemId, TripPoint? Point)> changes)
  {
    if (changes.Count == 0)
    {
      return;
    }

    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO trip_points (minnex_item_id, cell_latitude, cell_longitude, day, latitude, longitude, ticks)
        VALUES ($id, $cellLatitude, $cellLongitude, $day, $latitude, $longitude, $ticks)
        ON CONFLICT (minnex_item_id) DO UPDATE SET cell_latitude = excluded.cell_latitude, cell_longitude = excluded.cell_longitude, day = excluded.day,
            latitude = excluded.latitude, longitude = excluded.longitude, ticks = excluded.ticks;
        """;
    var id = command.Parameters.Add("$id", SqliteType.Text);
    var cellLatitude = command.Parameters.Add("$cellLatitude", SqliteType.Integer);
    var cellLongitude = command.Parameters.Add("$cellLongitude", SqliteType.Integer);
    var day = command.Parameters.Add("$day", SqliteType.Integer);
    var latitude = command.Parameters.Add("$latitude", SqliteType.Real);
    var longitude = command.Parameters.Add("$longitude", SqliteType.Real);
    var ticks = command.Parameters.Add("$ticks", SqliteType.Integer);
    foreach (var (minnexItemId, point) in changes.Where(change => change.Point is not null))
    {
      var (cellLat, cellLon) = point!.Value.Home.Cell;
      id.Value = minnexItemId;
      cellLatitude.Value = cellLat;
      cellLongitude.Value = cellLon;
      day.Value = point.Value.Day;
      latitude.Value = point.Value.Position.Latitude;
      longitude.Value = point.Value.Position.Longitude;
      ticks.Value = point.Value.Ticks is { } value ? value : DBNull.Value;
      command.ExecuteNonQuery();
    }

    command.Parameters.Clear();
    var gone = changes.Where(change => change.Point is null).Select(change => change.MinnexItemId).ToArray();
    if (gone.Length > 0)
    {
      command.CommandText = "DELETE FROM trip_points WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(gone));
      command.ExecuteNonQuery();
      command.Parameters.Clear();
    }
  }

  /// <summary>
  /// The home where no home record covers a month (<see cref="TripFinder.FallbackHomeOf(IEnumerable{HomePoint})"/>) once
  /// the points of <paramref name="changes"/> are those of now: the day counts of every cell by the cell index, read again
  /// item by item only for the cells the changes leave or enter, and the points of the top cell.
  /// </summary>
  public static GeoPoint? FallbackHome(SqliteConnection connection, IReadOnlyList<(string MinnexItemId, TripPoint? Point)> changes)
  {
    var changed = changes.Select(change => change.MinnexItemId).ToHashSet(StringComparer.Ordinal);
    var before = Read(connection, changed);
    var touched = before.Values.Select(point => point.Home.Cell)
        .Concat(changes.Where(change => change.Point is not null).Select(change => change.Point!.Value.Home.Cell))
        .ToHashSet();
    var cells = new Dictionary<(int Latitude, int Longitude), (int Days, int FirstDay)>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT cell_latitude, cell_longitude, COUNT(DISTINCT day), MIN(day) FROM trip_points GROUP BY cell_latitude, cell_longitude;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        cells[(reader.GetInt32(0), reader.GetInt32(1))] = (reader.GetInt32(2), reader.GetInt32(3));
      }
    }

    foreach (var cell in touched)
    {
      var days = CellPoints(connection, cell, changed, changes).Select(point => point.Day).ToHashSet();
      if (days.Count == 0)
      {
        cells.Remove(cell);
      }
      else
      {
        cells[cell] = (days.Count, days.Min());
      }
    }

    return TripFinder.TopHomeCell(cells.Select(cell => (cell.Key, cell.Value.Days, cell.Value.FirstDay))) is { } top
        ? TripFinder.MedianOf(CellPoints(connection, top, changed, changes).Select(point => point.Position).ToArray())
        : null;
  }

  /// <summary>The points of one cell with the changed items' points of now in place of those stored.</summary>
  private static IEnumerable<HomePoint> CellPoints(SqliteConnection connection, (int Latitude, int Longitude) cell, HashSet<string> changed, IReadOnlyList<(string MinnexItemId, TripPoint? Point)> changes)
  {
    var points = new List<HomePoint>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT minnex_item_id, latitude, longitude, day FROM trip_points WHERE cell_latitude = $latitude AND cell_longitude = $longitude;";
      command.Parameters.AddWithValue("$latitude", cell.Latitude);
      command.Parameters.AddWithValue("$longitude", cell.Longitude);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        if (!changed.Contains(reader.GetString(0)))
        {
          points.Add(new HomePoint(new GeoPoint(reader.GetDouble(1), reader.GetDouble(2)), reader.GetInt32(3)));
        }
      }
    }

    points.AddRange(changes.Where(change => change.Point is { } point && point.Home.Cell == cell).Select(change => change.Point!.Value.Home));
    return points;
  }
}

/// <summary>
/// The photos with a point or a trip that left the library since find_trips last read them (<c>trip_gone_items</c>): an
/// undone import took them out, or they were copies merged into another photo. The next pass, whatever its photos, finds
/// the trips again around their points and in the trips they were in, and forgets them.
/// </summary>
internal static class TripGoneItems
{
  public const string Table = "trip_gone_items";

  /// <summary>
  /// Notes, in the caller's transaction and before their trip memberships are deleted, the minnex items that
  /// <paramref name="idsSql"/> names (a query of one column <c>id</c>, with the command's parameters) and that have a point
  /// or a trip. When it notes any, a find_trips pass that read the library before them commits nothing and runs again.
  /// </summary>
  public static void Note(SqliteCommand command, string idsSql)
  {
    command.CommandText = $"""
        INSERT OR IGNORE INTO trip_gone_items (minnex_item_id, trip_id)
        SELECT gone.id, (SELECT trip_id FROM trip_items WHERE minnex_item_id = gone.id) FROM ({idsSql}) AS gone
        WHERE EXISTS (SELECT 1 FROM trip_points WHERE minnex_item_id = gone.id) OR EXISTS (SELECT 1 FROM trip_items WHERE minnex_item_id = gone.id);
        """;
    if (command.ExecuteNonQuery() > 0)
    {
      command.CommandText = "UPDATE story_sweep_versions SET version = version + 1 WHERE stage_id = $findTrips;";
      command.Parameters.AddWithValue("$findTrips", StoryStageContracts.FindTripsStageId.Value);
      command.ExecuteNonQuery();
      command.Parameters.RemoveAt("$findTrips");
    }
  }

  /// <summary>The photos noted as gone, with the trip each was in.</summary>
  public static Dictionary<string, string?> Read(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id, trip_id FROM trip_gone_items;";
    var gone = new Dictionary<string, string?>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      gone[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
    }

    return gone;
  }

  /// <summary>Forgets the photos noted as gone that a pass found the trips again around.</summary>
  public static void Forget(SqliteCommand command, IReadOnlyCollection<string> minnexItemIds)
  {
    if (minnexItemIds.Count == 0)
    {
      return;
    }

    command.Parameters.Clear();
    command.CommandText = "DELETE FROM trip_gone_items WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }
}

/// <summary>
/// What the last find_trips pass found the trips with (<c>trip_sweep_state</c>): the user's own person, the home country,
/// the home records of the user's own person and the home found from the photos where no record covers a month.
/// </summary>
internal sealed record TripSweepState(string? MePersonId, string? HomeCountry, IReadOnlyList<HomePeriod> Homes, GeoPoint? Fallback)
{
  /// <summary>Whether trips found with this state read the people and countries of trips as <paramref name="context"/> does: the same user and home country.</summary>
  public bool FindsLike(StoryLibraryContext context) =>
      string.Equals(MePersonId, context.MePersonId, StringComparison.Ordinal)
      && string.Equals(HomeCountry, context.Calendar.HomeCountry, StringComparison.Ordinal);

  public static TripSweepState Of(StoryLibraryContext context, GeoPoint? fallback) => new(context.MePersonId, context.Calendar.HomeCountry, context.Homes, fallback);

  public bool Equals(TripSweepState? other) =>
      other is not null
      && string.Equals(MePersonId, other.MePersonId, StringComparison.Ordinal)
      && string.Equals(HomeCountry, other.HomeCountry, StringComparison.Ordinal)
      && Homes.SequenceEqual(other.Homes)
      && Fallback == other.Fallback;

  public override int GetHashCode() => HashCode.Combine(MePersonId, HomeCountry, Homes.Count, Fallback);

  /// <summary>The state stored by the last pass; null before the first.</summary>
  public static TripSweepState? Read(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT me_person_id, home_country, homes, fallback_latitude, fallback_longitude FROM trip_sweep_state WHERE id = 1;";
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    var homes = (JsonNode.Parse(reader.GetString(2)) as JsonArray ?? new JsonArray()).OfType<JsonObject>()
        .Select(home => new HomePeriod(
            new GeoPoint(home["latitude"]!.GetValue<double>(), home["longitude"]!.GetValue<double>()),
            home["from"]?.GetValue<string>() is { } from ? StoryTimes.ParseDay(from) : null,
            home["to"]?.GetValue<string>() is { } to ? StoryTimes.ParseDay(to) : null))
        .ToArray();
    return new TripSweepState(
        reader.IsDBNull(0) ? null : reader.GetString(0),
        reader.IsDBNull(1) ? null : reader.GetString(1),
        homes,
        reader.IsDBNull(3) || reader.IsDBNull(4) ? null : new GeoPoint(reader.GetDouble(3), reader.GetDouble(4)));
  }

  public void Write(SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO trip_sweep_state (id, me_person_id, home_country, homes, fallback_latitude, fallback_longitude)
        VALUES (1, $me, $country, $homes, $latitude, $longitude)
        ON CONFLICT (id) DO UPDATE SET me_person_id = excluded.me_person_id, home_country = excluded.home_country, homes = excluded.homes,
            fallback_latitude = excluded.fallback_latitude, fallback_longitude = excluded.fallback_longitude;
        """;
    command.Parameters.AddWithValue("$me", (object?)MePersonId ?? DBNull.Value);
    command.Parameters.AddWithValue("$country", (object?)HomeCountry ?? DBNull.Value);
    command.Parameters.AddWithValue("$homes", new JsonArray(Homes.Select(home => (JsonNode?)new JsonObject
    {
      ["latitude"] = home.Position.Latitude,
      ["longitude"] = home.Position.Longitude,
      ["from"] = home.FromMonth is { } from ? StoryTimes.Day(from) : null,
      ["to"] = home.ToMonth is { } to ? StoryTimes.Day(to) : null,
    }).ToArray()).ToJsonString());
    command.Parameters.AddWithValue("$latitude", Fallback is { } fallback ? fallback.Latitude : DBNull.Value);
    command.Parameters.AddWithValue("$longitude", Fallback is { } point ? point.Longitude : DBNull.Value);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
  }
}
