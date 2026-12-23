using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Minnex.Photos.Sidecar.Stories;
using Minnex.User.Client;
using Microsoft.Data.Sqlite;

/// <summary>What Photos tells Minnex.User: each edit of the owner's records once, as the right correction, and what it found as claims.</summary>
internal static class UserFactsTests
{
  private const string Me = "person_me";

  public static async Task RunAsync()
  {
    await AnEditLeavesAsOneCorrectionEachAsync();
    await MultipleDisjointStaysAtOneHomeLeaveAsSeparateRecordsAsync();
    await OnlyTheOwnersRecordsLeaveAsync();
    await RecordsWaitForThePersonWhoIsYouAsync();
    await FoundTripsAreClaimsAsync();
  }

  private static async Task AnEditLeavesAsOneCorrectionEachAsync()
  {
    await using var library = new Library();
    library.SetMe();
    library.Execute("""
        INSERT INTO homes (id, kind, label, latitude, longitude, state, created_at, updated_at) VALUES ('home_1', 'home', 'Flat', 59.9, 10.7, 'active', 'x', 'x');
        INSERT INTO home_stays (id, home_id, person_id, from_month, state, created_at, updated_at) VALUES ('home_stay_1', 'home_1', 'person_me', '2020-01', 'active', 'x', 'x');
        """);
    Require(library.Facts.SendRecords() == 1 && library.Facts.SendRecords() == 0, "A new home leaves once.");
    var create = library.Outbox().Single();
    Require((string?)create["op"] == "create" && (string?)create["kind"] == "home" && (string?)create["sources"]![0]!["id"] == "home_stay_1", $"It leaves as a create that names its stay: {create.ToJsonString()}.");
    Require((double?)create["fields"]!["location"]!["lat"] == 59.9 && (string?)create["fields"]!["from"] == "2020-01", "With what the owner said.");

    library.Execute("UPDATE homes SET label = 'New flat' WHERE id = 'home_1'; UPDATE home_stays SET from_month = NULL WHERE id = 'home_stay_1';");
    Require(library.Facts.SendRecords() == 1, "An edit leaves.");
    var ops = library.Outbox().Select(correction => (string?)correction["op"]).ToArray();
    Require(ops.SequenceEqual(new[] { "create", "set", "clear" }), $"A changed field is set and an emptied one cleared: {string.Join(", ", ops)}.");
    Require((string?)library.Outbox()[1]["fields"]!["label"] == "New flat", "Only what changed is set.");
    Require(library.Outbox()[1]["fields"]!.AsObject().Count == 1, "Nothing else.");

    library.Execute("UPDATE homes SET state = 'removed' WHERE id = 'home_1'; UPDATE home_stays SET state = 'removed' WHERE id = 'home_stay_1';");
    Require(library.Facts.SendRecords() == 1 && (string?)library.Outbox()[^1]["op"] == "reject", "A removal is a reject.");
    Require(library.Facts.SendRecords() == 0, "Once.");

    library.Execute("UPDATE homes SET state = 'active' WHERE id = 'home_1'; UPDATE home_stays SET state = 'active' WHERE id = 'home_stay_1';");
    Require(library.Facts.SendRecords() == 1 && (string?)library.Outbox()[^1]["op"] == "restore", "Undoing it restores the same record.");
    Require(library.Outbox().Count(correction => (string?)correction["op"] == "create") == 1, "It is not made twice.");
  }

  private static async Task MultipleDisjointStaysAtOneHomeLeaveAsSeparateRecordsAsync()
  {
    await using var library = new Library();
    library.SetMe();
    library.Execute("""
        INSERT INTO homes (id, kind, label, latitude, longitude, state, created_at, updated_at)
        VALUES ('home_return', 'home', 'Fjellveien 12', 59.91, 10.75, 'active', 'x', 'x');
        INSERT INTO home_stays (id, home_id, person_id, from_month, to_month, state, created_at, updated_at)
        VALUES ('home_stay_a', 'home_return', 'person_me', '1948-04', '1970-06', 'active', 'x', 'x'),
               ('home_stay_b', 'home_return', 'person_me', '1981-04', '2016-04', 'active', 'x', 'x');
        """);
    Require(library.Facts.SendRecords() == 2, "Two disjoint stays at the same home emit two separate home records without bridging the gap.");
    var creates = library.Outbox().Where(c => (string?)c["op"] == "create").OrderBy(c => (string?)c["fields"]!["from"], StringComparer.Ordinal).ToArray();
    Require(creates.Length == 2
        && (string?)creates[0]["sources"]![0]!["id"] == "home_stay_a" && (string?)creates[0]["fields"]!["from"] == "1948-04" && (string?)creates[0]["fields"]!["to"] == "1970-06"
        && (string?)creates[1]["sources"]![0]!["id"] == "home_stay_b" && (string?)creates[1]["fields"]!["from"] == "1981-04" && (string?)creates[1]["fields"]!["to"] == "2016-04",
        "Each disjoint stay keeps its own exact from/to span.");

    // Removing only the first stay rejects only the first record; the second stay remains active.
    library.Execute("UPDATE home_stays SET state = 'removed' WHERE id = 'home_stay_a';");
    Require(library.Facts.SendRecords() == 1 && (string?)library.Outbox()[^1]["op"] == "reject", "Removing one stay rejects only that stay's record.");
  }

  private static async Task OnlyTheOwnersRecordsLeaveAsync()
  {
    await using var library = new Library();
    library.SetMe();
    library.Execute("""
        INSERT INTO homes (id, kind, state, created_at, updated_at) VALUES ('home_other', 'home', 'active', 'x', 'x');
        INSERT INTO home_stays (id, home_id, person_id, state, created_at, updated_at) VALUES ('home_stay_other', 'home_other', 'person_other', 'active', 'x', 'x');
        INSERT INTO workplaces (id, name, type, state, created_at, updated_at) VALUES ('work_mine', 'Firm', 'employer', 'active', 'x', 'x'), ('work_other', 'Other', 'employer', 'active', 'x', 'x');
        INSERT INTO workplace_stints (id, workplace_id, person_id, from_month, state, created_at, updated_at) VALUES ('s1', 'work_mine', 'person_me', '2019-03', 'active', 'x', 'x'), ('s2', 'work_other', 'person_other', '2019-03', 'active', 'x', 'x');
        INSERT INTO workplace_sites (id, workplace_id, latitude, longitude, kind, state, created_at, updated_at) VALUES ('site1', 'work_mine', 60.0, 11.0, 'office', 'active', 'x', 'x');
        INSERT INTO user_places (id, name, kind, latitude, longitude, country, state, created_at, updated_at) VALUES ('place_1', 'Cafe', 'cafe', 60.1, 11.1, 'no', 'active', 'x', 'x');
        """);
    library.Facts.SendRecords();
    var kinds = library.Outbox().Select(correction => (string?)correction["kind"]).Order(StringComparer.Ordinal).ToArray();
    Require(kinds.SequenceEqual(new[] { "place", "workplace" }), $"A friend's home and workplace stay here: {string.Join(", ", kinds)}.");
    var work = library.Outbox().Single(correction => (string?)correction["kind"] == "workplace");
    Require((string?)work["fields"]!["stints"]![0]!["from"] == "2019-03" && (double?)work["fields"]!["sites"]![0]!["location"]!["lat"] == 60.0, $"With its stints and sites: {work.ToJsonString()}.");
    Require((string?)library.Outbox().Single(correction => (string?)correction["kind"] == "place")["fields"]!["country"] == "NO", "A country is its code.");
  }

  private static async Task RecordsWaitForThePersonWhoIsYouAsync()
  {
    await using var library = new Library();
    library.Execute("""
        INSERT INTO homes (id, kind, state, created_at, updated_at) VALUES ('home_1', 'home', 'active', 'x', 'x');
        INSERT INTO home_stays (id, home_id, person_id, state, created_at, updated_at) VALUES ('home_stay_1', 'home_1', 'person_me', 'active', 'x', 'x');
        """);
    Require(library.Facts.SendRecords() == 0, "Until the app knows who you are, no home is yours.");
    library.SetMe();
    Require(library.Facts.SendRecords() == 1, "Then the homes you already have leave too.");
  }

  private static async Task FoundTripsAreClaimsAsync()
  {
    await using var library = new Library();
    library.Execute("""
        INSERT INTO user_places (id, name, town, country, state, created_at, updated_at) VALUES ('place_paris', 'Eiffel Tower', 'Paris', 'FR', 'active', 'x', 'x');
        INSERT INTO trips (id, title, first_day, last_day, days, photo_days, home_latitude, home_longitude, home_from_record, path, path_m, farthest_m, farthest_latitude, farthest_longitude, countries, places, people, workout_ids, item_count, updated_at)
        VALUES ('trip_1', 'Paris', '2024-05-01', '2024-05-03', 3, 3, 59.9, 10.7, 1, x'00', 1, 1, 48.8, 2.3, '["FR"]', '["place_paris", "gone"]', '[]', '[]', 4, 'x');
        """);
    ClaimDraft trip;
    using (var connection = library.Open())
    {
      trip = FoundFacts.Trips(connection, new Dictionary<string, ShownTrip> { ["trip_1"] = new(4, null) }).Single();
      Require(FoundFacts.Trips(connection, new Dictionary<string, ShownTrip>()).Count == 0, "A trip of only hidden photos is not told.");
    }

    Require((string?)trip.Fields["firstDay"] == "2024-05-01" && (string?)trip.Fields["countries"]![0] == "FR", "A trip tells its days and countries.");
    var destinations = trip.Fields["destinations"]!.AsArray();
    Require(destinations.Count == 1 && (string?)destinations[0]!["name"] == "Eiffel Tower" && (string?)destinations[0]!["town"] == "Paris", $"Its places by name, without one that is gone: {destinations.ToJsonString()}.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class Library : IAsyncDisposable
  {
    private readonly string root = Path.Combine(Path.GetTempPath(), "minnex.photos", "user-facts", Guid.NewGuid().ToString("N"));
    private readonly FactsSync sync;

    public Library()
    {
      Directory.CreateDirectory(root);
      var path = Path.Combine(root, "library.sqlite");
      using (var connection = Open(path))
      using (var command = connection.CreateCommand())
      {
        command.CommandText = "PRAGMA journal_mode = WAL;";
        command.ExecuteNonQuery();
        TestLibrarySchema.Apply(command);
      }

      sync = new FactsSync(() => PipelineSqlite.OpenReadWrite(path), new FactsSyncOptions { App = "photos", AppVersion = "1" });
      Facts = new UserFacts(path, () => sync, _ => throw new InvalidOperationException("No Minnex User in this test."));
      Path_ = path;
    }

    private string Path_ { get; }

    public UserFacts Facts { get; }

    public SqliteConnection Open() => Open(Path_);

    private static SqliteConnection Open(string path)
    {
      var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
      connection.Open();
      return connection;
    }

    public void Execute(string sql)
    {
      using var connection = Open();
      using var command = connection.CreateCommand();
      command.CommandText = sql;
      command.ExecuteNonQuery();
    }

    public void SetMe() => Execute($"INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('{IntentSettings.Me}', '\"{Me}\"', 'x', 'x');");

    public IReadOnlyList<JsonNode> Outbox() => sync.Outbox(Hubs.User).Select(item => (JsonNode)item.Correction).ToArray();

    public async ValueTask DisposeAsync()
    {
      await Facts.DisposeAsync();
      await sync.DisposeAsync();
      SqliteConnection.ClearAllPools();
      TestFileSystem.DeleteDirectoryWithRetry(root);
    }
  }
}
