using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>
/// What a stop of a trip's way is called, from the places stored for its photos: the names every photo shows, Apple
/// Photos' names first where the setting says so, the same the day headers read. The stop takes the town most of its
/// photos are in, the local place most of those photos are at, and their county and country; an airport most of them
/// were named at, by its name. A stop whose photos have no named place has none, and the page looks its position up.
/// </summary>
internal static class TripStopPlaces
{
  /// <summary>The stored place of one photo: its finest place's local place, town, county and country, how it was named, and its town's point.</summary>
  internal sealed record PhotoPlace(string? LocalName, string? Town, string? County, string? Country, string? PlaceHow, double? TownLatitude, double? TownLongitude);

  public static Dictionary<string, PhotoPlace> Read(SqliteConnection connection, IEnumerable<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT ip.minnex_item_id, ip.place_how, p.level, p.label, p."local", p.town, p.county, p.country,
               CASE WHEN p.level = '{PlaceLevels.Town}' THEN p.latitude ELSE t.latitude END,
               CASE WHEN p.level = '{PlaceLevels.Town}' THEN p.longitude ELSE t.longitude END
        FROM item_places AS ip
        JOIN places AS p ON p.id = ip.place_id
        LEFT JOIN places AS t ON t.id = p.parent_id AND t.level = '{PlaceLevels.Town}'
        WHERE ip.minnex_item_id IN (SELECT value FROM json_each($ids)) AND p.level <> '{PlaceLevels.UnnamedArea}';
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    using var reader = command.ExecuteReader();
    var places = new Dictionary<string, PhotoPlace>(StringComparer.Ordinal);
    while (reader.Read())
    {
      string? Text(int column) => reader.IsDBNull(column) || reader.GetString(column).Length == 0 ? null : reader.GetString(column);
      var local = reader.GetString(2) == "user_place" ? Text(3) : Text(4);
      places[reader.GetString(0)] = new PhotoPlace(
          local,
          Text(5),
          Text(6),
          Text(7),
          Text(1),
          reader.IsDBNull(8) ? null : reader.GetDouble(8),
          reader.IsDBNull(9) ? null : reader.GetDouble(9));
    }

    return places;
  }

  /// <summary>
  /// The place of a stop in the words of the page's place lookups (<c>town</c>, <c>local</c>, <c>county</c>,
  /// <c>country</c>, <c>placeHow</c> and the town's point among <c>entities</c>); null when none of its photos has one.
  /// </summary>
  public static JsonObject? Of(IReadOnlyList<string> photos, IReadOnlyDictionary<string, PhotoPlace> places)
  {
    var named = photos.Select(id => places.GetValueOrDefault(id)).OfType<PhotoPlace>().ToArray();
    if (named.Length == 0)
    {
      return null;
    }

    var town = DayCaptions.Top(named.Select(place => place.Town));
    var inTown = named.Where(place => place.Town == town).ToArray();
    var local = DayCaptions.Top(inTown.Select(place => place.LocalName));
    var at = inTown.FirstOrDefault(place => place.LocalName == local) ?? inTown[0];
    var place = new JsonObject
    {
      ["town"] = town,
      ["local"] = local,
      ["county"] = DayCaptions.Top(named.Select(place => place.County)),
      ["country"] = DayCaptions.Top(named.Select(place => place.Country)),
      ["placeHow"] = at.PlaceHow,
    };
    if (town is not null && inTown.FirstOrDefault(place => place.TownLatitude is not null) is { } withPoint)
    {
      place["entities"] = new JsonArray(new JsonObject { ["level"] = PlaceLevels.Town, ["lat"] = withPoint.TownLatitude, ["lon"] = withPoint.TownLongitude });
    }

    return place;
  }
}
