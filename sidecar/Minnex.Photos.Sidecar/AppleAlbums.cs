using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// The albums of Apple Photos that an export with osxphotos names in the record of each photo (<c>album_info</c>):
/// each becomes a fixed album, inside the album folders of Apple Photos, holding the photos whose records name it. An
/// album and a folder are known by Apple's own uuid, so the same export, or a newer one of the same album, makes no
/// second album and changes nothing. An album or folder the person renamed, moved or deleted, and a photo the person took
/// out of an album, are not made again: the album and its folders are only made when they are not there, and a photo
/// is only put in when no change was ever made about it in that album.
/// </summary>
/// <remarks>
/// Albums are the library's own albums, written through the intent log as changes of the engine, so the history
/// of a photo and an album tells where they came from and the person can undo them. The step runs for the minnex
/// items of one batch, from the records of every file copy of each (<c>item_apple_records</c>), so the copies of one
/// photo are one member of an album.
/// </remarks>
internal static class AppleAlbums
{
  public const string Source = "apple_photos";
  public const string Command = "albums.fromApplePhotos";

  /// <summary>How Apple Photos is named wherever an album from it says so.</summary>
  public const string SourceLabel = ApplePhotosRecords.Source;

  /// <summary>An album folder of Apple Photos: its uuid and name.</summary>
  private sealed record AppleFolder(string Uuid, string Name);

  /// <summary>An album of Apple Photos: its uuid, title, and the folders above it, outermost first.</summary>
  private sealed record AppleAlbum(string Uuid, string Title, IReadOnlyList<AppleFolder> Folders);

  /// <summary>The albums the records of the given minnex items (or all active minnex items when null) name, each album once per minnex item.</summary>
  private static List<(string ItemId, AppleAlbum Album)> Read(SqliteCommand command, IReadOnlyCollection<string>? minnexItemIds)
  {
    var found = new List<(string, AppleAlbum)>();
    var seen = new HashSet<(string, string)>();
    command.Parameters.Clear();
    if (minnexItemIds is not null)
    {
      command.CommandText = """
          SELECT a.minnex_item_id, json_extract(a.record, '$.album_info')
          FROM item_apple_records AS a
          JOIN minnex_items AS m ON m.id = a.minnex_item_id AND m.state = 'active'
          WHERE a.minnex_item_id IN (SELECT value FROM json_each($ids)) AND json_type(a.record, '$.album_info') = 'array'
          ORDER BY a.minnex_item_id, a.file_copy_id;
          """;
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    }
    else
    {
      command.CommandText = """
          SELECT a.minnex_item_id, json_extract(a.record, '$.album_info')
          FROM item_apple_records AS a
          JOIN minnex_items AS m ON m.id = a.minnex_item_id AND m.state = 'active'
          WHERE json_type(a.record, '$.album_info') = 'array'
          ORDER BY a.minnex_item_id, a.file_copy_id;
          """;
    }

    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        using var albums = JsonDocument.Parse(reader.GetString(1));
        foreach (var info in albums.RootElement.EnumerateArray())
        {
          if (OsxPhotosJson.Text(info, "uuid") is not { } uuid || !seen.Add((reader.GetString(0), uuid)))
          {
            continue;
          }

          found.Add((reader.GetString(0), new AppleAlbum(uuid, OsxPhotosJson.Text(info, "title") ?? "Untitled album", FoldersOf(info))));
        }
      }
    }

    command.Parameters.Clear();
    return found;
  }

  /// <summary>The folders above an album, outermost first: Apple's uuids and names are two lists of one length.</summary>
  private static List<AppleFolder> FoldersOf(JsonElement info)
  {
    var folders = new List<AppleFolder>();
    if (!info.TryGetProperty("folder_list", out var uuids) || uuids.ValueKind != JsonValueKind.Array
        || !info.TryGetProperty("folder_names", out var names) || names.ValueKind != JsonValueKind.Array)
    {
      return folders;
    }

    var uuidList = uuids.EnumerateArray().ToList();
    var nameList = names.EnumerateArray().ToList();
    for (var index = 0; index < Math.Min(uuidList.Count, nameList.Count); index++)
    {
      if (uuidList[index].ValueKind == JsonValueKind.String && uuidList[index].GetString() is { Length: > 0 } uuid)
      {
        var name = nameList[index].ValueKind == JsonValueKind.String ? nameList[index].GetString() : null;
        folders.Add(new AppleFolder(uuid, string.IsNullOrWhiteSpace(name) ? "Untitled folder" : Shorten(name)));
      }
    }

    return folders;
  }

  internal static string Shorten(string name)
  {
    if (name.Length <= IntentAlbumCommands.MaxNameLength)
    {
      return name;
    }

    var safeLength = 0;
    var enumerator = StringInfo.GetTextElementEnumerator(name);
    while (enumerator.MoveNext())
    {
      var nextEnd = enumerator.ElementIndex + enumerator.GetTextElement().Length;
      if (nextEnd > IntentAlbumCommands.MaxNameLength)
      {
        break;
      }

      safeLength = nextEnd;
    }

    return safeLength > 0 ? name[..safeLength] : name[..IntentAlbumCommands.MaxNameLength];
  }

  /// <summary>
  /// Makes the albums and folders the records of the given minnex items (or every active minnex item when null) name that are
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
    var albums = new Dictionary<string, string?>(StringComparer.Ordinal);
    var folders = new Dictionary<string, string?>(StringComparer.Ordinal);
    var added = 0;
    foreach (var (itemId, album) in memberships)
    {
      if (!albums.TryGetValue(album.Uuid, out var albumId))
      {
        albumId = EnsureAlbum(write, album, folders);
        albums[album.Uuid] = albumId;
      }

      if (albumId is null)
      {
        continue;
      }

      if (PutIn(write, albumId, itemId, Source))
      {
        added++;
      }
    }

    write.Queue(IntentWriteKind.Album);
    var label = added switch
    {
      0 => "Albums restored from Apple Photos",
      1 => "A photo put in its album from Apple Photos",
      _ => $"{added.ToString(CultureInfo.InvariantCulture)} photos put in their albums from Apple Photos",
    };
    write.FinishChangeSet(label, Array.Empty<string>());
    return added;
  }

  /// <summary>
  /// Puts a photo in an album as a change of the engine, once: a photo that is in the album, or that the person took out
  /// of it, is left as it is. Whether it was put in.
  /// </summary>
  internal static bool PutIn(IntentWriteContext write, string albumId, string minnexItemId, string addedFrom)
  {
    var key = new IntentKey(IntentTargetKind.Album, albumId, minnexItemId, "item");
    if (write.Read(key) is not null || write.Newest(key) is not null)
    {
      return false;
    }

    write.Set(key, new JsonObject { ["addedFrom"] = addedFrom }, minnexItemId: minnexItemId, actor: IntentActor.Engine);
    return true;
  }

  /// <summary>The id of the active album of Apple's uuid, made when there is none; null when the person deleted it or took its creation back.</summary>
  private static string? EnsureAlbum(IntentWriteContext write, AppleAlbum album, Dictionary<string, string?> folders)
  {
    var (existingId, state) = Find(write, "albums", album.Uuid);
    if (existingId is not null)
    {
      if (state == "active")
      {
        return existingId;
      }

      if (state == "deleted" && ImportedAlbums.WasBulkRemoved(write, IntentTargetKind.Album, existingId))
      {
        var restoredFolderId = EnsureFolders(write, album.Folders, folders);
        write.Set(IntentKey.Of(IntentTargetKind.Album, existingId, "state"), "active", actor: IntentActor.Engine);
        write.Set(IntentKey.Of(IntentTargetKind.Album, existingId, "folder"), restoredFolderId, actor: IntentActor.Engine);
        write.Set(IntentKey.Of(IntentTargetKind.Album, existingId, "position"), Count(write, "albums", "folder_id", restoredFolderId), actor: IntentActor.Engine);
        return existingId;
      }

      return null;
    }

    var folderId = EnsureFolders(write, album.Folders, folders);
    var albumId = write.NewId("album");
    void Set(string field, JsonNode? value) => write.Set(IntentKey.Of(IntentTargetKind.Album, albumId, field), value, actor: IntentActor.Engine);
    Set("state", "active");
    Set("name", Shorten(album.Title));
    Set("kind", "fixed");
    Set("folder", folderId);
    Set("position", Count(write, "albums", "folder_id", folderId));
    Set("source", Source);
    Set("apple_uuid", album.Uuid);
    return albumId;
  }

  /// <summary>
  /// The folder an album goes in: the innermost of its folders that is still there, made with the folders above it when they
  /// are not. A folder the person deleted is skipped, so an album made later goes in the folder above it. Folders nest no
  /// deeper than the library allows; an album in a deeper one goes in the deepest allowed.
  /// </summary>
  private static string? EnsureFolders(IntentWriteContext write, IReadOnlyList<AppleFolder> chain, Dictionary<string, string?> folders)
  {
    string? parentId = null;
    var depth = 0;
    foreach (var folder in chain)
    {
      if (depth >= IntentAlbumCommands.MaxFolderDepth)
      {
        break;
      }

      if (!folders.TryGetValue(folder.Uuid, out var folderId))
      {
        var (existingId, state) = Find(write, "album_folders", folder.Uuid);
        if (existingId is not null)
        {
          if (state == "active")
          {
            folderId = existingId;
          }
          else if (state == "deleted" && ImportedAlbums.WasBulkRemoved(write, IntentTargetKind.AlbumFolder, existingId))
          {
            write.Set(IntentKey.Of(IntentTargetKind.AlbumFolder, existingId, "state"), "active", actor: IntentActor.Engine);
            write.Set(IntentKey.Of(IntentTargetKind.AlbumFolder, existingId, "parent"), parentId, actor: IntentActor.Engine);
            write.Set(IntentKey.Of(IntentTargetKind.AlbumFolder, existingId, "position"), Count(write, "album_folders", "parent_id", parentId), actor: IntentActor.Engine);
            folderId = existingId;
          }
          else
          {
            folderId = null;
          }
        }
        else
        {
          var madeId = write.NewId("album_folder");
          void Set(string field, JsonNode? value) => write.Set(IntentKey.Of(IntentTargetKind.AlbumFolder, madeId, field), value, actor: IntentActor.Engine);
          Set("state", "active");
          Set("name", folder.Name);
          Set("parent", parentId);
          Set("position", Count(write, "album_folders", "parent_id", parentId));
          Set("source", Source);
          Set("apple_uuid", folder.Uuid);
          folderId = madeId;
        }

        folders[folder.Uuid] = folderId;
      }

      if (folderId is not null)
      {
        parentId = folderId;
        depth++;
      }
    }

    return parentId;
  }

  /// <summary>The id and state of the album or folder Apple's uuid names, or none when none was made from it.</summary>
  private static (string? Id, string? State) Find(IntentWriteContext write, string table, string uuid)
  {
    var find = write.Command($"SELECT id, state FROM {table} WHERE apple_uuid = $uuid;");
    find.Parameters.AddWithValue("$uuid", uuid);
    using var reader = find.ExecuteReader();
    return reader.Read() ? (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)) : (null, null);
  }

  /// <summary>How many active albums or folders a level holds, which is the position after the last.</summary>
  internal static int Count(IntentWriteContext write, string table, string parentColumn, string? parentId)
  {
    var count = write.Command($"SELECT count(*) FROM {table} WHERE state = 'active' AND {parentColumn} IS $parent;");
    count.Parameters.AddWithValue("$parent", (object?)parentId ?? DBNull.Value);
    return Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture);
  }
}
