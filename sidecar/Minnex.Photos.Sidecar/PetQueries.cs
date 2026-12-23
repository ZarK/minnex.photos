using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// What "Add to pet" and "Add a pet" read: the pets with their photos' counts, cover and owners. A pet is a person
/// record of the pet kind; the photos of a pet are those put with it and those the people engine has it in
/// (<c>pet_photo_members</c>). Counts stop at <see cref="MaxCounted"/>, so no read counts the library: a pet of many
/// photos says "1,000+". The pet page reads a pet as the people pages read a person (<see cref="PeopleQueries"/>).
/// </summary>
internal sealed class PetQueries
{
  /// <summary>The most photos a count counts; a count that reaches it says there are more.</summary>
  public const int MaxCounted = 1_000;

  private readonly string databasePath;

  public PetQueries(string databasePath)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
    this.databasePath = databasePath;
  }

  /// <summary>The pets the library has, and the short list of species a pet is one of.</summary>
  public JsonObject List()
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    var pets = new JsonArray();
    foreach (var id in PetIds(connection))
    {
      pets.Add(Pet(connection, id));
    }

    var species = new JsonArray();
    foreach (var key in PetSpecies.Listed)
    {
      species.Add(new JsonObject { ["key"] = key, ["label"] = PetSpecies.Label(key) });
    }

    return new JsonObject { ["pets"] = pets, ["species"] = species };
  }

  /// <summary>One pet, or null when no pet has the id.</summary>
  public JsonObject? Get(string petId)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    return Pet(connection, petId) is { } pet && pet["id"] is not null ? pet : null;
  }

  /// <summary>Runs a count whose read stops one past <see cref="MaxCounted"/>.</summary>
  private static (int Count, bool More) Capped(SqliteCommand command)
  {
    command.Parameters.AddWithValue("$cap", MaxCounted + 1);
    var count = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    return (Math.Min(count, MaxCounted), count > MaxCounted);
  }

  private static List<string> PetIds(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT p.id FROM persons AS p
        WHERE p.kind = 'pet' AND p.state = 'active' AND p.merged_into_person_id IS NULL
        ORDER BY COALESCE(p.favourite, 0) DESC, p.name, p.id;
        """;
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      ids.Add(reader.GetString(0));
    }

    return ids;
  }

  /// <summary>The pet, or an empty object when no pet has the id.</summary>
  private static JsonObject Pet(SqliteConnection connection, string petId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT id, name, species, born, died, COALESCE(favourite, 0), COALESCE(hidden, 0), cover_minnex_item_id
        FROM persons WHERE id = $id AND kind = 'pet' AND state = 'active' AND merged_into_person_id IS NULL;
        """;
    command.Parameters.AddWithValue("$id", petId);
    using var reader = command.ExecuteReader();
    if (!reader.Read())
    {
      return new JsonObject();
    }

    var species = reader.IsDBNull(2) ? null : reader.GetString(2);
    var cover = reader.IsDBNull(7) ? null : reader.GetString(7);
    var pet = new JsonObject
    {
      ["id"] = reader.GetString(0),
      ["name"] = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
      ["species"] = species,
      ["speciesLabel"] = species is null ? "Pet" : PetSpecies.Label(species),
      ["born"] = reader.IsDBNull(3) ? null : reader.GetString(3),
      ["died"] = reader.IsDBNull(4) ? null : reader.GetString(4),
      ["favourite"] = reader.GetInt64(5) == 1,
      ["hidden"] = reader.GetInt64(6) == 1,
    };
    pet["alsoCalled"] = Strings(connection, "SELECT alias FROM person_aliases WHERE person_id = $id ORDER BY alias_key;", petId);
    pet["circles"] = Strings(connection, "SELECT circle_name FROM person_circles WHERE person_id = $id ORDER BY circle_key;", petId);
    var (count, more) = PhotoCount(connection, petId);
    pet["photoCount"] = count;
    pet["photoCountMore"] = more;
    pet["cover"] = Cover(connection, petId, cover);
    pet["owners"] = Owners(connection, petId);
    return pet;
  }

  /// <summary>
  /// The photos of a pet in the library that are not kept out of sight (<see cref="ShownItems.KeptOut"/>), as the
  /// Library counts the pet's value, up to <see cref="MaxCounted"/>: a hidden pet's own page counts its photos, which any
  /// other hidden person or pet in them still veils.
  /// </summary>
  private static (int Count, bool More) PhotoCount(SqliteConnection connection, string petId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT COUNT(*) FROM (SELECT 1 FROM pet_photo_members AS p
        JOIN minnex_items AS m ON m.id = p.minnex_item_id AND m.state = 'active'
        WHERE p.pet_id = $pet AND NOT {ShownItems.KeptOut("m.id", "$pet")}
        LIMIT $cap);
        """;
    command.Parameters.AddWithValue("$pet", petId);
    return Capped(command);
  }

  /// <summary>How many of a pet's newest photos a cover is looked for in, when the one chosen cannot be drawn as it is.</summary>
  private const int CoverCandidates = 200;

  /// <summary>
  /// Indexed SQL selecting a pet's explicit chosen cover or the highest-scoring clear photo among its newest
  /// <see cref="CoverCandidates"/> active photos (bounding per-pet read cost on large libraries).
  /// </summary>
  internal static string CoverSql(bool hasPickScores, bool hasReadings, bool hasColor)
  {
    var scoreExpr = (hasPickScores ? "COALESCE(ps.pick_score, 40.0)" : "40.0")
        + (hasColor ? " + CASE WHEN cp.brightness IS NULL THEN 0.0 WHEN cp.brightness BETWEEN 25 AND 75 THEN 4.0 ELSE -6.0 END" : string.Empty)
        + (hasReadings ? " + CASE WHEN ir.sharpness_raw IS NULL THEN 0.0 WHEN ir.sharpness_raw > 0 THEN MIN(6.0, ir.sharpness_raw / 100.0) ELSE 0.0 END" : string.Empty);
    return $"""
        WITH newest AS (
            SELECT m.id, m.captured_at, m.ordinal
            FROM pet_photo_members AS p
            JOIN minnex_items AS m ON m.id = p.minnex_item_id AND m.state = 'active'
            WHERE p.pet_id = $pet
            ORDER BY m.captured_at DESC, m.ordinal DESC
            LIMIT $candidates
        )
        SELECT cover.id FROM (
            SELECT $chosen AS id, 0 AS rank WHERE $chosen IS NOT NULL
              AND EXISTS (SELECT 1 FROM pet_photo_members WHERE pet_id = $pet AND minnex_item_id = $chosen)
            UNION ALL
            SELECT id, rank FROM (
                SELECT n.id AS id,
                       ROW_NUMBER() OVER (ORDER BY ({scoreExpr}) DESC, n.captured_at DESC, n.ordinal DESC) AS rank
                FROM newest AS n
                {(hasPickScores ? "LEFT JOIN pick_scores AS ps ON ps.minnex_item_id = n.id" : string.Empty)}
                {(hasReadings ? "LEFT JOIN image_readings AS ir ON ir.minnex_item_id = n.id" : string.Empty)}
                {(hasColor ? "LEFT JOIN color_profiles AS cp ON cp.minnex_item_id = n.id" : string.Empty)})) AS cover
        WHERE {ShownItems.Clear("cover.id", "$pet")}
        ORDER BY cover.rank LIMIT 1;
        """;
  }

  /// <summary>
  /// The cover the user chose, else the highest-scoring clear photo among the pet's newest <see cref="CoverCandidates"/>
  /// photos by <c>pick_score</c>, exposure, and sharpness (falling back to most recent capture time when scores tie):
  /// one the library draws as it is (<see cref="ShownItems.Clear"/>), never one blurred, not checked yet or kept out,
  /// so the People page never shows a picture the Library would veil.
  /// </summary>
  private static JsonNode? Cover(SqliteConnection connection, string petId, string? chosen)
  {
    var hasPickScores = PipelineSqlite.TableExists(connection, "pick_scores");
    var hasReadings = PipelineSqlite.TableExists(connection, "image_readings");
    var hasColor = PipelineSqlite.TableExists(connection, "color_profiles");
    using var command = connection.CreateCommand();
    command.CommandText = CoverSql(hasPickScores, hasReadings, hasColor);
    command.Parameters.AddWithValue("$pet", petId);
    command.Parameters.AddWithValue("$chosen", (object?)chosen ?? DBNull.Value);
    command.Parameters.AddWithValue("$candidates", CoverCandidates);
    return command.ExecuteScalar() is string minnexItemId ? new JsonObject { ["minnexItemId"] = minnexItemId } : null;
  }

  /// <summary>The cover of a pet as a person read shows it: the photo the user chose, else the highest-scoring clear photo among its newest 200; null without one.</summary>
  internal static string? CoverOf(SqliteConnection connection, string petId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT cover_minnex_item_id FROM persons WHERE id = $id AND kind = 'pet';";
    command.Parameters.AddWithValue("$id", petId);
    var chosen = command.ExecuteScalar() as string;
    return Cover(connection, petId, chosen)?["minnexItemId"]?.GetValue<string>();
  }

  /// <summary>The persons a pet belongs to, by name.</summary>
  internal static List<(string PersonId, string Name)> OwnersOf(SqliteConnection connection, string petId) =>
      Owners(connection, petId).Select(owner => (owner!["personId"]!.GetValue<string>(), owner["name"]!.GetValue<string>())).ToList();

  private static JsonArray Owners(SqliteConnection connection, string petId)
  {
    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT o.id, COALESCE(o.name, '') FROM person_links AS l
        JOIN persons AS o ON o.id = CASE WHEN l.person_a_id = $id THEN l.person_b_id ELSE l.person_a_id END
        WHERE ((l.kind = 'owner' AND l.person_b_id = $id) OR (l.kind = 'pet' AND l.person_a_id = $id)) AND o.state = 'active' AND o.merged_into_person_id IS NULL AND COALESCE(o.hidden, 0) = 0
        ORDER BY o.name, o.id;
        """;
    command.Parameters.AddWithValue("$id", petId);
    var owners = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      owners.Add(new JsonObject { ["personId"] = reader.GetString(0), ["name"] = reader.GetString(1) });
    }

    return owners;
  }

  private static JsonArray Strings(SqliteConnection connection, string sql, string id)
  {
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    command.Parameters.AddWithValue("$id", id);
    var values = new JsonArray();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      values.Add(reader.GetString(0));
    }

    return values;
  }
}
