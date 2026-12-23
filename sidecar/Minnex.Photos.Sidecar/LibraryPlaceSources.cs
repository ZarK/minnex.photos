using System.Globalization;
using System.Text.Json;
using Minnex.Photos.Sidecar.Stories;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The place evidence the library's other features keep, as the place stages read it: look-alikes from
/// <c>similar_items</c>, the workout links whose route places an item (<c>activity_links</c>), route positions the
/// user set (<c>item_route_intent</c>), the location history (<c>stays</c> with the visits not merged yet, and the
/// merged <c>timeline_days</c>) and the fast path's content types (<c>image_readings</c>). A feature that has not
/// run has no rows and gives nothing.
/// </summary>
internal sealed class LibraryPlaceSources : IPlaceInferenceSources
{
  public IReadOnlyDictionary<string, IReadOnlyList<(string MinnexItemId, float Cosine)>> LookAlikes(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, float minimumCosine)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var lookAlikes = new Dictionary<string, IReadOnlyList<(string, float)>>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0)
    {
      return lookAlikes;
    }

    foreach (var (id, stored) in SimilarItemsStore.Read(connection, minnexItemIds))
    {
      lookAlikes[id] = stored.Neighbors
          .Where(neighbor => neighbor.Cosine >= minimumCosine)
          .OrderByDescending(neighbor => neighbor.Cosine)
          .Select(neighbor => (neighbor.MinnexItemId, neighbor.Cosine))
          .ToArray();
    }

    return lookAlikes;
  }

  public IReadOnlyDictionary<string, (string ActivityId, GeoPoint Position)> RouteLinks(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    var links = new Dictionary<string, (string, GeoPoint)>(StringComparer.Ordinal);
    ForItems(connection, minnexItemIds, """
        SELECT minnex_item_id, activity_id, route_latitude, route_longitude
        FROM activity_links
        WHERE places_item = 1 AND route_latitude IS NOT NULL AND route_longitude IS NOT NULL
          AND minnex_item_id IN (SELECT value FROM json_each($ids));
        """, reader => links[reader.GetString(0)] = (reader.GetString(1), new GeoPoint(reader.GetDouble(2), reader.GetDouble(3))));
    return links;
  }

  public IReadOnlyDictionary<string, GeoPoint> RoutePositionsSetByTheUser(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    var positions = new Dictionary<string, GeoPoint>(StringComparer.Ordinal);
    ForItems(connection, minnexItemIds, """
        SELECT minnex_item_id, latitude, longitude
        FROM item_route_intent
        WHERE kind = 'placed' AND latitude IS NOT NULL AND longitude IS NOT NULL
          AND minnex_item_id IN (SELECT value FROM json_each($ids))
        ORDER BY minnex_item_id, change_id;
        """, reader => positions[reader.GetString(0)] = new GeoPoint(reader.GetDouble(1), reader.GetDouble(2)));
    return positions;
  }

  public IReadOnlyList<Stay> Stays(SqliteConnection connection, DateTime fromUtc, DateTime toUtc)
  {
    ArgumentNullException.ThrowIfNull(connection);
    return TimelineReads.Stays(connection, fromUtc, toUtc);
  }

  public TimelineWindow Timeline(SqliteConnection connection, IReadOnlyCollection<DateOnly> utcDays)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(utcDays);
    return TimelineReads.Window(connection, utcDays);
  }

  public IReadOnlyDictionary<string, string> ContentTypes(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    var types = new Dictionary<string, string>(StringComparer.Ordinal);
    ForItems(connection, minnexItemIds, """
        SELECT minnex_item_id, content_type FROM image_readings WHERE minnex_item_id IN (SELECT value FROM json_each($ids));
        """, reader => types[reader.GetString(0)] = reader.GetString(1));
    return types;
  }

  private static void ForItems(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, string sql, Action<SqliteDataReader> row)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    if (minnexItemIds.Count == 0)
    {
      return;
    }

    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds.Distinct(StringComparer.Ordinal)));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      row(reader);
    }
  }
}
