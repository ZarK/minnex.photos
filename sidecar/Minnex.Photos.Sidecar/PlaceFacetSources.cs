using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The place filter dimensions and the ids of their fixed rows.</summary>
internal static class PlaceFacetSources
{
  public const string PlaceKey = "place";
  public const string HomeKey = "home";

  /// <summary>The dimensions the place stages change.</summary>
  public static readonly IReadOnlyList<string> Dimensions = [PlaceKey, HomeKey];

  public const string NoPlaceYet = "place:none";
  public const string UnnamedAreas = "place:unnamed";
  public const string SomewhereElse = "home:elsewhere";

  public static string PlaceNode(string placeId) => $"place:{placeId}";

  public static string HomeNode(string targetKind, string targetId) =>
      targetKind == PlaceRecords.HomeTarget ? $"home:home:{targetId}" : $"home:site:{targetId}";

  internal static IReadOnlyList<List<T>> Chunks<T>(IEnumerable<T> values, int size) =>
      values.Chunk(size).Select(chunk => chunk.ToList()).ToArray();
}

/// <summary>
/// The Places filter: country, county or region, town (only when it holds two or more places),
/// place. Places under a town node are labelled without the town part; a town's only place keeps
/// its whole name under the county. Unnamed areas sit under "Unnamed areas"; a minnex item without a
/// position of their own that a rough sort gave an area sits in the row of that area under "Placed
/// roughly" (<see cref="RoughPlaces"/>), and the others without a position of their own are in "No
/// place yet": an item placed only by inference counts there too, as the Places filter does not
/// list inferred places.
/// </summary>
internal sealed class PlaceFacetSource : IFacetSource
{
  private const int ChunkSize = 2_000;

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } =
  [
    new FacetDimensionDefinition(PlaceFacetSources.PlaceKey, "Places", "Place", FacetDimensionKind.Hierarchy),
  ];

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    const string dimension = PlaceFacetSources.PlaceKey;
    var leaves = new Dictionary<int, string>(items.Count);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT wanted.value, place.place_id
        FROM json_each($ids) AS wanted
        INNER JOIN item_places AS place ON place.minnex_item_id = wanted.value
        WHERE place.own_position = 1 AND place.place_id IS NOT NULL;
        """;
    var ids = command.Parameters.Add("$ids", SqliteType.Text);
    var ordinals = items.GroupBy(item => item.MinnexItemId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Select(item => item.Ordinal).ToArray(), StringComparer.Ordinal);
    foreach (var chunk in PlaceFacetSources.Chunks(ordinals.Keys, ChunkSize))
    {
      cancellationToken.ThrowIfCancellationRequested();
      ids.Value = JsonSerializer.Serialize(chunk);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        foreach (var ordinal in ordinals[reader.GetString(0)])
        {
          leaves[ordinal] = reader.GetString(1);
        }
      }
    }

    var places = PlaceTree.Load(connection, leaves.Values.Distinct(StringComparer.Ordinal).ToArray());
    var nodes = places.Nodes(connection);
    // An item without a named place of its own that a rough sort gave an area is in the row of that area (RoughPlaces).
    var unnamed = items.Where(item => !(leaves.TryGetValue(item.Ordinal, out var placeId) && places.Find(placeId) is not null)).Select(item => item.MinnexItemId).ToArray();
    var areas = RoughPlaces.Of(connection, unnamed);
    batch.UpsertNode(dimension, new FacetNodeSpec(RoughPlaces.FacetGroup, "Placed roughly", Order: long.MaxValue - 2));
    foreach (var area in areas.Values.DistinctBy(area => area.FacetNode, StringComparer.Ordinal))
    {
      batch.UpsertNode(dimension, new FacetNodeSpec(area.FacetNode, area.Name, RoughPlaces.FacetGroup));
    }

    batch.UpsertNode(dimension, new FacetNodeSpec(PlaceFacetSources.UnnamedAreas, PlaceNamer.UnnamedCountry, Order: long.MaxValue - 1));
    batch.UpsertNode(dimension, new FacetNodeSpec(PlaceFacetSources.NoPlaceYet, "No place yet", Order: long.MaxValue, Flags: FacetNodeFlags.Missing));
    foreach (var node in nodes)
    {
      batch.UpsertNode(dimension, node);
    }

    foreach (var item in items)
    {
      // A place without a record (a place id nothing named yet) cannot be a row: the item has no place yet.
      batch.SetLeaves(item.Ordinal, dimension, [leaves.TryGetValue(item.Ordinal, out var placeId) && places.Find(placeId) is not null
          ? PlaceFacetSources.PlaceNode(placeId)
          : areas.TryGetValue(item.MinnexItemId, out var area) ? area.FacetNode : PlaceFacetSources.NoPlaceYet]);
    }
  }
}

/// <summary>
/// The place records above a set of places, and the rows of the Places filter that show them: a
/// town gets its own row only when two or more of its places have photos.
/// </summary>
internal sealed class PlaceTree
{
  private readonly Dictionary<string, PlaceRow> rows;
  private readonly IReadOnlyList<string> leaves;

  private PlaceTree(Dictionary<string, PlaceRow> rows, IReadOnlyList<string> leaves)
  {
    this.rows = rows;
    this.leaves = leaves;
  }

  internal sealed record PlaceRow(string Id, string Level, string Label, string Name, string? ParentId, string Country, string? CountryCode, string? Town);

  public PlaceRow? Find(string id) => rows.GetValueOrDefault(id);

  /// <summary>Reads the given places and every place above them.</summary>
  public static PlaceTree Load(SqliteConnection connection, IReadOnlyList<string> placeIds)
  {
    var rows = new Dictionary<string, PlaceRow>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = """
        WITH RECURSIVE chain(id) AS (
            SELECT value FROM json_each($ids)
            UNION
            SELECT places.parent_id FROM places INNER JOIN chain ON places.id = chain.id WHERE places.parent_id IS NOT NULL
        )
        SELECT places.id, places.level, places.label, places.name, places.parent_id, places.country, places.country_code, places.town
        FROM chain INNER JOIN places ON places.id = chain.id;
        """;
    var ids = command.Parameters.Add("$ids", SqliteType.Text);
    foreach (var chunk in PlaceFacetSources.Chunks(placeIds, 2_000))
    {
      ids.Value = JsonSerializer.Serialize(chunk);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        rows[reader.GetString(0)] = new PlaceRow(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7));
      }
    }

    return new PlaceTree(rows, placeIds);
  }

  /// <summary>The town a place belongs to: the place itself when it is a town, else the town above it.</summary>
  public PlaceRow? TownOf(PlaceRow place)
  {
    if (place.Level == PlaceLevels.Town)
    {
      return place;
    }

    return place.ParentId is { } parent && rows.TryGetValue(parent, out var above) && above.Level == PlaceLevels.Town ? above : null;
  }

  /// <summary>The county or region a place lies in: the place itself when it is one, else the nearest one above it.</summary>
  public PlaceRow? CountyOf(PlaceRow place)
  {
    for (PlaceRow? at = place; at is not null; at = at.ParentId is { } parent ? rows.GetValueOrDefault(parent) : null)
    {
      if (at.Level == PlaceLevels.County)
      {
        return at;
      }
    }

    return null;
  }

  /// <summary>
  /// The filter rows for the places and everything above them, parents before children. Towns are
  /// counted in the library: the places with photos of their own that name the town or sit under it.
  /// </summary>
  public IReadOnlyList<FacetNodeSpec> Nodes(SqliteConnection connection)
  {
    var towns = leaves.Select(id => rows.GetValueOrDefault(id)).OfType<PlaceRow>().Select(TownOf).OfType<PlaceRow>().DistinctBy(town => town.Id).ToArray();
    var townPlaces = new Dictionary<string, List<string>>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      // One probe per place of the town, not a pass over every photo of a large town.
      command.CommandText = """
          SELECT place.id
          FROM places AS place
          WHERE (place.id = $town OR place.parent_id = $town)
            AND EXISTS (SELECT 1 FROM item_places AS item WHERE item.place_id = place.id AND item.own_position = 1);
          """;
      var town = command.Parameters.Add("$town", SqliteType.Text);
      foreach (var row in towns)
      {
        town.Value = row.Id;
        var list = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          list.Add(reader.GetString(0));
        }

        townPlaces[row.Id] = list;
      }
    }

    // The places of a town with its own row move under it, including places of other items.
    var wanted = new HashSet<string>(leaves, StringComparer.Ordinal);
    foreach (var (townId, placeIds) in townPlaces)
    {
      if (placeIds.Count >= 2)
      {
        wanted.UnionWith(placeIds);
      }
    }

    var missing = wanted.Where(id => !rows.ContainsKey(id)).ToArray();
    if (missing.Length > 0)
    {
      foreach (var (id, row) in Load(connection, missing).rows)
      {
        rows.TryAdd(id, row);
      }
    }

    bool TownHasRow(PlaceRow town) => townPlaces.TryGetValue(town.Id, out var list) && list.Count >= 2;

    var result = new List<FacetNodeSpec>();
    var added = new HashSet<string>(StringComparer.Ordinal);
    void Add(FacetNodeSpec spec)
    {
      if (added.Add(spec.Id))
      {
        result.Add(spec);
      }
    }

    // A place's row sits under its town row, else under its county or region, else its country.
    string? ParentRow(PlaceRow place)
    {
      if (place.Level == PlaceLevels.UnnamedArea)
      {
        return PlaceFacetSources.UnnamedAreas;
      }

      var parentId = place.ParentId;
      while (parentId is not null && rows.TryGetValue(parentId, out var parent))
      {
        if (parent.Level != PlaceLevels.Town || TownHasRow(parent))
        {
          AddChain(parent);
          return PlaceFacetSources.PlaceNode(parent.Id);
        }

        parentId = parent.ParentId;
      }

      return null;
    }

    void AddChain(PlaceRow place)
    {
      if (added.Contains(PlaceFacetSources.PlaceNode(place.Id)))
      {
        return;
      }

      var parent = ParentRow(place);
      var underTown = parent is not null && rows.TryGetValue(parent["place:".Length..], out var parentRow) && parentRow.Level == PlaceLevels.Town;
      var label = place.Level switch
      {
        PlaceLevels.Country or PlaceLevels.County => place.Label,
        PlaceLevels.Town when TownHasRow(place) => place.Label,
        _ => underTown ? place.Label : place.Name,
      };
      Add(new FacetNodeSpec(PlaceFacetSources.PlaceNode(place.Id), label, parent));
    }

    foreach (var id in wanted.Order(StringComparer.Ordinal))
    {
      if (rows.TryGetValue(id, out var place))
      {
        AddChain(place);
      }
    }

    return result;
  }
}

/// <summary>
/// The Whose place filter: one group per workplace and per owner and kind of home records, one row
/// per home record or workplace place with its period, and "Somewhere else" for minnex items with
/// a position of their own and a capture time that are at no place. An item at two places has both.
/// </summary>
internal sealed class HomeFacetSource : IFacetSource
{
  private const int ChunkSize = 2_000;

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } =
  [
    new FacetDimensionDefinition(PlaceFacetSources.HomeKey, "Whose place", "Whose place", FacetDimensionKind.Hierarchy, FacetDimensionOptions.MultiValued),
  ];

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    const string dimension = PlaceFacetSources.HomeKey;
    var entries = WhosePlaceLabels.Load(connection);
    batch.UpsertNode(dimension, new FacetNodeSpec(PlaceFacetSources.SomewhereElse, "Somewhere else", Order: long.MaxValue, Flags: FacetNodeFlags.Missing));
    foreach (var group in entries.Values.GroupBy(entry => entry.GroupId, StringComparer.Ordinal))
    {
      var first = group.MinBy(entry => entry.Order)!;
      batch.UpsertNode(dimension, new FacetNodeSpec(group.Key, first.GroupLabel, Order: first.Mine ? -1 : first.Order));
      foreach (var entry in group)
      {
        batch.UpsertNode(dimension, new FacetNodeSpec(PlaceFacetSources.HomeNode(entry.TargetKind, entry.TargetId), entry.RowLabel, group.Key, entry.Order, entry.Period));
      }
    }

    var ordinals = items.GroupBy(item => item.MinnexItemId, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Select(item => item.Ordinal).ToArray(), StringComparer.Ordinal);
    var leaves = new Dictionary<int, List<string>>();
    var elsewhere = new HashSet<int>();
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT wanted.value, at.target_kind, at.target_id, place.own_position, mi.captured_at IS NOT NULL OR time.minnex_item_id IS NOT NULL
        FROM json_each($ids) AS wanted
        INNER JOIN minnex_items AS mi ON mi.id = wanted.value
        LEFT JOIN item_places AS place ON place.minnex_item_id = wanted.value
        LEFT JOIN item_capture_time_intent AS time ON time.minnex_item_id = wanted.value
        LEFT JOIN item_at_places AS at ON at.minnex_item_id = wanted.value
        ORDER BY wanted.value, at.seq;
        """;
    var ids = command.Parameters.Add("$ids", SqliteType.Text);
    foreach (var chunk in PlaceFacetSources.Chunks(ordinals.Keys, ChunkSize))
    {
      cancellationToken.ThrowIfCancellationRequested();
      ids.Value = JsonSerializer.Serialize(chunk);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        foreach (var ordinal in ordinals[reader.GetString(0)])
        {
          if (!reader.IsDBNull(1) && entries.TryGetValue(reader.GetString(2), out var entry))
          {
            if (!leaves.TryGetValue(ordinal, out var list))
            {
              list = [];
              leaves[ordinal] = list;
            }

            list.Add(PlaceFacetSources.HomeNode(entry.TargetKind, entry.TargetId));
          }
          else if (!reader.IsDBNull(3) && reader.GetInt64(3) == 1 && reader.GetInt64(4) == 1)
          {
            elsewhere.Add(ordinal);
          }
        }
      }
    }

    foreach (var item in items)
    {
      if (leaves.TryGetValue(item.Ordinal, out var list))
      {
        batch.SetLeaves(item.Ordinal, dimension, list);
      }
      else
      {
        batch.SetLeaves(item.Ordinal, dimension, elsewhere.Contains(item.Ordinal) ? [PlaceFacetSources.SomewhereElse] : []);
      }
    }
  }
}
