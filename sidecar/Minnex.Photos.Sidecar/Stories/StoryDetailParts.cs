using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>The parts of <c>minnexItems.get</c> the stories write: weather, the workout, and the trip.</summary>
internal static class StoryDetailParts
{
  public static IReadOnlyList<IMinnexItemDetailPart> Of(ShownTrips trips) => new IMinnexItemDetailPart[]
  {
    new WeatherDetailPart(),
    new ActivityDetailPart(),
    new TripDetailPart(trips),
  };
}

/// <summary>
/// <c>weather</c>: the reading (hourly or whole-day) with where it was read, or the state that says
/// why there is none (no date, only a rough date, no location, lookups off, not looked up yet, service
/// not reached, no data). An item the weather stage has not seen is <c>not_run</c>.
/// </summary>
internal sealed class WeatherDetailPart : IMinnexItemDetailPart
{
  public string Include => "weather";

  public void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT state, weather_key, location_source, inferred_kind, latitude, longitude, reading, updated_at FROM item_weather WHERE minnex_item_id = $id;";
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    writer.WriteStartObject();
    if (!reader.Read())
    {
      writer.WriteString("state", "not_run");
      writer.WriteEndObject();
      return;
    }

    writer.WriteString("state", reader.GetString(0));
    if (!reader.IsDBNull(2))
    {
      writer.WriteStartObject("location");
      writer.WriteString("source", reader.GetString(2));
      if (!reader.IsDBNull(3))
      {
        writer.WriteString("inferredKind", reader.GetString(3));
      }

      writer.WriteNumber("lat", reader.GetDouble(4));
      writer.WriteNumber("lon", reader.GetDouble(5));
      writer.WriteEndObject();
    }

    if (!reader.IsDBNull(6))
    {
      writer.WritePropertyName("reading");
      using var reading = JsonDocument.Parse(reader.GetString(6));
      reading.RootElement.WriteTo(writer);
      writer.WriteString("source", "Open-Meteo");
    }

    writer.WriteString("updatedAt", reader.GetString(7));
    writer.WriteEndObject();
  }
}

/// <summary>
/// <c>activity</c>: the workout the minnex item was taken during, where on its route (with its clock
/// correction, the edge mark and the distance to its own GPS), whether the user left it out of the
/// workout, and a position the user moved it to along the route. <c>none</c> when not linked.
/// </summary>
internal sealed class ActivityDetailPart : IMinnexItemDetailPart
{
  public string Include => "activity";

  public void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT l.activity_id, a.sport, a.name, a.local_date, a.start_utc, a.utc_offset_minutes, l.seconds_from_start, l.route_latitude, l.route_longitude,
               l.elevation_m, l.km_along, l.edge, l.clock_shift_minutes, l.off_m, l.left_out, l.places_item,
               r.route_seconds, r.latitude, r.longitude, r.distance_km, r.elevation_m
        FROM activity_links l
        JOIN activities a ON a.id = l.activity_id
        LEFT JOIN item_route_intent r ON r.minnex_item_id = l.minnex_item_id AND r.kind = 'placed' AND r.activity_id = l.activity_id
        WHERE l.minnex_item_id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    writer.WriteStartObject();
    if (!reader.Read())
    {
      writer.WriteString("state", "none");
      writer.WriteEndObject();
      return;
    }

    writer.WriteString("state", reader.GetInt64(14) == 1 ? "left_out" : "linked");
    writer.WriteString("activityId", reader.GetString(0));
    writer.WriteString("sport", reader.GetString(1));
    writer.WriteString("name", reader.GetString(2));
    writer.WriteString("localDate", reader.GetString(3));
    writer.WriteString("startUtc", reader.GetString(4));
    writer.WriteNumber("utcOffsetMinutes", reader.GetInt32(5));
    writer.WriteNumber("secondsFromStart", reader.GetDouble(6));
    if (!reader.IsDBNull(7))
    {
      writer.WriteStartObject("routePosition");
      writer.WriteNumber("lat", reader.GetDouble(7));
      writer.WriteNumber("lon", reader.GetDouble(8));
      if (!reader.IsDBNull(9))
      {
        writer.WriteNumber("elevation", reader.GetInt32(9));
      }

      if (!reader.IsDBNull(10))
      {
        writer.WriteNumber("kmAlong", reader.GetDouble(10));
      }

      writer.WriteEndObject();
    }

    writer.WriteBoolean("edge", reader.GetInt64(11) == 1);
    writer.WriteNumber("clockShiftMinutes", reader.GetInt32(12));
    if (!reader.IsDBNull(13))
    {
      writer.WriteNumber("offMetres", reader.GetInt32(13));
    }

    writer.WriteBoolean("placesItem", reader.GetInt64(15) == 1);
    if (!reader.IsDBNull(16))
    {
      writer.WriteStartObject("movedByHand");
      writer.WriteNumber("routeSeconds", reader.GetDouble(16));
      writer.WriteNumber("lat", reader.GetDouble(17));
      writer.WriteNumber("lon", reader.GetDouble(18));
      if (!reader.IsDBNull(19))
      {
        writer.WriteNumber("kmAlong", reader.GetDouble(19));
      }

      if (!reader.IsDBNull(20))
      {
        writer.WriteNumber("elevation", reader.GetInt32(20));
      }

      writer.WriteEndObject();
    }

    writer.WriteEndObject();
  }
}

/// <summary><c>trip</c>: the trip the minnex item belongs to and which day of it, or <c>none</c>.</summary>
internal sealed class TripDetailPart(ShownTrips trips) : IMinnexItemDetailPart
{
  public string Include => "trip";

  public void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT t.id, t.title, t.first_day, t.last_day, d.date
        FROM trip_items i JOIN trips t ON t.id = i.trip_id LEFT JOIN item_days d ON d.minnex_item_id = i.minnex_item_id
        WHERE i.minnex_item_id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    writer.WriteStartObject();
    if (!reader.Read())
    {
      writer.WriteString("state", "none");
      writer.WriteEndObject();
      return;
    }

    writer.WriteString("state", "on_trip");
    writer.WriteString("tripId", reader.GetString(0));
    writer.WriteString("title", trips.Title(connection, reader.GetString(0)) ?? reader.GetString(1));
    writer.WriteString("firstDay", reader.GetString(2));
    writer.WriteString("lastDay", reader.GetString(3));
    if (!reader.IsDBNull(4))
    {
      var day = StoryTimes.ParseDay(reader.GetString(4));
      writer.WriteNumber("day", day.DayNumber - StoryTimes.ParseDay(reader.GetString(2)).DayNumber + 1);
    }

    writer.WriteEndObject();
  }
}
