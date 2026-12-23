using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Minnex.Photos.Pipeline;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The <c>fetch_weather</c> stage: one lane with the weather service's rate limit. For each minnex item
/// of a batch it finds the weather location and cell days (six location rules), asks the service for
/// the cell days that are not cached and do not wait after a failed lookup (only when the user turned
/// weather on, and only the cell centre and dates), stores them compactly, and derives the item's
/// reading or the state that says why it has none. Workouts with a route that have no weather yet get
/// theirs from the same cache. An item whose weather key did not change keeps its row untouched.
/// </summary>
internal sealed class FetchWeatherStageExecutor : IBatchStageExecutor
{
  public const int StageVersion = 1;

  /// <summary>The most minnex items one batch of the cache takes; it sends nothing, so its batches never wait.</summary>
  public const int ItemsPerBatch = 200;

  /// <summary>The lanes the cache runs on at once.</summary>
  public const int CacheLanes = 4;

  /// <summary>The most minnex items one lookup batch takes: few, so the photos a request answers come in at once.</summary>
  public const int LookupItemsPerBatch = 20;

  /// <summary>What the cache says of a minnex item: it told the weather, or a lookup is needed.</summary>
  public const string Settled = "settled";
  public const string NeedsLookup = "lookup";

  /// <summary>The most workouts one batch gives weather to.</summary>
  public const int WorkoutsPerBatch = 100;

  public const string MissingMinnexItemReason = "Missing minnex item";

  private static readonly JsonSerializerOptions ReadingJson = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
  };

  private readonly WeatherClient? client;
  private readonly WeatherCellDayStore days;
  private readonly IStoryItemFacts? facts;
  private readonly ILibraryChangeSink? changes;
  private readonly EngineDerivationRequests? derivations;
  private readonly Func<DateTimeOffset> utcNow;
  private readonly Func<GeoPoint, string?>? zoneAt;
  private readonly bool lookups;

  /// <param name="days">The weather the service gave, kept apart from the library (<see cref="WeatherCellDayStore"/>).</param>
  /// <param name="client">The one weather client of the process, so its request spacing holds across every lookup; null sends nothing.</param>
  /// <param name="timeZones">The time zones of positions; a moment on the UTC clock waits for them to load.</param>
  /// <param name="lookups">
  /// True for the lookup stage (<c>fetch_weather</c>), which asks the service for what the cache lacks; false for
  /// the cache stage (<c>weather_from_cache</c>), which never sends and leaves to the lookup what the cache lacks.
  /// </param>
  /// <param name="derivations">
  /// Where a job that does not make both the days and the trips itself, as turning weather on does not, asks for those
  /// of the photos whose temperature or sky it changed.
  /// </param>
  public FetchWeatherStageExecutor(WeatherCellDayStore days, WeatherClient? client, IStoryItemFacts? facts = null, ILibraryChangeSink? changes = null, Func<DateTimeOffset>? utcNow = null, Func<Task<TimeZoneAreas?>>? timeZones = null, bool lookups = true, EngineDerivationRequests? derivations = null)
  {
    ArgumentNullException.ThrowIfNull(days);
    this.days = days;
    this.lookups = lookups;
    LaneProfile = lookups ? new(LookupItemsPerBatch, 1) : new(ItemsPerBatch, CacheLanes);
    this.client = client;
    this.facts = facts;
    this.changes = changes;
    this.derivations = derivations;
    this.utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    zoneAt = timeZones is null ? null : position => timeZones().GetAwaiter().GetResult()?.ZoneAt(position.Latitude, position.Longitude);
  }

  public StageId StageId => lookups ? StoryStageContracts.FetchWeatherStageId : StoryStageContracts.WeatherFromCacheStageId;

  public StageLaneProfile LaneProfile { get; }

  public IStageLane OpenLane(StageLaneContext context)
  {
    ArgumentNullException.ThrowIfNull(context);
    if (!lookups)
    {
      return new StoryPassLane((items, cancellationToken) => Pass(context.DatabasePath, items, cancellationToken, jobId: context.JobId, subtaskId: context.SubtaskId));
    }

    // The lane runs the passes of one job one after another: what a pass learned holds for the passes after it.
    var memory = new WeatherLookupMemory();
    return new StoryPassLane((items, cancellationToken) => LookupPass(context.DatabasePath, context.JobId, items, memory, cancellationToken));
  }

  /// <summary>
  /// The lookup lane: the photos the cache settled in this job pass at once with the weather it gave them; only the
  /// others are looked up.
  /// </summary>
  private StageBatchCommit LookupPass(string databasePath, string jobId, IReadOnlyList<PipelineWorkItem> items, WeatherLookupMemory memory, CancellationToken cancellationToken)
  {
    var settled = new Dictionary<string, string>(StringComparer.Ordinal);
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT k.value, w.state
          FROM json_each($ids) AS k
          JOIN job_subtask_items AS c ON c.id = $cache || ':' || json_extract(k.value, '$[0]')
          JOIN item_weather AS w ON w.minnex_item_id = json_extract(k.value, '$[1]')
          WHERE json_extract(c.output_fields, '$.weather_from_cache') = 'settled';
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(items.Where(item => item.MinnexItemId is not null).Select(item => new object[] { item.ItemIndex, item.MinnexItemId! })));
      command.Parameters.AddWithValue("$cache", $"subtask_{jobId}_{StoryStageContracts.WeatherFromCacheStageId.Value}");
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        using var key = JsonDocument.Parse(reader.GetString(0));
        settled[key.RootElement[0].GetInt32().ToString(CultureInfo.InvariantCulture)] = reader.GetString(1);
      }
    }

    var rest = items.Where(item => !settled.ContainsKey(item.ItemIndex.ToString(CultureInfo.InvariantCulture))).ToArray();
    var looked = rest.Length > 0 ? Pass(databasePath, rest, cancellationToken, memory, jobId) : null;
    return command =>
    {
      var results = looked is null ? new List<StageItemResult>() : looked(command).ToList();
      foreach (var item in items)
      {
        if (settled.TryGetValue(item.ItemIndex.ToString(CultureInfo.InvariantCulture), out var state))
        {
          results.Add(new StageItemResult(item.ItemId, new StageExecutionResult(true, new Dictionary<string, string>(StringComparer.Ordinal) { [StoryStageContracts.WeatherReadingField.Value] = state })));
        }
      }

      return results;
    };
  }

  /// <summary>A stored or derived weather row of one minnex item.</summary>
  internal sealed record WeatherRow(string State, string? Key, string? Source, string? InferredKind, double? Latitude, double? Longitude, string? Reading, double? Temperature, string? Sky);

  /// <param name="memory">What the lookups of the job's earlier passes learned; null for a pass on its own.</param>
  /// <param name="jobId">The job the pass runs in: one that does not make the days and trips asks for them where the weather changed.</param>
  public StageBatchCommit Pass(string databasePath, IReadOnlyList<PipelineWorkItem> items, CancellationToken cancellationToken, WeatherLookupMemory? memory = null, string? jobId = null, string? subtaskId = null)
  {
    var ids = items.Select(item => item.MinnexItemId).Where(id => id is not null).Select(id => id!).Distinct(StringComparer.Ordinal).ToArray();
    var started = utcNow();
    var today = DateOnly.FromDateTime(started.UtcDateTime);
    var rows = new Dictionary<string, WeatherRow>(StringComparer.Ordinal);
    var changedItems = new List<string>();
    var retold = new List<string>();
    var asksForStories = false;
    var fetched = new List<(WeatherCell Cell, DateOnly Date, WeatherCellDay Day)>();
    var misses = new List<(WeatherCell Cell, DateOnly Date, string Failure, int? Status)>();
    var notSent = new List<(WeatherCell Cell, DateOnly Date, string Failure, DateTimeOffset? Due)>();
    var workoutRows = new List<(string Id, WeatherCell Cell, string Reading)>();
    var lookupIds = new HashSet<string>(StringComparer.Ordinal);
    var waitsFor = new Dictionary<string, (WeatherCell Cell, DateOnly Date)>(StringComparer.Ordinal);
    // What the requests of the pass told of the service: it answered one, or one found no service (both when it went
    // away after an answer).
    var answered = false;
    var foundNoService = false;
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      var context = StoryLibraryContext.Load(connection);
      var batch = StoryItems.Load(connection, ids, cancellationToken);
      var batchFacts = new StoryItemFacts?[batch.Count];
      facts?.Load(connection, batch, batchFacts, cancellationToken);
      var weatherItems = new List<WeatherItem>(batch.Count);
      for (var index = 0; index < batch.Count; index++)
      {
        weatherItems.Add(ToWeatherItem(batch[index], batchFacts[index]));
      }

      var neighbours = Neighbours(connection, batch, cancellationToken);
      var neighbourFacts = new StoryItemFacts?[neighbours.Count];
      facts?.Load(connection, neighbours, neighbourFacts, cancellationToken);
      var locations = new WeatherLocations(weatherItems.Concat(neighbours.Select((item, index) => ToWeatherItem(item, neighbourFacts[index]))).ToArray(), zoneAt);
      var needs = weatherItems.Select(locations.Need).ToArray();
      var workouts = WorkoutsWithoutWeather(connection);
      var needed = new HashSet<(WeatherCell Cell, DateOnly Date)>();
      foreach (var need in needs)
      {
        if (need.Location is { } location)
        {
          foreach (var day in need.Days)
          {
            needed.Add((location.Cell, day));
          }
        }
      }

      foreach (var workout in workouts)
      {
        if (WorkoutWeatherReadings.Needs(workout.SimplifiedRoute, workout.StartUtc, workout.EndUtc, workout.OffsetMinutes) is { } workoutNeeds)
        {
          foreach (var day in workoutNeeds.Days)
          {
            needed.Add((workoutNeeds.Cell, day));
          }
        }
      }

      // Each needed cell day and the next day, for hour 24.
      var lookupKeys = needed.SelectMany(entry => new[] { entry, (entry.Cell, entry.Date.AddDays(1)) }).ToHashSet();
      var cache = days.Load(lookupKeys);
      var provisional = needed.Count > 0 ? days.Provisional(needed, started) : new HashSet<(WeatherCell, DateOnly)>();
      // The failed lookups of the cell days, as the library keeps them and as the job's earlier passes found them.
      var failures = WeatherRetryRows.Failures(connection, needed);
      memory?.Recall(lookupKeys, cache, provisional, failures);
      var missed = failures.Keys.ToHashSet();
      bool Known(WeatherCell cell, DateOnly date) => cache.ContainsKey((cell, date)) && !provisional.Contains((cell, date));

      // A cell day whose lookup failed is not asked for again before it is due: its photos keep saying the service was
      // not reached, and wait for it.
      bool KnownOrWaiting(WeatherCell cell, DateOnly date) =>
          Known(cell, date) || (failures.TryGetValue((cell, date), out var failure) && failure.WaitsAt(started));
      if (lookups && context.WeatherOn && client is not null && needed.Count > 0)
      {
        // A cell day read while it was recent may have been revised since: it is read again when a photo of it is.
        // Before each request the cache and the failed lookups are read again for its days, which another lookup may
        // have brought in or found failing meanwhile.
        bool SettledSince(WeatherRun run)
        {
          var keys = Dates(run).Select(date => (run.Cell, date)).ToHashSet();
          foreach (var (key, day) in days.Load(keys))
          {
            cache[key] = day;
          }

          foreach (var (key, failure) in WeatherRetryRows.Failures(connection, keys))
          {
            WeatherLookupMemory.Keep(failures, key, failure);
            missed.Add(key);
          }

          // Only the days photos need decide: the days a run is widened by come along for free.
          return keys.Where(needed.Contains).All(key => KnownOrWaiting(key.Cell, key.date));
        }

        // After a lookup of the job found no service the lane sends nothing until that failure's first wait ended, and
        // the cell days it would ask for were not reached either.
        var noService = memory is not null && started < memory.NoServiceUntil;
        var lookup = noService
            ? new WeatherLookupResult([], [], WeatherPlanner.Plan(needed, KnownOrWaiting, today).Runs, [], false)
            : new WeatherLookup(client, enabled: true)
                .FetchAsync(needed, KnownOrWaiting, today, cancellationToken, SettledSince)
                .GetAwaiter()
                .GetResult();
        foreach (var (cell, date, day) in lookup.Fetched)
        {
          cache[(cell, date)] = day;
          fetched.Add((cell, date, day));
          missed.Remove((cell, date));
        }

        // What the service answered is kept at once, apart from the library: it holds whatever becomes of this pass.
        days.Store(lookup.Fetched, utcNow());

        foundNoService = lookup.Failed.Any(run => run.Failure == WeatherFailure.Unreachable);
        answered = lookup.Fetched.Count > 0 || lookup.Failed.Any(run => run.Failure != WeatherFailure.Unreachable);
        var sentMisses = new List<(WeatherCell Cell, DateOnly Date, string Failure)>();
        foreach (var failed in lookup.Failed)
        {
          var failure = FailureText(failed.Failure!.Value);
          foreach (var date in Dates(failed.Run))
          {
            misses.Add((failed.Run.Cell, date, failure, failed.StatusCode));
            sentMisses.Add((failed.Run.Cell, date, failure));
            missed.Add((failed.Run.Cell, date));
          }
        }

        var learnedAt = utcNow();
        memory?.Learn(lookup.Fetched, sentMisses, foundNoService, learnedAt);

        // A run not sent is no try (WeatherRetryRows.StoreNotSent). After a lookup of the job found no service its cell
        // days were not reached either, and one without a failure is due when the lane sends again; while the client
        // rests, one is due at once.
        DateTimeOffset? sendsAgain = noService ? memory!.NoServiceUntil : foundNoService ? learnedAt + WeatherRetryRows.Waits[0] : null;
        foreach (var run in lookup.NotSent)
        {
          foreach (var date in Dates(run))
          {
            notSent.Add((run.Cell, date, sendsAgain is null ? WeatherRetryRows.NotSent : FailureText(WeatherFailure.Unreachable), sendsAgain));
            missed.Add((run.Cell, date));
          }
        }
      }

      WeatherCellDay? Cached(WeatherCell cell, DateOnly date) => cache.GetValueOrDefault((cell, date));
      var stored = StoredRows(connection, ids);
      for (var index = 0; index < batch.Count; index++)
      {
        var need = needs[index];
        // Any failed lookup of the cell day (no network, repeated 429, another status, an answer
        // that is not the service's data) is "Service not reached", never "No data", and is tried again.
        // The cache leaves a photo whose area and days it lacks to the lookup, which tells its weather; a photo whose
        // missing days wait after a failed lookup says at once that the service was not reached.
        if (!lookups && context.WeatherOn && client is not null && need.Location is { } wanted && need.Days.Any(day => !KnownOrWaiting(wanted.Cell, day)))
        {
          lookupIds.Add(batch[index].Id);
          continue;
        }

        var unreached = need.Location is { } location && need.Days.Count > 0 && missed.Contains((location.Cell, need.Days[0]));
        var weather = ItemWeatherDerive.For(need, Cached, context.WeatherOn, unreached, today);
        var row = Row(weather);
        rows[batch[index].Id] = row;
        if (weather.State == WeatherState.Unreachable)
        {
          waitsFor[batch[index].Id] = (need.Location!.Cell, need.Days[0]);
        }
        var before = stored.GetValueOrDefault(batch[index].Id);
        if (before != row)
        {
          changedItems.Add(batch[index].Id);
        }

        // What the day captions and trips tell of the weather: the temperature and the sky.
        if (before?.Temperature != row.Temperature || before?.Sky != row.Sky)
        {
          retold.Add(batch[index].Id);
        }
      }

      asksForStories = retold.Count > 0 && derivations is not null && jobId is not null && !MakesTheDaysAndTrips(connection, jobId);

      foreach (var workout in workouts)
      {
        if (WorkoutWeatherReadings.Read(workout.Id, workout.SimplifiedRoute, workout.StartUtc, workout.EndUtc, workout.OffsetMinutes, Cached) is { } reading)
        {
          workoutRows.Add((workout.Id, reading.Cell, JsonSerializer.Serialize(new
          {
            reading.Start,
            reading.End,
            reading.Day,
            source = "Open-Meteo",
          }, ReadingJson)));
        }
      }
    }

    var at = utcNow();
    var now = WeatherRetryRows.Text(at);
    var failedKeys = misses.Select(miss => (miss.Cell, miss.Date)).Concat(notSent.Select(miss => (miss.Cell, miss.Date))).ToHashSet();
    return command =>
    {
      // The cell days another lookup kept until now: a failure of one of them is not recorded.
      var keptSince = failedKeys.Count > 0 ? days.Has(failedKeys) : [];
      foreach (var (cell, date, _) in fetched)
      {
        WeatherRetryRows.Answered(command, cell, date, at);
      }

      foreach (var (cell, date, failure, status) in misses)
      {
        WeatherRetryRows.StoreMiss(command, cell, date, failure, status, at, keptSince.Contains((cell, date)));
      }

      foreach (var (cell, date, failure, due) in notSent)
      {
        WeatherRetryRows.StoreNotSent(command, cell, date, failure, due ?? at, at, keptSince.Contains((cell, date)));
      }

      // The retry rounds wait while lookups find no service; an answer, from this job or any other, ends their wait.
      if (answered)
      {
        WeatherServiceReach.Answered(command, at);
      }

      if (foundNoService)
      {
        WeatherServiceReach.NotReached(command, at);
      }

      foreach (var id in changedItems)
      {
        StoreRow(command, id, rows[id], now);
      }

      // Every photo the pass derived, written now or kept as another pass wrote it, waits while its stored weather says
      // the service was not reached, and only then.
      WeatherRetryRows.UpdateWaits(command, rows.Keys, waitsFor, at);

      foreach (var (id, cell, reading) in workoutRows)
      {
        command.Parameters.Clear();
        command.CommandText = """
            INSERT INTO activity_weather (activity_id, latitude_steps, longitude_steps, reading, updated_at) VALUES ($id, $lat, $lon, $reading, $now)
            ON CONFLICT (activity_id) DO UPDATE SET latitude_steps = excluded.latitude_steps, longitude_steps = excluded.longitude_steps,
                reading = excluded.reading, updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$lat", cell.LatitudeSteps);
        command.Parameters.AddWithValue("$lon", cell.LongitudeSteps);
        command.Parameters.AddWithValue("$reading", reading);
        command.Parameters.AddWithValue("$now", now);
        command.ExecuteNonQuery();
      }

      var results = new List<StageItemResult>(items.Count);
      var fromCacheHits = 0L;
      for (var index = 0; index < items.Count; index++)
      {
        var item = items[index];
        var state = item.MinnexItemId is { } id && rows.TryGetValue(id, out var row) ? row.State : null;
        var lookupLater = item.MinnexItemId is { } waiting && lookupIds.Contains(waiting);
        if (!lookups && !lookupLater && state is "hour" or "day")
        {
          fromCacheHits++;
        }

        Action? afterCommit = null;
        if (index == 0 && changes is not null && changedItems.Count > 0)
        {
          var published = changedItems.ToArray();
          afterCommit = () => changes.Publish(new LibraryChange(published, LibraryChangeCause.Sweep, new[] { StoryFacets.WeatherDimension, StoryFacets.SunDimension }));
        }

        // A state without weather (no date, only a rough date, no location) is the item's weather
        // result, not a failure: the items after this stage (day summaries) still take the item.
        var output = lookups
            ? (StoryStageContracts.WeatherReadingField.Value, state)
            : (StoryStageContracts.WeatherFromCacheField.Value, lookupLater ? NeedsLookup : state is null ? null : Settled);
        results.Add(new StageItemResult(
            item.ItemId,
            output.Item2 is null
                ? new StageExecutionResult(false, ErrorMessage: MissingMinnexItemReason, BlockedReason: MissingMinnexItemReason)
                : new StageExecutionResult(true, new Dictionary<string, string>(StringComparer.Ordinal) { [output.Item1] = output.Item2 }),
            afterCommit));
      }

      if (!lookups && subtaskId is not null && fromCacheHits > 0)
      {
        SubtaskCounts.Add(command, subtaskId, new[] { new SubtaskCount(WeatherImportDigestPart.FromCacheCounter, string.Empty, fromCacheHits) });
      }

      if (asksForStories)
      {
        // The days and trips of the photos whose weather now reads otherwise, asked for with this commit: a job that
        // does not make them both, as turning weather on does not, would leave their captions or trip temperatures as
        // they were. The requests of the job's batches gather while it runs, into one job after it.
        var requested = derivations!.Save(command, EngineDerivationRequests.DaysAndTrips, retold, EngineReason.OfJob(command, jobId!, EngineDerivationRequests.DaysAndTrips), askingJobId: jobId);
        if (results.Count > 0)
        {
          results[0] = results[0] with { AfterCommit = CopyStageSupport.Then(results[0].AfterCommit, requested) };
        }
        else
        {
          requested();
        }
      }

      return results;
    };
  }

  /// <summary>Whether a job makes the days and the trips of its photos itself, after their weather.</summary>
  private static bool MakesTheDaysAndTrips(SqliteConnection connection, string jobId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT COUNT(DISTINCT stage_id) FROM job_subtasks
        WHERE job_id = $job AND stage_id IN ($days, $trips);
        """;
    command.Parameters.AddWithValue("$job", jobId);
    command.Parameters.AddWithValue("$days", StoryStageContracts.SummarizeDaysStageId.Value);
    command.Parameters.AddWithValue("$trips", StoryStageContracts.FindTripsStageId.Value);
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 2;
  }

  public static string StateText(WeatherState state) => state switch
  {
    WeatherState.Hour => "hour",
    WeatherState.Day => "day",
    WeatherState.NoDate => "no_date",
    WeatherState.RoughDate => "rough_date",
    WeatherState.NoLocation => "no_location",
    WeatherState.Off => "off",
    WeatherState.Pending => "pending",
    WeatherState.Unreachable => "unreachable",
    _ => "no_data",
  };

  public static string SourceText(WeatherLocationSource source) => source switch
  {
    WeatherLocationSource.User => "user",
    WeatherLocationSource.Gps => "gps",
    WeatherLocationSource.Route => "route",
    WeatherLocationSource.Inferred => "inferred",
    WeatherLocationSource.Place => "place",
    _ => "nearby",
  };

  private static WeatherRow Row(ItemWeather weather)
  {
    string? reading = weather.Hour is { } hour
        ? JsonSerializer.Serialize(hour, ReadingJson)
        : weather.Day is { } day ? JsonSerializer.Serialize(day, ReadingJson) : null;
    var sky = weather.Hour?.Condition ?? weather.Day?.Day.Condition;
    return new WeatherRow(
        StateText(weather.State),
        weather.Key,
        weather.Location is { } location ? SourceText(location.Source) : null,
        weather.Location?.InferredKind is { } kind ? StoryJson.InferredText(kind) : null,
        weather.Location?.Position.Latitude,
        weather.Location?.Position.Longitude,
        reading,
        weather.Hour?.Temperature,
        sky);
  }

  private static WeatherItem ToWeatherItem(StoryItem item, StoryItemFacts? fact) => new(
      item.Ordinal,
      item.Time,
      item.UserPosition,
      item.Gps,
      item.HandPlacement?.Position,
      fact?.Inferred,
      fact?.PlaceIds);

  /// <summary>
  /// The minnex items with a position taken within 2 hours of a batch item that has a real time and no
  /// position of its own: rule 6, the nearest GPS photo in time. The closest few on each side of
  /// the item's time are read, so a busy hour of GPS photos still gives the nearest one. A fused item
  /// is found by its effective time and position (the user's time and place, the place's time zone);
  /// an item not fused yet by its merged values.
  /// </summary>
  private static IReadOnlyList<StoryItem> Neighbours(SqliteConnection connection, IReadOnlyList<StoryItem> batch, CancellationToken cancellationToken)
  {
    const int PerSide = 4;
    var ids = new HashSet<string>(StringComparer.Ordinal);
    var batchIds = batch.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
    using var before = connection.CreateCommand();
    before.CommandText = $"""
        SELECT e.minnex_item_id FROM effective_values AS e
        JOIN minnex_items AS m ON m.id = e.minnex_item_id AND m.state = 'active'
        WHERE e.captured_at_sort_key >= $fromKey AND e.captured_at_sort_key < $atKey AND e.captured_at_precision = 'datetime'
          AND e.latitude IS NOT NULL AND e.longitude IS NOT NULL AND e.location_stand_in = 0
        ORDER BY e.captured_at_sort_key DESC LIMIT {PerSide};
        """;
    using var after = connection.CreateCommand();
    after.CommandText = $"""
        SELECT e.minnex_item_id FROM effective_values AS e
        JOIN minnex_items AS m ON m.id = e.minnex_item_id AND m.state = 'active'
        WHERE e.captured_at_sort_key >= $atKey AND e.captured_at_sort_key < $toKey AND e.captured_at_precision = 'datetime'
          AND e.latitude IS NOT NULL AND e.longitude IS NOT NULL AND e.location_stand_in = 0
        ORDER BY e.captured_at_sort_key LIMIT {PerSide};
        """;
    using var unfusedBefore = connection.CreateCommand();
    unfusedBefore.CommandText = $"""
        SELECT id FROM minnex_items
        WHERE state = 'active' AND captured_at >= $from AND captured_at < $at AND captured_at_precision = 'datetime'
          AND latitude IS NOT NULL AND longitude IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM effective_values AS e WHERE e.minnex_item_id = minnex_items.id)
        ORDER BY captured_at DESC LIMIT {PerSide};
        """;
    using var unfusedAfter = connection.CreateCommand();
    unfusedAfter.CommandText = $"""
        SELECT id FROM minnex_items
        WHERE state = 'active' AND captured_at >= $at AND captured_at < $to AND captured_at_precision = 'datetime'
          AND latitude IS NOT NULL AND longitude IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM effective_values AS e WHERE e.minnex_item_id = minnex_items.id)
        ORDER BY captured_at LIMIT {PerSide};
        """;
    foreach (var item in batch)
    {
      if (!item.Time.IsReal || item.OwnPosition is not null)
      {
        continue;
      }

      var local = item.Time.Local!.Value;
      foreach (var command in new[] { before, after, unfusedBefore, unfusedAfter })
      {
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$from", StoryTimes.Local(local.AddHours(-WeatherLocations.NearbyHours)));
        command.Parameters.AddWithValue("$at", StoryTimes.Local(local));
        command.Parameters.AddWithValue("$to", StoryTimes.Local(local.AddHours(WeatherLocations.NearbyHours).AddSeconds(1)));
        command.Parameters.AddWithValue("$fromKey", CaptureSortKey.From(local.AddHours(-WeatherLocations.NearbyHours)));
        command.Parameters.AddWithValue("$atKey", CaptureSortKey.From(local));
        command.Parameters.AddWithValue("$toKey", CaptureSortKey.From(local.AddHours(WeatherLocations.NearbyHours).AddSeconds(1)));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          var id = reader.GetString(0);
          if (!batchIds.Contains(id))
          {
            ids.Add(id);
          }
        }
      }
    }

    return ids.Count == 0 ? Array.Empty<StoryItem>() : StoryItems.Load(connection, ids, cancellationToken);
  }

  /// <summary>Workouts with a route whose weather was not read since they last changed.</summary>
  private static IReadOnlyList<StoredActivity> WorkoutsWithoutWeather(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT a.id, a.sport, a.name, a.start_utc, a.end_utc, a.utc_offset_minutes, a.local_date, a.distance_m, a.duration_s, a.route_simplified, a.richest_source_key, a.updated_at
        FROM activities a
        WHERE a.has_route = 1 AND a.route_simplified IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM activity_weather w WHERE w.activity_id = a.id AND w.updated_at >= a.updated_at)
        ORDER BY a.start_utc
        LIMIT $limit;
        """;
    command.Parameters.AddWithValue("$limit", WorkoutsPerBatch);
    var workouts = new List<StoredActivity>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      workouts.Add(new StoredActivity(
          reader.GetString(0),
          reader.GetString(1),
          reader.GetString(2),
          StoryTimes.ParseUtc(reader.GetString(3)),
          StoryTimes.ParseUtc(reader.GetString(4)),
          reader.GetInt32(5),
          StoryTimes.ParseDay(reader.GetString(6)),
          reader.IsDBNull(7) ? null : reader.GetInt32(7),
          reader.GetInt32(8),
          Array.Empty<RoutePoint>(),
          WorkoutRouteBlob.Decode((byte[])reader[9]),
          reader.GetString(10),
          reader.GetString(11)));
    }

    return workouts;
  }

  private static Dictionary<string, WeatherRow> StoredRows(SqliteConnection connection, IReadOnlyCollection<string> ids)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT minnex_item_id, state, weather_key, location_source, inferred_kind, latitude, longitude, reading, temperature, sky
        FROM item_weather WHERE stage_version = $version AND minnex_item_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$version", StageVersion);
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    var rows = new Dictionary<string, WeatherRow>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows[reader.GetString(0)] = new WeatherRow(
          reader.GetString(1),
          reader.IsDBNull(2) ? null : reader.GetString(2),
          reader.IsDBNull(3) ? null : reader.GetString(3),
          reader.IsDBNull(4) ? null : reader.GetString(4),
          reader.IsDBNull(5) ? null : reader.GetDouble(5),
          reader.IsDBNull(6) ? null : reader.GetDouble(6),
          reader.IsDBNull(7) ? null : reader.GetString(7),
          reader.IsDBNull(8) ? null : reader.GetDouble(8),
          reader.IsDBNull(9) ? null : reader.GetString(9));
    }

    return rows;
  }

  /// <summary>
  /// Writes the weather row of a minnex item that still exists: a minnex item merged away while the pass read it has its
  /// rows removed by the merge, and gets none back.
  /// </summary>
  private static void StoreRow(SqliteCommand command, string id, WeatherRow row, string now)
  {
    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO item_weather (minnex_item_id, state, weather_key, location_source, inferred_kind, latitude, longitude, reading, temperature, sky, stage_version, updated_at)
        SELECT $id, $state, $key, $source, $kind, $lat, $lon, $reading, $temperature, $sky, $version, $now
        WHERE EXISTS (SELECT 1 FROM minnex_items WHERE id = $id)
        ON CONFLICT (minnex_item_id) DO UPDATE SET state = excluded.state, weather_key = excluded.weather_key, location_source = excluded.location_source,
            inferred_kind = excluded.inferred_kind, latitude = excluded.latitude, longitude = excluded.longitude, reading = excluded.reading,
            temperature = excluded.temperature, sky = excluded.sky, stage_version = excluded.stage_version, updated_at = excluded.updated_at;
        """;
    command.Parameters.AddWithValue("$id", id);
    command.Parameters.AddWithValue("$state", row.State);
    command.Parameters.AddWithValue("$key", (object?)row.Key ?? DBNull.Value);
    command.Parameters.AddWithValue("$source", (object?)row.Source ?? DBNull.Value);
    command.Parameters.AddWithValue("$kind", (object?)row.InferredKind ?? DBNull.Value);
    command.Parameters.AddWithValue("$lat", (object?)row.Latitude ?? DBNull.Value);
    command.Parameters.AddWithValue("$lon", (object?)row.Longitude ?? DBNull.Value);
    command.Parameters.AddWithValue("$reading", (object?)row.Reading ?? DBNull.Value);
    command.Parameters.AddWithValue("$temperature", (object?)row.Temperature ?? DBNull.Value);
    command.Parameters.AddWithValue("$sky", (object?)row.Sky ?? DBNull.Value);
    command.Parameters.AddWithValue("$version", StageVersion);
    command.Parameters.AddWithValue("$now", now);
    command.ExecuteNonQuery();
  }

  private static IEnumerable<DateOnly> Dates(WeatherRun run)
  {
    for (var date = run.Start; date <= run.End; date = date.AddDays(1))
    {
      yield return date;
    }
  }

  private static string FailureText(WeatherFailure failure) => failure switch
  {
    WeatherFailure.Unreachable => "unreachable",
    WeatherFailure.RateLimited => "rate_limited",
    WeatherFailure.BadRequest => "bad_request",
    WeatherFailure.NoData => "no_data",
    _ => "status",
  };
}

/// <summary>
/// What the weather lookups of one job's lane learned, for the passes after them. The engine writes a pass while the
/// lane runs the next, so a pass may not find in the library yet what the pass before it learned: the cell days the
/// service answered in the last passes come along from here, and a cell day a lookup of the job found failing waits
/// here at least its first wait, so no pass of the job asks for it again meanwhile. After a lookup found no service the
/// lane sends nothing until that failure's first wait ended. Used by one lane at a time.
/// </summary>
internal sealed class WeatherLookupMemory
{
  /// <summary>The passes whose answers come along: the one the engine may still be writing, and the one before it.</summary>
  private const int AnsweringPasses = 2;

  private readonly Queue<IReadOnlyList<(WeatherCell Cell, DateOnly Date, WeatherCellDay Day)>> answers = new();
  private readonly Dictionary<(WeatherCell Cell, DateOnly Date), WeatherCellDayFailure> failures = new();
  private DateTimeOffset forgetAt = DateTimeOffset.MinValue;

  /// <summary>Until when the lane sends nothing, since a lookup of the job found no service.</summary>
  public DateTimeOffset NoServiceUntil { get; private set; } = DateTimeOffset.MinValue;

  /// <summary>
  /// Adds what the job's earlier passes learned about these cell days to what a pass read from the library: an answer of
  /// the last passes is cached and not provisional, and a failure waits as long as the longer of its two waits.
  /// </summary>
  public void Recall(
      IReadOnlySet<(WeatherCell Cell, DateOnly Date)> keys,
      Dictionary<(WeatherCell Cell, DateOnly Date), WeatherCellDay> cache,
      HashSet<(WeatherCell Cell, DateOnly Date)> provisional,
      Dictionary<(WeatherCell Cell, DateOnly Date), WeatherCellDayFailure> failed)
  {
    ArgumentNullException.ThrowIfNull(keys);
    ArgumentNullException.ThrowIfNull(cache);
    ArgumentNullException.ThrowIfNull(provisional);
    ArgumentNullException.ThrowIfNull(failed);
    foreach (var key in keys)
    {
      if (failures.TryGetValue(key, out var failure))
      {
        Keep(failed, key, failure);
      }
    }

    foreach (var pass in answers)
    {
      foreach (var (cell, date, day) in pass)
      {
        if (keys.Contains((cell, date)))
        {
          cache[(cell, date)] = day;
          provisional.Remove((cell, date));
          failed.Remove((cell, date));
        }
      }
    }
  }

  /// <summary>
  /// Keeps what a pass learned: the cell days the service answered, the failed lookups it sent, each waiting at least
  /// its first wait from now, and whether one found no service.
  /// </summary>
  public void Learn(
      IReadOnlyList<(WeatherCell Cell, DateOnly Date, WeatherCellDay Day)> answered,
      IReadOnlyList<(WeatherCell Cell, DateOnly Date, string Failure)> failed,
      bool foundNoService,
      DateTimeOffset now)
  {
    ArgumentNullException.ThrowIfNull(answered);
    ArgumentNullException.ThrowIfNull(failed);
    answers.Enqueue(answered);
    while (answers.Count > AnsweringPasses)
    {
      answers.Dequeue();
    }

    foreach (var (cell, date, _) in answered)
    {
      failures.Remove((cell, date));
    }

    if (now >= forgetAt)
    {
      // A failure whose first wait ended is in the library by now, which tells when it is due.
      foreach (var key in failures.Where(entry => !entry.Value.WaitsAt(now)).Select(entry => entry.Key).ToArray())
      {
        failures.Remove(key);
      }

      forgetAt = now + WeatherRetryRows.Waits[0];
    }

    foreach (var (cell, date, failure) in failed)
    {
      Keep(failures, (cell, date), new WeatherCellDayFailure(now + WeatherRetryRows.Wait(failure, 1)));
    }

    if (foundNoService)
    {
      NoServiceUntil = now + WeatherRetryRows.Waits[0];
    }
  }

  /// <summary>Keeps the failure of a cell day that waits longer: the one known or the one found.</summary>
  public static void Keep(Dictionary<(WeatherCell Cell, DateOnly Date), WeatherCellDayFailure> failures, (WeatherCell Cell, DateOnly Date) key, WeatherCellDayFailure failure)
  {
    ArgumentNullException.ThrowIfNull(failures);
    if (!failures.TryGetValue(key, out var known) || known.Due < failure.Due)
    {
      failures[key] = failure;
    }
  }
}
