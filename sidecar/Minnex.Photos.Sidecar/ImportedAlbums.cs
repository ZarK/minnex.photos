using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Coordinates automatic album creation from exported libraries (<see cref="AppleAlbums"/>,
/// <see cref="GoogleTakeoutAlbums"/>, and <see cref="SidecarAlbums"/>) behind the library setting
/// <see cref="IntentSettings.ImportAlbums"/> (<c>albums.importFromSources</c>, default <c>false</c>),
/// retroactive materialization from SQLite without re-importing files, and undoable removal of unmodified
/// auto-imported albums and folders (<c>albums.removeImported</c>).
/// </summary>
internal static class ImportedAlbums
{
  public const string RemoveCommand = "albums.removeImported";

  public static readonly IReadOnlyList<string> Sources = new[]
  {
    AppleAlbums.Source,
    GoogleTakeoutAlbums.Source,
    SidecarAlbums.Source,
  };

  private static readonly string[] ModifiedAlbumFields =
  {
    "name",
    "folder",
    "group_by",
    "layout",
    "sort",
    "sort_direction",
    "query",
    "distance",
  };

  private static readonly string SourcesJson = JsonSerializer.Serialize(Sources);
  private static readonly string ModifiedAlbumFieldsJson = JsonSerializer.Serialize(ModifiedAlbumFields);

  private static readonly string[] ModifiedFolderFields =
  {
    "name",
    "parent",
  };

  /// <summary>True only when <c>albums.importFromSources</c> is explicitly set to <c>true</c> in <c>library_settings</c>.</summary>
  public static bool IsEnabled(SqliteCommand command)
  {
    ArgumentNullException.ThrowIfNull(command);
    command.Parameters.Clear();
    command.CommandText = "SELECT value FROM library_settings WHERE key = $key;";
    command.Parameters.AddWithValue("$key", IntentSettings.ImportAlbums);
    var raw = command.ExecuteScalar() as string;
    command.Parameters.Clear();
    return string.Equals(raw, "true", StringComparison.Ordinal);
  }

  /// <summary>Runs imported-album creation for the given batch of fused minnex items on the caller's command and transaction.</summary>
  public static int Apply(SqliteCommand command, IReadOnlyCollection<string> minnexItemIds, DateTimeOffset at)
  {
    ArgumentNullException.ThrowIfNull(command);
    if (minnexItemIds.Count == 0)
    {
      return 0;
    }

    var added = 0;
    added += AppleAlbums.Apply(command, minnexItemIds, at);
    added += GoogleTakeoutAlbums.Apply(command, minnexItemIds, at);
    added += SidecarAlbums.Apply(command, minnexItemIds, at);
    return added;
  }

  /// <summary>
  /// Materializes imported albums across every active minnex item in the library directly from SQLite records
  /// (<c>item_apple_records</c>, <c>file_copies</c>/<c>takeout_album_folders</c>, and <c>file_evidence</c>) without touching source files.
  /// </summary>
  public static int ApplyLibrary(SqliteCommand command, DateTimeOffset at, string? group = null)
  {
    ArgumentNullException.ThrowIfNull(command);
    var added = 0;
    added += AppleAlbums.Apply(command, null, at, group);
    added += GoogleTakeoutAlbums.Apply(command, null, at, group);
    added += SidecarAlbums.Apply(command, null, at, group);
    return added;
  }

  /// <summary>True when a <c>settings.set</c> request explicitly sets <c>albums.importFromSources</c> to <c>true</c>.</summary>
  public static bool IsEnablingSettingWrite(IntentCommandRequest request)
  {
    if (!string.Equals(request.Command, "settings.set", StringComparison.Ordinal)
        || request.Payload.ValueKind != JsonValueKind.Object)
    {
      return false;
    }

    return request.Payload.TryGetProperty("key", out var keyElement)
        && keyElement.ValueKind == JsonValueKind.String
        && string.Equals(keyElement.GetString(), IntentSettings.ImportAlbums, StringComparison.Ordinal)
        && request.Payload.TryGetProperty("value", out var valueElement)
        && valueElement.ValueKind == JsonValueKind.True;
  }

  /// <summary>
  /// Synchronizes <c>albums.importFromSources</c> on the import surface when the user explicitly chose an import-albums
  /// toggle state on the Add to library screen before starting an import.
  /// </summary>
  public static void SyncImportOption(bool? importAlbums, IntentService intent)
  {
    ArgumentNullException.ThrowIfNull(intent);
    if (importAlbums is not { } desired)
    {
      return;
    }

    var current = intent.Settings()["library"]?[IntentSettings.ImportAlbums]?["value"] is JsonValue flag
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
          ["key"] = IntentSettings.ImportAlbums,
          ["value"] = desired,
        }),
        IntentSurface.Import));
  }

  /// <summary>
  /// True when an album or album folder currently in <c>deleted</c> state was marked deleted by bulk
  /// <c>albums.removeImported</c> rather than an individual <c>albums.delete</c> / <c>albumFolders.delete</c>.
  /// </summary>
  public static bool WasBulkRemoved(IntentSqlContext ctx, string targetKind, string targetId)
  {
    ArgumentNullException.ThrowIfNull(ctx);
    if (IntentWriteContext.SetterOf(ctx, IntentKey.Of(targetKind, targetId, "state")) is not { } setterId)
    {
      return false;
    }

    var command = ctx.Command("""
        SELECT s.command
        FROM intent_changes AS c
        JOIN intent_change_sets AS s ON s.id = c.change_set_id
        WHERE c.id = $id;
        """);
    command.Parameters.AddWithValue("$id", setterId);
    return string.Equals(command.ExecuteScalar() as string, RemoveCommand, StringComparison.Ordinal);
  }

  /// <summary>
  /// Finds an existing auto-imported fixed album (<c>active</c> or <c>deleted</c>) created by <paramref name="source"/>
  /// with the given initial engine-assigned <paramref name="initialName"/> and <paramref name="initialFolderId"/>, even if
  /// the user subsequently renamed, moved, or deleted it.
  /// </summary>
  public static (string? Id, string? State) FindImportedAlbum(
      IntentSqlContext ctx,
      string source,
      string initialName,
      string? initialFolderId)
    => FindImportedByInitialFields(ctx, IntentTargetKind.Album, source, initialName, initialFolderId);

  /// <summary>
  /// Finds an existing auto-imported album folder (<c>active</c> or <c>deleted</c>) created by <paramref name="source"/>
  /// with the given initial engine-assigned <paramref name="initialName"/> and <paramref name="initialParentId"/>, even if
  /// the user subsequently renamed, moved, or deleted it.
  /// </summary>
  public static (string? Id, string? State) FindImportedFolder(
      IntentSqlContext ctx,
      string source,
      string initialName,
      string? initialParentId)
    => FindImportedByInitialFields(ctx, IntentTargetKind.AlbumFolder, source, initialName, initialParentId);

  private static (string? Id, string? State) FindImportedByInitialFields(
      IntentSqlContext ctx,
      string targetKind,
      string source,
      string initialName,
      string? initialParentId)
  {
    ArgumentNullException.ThrowIfNull(ctx);
    var (table, extraFilter, parentField) = targetKind switch
    {
      IntentTargetKind.Album => ("albums", "AND e.kind = 'fixed'", "folder"),
      IntentTargetKind.AlbumFolder => ("album_folders", string.Empty, "parent"),
      _ => throw new ArgumentOutOfRangeException(nameof(targetKind), targetKind, "Unsupported imported album entity kind."),
    };

    var query = ctx.Command($"""
        SELECT e.id, e.state
        FROM {table} AS e
        WHERE e.source = $source
          {extraFilter}
          AND e.state IN ('active', 'deleted')
          AND EXISTS (
            SELECT 1 FROM intent_changes AS cn
            WHERE cn.target_kind = $kind
              AND cn.target_id = e.id
              AND cn.field = 'name'
              AND cn.actor = 'engine'
              AND cn.before IS NULL
              AND json_extract(cn.after, '$') = $name
              AND (
                ($parent IS NULL AND NOT EXISTS (
                  SELECT 1 FROM intent_changes AS cp
                  WHERE cp.change_set_id = cn.change_set_id
                    AND cp.target_kind = $kind
                    AND cp.target_id = e.id
                    AND cp.field = $parentField
                ))
                OR
                ($parent IS NOT NULL AND EXISTS (
                  SELECT 1 FROM intent_changes AS cp
                  WHERE cp.change_set_id = cn.change_set_id
                    AND cp.target_kind = $kind
                    AND cp.target_id = e.id
                    AND cp.field = $parentField
                    AND json_extract(cp.after, '$') = $parent
                ))
              )
          )
        ORDER BY CASE WHEN e.state = 'active' THEN 0 ELSE 1 END, e.updated_at DESC, e.id
        LIMIT 1;
        """);
    query.Parameters.AddWithValue("$source", source);
    query.Parameters.AddWithValue("$kind", targetKind);
    query.Parameters.AddWithValue("$name", initialName);
    query.Parameters.AddWithValue("$parentField", parentField);
    query.Parameters.AddWithValue("$parent", (object?)initialParentId ?? DBNull.Value);
    using var reader = query.ExecuteReader();
    return reader.Read()
        ? (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1))
        : (null, null);
  }

  /// <summary>
  /// Partitions active auto-imported albums (<see cref="Sources"/>) into unmodified albums that can be safely removed
  /// and user-modified albums that are preserved, using a single set-based query over <c>intent_changes</c>.
  /// </summary>
  public static (IReadOnlyList<string> RemovableAlbumIds, int ModifiedAlbumCount) InspectImportedAlbums(IntentSqlContext ctx)
  {
    ArgumentNullException.ThrowIfNull(ctx);
    var removable = new List<string>();
    var modified = 0;
    var query = ctx.Command("""
        WITH active_imported AS (
          SELECT id, position, created_at
          FROM albums
          WHERE state = 'active' AND source IN (SELECT value FROM json_each($sources))
        ),
        newest AS (
          SELECT c.target_id,
                 c.actor,
                 c.reverts_change_id,
                 ROW_NUMBER() OVER (
                   PARTITION BY c.target_id, c.field, COALESCE(c.target_id2, '')
                   ORDER BY c.rowid DESC
                 ) AS rn
          FROM intent_changes AS c
          JOIN active_imported AS a ON a.id = c.target_id
          WHERE c.target_kind = 'album'
            AND (c.field IN (SELECT value FROM json_each($fields))
                 OR (c.field = 'item' AND c.target_id2 IS NOT NULL))
        ),
        user_modified AS (
          SELECT DISTINCT n.target_id
          FROM newest AS n
          LEFT JOIN intent_changes AS rev ON rev.id = n.reverts_change_id
          LEFT JOIN intent_changes AS disp ON disp.id = rev.displaced_change_id
          WHERE n.rn = 1
            AND (CASE WHEN n.reverts_change_id IS NULL THEN n.actor ELSE disp.actor END) = $userActor
        )
        SELECT a.id, CASE WHEN u.target_id IS NOT NULL THEN 1 ELSE 0 END
        FROM active_imported AS a
        LEFT JOIN user_modified AS u ON u.target_id = a.id
        ORDER BY a.position, a.created_at, a.id;
        """);
    query.Parameters.AddWithValue("$sources", SourcesJson);
    query.Parameters.AddWithValue("$fields", ModifiedAlbumFieldsJson);
    query.Parameters.AddWithValue("$userActor", IntentActor.User);
    using (var reader = query.ExecuteReader())
    {
      while (reader.Read())
      {
        if (reader.GetInt64(1) == 1)
        {
          modified++;
        }
        else
        {
          removable.Add(reader.GetString(0));
        }
      }
    }

    return (removable, modified);
  }

  /// <summary>
  /// <c>albums.removeImported</c>: marks active unmodified auto-imported albums and any resulting empty unmodified
  /// auto-imported album folders as <c>deleted</c> in one undoable change set without touching photos or user albums.
  /// </summary>
  public static void RemoveUnmodified(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(0, string.Empty);

    var (removableAlbums, modifiedAlbums) = InspectImportedAlbums(c.Write);
    var touchedAlbumParents = new HashSet<string?>(StringComparer.Ordinal);
    foreach (var albumId in removableAlbums)
    {
      var folderId = c.EntityField(IntentTargetKind.Album, albumId, "folder")?.GetValue<string>();
      touchedAlbumParents.Add(folderId);
      c.Write.Set(IntentKey.Of(IntentTargetKind.Album, albumId, "state"), "deleted");
    }

    var removedFolders = 0;
    var touchedFolderParents = new HashSet<string?>(StringComparer.Ordinal);
    while (true)
    {
      var emptyFolders = FindEmptyUnmodifiedImportedFolders(c.Write);
      if (emptyFolders.Count == 0)
      {
        break;
      }

      foreach (var (folderId, parentId) in emptyFolders)
      {
        touchedFolderParents.Add(parentId);
        c.Write.Set(IntentKey.Of(IntentTargetKind.AlbumFolder, folderId, "state"), "deleted");
        removedFolders++;
      }
    }

    foreach (var folderId in touchedAlbumParents)
    {
      if (folderId is null || IsFolderActive(c.Write, folderId))
      {
        RenumberLevel(c.Write, IntentTargetKind.Album, folderId);
      }
    }

    foreach (var parentId in touchedFolderParents)
    {
      if (parentId is null || IsFolderActive(c.Write, parentId))
      {
        RenumberLevel(c.Write, IntentTargetKind.AlbumFolder, parentId);
      }
    }

    c.Write.AddCreated("removedAlbums", removableAlbums.Count);
    c.Write.AddCreated("removedFolders", removedFolders);
    c.Write.AddCreated("keptModifiedAlbums", modifiedAlbums);
    c.Label = (removableAlbums.Count, removedFolders) switch
    {
      (0, 0) => "No imported albums to remove",
      (0, _) => $"{IntentCommandContext.Count(removedFolders, "imported album folder", "imported album folders")} removed",
      _ => $"{IntentCommandContext.Count(removableAlbums.Count, "imported album", "imported albums")} removed",
    };
    if (removableAlbums.Count > 0 || removedFolders > 0)
    {
      c.Write.Queue(IntentWriteKind.Album);
    }
  }

  private static bool IsUserModifiedFolder(IntentSqlContext ctx, string folderId)
  {
    foreach (var field in ModifiedFolderFields)
    {
      if (HasUserSetter(ctx, IntentKey.Of(IntentTargetKind.AlbumFolder, folderId, field)))
      {
        return true;
      }
    }

    return false;
  }

  private static bool HasUserSetter(IntentSqlContext ctx, IntentKey key)
  {
    if (IntentWriteContext.SetterOf(ctx, key) is not { } setterId)
    {
      return false;
    }

    var query = ctx.Command("SELECT actor FROM intent_changes WHERE id = $id;");
    query.Parameters.AddWithValue("$id", setterId);
    return string.Equals(query.ExecuteScalar() as string, IntentActor.User, StringComparison.Ordinal);
  }

  private static List<(string FolderId, string? ParentId)> FindEmptyUnmodifiedImportedFolders(IntentSqlContext ctx)
  {
    var candidates = new List<(string FolderId, string? ParentId)>();
    var query = ctx.Command("""
        SELECT f.id, f.parent_id
        FROM album_folders AS f
        WHERE f.state = 'active'
          AND f.source IN (SELECT value FROM json_each($sources))
          AND NOT EXISTS (SELECT 1 FROM albums AS a WHERE a.state = 'active' AND a.folder_id = f.id)
          AND NOT EXISTS (SELECT 1 FROM album_folders AS child WHERE child.state = 'active' AND child.parent_id = f.id)
        ORDER BY f.position, f.created_at, f.id;
        """);
    query.Parameters.AddWithValue("$sources", SourcesJson);
    using (var reader = query.ExecuteReader())
    {
      while (reader.Read())
      {
        candidates.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
      }
    }

    return candidates.Where(entry => !IsUserModifiedFolder(ctx, entry.FolderId)).ToList();
  }

  private static bool IsFolderActive(IntentSqlContext ctx, string folderId)
  {
    var query = ctx.Command("SELECT 1 FROM album_folders WHERE id = $id AND state = 'active';");
    query.Parameters.AddWithValue("$id", folderId);
    return query.ExecuteScalar() is not null;
  }

  private static void RenumberLevel(IntentWriteContext write, string kind, string? parentId)
  {
    var sql = kind == IntentTargetKind.Album
        ? "SELECT id FROM albums WHERE state = 'active' AND folder_id IS $parent ORDER BY position, created_at, id;"
        : "SELECT id FROM album_folders WHERE state = 'active' AND parent_id IS $parent ORDER BY position, created_at, id;";
    var query = write.Command(sql);
    query.Parameters.AddWithValue("$parent", (object?)parentId ?? DBNull.Value);
    var siblings = new List<string>();
    using (var reader = query.ExecuteReader())
    {
      while (reader.Read())
      {
        siblings.Add(reader.GetString(0));
      }
    }

    for (var position = 0; position < siblings.Count; position++)
    {
      write.Set(IntentKey.Of(kind, siblings[position], "position"), position);
    }
  }
}
