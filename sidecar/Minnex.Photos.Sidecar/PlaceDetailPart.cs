using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The <c>place</c> part of the minnex item detail: where the item was taken and how the library
/// knows it (the place with its hierarchy, the street address, the named feature, the source), its
/// inferred place with how it was found and how many minutes apart, "Not here", and the homes and
/// workplace places it was taken at with their labels. The state says why a part is missing:
/// <c>no_location</c>, or <c>not_named_yet</c> for a position that naming has not reached.
/// </summary>
internal sealed class PlaceDetailPart : IMinnexItemDetailPart
{
  public string Include => "place";

  public void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT place.latitude, place.longitude, place.place_source, place.own_position, place.context_only, place.place_id,
               place.address, place.feature_name, place.feature_kind, place.derived_by, place.stage_version, place.data_version, place.derived_at,
               record.name, record.label, record.local, record.town, record.county, record.country, record.country_code, record.kind,
               mi.latitude, mi.longitude, intent.latitude, intent.longitude, rejection.minnex_item_id IS NOT NULL,
               intent.radius_m, intent.area_label, intent.minnex_item_id IS NOT NULL AND {RoughPlaces.Applies("intent", "mi.id")}, place.name_sources, place.place_how
        FROM minnex_items AS mi
        LEFT JOIN item_places AS place ON place.minnex_item_id = mi.id
        LEFT JOIN places AS record ON record.id = place.place_id
        LEFT JOIN item_place_intent AS intent ON intent.minnex_item_id = mi.id
        LEFT JOIN item_place_rejections AS rejection ON rejection.minnex_item_id = mi.id
        WHERE mi.id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    writer.WriteStartObject();
    if (!reader.Read())
    {
      writer.WriteString("state", "no_location");
      writer.WriteEndObject();
      return;
    }

    var placed = !reader.IsDBNull(0);
    if (placed)
    {
      writer.WriteString("state", "placed");
      WritePosition(writer, "position", reader.GetDouble(0), reader.GetDouble(1));
      writer.WriteString("source", reader.GetString(2));
      writer.WriteBoolean("ownPosition", reader.GetInt64(3) == 1);
      writer.WriteBoolean("contextOnly", reader.GetInt64(4) == 1);
      if (!reader.IsDBNull(5) && !reader.IsDBNull(13))
      {
        writer.WriteStartObject("place");
        writer.WriteString("id", reader.GetString(5));
        writer.WriteString("name", reader.GetString(13));
        writer.WriteString("label", reader.GetString(14));
        writer.WriteString("kind", reader.GetString(20));
        WriteText(writer, "local", reader, 15);
        WriteText(writer, "town", reader, 16);
        WriteText(writer, "county", reader, 17);
        writer.WriteString("country", reader.GetString(18));
        WriteText(writer, "countryCode", reader, 19);
        writer.WriteEndObject();
      }
      else
      {
        writer.WriteNull("place");
      }

      WriteText(writer, "address", reader, 6);
      if (reader.IsDBNull(7))
      {
        writer.WriteNull("feature");
      }
      else
      {
        writer.WriteStartObject("feature");
        writer.WriteString("name", reader.GetString(7));
        writer.WriteString("kind", reader.GetString(8));
        writer.WriteEndObject();
      }

      WriteText(writer, "placeHow", reader, 30);

      // Where each name came from, by level: "apple" is the photo's own metadata (Apple Photos), "app" the app's own names.
      if (reader.IsDBNull(29))
      {
        writer.WriteNull("nameSources");
      }
      else
      {
        writer.WritePropertyName("nameSources");
        writer.WriteRawValue(reader.GetString(29));
      }

      writer.WriteStartObject("provenance");
      writer.WriteString("stage", reader.GetString(9));
      writer.WriteNumber("stageVersion", reader.GetInt64(10));
      WriteText(writer, "dataVersion", reader, 11);
      writer.WriteString("derivedAt", reader.GetString(12));
      writer.WriteEndObject();
    }
    else
    {
      // A position that naming has not reached yet still shows its coordinates.
      // An area a rough sort gave is no position: it is told as the area it is, below.
      var hasIntent = !reader.IsDBNull(23) && reader.IsDBNull(26);
      var hasGps = !reader.IsDBNull(21) && !(reader.GetDouble(21) == 0 && reader.GetDouble(22) == 0);
      writer.WriteString("state", hasIntent || hasGps ? "not_named_yet" : "no_location");
      if (hasIntent)
      {
        WritePosition(writer, "position", reader.GetDouble(23), reader.GetDouble(24));
        writer.WriteString("source", PlaceSources.User);
      }
      else if (hasGps)
      {
        WritePosition(writer, "position", reader.GetDouble(21), reader.GetDouble(22));
        writer.WriteString("source", PlaceSources.Gps);
      }
    }

    var notHere = reader.GetInt64(25) == 1;
    if (!reader.IsDBNull(23) && !reader.IsDBNull(26) && reader.GetInt64(28) == 1)
    {
      // Roughly here, while the photo has no position of its own (RoughPlaces): the centre and the size of the area, its
      // words, its name and its row of the Places filter; never a street, never a spot.
      var area = new RoughPlaces.Area(reader.GetDouble(23), reader.GetDouble(24), reader.GetDouble(26), reader.IsDBNull(27) ? null : reader.GetString(27));
      writer.WriteStartObject("area");
      WritePosition(writer, "position", area.Latitude, area.Longitude);
      writer.WriteNumber("radiusM", area.RadiusM);
      WriteText(writer, "label", reader, 27);
      writer.WriteString("name", area.Name);
      writer.WriteString("facetNode", area.FacetNode);
      writer.WriteEndObject();
    }
    else
    {
      writer.WriteNull("area");
    }

    reader.Close();
    writer.WriteBoolean("notHere", notHere);
    WriteApple(writer, connection, minnexItemId);
    WriteInferred(writer, connection, minnexItemId);
    WriteAtPlaces(writer, connection, minnexItemId);
    writer.WriteEndObject();
  }

  /// <summary>
  /// The place names Apple Photos gave the photo, in its own words, with the source; shown for a photo without a position too,
  /// as its place text. Null when no record of the photo has names.
  /// </summary>
  private static void WriteApple(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId)
  {
    ApplePlaceNames? names = null;
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT json_extract(record, '$.place'), json_extract(record, '$.search_info')
          FROM item_apple_records WHERE minnex_item_id = $id ORDER BY file_copy_id;
          """;
      command.Parameters.AddWithValue("$id", minnexItemId);
      using var reader = command.ExecuteReader();
      while (names is null && reader.Read())
      {
        names = ApplePlaceNames.Read(reader.IsDBNull(0) ? null : reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
      }
    }

    if (names is null)
    {
      writer.WriteNull("apple");
      return;
    }

    writer.WriteStartObject("apple");
    writer.WriteString("source", ApplePhotosRecords.Source);
    foreach (var (name, value) in new[]
    {
      ("text", names.Text), ("address", names.Address), ("country", names.Country), ("region", names.Region), ("city", names.City), ("district", names.District),
    })
    {
      if (value is null)
      {
        writer.WriteNull(name);
      }
      else
      {
        writer.WriteString(name, value);
      }
    }

    writer.WriteStartArray("features");
    foreach (var feature in names.Features)
    {
      writer.WriteStartObject();
      writer.WriteString("name", feature.Name);
      writer.WriteString("kind", feature.Kind);
      writer.WriteEndObject();
    }

    writer.WriteEndArray();
    writer.WriteEndObject();
  }

  private static void WriteInferred(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT inferred.latitude, inferred.longitude, inferred.how, inferred.from_minnex_item_id, inferred.activity_id, inferred.visit_id,
               inferred.visit_name, inferred.minutes_apart, inferred.place_id, inferred.context_only, record.name, inferred.inferred_at,
               inferred.stay_id, inferred.error_m, inferred.utc_offset_minutes
        FROM item_inferred_places AS inferred
        LEFT JOIN places AS record ON record.id = inferred.place_id
        WHERE inferred.minnex_item_id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      writer.WriteNull("inferred");
      return;
    }

    writer.WriteStartObject("inferred");
    WritePosition(writer, "position", reader.GetDouble(0), reader.GetDouble(1));
    writer.WriteString("how", reader.GetString(2));
    WriteText(writer, "fromMinnexItemId", reader, 3);
    WriteText(writer, "activityId", reader, 4);
    WriteText(writer, "visitId", reader, 5);
    WriteText(writer, "visitName", reader, 6);
    if (reader.IsDBNull(7))
    {
      writer.WriteNull("minutesApart");
    }
    else
    {
      writer.WriteNumber("minutesApart", reader.GetInt64(7));
    }

    WriteText(writer, "placeId", reader, 8);
    WriteText(writer, "placeName", reader, 10);
    writer.WriteBoolean("contextOnly", reader.GetInt64(9) == 1);
    writer.WriteString("inferredAt", reader.GetString(11));
    WriteText(writer, "stayId", reader, 12);
    foreach (var (name, ordinal) in new[] { ("errorMetres", 13), ("utcOffsetMinutes", 14) })
    {
      if (reader.IsDBNull(ordinal))
      {
        writer.WriteNull(name);
      }
      else
      {
        writer.WriteNumber(name, reader.GetInt64(ordinal));
      }
    }

    writer.WriteEndObject();
  }

  private static void WriteAtPlaces(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId)
  {
    var rows = new List<(string Kind, string Id, bool Inferred)>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "SELECT target_kind, target_id, inferred FROM item_at_places WHERE minnex_item_id = $id ORDER BY seq;";
      command.Parameters.AddWithValue("$id", minnexItemId);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2) == 1));
      }
    }

    var labels = rows.Count == 0 ? null : WhosePlaceLabels.Load(connection);
    var itemMonth = rows.Count == 0 ? null : ItemMonth(connection, minnexItemId);
    var resolved = new List<(string Kind, string Id, bool Inferred, WhosePlaceEntry Entry, WhosePlaceResolved Shown)>();
    if (labels is not null)
    {
      foreach (var (kind, id, inferred) in rows)
      {
        if (labels.TryGetValue(id, out var entry))
        {
          resolved.Add((kind, id, inferred, entry, entry.Resolve(itemMonth)));
        }
      }
    }

    writer.WriteStartArray("atPlaces");
    // Prioritize places where the user had an active stay in the capture month ahead of overlapping places.
    foreach (var (kind, id, inferred, entry, shown) in resolved.OrderByDescending(item => item.Shown.Mine))
    {
      writer.WriteStartObject();
      writer.WriteString("kind", kind);
      writer.WriteString("id", id);
      writer.WriteString("label", shown.Label);
      writer.WriteString("name", entry.RowLabel);
      if (shown.Period is null)
      {
        writer.WriteNull("period");
      }
      else
      {
        writer.WriteString("period", shown.Period);
      }

      writer.WriteBoolean("inferred", inferred);
      writer.WriteEndObject();
    }

    writer.WriteEndArray();
  }

  private static int? ItemMonth(SqliteConnection connection, string minnexItemId)
  {
    using (var check = connection.CreateCommand())
    {
      check.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'item_days');";
      if (Convert.ToInt64(check.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1)
      {
        using var dayCmd = connection.CreateCommand();
        dayCmd.CommandText = "SELECT date FROM item_days WHERE minnex_item_id = $id;";
        dayCmd.Parameters.AddWithValue("$id", minnexItemId);
        if (dayCmd.ExecuteScalar() is string day && day.Length >= 7 && People.MonthNumber.Parse(day[..7]) is { } parsed)
        {
          return parsed;
        }
      }
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT time.local_datetime, time.date, time.year, time.month, mi.captured_at
        FROM minnex_items AS mi
        LEFT JOIN item_capture_time_intent AS time ON time.minnex_item_id = mi.id
        WHERE mi.id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return null;
    }

    if (!reader.IsDBNull(0) && reader.GetString(0) is { Length: >= 7 } local && People.MonthNumber.Parse(local[..7]) is { } localMonth)
    {
      return localMonth;
    }

    if (!reader.IsDBNull(1) && reader.GetString(1) is { Length: >= 7 } date && People.MonthNumber.Parse(date[..7]) is { } dateMonth)
    {
      return dateMonth;
    }

    if (!reader.IsDBNull(2) && !reader.IsDBNull(3))
    {
      var year = reader.GetInt32(2);
      var month = reader.GetInt32(3);
      if (month is >= 1 and <= 12)
      {
        return People.MonthNumber.Of(year, month);
      }
    }

    if (!reader.IsDBNull(4) && reader.GetString(4) is { Length: >= 7 } captured && People.MonthNumber.Parse(captured[..7]) is { } capturedMonth)
    {
      return capturedMonth;
    }

    return null;
  }

  private static void WritePosition(Utf8JsonWriter writer, string name, double latitude, double longitude)
  {
    writer.WriteStartObject(name);
    writer.WriteNumber("lat", latitude);
    writer.WriteNumber("lon", longitude);
    writer.WriteEndObject();
  }

  private static void WriteText(Utf8JsonWriter writer, string name, SqliteDataReader reader, int ordinal)
  {
    if (reader.IsDBNull(ordinal))
    {
      writer.WriteNull(name);
    }
    else
    {
      writer.WriteString(name, reader.GetString(ordinal));
    }
  }
}
