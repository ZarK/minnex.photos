using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Minnex.User.Client;
using Microsoft.Data.Sqlite;

/// <summary>What User knows of the owner's homes and workplaces, applied to Photos' own tables.</summary>
internal static class UserMirrorTests
{
  public static async Task RunAsync()
  {
    await AHomeAnotherAppMadeAppearsAndIsNotSentBackAsync();
    await AFieldAnotherAppExtendedIsTakenOverAsync();
    await WhatTheOwnerHasWaitingIsLeftAloneAsync();
    await ARemovalElsewhereRemovesItHereAsync();
    await AWorkplaceAnotherAppMadeComesWithTheOwnersStintAsync();
    await AnEditThatIsNotSentYetIsNotUndoneAsync();
    await ADateGivenAsAYearSettlesAsync();
    await AFieldThatIsRefusedDoesNotHoldBackTheOthersAsync();
    await AMergedRecordIsNotMadeAgainAsync();
    await DisjointStaysMirrorIndependentlyWithoutCollapsingOrOverlappingAsync();
    DatesComeAsMonths();
  }

  private static async Task AHomeAnotherAppMadeAppearsAndIsNotSentBackAsync()
  {
    await using var world = new World();
    world.InUser("home_user_1", "home", 1, new JsonObject { ["type"] = "home", ["label"] = "Bergen", ["location"] = new JsonObject { ["lat"] = 60.39, ["lon"] = 5.32, ["radiusM"] = 120 }, ["from"] = "2019-07", ["to"] = "2023-06" });
    Require(world.Mirror().Apply() == 1, "A home made elsewhere is taken over.");
    var mine = world.Homes();
    Require(mine.Count == 1 && (string?)mine[0]["label"] == "Bergen" && (string?)mine[0]["from"] == "2019-07", $"With what it said: {mine[0].ToJsonString()}.");
    Require(world.Mirror().Apply() == 0, "Once.");
    world.Facts.SendRecords();
    Require(world.Outbox().Count == 0, "What came from User is not told to User again.");
  }

  private static async Task AFieldAnotherAppExtendedIsTakenOverAsync()
  {
    await using var world = new World();
    world.AddHome("Oslo flat", "2020-01");
    world.Facts.SendRecords();
    var local = world.Outbox().Single();
    world.InUser("home_user_9", "home", 2, new JsonObject { ["type"] = "home", ["label"] = "Oslo flat", ["location"] = local["fields"]!["location"]!.DeepClone(), ["from"] = "2020-01", ["to"] = "2024-12" });
    world.Delivered((string)local["sources"]![0]!["id"]!, "home_user_9");
    var applied = world.Mirror().Apply();
    Require(applied == 1, $"A field another app extended is taken over; applied {applied}; mine {world.Homes()[0].ToJsonString()}; sent {world.Sent()}.");
    Require((string?)world.Homes().Single()["to"] == "2024-12", "The end date is there.");
    world.Facts.SendRecords();
    Require(world.Outbox().Count == 0, "It is not sent back as an edit of the owner.");
  }

  private static async Task WhatTheOwnerHasWaitingIsLeftAloneAsync()
  {
    await using var world = new World();
    world.AddHome("Oslo flat", "2020-01");
    world.Facts.SendRecords();
    var created = world.Outbox().Single();
    world.Delivered((string)created["sources"]![0]!["id"]!, "home_user_9");
    world.InUser("home_user_9", "home", 2, new JsonObject { ["type"] = "home", ["label"] = "Old name", ["location"] = created["fields"]!["location"]!.DeepClone(), ["from"] = "2020-01" });
    world.Execute("homes.update", new[] { world.HomeIds().Single() }, new { label = "New name" });
    world.Facts.SendRecords();
    Require(world.Mirror().Apply() == 0, "A record with a correction in the outbox is left as the owner has it.");
    Require((string?)world.Homes().Single()["label"] == "New name", "The screen keeps the owner's value.");
  }

  private static async Task ARemovalElsewhereRemovesItHereAsync()
  {
    await using var world = new World();
    world.InUser("home_user_1", "home", 1, new JsonObject { ["type"] = "home", ["label"] = "Bergen", ["location"] = new JsonObject { ["lat"] = 60.39, ["lon"] = 5.32 } });
    world.Mirror().Apply();
    world.InUser("home_user_1", "home", 2, new JsonObject { ["type"] = "home", ["label"] = "Bergen" }, state: "rejected");
    Require(world.Mirror().Apply() == 1 && world.Homes().Count == 0, "Removed in User, it is removed here.");
    Require(world.Mirror().Apply() == 0, "Once.");
    world.Facts.SendRecords();
    Require(world.Outbox().Count == 0, "And not told back.");
  }

  private static async Task AWorkplaceAnotherAppMadeComesWithTheOwnersStintAsync()
  {
    await using var world = new World();
    world.InUser("work_user_1", "workplace", 1, new JsonObject { ["name"] = "Firm", ["type"] = "employer", ["stints"] = new JsonArray(new JsonObject { ["from"] = "2019-03" }) });
    Require(world.Mirror().Apply() == 1, "A workplace made elsewhere is taken over.");
    world.Facts.SendRecords();
    Require(world.Outbox().Count == 0, "With the owner's own stint, so it stays the owner's and is not made again in User.");
    using var connection = world.Open();
    var mine = OwnerRecords.Read(connection).Single(record => record.Kind == "workplace");
    Require((string?)mine.Fields["name"] == "Firm" && (string?)mine.Fields["stints"]![0]!["from"] == "2019-03", $"{mine.Fields.ToJsonString()}");
  }

  private static async Task AnEditThatIsNotSentYetIsNotUndoneAsync()
  {
    await using var world = new World();
    world.AddHome("Oslo flat", "2020-01");
    world.Facts.SendRecords();
    var created = world.Outbox().Single();
    world.Delivered((string)created["sources"]![0]!["id"]!, "home_user_9");
    world.InUser("home_user_9", "home", 2, new JsonObject { ["type"] = "home", ["label"] = "Oslo flat", ["location"] = created["fields"]!["location"]!.DeepClone(), ["from"] = "2020-01" });
    world.Mirror().Apply();

    // The owner edits here; the mirror runs before the edit is sent, with an older record from User.
    world.Execute("homes.update", new[] { world.HomeIds().Single() }, new { label = "Second name" });
    world.InUser("home_user_9", "home", 3, new JsonObject { ["type"] = "home", ["label"] = "Oslo flat", ["location"] = created["fields"]!["location"]!.DeepClone(), ["from"] = "2020-01", ["to"] = "2024-12" });
    world.Mirror().Apply();
    var home = world.Homes().Single();
    Require((string?)home["label"] == "Second name", "The owner's edit that was not sent is not undone.");
    Require((string?)home["to"] == "2024-12", "What the owner did not touch is taken over.");
    world.Facts.SendRecords();
    var set = world.Outbox().Single(correction => (string?)correction["op"] == "set");
    Require((string?)set["fields"]!["label"] == "Second name" && set["fields"]!.AsObject().Count == 1, "And the owner's edit goes to User.");
  }

  private static async Task ADateGivenAsAYearSettlesAsync()
  {
    await using var world = new World();
    world.InUser("home_user_1", "home", 1, new JsonObject { ["type"] = "home", ["label"] = "Bergen", ["location"] = new JsonObject { ["lat"] = 60.39, ["lon"] = 5.32 }, ["from"] = "2019", ["to"] = "2023" });
    world.Mirror().Apply();
    world.InUser("home_user_1", "home", 2, new JsonObject { ["type"] = "home", ["label"] = "Bergen", ["location"] = new JsonObject { ["lat"] = 60.39, ["lon"] = 5.32 }, ["from"] = "2019", ["to"] = "2023" });
    Require(world.Mirror().Apply() == 0, "A year is the same as the months it was taken over as: nothing is done again.");
    world.Facts.SendRecords();
    Require(world.Outbox().Count == 0, "And nothing goes back.");
  }

  private static async Task AFieldThatIsRefusedDoesNotHoldBackTheOthersAsync()
  {
    await using var world = new World();
    world.InUser("home_user_1", "home", 1, new JsonObject { ["type"] = "home", ["label"] = "Bergen", ["location"] = new JsonObject { ["lat"] = 60.39, ["lon"] = 5.32 }, ["from"] = "2019-07" });
    world.Mirror().Apply();
    world.InUser("home_user_1", "home", 2, new JsonObject { ["type"] = "home", ["label"] = "Bergen centre", ["location"] = new JsonObject { ["lat"] = 60.39, ["lon"] = 5.32 }, ["from"] = "2019-07", ["to"] = "2018-01" });
    world.Mirror().Apply();
    var home = world.Homes().Single();
    Require((string?)home["label"] == "Bergen centre", "A date that ends before it starts is refused; the new name is taken over.");
    Require(world.Mirror().Apply() == 0, "A version that is done is not tried again.");
  }

  private static async Task AMergedRecordIsNotMadeAgainAsync()
  {
    await using var world = new World();
    world.InUser("home_user_1", "home", 1, new JsonObject { ["type"] = "home", ["label"] = "Bergen", ["location"] = new JsonObject { ["lat"] = 60.39, ["lon"] = 5.32 } });
    world.Mirror().Apply();
    world.InUser("home_user_1", "home", 2, new JsonObject { ["type"] = "home", ["label"] = "Bergen" }, mergedInto: "home_user_2");
    world.InUser("home_user_2", "home", 3, new JsonObject { ["type"] = "home", ["label"] = "Bergen", ["location"] = new JsonObject { ["lat"] = 60.39, ["lon"] = 5.32 } });
    world.Mirror().Apply();
    Require(world.Homes().Count == 1, "The survivor of a merge is the home it already has.");
  }

  private static async Task DisjointStaysMirrorIndependentlyWithoutCollapsingOrOverlappingAsync()
  {
    await using var world = new World();
    var first = world.AddHome("Fjellveien 12", "1948-04", "1970-06");
    var homeId = first.Created["homeId"]!.GetValue<string>();
    var stay1 = first.Created["stayId"]!.GetValue<string>();
    var second = world.AddReturnStay(homeId, "1981-04", "2016-04");
    var stay2 = second.Created["stayId"]!.GetValue<string>();

    Require(world.Facts.SendRecords() == 2, "Both disjoint stays send separately to User.");
    world.Delivered(stay1, "home_user_stay1");
    world.Delivered(stay2, "home_user_stay2");
    var loc = new JsonObject { ["lat"] = 59.9, ["lon"] = 10.7, ["radiusM"] = 80 };

    // Extending stay1 in User to 2010-01 would overlap stay2 (1981-04..2016-04): rejected cleanly, keeping stay1 untouched.
    world.InUser("home_user_stay1", "home", 2, new JsonObject { ["type"] = "home", ["label"] = "Fjellveien 12", ["location"] = loc.DeepClone(), ["from"] = "1948-04", ["to"] = "2010-01" });
    world.Mirror().Apply();
    var afterOverlapAttempt = world.Homes().OrderBy(h => (string?)h["from"], StringComparer.Ordinal).ToArray();
    Require(afterOverlapAttempt.Length == 2
        && (string?)afterOverlapAttempt[0]["to"] == "1970-06"
        && (string?)afterOverlapAttempt[1]["from"] == "1981-04"
        && (string?)afterOverlapAttempt[1]["to"] == "2016-04",
        "Overlapping mirror update on stay1 is refused without corrupting either stay.");

    // A non-overlapping update on stay1 updates ONLY stay1; rejecting stay1 removes ONLY stay1 while keeping stay2 active.
    world.InUser("home_user_stay1", "home", 3, new JsonObject { ["type"] = "home", ["label"] = "Fjellveien 12", ["location"] = loc.DeepClone(), ["from"] = "1948-04", ["to"] = "1972-06" });
    Require(world.Mirror().Apply() == 1, "Non-overlapping update on stay1 applies cleanly.");
    var afterValid = world.Homes().OrderBy(h => (string?)h["from"], StringComparer.Ordinal).ToArray();
    Require((string?)afterValid[0]["to"] == "1972-06" && (string?)afterValid[1]["from"] == "1981-04", "Only stay1 updated.");

    world.InUser("home_user_stay1", "home", 4, new JsonObject { ["type"] = "home", ["label"] = "Fjellveien 12" }, state: "rejected");
    Require(world.Mirror().Apply() == 1, "Rejecting stay1 removes only stay1.");
    var remaining = world.Homes();
    Require(remaining.Count == 1 && (string?)remaining[0]["from"] == "1981-04" && (string?)remaining[0]["to"] == "2016-04",
        "Stay2 and the underlying home remain active when only stay1 is rejected in User.");
  }

  private static void DatesComeAsMonths()
  {
    Require(UserMirror.Month("2021", start: true) == "2021-01" && UserMirror.Month("2021", start: false) == "2021-12", "A year is its first and last month.");
    Require(UserMirror.Month("2021-04-17", start: true) == "2021-04", "A day is its month.");
    Require(UserMirror.Month(null, start: true) is null && UserMirror.Month("soon", start: false) is null, "What is no date is none.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class World : IAsyncDisposable
  {
    private readonly IntentTestLibrary library = new();
    private readonly FactsSync sync;
    private readonly string me;

    public World()
    {
      sync = new FactsSync(() => PipelineSqlite.OpenReadWrite(library.Path), new FactsSyncOptions { App = "photos", AppVersion = "1" });
      Facts = new UserFacts(library.Path, () => sync, _ => throw new InvalidOperationException("No Minnex User in this test."));
      me = (string)Run("people.create", Array.Empty<string>(), new { name = "Test Owner" }).Created["personId"]!.GetValue<string>();
      Run("settings.set", Array.Empty<string>(), new { key = IntentSettings.Me, value = me }, "settings");
    }

    public UserFacts Facts { get; }

    public UserMirror Mirror() => new(library.Path, () => sync, request => library.Service.Execute(request));

    public SqliteConnection Open()
    {
      var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = library.Path, Pooling = false }.ToString());
      connection.Open();
      return connection;
    }

    private IntentCommandResult Run(string command, IReadOnlyList<string> targets, object payload, string surface = "people_page")
      => library.Service.Execute(new IntentCommandRequest(command, targets, JsonSerializer.SerializeToElement(payload), surface));

    public void Execute(string command, IReadOnlyList<string> targets, object payload) => Run(command, targets, payload, "person_page");

    public IntentCommandResult AddHome(string label, string from, string? to = null)
      => Run("homes.add", new[] { me }, to is null
          ? (object)new { kind = "home", label, location = new { lat = 59.9, lon = 10.7 }, from }
          : new { kind = "home", label, location = new { lat = 59.9, lon = 10.7 }, from, to }, "person_page");

    public IntentCommandResult AddReturnStay(string homeId, string from, string to)
      => Run("homes.add", Array.Empty<string>(), new { homeId, stays = new[] { new { personId = me, from, to } }, makeRoom = false }, "person_page");

    public IReadOnlyList<string> HomeIds()
    {
      using var connection = Open();
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT id FROM homes WHERE COALESCE(state, 'active') = 'active';";
      using var reader = command.ExecuteReader();
      var ids = new List<string>();
      while (reader.Read())
      {
        ids.Add(reader.GetString(0));
      }

      return ids;
    }

    public IReadOnlyList<JsonObject> Homes()
    {
      using var connection = Open();
      return OwnerRecords.Read(connection).Where(record => record.Kind == "home").Select(record => record.Fields).ToArray();
    }

    public string Sent()
    {
      using var connection = Open();
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT group_concat(kind || '|' || id || '|' || record || '|' || rejected, '; ') FROM user_facts_sent;";
      return command.ExecuteScalar()?.ToString() ?? "";
    }

    public IReadOnlyList<JsonNode> Outbox() => sync.Outbox(Hubs.User).Select(item => (JsonNode)item.Correction).ToArray();

    /// <summary>Puts a record in the local copy of User, as the sync does after it read the change feed.</summary>
    public void InUser(string id, string kind, long version, JsonObject fields, string state = "active", string? mergedInto = null)
    {
      using var connection = Open();
      using var command = connection.CreateCommand();
      command.CommandText = """
          INSERT INTO minnex_facts_copy (hub, id, kind, version, state, removed, merged_into, record, updated_at)
          VALUES ('user', $id, $kind, $version, $state, 0, $mergedInto, $record, 'x')
          ON CONFLICT (hub, id) DO UPDATE SET version = excluded.version, state = excluded.state, merged_into = excluded.merged_into, record = excluded.record;
          """;
      command.Parameters.AddWithValue("$id", id);
      command.Parameters.AddWithValue("$kind", kind);
      command.Parameters.AddWithValue("$version", version);
      command.Parameters.AddWithValue("$state", state);
      command.Parameters.AddWithValue("$mergedInto", (object?)mergedInto ?? DBNull.Value);
      command.Parameters.AddWithValue("$record", new JsonObject { ["id"] = id, ["kind"] = kind, ["version"] = version, ["state"] = state, ["fields"] = fields.DeepClone() }.ToJsonString());
      command.ExecuteNonQuery();
    }

    /// <summary>User answered a create: its record id for the app's local id.</summary>
    public void Delivered(string photosId, string recordId)
    {
      using var connection = Open();
      using var command = connection.CreateCommand();
      command.CommandText = "UPDATE user_facts_sent SET record = $record WHERE id = $id;";
      command.Parameters.AddWithValue("$record", recordId);
      command.Parameters.AddWithValue("$id", photosId);
      command.ExecuteNonQuery();
      using var clear = connection.CreateCommand();
      clear.CommandText = "DELETE FROM minnex_facts_outbox;";
      clear.ExecuteNonQuery();
    }

    public async ValueTask DisposeAsync()
    {
      await Facts.DisposeAsync();
      await sync.DisposeAsync();
      SqliteConnection.ClearAllPools();
      library.Dispose();
    }
  }
}
