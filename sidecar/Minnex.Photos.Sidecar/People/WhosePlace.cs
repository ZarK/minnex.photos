using System.Globalization;

namespace Minnex.Photos.Sidecar.People;

/// <summary>A calendar month as one number (year × 12 + month − 1), so that periods compare month by month.</summary>
public static class MonthNumber
{
  public static int Of(int year, int month) => (year * 12) + month - 1;

  public static int Of(DateTime time) => Of(time.Year, time.Month);

  /// <summary>Reads a "YYYY-MM" month; null for an empty or unreadable value (an open end).</summary>
  public static int? Parse(string? month)
  {
    if (string.IsNullOrEmpty(month) || month.Length != 7 || month[4] != '-'
            || !int.TryParse(month.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            || !int.TryParse(month.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || number is < 1 or > 12)
    {
      return null;
    }

    return Of(year, number);
  }

  /// <summary>
  /// The month a period's start stands for: a year alone ("2007", when only the year is known) starts in January.
  /// A month, or nothing, is given back as it is.
  /// </summary>
  public static string? Start(string? value) => value is { Length: 4 } ? value + "-01" : value;

  /// <summary>The month a period's end stands for: a year alone ends in December.</summary>
  public static string? End(string? value) => value is { Length: 4 } ? value + "-12" : value;

  /// <summary>Whether a month is within a period whose ends may be open.</summary>
  public static bool Within(int month, int? from, int? to) => (from is not { } f || month >= f) && (to is not { } t || month <= t);
}

public static class GeoDistance
{
  private const double EarthRadiusM = 6_371_000;
  private const double Radians = Math.PI / 180;

  /// <summary>The great-circle distance in metres.</summary>
  public static double Metres(double latitudeA, double longitudeA, double latitudeB, double longitudeB)
  {
    var dLat = (latitudeB - latitudeA) * Radians;
    var dLon = (longitudeB - longitudeA) * Radians;
    var h = (Math.Sin(dLat / 2) * Math.Sin(dLat / 2))
            + (Math.Cos(latitudeA * Radians) * Math.Cos(latitudeB * Radians) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2));
    return EarthRadiusM * 2 * Math.Asin(Math.Sqrt(Math.Min(1, h)));
  }
}

/// <summary>
/// A minnex item as whose place sees it: its position (its own position, else an inferred position; the caller leaves
/// out inferred positions of screenshots and saved images and context-only inferred places), whether that position
/// is inferred, and the month of its effective capture time in local wall-clock time (null without one).
/// </summary>
public readonly record struct PlacedItem(double Latitude, double Longitude, bool Inferred, int? Month);

/// <summary>
/// A place an item can be at: a home record (with its own period) or a workplace place (counted in the months any
/// of its people worked there, or always when nobody is recorded). Places are checked in the order given: home
/// records in the order they were created, then the places of each workplace.
/// </summary>
public sealed record WhosePlaceTarget(int Id, bool IsWorkplaceSite, double Latitude, double Longitude, double RadiusM, int? From = null, int? To = null, IReadOnlyList<(int? From, int? To)>? Stints = null)
{
  public bool CoversMonth(int month)
  {
    if (Stints is not null)
    {
      if (Stints.Count == 0)
      {
        return IsWorkplaceSite;
      }

      foreach (var (from, to) in Stints)
      {
        if (MonthNumber.Within(month, from, to))
        {
          return true;
        }
      }

      return false;
    }

    if (IsWorkplaceSite)
    {
      return true;
    }

    return MonthNumber.Within(month, From, To);
  }
}

/// <summary>The places one minnex item was taken at, in check order, and whether it was matched through an inferred position.</summary>
public readonly record struct WhosePlaceMatch(int Item, IReadOnlyList<int> Places, bool Inferred);

/// <summary>
/// The minnex items by position on a grid of about a kilometre, so that a place finds the items within its radius
/// without a pass over every minnex item.
/// </summary>
public sealed class PlacedItemGrid
{
  public const double CellDegrees = 0.01;
  private readonly Dictionary<(int, int), List<int>> cells = [];

  public PlacedItemGrid(IReadOnlyList<PlacedItem?> items)
  {
    Items = items;
    for (var item = 0; item < items.Count; item++)
    {
      if (items[item] is { } placed)
      {
        var key = Cell(placed.Latitude, placed.Longitude);
        if (!cells.TryGetValue(key, out var list))
        {
          list = [];
          cells[key] = list;
        }

        list.Add(item);
      }
    }
  }

  public IReadOnlyList<PlacedItem?> Items { get; }

  /// <summary>The minnex items within a radius of a point, in minnex item order.</summary>
  public List<int> Within(double latitude, double longitude, double radiusM)
  {
    var latReach = radiusM / 111_000.0;
    var lonReach = radiusM / (111_000.0 * Math.Max(0.01, Math.Cos(latitude * Math.PI / 180)));
    var (lowLat, lowLon) = Cell(latitude - latReach, longitude - lonReach);
    var (highLat, highLon) = Cell(latitude + latReach, longitude + lonReach);
    var result = new List<int>();
    for (var y = lowLat; y <= highLat; y++)
    {
      for (var x = lowLon; x <= highLon; x++)
      {
        if (!cells.TryGetValue((y, x), out var list))
        {
          continue;
        }

        foreach (var item in list)
        {
          var placed = Items[item]!.Value;
          if (GeoDistance.Metres(placed.Latitude, placed.Longitude, latitude, longitude) <= radiusM)
          {
            result.Add(item);
          }
        }
      }
    }

    result.Sort();
    return result;
  }

  private static (int, int) Cell(double latitude, double longitude) =>
          ((int)Math.Floor(latitude / CellDegrees), (int)Math.Floor(longitude / CellDegrees));
}

public static class WhosePlace
{
  /// <summary>
  /// Which home records and workplace places each minnex item was taken at: its month is within the place's period
  /// (for a workplace place, within any stint of its people) and its position within the place's radius. An item
  /// can be at several places, listed in check order. Items without a position or a capture month are at none.
  /// </summary>
  public static IReadOnlyList<WhosePlaceMatch> Match(PlacedItemGrid grid, IReadOnlyList<WhosePlaceTarget> places)
  {
    var at = new Dictionary<int, List<int>>();
    for (var p = 0; p < places.Count; p++)
    {
      foreach (var item in ItemsAt(grid, places[p]))
      {
        if (!at.TryGetValue(item, out var list))
        {
          list = [];
          at[item] = list;
        }

        list.Add(places[p].Id);
      }
    }

    return [.. at.OrderBy(entry => entry.Key).Select(entry => new WhosePlaceMatch(entry.Key, entry.Value, grid.Items[entry.Key]!.Value.Inferred))];
  }

  /// <summary>The minnex items at one place, for recomputing only the items within its radius after it changes.</summary>
  public static List<int> ItemsAt(PlacedItemGrid grid, WhosePlaceTarget place)
  {
    var result = new List<int>();
    foreach (var item in grid.Within(place.Latitude, place.Longitude, place.RadiusM))
    {
      if (grid.Items[item]!.Value.Month is { } month && place.CoversMonth(month))
      {
        result.Add(item);
      }
    }

    return result;
  }
}

/// <summary>A place people go or an area the user named: the minnex items within its radius take it as their place.</summary>
public readonly record struct UserPlaceArea(int Id, double Latitude, double Longitude, double RadiusM);

public static class UserPlaceAssignment
{
  /// <summary>
  /// The user place each minnex item takes: every item whose own position lies within a user place's radius, unless
  /// the user gave the item a named place of its own; a later place wins where they overlap. Inferred positions do
  /// not take the name. Returns the user place id per minnex item that has one.
  /// </summary>
  public static IReadOnlyDictionary<int, int> Assign(PlacedItemGrid grid, IReadOnlyList<UserPlaceArea> places, Func<int, bool>? hasOwnNamedPlace = null)
  {
    var result = new Dictionary<int, int>();
    foreach (var place in places)
    {
      foreach (var item in grid.Within(place.Latitude, place.Longitude, place.RadiusM))
      {
        if (!grid.Items[item]!.Value.Inferred && !(hasOwnNamedPlace?.Invoke(item) ?? false))
        {
          result[item] = place.Id;
        }
      }
    }

    return result;
  }
}
