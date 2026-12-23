using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The People dimension (engine contract 3.5 <c>person</c>): one value per person who is in at least
/// one minnex item (by a face, a face region or a name without a box), most photographed first, and
/// "Nobody named" for the minnex items with nobody. A hidden person's value is flagged hidden, so the
/// facet index veils the minnex items that hold it everywhere but on the person's own page, and no
/// filter, count or suggestion lists it.
/// </summary>
internal sealed class PersonFacetSource : IFacetSource
{
  public const string DimensionKey = "person";
  public const string NobodyNodeId = "person:none";

  /// <summary>How many minnex items a fill reads one by one before it reads the whole table.</summary>
  private const int WholeTableFrom = 5_000;

  private static readonly FacetDimensionDefinition Definition = new(
      DimensionKey,
      "People",
      "Person",
      FacetDimensionKind.Flat,
      FacetDimensionOptions.MultiValued | FacetDimensionOptions.HiddenValuesVeilItems,
      FacetPresentation.Faces);

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[] { Definition };

  public static string NodeId(string personId) => "person:" + personId;

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(batch);
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);
    var persons = ReadPersons(connection);
    var rank = 0L;
    foreach (var person in persons)
    {
      batch.UpsertNode(DimensionKey, new FacetNodeSpec(NodeId(person.Id), person.Name, Order: rank++, Flags: person.Hidden ? FacetNodeFlags.Hidden : FacetNodeFlags.None));
    }

    batch.UpsertNode(DimensionKey, new FacetNodeSpec(NobodyNodeId, "Nobody named", Order: long.MaxValue, Flags: FacetNodeFlags.Missing));
    var shown = persons.Select(person => person.Id).ToHashSet(StringComparer.Ordinal);
    var people = ReadItemPeople(connection, items);
    foreach (var item in items)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var leaves = people.TryGetValue(item.MinnexItemId, out var list)
          ? list.Where(shown.Contains).Select(NodeId).ToArray()
          : Array.Empty<string>();
      batch.SetLeaves(item.Ordinal, DimensionKey, leaves.Length == 0 ? new[] { NobodyNodeId } : leaves);
    }
  }

  private sealed record Person(string Id, string Name, bool Hidden);

  /// <summary>
  /// Active persons who are in a minnex item still in the library, most minnex items first, then by name. A pet is in the
  /// people of its photos too, and has its value in the Pets filter (<see cref="PetFacetSource"/>), not here.
  /// </summary>
  private static List<Person> ReadPersons(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT p.id, COALESCE(p.name, ''), COALESCE(p.hidden, 0), counts.items
        FROM persons AS p
        JOIN (SELECT ip.person_id, COUNT(*) AS items FROM item_people AS ip
              JOIN minnex_items AS m ON m.id = ip.minnex_item_id AND m.state = 'active'
              GROUP BY ip.person_id) AS counts ON counts.person_id = p.id
        WHERE p.state = 'active' AND p.merged_into_person_id IS NULL AND p.kind IS NULL
        ORDER BY counts.items DESC, p.name, p.id;
        """;
    var persons = new List<Person>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      persons.Add(new Person(reader.GetString(0), reader.GetString(1), reader.GetInt64(2) == 1));
    }

    return persons;
  }

  private static Dictionary<string, List<string>> ReadItemPeople(SqliteConnection connection, IReadOnlyList<FacetItem> items)
  {
    using var command = connection.CreateCommand();
    if (items.Count >= WholeTableFrom)
    {
      command.CommandText = "SELECT minnex_item_id, person_id FROM item_people ORDER BY minnex_item_id, person_id;";
    }
    else
    {
      command.CommandText = """
          SELECT minnex_item_id, person_id FROM item_people
          WHERE minnex_item_id IN (SELECT value FROM json_each($items))
          ORDER BY minnex_item_id, person_id;
          """;
      command.Parameters.AddWithValue("$items", System.Text.Json.JsonSerializer.Serialize(items.Select(item => item.MinnexItemId)));
    }

    var people = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (!people.TryGetValue(reader.GetString(0), out var list))
      {
        list = new List<string>();
        people[reader.GetString(0)] = list;
      }

      list.Add(reader.GetString(1));
    }

    return people;
  }

  public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"facet source {DimensionKey}");
}
