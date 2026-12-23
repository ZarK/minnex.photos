using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Sidecar.People;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The photos a change of place records reaches. Whose place a photo was taken at follows from the homes and the
/// workplaces whose radius holds it, and the user place that names it from the user places whose radius holds it
/// (<see cref="PlaceRecords"/>), so a change of those records is brought up to date for the photos within reach of each
/// record it touched now and for those the record was found at or named before, never for every photo of the library. A
/// home holds only the photos of the days in its period, so those of other days within its reach are left alone.
/// </summary>
internal static class PlaceChangeScope
{
  /// <summary>
  /// The fields of each kind of place record that change neither whose place a photo was taken at, nor how that place is
  /// told ("At Anna’s place", "At work · Company", which the labels, the members, the names and the kinds of the places
  /// give), nor what names it.
  /// </summary>
  private static readonly Dictionary<string, HashSet<string>> UnplacedFields = new(StringComparer.Ordinal)
  {
    [IntentTargetKind.Home] = new(StringComparer.Ordinal) { "member_rejection" },
    [IntentTargetKind.HomeStay] = new(StringComparer.Ordinal),
    [IntentTargetKind.Workplace] = new(StringComparer.Ordinal) { "type" },
    [IntentTargetKind.WorkplaceSite] = new(StringComparer.Ordinal),
    [IntentTargetKind.WorkplaceStint] = new(StringComparer.Ordinal),
    [IntentTargetKind.UserPlace] = new(StringComparer.Ordinal) { "created_from" },
  };

  /// <summary>The photos a change of place records reaches, and what else it changes.</summary>
  /// <param name="MinnexItemIds">The photos within reach of the records it touched, and those the records were found at or named before.</param>
  /// <param name="UserHomes">A home of the user's own changed: the trips, the school holidays and the special days of every day follow it.</param>
  /// <param name="NamesPlaces">A user place changed: the place names of photos, and the day captions and trips that tell them, follow it.</param>
  internal sealed record Scope(IReadOnlyList<string> MinnexItemIds, bool UserHomes, bool NamesPlaces);

  /// <summary>The scope of a change set; null when it changed anything other than place records.</summary>
  public static Scope? Of(SqliteConnection connection, string changeSetId)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var me = Me(connection);
    var targets = new List<(string Kind, string Id)>();
    var userHomes = false;
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT target_kind, target_id, field, person_id FROM intent_changes WHERE change_set_id = $id ORDER BY seq;";
      command.Parameters.AddWithValue("$id", changeSetId);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        var kind = reader.GetString(0);
        if (kind == IntentTargetKind.RecurringPlaceDismissal)
        {
          continue;
        }

        if (!UnplacedFields.TryGetValue(kind, out var unplaced))
        {
          return null;
        }

        if (!unplaced.Contains(reader.GetString(2)))
        {
          targets.Add((kind, reader.GetString(1)));

          // A change of a home or home stay of the user's: also one whose add is undone, which leaves no active stay row.
          userHomes |= (kind is IntentTargetKind.Home or IntentTargetKind.HomeStay) && me is not null && !reader.IsDBNull(3) && reader.GetString(3) == me;
        }
      }
    }

    var items = new HashSet<string>(StringComparer.Ordinal);
    var namesPlaces = false;
    var homeIds = new HashSet<string>(StringComparer.Ordinal);
    foreach (var (kind, id) in targets.Distinct())
    {
      switch (kind)
      {
        case IntentTargetKind.Home:
          homeIds.Add(id);
          break;
        case IntentTargetKind.HomeStay:
          if (StayRow(connection, id) is { } stay)
          {
            userHomes |= me is not null && string.Equals(stay.PersonId, me, StringComparison.Ordinal);
            if (stay.HomeId is not null)
            {
              homeIds.Add(stay.HomeId);
            }
          }

          break;
        case IntentTargetKind.WorkplaceSite:
          Site(connection, id, items);
          break;
        case IntentTargetKind.Workplace:
          foreach (var site in Column(connection, "SELECT id FROM workplace_sites WHERE workplace_id = $id;", id))
          {
            Site(connection, site, items);
          }

          break;
        case IntentTargetKind.WorkplaceStint:
          foreach (var site in Column(connection, "SELECT s.id FROM workplace_stints AS t JOIN workplace_sites AS s ON s.workplace_id = t.workplace_id WHERE t.id = $id;", id))
          {
            Site(connection, site, items);
          }

          break;
        case IntentTargetKind.UserPlace:
          namesPlaces = true;
          if (Row(connection, "SELECT NULL, latitude, longitude, radius_m, kind FROM user_places WHERE id = $id;", id) is { } place
              && PlaceRecords.UserPlaceRadiusOf(place.Kind, place.Radius) is { } radius)
          {
            Within(connection, place.Latitude, place.Longitude, radius, items);
          }

          items.UnionWith(Column(connection, "SELECT minnex_item_id FROM item_places WHERE place_id = $id;", id));
          items.UnionWith(Column(connection, "SELECT minnex_item_id FROM item_place_intent WHERE user_place_id = $id;", id));
          break;
      }
    }

    foreach (var homeId in homeIds)
    {
      var stays = ActiveStayPeriods(connection, homeId);
      if (me is not null && stays.Any(stay => string.Equals(stay.PersonId, me, StringComparison.Ordinal)))
      {
        userHomes = true;
      }

      if (Row(connection, "SELECT NULL, latitude, longitude, radius_m, kind FROM homes WHERE id = $id;", homeId) is { } home)
      {
        var radius = PlaceRecords.HomeRadiusOf(home.Kind, home.Radius);
        foreach (var period in stays.Select(stay => (stay.First, stay.Last)).Distinct())
        {
          Within(connection, home.Latitude, home.Longitude, radius, items, period);
        }
      }

      AtTarget(connection, homeId, items);
    }

    return new Scope(items.Order(StringComparer.Ordinal).ToArray(), userHomes, namesPlaces);
  }

  /// <summary>A workplace's place: the photos within its radius, and those it was found at.</summary>
  private static void Site(SqliteConnection connection, string siteId, HashSet<string> items)
  {
    if (Row(connection, "SELECT NULL, latitude, longitude, radius_m, NULL FROM workplace_sites WHERE id = $id;", siteId) is { } site)
    {
      Within(connection, site.Latitude, site.Longitude, PlaceRecords.SiteRadiusOf(site.Radius), items);
    }

    AtTarget(connection, siteId, items);
  }

  /// <summary>The photos a home or a workplace's place was found at.</summary>
  private static void AtTarget(SqliteConnection connection, string targetId, HashSet<string> items) =>
      items.UnionWith(Column(connection, "SELECT minnex_item_id FROM item_at_places WHERE target_id = $id;", targetId));

  private static (string? HomeId, string? PersonId)? StayRow(SqliteConnection connection, string stayId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT home_id, person_id FROM home_stays WHERE id = $id;";
    command.Parameters.AddWithValue("$id", stayId);
    using var reader = command.ExecuteReader();
    return reader.Read()
        ? (reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1))
        : null;
  }

  /// <summary>
  /// The active stays of a home with their first and last days (YYYY-MM-DD), each null for an open end:
  /// photos of days outside all active stays are not at the home.
  /// </summary>
  private static List<(string PersonId, string? First, string? Last)> ActiveStayPeriods(SqliteConnection connection, string homeId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT person_id, from_month, to_month FROM home_stays WHERE home_id = $id AND state = 'active' AND person_id IS NOT NULL;";
    command.Parameters.AddWithValue("$id", homeId);
    var stays = new List<(string, string?, string?)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var from = reader.IsDBNull(1) ? null : MonthNumber.Start(reader.GetString(1));
      var to = reader.IsDBNull(2) ? null : MonthNumber.End(reader.GetString(2));
      stays.Add((reader.GetString(0), from is null ? null : from + "-01", to is null ? null : to + "-31"));
    }

    return stays;
  }

  /// <summary>
  /// The photos whose place lies within <paramref name="radius"/> metres of a point, by the place position index: the
  /// box around the circle, then the distance as whose place measures it; with a period, only those of its days and
  /// those whose day is not known yet.
  /// </summary>
  private static void Within(SqliteConnection connection, double? latitude, double? longitude, double radius, HashSet<string> items, (string? First, string? Last) period = default)
  {
    if (latitude is not { } lat || longitude is not { } lon)
    {
      return;
    }

    // A degree of latitude is at least 110.5 km; a degree of longitude that times the cosine of the latitude.
    var latitudeSpan = (radius / 110_000) + 1e-6;
    var cosine = Math.Cos(Math.Min(90, Math.Abs(lat) + latitudeSpan) * Math.PI / 180);
    var longitudeSpan = cosine < 1e-3 ? 180 : (radius / (110_000 * cosine)) + 1e-6;
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT p.minnex_item_id, p.latitude, p.longitude FROM item_places AS p
        LEFT JOIN item_days AS d ON d.minnex_item_id = p.minnex_item_id
        WHERE p.latitude BETWEEN $south AND $north AND p.longitude BETWEEN $west AND $east
          AND (d.date IS NULL OR (($first IS NULL OR d.date >= $first) AND ($last IS NULL OR d.date <= $last)));
        """;
    command.Parameters.AddWithValue("$first", (object?)period.First ?? DBNull.Value);
    command.Parameters.AddWithValue("$last", (object?)period.Last ?? DBNull.Value);
    command.Parameters.AddWithValue("$south", lat - latitudeSpan);
    command.Parameters.AddWithValue("$north", lat + latitudeSpan);
    command.Parameters.AddWithValue("$west", lon - longitudeSpan);
    command.Parameters.AddWithValue("$east", lon + longitudeSpan);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (GeoDistance.Metres(reader.GetDouble(1), reader.GetDouble(2), lat, lon) <= radius)
      {
        items.Add(reader.GetString(0));
      }
    }
  }

  private static string? Me(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT value FROM library_settings WHERE key = $key;";
    command.Parameters.AddWithValue("$key", IntentSettings.Me);
    return command.ExecuteScalar() is string value ? JsonSerializer.Deserialize<string?>(value) : null;
  }

  /// <summary>One row of a place record: a text (the owner of a home), its position, its radius and its kind.</summary>
  private static (string? Text, double? Latitude, double? Longitude, double? Radius, string? Kind)? Row(SqliteConnection connection, string sql, string id)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$id", id);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    return (
        reader.IsDBNull(0) ? null : reader.GetString(0),
        reader.IsDBNull(1) ? null : reader.GetDouble(1),
        reader.IsDBNull(2) ? null : reader.GetDouble(2),
        reader.IsDBNull(3) ? null : reader.GetDouble(3),
        reader.IsDBNull(4) ? null : reader.GetString(4));
  }

  private static IReadOnlyList<string> Column(SqliteConnection connection, string sql, string id)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$id", id);
    var values = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      values.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)!);
    }

    return values;
  }
}
