using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;

/// <summary>
/// The day captions and trips over an imported library (MINNEX_STORIES_LIBRARY_DB, a copy made for the measurement), as
/// the jobs the engine makes for the owner's changes run them: a family link added, a home of the user's own added, a
/// birth date set, the faces of one photo and 300 faces named, two people merged, and a pass by newer rules over the
/// whole library. Each change is made, its passes run, their writes are rolled back and the change is taken out again,
/// so each starts from the same library. The first passes over the whole library are committed, as the first passes of
/// an engine that runs this build. It prints counts and timings only.
/// </summary>
internal static class DayLibraryMeasurement
{
  private const string JobId = "job_days_measure";

  public static void Run(string databasePath)
  {
    ApplySchema(databasePath);
    LibraryTestRecords.EnsureJob(databasePath, JobId, StoryStageContracts.FindTripsStageId.Value, StoryStageContracts.SummarizeDaysStageId.Value);
    var geodata = new GeodataService(GeodataOptions.Of(() => TestGeodata.AllIn(Environment.GetEnvironmentVariable(GeodataRealDataTests.RootEnvironmentName)!)));
    var regions = CalendarRegions.FromGeodata(geodata);
    var facts = new LibraryStoryFacts();
    SummarizeDaysStageExecutor Days() => new(facts, regions: regions);
    FindTripsStageExecutor Trips() => new(facts);
    var ids = Rows(databasePath, "SELECT id FROM minnex_items WHERE state = 'active' ORDER BY ordinal;");
    var marker = ids.Take(1).ToArray();
    var everyDay = Params(new JsonObject { ["wholeLibrary"] = true, ["engine"] = true }, marker: true);
    var items = Params(new JsonObject { ["wholeLibrary"] = false });
    var library = Params(new JsonObject { ["wholeLibrary"] = true, ["changeSetIds"] = new JsonArray("change_measure") }, marker: true);
    var changedDays = Params(new JsonObject { ["wholeLibrary"] = true, ["changeSetIds"] = new JsonArray("change_measure") }, changedDays: true);

    Time(databasePath, Trips(), "find_trips over the whole library, committed", marker, everyDay, commit: true);
    Time(databasePath, Days(), "summarize_days over the whole library, committed", marker, everyDay, commit: true);
    Console.WriteLine(Invariant($"Library: {ids.Count} photos, {Scalar(databasePath, "SELECT COUNT(*) FROM day_summaries;")} days, {Scalar(databasePath, "SELECT COUNT(*) FROM trips;")} trips."));

    Console.WriteLine("A pass by newer rules over the whole library:");
    Time(databasePath, Days(), "  summarize_days", marker, everyDay);
    Time(databasePath, Trips(), "  find_trips", marker, everyDay);
    TimeInPasses(databasePath, Days, "  summarize_days seeded with every photo", ids, items, SummarizeDaysStageExecutor.ItemsPerPass);

    // The days of a change about the library: those whose captions read it, over their photos, as its last job runs them.
    void DaysOfTheChange()
    {
      var clock = Stopwatch.StartNew();
      var photos = Days().PhotosOfChangedDays(databasePath);
      var found = clock.Elapsed.TotalSeconds;
      if (photos is null)
      {
        Time(databasePath, Days(), Invariant($"  summarize_days over the library (found in {found:F2} s)"), marker, library);
      }
      else if (photos.Count == 0)
      {
        Console.WriteLine(Invariant($"  summarize_days: no day's caption reads it, found in {found:F2} s; no job."));
      }
      else
      {
        TimeInPasses(databasePath, Days, Invariant($"  summarize_days of the days that read it (found in {found:F2} s)"), photos, changedDays, SummarizeDaysStageExecutor.ItemsPerPass);
      }
    }

    var random = new Random(20261004);
    var people = Rows(databasePath, """
        SELECT person_id FROM item_people JOIN persons AS p ON p.id = person_id WHERE p.state = 'active' AND p.merged_into_person_id IS NULL AND p.name IS NOT NULL
        GROUP BY person_id ORDER BY COUNT(*) DESC, person_id;
        """);

    // A family link between two people who have none: no day reads it.
    var pair = Rows(databasePath, """
        SELECT a.id || ' ' || b.id FROM persons AS a JOIN persons AS b ON a.id < b.id
        WHERE a.state = 'active' AND b.state = 'active' AND a.name IS NOT NULL AND b.name IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM person_links WHERE person_low_id = a.id AND person_high_id = b.id)
        ORDER BY a.id, b.id LIMIT 1;
        """).Single().Split(' ');
    Execute(databasePath, "INSERT INTO person_links (person_low_id, person_high_id, person_a_id, person_b_id, kind, how, change_id) VALUES ($a, $b, $a, $b, 'sibling', 'typed', 'change_measure');", ("$a", pair[0]), ("$b", pair[1]));
    Console.WriteLine("Adding a family link:");
    DaysOfTheChange();
    Execute(databasePath, "DELETE FROM person_links WHERE change_id = 'change_measure';");

    // A home of the user's own over two years no home record covers: the trips of its months, then the days that read it.
    var me = JsonSerializer.Deserialize<string>(Text(databasePath, "SELECT value FROM library_settings WHERE key = 'people.me';") ?? "null");
    if (me is not null)
    {
      Execute(databasePath, """
          INSERT INTO homes (id, kind, latitude, longitude, radius_m, state, created_at, updated_at)
          SELECT 'home_measure', 'home', h.latitude + 0.001, h.longitude + 0.001, 80, 'active', '2026-10-04', '2026-10-04'
          FROM home_stays AS s INNER JOIN homes AS h ON h.id = s.home_id
          WHERE s.person_id = $person AND s.state = 'active' AND h.state = 'active' AND h.latitude IS NOT NULL LIMIT 1;
          INSERT INTO home_stays (id, home_id, person_id, from_month, to_month, state, created_at, updated_at)
          VALUES ('home_stay_measure', 'home_measure', $person, '2003-01', '2004-12', 'active', '2026-10-04', '2026-10-04');
          """, ("$person", me));
      Console.WriteLine("Adding a home of the user's own:");
      Time(databasePath, Trips(), "  find_trips where the homes changed", marker, library);
      DaysOfTheChange();
      Execute(databasePath, "DELETE FROM home_stays WHERE id = 'home_stay_measure'; DELETE FROM homes WHERE id = 'home_measure';");
    }

    // A birth date of a person of many photos: the days of the birthday in every year, then the photos they are in.
    var born = people.FirstOrDefault(person => string.IsNullOrEmpty(Text(databasePath, "SELECT born FROM persons WHERE id = $id;", ("$id", person))));
    if (born is not null)
    {
      Execute(databasePath, "UPDATE persons SET born = '1990-06-17' WHERE id = $id;", ("$id", born));
      Console.WriteLine("Setting a birth date:");
      DaysOfTheChange();
      var followUps = PeoplePhotos(databasePath, new[] { born });
      TimeInPasses(databasePath, Trips, Invariant($"  find_trips of the photos the person is in"), followUps, items, FindTripsStageExecutor.ItemsPerPass);
      TimeInPasses(databasePath, Days, Invariant($"  summarize_days of the photos the person is in"), followUps, items, SummarizeDaysStageExecutor.ItemsPerPass);
      Execute(databasePath, "UPDATE persons SET born = NULL WHERE id = $id;", ("$id", born));
    }

    // The faces of one photo, and 300 faces, named as a person who is in many photos: one job over their photos.
    var unnamed = Rows(databasePath, """
        SELECT DISTINCT f.minnex_item_id FROM faces AS f JOIN minnex_items AS m ON m.id = f.minnex_item_id AND m.state = 'active'
        WHERE f.state = 'current' AND NOT EXISTS (SELECT 1 FROM item_people AS ip WHERE ip.minnex_item_id = f.minnex_item_id)
        ORDER BY f.minnex_item_id;
        """);
    foreach (var (name, count) in new[] { ("naming the faces of 1 photo", 1), ("naming 300 faces", 300) })
    {
      var photos = unnamed.OrderBy(_ => random.Next()).Take(count).ToArray();
      foreach (var photo in photos)
      {
        Execute(databasePath, "INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, $person, 1);", ("$id", photo), ("$person", people[0]));
      }

      Console.WriteLine(Invariant($"After {name} ({photos.Length} photos):"));
      TimeInPasses(databasePath, Trips, "  find_trips", photos, items, FindTripsStageExecutor.ItemsPerPass);
      TimeInPasses(databasePath, Days, "  summarize_days", photos, items, SummarizeDaysStageExecutor.ItemsPerPass);
      Execute(databasePath, "DELETE FROM item_people WHERE minnex_item_id IN (SELECT value FROM json_each($ids)) AND person_id = $person;", ("$ids", JsonSerializer.Serialize(photos)), ("$person", people[0]));
    }

    // Two people of many photos merged: what follows runs for the photos of both, the members of their trips and the
    // photos of the days of their dates.
    var merged = people.Take(20).OrderBy(_ => random.Next()).Take(2).ToArray();
    var moved = Rows(databasePath, "SELECT minnex_item_id FROM item_people WHERE person_id = $gone AND minnex_item_id NOT IN (SELECT minnex_item_id FROM item_people WHERE person_id = $kept);", ("$gone", merged[1]), ("$kept", merged[0]));
    var both = Rows(databasePath, "SELECT minnex_item_id FROM item_people WHERE person_id = $gone AND minnex_item_id IN (SELECT minnex_item_id FROM item_people WHERE person_id = $kept);", ("$gone", merged[1]), ("$kept", merged[0]));
    Execute(databasePath, "UPDATE persons SET merged_into_person_id = $kept WHERE id = $gone;", ("$kept", merged[0]), ("$gone", merged[1]));
    Execute(databasePath, "UPDATE item_people SET person_id = $kept WHERE person_id = $gone AND minnex_item_id IN (SELECT value FROM json_each($ids));", ("$kept", merged[0]), ("$gone", merged[1]), ("$ids", JsonSerializer.Serialize(moved)));
    Execute(databasePath, "DELETE FROM item_people WHERE person_id = $gone;", ("$gone", merged[1]));
    var seeds = PeoplePhotos(databasePath, merged);
    Console.WriteLine(Invariant($"After merging two people ({seeds.Count} photos follow):"));
    TimeInPasses(databasePath, Trips, "  find_trips", seeds, items, FindTripsStageExecutor.ItemsPerPass);
    TimeInPasses(databasePath, Days, "  summarize_days", seeds, items, SummarizeDaysStageExecutor.ItemsPerPass);
    Execute(databasePath, "UPDATE persons SET merged_into_person_id = NULL WHERE id = $gone;", ("$gone", merged[1]));
    Execute(databasePath, "UPDATE item_people SET person_id = $gone WHERE person_id = $kept AND minnex_item_id IN (SELECT value FROM json_each($ids));", ("$kept", merged[0]), ("$gone", merged[1]), ("$ids", JsonSerializer.Serialize(moved)));
    foreach (var photo in both)
    {
      Execute(databasePath, "INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, $gone, 1);", ("$id", photo), ("$gone", merged[1]));
    }

    // The national holidays turned while another job's pass over one photo reads the library: the pass commits, the days
    // whose captions read the setting are found after it and made, committed, and compared with a pass over the whole
    // library. The setting is turned back and its days made again.
    var national = Text(databasePath, "SELECT value FROM library_settings WHERE key = $key;", ("$key", IntentSettings.National)) is not "false";
    void SetNational(bool on) => Execute(
        databasePath,
        "INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ($key, $value, 'change_measure', '2026-10-04T00:00:00Z') ON CONFLICT (key) DO UPDATE SET value = excluded.value;",
        ("$key", IntentSettings.National),
        ("$value", on ? "true" : "false"));
    void MakeTheDaysOfTheSetting()
    {
      var photos = Days().PhotosOfChangedDays(databasePath);
      Console.WriteLine(Invariant($"  the days whose captions read it: {photos?.Count.ToString(CultureInfo.InvariantCulture) ?? "the whole library's"} photos"));
      if (photos is { Count: > 0 })
      {
        Time(databasePath, Days(), "  summarize_days of those days, committed", photos, changedDays, commit: true);
      }

      Differences(databasePath, regions);
    }

    Console.WriteLine(Invariant($"Turning the national holidays {(national ? "off" : "on")} while another job's pass over one photo reads the library:"));
    var committing = CalendarRegions.FromLookup(new CommittingLookup(new GeodataRegionLookup(geodata), () => SetNational(!national)));
    Time(databasePath, new SummarizeDaysStageExecutor(facts, regions: committing), "  summarize_days of one photo, committed", unnamed.Take(1).ToArray(), items, commit: true);
    MakeTheDaysOfTheSetting();
    Console.WriteLine("Turning them back:");
    SetNational(national);
    MakeTheDaysOfTheSetting();

    // The measurement's job ends, so an engine started on the copy never takes it up.
    Execute(databasePath, "UPDATE job_subtasks SET state = 'completed' WHERE job_id = $id;", ("$id", JobId));
    Execute(databasePath, "UPDATE jobs SET state = 'completed' WHERE id = $id;", ("$id", JobId));
  }

  /// <summary>
  /// Whether the days an engine left in the library are those a pass over the whole library makes: the pass runs and its
  /// writes are rolled back, and it prints how many rows of the days, of the days the photos count on and of what the
  /// captions read it would change.
  /// </summary>
  public static void Check(string databasePath)
  {
    ApplySchema(databasePath);
    LibraryTestRecords.EnsureJob(databasePath, JobId, StoryStageContracts.SummarizeDaysStageId.Value);
    Differences(databasePath, CalendarRegions.FromGeodata(new GeodataService(GeodataOptions.Of(() => TestGeodata.AllIn(Environment.GetEnvironmentVariable(GeodataRealDataTests.RootEnvironmentName)!)))));
    Execute(databasePath, "UPDATE job_subtasks SET state = 'completed' WHERE job_id = $id;", ("$id", JobId));
    Execute(databasePath, "UPDATE jobs SET state = 'completed' WHERE id = $id;", ("$id", JobId));
  }

  /// <summary>Prints how many rows a pass over the whole library would change, run in a transaction that is rolled back.</summary>
  private static void Differences(string databasePath, CalendarRegions regions)
  {
    const string RowsSql = """
        SELECT 'day ' || date || '|' || chapter_kind || '|' || chapter_key || '|' || chapter_id || '|' || COALESCE(trip_id, '-') || '|' || COALESCE(trip_day, '-')
               || '|' || exact_count || '|' || rough_count || '|' || caption || '|' || day_key || '|' || COALESCE(day_title, '-') FROM day_summaries
        UNION ALL SELECT 'item ' || minnex_item_id || '|' || date || '|' || rough || '|' || located || '|' || video FROM item_days
        UNION ALL SELECT 'inputs ' || date || '|' || places || '|' || people || '|' || workouts || '|' || COALESCE(trip_title, '-') || '|' || library_hash FROM day_caption_inputs;
        """;
    var before = Rows(databasePath, RowsSql).ToHashSet(StringComparer.Ordinal);
    var stage = new SummarizeDaysStageExecutor(new LibraryStoryFacts(), regions: regions);
    var context = new StageLaneContext(databasePath, JobId, LibraryTestRecords.SubtaskId(JobId, stage.StageId.Value), stage.StageId, PipelineExecutionClass.StreamingItemWorker, Params(new JsonObject { ["wholeLibrary"] = true, ["engine"] = true }, marker: true), LaneIndex: 0, ReportIoSample: (_, _) => { });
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
    Console.WriteLine(Invariant($"A pass over the whole library makes {after.Count(row => row.StartsWith("day ", StringComparison.Ordinal))} days; it would add or take out {Count("day ")} day rows, {Count("item ")} rows of the days photos count on and {Count("inputs ")} rows of what the captions read."));
  }

  /// <summary>A region lookup that runs an action at its first question, once: a change that commits while a pass loads the library.</summary>
  private sealed class CommittingLookup(IRegionLookup lookup, Action change) : IRegionLookup
  {
    private Action? pending = change;

    public PlaceRegion? RegionOf(double latitude, double longitude)
    {
      Interlocked.Exchange(ref pending, null)?.Invoke();
      return lookup.RegionOf(latitude, longitude);
    }
  }

  /// <summary>Runs a stage over photos in passes of <paramref name="perPass"/>, each rolled back, and prints the sum.</summary>
  private static void TimeInPasses(string databasePath, Func<IBatchStageExecutor> stage, string name, IReadOnlyList<string> photos, JsonElement jobParams, int perPass)
  {
    var passes = 0;
    var seconds = 0.0;
    var days = 0;
    for (var start = 0; start < photos.Count; start += perPass)
    {
      var executor = stage();
      seconds += Time(databasePath, executor, null, photos.Skip(start).Take(perPass).ToArray(), jobParams);
      days += executor is SummarizeDaysStageExecutor summarize ? summarize.LastPass.Days : 0;
      passes++;
    }

    Console.WriteLine(Invariant($"{name}: {photos.Count} photos in {passes} passes, {seconds:F2} s with their commits{(days > 0 ? Invariant($", {days} days made again") : string.Empty)}."));
  }

  /// <summary>Runs one pass of a stage and its commit, rolled back unless <paramref name="commit"/>; prints how long each took when named.</summary>
  private static double Time(string databasePath, IBatchStageExecutor stage, string? name, IReadOnlyList<string> minnexItemIds, JsonElement jobParams, bool commit = false)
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
    if (name is not null)
    {
      var days = stage is SummarizeDaysStageExecutor summarize ? Invariant($", {summarize.LastPass.Days} days made again ({summarize.LastPass.Retold} for what changed in the library)") : string.Empty;
      Console.WriteLine(Invariant($"{name}: pass {passSeconds:F2} s, commit {commitSeconds:F2} s{days}."));
    }

    return passSeconds + commitSeconds;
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

  private static JsonElement Params(JsonObject derivations, bool marker = false, bool changedDays = false) => JsonSerializer.SerializeToElement(new JsonObject
  {
    [IntentDerivationDispatcher.JobParameter] = derivations,
    [IntentDerivationDispatcher.WorkParameter] = new JsonObject
    {
      ["workId"] = "work_measure",
      ["wholeLibrary"] = !changedDays && derivations["wholeLibrary"]!.GetValue<bool>(),
      ["marker"] = marker,
      ["changedDays"] = changedDays,
    },
  });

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
