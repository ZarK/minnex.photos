using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Coordinates importing favorites from exported libraries (Apple Photos osxphotos records) behind the library
/// setting <see cref="IntentSettings.ImportFavorites"/> (<c>favorites.importFromSources</c>, default <c>false</c>),
/// plus retroactive materialization and removal directly from SQLite without re-importing files.
/// </summary>
internal static class ImportedFavorites
{
  /// <summary>Sentinel <c>item_favorite_intent.change_id</c> for favorites imported from Apple Photos.</summary>
  public const string ImportedChangeId = "apple-photos-import";

  /// <summary>
  /// Indexed lookup of active items marked favorite in Apple Photos that are not already favorited and have no
  /// explicit user favorite/unfavorite intent history.
  /// </summary>
  internal const string MaterializeQuery = """
      SELECT DISTINCT c.minnex_item_id
      FROM apple_photos_records AS a INDEXED BY idx_apple_photos_records_favorite
      CROSS JOIN file_copies AS c ON c.active_revision_id = a.revision_id AND c.active_revision_id IS NOT NULL AND c.state <> 'replaced'
      CROSS JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active'
      WHERE a.favorite = 1
        AND c.minnex_item_id IS NOT NULL
        AND NOT EXISTS (SELECT 1 FROM item_favorite_intent AS f WHERE f.minnex_item_id = c.minnex_item_id)
        AND NOT EXISTS (
          SELECT 1 FROM intent_changes AS ic
          WHERE ic.target_kind = 'minnex_item'
            AND ic.target_id = c.minnex_item_id
            AND ic.field = 'favorite'
        );
      """;

  /// <summary>True only when <c>favorites.importFromSources</c> is explicitly set to <c>true</c> in <c>library_settings</c>.</summary>
  public static bool IsEnabled(SqliteCommand command)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = "SELECT value FROM library_settings WHERE key = $key;";
    command.Parameters.AddWithValue("$key", IntentSettings.ImportFavorites);
    var raw = command.ExecuteScalar() as string;
    command.Parameters.Clear();
    return string.Equals(raw, "true", StringComparison.Ordinal);
  }

  /// <summary>
  /// Applies a change in <c>favorites.importFromSources</c> on the caller's command and transaction: when
  /// <paramref name="enabled"/> is <c>true</c>, materializes imported favorites from <c>apple_photos_records</c>
  /// (skipping items already favorited or explicitly unfavorited by the user); when <c>false</c>, deletes only rows
  /// with <c>change_id = 'apple-photos-import'</c> so user-starred favorites stay untouched. Returns the affected
  /// minnex item IDs so callers can publish <see cref="LibraryChange"/>.
  /// </summary>
  public static IReadOnlyList<string> ApplySettingChange(SqliteCommand command, bool enabled)
  {
    ArgumentNullException.ThrowIfNull(command);
    var affected = new List<string>();
    command.Parameters.Clear();
    if (enabled)
    {
      command.CommandText = MaterializeQuery;
      using (var reader = command.ExecuteReader())
      {
        while (reader.Read())
        {
          affected.Add(reader.GetString(0));
        }
      }

      if (affected.Count == 0)
      {
        return affected;
      }

      var idsJson = JsonSerializer.Serialize(affected);
      command.Parameters.Clear();
      command.CommandText = """
          INSERT OR IGNORE INTO item_favorite_intent (minnex_item_id, change_id)
          SELECT value, $changeId FROM json_each($ids);
          INSERT OR IGNORE INTO item_favorite_imports (minnex_item_id)
          SELECT value FROM json_each($ids);
          """;
      command.Parameters.AddWithValue("$changeId", ImportedChangeId);
      command.Parameters.AddWithValue("$ids", idsJson);
      command.ExecuteNonQuery();
      command.Parameters.Clear();
      return affected;
    }

    command.CommandText = "SELECT minnex_item_id FROM item_favorite_intent WHERE change_id = $changeId;";
    command.Parameters.AddWithValue("$changeId", ImportedChangeId);
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        affected.Add(reader.GetString(0));
      }
    }

    command.Parameters.Clear();
    if (affected.Count == 0)
    {
      return affected;
    }

    var removedIdsJson = JsonSerializer.Serialize(affected);
    command.CommandText = """
        DELETE FROM item_favorite_intent WHERE change_id = $changeId;
        DELETE FROM item_favorite_imports WHERE minnex_item_id IN (SELECT value FROM json_each($ids));
        """;
    command.Parameters.AddWithValue("$changeId", ImportedChangeId);
    command.Parameters.AddWithValue("$ids", removedIdsJson);
    command.ExecuteNonQuery();
    command.Parameters.Clear();
    return affected;
  }

  /// <summary>
  /// Synchronizes <c>favorites.importFromSources</c> on the import surface when the user explicitly chose an
  /// import-favorites toggle state on the Add to library screen before starting an import.
  /// </summary>
  public static void SyncImportOption(bool? importFavorites, IntentService intent)
  {
    ArgumentNullException.ThrowIfNull(intent);
    if (importFavorites is not { } desired)
    {
      return;
    }

    var current = intent.Settings()["library"]?[IntentSettings.ImportFavorites]?["value"] is JsonValue flag
        && flag.TryGetValue<bool>(out var enabled)
        && enabled;
    if (current == desired)
    {
      return;
    }

    intent.Execute(new IntentCommandRequest(
        "settings.set",
        Array.Empty<string>(),
        JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
          ["key"] = IntentSettings.ImportFavorites,
          ["value"] = desired,
        }),
        IntentSurface.Import));
  }
}
