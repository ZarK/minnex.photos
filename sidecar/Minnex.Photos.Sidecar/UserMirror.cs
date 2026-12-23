using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.User.Client;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What Minnex.User knows about the owner's homes and workplaces, applied to the tables of Photos: a home or workplace
/// another app made appears here, a field another app extended is taken over, and a removal elsewhere removes it here.
/// It goes through the intent commands, as the engine's own decisions, so everything that follows a home (the rooms, the
/// photos taken at home) follows these too. A field is touched only while it still has the value that was last told or
/// taken over: one the owner changed here and has not sent yet is the owner's, and so is a record with a correction in
/// the outbox. A version of a record that cannot be taken over is tried once. The records come from the local copy that
/// the sync keeps from the change feed of User.
/// </summary>
internal sealed class UserMirror(string databasePath, Func<FactsSync> sync, Func<IntentCommandRequest, IntentCommandResult> execute)
{
  private const string Surface = "engine";

  private sealed record Mine(string Id, bool Rejected, JsonObject Snapshot, long Version);

  /// <summary>The tables of the mirror: what it could not take over, and at which version.</summary>
  public static LibrarySchemaPart SchemaPart { get; } = new("user-mirror", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS user_mirror_skipped (
            record TEXT PRIMARY KEY,
            version INTEGER NOT NULL
    ) WITHOUT ROWID;
    """,
  });

  /// <summary>Applies what changed in User since the last round; returns how many records it touched.</summary>
  public int Apply()
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    var me = PeopleInputs.ReadMe(connection);
    if (me is null)
    {
      return 0;
    }

    var facts = sync();
    var waiting = Waiting(facts);
    var known = Known(connection, facts);
    var touched = 0;
    foreach (var kind in new[] { "home", "workplace" })
    {
      var records = facts.Records(Hubs.User, kind, includeRemoved: true);

      // A record merged into another is the same fact: what Photos has under the old one it has under the survivor.
      foreach (var merged in records.Where(record => record.MergedInto is not null))
      {
        if (known.TryGetValue((kind, merged.Id), out var old) && !known.ContainsKey((kind, merged.MergedInto!)))
        {
          known[(kind, merged.MergedInto!)] = old;
        }
      }

      foreach (var record in records)
      {
        // A record with a local id is an entry of the owner that User has not answered yet: it is Photos' own.
        if (Corrections.IsLocalId(record.Id) || waiting.Contains(record.Id) || record.MergedInto is not null)
        {
          continue;
        }

        try
        {
          if (Apply(connection, facts, me, kind, record, known))
          {
            touched++;
          }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          // One record that cannot be taken over leaves the others to be.
          Console.Error.WriteLine($"A {kind} from Minnex User could not be taken over: {ex.Message}");
          Skip(connection, record);
        }
      }
    }

    return touched;
  }

  private bool Apply(SqliteConnection connection, FactsSync facts, string me, string kind, LocalRecord record, Dictionary<(string Kind, string Record), Mine> known)
  {
    var rejected = record.Removed || record.State == "rejected";
    if (!known.TryGetValue((kind, record.Id), out var mine))
    {
      return !rejected && !Skipped(connection, record) && Create(connection, me, kind, record);
    }

    if (rejected)
    {
      return !mine.Rejected && Remove(connection, me, kind, mine.Id);
    }

    // The record is back in User after it was removed here: the owner restores it, and Photos learns of it through a correction of its own.
    return !mine.Rejected && record.Version > mine.Version && Update(connection, facts, me, kind, mine, record);
  }

  /// <summary>The records that have a correction in the outbox: their local value is the owner's, and is not undone.</summary>
  private static HashSet<string> Waiting(FactsSync facts)
  {
    var waiting = new HashSet<string>(StringComparer.Ordinal);
    foreach (var item in facts.Outbox(Hubs.User))
    {
      if ((string?)item.Correction["record"] is { } record)
      {
        waiting.Add(facts.RecordIdOf(Hubs.User, record) ?? record);
      }
    }

    return waiting;
  }

  /// <summary>The row of Photos for each record of User it has told or mirrored, with how it looked then.</summary>
  private static Dictionary<(string Kind, string Record), Mine> Known(SqliteConnection connection, FactsSync facts)
  {
    var known = new Dictionary<(string, string), Mine>();
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT kind, id, record, rejected, fields, version FROM user_facts_sent;";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var record = reader.GetString(2);
      known[(reader.GetString(0), facts.RecordIdOf(Hubs.User, record) ?? record)] = new Mine(
          reader.GetString(1),
          reader.GetInt64(3) != 0,
          JsonNode.Parse(reader.GetString(4))!.AsObject(),
          reader.GetInt64(5));
    }

    return known;
  }

  private bool Create(SqliteConnection connection, string me, string kind, LocalRecord record)
  {
    var fields = (JsonObject?)record.Record["fields"];
    if (fields is null)
    {
      return false;
    }

    IntentCommandResult result;
    string photosId;
    if (kind == "home")
    {
      var payload = HomePayload(fields);
      payload["kind"] = (string?)fields["type"] is "cabin" ? "cabin" : "home";
      result = Run("homes.add", new[] { me }, payload);
      photosId = result.Created["stayId"]!.GetValue<string>();
    }
    else
    {
      if ((string?)fields["name"] is not { Length: > 0 } name)
      {
        return false;
      }

      // One stint for the owner, from the first start to the last end: the gaps between stints are not told here.
      var stints = (fields["stints"] as JsonArray)?.OfType<JsonObject>().ToArray() ?? Array.Empty<JsonObject>();
      var person = new JsonObject { ["personId"] = me };
      if (stints.Select(stint => Month((string?)stint["from"], start: true)).Where(from => from is not null).Min(StringComparer.Ordinal) is { } first)
      {
        person["from"] = first;
      }

      if (stints.Length > 0 && stints.All(stint => Month((string?)stint["to"], start: false) is not null)
          && stints.Select(stint => Month((string?)stint["to"], start: false)!).Max(StringComparer.Ordinal) is { } last)
      {
        person["to"] = last;
      }

      var type = (string?)fields["type"] is { } given && IntentPlaceCommands.WorkplaceTypes.Contains(given) ? given : "employer";
      result = Run("workplaces.add", Array.Empty<string>(), new JsonObject { ["name"] = name, ["type"] = type, ["people"] = new JsonArray(person) });
      photosId = result.Created["workplaceId"]!.GetValue<string>();
    }

    Remember(connection, kind, photosId, record, new JsonObject());
    return true;
  }

  private bool Update(SqliteConnection connection, FactsSync facts, string me, string kind, Mine mine, LocalRecord record)
  {
    var fields = (JsonObject?)record.Record["fields"];
    var now = OwnerRecords.Read(connection).FirstOrDefault(own => own.Kind == kind && own.Id == mine.Id);
    if (fields is null || now is null)
    {
      return false;
    }

    string targetId = mine.Id;
    string? myStayId = null;
    if (kind == "home")
    {
      if (ResolveHomeStay(connection, mine.Id, me) is not { } resolved)
      {
        return false;
      }

      targetId = resolved.HomeId;
      myStayId = resolved.StayId;
    }

    var protectedFields = facts.ProtectedFields(Hubs.User, record.Id);
    var changes = new List<(string Name, JsonNode Value)>();
    var theOwners = new List<string>();
    foreach (var (name, theirs) in fields)
    {
      var compared = kind == "home" ? name is "type" or "label" or "location" or "from" or "to" : name is "name" or "type";
      if (!compared || theirs is null || protectedFields.Contains(name))
      {
        continue;
      }

      // The owner changed it here and has not sent it yet: it is theirs, and still to be sent.
      if (!JsonNode.DeepEquals(now.Fields[name], mine.Snapshot[name]))
      {
        theOwners.Add(name);
        continue;
      }

      if (Same(name, now.Fields[name], theirs))
      {
        continue;
      }

      changes.Add((name, theirs));
    }

    var applied = false;
    if (changes.Count > 0)
    {
      var command = kind == "home" ? "homes.update" : "workplaces.update";
      try
      {
        Run(command, new[] { targetId }, Payload(kind, changes, myStayId));
        applied = true;
      }
      catch (IntentValidationException)
      {
        // One field that is refused does not hold back the others.
        foreach (var change in changes)
        {
          try
          {
            Run(command, new[] { targetId }, Payload(kind, new[] { change }, myStayId));
            applied = true;
          }
          catch (IntentValidationException ex)
          {
            Console.Error.WriteLine($"The {change.Name} of a {kind} from Minnex User could not be taken over: {ex.Message}");
          }
        }
      }
    }

    // What the owner changed stays what it was when it was last told, so that it still goes to User.
    var keep = new JsonObject();
    foreach (var name in theOwners.Concat(fields.Select(pair => pair.Key).Where(protectedFields.Contains)))
    {
      keep[name] = mine.Snapshot[name]?.DeepClone();
    }

    Remember(connection, kind, mine.Id, record, keep);
    return applied;
  }

  private static JsonObject Payload(string kind, IEnumerable<(string Name, JsonNode Value)> changes, string? stayId)
  {
    var fields = new JsonObject();
    foreach (var (name, value) in changes)
    {
      fields[name] = value.DeepClone();
    }

    if (kind != "home")
    {
      return fields;
    }

    var payload = HomePayload(fields, stayId);
    if (fields["type"] is { } type)
    {
      payload["kind"] = type.DeepClone();
    }

    return payload;
  }

  /// <summary>Whether Photos already has what User says: dates are months here, and a radius User does not give is Photos' own.</summary>
  private static bool Same(string name, JsonNode? mine, JsonNode theirs) => name switch
  {
    "from" => Month((string?)theirs, start: true) is not { } month || month == (string?)mine,
    "to" => Month((string?)theirs, start: false) is not { } month || month == (string?)mine,
    "location" => theirs["lat"] is null || theirs["lon"] is null
        || (mine is JsonObject own
            && JsonNode.DeepEquals(own["lat"], theirs["lat"])
            && JsonNode.DeepEquals(own["lon"], theirs["lon"])
            && (theirs["radiusM"] is not { } radius || JsonNode.DeepEquals(own["radiusM"], radius))),
    _ => JsonNode.DeepEquals(mine, theirs),
  };

  private bool Remove(SqliteConnection connection, string me, string kind, string photosId)
  {
    if (kind == "home")
    {
      if (ResolveHomeStay(connection, photosId, me) is { } resolved)
      {
        if (HasOtherActiveStays(connection, resolved.HomeId, resolved.StayId))
        {
          Run("homes.update", new[] { resolved.HomeId }, new JsonObject { ["removeStays"] = new JsonArray(resolved.StayId) });
        }
        else
        {
          Run("homes.remove", new[] { resolved.HomeId }, new JsonObject());
        }
      }
    }
    else
    {
      Run("workplaces.remove", new[] { photosId }, new JsonObject());
    }

    using var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive);
    using var command = connection.CreateCommand();
    command.CommandText = "UPDATE user_facts_sent SET rejected = 1 WHERE kind = $kind AND id = $id;";
    command.Parameters.AddWithValue("$kind", kind);
    command.Parameters.AddWithValue("$id", photosId);
    command.ExecuteNonQuery();
    return true;
  }

  private static (string HomeId, string StayId)? ResolveHomeStay(SqliteConnection connection, string photosId, string me)
  {
    using var byStay = connection.CreateCommand();
    byStay.CommandText = "SELECT home_id, id FROM home_stays WHERE id = $id AND person_id = $me AND state = 'active' AND home_id IS NOT NULL LIMIT 1;";
    byStay.Parameters.AddWithValue("$id", photosId);
    byStay.Parameters.AddWithValue("$me", me);
    using (var reader = byStay.ExecuteReader())
    {
      if (reader.Read())
      {
        return (reader.GetString(0), reader.GetString(1));
      }
    }

    // Legacy user_facts_sent rows keyed by home_id fall back only when there is a single unambiguous active stay.
    using var byHome = connection.CreateCommand();
    byHome.CommandText = "SELECT home_id, id FROM home_stays WHERE home_id = $id AND person_id = $me AND state = 'active' ORDER BY created_at, id LIMIT 2;";
    byHome.Parameters.AddWithValue("$id", photosId);
    byHome.Parameters.AddWithValue("$me", me);
    var matches = new List<(string HomeId, string StayId)>();
    using (var reader = byHome.ExecuteReader())
    {
      while (reader.Read())
      {
        matches.Add((reader.GetString(0), reader.GetString(1)));
      }
    }

    return matches.Count == 1 ? matches[0] : null;
  }

  private static bool HasOtherActiveStays(SqliteConnection connection, string homeId, string excludingStayId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM home_stays WHERE home_id = $homeId AND id <> $stayId AND state = 'active');";
    command.Parameters.AddWithValue("$homeId", homeId);
    command.Parameters.AddWithValue("$stayId", excludingStayId);
    return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1;
  }

  /// <summary>Notes what the row looks like now and which version of the record it follows, so that what was taken over is not sent back as an edit of the owner.</summary>
  private void Remember(SqliteConnection connection, string kind, string photosId, LocalRecord record, JsonObject keep)
  {
    var now = OwnerRecords.Read(connection).FirstOrDefault(own => own.Kind == kind && own.Id == photosId);
    if (now is null)
    {
      return;
    }

    var snapshot = (JsonObject)now.Fields.DeepClone();
    foreach (var (name, value) in keep)
    {
      if (value is null)
      {
        snapshot.Remove(name);
      }
      else
      {
        snapshot[name] = value.DeepClone();
      }
    }

    using var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive);
    using var command = connection.CreateCommand();
    command.CommandText = """
        INSERT INTO user_facts_sent (kind, id, record, fields, version) VALUES ($kind, $id, $record, $fields, $version)
        ON CONFLICT (kind, id) DO UPDATE SET fields = excluded.fields, rejected = 0, version = excluded.version;
        """;
    command.Parameters.AddWithValue("$kind", kind);
    command.Parameters.AddWithValue("$id", photosId);
    command.Parameters.AddWithValue("$record", record.Id);
    command.Parameters.AddWithValue("$fields", snapshot.ToJsonString());
    command.Parameters.AddWithValue("$version", record.Version);
    command.ExecuteNonQuery();
  }

  private bool Skipped(SqliteConnection connection, LocalRecord record)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT version FROM user_mirror_skipped WHERE record = $record;";
    command.Parameters.AddWithValue("$record", record.Id);
    return command.ExecuteScalar() is long version && version >= record.Version;
  }

  private void Skip(SqliteConnection connection, LocalRecord record)
  {
    try
    {
      using var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive);
      using var command = connection.CreateCommand();
      command.CommandText = "INSERT INTO user_mirror_skipped (record, version) VALUES ($record, $version) ON CONFLICT (record) DO UPDATE SET version = excluded.version;";
      command.Parameters.AddWithValue("$record", record.Id);
      command.Parameters.AddWithValue("$version", record.Version);
      command.ExecuteNonQuery();
    }
    catch (SqliteException)
    {
      // Tried again at the next round.
    }
  }

  private IntentCommandResult Run(string command, IReadOnlyList<string> targets, JsonObject payload)
    => execute(new IntentCommandRequest(command, targets, JsonSerializer.SerializeToElement(payload), Surface, Origin: IntentActor.Engine));

  private static JsonObject HomePayload(JsonObject fields, string? stayId = null)
  {
    var payload = new JsonObject();
    if (fields["label"] is JsonValue label)
    {
      payload["label"] = label.DeepClone();
    }

    if (fields["location"] is JsonObject location && location["lat"] is not null && location["lon"] is not null)
    {
      payload["location"] = new JsonObject { ["lat"] = location["lat"]!.DeepClone(), ["lon"] = location["lon"]!.DeepClone() };
      if (location["radiusM"] is { } radius)
      {
        payload["radius"] = radius.DeepClone();
      }
    }

    var from = Month((string?)fields["from"], start: true);
    var to = Month((string?)fields["to"], start: false);
    if (stayId is not null && (from is not null || to is not null))
    {
      var stay = new JsonObject { ["stayId"] = stayId };
      if (from is not null)
      {
        stay["from"] = from;
      }

      if (to is not null)
      {
        stay["to"] = to;
      }

      payload["stays"] = new JsonArray(stay);
    }
    else
    {
      if (from is not null)
      {
        payload["from"] = from;
      }

      if (to is not null)
      {
        payload["to"] = to;
      }
    }

    return payload;
  }

  /// <summary>A date of User, a year, a month or a day, as the month Photos keeps; null for what is no date.</summary>
  internal static string? Month(string? date, bool start)
  {
    if (date is null || date.Length < 4 || !int.TryParse(date.AsSpan(0, 4), out _))
    {
      return null;
    }

    return date.Length >= 7 ? date[..7] : start ? $"{date}-01" : $"{date}-12";
  }
}
