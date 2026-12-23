using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar.People;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>A relationship link as stored: "A is B's kind".</summary>
/// <param name="SetAt">When the link was set: the order of its change in the library history.</param>
internal sealed record StoredLink(string A, string B, string Kind, string How, long SetAt = 0);

/// <summary>A physical place (home, cabin, school, etc.) with its per-person stays, as stored.</summary>
internal sealed record StoredHome(string Id, string Kind, string? Label, double? Latitude, double? Longitude, double? RadiusM, IReadOnlyList<StoredHomeStay> Stays);

internal sealed record StoredHomeStay(string Id, string HomeId, string PersonId, string? From, string? To);

internal sealed record StoredDate(string Id, string PersonId, string Kind, string Date, string? Label, string? WithPersonId);

internal sealed record StoredStint(string Id, string WorkplaceId, string PersonId, string? From, string? To);

internal sealed record StoredWorkplace(string Id, string? Name, string? Type, IReadOnlyList<StoredSite> Sites, IReadOnlyList<StoredStint> Stints);

internal sealed record StoredSite(string Id, double? Latitude, double? Longitude, double? RadiusM, string? Label, string? Kind);

/// <summary>
/// The person registry as the people queries read it: relationships, rejected suggestions, circles,
/// other names, dates, homes and workplaces. Only live rows: undone creations and removed records
/// are left out.
/// </summary>
internal sealed class PeopleRegistry
{
  private PeopleRegistry()
  {
  }

  public List<StoredLink> Links { get; } = new();

  public List<(string A, string B, string Kind)> LinkRejections { get; } = new();

  /// <summary>The offers of found circles the user said no to, by person: (person id, "type|value").</summary>
  public HashSet<(string PersonId, string OfferKey)> OfferRejections { get; } = new();

  /// <summary>The pairs of persons the user said are not the same person, smaller id first.</summary>
  public HashSet<(string Low, string High)> SameRejections { get; } = new();

  public Dictionary<string, List<string>> Circles { get; } = new(StringComparer.Ordinal);

  public Dictionary<string, List<string>> Aliases { get; } = new(StringComparer.Ordinal);

  /// <summary>The records of each person in other apps, by person.</summary>
  public Dictionary<string, List<ContactRef>> Contacts { get; } = new(StringComparer.Ordinal);

  public List<StoredDate> Dates { get; } = new();

  public List<StoredHome> Homes { get; } = new();

  public List<(string HomeId, string PersonId)> HomeRejections { get; } = new();

  public List<StoredWorkplace> Workplaces { get; } = new();

  public string? Me { get; private set; }

  public static PeopleRegistry Read(SqliteConnection connection)
  {
    var registry = new PeopleRegistry { Me = PeopleInputs.ReadMe(connection) };
    Rows(connection, "SELECT l.person_a_id, l.person_b_id, l.kind, l.how, COALESCE(c.rowid, 0) FROM person_links AS l LEFT JOIN intent_changes AS c ON c.id = l.change_id ORDER BY l.person_low_id, l.person_high_id;", reader =>
        registry.Links.Add(new StoredLink(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4))));
    Rows(connection, "SELECT person_a_id, person_b_id, kind FROM person_link_rejections;", reader =>
        registry.LinkRejections.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2))));
    Rows(connection, "SELECT person_id, offer_key FROM person_offer_rejections;", reader =>
        registry.OfferRejections.Add((reader.GetString(0), reader.GetString(1))));
    Rows(connection, "SELECT person_low_id, person_high_id FROM person_same_rejections;", reader =>
        registry.SameRejections.Add((reader.GetString(0), reader.GetString(1))));
    Rows(connection, "SELECT person_id, circle_name FROM person_circles ORDER BY person_id, circle_key;", reader =>
        Add(registry.Circles, reader.GetString(0), reader.GetString(1)));
    Rows(connection, "SELECT person_id, alias FROM person_aliases ORDER BY person_id, alias_key;", reader =>
        Add(registry.Aliases, reader.GetString(0), reader.GetString(1)));
    Rows(connection, "SELECT person_id, contact_key, contact_ref FROM person_contacts ORDER BY person_id, contact_key;", reader =>
    {
      // A link whose key named no usable reference before references were kept whole holds {}: it links to nothing.
      var stored = reader.IsDBNull(2) ? null : reader.GetString(2);
      if (stored == "{}")
      {
        return;
      }

      if (StoredContactRef(stored) is not { } contactRef)
      {
        Console.Error.WriteLine($"The link of person {reader.GetString(0)} to {reader.GetString(1)} is left out: its reference cannot be read.");
      }
      else
      {
        var person = reader.GetString(0);
        if (!registry.Contacts.TryGetValue(person, out var list))
        {
          registry.Contacts[person] = list = new List<ContactRef>();
        }

        list.Add(contactRef);
      }
    });
    Rows(connection, "SELECT id, person_id, kind, date, label, with_person_id FROM person_dates ORDER BY date, id;", reader =>
        registry.Dates.Add(new StoredDate(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), Text(reader, 4), Text(reader, 5))));
    var stays = new Dictionary<string, List<StoredHomeStay>>(StringComparer.Ordinal);
    Rows(connection, "SELECT id, home_id, person_id, from_month, to_month FROM home_stays WHERE state = 'active' AND home_id IS NOT NULL AND person_id IS NOT NULL ORDER BY created_at, id;", reader =>
    {
      var homeId = reader.GetString(1);
      if (!stays.TryGetValue(homeId, out var list))
      {
        list = new List<StoredHomeStay>();
        stays[homeId] = list;
      }

      list.Add(new StoredHomeStay(reader.GetString(0), homeId, reader.GetString(2), Text(reader, 3), Text(reader, 4)));
    });
    Rows(connection, "SELECT id, kind, label, latitude, longitude, radius_m FROM homes WHERE state = 'active' ORDER BY created_at, id;", reader =>
        registry.Homes.Add(new StoredHome(
            reader.GetString(0),
            Text(reader, 1) ?? "home",
            Text(reader, 2),
            Real(reader, 3),
            Real(reader, 4),
            Real(reader, 5),
            stays.GetValueOrDefault(reader.GetString(0)) ?? new List<StoredHomeStay>())));
    Rows(connection, "SELECT home_id, person_id FROM person_home_rejections;", reader =>
        registry.HomeRejections.Add((reader.GetString(0), reader.GetString(1))));
    var sites = new Dictionary<string, List<StoredSite>>(StringComparer.Ordinal);
    Rows(connection, "SELECT id, workplace_id, latitude, longitude, radius_m, label, kind FROM workplace_sites WHERE state = 'active' AND workplace_id IS NOT NULL ORDER BY created_at, id;", reader =>
    {
      if (!sites.TryGetValue(reader.GetString(1), out var list))
      {
        list = new List<StoredSite>();
        sites[reader.GetString(1)] = list;
      }

      list.Add(new StoredSite(reader.GetString(0), Real(reader, 2), Real(reader, 3), Real(reader, 4), Text(reader, 5), Text(reader, 6)));
    });
    var stints = new Dictionary<string, List<StoredStint>>(StringComparer.Ordinal);
    Rows(connection, "SELECT id, workplace_id, person_id, from_month, to_month FROM workplace_stints WHERE state = 'active' AND workplace_id IS NOT NULL AND person_id IS NOT NULL ORDER BY created_at, id;", reader =>
    {
      if (!stints.TryGetValue(reader.GetString(1), out var list))
      {
        list = new List<StoredStint>();
        stints[reader.GetString(1)] = list;
      }

      list.Add(new StoredStint(reader.GetString(0), reader.GetString(1), reader.GetString(2), Text(reader, 3), Text(reader, 4)));
    });
    Rows(connection, "SELECT id, name, type FROM workplaces WHERE state = 'active' ORDER BY created_at, id;", reader =>
        registry.Workplaces.Add(new StoredWorkplace(
            reader.GetString(0),
            Text(reader, 1),
            Text(reader, 2),
            sites.GetValueOrDefault(reader.GetString(0)) ?? new List<StoredSite>(),
            stints.GetValueOrDefault(reader.GetString(0)) ?? new List<StoredStint>())));
    return registry;
  }

  /// <summary>The links as the people derivations read them, between persons the state numbers.</summary>
  public IReadOnlyList<PersonLink> PersonLinks(PeopleGeneration generation)
  {
    var links = new List<PersonLink>(Links.Count);
    foreach (var link in Links)
    {
      if (generation.PersonOrdinal(link.A) is var a and >= 0 && generation.PersonOrdinal(link.B) is var b and >= 0 && RelationshipKinds.TryParse(link.Kind, out var kind))
      {
        links.Add(new PersonLink(a, b, kind));
      }
    }

    return links;
  }

  /// <summary>The family links that contradict each other, the likeliest mistake first in each (the newest when tied).</summary>
  public IReadOnlyList<FamilyConflict> FamilyConflicts(PeopleGeneration generation)
  {
    var setAt = new Dictionary<PersonLink, long>();
    foreach (var link in Links)
    {
      if (generation.PersonOrdinal(link.A) is var a and >= 0 && generation.PersonOrdinal(link.B) is var b and >= 0 && RelationshipKinds.TryParse(link.Kind, out var kind))
      {
        setAt.TryAdd(new PersonLink(a, b, kind), link.SetAt);
      }
    }

    return Minnex.Photos.Sidecar.People.FamilyConflicts.Find(setAt.Keys, link => setAt[link]);
  }

  public RelationshipGraph Graph(PeopleGeneration generation) =>
      new(PersonLinks(generation), person => generation.Person(person)?.Active == true);

  public IReadOnlyList<HomeRecord> HomeRecords(PeopleGeneration generation, OrdinalTable homes)
  {
    var records = new List<HomeRecord>();
    foreach (var home in Homes)
    {
      if (home.Latitude is not { } latitude || home.Longitude is not { } longitude)
      {
        continue;
      }

      var liveStays = home.Stays
          .Select(stay => (Person: generation.PersonOrdinal(stay.PersonId), stay))
          .Where(entry => entry.Person >= 0)
          .Select(entry => new HomeStay(entry.Person, entry.stay.From, entry.stay.To))
          .ToList();
      if (liveStays.Count == 0)
      {
        continue;
      }

      var kind = home.Kind switch { "cabin" => HomeKind.Cabin, "work" => HomeKind.Work, "school" => HomeKind.School, "other" => HomeKind.Other, _ => HomeKind.Home };
      records.Add(new HomeRecord(
          homes.OrdinalOf(home.Id),
          kind,
          latitude,
          longitude,
          home.RadiusM ?? HomeRecord.DefaultRadius(kind),
          liveStays));
    }

    return records;
  }

  private static void Add(Dictionary<string, List<string>> map, string key, string value)
  {
    if (!map.TryGetValue(key, out var list))
    {
      list = new List<string>();
      map[key] = list;
    }

    list.Add(value);
  }

  private static void Rows(SqliteConnection connection, string sql, Action<SqliteDataReader> row)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      row(reader);
    }
  }

  private static string? Text(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

  /// <summary>The reference a link keeps; null for none, text that is not JSON, or JSON that is no reference.</summary>
  private static ContactRef? StoredContactRef(string? stored)
  {
    try
    {
      return stored is null ? null : ContactRef.FromJson(JsonNode.Parse(stored));
    }
    catch (System.Text.Json.JsonException)
    {
      return null;
    }
  }

  private static double? Real(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);
}
