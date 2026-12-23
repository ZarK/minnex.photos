using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The rough place of a photo: an area a rough sort gave it (a row of <c>item_place_intent</c> with a radius), which every view
/// that shows places shows while the photo has no position of its own. A position of the photo's own (its GPS, a spot the user
/// gave, a place found from a route, a visit or a copy, a route position the user set) always wins and the area is not shown;
/// it comes back when that position goes. An area is never a position: it is no point on the map, no named place and no
/// evidence (<see cref="OwnEvidence.Spot"/>); the views draw and list it as the area it is, kept apart from positions. An area
/// the user gave beats a place only guessed from the photos around (nearby, a coarse timeline): such a photo shows as its area,
/// never also as a place found from the photos around it. The Places filter, the photo's details and Tidy read the rule here
/// (<see cref="Applies"/>); the map counts and draws the areas from the rows of the Places filter, so they agree.
/// </summary>
internal static class RoughPlaces
{
  /// <summary>The row of the Places filter that holds the rough places.</summary>
  public const string FacetGroup = "place:rough";

  /// <summary>One area: its centre, its radius in metres and its words.</summary>
  internal sealed record Area(double Latitude, double Longitude, double RadiusM, string? Label)
  {
    /// <summary>
    /// The row of the Places filter of this area: one row per centre, size and words, so areas of one size and centre with
    /// other words are other rows. The words come last, escaped, so the id stays one URL-safe value that
    /// <see cref="FromFacetNode"/> reads back.
    /// </summary>
    public string FacetNode
    {
      get
      {
        var node = string.Create(CultureInfo.InvariantCulture, $"{FacetGroup}:{Latitude:0.0####},{Longitude:0.0####},{RadiusM:0}");
        return Words(Label) is { } words ? $"{node},{Uri.EscapeDataString(words)}" : node;
      }
    }

    /// <summary>"Sogn, roughly" with its words, else "Rough place, about 60 km, near 61.2, 7.1".</summary>
    public string Name => Words(Label) is { } words
        ? $"{words}, roughly"
        : string.Create(CultureInfo.InvariantCulture, $"Rough place, {SizeWords(RadiusM)}, near {Latitude:0.0}, {Longitude:0.0}");
  }

  /// <summary>The area of a row of the Places filter (<see cref="Area.FacetNode"/>), with the centre and size the row holds; null for any other id.</summary>
  public static Area? FromFacetNode(string nodeId)
  {
    var prefix = FacetGroup + ":";
    if (!nodeId.StartsWith(prefix, StringComparison.Ordinal))
    {
      return null;
    }

    var parts = nodeId[prefix.Length..].Split(',', 4);
    if (parts.Length < 3
        || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var latitude)
        || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var longitude)
        || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var radius))
    {
      return null;
    }

    return new Area(latitude, longitude, radius, parts.Length == 4 ? Uri.UnescapeDataString(parts[3]) : null);
  }

  /// <summary>The words of an area as the views show them: trimmed, with single spaces; null when there are none.</summary>
  private static string? Words(string? label)
  {
    if (string.IsNullOrWhiteSpace(label))
    {
      return null;
    }

    return string.Join(' ', label.Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
  }

  /// <summary>
  /// An SQL condition on a row of <c>item_place_intent</c> (<paramref name="place"/>) of the minnex item <paramref name="minnexItemId"/>:
  /// the row is an area and the photo has no position of its own, so the area is the place the views show.
  /// </summary>
  public static string Applies(string place, string minnexItemId) => $"""
      ({place}.radius_m IS NOT NULL AND NOT {OwnEvidence.OwnPlace(minnexItemId)}
       AND NOT EXISTS (SELECT 1 FROM item_places AS own_position WHERE own_position.minnex_item_id = {minnexItemId} AND own_position.own_position = 1))
      """;

  /// <summary>The areas the views show for the active minnex items among <paramref name="minnexItemIds"/>, by id.</summary>
  public static Dictionary<string, Area> Of(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    var found = new Dictionary<string, Area>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0)
    {
      return found;
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = $"""
        SELECT place.minnex_item_id, place.latitude, place.longitude, place.radius_m, place.area_label
        FROM json_each($ids) AS wanted
        INNER JOIN item_place_intent AS place ON place.minnex_item_id = wanted.value
        WHERE {Applies("place", "place.minnex_item_id")};
        """;
    var ids = command.Parameters.Add("$ids", SqliteType.Text);
    foreach (var chunk in minnexItemIds.Distinct(StringComparer.Ordinal).Chunk(2_000))
    {
      ids.Value = JsonSerializer.Serialize(chunk);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        found[reader.GetString(0)] = Read(reader, 1);
      }
    }

    return found;
  }

  /// <summary>"about 300 m", "about 2.5 km", "about 60 km": the size of an area as the sort says it.</summary>
  public static string SizeWords(double metres)
  {
    if (metres < 1000)
    {
      var rounded = Math.Round(metres / 50, MidpointRounding.AwayFromZero) * 50;
      return string.Create(CultureInfo.InvariantCulture, $"about {(rounded == 0 ? 50 : rounded):0} m");
    }

    var km = metres / 1000;
    var size = km < 10 ? Math.Round(km * 2, MidpointRounding.AwayFromZero) / 2 : Math.Round(km, MidpointRounding.AwayFromZero);
    return string.Create(CultureInfo.InvariantCulture, $"about {size:0.#} km");
  }

  private static Area Read(SqliteDataReader reader, int first) =>
      new(reader.GetDouble(first), reader.GetDouble(first + 1), reader.GetDouble(first + 2), reader.IsDBNull(first + 3) ? null : reader.GetString(first + 3));
}
