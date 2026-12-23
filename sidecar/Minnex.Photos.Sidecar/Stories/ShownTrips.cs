using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// One trip as the library shows it: how many of its photos show and, when a photo of its days does not show, the trip
/// told from those that do; null when the stored row tells it.
/// </summary>
internal sealed record ShownTrip(int Items, Trip? Told)
{
  /// <summary>The title of a trip, the one owner of it: what its shown photos tell, the stored title when all of them show, its days when none do.</summary>
  public static string Title(ShownTrip? shown, string stored, DateOnly first, DateOnly last) =>
      shown is null ? Chapters.SpanText(first, last) : shown.Told?.Title ?? stored;
}

/// <summary>
/// The trips as the photos the library shows tell them. A stored trip holds what every photo of its days said, so that
/// finding trips never depends on what is hidden; a trip with a photo that does not show is told again from the
/// per-photo facts of the photos that do, by the rules that found it (<see cref="TripFinder.Retold"/>). Nothing is
/// written, so a change of what is hidden makes no trip again.
///
/// A read never does that work. One telling runs in the background for what changed, and a read waits a moment for it.
/// Otherwise a look at the photos kept out of sight, which costs what is hidden and not the library, answers: a trip
/// keeps what was told while the same photos are kept out of it, and is told by its days alone until then, never by the
/// stored row. When a telling answers after a read had a look, that is told as a library change.
/// </summary>
internal sealed class ShownTrips
{
  private readonly string databasePath;
  private readonly IStoryItemFacts? facts;
  private readonly object gate = new();
  private Answer? answer;
  private Answer? lastLook;
  private Task<Answer>? telling;
  private bool answeredByLook;
  private volatile IReadOnlyDictionary<string, Telling> told = new Dictionary<string, Telling>(StringComparer.Ordinal);
  private Dictionary<string, string?> titles = new(StringComparer.Ordinal);

  public ShownTrips(string databasePath, IStoryItemFacts? facts = null)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
    this.facts = facts;
  }

  /// <summary>The longest a read waits for the telling that runs.</summary>
  public TimeSpan TellingWait { get; init; } = TimeSpan.FromMilliseconds(250);

  /// <summary>Called when a telling answers after some read had a look, so what showed the look reads the trips again.</summary>
  public Action? Told { get; init; }

  /// <summary>
  /// Called with a photo of each trip whose shown title changed, so that the filters and suggestions, which hold the
  /// titles, read them again.
  /// </summary>
  public Action<IReadOnlyList<string>>? Retitled { get; init; }

  /// <summary>The telling running now, if any.</summary>
  internal Task? Running
  {
    get
    {
      lock (gate)
      {
        return telling;
      }
    }
  }

  /// <summary>What a trip's telling was made from, and the trip told.</summary>
  private sealed record Telling(string Stamp, string KeptOut, int Shown, Trip Trip);

  private sealed record Answer(string Key, IReadOnlyDictionary<string, ShownTrip> Trips, bool Unknown = false);

  private sealed record TripRow(string Id, DateOnly FirstDay, DateOnly LastDay, GeoPoint Home, bool HomeFromRecord, string Stamp);

  /// <summary>Every trip, how many photos it holds and how many of those are kept out of sight, and the photos of its days kept out of sight.</summary>
  private sealed record Sight(IReadOnlyList<TripRow> Trips, Dictionary<string, int> Held, Dictionary<string, int> HeldKeptOut, Dictionary<string, string> KeptOut);

  /// <summary>
  /// What the shown trips are made of: the trips and the last pass that looked at them, which photos can be seen
  /// (assessed, veiled, marked fine, in the library), the photos added, who is hidden and the photos they and the pets hidden are in. Other
  /// decisions of the user (a face confirmed, a name) do not change it.
  /// </summary>
  public static string Key(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT (SELECT COUNT(*) || '/' || COALESCE(MAX(updated_at), '') FROM trips)
            || '|' || COALESCE((SELECT version FROM story_sweep_versions WHERE stage_id = 'find_trips'), 0)
            || '|' || COALESCE((SELECT n FROM item_sight_stamp WHERE id = 1), 0)
            || '|' || CASE WHEN EXISTS (SELECT 1 FROM trips) THEN COALESCE((SELECT MAX(ordinal) FROM minnex_items), 0) ELSE 0 END
            || '|' || {ShownItems.HiddenPeopleStamp};
        """;
    return command.ExecuteScalar() as string ?? string.Empty;
  }

  /// <summary>The trips with a photo the library shows, by id; a trip whose photos are all veiled is left out.</summary>
  public IReadOnlyDictionary<string, ShownTrip> Read()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return Read(connection);
  }

  /// <inheritdoc cref="Read()"/>
  public IReadOnlyDictionary<string, ShownTrip> Read(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var key = Key(connection);
    Task<Answer> running;
    lock (gate)
    {
      if (answer?.Key == key)
      {
        return answer.Trips;
      }

      running = telling ??= Tell();
    }

    try
    {
      if (running.Wait(TellingWait) && running.Result.Key == key)
      {
        return running.Result.Trips;
      }
    }
    catch (AggregateException)
    {
      // The next read tries again; a look still answers.
    }

    return LookAndTell(connection, key, wantedBack: true).Trips;
  }

  /// <summary>
  /// The trips as <see cref="Read(SqliteConnection)"/> gives them, for a reader that must not wait: what was told while
  /// nothing changed, else a look. Told again only when the look does not know a trip.
  /// </summary>
  public IReadOnlyDictionary<string, ShownTrip> Now(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var key = Key(connection);
    lock (gate)
    {
      if (answer?.Key == key)
      {
        return answer.Trips;
      }
    }

    return LookAndTell(connection, key, wantedBack: false).Trips;
  }

  /// <summary>
  /// The title of one trip, reading no more than the trip's own days: for a photo view, which is opened all through an
  /// import. Null for an unknown trip.
  /// </summary>
  public string? Title(SqliteConnection connection, string tripId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    string stored;
    string first;
    string last;
    string stamp;
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT title, first_day, last_day, updated_at, COALESCE((SELECT pass FROM trip_examined WHERE trip_id = trips.id), 0) FROM trips WHERE id = $id;";
      command.Parameters.AddWithValue("$id", tripId);
      using var reader = command.ExecuteReader();
      if (!reader.Read())
      {
        return null;
      }

      stored = reader.GetString(0);
      first = reader.GetString(1);
      last = reader.GetString(2);
      stamp = Stamp(reader.GetString(3), reader.GetInt64(4));
    }

    var firstDay = StoryTimes.ParseDay(first);
    var lastDay = StoryTimes.ParseDay(last);
    var key = Key(connection);
    lock (gate)
    {
      if (answer?.Key == key)
      {
        return ShownTrip.Title(answer.Trips.GetValueOrDefault(tripId), stored, firstDay, lastDay);
      }
    }

    var keptOut = KeptOutOf(connection, tripId, first, last);
    if (keptOut.Length == 0)
    {
      return stored;
    }

    if (told.TryGetValue(tripId, out var known) && known.Stamp == stamp && known.KeptOut == keptOut)
    {
      return known.Trip.Title;
    }

    lock (gate)
    {
      telling ??= Tell();
    }

    return Chapters.SpanText(firstDay, lastDay);
  }

  /// <summary>
  /// Follows what the library shows without being read: the titles of the filters and suggestions, after a change of
  /// what is hidden. It looks, and asks for the titles that changed.
  /// </summary>
  public void Follow()
  {
    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      Now(connection);
    }
    catch (SqliteException ex)
    {
      Console.Error.WriteLine($"The trips could not be followed: {ex.Message}");
    }
  }

  private static string Stamp(string updatedAt, long pass) => $"{updatedAt}|{pass}";

  private Answer LookAndTell(SqliteConnection connection, string key, bool wantedBack)
  {
    var look = Look(connection, key, wantedBack);
    if (look.Unknown)
    {
      lock (gate)
      {
        telling ??= Tell();
      }
    }

    return look;
  }

  /// <summary>
  /// The answer of a look: a trip with no photo kept out of its days is the stored row; one with the same photos kept
  /// out as when it was told is what was told; any other is told by its days alone.
  /// </summary>
  private Answer Look(SqliteConnection connection, string key, bool wantedBack)
  {
    lock (gate)
    {
      if (lastLook?.Key == key)
      {
        answeredByLook |= wantedBack;
        return lastLook;
      }
    }

    var sight = SightOf(connection);
    var known = told;
    var trips = new Dictionary<string, ShownTrip>(StringComparer.Ordinal);
    var unknown = false;
    foreach (var trip in sight.Trips)
    {
      var items = sight.Held.GetValueOrDefault(trip.Id) - sight.HeldKeptOut.GetValueOrDefault(trip.Id);
      if (items <= 0)
      {
        continue;
      }

      if (!sight.KeptOut.TryGetValue(trip.Id, out var keptOut))
      {
        trips[trip.Id] = new ShownTrip(items, null);
      }
      else if (known.TryGetValue(trip.Id, out var was) && was.Stamp == trip.Stamp && was.KeptOut == keptOut)
      {
        trips[trip.Id] = new ShownTrip(items, was.Trip);
      }
      else
      {
        unknown = true;
        trips[trip.Id] = new ShownTrip(items, ByItsDays(trip));
      }
    }

    var look = new Answer(key, trips, unknown);
    lock (gate)
    {
      lastLook = look;
      answeredByLook |= wantedBack;
    }

    AskForTitles(connection, trips);
    return look;
  }

  /// <summary>A trip nothing is known of yet: its days, and no place, country, person or temperature.</summary>
  private static Trip ByItsDays(TripRow trip) => TripFinder.Retold(
      trip.Id,
      trip.FirstDay,
      trip.LastDay,
      trip.Home,
      trip.HomeFromRecord,
      [],
      new TripContext([], null, null, _ => null, _ => null));

  /// <summary>Starts one telling. Called under the gate.</summary>
  private Task<Answer> Tell() => Task.Run(() =>
  {
    using var _ = PipelineSqlite.BeginBackgroundScope();
    try
    {
      using var connection = PipelineSqlite.OpenRead(databasePath);
      using var snapshot = PipelineSqlite.ReadSnapshot(connection);
      var key = Key(connection);
      var (trips, tellings) = Make(connection);
      var made = new Answer(key, trips);
      told = tellings;
      bool tell;
      lock (gate)
      {
        answer = made;
        tell = answeredByLook;
        answeredByLook = false;
      }

      AskForTitles(connection, trips);
      if (tell)
      {
        Told?.Invoke();
      }

      return made;
    }
    catch (Exception ex) when (ex is SqliteException or IOException)
    {
      Console.Error.WriteLine($"The trips could not be told: {ex.Message}");
      throw;
    }
    finally
    {
      lock (gate)
      {
        telling = null;
      }
    }
  });

  private (Dictionary<string, ShownTrip> Trips, Dictionary<string, Telling> Tellings) Make(SqliteConnection connection)
  {
    var sight = SightOf(connection);
    var counts = ShownCounts(connection);
    var known = told;
    var tellings = new Dictionary<string, Telling>(StringComparer.Ordinal);
    var unknown = new List<TripRow>();
    foreach (var trip in sight.Trips)
    {
      if (!counts.TryGetValue(trip.Id, out var shown))
      {
        continue;
      }

      var keptOut = sight.KeptOut.GetValueOrDefault(trip.Id);
      if (keptOut is null && shown == sight.Held.GetValueOrDefault(trip.Id))
      {
        continue;
      }

      if (known.TryGetValue(trip.Id, out var was) && was.Stamp == trip.Stamp && was.KeptOut == (keptOut ?? string.Empty) && was.Shown == shown)
      {
        tellings[trip.Id] = was;
      }
      else
      {
        unknown.Add(trip);
      }
    }

    foreach (var trip in TellAll(connection, unknown))
    {
      var row = unknown.First(candidate => candidate.Id == trip.Id);
      tellings[trip.Id] = new Telling(row.Stamp, sight.KeptOut.GetValueOrDefault(trip.Id) ?? string.Empty, counts[trip.Id], trip);
    }

    var trips = counts.ToDictionary(trip => trip.Key, trip => new ShownTrip(trip.Value, tellings.GetValueOrDefault(trip.Key)?.Trip), StringComparer.Ordinal);
    return (trips, tellings);
  }

  /// <summary>Asks for the titles of the trips whose shown title is not the one asked for last.</summary>
  private void AskForTitles(SqliteConnection connection, IReadOnlyDictionary<string, ShownTrip> trips)
  {
    if (Retitled is null)
    {
      return;
    }

    var now = trips.ToDictionary(trip => trip.Key, trip => trip.Value.Told?.Title, StringComparer.Ordinal);
    List<string> changed;
    lock (gate)
    {
      changed = now.Where(trip => !titles.TryGetValue(trip.Key, out var title) || title != trip.Value)
          .Select(trip => trip.Key)
          .Concat(titles.Keys.Where(id => !now.ContainsKey(id)))
          .ToList();
      titles = now;
    }

    if (changed.Count == 0)
    {
      return;
    }

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT (SELECT minnex_item_id FROM trip_items WHERE trip_id = wanted.value LIMIT 1) FROM json_each($trips) AS wanted;";
    command.Parameters.AddWithValue("$trips", JsonSerializer.Serialize(changed));
    var items = new List<string>(changed.Count);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (!reader.IsDBNull(0))
      {
        items.Add(reader.GetString(0));
      }
    }

    if (items.Count > 0)
    {
      Retitled(items);
    }
  }

  /// <summary>How many photos of each trip the library shows; a trip with none is left out.</summary>
  private static Dictionary<string, int> ShownCounts(SqliteConnection connection)
  {
    var (joins, condition) = ShownItems.Joined("t.minnex_item_id");
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        WITH kept_out(id) AS MATERIALIZED ({ShownItems.KeptOutSet})
        SELECT t.trip_id, COUNT(*)
        FROM trip_items t {joins}
        WHERE {condition}
        GROUP BY t.trip_id;
        """;
    var counts = new Dictionary<string, int>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      counts[reader.GetString(0)] = reader.GetInt32(1);
    }

    return counts;
  }

  /// <summary>
  /// The look at what is kept out of sight, read from that set: a trip was found from every dated photo of its days,
  /// the ones a later trip took on a shared day too, so a photo on its days counts as well as one it holds.
  /// </summary>
  private static Sight SightOf(SqliteConnection connection)
  {
    var trips = new List<TripRow>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT trip.id, trip.first_day, trip.last_day, trip.home_latitude, trip.home_longitude, trip.home_from_record, trip.updated_at, COALESCE(examined.pass, 0)
          FROM trips AS trip LEFT JOIN trip_examined AS examined ON examined.trip_id = trip.id;
          """;
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        trips.Add(new TripRow(
            reader.GetString(0),
            StoryTimes.ParseDay(reader.GetString(1)),
            StoryTimes.ParseDay(reader.GetString(2)),
            new GeoPoint(reader.GetDouble(3), reader.GetDouble(4)),
            reader.GetInt64(5) == 1,
            Stamp(reader.GetString(6), reader.GetInt64(7))));
      }
    }

    if (trips.Count == 0)
    {
      return new Sight(
          trips,
          new Dictionary<string, int>(StringComparer.Ordinal),
          new Dictionary<string, int>(StringComparer.Ordinal),
          new Dictionary<string, string>(StringComparer.Ordinal));
    }

    var held = new Dictionary<string, int>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT trip_id, COUNT(*) FROM trip_items GROUP BY trip_id;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        held[reader.GetString(0)] = reader.GetInt32(1);
      }
    }

    var heldKeptOut = new Dictionary<string, int>(StringComparer.Ordinal);
    var keptOut = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
    var byDay = new List<(string Day, string Id)>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = $"""
          SELECT kept.minnex_item_id, t.trip_id, d.date FROM ({ShownItems.KeptOutSet}) AS kept
          LEFT JOIN trip_items t ON t.minnex_item_id = kept.minnex_item_id
          LEFT JOIN item_days d ON d.minnex_item_id = kept.minnex_item_id AND d.rough = 0;
          """;
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var id = reader.GetString(0);
        if (!reader.IsDBNull(1))
        {
          var trip = reader.GetString(1);
          heldKeptOut[trip] = heldKeptOut.GetValueOrDefault(trip) + 1;
          if (!keptOut.TryGetValue(trip, out var list))
          {
            list = new SortedSet<string>(StringComparer.Ordinal);
            keptOut[trip] = list;
          }

          list.Add(id);
        }

        if (!reader.IsDBNull(2))
        {
          byDay.Add((reader.GetString(2), id));
        }
      }
    }

    byDay.Sort((a, b) => string.CompareOrdinal(a.Day, b.Day));
    foreach (var trip in trips)
    {
      for (var at = FirstOn(byDay, StoryTimes.Day(trip.FirstDay)); at < byDay.Count && string.CompareOrdinal(byDay[at].Day, StoryTimes.Day(trip.LastDay)) <= 0; at++)
      {
        if (!keptOut.TryGetValue(trip.Id, out var list))
        {
          list = new SortedSet<string>(StringComparer.Ordinal);
          keptOut[trip.Id] = list;
        }

        list.Add(byDay[at].Id);
      }
    }

    return new Sight(trips, held, heldKeptOut, keptOut.ToDictionary(trip => trip.Key, trip => string.Join(',', trip.Value), StringComparer.Ordinal));
  }

  private static int FirstOn(List<(string Day, string Id)> byDay, string day)
  {
    var low = 0;
    var high = byDay.Count;
    while (low < high)
    {
      var middle = (low + high) >> 1;
      if (string.CompareOrdinal(byDay[middle].Day, day) < 0)
      {
        low = middle + 1;
      }
      else
      {
        high = middle;
      }
    }

    return low;
  }

  /// <summary>The photos of one trip's days, or that it holds, kept out of sight, as the look writes them.</summary>
  private static string KeptOutOf(SqliteConnection connection, string tripId, string firstDay, string lastDay)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT d.minnex_item_id AS id FROM item_days d
        WHERE d.date >= $first AND d.date <= $last AND d.rough = 0 AND {ShownItems.KeptOut("d.minnex_item_id")}
        UNION
        SELECT t.minnex_item_id AS id FROM trip_items t
        WHERE t.trip_id = $trip AND {ShownItems.KeptOut("t.minnex_item_id")}
        ORDER BY id COLLATE BINARY;
        """;
    command.Parameters.AddWithValue("$first", firstDay);
    command.Parameters.AddWithValue("$last", lastDay);
    command.Parameters.AddWithValue("$trip", tripId);
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return string.Join(',', ids);
  }

  /// <summary>These trips told from the photos of their days, and those they hold, that the library shows.</summary>
  private List<Trip> TellAll(SqliteConnection connection, IReadOnlyList<TripRow> trips)
  {
    var result = new List<Trip>(trips.Count);
    if (trips.Count == 0)
    {
      return result;
    }

    var tripsOf = ShownMembers(connection, trips);
    var ids = tripsOf.Keys.ToArray();
    var items = StoryItems.Load(connection, ids, CancellationToken.None, wholeOnly: true, timeSource: false)
        .Where(item => item.Time.HasDay)
        .OrderBy(item => item.Time.Day!.Value)
        .ThenBy(item => item.Ordinal)
        .ToArray();
    var temperatures = StoryWeatherRows.CaptionWeather(connection, ids)
        .Where(entry => entry.Value.Temperature is not null)
        .ToDictionary(entry => entry.Key, entry => entry.Value.Temperature!.Value, StringComparer.Ordinal);
    var tripItems = FindTripsStageExecutor.TripItemsOf(connection, facts, items, FindTripsStageExecutor.RoutePositions(connection, ids), temperatures, CancellationToken.None);
    var context = FindTripsStageExecutor.TripContextOf(connection, facts, StoryLibraryContext.Load(connection), [], []);
    var shown = new Dictionary<string, List<TripItem>>(StringComparer.Ordinal);
    for (var index = 0; index < items.Length; index++)
    {
      foreach (var trip in tripsOf[items[index].Id])
      {
        if (!shown.TryGetValue(trip, out var members))
        {
          members = new List<TripItem>();
          shown[trip] = members;
        }

        members.Add(tripItems[index]);
      }
    }

    foreach (var trip in trips)
    {
      result.Add(TripFinder.Retold(trip.Id, trip.FirstDay, trip.LastDay, trip.Home, trip.HomeFromRecord, shown.GetValueOrDefault(trip.Id) ?? [], context));
    }

    return result;
  }

  /// <summary>
  /// The photos the library shows that tell these trips, with their trips: every photo on a trip's days, and those it
  /// holds. A day two trips share tells both.
  /// </summary>
  private static Dictionary<string, HashSet<string>> ShownMembers(SqliteConnection connection, IReadOnlyList<TripRow> trips)
  {
    var (dayJoins, dayCondition) = ShownItems.Joined("d.minnex_item_id");
    var (heldJoins, heldCondition) = ShownItems.Joined("t.minnex_item_id");
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        WITH kept_out(id) AS MATERIALIZED ({ShownItems.KeptOutSet})
        SELECT d.minnex_item_id, wanted.id FROM trips AS wanted
        JOIN item_days d ON d.date >= wanted.first_day AND d.date <= wanted.last_day AND d.rough = 0 {dayJoins}
        WHERE wanted.id IN (SELECT value FROM json_each($trips)) AND {dayCondition}
        UNION
        SELECT t.minnex_item_id, t.trip_id FROM trip_items t {heldJoins}
        WHERE t.trip_id IN (SELECT value FROM json_each($trips)) AND {heldCondition};
        """;
    command.Parameters.AddWithValue("$trips", JsonSerializer.Serialize(trips.Select(trip => trip.Id)));
    var members = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var id = reader.GetString(0);
      if (!members.TryGetValue(id, out var tripIds))
      {
        tripIds = new HashSet<string>(StringComparer.Ordinal);
        members[id] = tripIds;
      }

      tripIds.Add(reader.GetString(1));
    }

    return members;
  }
}
