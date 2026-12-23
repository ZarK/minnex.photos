using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

/// <summary>
/// The trips and place names over an imported library (MINNEX_STORIES_LIBRARY_DB, a copy made for the measurement), as
/// the changes of the owner run them: a pass over the whole library, and passes seeded as the engine seeds them after
/// naming the faces of one photo or of 300 faces, merging two people, adding a home of someone else or of the user, and
/// a pass by newer rules; and the place names of every photo, and of the photos the library's latest changes of place
/// records reach, with the geodata the engine reads (MINNEX_GEODATA_ROOT, MINNEX_GEODATA_INDEX_ROOT). The first pass of
/// the trips over the whole library is committed, as the first pass of an engine that runs this build; the writes of
/// every other pass are rolled back, so each starts from the same library. Last, photos leave the library for good: an
/// import is undone and two photos are merged as copies, each with its trips pass, and a pass over the whole library
/// tells what it would still change. It prints counts and timings only.
/// </summary>
internal static class StoryLibraryMeasurement
{
  private const string JobId = "job_stories_measure";

  public static void Run(string databasePath)
  {
    ApplySchema(databasePath);
    LibraryTestRecords.EnsureJob(databasePath, JobId, StoryStageContracts.FindTripsStageId.Value, StoryStageContracts.SummarizeDaysStageId.Value, PipelineReferenceStages.NamePlacesStageId.Value);
    var facts = new LibraryStoryFacts();
    var ids = Rows(databasePath, "SELECT id FROM minnex_items WHERE state = 'active' ORDER BY ordinal;");
    Console.WriteLine(Invariant($"Library: {ids.Count} minnex items, {Scalar(databasePath, "SELECT COUNT(*) FROM trips;")} trips holding {Scalar(databasePath, "SELECT COUNT(*) FROM trip_items;")} items."));

    var everyTrip = Params(new JsonObject { ["wholeLibrary"] = true, ["engine"] = true });
    var items = Params(new JsonObject { ["wholeLibrary"] = false });
    var library = Params(new JsonObject { ["wholeLibrary"] = true, ["changeSetIds"] = new JsonArray("change_measure") }, marker: true);
    var before = Rows(databasePath, "SELECT id || '|' || title || '|' || first_day || '|' || last_day || '|' || item_count FROM trips ORDER BY id;");
    Time(databasePath, new FindTripsStageExecutor(facts), "find_trips over the whole library, committed", ids.Take(1).ToArray(), everyTrip, commit: true);
    var after = Rows(databasePath, "SELECT id || '|' || title || '|' || first_day || '|' || last_day || '|' || item_count FROM trips ORDER BY id;");
    Console.WriteLine(Invariant($"  trips changed by it: {before.Except(after).Count()} went, {after.Except(before).Count()} came."));
    Time(databasePath, new FindTripsStageExecutor(facts), "find_trips over the whole library", ids.Take(1).ToArray(), everyTrip);

    var random = new Random(20261004);
    string[] Pick(IReadOnlyList<string> from, int count) => from.OrderBy(_ => random.Next()).Take(count).ToArray();
    var faced = Rows(databasePath, "SELECT DISTINCT minnex_item_id FROM faces WHERE state = 'current' ORDER BY minnex_item_id;");
    var faces = Rows(databasePath, "SELECT minnex_item_id FROM faces WHERE state = 'current' ORDER BY id;");
    var people = Rows(databasePath, """
        SELECT person_id FROM item_people JOIN persons AS p ON p.id = person_id WHERE p.state = 'active' AND p.merged_into_person_id IS NULL
        GROUP BY person_id ORDER BY COUNT(*) DESC, person_id;
        """);
    var merged = people.Count >= 2 ? Pick(people.Take(20).ToArray(), 2) : people.ToArray();
    var rules = Rows(databasePath, """
        SELECT DISTINCT id FROM (
            SELECT ip.minnex_item_id AS id FROM item_people AS ip JOIN minnex_items AS m ON m.id = ip.minnex_item_id AND m.state = 'active'
            UNION ALL SELECT l.minnex_item_id FROM activity_links AS l JOIN minnex_items AS m ON m.id = l.minnex_item_id AND m.state = 'active'
            UNION ALL SELECT (SELECT minnex_item_id FROM trip_items WHERE trip_id = t.id LIMIT 1) FROM trips AS t)
        WHERE id IS NOT NULL ORDER BY 1;
        """);
    foreach (var (name, seeds) in new (string, IReadOnlyList<string>)[]
    {
      ("naming the faces of 1 photo", Pick(faced, 1)),
      ("naming 300 faces", faces.OrderBy(_ => random.Next()).Take(300).Distinct(StringComparer.Ordinal).ToArray()),
      ("merging two people", PeoplePhotos(databasePath, merged)),
      ("1 photo of a trip", Pick(Rows(databasePath, "SELECT minnex_item_id FROM trip_items ORDER BY minnex_item_id;"), 1)),
      ("271 photos", Pick(ids, 271)),
    })
    {
      Time(databasePath, new FindTripsStageExecutor(facts), Invariant($"find_trips after {name} ({seeds.Count} photos)"), seeds, items);
    }

    for (var start = 0; start < rules.Count; start += FindTripsStageExecutor.ItemsPerPass)
    {
      Time(databasePath, new FindTripsStageExecutor(facts), Invariant($"find_trips by newer rules, pass {(start / FindTripsStageExecutor.ItemsPerPass) + 1} of {rules.Count} photos"), rules.Skip(start).Take(FindTripsStageExecutor.ItemsPerPass).ToArray(), items);
    }

    // A home of someone else, then a home of the user's own over the years no home record covers, each added and taken out again.
    var me = JsonSerializer.Deserialize<string>(Text(databasePath, "SELECT value FROM library_settings WHERE key = 'people.me';") ?? "null");
    var other = Text(databasePath, "SELECT s.person_id FROM home_stays AS s INNER JOIN homes AS h ON h.id = s.home_id WHERE s.state = 'active' AND h.state = 'active' AND s.person_id IS NOT $me AND h.latitude IS NOT NULL LIMIT 1;", ("$me", me));
    foreach (var (name, person, from, to) in new (string, string?, string?, string?)[] { ("a home of someone else", other, null, null), ("a home of the user's own", me, "2003-01", "2004-12") })
    {
      if (person is null)
      {
        continue;
      }

      Execute(databasePath, """
          INSERT INTO homes (id, kind, latitude, longitude, radius_m, state, created_at, updated_at)
          SELECT 'home_measure', 'home', h.latitude + 0.001, h.longitude + 0.001, 80, 'active', '2026-10-04', '2026-10-04'
          FROM home_stays AS s INNER JOIN homes AS h ON h.id = s.home_id
          WHERE s.person_id = $person AND s.state = 'active' AND h.state = 'active' AND h.latitude IS NOT NULL LIMIT 1;
          INSERT INTO home_stays (id, home_id, person_id, from_month, to_month, state, created_at, updated_at)
          VALUES ('home_stay_measure', 'home_measure', $person, $from, $to, 'active', '2026-10-04', '2026-10-04');
          """, ("$person", person), ("$from", from), ("$to", to));
      Time(databasePath, new FindTripsStageExecutor(facts), Invariant($"find_trips after adding {name}"), ids.Take(1).ToArray(), library);
      Execute(databasePath, "DELETE FROM home_stays WHERE id = 'home_stay_measure'; DELETE FROM homes WHERE id = 'home_measure';");
    }

    Time(databasePath, new SummarizeDaysStageExecutor(facts), "summarize_days over the whole library", ids.Take(1).ToArray(), everyTrip);
    PlaceNames(databasePath, ids);
    PhotosLeave(databasePath, facts, items, everyTrip);

    // The measurement's job ends, so an engine started on the copy never takes it up.
    Execute(databasePath, "UPDATE job_subtasks SET state = 'completed' WHERE job_id = $id;", ("$id", JobId));
    Execute(databasePath, "UPDATE jobs SET state = 'completed' WHERE id = $id;", ("$id", JobId));
  }

  /// <summary>
  /// Photos leaving the library, committed: the smallest import of at least 20 photos with photos in trips undone, then
  /// two located photos of one trip day merged as copies of one photo. Each is followed by the trips pass the engine runs
  /// for it, committed, and by how many rows of the trips a pass over the whole library would still change.
  /// </summary>
  private static void PhotosLeave(string databasePath, IStoryItemFacts facts, JsonElement items, JsonElement everyTrip)
  {
    var import = Text(databasePath, """
        SELECT d.job_id FROM discovered_files AS d JOIN file_copies AS c ON c.id = d.file_copy_id
        WHERE d.outcome = 'new'
        GROUP BY d.job_id
        HAVING COUNT(DISTINCT c.minnex_item_id) >= 20 AND MAX(EXISTS (SELECT 1 FROM trip_items AS t WHERE t.minnex_item_id = c.minnex_item_id)) = 1
        ORDER BY COUNT(DISTINCT c.minnex_item_id), d.job_id LIMIT 1;
        """);
    if (import is not null)
    {
      var clock = Stopwatch.StartNew();
      var undone = ImportUndo.Undo(databasePath, import, () => DateTimeOffset.Parse("2026-10-04T12:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture), new EngineDerivationRequests(databasePath))!.Value;
      Console.WriteLine(Invariant($"Undoing an import of {undone.Removed.Count} photos and {undone.Plan.Workouts?.Count ?? 0} workouts: {clock.Elapsed.TotalSeconds:F2} s; {undone.RemainingNeighbours.Count} photos left on their days, {undone.Relink.Count} photos to link again or of trips on the workouts' days; {Scalar(databasePath, "SELECT COUNT(*) FROM trip_gone_items;")} photos with a point or a trip noted as gone."));

      // The trips passes of the two jobs the undo asks for: the photos left on the days of those it took out, then the
      // photos whose workouts went (without linking them to the workouts left, which their job does first).
      var tracksUndone = undone.Plan.Workouts is { Undone: true } || undone.Plan.Locations is { Undone: true };
      foreach (var (name, photos) in new[] { ("the photos left on their days", undone.RemainingNeighbours), ("the photos of the workouts that went", undone.Relink) }.Take(tracksUndone ? 2 : 1))
      {
        if (photos.Count == 0)
        {
          Time(databasePath, new FindTripsStageExecutor(facts), Invariant($"find_trips after the undo, every trip for {name}"), Rows(databasePath, "SELECT id FROM minnex_items WHERE state = 'active' LIMIT 1;"), everyTrip, commit: true);
        }

        for (var start = 0; start < photos.Count; start += FindTripsStageExecutor.ItemsPerPass)
        {
          var seeds = photos.Skip(start).Take(FindTripsStageExecutor.ItemsPerPass).ToArray();
          Time(databasePath, new FindTripsStageExecutor(facts), Invariant($"find_trips after the undo over {name} ({seeds.Length} photos)"), seeds, items, commit: true);
        }
      }

      Differences(databasePath, "after the undo");
    }

    var pair = Rows(databasePath, """
        SELECT p.minnex_item_id FROM trip_points AS p JOIN trip_items AS t ON t.minnex_item_id = p.minnex_item_id
        WHERE p.day = (SELECT q.day FROM trip_points AS q JOIN trip_items AS u ON u.minnex_item_id = q.minnex_item_id GROUP BY q.day HAVING COUNT(*) >= 2 ORDER BY q.day DESC LIMIT 1)
        ORDER BY p.minnex_item_id LIMIT 2;
        """);
    if (pair.Count == 2 && new MinnexItemService(databasePath).Merge(pair[0], pair[1], "copy_detection") is { } survivor)
    {
      Console.WriteLine(Invariant($"Merging two photos of a trip day as copies: {Scalar(databasePath, "SELECT COUNT(*) FROM trip_gone_items;")} photo noted as gone."));
      Time(databasePath, new FindTripsStageExecutor(facts), "find_trips after merging the copies (1 photo)", new[] { survivor }, items, commit: true);
      Differences(databasePath, "after merging the copies");
    }
  }

  /// <summary>The place names of every photo, as a change of place records made them before, and of the photos each of the latest such changes reaches.</summary>
  private static void PlaceNames(string databasePath, IReadOnlyList<string> ids)
  {
    var geodata = new GeodataService(GeodataOptions.Of(() => TestGeodata.AllIn(Environment.GetEnvironmentVariable(GeodataRealDataTests.RootEnvironmentName)!)));
    var stage = new NamePlacesStageExecutor(databasePath, geodata);
    TimeLanes(databasePath, stage, "name_places over every photo", ids);
    var changes = Rows(databasePath, """
        SELECT s.id FROM intent_change_sets AS s
        WHERE EXISTS (SELECT 1 FROM intent_changes AS c WHERE c.change_set_id = s.id AND c.target_kind IN ('home', 'user_place', 'workplace', 'workplace_site', 'workplace_stint'))
        ORDER BY s.rowid DESC LIMIT 6;
        """);
    foreach (var changeSetId in changes)
    {
      var command = Text(databasePath, "SELECT command FROM intent_change_sets WHERE id = $id;", ("$id", changeSetId));
      var clock = Stopwatch.StartNew();
      PlaceChangeScope.Scope? scope;
      using (var connection = PipelineSqlite.OpenRead(databasePath))
      {
        scope = PlaceChangeScope.Of(connection, changeSetId);
      }

      var reach = clock.Elapsed.TotalSeconds;
      if (scope is null)
      {
        continue;
      }

      Console.WriteLine(Invariant($"{command}: {scope.MinnexItemIds.Count} photos within reach, found in {reach:F3} s; the user's own home: {scope.UserHomes}; names photos: {scope.NamesPlaces}."));
      if (scope.MinnexItemIds.Count > 0)
      {
        TimeLanes(databasePath, stage, Invariant($"name_places after {command}"), scope.MinnexItemIds);
      }
    }
  }

  /// <summary>
  /// Runs a stage over minnex items in batches of its lane profile on as many lanes as the profile gives, as the engine's
  /// lanes do, then each batch's commit in turn, as the engine writer does, rolled back; prints how long each part took.
  /// </summary>
  private static void TimeLanes(string databasePath, IBatchStageExecutor stage, string name, IReadOnlyList<string> minnexItemIds)
  {
    var batches = minnexItemIds.Select((id, index) => new PipelineWorkItem($"measure_{index}_{id}", index, null, null, id)).Chunk(stage.LaneProfile.BatchSize).ToArray();
    var commits = new StageBatchCommit[batches.Length];
    var next = -1;
    var clock = Stopwatch.StartNew();
    Parallel.For(0, Math.Max(1, stage.LaneProfile.MaxLanes), lane =>
    {
      var context = new StageLaneContext(databasePath, JobId, LibraryTestRecords.SubtaskId(JobId, stage.StageId.Value), stage.StageId, PipelineExecutionClass.StreamingItemWorker, JsonSerializer.SerializeToElement(new { }), LaneIndex: lane, ReportIoSample: (_, _) => { });
      using var open = stage.OpenLane(context);
      for (var batch = Interlocked.Increment(ref next); batch < batches.Length; batch = Interlocked.Increment(ref next))
      {
        commits[batch] = open.ExecuteBatch(batches[batch], CancellationToken.None);
      }
    });
    var passSeconds = clock.Elapsed.TotalSeconds;
    clock.Restart();
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var results = commits.Sum(write => write(command).Count);
    transaction.Rollback();
    Console.WriteLine(Invariant($"{name}: {minnexItemIds.Count} photos on {stage.LaneProfile.MaxLanes} lanes in {passSeconds:F2} s, commits {clock.Elapsed.TotalSeconds:F2} s, {results} results."));
  }

  /// <summary>
  /// Whether the trips an engine left in the library are those a pass over the whole library finds: the pass runs and
  /// its writes are rolled back, and it prints how many rows of the trips it would change.
  /// </summary>
  public static void Check(string databasePath)
  {
    ApplySchema(databasePath);
    LibraryTestRecords.EnsureJob(databasePath, JobId, StoryStageContracts.FindTripsStageId.Value);
    Differences(databasePath, "now");
    Execute(databasePath, "UPDATE job_subtasks SET state = 'completed' WHERE job_id = $id;", ("$id", JobId));
    Execute(databasePath, "UPDATE jobs SET state = 'completed' WHERE id = $id;", ("$id", JobId));
  }

  /// <summary>
  /// Runs a pass over the whole library and rolls its writes back; prints how many trips, memberships, points, rows of
  /// what the trips were found with and photos noted as gone it would add or take out.
  /// </summary>
  private static void Differences(string databasePath, string when)
  {
    const string RowsSql = """
        SELECT 'trip ' || id || '|' || title || '|' || first_day || '|' || last_day || '|' || days || '|' || photo_days || '|' || home_latitude || '|' || home_longitude
               || '|' || home_from_record || '|' || hex(path) || '|' || path_m || '|' || farthest_m || '|' || farthest_latitude || '|' || farthest_longitude
               || '|' || countries || '|' || places || '|' || people || '|' || COALESCE(temperature_min, '-') || '|' || COALESCE(temperature_max, '-')
               || '|' || workout_ids || '|' || COALESCE(event_id, '-') || '|' || item_count FROM trips
        UNION ALL SELECT 'member ' || minnex_item_id || '>' || trip_id FROM trip_items
        UNION ALL SELECT 'point ' || minnex_item_id || '|' || cell_latitude || '|' || cell_longitude || '|' || day || '|' || latitude || '|' || longitude || '|' || COALESCE(ticks, '-') FROM trip_points
        UNION ALL SELECT 'state ' || COALESCE(me_person_id, '-') || '|' || COALESCE(home_country, '-') || '|' || homes || '|' || COALESCE(fallback_latitude, '-') || '|' || COALESCE(fallback_longitude, '-') FROM trip_sweep_state
        UNION ALL SELECT 'gone ' || minnex_item_id FROM trip_gone_items;
        """;
    var before = Rows(databasePath, RowsSql).ToHashSet(StringComparer.Ordinal);
    var stage = new FindTripsStageExecutor(new LibraryStoryFacts());
    var context = new StageLaneContext(databasePath, JobId, LibraryTestRecords.SubtaskId(JobId, stage.StageId.Value), stage.StageId, PipelineExecutionClass.StreamingItemWorker, Params(new JsonObject { ["wholeLibrary"] = true, ["engine"] = true }), LaneIndex: 0, ReportIoSample: (_, _) => { });
    using var lane = stage.OpenLane(context);
    var write = lane.ExecuteBatch(new[] { new PipelineWorkItem("check", 0, null, null, Rows(databasePath, "SELECT id FROM minnex_items WHERE state = 'active' LIMIT 1;")[0]) }, CancellationToken.None);
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var written = write(command);
    command.Parameters.Clear();
    command.CommandText = RowsSql;
    var after = new HashSet<string>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        after.Add(reader.GetString(0));
      }
    }

    transaction.Rollback();
    GiveTurnBack(written);
    var changed = before.Except(after).Concat(after.Except(before)).ToArray();
    int Count(string kind) => changed.Count(row => row.StartsWith(kind, StringComparison.Ordinal));
    Console.WriteLine(Invariant($"A pass over the whole library {when} finds {after.Count(row => row.StartsWith("trip ", StringComparison.Ordinal))} trips; it would add or take out {Count("trip ")} trip rows, {Count("member ")} memberships, {Count("point ")} points, {Count("state ")} rows of what the trips were found with and {Count("gone ")} photos noted as gone."));
  }

  /// <summary>The tables and indexes of this build, as the engine adds them when it starts.</summary>
  private static void ApplySchema(string databasePath)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction();
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    LibrarySchema.Apply(command);
    transaction.Commit();
  }

  /// <summary>The photos what follows a change about people runs for: the photos they are in, the members of the trips that list them, and the photos of the days of their dates.</summary>
  private static IReadOnlyList<string> PeoplePhotos(string databasePath, IReadOnlyList<string> personIds)
  {
    var people = JsonSerializer.Serialize(personIds);
    var monthDays = Rows(databasePath, """
        SELECT substr(born, 5) FROM persons WHERE id IN (SELECT value FROM json_each($people)) AND length(born) = 10
        UNION SELECT substr(died, 5) FROM persons WHERE id IN (SELECT value FROM json_each($people)) AND length(died) = 10
        UNION SELECT substr(date, 5) FROM person_dates WHERE person_id IN (SELECT value FROM json_each($people)) OR with_person_id IN (SELECT value FROM json_each($people));
        """, ("$people", people));
    var days = Enumerable.Range(1990, 40).SelectMany(year => monthDays.Select(monthDay => year.ToString("D4", CultureInfo.InvariantCulture) + monthDay)).ToArray();
    return Rows(databasePath, """
        SELECT minnex_item_id FROM item_people WHERE person_id IN (SELECT value FROM json_each($people))
        UNION
        SELECT t.minnex_item_id FROM trips AS trip JOIN trip_items AS t ON t.trip_id = trip.id
        WHERE EXISTS (SELECT 1 FROM json_each(trip.people) AS p WHERE p.value IN (SELECT value FROM json_each($people)))
        UNION
        SELECT minnex_item_id FROM item_days WHERE date IN (SELECT value FROM json_each($days));
        """, ("$people", people), ("$days", JsonSerializer.Serialize(days)));
  }

  private static JsonElement Params(JsonObject derivations, bool marker = false) => JsonSerializer.SerializeToElement(new JsonObject
  {
    [IntentDerivationDispatcher.JobParameter] = derivations,
    [IntentDerivationDispatcher.WorkParameter] = new JsonObject { ["workId"] = "work_measure", ["wholeLibrary"] = derivations["wholeLibrary"]!.DeepClone(), ["marker"] = marker },
  });

  /// <summary>Runs one pass of a stage and its commit, rolled back unless <paramref name="commit"/>; prints how long each took.</summary>
  private static void Time(string databasePath, IBatchStageExecutor stage, string name, IReadOnlyList<string> minnexItemIds, JsonElement jobParams, bool commit = false)
  {
    var items = minnexItemIds.Select((id, index) => new PipelineWorkItem($"measure_{index}_{id}", index, null, null, id)).ToArray();
    var context = new StageLaneContext(databasePath, JobId, LibraryTestRecords.SubtaskId(JobId, stage.StageId.Value), stage.StageId, PipelineExecutionClass.StreamingItemWorker, jobParams, LaneIndex: 0, ReportIoSample: (_, _) => { });
    var clock = Stopwatch.StartNew();
    using var lane = stage.OpenLane(context);
    var write = lane.ExecuteBatch(items, CancellationToken.None);
    var passSeconds = clock.Elapsed.TotalSeconds;
    clock.Restart();
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var transaction = connection.BeginTransaction(deferred: false);
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    var results = write(command);
    if (commit)
    {
      transaction.Commit();
    }
    else
    {
      transaction.Rollback();
    }

    GiveTurnBack(results);

    var commitSeconds = clock.Elapsed.TotalSeconds;
    var whole = stage is FindTripsStageExecutor finder ? (finder.LastPassReadTheWholeLibrary ? ", over the whole library" : ", by windows of days") : string.Empty;
    Console.WriteLine(Invariant($"{name}: pass {passSeconds:F2} s, commit {commitSeconds:F2} s, {results.Count} results{whole}."));
  }

  /// <summary>Gives the pass's turn back after its commit, written or rolled back, as the engine does once a commit is durable.</summary>
  private static void GiveTurnBack(IReadOnlyList<StageItemResult> results)
  {
    foreach (var result in results)
    {
      result.AfterCommit?.Invoke();
    }
  }

  private static IReadOnlyList<string> Rows(string databasePath, string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (parameter, value) in parameters)
    {
      command.Parameters.AddWithValue(parameter, value ?? DBNull.Value);
    }

    var rows = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
    }

    return rows;
  }

  private static string? Text(string databasePath, string sql, params (string Name, object? Value)[] parameters) => Rows(databasePath, sql, parameters).FirstOrDefault();

  private static long Scalar(string databasePath, string sql) => long.Parse(Rows(databasePath, sql)[0], CultureInfo.InvariantCulture);

  private static void Execute(string databasePath, string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (parameter, value) in parameters)
    {
      command.Parameters.AddWithValue(parameter, value ?? DBNull.Value);
    }

    command.ExecuteNonQuery();
  }

  private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
}
