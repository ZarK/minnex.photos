using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The Pets dimension: a pet's value is a node under the node of its species, for each pet with a photo the user put
/// with it or one whose animal the engine matched with it (<c>pet_photo_members</c>). Choosing a species chooses every pet of it. A hidden pet's value is flagged hidden, so the facet index
/// veils the minnex items that hold it everywhere but on the pet's own page, as a hidden person's. A pet without
/// photos, a pet made a person and a species no pet with photos is of have no value: a fill takes away the ones an
/// earlier fill made (<see cref="FacetIndexBatch.RemoveNodeIfPresent"/>).
/// </summary>
internal sealed class PetFacetSource : IFacetSource
{
  public const string DimensionKey = "pet";

  /// <summary>How many minnex items a fill reads one by one before it reads the whole table.</summary>
  private const int WholeTableFrom = 5_000;

  private static readonly FacetDimensionDefinition Definition = new(
      DimensionKey,
      "Pets",
      "Pet",
      FacetDimensionKind.Hierarchy,
      FacetDimensionOptions.MultiValued | FacetDimensionOptions.HiddenValuesVeilItems | FacetDimensionOptions.CollapsedByDefault);

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[] { Definition };

  public static string NodeId(string petId) => "pet:" + petId;

  public static string SpeciesNodeId(string species) => "pet:species:" + species;

  /// <summary>The species a pet is filed under: the one it has, else "other".</summary>
  public static string SpeciesOf(string? species) => string.IsNullOrEmpty(species) ? PetSpecies.Other : species;

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(batch);
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);
    var pets = ReadPets(connection);
    var species = new HashSet<string>(StringComparer.Ordinal);
    var rank = 0L;
    foreach (var pet in pets)
    {
      var group = SpeciesOf(pet.Species);
      if (species.Add(group))
      {
        var listed = Array.IndexOf(PetSpecies.Listed, group);
        batch.UpsertNode(DimensionKey, new FacetNodeSpec(SpeciesNodeId(group), PetSpecies.Label(group), Order: listed < 0 ? PetSpecies.Listed.Length : listed));
      }

      batch.UpsertNode(DimensionKey, new FacetNodeSpec(NodeId(pet.Id), pet.Name, SpeciesNodeId(group), rank++, Flags: pet.Hidden ? FacetNodeFlags.Hidden : FacetNodeFlags.None));
    }

    var shown = pets.Select(pet => pet.Id).ToHashSet(StringComparer.Ordinal);
    var (formerPets, formerSpecies) = ReadFormer(connection);
    foreach (var petId in formerPets.Where(id => !shown.Contains(id)))
    {
      batch.RemoveNodeIfPresent(DimensionKey, NodeId(petId));
    }

    foreach (var key in formerSpecies.Concat(PetSpecies.Listed).Select(SpeciesOf).Where(key => !species.Contains(key)).Distinct(StringComparer.Ordinal))
    {
      batch.RemoveNodeIfPresent(DimensionKey, SpeciesNodeId(key));
    }

    var photos = ReadPhotos(connection, items);
    foreach (var item in items)
    {
      cancellationToken.ThrowIfCancellationRequested();
      batch.SetLeaves(
          item.Ordinal,
          DimensionKey,
          photos.TryGetValue(item.MinnexItemId, out var list) ? list.Where(shown.Contains).Select(NodeId).ToArray() : Array.Empty<string>());
    }
  }

  private sealed record Pet(string Id, string Name, string? Species, bool Hidden);

  /// <summary>Active pets with a photo still in the library, most photos first, then by name.</summary>
  private static List<Pet> ReadPets(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT p.id, COALESCE(p.name, ''), p.species, COALESCE(p.hidden, 0), counts.items
        FROM persons AS p
        JOIN (SELECT pp.pet_id, COUNT(*) AS items FROM pet_photo_members AS pp
              JOIN minnex_items AS m ON m.id = pp.minnex_item_id AND m.state = 'active'
              GROUP BY pp.pet_id) AS counts ON counts.pet_id = p.id
        WHERE p.kind = 'pet' AND p.state = 'active' AND p.merged_into_person_id IS NULL
        ORDER BY counts.items DESC, p.name, p.id;
        """;
    var pets = new List<Pet>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      pets.Add(new Pet(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3) == 1));
    }

    return pets;
  }

  /// <summary>
  /// Every person who may have a value of an earlier fill (a pet, or one with photos put with them as a pet), and every
  /// species a pet is or was of (the species changes the user made), each once: what a fill may have to take away.
  /// </summary>
  private static (List<string> Pets, List<string> Species) ReadFormer(SqliteConnection connection)
  {
    var pets = new List<string>();
    var species = new List<string>();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT pet_id FROM pet_photo_members UNION SELECT id FROM persons WHERE kind = 'pet';
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        pets.Add(reader.GetString(0));
      }
    }

    // The species changes of those persons only, each a seek on the changes by target.
    command.CommandText = """
        SELECT species FROM persons WHERE kind = 'pet' AND species IS NOT NULL
        UNION SELECT json_extract(c.before, '$') FROM json_each($pets) AS p JOIN intent_changes AS c
              ON c.target_kind = 'person' AND c.target_id = p.value AND c.field = 'species' WHERE json_type(c.before) = 'text'
        UNION SELECT json_extract(c.after, '$') FROM json_each($pets) AS p JOIN intent_changes AS c
              ON c.target_kind = 'person' AND c.target_id = p.value AND c.field = 'species' WHERE json_type(c.after) = 'text';
        """;
    command.Parameters.AddWithValue("$pets", JsonSerializer.Serialize(pets));
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        species.Add(reader.GetString(0));
      }
    }

    return (pets, species);
  }

  private static Dictionary<string, List<string>> ReadPhotos(SqliteConnection connection, IReadOnlyList<FacetItem> items)
  {
    using var command = connection.CreateCommand();
    if (items.Count >= WholeTableFrom)
    {
      command.CommandText = "SELECT minnex_item_id, pet_id FROM pet_photo_members ORDER BY minnex_item_id, pet_id;";
    }
    else
    {
      command.CommandText = """
          SELECT minnex_item_id, pet_id FROM pet_photo_members
          WHERE minnex_item_id IN (SELECT value FROM json_each($items))
          ORDER BY minnex_item_id, pet_id;
          """;
      command.Parameters.AddWithValue("$items", JsonSerializer.Serialize(items.Select(item => item.MinnexItemId)));
    }

    var photos = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (!photos.TryGetValue(reader.GetString(0), out var list))
      {
        list = new List<string>();
        photos[reader.GetString(0)] = list;
      }

      list.Add(reader.GetString(1));
    }

    return photos;
  }

  public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"facet source {DimensionKey}");
}
