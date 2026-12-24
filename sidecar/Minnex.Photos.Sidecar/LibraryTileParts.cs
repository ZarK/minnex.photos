// What a tile shows about who and where besides its picture: the named people in it, with their faces,
// and the name of the place it was taken at.

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The named people of each minnex item, left to right as their faces lie in the picture: each with the
/// crop of their face in this photo, else their portrait. Hidden people are left out.
/// </summary>
internal sealed class FacesTilePart : ILibraryTilePart
{
  public string Name => "faces";

  public IReadOnlyList<JsonNode?> Read(SqliteConnection connection, IReadOnlyList<string> minnexItemIds, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var values = new JsonNode?[minnexItemIds.Count];
    if (minnexItemIds.Count == 0 || !TileParts.Has(connection, "item_people") || !TileParts.Has(connection, "persons"))
    {
      return values;
    }

    var withFaces = TileParts.Has(connection, "faces") && TileParts.Has(connection, "face_people");
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT ip.minnex_item_id, p.id, p.name, {(withFaces ? "own.id, own.box_x" : "NULL, NULL")}, p.portrait_face_id
        FROM item_people AS ip
        INNER JOIN persons AS p ON p.id = ip.person_id
        {(withFaces ? """
        LEFT JOIN (
          SELECT f.minnex_item_id, fp.owner_person_id, f.id, f.box_x,
                 ROW_NUMBER() OVER (PARTITION BY f.minnex_item_id, fp.owner_person_id ORDER BY f.box_w * f.box_h DESC) AS pick
          FROM faces AS f INNER JOIN face_people AS fp ON fp.face_id = f.id
          WHERE f.state = 'current' AND fp.owner_person_id IS NOT NULL AND f.minnex_item_id IN (SELECT value FROM json_each($ids))
        ) AS own ON own.minnex_item_id = ip.minnex_item_id AND own.owner_person_id = p.id AND own.pick = 1
        """ : "")}
        WHERE ip.minnex_item_id IN (SELECT value FROM json_each($ids))
          AND p.name IS NOT NULL AND COALESCE(p.hidden, 0) = 0 AND p.merged_into_person_id IS NULL AND COALESCE(p.state, 'active') = 'active';
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    var byItem = new Dictionary<string, List<(string PersonId, string Name, string? FaceId, double X)>>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        var id = reader.GetString(0);
        if (!byItem.TryGetValue(id, out var list))
        {
          byItem[id] = list = new List<(string, string, string?, double)>();
        }

        var face = reader.IsDBNull(3) ? (reader.IsDBNull(5) ? null : reader.GetString(5)) : reader.GetString(3);
        list.Add((reader.GetString(1), reader.GetString(2), face, reader.IsDBNull(4) ? 2 : reader.GetDouble(4)));
      }
    }

    for (var index = 0; index < minnexItemIds.Count; index++)
    {
      if (byItem.TryGetValue(minnexItemIds[index], out var people))
      {
        values[index] = new JsonArray(people.OrderBy(person => person.X).ThenBy(person => person.Name, StringComparer.Ordinal).Select(person => (JsonNode?)new JsonObject
        {
          ["personId"] = person.PersonId,
          ["name"] = person.Name,
          ["cropUrl"] = person.FaceId is null ? null : $"/api/app/faces/{Uri.EscapeDataString(person.FaceId)}/crop",
        }).ToArray());
      }
    }

    return values;
  }
}

/// <summary>The name of the place each minnex item was taken at; an unnamed area says roughly where it is.</summary>
internal sealed class PlaceTilePart : ILibraryTilePart
{
  private const string AreaPrefix = "Photo area near ";

  public string Name => "place";

  public IReadOnlyList<JsonNode?> Read(SqliteConnection connection, IReadOnlyList<string> minnexItemIds, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var values = new JsonNode?[minnexItemIds.Count];
    if (minnexItemIds.Count == 0 || !TileParts.Has(connection, "item_places") || !TileParts.Has(connection, "places"))
    {
      return values;
    }

    using var command = connection.CreateCommand();
    command.CommandText = """
        SELECT i.minnex_item_id, p.name FROM item_places AS i INNER JOIN places AS p ON p.id = i.place_id
        WHERE i.context_only = 0 AND i.minnex_item_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    var names = new Dictionary<string, string>(StringComparer.Ordinal);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        var name = reader.GetString(1);
        names[reader.GetString(0)] = name.StartsWith(AreaPrefix, StringComparison.Ordinal) ? $"Near {name[AreaPrefix.Length..]}" : name;
      }
    }

    for (var index = 0; index < minnexItemIds.Count; index++)
    {
      values[index] = names.TryGetValue(minnexItemIds[index], out var name) ? name : null;
    }

    return values;
  }
}

internal static class TileParts
{
  public static bool Has(SqliteConnection connection, string table)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name);";
    command.Parameters.AddWithValue("$name", table);
    return command.ExecuteScalar() is long found && found == 1;
  }
}

/// <summary>
/// The rule every surface that reads the library's tables itself applies before it names, counts or
/// draws a minnex item, so it shows exactly what the Library shows: the item is not deleted and not kept
/// out of sight (<see cref="KeptOut"/>). Whether it shows is decided only by the user's settings, applied
/// to the check's result, and by what the user hid (a person or a pet, its folders, the Apple-hidden
/// choice); no surface adds a condition of its own. A trip, a day in earlier years or a workout never lets
/// a veiled photo through, not even as a count. A surface that shows photos before the library
/// takes them in (the Incoming view) leaves out only those kept out of sight.
/// </summary>
internal static class ShownItems
{
  /// <summary>
  /// An SQL condition that holds when the minnex item named by <paramref name="minnexItemId"/> (a column or parameter) may show.
  /// <paramref name="exceptPerson"/> (a parameter) names a hidden person or pet whose own page asks: their photos show there.
  /// </summary>
  public static string Where(string minnexItemId, string? exceptPerson = null) => $"""
      (EXISTS (SELECT 1 FROM minnex_items AS shown_item WHERE shown_item.id = {minnexItemId} AND shown_item.state = 'active')
       AND NOT {KeptOut(minnexItemId, exceptPerson)})
      """;

  /// <summary>
  /// An SQL condition that holds when the minnex item named by <paramref name="minnexItemId"/> may show (<see cref="Where"/>)
  /// and is clear: sensitivity detection is off, or the item is assessed and not flagged (<c>blurred</c>/<c>needs_review</c>),
  /// or unassessed when flagged photos are shown normally (unless marked <c>sensitive</c>) or explicitly marked <c>not_sensitive</c>.
  /// </summary>
  public static string Clear(string minnexItemId, string? exceptPerson = null) => $"""
      ({Where(minnexItemId, exceptPerson)}
       AND (NOT ({SensitivityEnabled})
            OR EXISTS (SELECT 1 FROM item_sensitivity AS clear_veil
                       WHERE clear_veil.minnex_item_id = {minnexItemId} AND clear_veil.assessed = 1
                         AND clear_veil.state NOT IN ('blurred', 'needs_review'))
            OR ({Unchecked(minnexItemId)}
                AND (({FlaggedShown}
                      AND NOT EXISTS (SELECT 1 FROM sensitive_content_overrides AS clear_override
                                      WHERE clear_override.minnex_item_id = {minnexItemId}
                                        AND clear_override.override_state = '{Sensitive}'))
                     OR EXISTS (SELECT 1 FROM sensitive_content_overrides AS clear_override
                                WHERE clear_override.minnex_item_id = {minnexItemId}
                                  AND clear_override.override_state = '{NotSensitive}')))))
      """;

  /// <summary>
  /// An SQL condition that holds when the minnex item named by <paramref name="minnexItemId"/> is kept out of sight
  /// wherever it would be drawn: sensitivity detection is enabled and its check put it out of sight (or it has no assessment
  /// while flagged photos are hidden), it shows a person or a pet the user hid (<see cref="ShowsHiddenPerson"/>), it was
  /// left out through its folders, or it is hidden in Apple Photos.
  /// </summary>
  public static string KeptOut(string minnexItemId, string? exceptPerson = null) => $"""
      (({SensitivityEnabled}
        AND EXISTS (SELECT 1 FROM item_sensitivity AS kept_veil
                    WHERE kept_veil.minnex_item_id = {minnexItemId} AND kept_veil.assessed = 1 AND kept_veil.out_of_sight = 1))
       OR {UncheckedKeptOut(minnexItemId)}
       OR {ShowsHiddenPerson(minnexItemId, exceptPerson)}
       OR EXISTS (SELECT 1 FROM left_out_photos AS kept_out_photo WHERE kept_out_photo.minnex_item_id = {minnexItemId})
       OR {AppleHidden(minnexItemId)})
      """;

  /// <summary>An SQL condition that holds while sensitivity detection is enabled (<c>sensitive.enabled</c>; off by default).</summary>
  public static readonly string SensitivityEnabled =
      $"COALESCE((SELECT json_extract(value, '$') FROM library_settings WHERE key = '{IntentSettings.SensitiveEnabled}'), {(SensitivitySettings.Default.Checking ? 1 : 0)}) = 1";

  /// <summary>An SQL condition that holds while sensitivity detection is on and hides flagged photos (the <c>sensitive.flagged</c> setting).</summary>
  public static readonly string FlaggedHidden =
      $"({SensitivityEnabled} AND COALESCE((SELECT json_extract(value, '$') FROM library_settings WHERE key = '{IntentSettings.SensitiveFlagged}'), '{SensitivityNames.Display(SensitivitySettings.Default.Flagged)}') = '{SensitivityNames.Display(FlaggedDisplay.Hide)}')";

  /// <summary>An SQL condition that holds while sensitivity detection is off or shows flagged photos normally.</summary>
  public static readonly string FlaggedShown =
      $"(NOT ({SensitivityEnabled}) OR COALESCE((SELECT json_extract(value, '$') FROM library_settings WHERE key = '{IntentSettings.SensitiveFlagged}'), '{SensitivityNames.Display(SensitivitySettings.Default.Flagged)}') = '{SensitivityNames.Display(FlaggedDisplay.Show)}')";

  private static readonly string Sensitive = SensitiveOverrides.ToStored(SensitiveOverride.Sensitive);

  private static readonly string NotSensitive = SensitiveOverrides.ToStored(SensitiveOverride.NotSensitive);

  /// <summary>An SQL condition that holds when the minnex item named by <paramref name="minnexItemId"/> has no sensitivity assessment: its check has not run, or failed.</summary>
  public static string Unchecked(string minnexItemId) =>
      $"NOT EXISTS (SELECT 1 FROM item_sensitivity AS checked_veil WHERE checked_veil.minnex_item_id = {minnexItemId} AND checked_veil.assessed = 1)";

  /// <summary>
  /// An SQL condition that holds when the minnex item named by <paramref name="minnexItemId"/> has no assessment
  /// (<see cref="Unchecked"/>) and is kept out of sight as a flagged photo is (<see cref="SensitivityVeil.Unchecked"/>):
  /// the library hides flagged photos and the user did not mark the item not sensitive.
  /// </summary>
  public static string UncheckedKeptOut(string minnexItemId) => $"""
      ({FlaggedHidden}
       AND {Unchecked(minnexItemId)}
       AND COALESCE((SELECT chosen_veil.override_state FROM sensitive_content_overrides AS chosen_veil WHERE chosen_veil.minnex_item_id = {minnexItemId}), '{Sensitive}') = '{Sensitive}')
      """;

  /// <summary>
  /// An SQL condition that holds while the library keeps photos hidden in Apple Photos out of sight (the <c>apple.hidden</c>
  /// setting is not <c>show</c>; absent, it hides).
  /// </summary>
  public static readonly string AppleHiddenOn =
      $"COALESCE((SELECT json_extract(value, '$') FROM library_settings WHERE key = '{IntentSettings.AppleHidden}'), 'hide') <> 'show'";

  /// <summary>
  /// An SQL condition that holds when the minnex item named by <paramref name="minnexItemId"/> is hidden in Apple Photos (the record
  /// of any active copy says so: the photo is the unit, so all its copies hide with it) while the library hides such photos
  /// (<see cref="AppleHiddenOn"/>). A frame of a burst Apple Photos did not pick is not hidden by that.
  /// </summary>
  public static string AppleHidden(string minnexItemId) => $"""
      ({AppleHiddenOn}
       AND EXISTS (SELECT 1 FROM item_apple_records AS kept_apple WHERE kept_apple.minnex_item_id = {minnexItemId} AND kept_apple.hidden = 1))
      """;

  /// <summary>The minnex items hidden in Apple Photos that are kept out of sight (<see cref="AppleHidden"/>), as one set.</summary>
  public static readonly string AppleHiddenPhotos = $"""
      SELECT c.minnex_item_id
      FROM (SELECT 1 WHERE {AppleHiddenOn}) AS _apple_hide_gate
      CROSS JOIN apple_photos_records AS a INDEXED BY idx_apple_photos_records_hidden
      CROSS JOIN file_copies AS c INDEXED BY idx_file_copies_active_revision
          ON c.active_revision_id = a.revision_id AND c.active_revision_id IS NOT NULL AND c.state <> 'replaced'
      WHERE a.hidden = 1
      """;

  /// <summary>
  /// An SQL condition that holds when the minnex item named by <paramref name="minnexItemId"/> shows a person the user hid
  /// (by a face or a name in its files: <c>item_people</c>) or is a photo the user put with a pet they hid
  /// (<c>pet_photo_members</c>: the photos put with it and the photos of the animals matched with it; only a pet's, so rows kept for a pet that became a person again veil nothing). The one rule
  /// of who veils a photo; <paramref name="exceptPerson"/> (a parameter) leaves out the person or pet whose own surface asks.
  /// </summary>
  public static string ShowsHiddenPerson(string minnexItemId, string? exceptPerson = null)
  {
    var person = exceptPerson is null ? string.Empty : $" AND kept_person.id <> {exceptPerson}";
    var pet = exceptPerson is null ? string.Empty : $" AND kept_pet.id <> {exceptPerson}";
    return $"""
        (EXISTS (SELECT 1 FROM item_people AS kept_people JOIN persons AS kept_person ON kept_person.id = kept_people.person_id
                 WHERE kept_people.minnex_item_id = {minnexItemId} AND COALESCE(kept_person.hidden, 0) = 1{person})
         OR EXISTS (SELECT 1 FROM pet_photo_members AS kept_pet_photo JOIN persons AS kept_pet ON kept_pet.id = kept_pet_photo.pet_id
                    WHERE kept_pet_photo.minnex_item_id = {minnexItemId} AND {HiddenPet("kept_pet")}{pet}))
        """;
  }

  /// <summary>An SQL condition on the persons row <paramref name="person"/> (an alias): a pet the user hid that is still in the library.</summary>
  public static string HiddenPet(string person) =>
      $"{person}.hidden = 1 AND {person}.kind = 'pet' AND {person}.state = 'active' AND {person}.merged_into_person_id IS NULL";

  /// <summary>The photos of the pets the user hid (<see cref="HiddenPet"/>), from the pets' photos by pet.</summary>
  public static readonly string HiddenPetPhotos = $"""
      SELECT kept_pet_photo.minnex_item_id FROM persons AS kept_pet JOIN pet_photo_members AS kept_pet_photo ON kept_pet_photo.pet_id = kept_pet.id
      WHERE {HiddenPet("kept_pet")}
      """;

  /// <summary>
  /// The minnex items without an assessment that are kept out of sight (<see cref="UncheckedKeptOut"/>), as one set: every
  /// such photo the user did not mark not sensitive while the library hides flagged photos (only then are the library's
  /// photos read).
  /// </summary>
  public static readonly string UncheckedKeptOutSet = $"""
      SELECT unchecked_item.id
      FROM (SELECT 1 WHERE {FlaggedHidden}) AS _flagged_hide_gate
      CROSS JOIN minnex_items AS unchecked_item INDEXED BY idx_mi_active_id
      WHERE unchecked_item.state = 'active'
        AND {Unchecked("unchecked_item.id")}
        AND COALESCE((SELECT chosen_veil.override_state FROM sensitive_content_overrides AS chosen_veil WHERE chosen_veil.minnex_item_id = unchecked_item.id), '{Sensitive}') = '{Sensitive}'
      """;

  /// <summary>
  /// The minnex items kept out of sight for another cause than a missing assessment, as one set: read from the partial
  /// index of out of sight items, the people's index, the pets' photos, the left-out photos and the Apple records.
  /// </summary>
  public static readonly string CheckedKeptOutSet = $"""
      SELECT minnex_item_id FROM item_sensitivity WHERE out_of_sight = 1 AND {SensitivityEnabled}
      UNION
      SELECT kept_people.minnex_item_id FROM persons AS kept_person JOIN item_people AS kept_people ON kept_people.person_id = kept_person.id
      WHERE kept_person.hidden = 1
      UNION
      {HiddenPetPhotos}
      UNION
      SELECT minnex_item_id FROM left_out_photos
      UNION
      {AppleHiddenPhotos}
      """;

  /// <summary>
  /// The minnex items kept out of sight (<see cref="KeptOut"/>) as one set (<see cref="CheckedKeptOutSet"/> and
  /// <see cref="UncheckedKeptOutSet"/>): what a read over many minnex items joins, instead of asking of each of them.
  /// The photos without an assessment are read from the library's photos only while the library hides flagged photos.
  /// </summary>
  public static readonly string KeptOutSet = $"""
      {CheckedKeptOutSet}
      UNION
      {UncheckedKeptOutSet}
      """;

  /// <summary>
  /// What a reader that keeps what it worked out from the veils adds to its key for the people and pets the user hid:
  /// who is hidden and how many photos show them, with the first and last. An SQL expression.
  /// </summary>
  public static readonly string HiddenPeopleStamp = $"""
      (COALESCE((SELECT group_concat(id) FROM (SELECT id FROM persons WHERE COALESCE(hidden, 0) = 1 ORDER BY id)), '')
       || '|' || (SELECT COUNT(*) || '/' || COALESCE(MIN(minnex_item_id), '') || '/' || COALESCE(MAX(minnex_item_id), '') FROM item_people
                  WHERE person_id IN (SELECT id FROM persons WHERE COALESCE(hidden, 0) = 1))
       || '|' || (SELECT COUNT(*) || '/' || COALESCE(MIN(minnex_item_id), '') || '/' || COALESCE(MAX(minnex_item_id), '') FROM ({HiddenPetPhotos})))
      """;

  /// <summary>
  /// The joins and the condition that keep the rows of a read over many minnex items, named by <paramref name="minnexItemId"/>,
  /// to those that may show, as <see cref="Where"/> does. The read starts <c>WITH kept_out(id) AS MATERIALIZED</c> over
  /// <see cref="KeptOutSet"/>.
  /// </summary>
  public static (string Joins, string Condition) Joined(string minnexItemId) => (
      $"""
      JOIN minnex_items AS shown_item ON shown_item.id = {minnexItemId} AND shown_item.state = 'active'
      """,
      $"{minnexItemId} NOT IN (SELECT id FROM kept_out)");

  /// <summary>The minnex items of <paramref name="minnexItemIds"/> that may show.</summary>
  public static HashSet<string> Of(SqliteConnection connection, IEnumerable<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var shown = new HashSet<string>(StringComparer.Ordinal);
    var ids = minnexItemIds.Distinct(StringComparer.Ordinal).ToArray();
    if (ids.Length == 0)
    {
      return shown;
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = $"SELECT e.value FROM json_each($ids) AS e WHERE {Where("e.value")};";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      shown.Add(reader.GetString(0));
    }

    return shown;
  }

  /// <summary>The minnex items of <paramref name="minnexItemIds"/> that are kept out of sight (<see cref="KeptOut"/>).</summary>
  public static HashSet<string> KeptOutOf(SqliteConnection connection, IEnumerable<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var kept = new HashSet<string>(StringComparer.Ordinal);
    var ids = minnexItemIds.Distinct(StringComparer.Ordinal).ToArray();
    if (ids.Length == 0)
    {
      return kept;
    }

    using var command = connection.CreateCommand();
    command.CommandText = $"SELECT e.value FROM json_each($ids) AS e WHERE {KeptOut("e.value")};";
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      kept.Add(reader.GetString(0));
    }

    return kept;
  }
}
