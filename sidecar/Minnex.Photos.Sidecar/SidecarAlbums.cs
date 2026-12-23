using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The albums an XMP sidecar of an export of Minnex Photos records for a photo written once for all its albums
/// (<see cref="ExportMetadataTags.CollectionsTag"/>): each URI <c>minnex-photos:album/&lt;folder&gt;/.../&lt;album&gt;</c>
/// becomes a fixed album of that name inside album folders of those names, holding the photos whose sidecars name it.
/// An album and a folder are known by their name and the folder above them, so the same folder imported again makes no
/// second album and changes nothing, and a photo the person took out of an album is not put back.
/// </summary>
/// <remarks>
/// The albums are written as <see cref="AppleAlbums"/> writes the albums of Apple Photos: through the intent log as
/// changes of the engine, for the minnex items of one batch, from the evidence of every file copy of each, so the copies
/// of one photo are one member of an album.
/// </remarks>
internal static class SidecarAlbums
{
  public const string Command = "albums.fromSidecar";

  /// <summary>How a photo put in an album from its sidecar says where it came from (<c>album_items.added_from</c>).</summary>
  public const string Source = "sidecar";

  private const string UriTag = "XMP-mwg-coll:CollectionURI";

  /// <summary>An album a sidecar names: its name and the names of the folders above it, outermost first.</summary>
  private sealed record SidecarAlbum(string Name, IReadOnlyList<string> Folders);

  /// <summary>
  /// Makes the albums and folders the sidecars of the given minnex items (or every active minnex item when null) name that are
  /// not there yet, and puts each item in its albums, on the caller's command and transaction. Returns how many photos it put in an album.
  /// </summary>
  public static int Apply(SqliteCommand command, IReadOnlyCollection<string>? minnexItemIds, DateTimeOffset at, string? group = null)
  {
    if (minnexItemIds is { Count: 0 })
    {
      return 0;
    }

    var memberships = Read(command, minnexItemIds);
    if (memberships.Count == 0)
    {
      return 0;
    }

    var connection = command.Connection ?? throw new InvalidOperationException("The command has no connection.");
    var transaction = command.Transaction ?? throw new InvalidOperationException("The command has no transaction.");
    using var write = new IntentWriteContext(connection, transaction, at, IntentActor.Engine, prefix => $"{prefix}_{Guid.CreateVersion7():N}");
    write.StartChangeSet(new IntentChangeSetDraft(Command, "engine.carry", IntentSurface.Engine, group, null, null, null));
    var folders = new Dictionary<(string? EffectiveParent, string? OriginParent, string Name), (string? EffectiveId, string? OriginId)>();
    var albums = new Dictionary<(string? EffectiveFolder, string? OriginFolder, string Name), string?>();
    var added = 0;
    foreach (var (itemId, album) in memberships)
    {
      var (effectiveFolderId, originFolderId) = EnsureFolders(write, album.Folders, folders);
      if (!albums.TryGetValue((effectiveFolderId, originFolderId, album.Name), out var albumId))
      {
        albumId = EnsureAlbum(write, album.Name, effectiveFolderId, originFolderId);
        albums[(effectiveFolderId, originFolderId, album.Name)] = albumId;
      }

      if (albumId is null)
      {
        continue;
      }

      if (AppleAlbums.PutIn(write, albumId, itemId, Source))
      {
        added++;
      }
    }

    write.Queue(IntentWriteKind.Album);
    var label = added switch
    {
      0 => "Albums restored from their sidecars",
      1 => "A photo put in its album from its sidecar",
      _ => $"{added.ToString(CultureInfo.InvariantCulture)} photos put in their albums from their sidecars",
    };
    write.FinishChangeSet(label, Array.Empty<string>());
    return added;
  }

  /// <summary>
  /// The albums the XMP sidecars of the given minnex items (or every active minnex item when null) name, each album once per
  /// minnex item, in the order of the file copies and of each sidecar's list.
  /// </summary>
  private static List<(string ItemId, SidecarAlbum Album)> Read(SqliteCommand command, IReadOnlyCollection<string>? minnexItemIds)
  {
    var found = new List<(string, SidecarAlbum)>();
    var seen = new HashSet<(string, string)>();
    command.Parameters.Clear();
    if (minnexItemIds is not null)
    {
      command.CommandText = """
          SELECT c.minnex_item_id, json_extract(sidecar.value, '$.output')
          FROM file_copies AS c
          JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active'
          JOIN file_evidence AS e ON e.revision_id = c.active_revision_id
          JOIN json_each(e.doc, '$.sidecars') AS sidecar
          WHERE c.minnex_item_id IN (SELECT value FROM json_each($ids))
            AND json_extract(sidecar.value, '$.type') = 'xmp'
            AND json_type(sidecar.value, '$.output') IN ('object', 'array')
          ORDER BY c.minnex_item_id, c.id, sidecar.key;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    }
    else
    {
      command.CommandText = """
          SELECT c.minnex_item_id, json_extract(sidecar.value, '$.output')
          FROM file_copies AS c
          JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.state = 'active'
          JOIN file_evidence AS e ON e.revision_id = c.active_revision_id
          JOIN json_each(e.doc, '$.sidecars') AS sidecar
          WHERE json_array_length(e.doc, '$.sidecars') > 0
            AND json_extract(sidecar.value, '$.type') = 'xmp'
            AND json_type(sidecar.value, '$.output') IN ('object', 'array')
          ORDER BY c.minnex_item_id, c.id, sidecar.key;
          """;
    }

    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        using var output = JsonDocument.Parse(reader.GetString(1));
        if (EmbeddedPersonNames.FirstObject(output.RootElement) is not { } value
            || !ExiftoolKeys.TryGetPrimary(value, UriTag, out var uris))
        {
          continue;
        }

        foreach (var uri in uris.ValueKind == JsonValueKind.Array ? uris.EnumerateArray().ToArray() : [uris])
        {
          if (uri.ValueKind == JsonValueKind.String && AlbumOf(uri.GetString()!) is { } album
              && seen.Add((reader.GetString(0), string.Join('\n', album.Folders.Append(album.Name)))))
          {
            found.Add((reader.GetString(0), album));
          }
        }
      }
    }

    command.Parameters.Clear();
    return found;
  }

  /// <summary>
  /// The album of a collection URI of Minnex Photos (<see cref="ExportMetadataTags.AlbumUri"/>): its parts after the prefix,
  /// each unescaped, the last the album and the others its folders. Null for another URI and for one with an empty part.
  /// </summary>
  private static SidecarAlbum? AlbumOf(string uri)
  {
    if (!uri.StartsWith(ExportMetadataTags.AlbumUriPrefix, StringComparison.Ordinal))
    {
      return null;
    }

    var parts = uri[ExportMetadataTags.AlbumUriPrefix.Length..].Split('/').Select(Uri.UnescapeDataString).ToArray();
    if (parts.Any(part => part.Length == 0))
    {
      return null;
    }

    return new SidecarAlbum(AppleAlbums.Shorten(parts[^1]), parts[..^1].Select(AppleAlbums.Shorten).ToArray());
  }

  /// <summary>
  /// The folder an album goes in: the active album folder of each name under the one above it, made when there is none.
  /// Folders nest no deeper than the library allows; an album in a deeper one goes in the deepest allowed.
  /// </summary>
  private static (string? EffectiveFolderId, string? OriginFolderId) EnsureFolders(
      IntentWriteContext write,
      IReadOnlyList<string> names,
      Dictionary<(string? EffectiveParent, string? OriginParent, string Name), (string? EffectiveId, string? OriginId)> folders)
  {
    string? effectiveParentId = null;
    string? originParentId = null;
    var depth = 0;
    foreach (var name in names)
    {
      if (depth >= IntentAlbumCommands.MaxFolderDepth)
      {
        break;
      }

      var cacheKey = (effectiveParentId, originParentId, name);
      if (!folders.TryGetValue(cacheKey, out var resolved))
      {
        var find = write.Command("SELECT id FROM album_folders WHERE state = 'active' AND name = $name AND parent_id IS $parent ORDER BY position, created_at, id LIMIT 1;");
        find.Parameters.AddWithValue("$name", name);
        find.Parameters.AddWithValue("$parent", (object?)effectiveParentId ?? DBNull.Value);
        if (find.ExecuteScalar() is string activeFolderId)
        {
          resolved = (activeFolderId, activeFolderId);
        }
        else
        {
          var (importedFolderId, importedFolderState) = ImportedAlbums.FindImportedFolder(write, Source, name, originParentId ?? effectiveParentId);
          if (importedFolderId is null && originParentId != effectiveParentId)
          {
            (importedFolderId, importedFolderState) = ImportedAlbums.FindImportedFolder(write, Source, name, effectiveParentId);
          }

          if (importedFolderId is not null)
          {
            if (importedFolderState == "active")
            {
              resolved = (importedFolderId, importedFolderId);
            }
            else if (importedFolderState == "deleted" && ImportedAlbums.WasBulkRemoved(write, IntentTargetKind.AlbumFolder, importedFolderId))
            {
              write.Set(IntentKey.Of(IntentTargetKind.AlbumFolder, importedFolderId, "state"), "active", actor: IntentActor.Engine);
              write.Set(IntentKey.Of(IntentTargetKind.AlbumFolder, importedFolderId, "parent"), effectiveParentId, actor: IntentActor.Engine);
              write.Set(IntentKey.Of(IntentTargetKind.AlbumFolder, importedFolderId, "position"), AppleAlbums.Count(write, "album_folders", "parent_id", effectiveParentId), actor: IntentActor.Engine);
              resolved = (importedFolderId, importedFolderId);
            }
            else
            {
              resolved = (null, importedFolderId);
            }
          }
          else
          {
            var madeId = write.NewId("album_folder");
            void Set(string field, System.Text.Json.Nodes.JsonNode? value) => write.Set(IntentKey.Of(IntentTargetKind.AlbumFolder, madeId, field), value, actor: IntentActor.Engine);
            Set("state", "active");
            Set("name", name);
            Set("parent", effectiveParentId);
            Set("position", AppleAlbums.Count(write, "album_folders", "parent_id", effectiveParentId));
            Set("source", Source);
            resolved = (madeId, madeId);
          }
        }

        folders[cacheKey] = resolved;
      }

      originParentId = resolved.OriginId;
      if (resolved.EffectiveId is not null)
      {
        effectiveParentId = resolved.EffectiveId;
        depth++;
      }
    }

    return (effectiveParentId, originParentId);
  }

  /// <summary>The id of the active fixed album of this name in this folder, made when there is none; null when deleted individually by the user.</summary>
  private static string? EnsureAlbum(IntentWriteContext write, string name, string? effectiveFolderId, string? originFolderId)
  {
    var find = write.Command("SELECT id FROM albums WHERE state = 'active' AND kind = 'fixed' AND name = $name AND folder_id IS $folder ORDER BY position, created_at, id LIMIT 1;");
    find.Parameters.AddWithValue("$name", name);
    find.Parameters.AddWithValue("$folder", (object?)effectiveFolderId ?? DBNull.Value);
    if (find.ExecuteScalar() is string existingId)
    {
      return existingId;
    }

    var (importedId, importedState) = ImportedAlbums.FindImportedAlbum(write, Source, name, originFolderId ?? effectiveFolderId);
    if (importedId is null && originFolderId != effectiveFolderId)
    {
      (importedId, importedState) = ImportedAlbums.FindImportedAlbum(write, Source, name, effectiveFolderId);
    }

    if (importedId is not null)
    {
      if (importedState == "active")
      {
        return importedId;
      }

      if (importedState == "deleted" && ImportedAlbums.WasBulkRemoved(write, IntentTargetKind.Album, importedId))
      {
        write.Set(IntentKey.Of(IntentTargetKind.Album, importedId, "state"), "active", actor: IntentActor.Engine);
        write.Set(IntentKey.Of(IntentTargetKind.Album, importedId, "folder"), effectiveFolderId, actor: IntentActor.Engine);
        write.Set(IntentKey.Of(IntentTargetKind.Album, importedId, "position"), AppleAlbums.Count(write, "albums", "folder_id", effectiveFolderId), actor: IntentActor.Engine);
        return importedId;
      }

      return null;
    }

    var albumId = write.NewId("album");
    void Set(string field, System.Text.Json.Nodes.JsonNode? value) => write.Set(IntentKey.Of(IntentTargetKind.Album, albumId, field), value, actor: IntentActor.Engine);
    Set("state", "active");
    Set("name", name);
    Set("kind", "fixed");
    Set("folder", effectiveFolderId);
    Set("position", AppleAlbums.Count(write, "albums", "folder_id", effectiveFolderId));
    Set("source", Source);
    return albumId;
  }
}
