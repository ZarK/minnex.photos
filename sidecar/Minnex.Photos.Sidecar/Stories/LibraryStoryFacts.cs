using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// What the library's places and people features know about minnex items, as the stories read it: the
/// named places of an item (finest first, up to its town), its country, whose place it was taken at
/// (the label of the first home or workplace place it is at, as the photo view shows it), the place it
/// was inferred to be at, and the people in it. Hidden people, people merged into another and pets are left out: a
/// pet is in a photo by the user's hand (<c>pet_photos</c>), never by a face, and the stories tell people only. A
/// person just made a pet keeps their faces' rows until the next face pass, and is no longer told.
/// </summary>
internal sealed class LibraryStoryFacts : IStoryItemFacts
{
  private const int ChunkSize = 2_000;

  /// <summary>Above this many items the facts are read from the whole tables at once instead of by id, a few thousand at a time.</summary>
  private const int WholeTables = 20_000;

  private sealed record PlaceRow(string Name, string Level, string Kind, string? ParentId, string? Town, string? County, string? CountryCode);

  public void Load(SqliteConnection connection, IReadOnlyList<StoryItem> items, StoryItemFacts?[] facts, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);
    ArgumentNullException.ThrowIfNull(facts);
    if (items.Count == 0)
    {
      return;
    }

    var places = Exists(connection, "places") ? Places(connection) : new Dictionary<string, PlaceRow>(StringComparer.Ordinal);
    var hasItemPlaces = Exists(connection, "item_places");
    var hasInferred = Exists(connection, "item_inferred_places");
    var hasAtPlaces = Exists(connection, "item_at_places");
    IReadOnlyDictionary<string, WhosePlaceEntry>? labels = null;
    var hasPeople = Exists(connection, "item_people") && Exists(connection, "persons");
    var indexOf = new Dictionary<string, int>(items.Count, StringComparer.Ordinal);
    for (var index = 0; index < items.Count; index++)
    {
      indexOf[items[index].Id] = index;
    }

    var whole = items.Count > WholeTables;
    var size = whole ? items.Count : ChunkSize;
    for (var start = 0; start < items.Count; start += size)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var ids = whole ? "[]" : JsonSerializer.Serialize(Enumerable.Range(start, Math.Min(size, items.Count - start)).Select(index => items[index].Id));
      string Of(string column) => whole ? string.Empty : $" AND {column} IN (SELECT value FROM json_each($ids))";
      var placeOf = new Dictionary<string, string>(StringComparer.Ordinal);
      if (hasItemPlaces)
      {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT minnex_item_id, place_id FROM item_places WHERE place_id IS NOT NULL{Of("minnex_item_id")};";
        command.Parameters.AddWithValue("$ids", ids);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          placeOf[reader.GetString(0)] = reader.GetString(1);
        }
      }

      var inferredOf = new Dictionary<string, InferredPlace>(StringComparer.Ordinal);
      if (hasInferred)
      {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT i.minnex_item_id, i.latitude, i.longitude, i.how, source.ordinal, i.activity_id, i.visit_id, i.minutes_apart,
                   i.context_only, i.place_id, i.visit_name, i.stay_id, i.error_m, i.utc_offset_minutes
            FROM item_inferred_places AS i
            LEFT JOIN minnex_items AS source ON source.id = i.from_minnex_item_id
            {(whole ? string.Empty : "WHERE i.minnex_item_id IN (SELECT value FROM json_each($ids))")};
            """;
        command.Parameters.AddWithValue("$ids", ids);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          var id = reader.GetString(0);
          if (!indexOf.TryGetValue(id, out var at))
          {
            continue;
          }

          inferredOf[id] = new InferredPlace(
              items[at].Ordinal,
              new GeoPoint(reader.GetDouble(1), reader.GetDouble(2)),
              SourceOf(reader.GetString(3)),
              reader.IsDBNull(4) ? null : reader.GetInt64(4),
              reader.IsDBNull(5) ? null : reader.GetString(5),
              reader.IsDBNull(6) ? null : reader.GetString(6),
              reader.IsDBNull(7) ? null : reader.GetInt32(7),
              reader.GetInt64(8) != 0,
              reader.IsDBNull(9) ? null : reader.GetString(9),
              reader.IsDBNull(10) ? null : reader.GetString(10),
              reader.IsDBNull(11) ? null : reader.GetString(11),
              reader.IsDBNull(12) ? null : reader.GetInt32(12),
              reader.IsDBNull(13) ? null : reader.GetInt32(13));
        }
      }

      // Whose place: resolve by capture month and prefer a place where the user lived in that month ahead of
      // overlapping places, otherwise take the first in check order. The labels are read once when any item matches.
      var whoseOf = new Dictionary<string, (string TargetId, WhosePlaceResolved Shown, bool Inferred)>(StringComparer.Ordinal);
      if (hasAtPlaces)
      {
        var atPlaces = new List<(string Id, string Target, bool Inferred)>();
        using (var command = connection.CreateCommand())
        {
          command.CommandText = "SELECT minnex_item_id, target_id, inferred FROM item_at_places WHERE minnex_item_id IN (SELECT value FROM json_each($ids)) ORDER BY minnex_item_id, seq;";
          command.Parameters.AddWithValue("$ids", ids);
          using var reader = command.ExecuteReader();
          while (reader.Read())
          {
            atPlaces.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2) == 1));
          }
        }

        if (atPlaces.Count > 0)
        {
          labels ??= WhosePlaceLabels.Load(connection);
        }

        foreach (var (id, target, inferredAt) in atPlaces)
        {
          if (!labels!.TryGetValue(target, out var entry))
          {
            continue;
          }

          int? month = indexOf.TryGetValue(id, out var itemIdx) && items[itemIdx].Time.Local is { } local && (items[itemIdx].Time.HasDay || items[itemIdx].Time.IsRough)
              ? People.MonthNumber.Of(local)
              : null;
          var shown = entry.Resolve(month);
          if (!whoseOf.TryGetValue(id, out var current) || (!current.Shown.Mine && shown.Mine))
          {
            whoseOf[id] = (entry.TargetId, shown, inferredAt);
          }
        }
      }

      var peopleOf = new Dictionary<string, List<string>>(StringComparer.Ordinal);
      if (hasPeople)
      {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT ip.minnex_item_id, ip.person_id
            FROM item_people AS ip
            INNER JOIN persons AS p ON p.id = ip.person_id
            WHERE COALESCE(p.hidden, 0) = 0 AND COALESCE(p.state, 'active') = 'active' AND p.merged_into_person_id IS NULL AND p.kind IS NULL{Of("ip.minnex_item_id")}
            ORDER BY ip.minnex_item_id, ip.person_id;
            """;
        command.Parameters.AddWithValue("$ids", ids);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          var id = reader.GetString(0);
          if (!peopleOf.TryGetValue(id, out var list))
          {
            list = new List<string>();
            peopleOf[id] = list;
          }

          list.Add(reader.GetString(1));
        }
      }

      for (var index = start; index < Math.Min(items.Count, start + size); index++)
      {
        var id = items[index].Id;
        var place = placeOf.TryGetValue(id, out var placeId) && places.TryGetValue(placeId, out var row) ? row : null;
        inferredOf.TryGetValue(id, out var inferred);
        peopleOf.TryGetValue(id, out var people);
        var hasWhose = whoseOf.TryGetValue(id, out var at);
        if (place is null && inferred is null && people is null && !hasWhose)
        {
          continue;
        }

        facts[index] = new StoryItemFacts(
            PlaceIds: place is null ? null : Chain(places, placeId!),
            PlaceName: place?.Name,
            CountryCode: place?.CountryCode,
            WhosePlace: hasWhose ? at.Shown.Label : null,
            WhosePlaceBaseline: hasWhose && at.Shown.Baseline,
            WhosePlaceInferred: hasWhose && at.Inferred ? inferred?.How ?? InferredPlaceSource.Nearby : null,
            Inferred: inferred,
            InferredLocalName: inferred?.NamePlaceId is { } named && places.TryGetValue(named, out var local) && local.Kind != PlaceLevels.UnnamedArea ? local.Name : null,
            PersonIds: people,
            WhosePlaceTarget: hasWhose ? at.TargetId : null);
      }
    }
  }

  public TripPlace? Place(SqliteConnection connection, string placeId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    if (!Exists(connection, "places"))
    {
      return null;
    }

    using var command = connection.CreateCommand();
    command.CommandText = "SELECT name, kind, town, county, country_code FROM places WHERE id = $id;";
    command.Parameters.AddWithValue("$id", placeId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    var generated = reader.GetString(1) == PlaceLevels.UnnamedArea;
    return new TripPlace(
        reader.GetString(0),
        generated,
        generated || reader.IsDBNull(2) ? null : reader.GetString(2),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        generated || reader.IsDBNull(3) ? null : reader.GetString(3));
  }

  /// <summary>A place and the places it lies in, finest first, up to its town: counties and countries are not places a photo is "at".</summary>
  private static string[] Chain(Dictionary<string, PlaceRow> places, string placeId)
  {
    var chain = new List<string>(3);
    var current = placeId;
    while (current is not null && places.TryGetValue(current, out var row) && chain.Count < 8)
    {
      if (chain.Count > 0 && row.Level is PlaceLevels.County or PlaceLevels.Country)
      {
        break;
      }

      chain.Add(current);
      current = row.ParentId;
    }

    return chain.ToArray();
  }

  private static Dictionary<string, PlaceRow> Places(SqliteConnection connection)
  {
    var places = new Dictionary<string, PlaceRow>(StringComparer.Ordinal);
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, name, level, kind, parent_id, town, county, country_code FROM places;";
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      places[reader.GetString(0)] = new PlaceRow(
          reader.GetString(1),
          reader.GetString(2),
          reader.GetString(3),
          reader.IsDBNull(4) ? null : reader.GetString(4),
          reader.IsDBNull(5) ? null : reader.GetString(5),
          reader.IsDBNull(6) ? null : reader.GetString(6),
          reader.IsDBNull(7) ? null : reader.GetString(7));
    }

    return places;
  }

  private static InferredPlaceSource SourceOf(string how) => how switch
  {
    PlaceSources.Route => InferredPlaceSource.Route,
    PlaceSources.Copy => InferredPlaceSource.Copy,
    PlaceSources.Timeline => InferredPlaceSource.Timeline,
    PlaceSources.Visit => InferredPlaceSource.Visit,
    PlaceSources.CoarseTimeline => InferredPlaceSource.CoarseTimeline,
    _ => InferredPlaceSource.Nearby,
  };

  private static bool Exists(SqliteConnection connection, string table)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
    command.Parameters.AddWithValue("$name", table);
    return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
  }
}
