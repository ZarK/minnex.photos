// Meals: which camera photos show food, which of them form one meal, and what Minnex.Node read in it. Photos supplies these
// facts; Minnex.Health reads them through photos.meals.list and keeps everything it derives itself.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The tables of the meals and the rules that join photos into one meal.</summary>
internal static class MealStore
{
  /// <summary>Photos taken this close in time belong to one meal.</summary>
  public static readonly TimeSpan MealGap = TimeSpan.FromMinutes(45);

  /// <summary>Photos with positions farther apart than this are two meals, however close in time.</summary>
  public const double SamePlaceMetres = 300;

  public const string Pending = "pending";
  public const string Done = "done";
  public const string Off = "off";
  public const string Active = "active";
  public const string Removed = "removed";

  /// <summary>The longest wait before a reading that failed is tried again.</summary>
  private const double MostRetryMinutes = 6 * 60;

  /// <summary>The most characters kept of why a reading failed.</summary>
  private const int MostProblemLength = 500;

  public static LibrarySchemaPart SchemaPart { get; } = new("meals", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS meals (
        id TEXT PRIMARY KEY,
        state TEXT NOT NULL CHECK (state IN ('active', 'removed')),
        started_at TEXT NOT NULL,                       -- UTC
        ended_at TEXT NOT NULL,
        offset_minutes INTEGER,
        latitude REAL,
        longitude REAL,
        dish TEXT,
        confidence REAL,                                -- The food check, 0 to 1
        reading TEXT NOT NULL CHECK (reading IN ('pending', 'done', 'off')),
        items TEXT CHECK (items IS NULL OR json_valid(items)),
        nutrients TEXT CHECK (nutrients IS NULL OR json_valid(nutrients)),
        model_hash TEXT,                                -- The reader that read it
        blend TEXT,                                     -- The blend weights of the values
        read_again INTEGER NOT NULL DEFAULT 0 CHECK (read_again IN (0, 1)),  -- Read before its photos or the blend weights changed
        tries INTEGER NOT NULL DEFAULT 0,               -- Readings that failed in a row
        next_try_at TEXT,                               -- Not before this time
        older_photo INTEGER NOT NULL CHECK (older_photo IN (0, 1)),   -- Found going back through the library
        shown_photos INTEGER NOT NULL DEFAULT 0,        -- The photos in sight when the feed last told it
        change_seq INTEGER NOT NULL,                    -- Order of the change feed
        updated_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_meals_change ON meals(change_seq);",
    "CREATE INDEX IF NOT EXISTS idx_meals_time ON meals(started_at, ended_at);",
    "CREATE INDEX IF NOT EXISTS idx_meals_waiting ON meals(older_photo, started_at) WHERE (reading = 'pending' OR read_again = 1) AND state = 'active';",
    """
    -- One row for each photo the food step looked at: a photo without a meal was left out, and is not looked at again.
    CREATE TABLE IF NOT EXISTS item_food (
        minnex_item_id TEXT PRIMARY KEY,
        meal_id TEXT,
        dish TEXT,
        confidence REAL,
        model_hash TEXT,
        file_sha256 TEXT,
        taken_at TEXT,
        looked_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
    "CREATE INDEX IF NOT EXISTS idx_item_food_meal ON item_food(meal_id) WHERE meal_id IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_item_food_file ON item_food(file_sha256) WHERE file_sha256 IS NOT NULL;",
    """
    -- Why the last reading of a meal failed; gone once the meal is read.
    CREATE TABLE IF NOT EXISTS meal_reading_problems (
        meal_id TEXT PRIMARY KEY,
        problem TEXT NOT NULL,
        failed_at TEXT NOT NULL
    ) WITHOUT ROWID;
    """,
  });

  /// <summary>Metres between two positions, close enough for two photos of one table.</summary>
  public static double Metres(double latitudeA, double longitudeA, double latitudeB, double longitudeB)
  {
    const double metresPerDegree = 111_195;
    var north = (latitudeB - latitudeA) * metresPerDegree;
    var east = (longitudeB - longitudeA) * metresPerDegree * Math.Cos((latitudeA + latitudeB) / 2 * Math.PI / 180);
    return Math.Sqrt((north * north) + (east * east));
  }

  /// <summary>The next number of the change feed.</summary>
  public static long NextChange(SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT COALESCE(MAX(change_seq), 0) + 1 FROM meals;";
    return (long)command.ExecuteScalar()!;
  }

  /// <summary>
  /// The meal a photo joins: the active meal nearest in time within the gap at the same place. A position that is
  /// missing on either side says nothing against a meal.
  /// </summary>
  public static string? FindMeal(SqliteCommand command, DateTimeOffset takenAt, double? latitude, double? longitude)
  {
    command.Parameters.Clear();
    command.CommandText = """
        SELECT id, latitude, longitude, started_at, ended_at FROM meals
        WHERE state = 'active' AND started_at <= $latest AND ended_at >= $earliest;
        """;
    command.Parameters.AddWithValue("$latest", Utc(takenAt + MealGap));
    command.Parameters.AddWithValue("$earliest", Utc(takenAt - MealGap));
    using var reader = command.ExecuteReader();
    string? best = null;
    var bestGap = TimeSpan.MaxValue;
    while (reader.Read())
    {
      if (latitude is { } lat && longitude is { } lon && !reader.IsDBNull(1) && Metres(lat, lon, reader.GetDouble(1), reader.GetDouble(2)) > SamePlaceMetres)
      {
        continue;
      }

      var started = DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture);
      var ended = DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture);
      var gap = takenAt < started ? started - takenAt : takenAt > ended ? takenAt - ended : TimeSpan.Zero;
      if (gap < bestGap)
      {
        bestGap = gap;
        best = reader.GetString(0);
      }
    }

    return best;
  }

  /// <summary>Puts a photo in a meal, as a new meal or by widening the one it joins.</summary>
  public static string Join(SqliteCommand command, MealPhoto photo, bool olderPhoto, DateTimeOffset now)
  {
    var meal = FindMeal(command, photo.TakenAt, photo.Latitude, photo.Longitude);
    var change = NextChange(command);
    command.Parameters.Clear();
    if (meal is null)
    {
      meal = $"meal_{Guid.NewGuid():N}";
      command.CommandText = """
          INSERT INTO meals (id, state, started_at, ended_at, offset_minutes, latitude, longitude, reading, older_photo, shown_photos, change_seq, updated_at)
          VALUES ($id, 'active', $at, $at, $offset, $lat, $lon, 'pending', $older, 1, $change, $now);
          """;
      command.Parameters.AddWithValue("$older", olderPhoto ? 1 : 0);
      command.Parameters.AddWithValue("$offset", (object?)photo.OffsetMinutes ?? DBNull.Value);
      command.Parameters.AddWithValue("$lat", (object?)photo.Latitude ?? DBNull.Value);
      command.Parameters.AddWithValue("$lon", (object?)photo.Longitude ?? DBNull.Value);
    }
    else
    {
      command.CommandText = """
          UPDATE meals SET started_at = MIN(started_at, $at), ended_at = MAX(ended_at, $at),
              latitude = COALESCE(latitude, $lat), longitude = COALESCE(longitude, $lon), shown_photos = shown_photos + 1,
              read_again = CASE WHEN reading = 'done' THEN 1 ELSE read_again END, change_seq = $change, updated_at = $now
          WHERE id = $id;
          """;
      command.Parameters.AddWithValue("$lat", (object?)photo.Latitude ?? DBNull.Value);
      command.Parameters.AddWithValue("$lon", (object?)photo.Longitude ?? DBNull.Value);
    }

    command.Parameters.AddWithValue("$id", meal);
    command.Parameters.AddWithValue("$at", Utc(photo.TakenAt));
    command.Parameters.AddWithValue("$change", change);
    command.Parameters.AddWithValue("$now", Utc(now));
    command.ExecuteNonQuery();
    return meal;
  }

  /// <summary>Keeps what Node read in a meal and on its photos. Not food takes the meal away, and its photos stay looked at.</summary>
  public static void StoreReading(SqliteCommand command, string mealId, MealReading reading, DateTimeOffset now)
  {
    var change = NextChange(command);
    command.Parameters.Clear();
    command.CommandText = """
        UPDATE meals SET state = $state, dish = $dish, confidence = $confidence, reading = $reading, items = $items,
            nutrients = $nutrients, model_hash = $model, blend = $blend, read_again = 0, tries = 0, next_try_at = NULL, change_seq = $change, updated_at = $now
        WHERE id = $id;
        """;
    command.Parameters.AddWithValue("$blend", (object?)reading.Blend ?? DBNull.Value);
    command.Parameters.AddWithValue("$id", mealId);
    command.Parameters.AddWithValue("$state", reading.Food ? Active : Removed);
    command.Parameters.AddWithValue("$dish", (object?)reading.Dish ?? DBNull.Value);
    command.Parameters.AddWithValue("$confidence", reading.Confidence);
    command.Parameters.AddWithValue("$reading", reading.Reading);
    command.Parameters.AddWithValue("$items", (object?)reading.Items?.ToJsonString() ?? DBNull.Value);
    command.Parameters.AddWithValue("$nutrients", (object?)reading.Nutrients?.ToJsonString() ?? DBNull.Value);
    command.Parameters.AddWithValue("$model", (object?)reading.ModelHash ?? DBNull.Value);
    command.Parameters.AddWithValue("$change", change);
    command.Parameters.AddWithValue("$now", Utc(now));
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    command.CommandText = "DELETE FROM meal_reading_problems WHERE meal_id = $id;";
    command.Parameters.AddWithValue("$id", mealId);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    command.CommandText = "UPDATE item_food SET dish = $dish, confidence = $confidence, model_hash = $model WHERE meal_id = $id;";
    command.Parameters.AddWithValue("$id", mealId);
    command.Parameters.AddWithValue("$dish", (object?)reading.Dish ?? DBNull.Value);
    command.Parameters.AddWithValue("$confidence", reading.Confidence);
    command.Parameters.AddWithValue("$model", (object?)reading.ModelHash ?? DBNull.Value);
    command.ExecuteNonQuery();
    if (reading.Blend is { } blend)
    {
      // New blend weights, or a reader where there was none: the others come again, in the background, and stay as they
      // are until then.
      command.Parameters.Clear();
      command.CommandText = "UPDATE meals SET read_again = 1 WHERE state = 'active' AND read_again = 0 AND (reading = 'off' OR (reading = 'done' AND blend IS NOT $blend));";
      command.Parameters.AddWithValue("$blend", blend);
      command.ExecuteNonQuery();
    }
  }

  /// <summary>The photos of a meal now.</summary>
  public static int PhotoCount(SqliteCommand command, string mealId)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT COUNT(*) FROM item_food WHERE meal_id = $id;";
    command.Parameters.AddWithValue("$id", mealId);
    return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  /// <summary>A reading failed: nothing changes on the meal, why is kept, and it is tried again later, each time later.</summary>
  public static void Failed(SqliteCommand command, string mealId, DateTimeOffset now, string? problem = null)
  {
    command.Parameters.Clear();
    command.CommandText = "SELECT tries FROM meals WHERE id = $id;";
    command.Parameters.AddWithValue("$id", mealId);
    var tries = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) + 1;
    var wait = TimeSpan.FromMinutes(Math.Min(5 * Math.Pow(2, Math.Min(tries - 1, 10)), MostRetryMinutes));
    command.Parameters.Clear();
    command.CommandText = "UPDATE meals SET tries = $tries, next_try_at = $next WHERE id = $id;";
    command.Parameters.AddWithValue("$id", mealId);
    command.Parameters.AddWithValue("$tries", tries);
    command.Parameters.AddWithValue("$next", Utc(now + wait));
    command.ExecuteNonQuery();
    if (string.IsNullOrWhiteSpace(problem))
    {
      return;
    }

    command.Parameters.Clear();
    command.CommandText = """
        INSERT INTO meal_reading_problems (meal_id, problem, failed_at) VALUES ($id, $problem, $now)
        ON CONFLICT (meal_id) DO UPDATE SET problem = excluded.problem, failed_at = excluded.failed_at;
        """;
    command.Parameters.AddWithValue("$id", mealId);
    command.Parameters.AddWithValue("$problem", problem.Length <= MostProblemLength ? problem : problem[..MostProblemLength]);
    command.Parameters.AddWithValue("$now", Utc(now));
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// Brings the meals to the photos they show: a meal whose photos are all gone or out of sight is removed and comes back
  /// with a photo in sight; a meal that shows fewer photos takes its time from those and is read again, so a hidden photo
  /// leaves nothing in it. Each change goes on the feed, so Health hears of it. A meal Node took for no food stays removed.
  /// </summary>
  public static int Reconcile(SqliteCommand command, DateTimeOffset now)
  {
    command.Parameters.Clear();
    command.CommandText = $"""
        WITH seen AS (
            SELECT meal.id, COUNT(food.minnex_item_id) AS visible, MIN(food.taken_at) AS first, MAX(food.taken_at) AS last
            FROM meals AS meal
            LEFT JOIN item_food AS food ON food.meal_id = meal.id AND {ShownItems.Where("food.minnex_item_id")}
            WHERE meal.state = 'active' OR meal.confidence IS NULL OR meal.confidence >= {FoodThreshold.ToString(CultureInfo.InvariantCulture)}
            GROUP BY meal.id),
        changed AS (
            SELECT seen.*, ROW_NUMBER() OVER (ORDER BY seen.id) AS place
            FROM seen JOIN meals ON meals.id = seen.id
            WHERE seen.visible <> meals.shown_photos OR (meals.state = 'active') <> (seen.visible > 0))
        UPDATE meals SET
            state = CASE WHEN changed.visible > 0 THEN 'active' ELSE 'removed' END,
            read_again = CASE WHEN changed.visible > 0 AND changed.visible < meals.shown_photos AND meals.reading = 'done' THEN 1 ELSE meals.read_again END,
            started_at = COALESCE(changed.first, meals.started_at),
            ended_at = COALESCE(changed.last, meals.ended_at),
            shown_photos = changed.visible,
            change_seq = (SELECT COALESCE(MAX(change_seq), 0) FROM meals) + changed.place,
            updated_at = $now
        FROM changed WHERE meals.id = changed.id;
        """;
    command.Parameters.AddWithValue("$now", Utc(now));
    return command.ExecuteNonQuery();
  }

  /// <summary>The score from which Node calls a photo food.</summary>
  public const double FoodThreshold = 0.5;

  public static string Utc(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

/// <summary>A photo that goes into a meal.</summary>
internal sealed record MealPhoto(string MinnexItemId, DateTimeOffset TakenAt, int? OffsetMinutes, double? Latitude, double? Longitude, string? FileSha256);

/// <summary>What Node read in one meal.</summary>
public sealed record MealReading(bool Food, double Confidence, string Reading, string? Dish, JsonArray? Items, JsonObject? Nutrients, string? ModelHash, string? Blend = null)
{
  /// <summary>The reading of a succeeded <c>food.recognize</c> job.</summary>
  public static MealReading Of(JsonObject result, string? modelHash)
  {
    var food = result["food"]?.GetValueKind() == JsonValueKind.True;
    var items = result["items"] as JsonArray;
    var names = items?.OfType<JsonObject>().Select(item => item["name"]?.GetValue<string>()).Where(name => !string.IsNullOrWhiteSpace(name)).Take(3).ToArray();
    return new MealReading(
        food,
        result["foodScore"]?.GetValue<double>() ?? 0,
        result["reading"]?.GetValue<string>() == MealStore.Done ? MealStore.Done : MealStore.Off,
        names is { Length: > 0 } ? string.Join(", ", names) : null,
        items?.DeepClone() as JsonArray,
        result["nutrients"]?.DeepClone() as JsonObject,
        modelHash,
        result["blend"]?.GetValue<string>());
  }
}

/// <summary>The meals as other apps read them (photos.meals.list).</summary>
internal static class MealQueries
{
  public const int DefaultLimit = 100;
  public const int MostLimit = 500;

  /// <summary>Meals by the change feed: after <paramref name="since"/>, oldest change first.</summary>
  public static JsonObject List(SqliteConnection connection, long since, string? from, string? to, int limit)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, state, updated_at, started_at, ended_at, offset_minutes, latitude, longitude, dish, confidence, reading, items, nutrients, change_seq
        FROM meals
        WHERE change_seq > $since AND ($from IS NULL OR started_at >= $from) AND ($to IS NULL OR started_at < $to)
        ORDER BY change_seq LIMIT $limit;
        """;
    command.Parameters.AddWithValue("$since", since);
    command.Parameters.AddWithValue("$from", (object?)from ?? DBNull.Value);
    command.Parameters.AddWithValue("$to", to is null ? DBNull.Value : DateOnly.ParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    command.Parameters.AddWithValue("$limit", limit + 1);
    var meals = Read(command);
    var more = meals.Count > limit;
    var page = meals.Take(limit).ToList();
    var last = page.Count > 0 ? page[^1].Seq : since;
    var items = new JsonArray();
    foreach (var meal in page)
    {
      items.Add(WithPhotos(connection, meal.Json));
    }

    var cursor = last.ToString(CultureInfo.InvariantCulture);
    return new JsonObject { ["items"] = items, ["next"] = more ? cursor : null, ["since"] = cursor };
  }

  /// <summary>One meal, or null.</summary>
  public static JsonObject? Get(SqliteConnection connection, string id)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, state, updated_at, started_at, ended_at, offset_minutes, latitude, longitude, dish, confidence, reading, items, nutrients, change_seq
        FROM meals WHERE id = $id;
        """;
    command.Parameters.AddWithValue("$id", id);
    return Read(command).FirstOrDefault() is { } meal ? WithPhotos(connection, meal.Json) : null;
  }

  private static List<(JsonObject Json, long Seq)> Read(SqliteCommand command)
  {
    var meals = new List<(JsonObject, long)>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var state = reader.GetString(1);
      var meal = new JsonObject { ["id"] = reader.GetString(0), ["state"] = state, ["updatedAt"] = reader.GetString(2) };
      if (state == MealStore.Active)
      {
        meal["startedAt"] = reader.GetString(3);
        meal["endedAt"] = reader.GetString(4);
        meal["offsetMinutes"] = reader.IsDBNull(5) ? null : reader.GetInt32(5);
        meal["place"] = reader.IsDBNull(6) ? null : new JsonObject { ["latitude"] = reader.GetDouble(6), ["longitude"] = reader.GetDouble(7) };
        meal["dish"] = reader.IsDBNull(8) ? null : reader.GetString(8);
        meal["confidence"] = reader.IsDBNull(9) ? null : reader.GetDouble(9);
        meal["reading"] = reader.GetString(10);
        meal["items"] = reader.IsDBNull(11) ? new JsonArray() : JsonNode.Parse(reader.GetString(11));
        meal["nutrients"] = reader.IsDBNull(12) ? null : JsonNode.Parse(reader.GetString(12));
      }

      meals.Add((meal, reader.GetInt64(13)));
    }

    return meals;
  }

  /// <summary>The photos in sight of an active meal: a hidden photo gives no hash, no time and no thumbnail.</summary>
  private static JsonObject WithPhotos(SqliteConnection connection, JsonObject meal)
  {
    if (meal["state"]?.GetValue<string>() != MealStore.Active)
    {
      return meal;
    }

    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT food.file_sha256, food.taken_at
        FROM item_food AS food
        WHERE food.meal_id = $id AND {ShownItems.Where("food.minnex_item_id")} AND food.file_sha256 IS NOT NULL
        ORDER BY food.taken_at, food.minnex_item_id;
        """;
    command.Parameters.AddWithValue("$id", meal["id"]!.GetValue<string>());
    var photos = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var sha256 = reader.GetString(0);
      photos.Add(new JsonObject { ["sha256"] = sha256, ["takenAt"] = reader.GetString(1), ["thumbnailUrl"] = $"/api/v1/files/{MealThumbnails.FilePrefix}{sha256}" });
    }

    meal["photos"] = photos;
    return meal;
  }

  /// <summary>Whether the file of a meal photo in sight: the minnex item it is, or null.</summary>
  public static string? PhotoOfFile(SqliteConnection connection, string sha256)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT food.minnex_item_id
        FROM item_food AS food
        WHERE food.file_sha256 = $sha AND food.meal_id IS NOT NULL AND {ShownItems.Where("food.minnex_item_id")}
        LIMIT 1;
        """;
    command.Parameters.AddWithValue("$sha", sha256);
    return command.ExecuteScalar() as string;
  }
}

/// <summary>The thumbnails of meal photos, the only files other apps get: a stable address by the hash of the photo.</summary>
internal static class MealThumbnails
{
  public const string FilePrefix = "photo-";
}

/// <summary>The food part of a photo's details.</summary>
internal sealed class MealDetailPart : IMinnexItemDetailPart
{
  public string Include => "food";

  public void Write(Utf8JsonWriter writer, SqliteConnection connection, string minnexItemId, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(writer);
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT food.dish, food.confidence, food.model_hash, meal.id, meal.reading, meal.nutrients, meal.state
        FROM item_food AS food JOIN meals AS meal ON meal.id = food.meal_id
        WHERE food.minnex_item_id = $id;
        """;
    command.Parameters.AddWithValue("$id", minnexItemId);
    using var reader = command.ExecuteReader();
    writer.WriteStartObject();
    if (reader.Read() && reader.GetString(6) == MealStore.Active)
    {
      writer.WriteString("mealId", reader.GetString(3));
      writer.WriteString("reading", reader.GetString(4));
      if (!reader.IsDBNull(0))
      {
        writer.WriteString("dish", reader.GetString(0));
      }

      if (!reader.IsDBNull(1))
      {
        writer.WriteNumber("confidence", reader.GetDouble(1));
      }

      if (!reader.IsDBNull(2))
      {
        writer.WriteString("modelHash", reader.GetString(2));
      }

      if (!reader.IsDBNull(5))
      {
        writer.WritePropertyName("nutrients");
        writer.WriteRawValue(reader.GetString(5));
      }
    }

    writer.WriteEndObject();
  }
}
