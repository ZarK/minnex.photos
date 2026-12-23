using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar.Stories;

/// <summary>Reads of the trips table.</summary>
internal static class StoryTripRows
{
  /// <summary>Every trip as captions and chapters read it.</summary>
  public static IReadOnlyList<StoryTrip> LoadStoryTrips(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT id, title, first_day, last_day FROM trips ORDER BY first_day, id;";
    var trips = new List<StoryTrip>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      trips.Add(new StoryTrip(reader.GetString(0), reader.GetString(1), StoryTimes.ParseDay(reader.GetString(2)), StoryTimes.ParseDay(reader.GetString(3))));
    }

    return trips;
  }
}

/// <summary>Reads of the workout links.</summary>
internal static class StoryLinkRows
{
  /// <summary>The workout each of these minnex items was taken during, leaving out the ones the user left out.</summary>
  public static Dictionary<string, string> WorkoutOf(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id, activity_id FROM activity_links WHERE left_out = 0 AND minnex_item_id IN (SELECT value FROM json_each($ids));";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    var links = new Dictionary<string, string>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      links[reader.GetString(0)] = reader.GetString(1);
    }

    return links;
  }
}

/// <summary>Reads of the per-item weather that other stories use.</summary>
internal static class StoryWeatherRows
{
  /// <summary>The hour's temperature of every minnex item that has one.</summary>
  public static Dictionary<string, double> Temperatures(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT minnex_item_id, temperature FROM item_weather WHERE temperature IS NOT NULL;";
    var temperatures = new Dictionary<string, double>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      temperatures[reader.GetString(0)] = reader.GetDouble(1);
    }

    return temperatures;
  }

  /// <summary>The temperature and sky of these minnex items, as day captions and trips read them: from the narrow index of both.</summary>
  public static Dictionary<string, (double? Temperature, string? Sky)> CaptionWeather(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT minnex_item_id, temperature, sky FROM item_weather INDEXED BY idx_item_weather_caption
        WHERE (temperature IS NOT NULL OR sky IS NOT NULL) AND minnex_item_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    var weather = new Dictionary<string, (double?, string?)>(StringComparer.Ordinal);
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      weather[reader.GetString(0)] = (reader.IsDBNull(1) ? null : reader.GetDouble(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    return weather;
  }
}

/// <summary>The JSON the stories store and answer with.</summary>
internal static class StoryJson
{
  public static string Caption(IReadOnlyList<CaptionBit> bits) => CaptionNode(bits).ToJsonString();

  /// <summary>Caption bits in the form of the timeline's caption data: kind, text, target, inferred source, weather and people.</summary>
  public static JsonArray CaptionNode(IReadOnlyList<CaptionBit> bits)
  {
    var array = new JsonArray();
    foreach (var bit in bits)
    {
      var node = new JsonObject
      {
        ["kind"] = bit.Kind switch
        {
          CaptionBitKind.SpecialDay => "special_day",
          CaptionBitKind.TripDay => "trip_day",
          CaptionBitKind.Event => "event",
          CaptionBitKind.Where => "where",
          CaptionBitKind.Workout => "workout",
          CaptionBitKind.Weather => "weather",
          _ => "people",
        },
        ["text"] = bit.Text,
        ["target"] = bit.Target is { } target
            ? new JsonObject { ["kind"] = target.Kind.ToString().ToLowerInvariant(), ["id"] = target.Id }
            : null,
        ["inferredSource"] = bit.InferredSource is { } source ? InferredText(source) : null,
        ["condition"] = bit.Condition,
        ["temperature"] = bit.Temperature,
      };
      if (bit.Whose is { } whose)
      {
        node["whose"] = whose;
      }

      if (bit.People is { } people)
      {
        node["people"] = new JsonArray(people.Select(person => (JsonNode)new JsonObject
        {
          ["personId"] = person.PersonId,
          ["firstName"] = person.FirstName,
          ["age"] = person.Age,
        }).ToArray());
      }

      array.Add(node);
    }

    return array;
  }

  public static string InferredText(InferredPlaceSource source) => source switch
  {
    InferredPlaceSource.Route => "route",
    InferredPlaceSource.Copy => "copy",
    InferredPlaceSource.Timeline => "timeline",
    InferredPlaceSource.Visit => "visit",
    InferredPlaceSource.CoarseTimeline => "coarse_timeline",
    _ => "nearby",
  };
}
