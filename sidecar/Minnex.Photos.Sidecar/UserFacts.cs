using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar.Stories;
using Minnex.User.Client;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What Photos tells Minnex.User about the owner. The homes, workplaces and named places the owner records are saved here
/// first and leave as corrections through the outbox, whether User runs or not, so an edit is never refused; undoing
/// one is an edit like any other. The trips and stays Photos finds are claims: all of a scope at a time, sent when
/// they changed and User can be reached. Stays are claimed month by month, so one write stays small. Facts about other
/// people are not here.
/// </summary>
internal sealed class UserFacts(string databasePath, Func<FactsSync> openSync, Func<CancellationToken, Task<UserApi>> connect, Func<IntentCommandRequest, IntentCommandResult>? execute = null) : IAsyncDisposable
{
  private const string TripScope = "photos.trips";
  private const string StayScope = "photos.stays";
  private const string TripMethod = "rule:photos-trip/1";
  private const string StayMethod = "rule:photos-stay/1";
  private static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan AbsentTick = TimeSpan.FromMinutes(5);

  private readonly CancellationTokenSource stopping = new();
  private readonly ShownTrips shownTrips = new(databasePath);
  private UserMirror? mirror;
  private bool userReached;
  private string? lastClaimError;
  private readonly Lazy<FactsSync> sync = new(() =>
  {
    // The sync installs its tables with a write of its own.
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive);
    return openSync();
  });

  private Task? running;

  /// <summary>What was sent: each record of the owner with its fields, and how far each claim scope came.</summary>
  public static LibrarySchemaPart SchemaPart { get; } = new("user-facts", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS user_facts_sent (
            kind TEXT NOT NULL,
            id TEXT NOT NULL,
            record TEXT NOT NULL,
            fields TEXT NOT NULL CHECK (json_valid(fields)),
            rejected INTEGER NOT NULL DEFAULT 0 CHECK (rejected IN (0, 1)),
            version INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (kind, id)
    ) WITHOUT ROWID;
    """,
    """
    CREATE TABLE IF NOT EXISTS user_claims_sent (
            scope TEXT NOT NULL,
            part TEXT NOT NULL,
            generation INTEGER NOT NULL,
            hash TEXT NOT NULL,
            PRIMARY KEY (scope, part)
    ) WITHOUT ROWID;
    """,
  });

  public void Start() => running = Task.Run(async () =>
  {
    using var _ = PipelineSqlite.BeginBackgroundScope();
    await LoopAsync(stopping.Token).ConfigureAwait(false);
  });

  private async Task LoopAsync(CancellationToken cancellationToken)
  {
    var started = false;
    while (!cancellationToken.IsCancellationRequested)
    {
      try
      {
        if (!started)
        {
          sync.Value.Start();
          started = true;
        }

        mirror ??= execute is null ? null : new UserMirror(databasePath, () => sync.Value, execute);

        // What the owner changed goes into the outbox first, so the mirror finds it there and leaves it.
        SendRecords();
        try
        {
          mirror?.Apply();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          Console.Error.WriteLine($"Minnex User could not be read now: {ex.Message}");
        }

        await SendClaimsAsync(cancellationToken).ConfigureAwait(false);
        lastClaimError = null;
        await Task.Delay(Tick, cancellationToken).ConfigureAwait(false);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        // Whatever goes wrong with the service, the library goes on, and tries again in a while.
        var notInstalled = IsNotInstalled(ex);
        var shouldLog = !notInstalled
            ? lastClaimError != ex.Message
            : userReached && lastClaimError != ex.Message;
        if (shouldLog)
        {
          Console.Error.WriteLine($"Minnex User could not be told now: {ex.Message}");
        }

        lastClaimError = ex.Message;
        await Task.Delay(notInstalled ? AbsentTick : Tick, cancellationToken).ConfigureAwait(false);
      }
    }
  }

  private static bool IsNotInstalled(Exception ex) =>
      (ex is Minnex.Node.Client.NodeApiException { Status: 503, Code: "unavailable" }
          || ex is HubApiException { Status: 503, Code: "unavailable" })
      && ex.Message.Contains("not installed", StringComparison.OrdinalIgnoreCase);

  public static FactsSyncOptions CreateSyncOptions(
      string appVersion,
      Action<string>? log = null,
      TimeSpan? poll = null,
      Func<string, CancellationToken, Task<HubApi>>? connect = null)
  {
    var pollInterval = poll ?? AbsentTick;
    string? lastLogged = null;
    return new FactsSyncOptions
    {
      App = "photos",
      AppVersion = appVersion,
      MinBackoff = pollInterval,
      MaxBackoff = pollInterval,
      Poll = pollInterval,
      Connect = connect,
      Log = log is null
          ? null
          : message =>
          {
            if (message.Contains("not installed", StringComparison.OrdinalIgnoreCase))
            {
              return;
            }

            if (string.Equals(message, lastLogged, StringComparison.Ordinal))
            {
              return;
            }

            lastLogged = message;
            log(message);
          },
    };
  }

  /// <summary>Saves a correction for each record of the owner that is new, changed or gone since it was last told.</summary>
  public int SendRecords()
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    var now = OwnerRecords.Read(connection);
    var sent = new Dictionary<(string Kind, string Id), (string Record, JsonObject Fields, bool Rejected)>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT kind, id, record, fields, rejected FROM user_facts_sent;";
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        sent[(reader.GetString(0), reader.GetString(1))] = (reader.GetString(2), JsonNode.Parse(reader.GetString(3))!.AsObject(), reader.GetInt64(4) != 0);
      }
    }

    var saved = 0;
    _ = sync.Value;
    using var turn = PipelineSqlite.TakeWriteTurn(databasePath, WriteTurnPriority.Interactive);
    using var transaction = connection.BeginTransaction(deferred: false);
    foreach (var record in now)
    {
      if (!sent.TryGetValue((record.Kind, record.Id), out var was))
      {
        var create = sync.Value.Save(Hubs.User, new JsonObject
        {
          ["op"] = "create",
          ["kind"] = record.Kind,
          ["fields"] = record.Fields.DeepClone(),
          ["sources"] = new JsonArray(new JsonObject { ["app"] = "photos", ["kind"] = record.Kind, ["id"] = record.Id }),
        }, transaction);
        Remember(connection, transaction, record, create.LocalId!);
        saved++;
        continue;
      }

      if (was.Rejected)
      {
        sync.Value.Save(Hubs.User, new JsonObject { ["op"] = "restore", ["record"] = was.Record }, transaction);
        saved++;
      }

      if (!JsonNode.DeepEquals(was.Fields, record.Fields))
      {
        var changed = new JsonObject();
        foreach (var (name, value) in record.Fields)
        {
          if (!JsonNode.DeepEquals(was.Fields[name], value))
          {
            changed[name] = value?.DeepClone();
          }
        }

        var cleared = was.Fields.Select(pair => pair.Key).Where(name => !record.Fields.ContainsKey(name)).ToArray();
        if (changed.Count > 0)
        {
          sync.Value.Save(Hubs.User, new JsonObject { ["op"] = "set", ["record"] = was.Record, ["fields"] = changed }, transaction);
        }

        if (cleared.Length > 0)
        {
          sync.Value.Save(Hubs.User, new JsonObject { ["op"] = "clear", ["record"] = was.Record, ["names"] = new JsonArray(cleared.Select(name => (JsonNode)name).ToArray()) }, transaction);
        }

        saved++;
      }

      if (was.Rejected || !JsonNode.DeepEquals(was.Fields, record.Fields))
      {
        Remember(connection, transaction, record, was.Record);
      }
    }

    var kept = now.Select(record => (record.Kind, record.Id)).ToHashSet();
    foreach (var (key, was) in sent.Where(pair => !pair.Value.Rejected && !kept.Contains(pair.Key)))
    {
      sync.Value.Save(Hubs.User, new JsonObject { ["op"] = "reject", ["record"] = was.Record }, transaction);
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText = "UPDATE user_facts_sent SET rejected = 1 WHERE kind = $kind AND id = $id;";
      command.Parameters.AddWithValue("$kind", key.Kind);
      command.Parameters.AddWithValue("$id", key.Id);
      command.ExecuteNonQuery();
      saved++;
    }

    transaction.Commit();
    if (saved > 0)
    {
      sync.Value.Wake();
    }

    return saved;
  }

  private static void Remember(SqliteConnection connection, SqliteTransaction transaction, OwnerRecord record, string recordId)
  {
    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = """
        INSERT INTO user_facts_sent (kind, id, record, fields) VALUES ($kind, $id, $record, $fields)
        ON CONFLICT (kind, id) DO UPDATE SET fields = excluded.fields, rejected = 0;
        """;
    command.Parameters.AddWithValue("$kind", record.Kind);
    command.Parameters.AddWithValue("$id", record.Id);
    command.Parameters.AddWithValue("$record", recordId);
    command.Parameters.AddWithValue("$fields", record.Fields.ToJsonString());
    command.ExecuteNonQuery();
  }

  /// <summary>Writes the trips, and the stays year by year, that changed since they were last sent; returns the claims sent.</summary>
  public async Task<int> SendClaimsAsync(CancellationToken cancellationToken)
  {
    var scopes = new List<(string Scope, string Part, IReadOnlyList<ClaimDraft> Claims)>();
    using (var connection = PipelineSqlite.OpenRead(databasePath))
    {
      scopes.Add((TripScope, string.Empty, FoundFacts.Trips(connection, shownTrips.Read(connection))));
      scopes.AddRange(FoundFacts.Stays(connection).GroupBy(stay => stay.Part).Select(month => (StayScope, month.Key, (IReadOnlyList<ClaimDraft>)month.ToArray())));
    }

    var known = ClaimsSent();

    // A part with nothing in it now withdraws what it held.
    scopes.AddRange(known.Keys.Where(key => !scopes.Any(scope => scope.Scope == key.Scope && scope.Part == key.Part)).Select(key => (key.Scope, key.Part, (IReadOnlyList<ClaimDraft>)Array.Empty<ClaimDraft>())));
    var due = scopes.Select(scope => (scope.Scope, scope.Part, scope.Claims, Hash: HashOf(scope.Claims)))
        .Where(scope => known.GetValueOrDefault((scope.Scope, scope.Part)).Hash != scope.Hash && (scope.Claims.Count > 0 || known.ContainsKey((scope.Scope, scope.Part))))
        .ToArray();
    if (due.Length == 0)
    {
      return 0;
    }

    using var user = await connect(cancellationToken).ConfigureAwait(false);
    userReached = true;
    var sent = 0;
    Exception? failed = null;
    foreach (var (scope, part, claims, hash) in due)
    {
      // Time, not a count: a rebuilt or second library goes on above what an earlier one wrote.
      var generation = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
      try
      {
        await user.ClaimsWriteAsync(new UserClaimsWriteInput
        {
          Scope = scope,
          Partition = part.Length == 0 ? null : part,
          Generation = generation,
          Claims = claims.Select(claim => new UserClaim
          {
            Key = claim.Key,
            Kind = claim.Kind,
            Confidence = claim.Confidence,
            Method = claim.Method,
            Generation = generation,
            Seen = new UserSeen { First = claim.First, Last = claim.Last },
            Fields = claim.Fields,
            Sources = new[] { new UserRef { App = "photos", Kind = claim.Kind, Id = claim.Key } },
          }).ToArray(),
        }, cancellationToken).ConfigureAwait(false);
      }
      catch (HubApiException ex)
      {
        // One part that is refused leaves the others to go.
        failed ??= ex;
        continue;
      }

      SaveClaimsSent(scope, part, generation, hash);
      sent += claims.Count;
    }

    if (failed is not null)
    {
      throw failed;
    }

    return sent;
  }

  private Dictionary<(string Scope, string Part), (long Generation, string Hash)> ClaimsSent()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT scope, part, generation, hash FROM user_claims_sent;";
    using var reader = command.ExecuteReader();
    var known = new Dictionary<(string, string), (long, string)>();
    while (reader.Read())
    {
      known[(reader.GetString(0), reader.GetString(1))] = (reader.GetInt64(2), reader.GetString(3));
    }

    return known;
  }

  private void SaveClaimsSent(string scope, string part, long generation, string hash)
  {
    using var connection = PipelineSqlite.OpenReadWrite(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = """
        INSERT INTO user_claims_sent (scope, part, generation, hash) VALUES ($scope, $part, $generation, $hash)
        ON CONFLICT (scope, part) DO UPDATE SET generation = excluded.generation, hash = excluded.hash;
        """;
    command.Parameters.AddWithValue("$scope", scope);
    command.Parameters.AddWithValue("$part", part);
    command.Parameters.AddWithValue("$generation", generation);
    command.Parameters.AddWithValue("$hash", hash);
    command.ExecuteNonQuery();
  }

  private static string HashOf(IReadOnlyList<ClaimDraft> claims)
  {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    foreach (var claim in claims.OrderBy(claim => claim.Key, StringComparer.Ordinal))
    {
      hash.AppendData(Encoding.UTF8.GetBytes($"{claim.Key}\n{claim.Fields.ToJsonString()}\n{claim.First:O}\n{claim.Last:O}\n"));
    }

    return Convert.ToHexString(hash.GetHashAndReset());
  }

  public async ValueTask DisposeAsync()
  {
    await stopping.CancelAsync().ConfigureAwait(false);
    if (running is not null)
    {
      await running.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    if (sync.IsValueCreated)
    {
      await sync.Value.DisposeAsync().ConfigureAwait(false);
    }

    stopping.Dispose();
  }
}

/// <summary>A record the owner keeps here, as User wants it.</summary>
internal sealed record OwnerRecord(string Kind, string Id, JsonObject Fields);

/// <summary>A claim before it has its generation.</summary>
internal sealed record ClaimDraft(string Part, string Key, string Kind, double Confidence, string Method, DateTimeOffset First, DateTimeOffset Last, JsonObject Fields);

/// <summary>The homes, workplaces and named places of the owner, from the tables of the library.</summary>
internal static class OwnerRecords
{
  private static readonly Dictionary<string, string> WorkplaceTypes = new(StringComparer.Ordinal)
  {
    ["employer"] = "employer",
    ["client"] = "client",
    ["own"] = "own",
    ["school"] = "school",
  };

  public static IReadOnlyList<OwnerRecord> Read(SqliteConnection connection)
  {
    var me = PeopleInputs.ReadMe(connection);
    var records = new List<OwnerRecord>();
    if (me is not null)
    {
      records.AddRange(Homes(connection, me));
      records.AddRange(Workplaces(connection, me));
    }

    records.AddRange(Places(connection));
    return records;
  }

  private static IEnumerable<OwnerRecord> Homes(SqliteConnection connection, string me)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT s.id, h.kind, h.label, h.latitude, h.longitude, h.radius_m, s.from_month, s.to_month
        FROM home_stays AS s
        INNER JOIN homes AS h ON h.id = s.home_id
        WHERE s.person_id = $me AND COALESCE(s.state, 'active') = 'active'
          AND COALESCE(h.state, 'active') = 'active' AND h.kind IN ('home', 'cabin')
        ORDER BY h.id, s.from_month IS NULL, s.from_month, s.id;
        """;
    command.Parameters.AddWithValue("$me", me);
    using var reader = command.ExecuteReader();
    var homes = new List<OwnerRecord>();
    while (reader.Read())
    {
      var fields = new JsonObject { ["type"] = reader.GetString(1) };
      Text(fields, "label", reader, 2);
      Location(fields, reader, 3);
      Text(fields, "from", reader, 6);
      Text(fields, "to", reader, 7);
      homes.Add(new OwnerRecord("home", reader.GetString(0), fields));
    }

    return homes;
  }

  private static IEnumerable<OwnerRecord> Workplaces(SqliteConnection connection, string me)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT w.id, w.name, w.type,
               (SELECT json_group_array(json_object('from', stint.from_month, 'to', stint.to_month)) FROM workplace_stints AS stint
                WHERE stint.workplace_id = w.id AND stint.person_id = $me AND COALESCE(stint.state, 'active') = 'active'),
               (SELECT json_group_array(json_object('lat', site.latitude, 'lon', site.longitude, 'radiusM', site.radius_m, 'label', site.label, 'type', site.kind))
                FROM workplace_sites AS site
                WHERE site.workplace_id = w.id AND COALESCE(site.state, 'active') = 'active' AND site.latitude IS NOT NULL)
        FROM workplaces AS w
        WHERE COALESCE(w.state, 'active') = 'active' AND w.name IS NOT NULL
          AND EXISTS (SELECT 1 FROM workplace_stints AS mine WHERE mine.workplace_id = w.id AND mine.person_id = $me AND COALESCE(mine.state, 'active') = 'active')
        ORDER BY w.id;
        """;
    command.Parameters.AddWithValue("$me", me);
    using var reader = command.ExecuteReader();
    var workplaces = new List<OwnerRecord>();
    while (reader.Read())
    {
      var fields = new JsonObject
      {
        ["name"] = reader.GetString(1),
        ["type"] = !reader.IsDBNull(2) && WorkplaceTypes.TryGetValue(reader.GetString(2), out var type) ? type : "employer",
      };
      var stints = new JsonArray();
      foreach (var stint in JsonNode.Parse(reader.GetString(3))!.AsArray())
      {
        var one = new JsonObject();
        foreach (var (name, value) in stint!.AsObject().Where(pair => pair.Value is not null))
        {
          one[name] = value!.DeepClone();
        }

        // A stint with no dates says nothing User can hold.
        if (one.Count > 0)
        {
          stints.Add(one);
        }
      }

      if (stints.Count > 0)
      {
        fields["stints"] = stints;
      }

      var sites = new JsonArray();
      foreach (var site in JsonNode.Parse(reader.GetString(4))!.AsArray())
      {
        var location = new JsonObject { ["lat"] = site!["lat"]!.DeepClone(), ["lon"] = site["lon"]!.DeepClone() };
        if (site["radiusM"] is { } radius)
        {
          location["radiusM"] = radius.DeepClone();
        }

        var one = new JsonObject { ["location"] = location };
        foreach (var name in new[] { "label", "type" })
        {
          if (site[name] is { } value)
          {
            one[name] = value.DeepClone();
          }
        }

        sites.Add(one);
      }

      if (sites.Count > 0)
      {
        fields["sites"] = sites;
      }

      workplaces.Add(new OwnerRecord("workplace", reader.GetString(0), fields));
    }

    return workplaces;
  }

  private static IEnumerable<OwnerRecord> Places(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, name, kind, latitude, longitude, radius_m, address, town, country FROM user_places
        WHERE COALESCE(state, 'active') = 'active' AND name IS NOT NULL AND latitude IS NOT NULL AND longitude IS NOT NULL ORDER BY id;
        """;
    using var reader = command.ExecuteReader();
    var places = new List<OwnerRecord>();
    while (reader.Read())
    {
      var fields = new JsonObject { ["name"] = reader.GetString(1), ["type"] = reader.IsDBNull(2) ? "other" : reader.GetString(2) };
      Location(fields, reader, 3);
      Text(fields, "address", reader, 6);
      Text(fields, "town", reader, 7);
      if (!reader.IsDBNull(8) && reader.GetString(8) is { Length: 2 } country)
      {
        fields["country"] = country.ToUpperInvariant();
      }

      places.Add(new OwnerRecord("place", reader.GetString(0), fields));
    }

    return places;
  }

  private static void Text(JsonObject fields, string name, SqliteDataReader reader, int column)
  {
    if (!reader.IsDBNull(column))
    {
      fields[name] = reader.GetString(column);
    }
  }

  private static void Location(JsonObject fields, SqliteDataReader reader, int latitude)
  {
    if (reader.IsDBNull(latitude) || reader.IsDBNull(latitude + 1))
    {
      return;
    }

    var location = new JsonObject { ["lat"] = reader.GetDouble(latitude), ["lon"] = reader.GetDouble(latitude + 1) };
    if (!reader.IsDBNull(latitude + 2))
    {
      location["radiusM"] = reader.GetDouble(latitude + 2);
    }

    fields["location"] = location;
  }
}

/// <summary>The trips and stays Photos found, as claims.</summary>
internal static class FoundFacts
{
  private const double TripConfidence = 0.9;

  /// <summary>The trips as the photos that show tell them: a stored trip holds what hidden photos said too, and a trip of only hidden photos is not told.</summary>
  public static IReadOnlyList<ClaimDraft> Trips(SqliteConnection connection, IReadOnlyDictionary<string, ShownTrip> shown)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, title, first_day, last_day, countries, places FROM trips ORDER BY id;";
    using var reader = command.ExecuteReader();
    var trips = new List<ClaimDraft>();
    while (reader.Read())
    {
      if (!shown.TryGetValue(reader.GetString(0), out var trip))
      {
        continue;
      }

      var (first, last) = (reader.GetString(2), reader.GetString(3));
      var title = trip.Told?.Title ?? reader.GetString(1);
      if (string.IsNullOrWhiteSpace(title))
      {
        continue;
      }

      var countries = trip.Told?.Countries.ToArray() ?? Strings(reader.GetString(4)).ToArray();
      var places = trip.Told?.Places.ToArray() ?? Strings(reader.GetString(5)).ToArray();
      var fields = new JsonObject
      {
        ["title"] = title,
        ["firstDay"] = first,
        ["lastDay"] = last,
        ["countries"] = new JsonArray(countries.Where(code => code.Length == 2).Select(code => (JsonNode)code.ToUpperInvariant()).ToArray()),
        ["destinations"] = new JsonArray(places.Select(place => Destination(connection, place)).OfType<JsonNode>().ToArray()),
      };
      trips.Add(new ClaimDraft(string.Empty, reader.GetString(0), "trip", TripConfidence, "rule:photos-trip/1", Day(first), Day(last), fields));
    }

    return trips;
  }

  public static IReadOnlyList<ClaimDraft> Stays(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, arrival_utc, departure_utc, latitude, longitude, radius_m, name, zone_name FROM stays ORDER BY id;";
    using var reader = command.ExecuteReader();
    var stays = new List<ClaimDraft>();
    while (reader.Read())
    {
      var (arrival, departure) = (Utc(reader.GetString(1)), Utc(reader.GetString(2)));
      var location = new JsonObject { ["lat"] = reader.GetDouble(3), ["lon"] = reader.GetDouble(4) };
      if (!reader.IsDBNull(5) && reader.GetInt32(5) > 0)
      {
        location["radiusM"] = reader.GetInt32(5);
      }

      var fields = new JsonObject { ["arrival"] = Corrections.UtcText(arrival), ["departure"] = Corrections.UtcText(departure), ["location"] = location };
      if (!reader.IsDBNull(6) && !string.IsNullOrWhiteSpace(reader.GetString(6)))
      {
        fields["name"] = reader.GetString(6);
      }

      if (!reader.IsDBNull(7))
      {
        fields["timeZone"] = reader.GetString(7);
      }

      stays.Add(new ClaimDraft(arrival.ToString("yyyy-MM", CultureInfo.InvariantCulture), reader.GetString(0), "stay", 0.8, "rule:photos-stay/1", arrival, departure, fields));
    }

    return stays;
  }

  /// <summary>A place of a trip as a destination: the owner's own place or one found, by its name.</summary>
  private static JsonObject? Destination(SqliteConnection connection, string placeId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT name, town, country FROM user_places WHERE id = $id
        UNION ALL
        SELECT name, town, country_code FROM places WHERE id = $id
        LIMIT 1;
        """;
    command.Parameters.AddWithValue("$id", placeId);
    using var reader = command.ExecuteReader();
    if (!reader.Read() || reader.IsDBNull(0))
    {
      return null;
    }

    var destination = new JsonObject { ["name"] = reader.GetString(0) };
    if (!reader.IsDBNull(1))
    {
      destination["town"] = reader.GetString(1);
    }

    if (!reader.IsDBNull(2) && reader.GetString(2) is { Length: 2 } country)
    {
      destination["country"] = country.ToUpperInvariant();
    }

    return destination;
  }

  private static IEnumerable<string> Strings(string json)
    => JsonNode.Parse(json)!.AsArray().Select(node => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?["name"]?.GetValue<string>()).OfType<string>();

  private static DateTimeOffset Day(string day) => DateTimeOffset.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

  private static DateTimeOffset Utc(string time) => DateTimeOffset.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}
