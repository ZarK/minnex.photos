// Album and album-folder capabilities across `read` and `organize`.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

internal sealed partial class PhotoCapabilities
{
  private IEnumerable<PhotoCapability> AlbumReads()
  {
    yield return Read(
        "photos.albums.list",
        "List albums",
        "List the smart and fixed albums of the library, with their photo counts, kind, and parent album folder.",
        WithPagingFields(new JsonObject
        {
          ["name"] = String("Optional case-insensitive substring filter on album name."),
          ["kind"] = EnumSchema("Optional album kind filter.", "smart", "fixed"),
          ["folderId"] = String("Optional album folder id filter (use 'root' for top-level albums)."),
        }),
        Array.Empty<string>(),
        AlbumsListAsync,
        AlbumsTag,
        PagedSchema(AlbumCardSchema(), withTotal: true));

    yield return Read(
        "photos.albums.get",
        "Get an album",
        "Get one album by its id or name, including its metadata, saved filters or item count, and a page of its photos.",
        WithPagingFields(new JsonObject
        {
          ["album"] = String("Album id (album_...) or exact/unique name."),
        }),
        new[] { "album" },
        AlbumGetAsync,
        AlbumsTag,
        AlbumDetailOutputSchema());

    yield return Read(
        "photos.albumfolders.list",
        "List album folders",
        "List the album folders that organize albums into nested hierarchies.",
        WithPagingFields(new JsonObject
        {
          ["parentId"] = String("Optional parent folder id filter (use 'root' for top-level folders)."),
        }),
        Array.Empty<string>(),
        AlbumFoldersListAsync,
        AlbumsTag,
        PagedSchema(AlbumFolderSchema(), withTotal: true));
  }

  private IEnumerable<PhotoCapability> AlbumWrites()
  {
    yield return Write(
        "photos.albums.create",
        "Create an album",
        "Create a fixed album (holding specific photo ids) or a smart album (matching filter selections).",
        new JsonObject
        {
          ["name"] = String("Album name, 1 to 200 characters."),
          ["kind"] = EnumSchema("fixed holds chosen photo ids; smart follows filter selections.", "fixed", "smart"),
          ["folderId"] = NullableStringSchema("Optional parent album folder id (album_folder_...).", 200),
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Initial photo ids when kind is fixed."),
          ["selections"] = new JsonObject { ["type"] = "object", ["description"] = "Filter selections object when kind is smart." },
          ["distance"] = new JsonObject { ["type"] = "object", ["description"] = "Optional distance filter when kind is smart." },
          ["groupBy"] = String("Optional grouping mode (such as date, month, year, place, or none)."),
          ["layout"] = EnumSchema("Optional album layout.", "days", "chapters", "grid"),
          ["sort"] = String("Optional sort field (such as new, old, or pick)."),
          ["direction"] = EnumSchema("Optional sort direction.", "asc", "desc"),
        },
        new[] { "name", "kind" },
        AlbumCreateAsync,
        PhotoPermissionGroup.Organize,
        AlbumsTag);

    yield return Write(
        "photos.albums.update",
        "Update an album",
        "Rename, move, reorder, or update display settings and smart filters of an album.",
        new JsonObject
        {
          ["album"] = String("Album id (album_...) or name."),
          ["name"] = String("New album name, 1 to 200 characters."),
          ["folderId"] = NullableStringSchema("New parent album folder id, or null for top level.", 200),
          ["order"] = Integer("Zero-based display order within the folder.", 0, 100_000),
          ["selections"] = new JsonObject { ["type"] = "object", ["description"] = "Updated filter selections for a smart album." },
          ["distance"] = new JsonObject { ["type"] = "object", ["description"] = "Updated distance filter for a smart album." },
          ["groupBy"] = String("Updated grouping mode."),
          ["layout"] = EnumSchema("Updated layout.", "days", "chapters", "grid"),
          ["sort"] = String("Updated sort field."),
          ["direction"] = EnumSchema("Updated sort direction.", "asc", "desc"),
        },
        new[] { "album" },
        AlbumUpdateAsync,
        PhotoPermissionGroup.Organize,
        AlbumsTag,
        idempotent: true);

    yield return Write(
        "photos.albums.delete",
        "Delete an album",
        "Delete an album. Deleting an album never deletes the photos in it.",
        new JsonObject
        {
          ["album"] = String("Album id (album_...) or name."),
        },
        new[] { "album" },
        AlbumDeleteAsync,
        PhotoPermissionGroup.Organize,
        AlbumsTag,
        idempotent: true,
        destructive: true);

    yield return Write(
        "photos.albums.add",
        "Add photos to a fixed album",
        "Add one or more photos to a fixed album.",
        new JsonObject
        {
          ["album"] = String("Fixed album id (album_...) or name."),
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Photos to add to the album.", minItems: 1),
        },
        new[] { "album", "minnexItemIds" },
        AlbumAddItemsAsync,
        PhotoPermissionGroup.Organize,
        AlbumsTag,
        idempotent: true);

    yield return Write(
        "photos.albums.remove",
        "Remove photos from a fixed album or remove unmodified imported albums",
        "Remove one or more photos from a fixed album, or pass removeImported: true to remove unmodified imported albums.",
        new JsonObject
        {
          ["album"] = String("Fixed album id (album_...) or name (omit when removeImported is true)."),
          ["minnexItemIds"] = StringArraySchema("A photo id (minnex_item_...).", "Photos to remove from the fixed album.", minItems: 1),
          ["removeImported"] = ScalarSchema("boolean", "When true, remove all unmodified imported albums instead of removing items from one album."),
        },
        Array.Empty<string>(),
        AlbumRemoveItemsAsync,
        PhotoPermissionGroup.Organize,
        AlbumsTag,
        idempotent: true,
        destructive: true);

    yield return Write(
        "photos.albumfolders.create",
        "Create an album folder",
        "Create a folder for organizing albums (nested up to 8 levels deep).",
        new JsonObject
        {
          ["name"] = String("Album folder name, 1 to 200 characters."),
          ["parentId"] = NullableStringSchema("Optional parent album folder id (album_folder_...).", 200),
        },
        new[] { "name" },
        AlbumFolderCreateAsync,
        PhotoPermissionGroup.Organize,
        AlbumsTag);

    yield return Write(
        "photos.albumfolders.update",
        "Update an album folder",
        "Rename, move, or reorder an album folder.",
        new JsonObject
        {
          ["folderId"] = String("Album folder id (album_folder_...)."),
          ["name"] = String("New folder name, 1 to 200 characters."),
          ["parentId"] = NullableStringSchema("New parent folder id, or null for top level.", 200),
          ["order"] = Integer("Zero-based display order among sibling folders.", 0, 100_000),
        },
        new[] { "folderId" },
        AlbumFolderUpdateAsync,
        PhotoPermissionGroup.Organize,
        AlbumsTag,
        idempotent: true);

    yield return Write(
        "photos.albumfolders.delete",
        "Delete an album folder",
        "Delete an album folder while keeping its albums and subfolders (which move up one level).",
        new JsonObject
        {
          ["folderId"] = String("Album folder id (album_folder_...)."),
        },
        new[] { "folderId" },
        AlbumFolderDeleteAsync,
        PhotoPermissionGroup.Organize,
        AlbumsTag,
        idempotent: true,
        destructive: true);
  }

  private static JsonObject AlbumCardSchema() => ObjectSchema(new JsonObject
  {
    ["id"] = ScalarSchema("string"),
    ["name"] = ScalarSchema("string"),
    ["kind"] = ScalarSchema("string"),
    ["folderId"] = NullableString(),
    ["count"] = ScalarSchema("integer"),
    ["imported"] = ScalarSchema("boolean"),
  }, "id");

  private static JsonObject AlbumDetailOutputSchema() => ObjectSchema(new JsonObject
  {
    ["id"] = ScalarSchema("string"),
    ["name"] = ScalarSchema("string"),
    ["kind"] = ScalarSchema("string"),
    ["folderId"] = NullableString(),
    ["count"] = ScalarSchema("integer"),
    ["selections"] = new JsonObject { ["type"] = new JsonArray("object", "null") },
    ["photos"] = PagedSchema(PhotoTileItemSchema(), withTotal: true),
  }, "id", "photos");

  private static JsonObject AlbumFolderSchema() => ObjectSchema(new JsonObject
  {
    ["id"] = ScalarSchema("string"),
    ["name"] = ScalarSchema("string"),
    ["parentId"] = NullableString(),
    ["order"] = ScalarSchema("integer"),
  }, "id");

  private async Task<JsonObject> AlbumsListAsync(JsonObject arguments, CancellationToken token)
  {
    var listing = await GetAsync("/api/app/albums", token).ConfigureAwait(false);
    var albums = (listing["albums"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
    var nameFilter = Optional(arguments, "name");
    var kindFilter = Optional(arguments, "kind");
    var folderFilter = Optional(arguments, "folderId");

    var filtered = albums
        .Where(a => nameFilter is null || Contains(a["name"]?.GetValue<string>(), nameFilter))
        .Where(a => kindFilter is null || string.Equals(a["kind"]?.GetValue<string>(), kindFilter, StringComparison.Ordinal))
        .Where(a => folderFilter is null || (folderFilter == "root" ? a["folderId"] is null : string.Equals(a["folderId"]?.GetValue<string>(), folderFilter, StringComparison.Ordinal)))
        .ToList();

    var offset = Offset(arguments);
    var limit = Limit(arguments);
    var page = filtered.Skip(offset).Take(limit).Select(a => (JsonNode)WithoutNulls(new JsonObject
    {
      ["id"] = a["id"]?.DeepClone(),
      ["name"] = a["name"]?.DeepClone(),
      ["kind"] = a["kind"]?.DeepClone(),
      ["folderId"] = a["folderId"]?.DeepClone(),
      ["count"] = a["count"]?.DeepClone() ?? a["itemCount"]?.DeepClone() ?? 0,
      ["imported"] = a["imported"]?.DeepClone(),
    })).ToArray();

    return Content(new JsonObject
    {
      ["total"] = filtered.Count,
      ["items"] = new JsonArray(page),
      ["next"] = NextCursor(offset + page.Length, filtered.Count),
    });
  }

  private async Task<JsonObject> AlbumGetAsync(JsonObject arguments, CancellationToken token)
  {
    var albumObj = await ResolveAlbumObjectAsync(Required(arguments, "album"), token).ConfigureAwait(false);
    var id = albumObj["id"]!.GetValue<string>();
    var photos = await FindAsync(new JsonObject(), Array.Empty<string>(), Array.Empty<(string, string)>(), "newest", Limit(arguments), Offset(arguments), token, scope: new JsonObject { ["albumId"] = id }).ConfigureAwait(false);
    return Content(new JsonObject
    {
      ["id"] = id,
      ["name"] = albumObj["name"]?.DeepClone(),
      ["kind"] = albumObj["kind"]?.DeepClone(),
      ["folderId"] = albumObj["folderId"]?.DeepClone(),
      ["count"] = photos["total"]?.DeepClone() ?? albumObj["count"]?.DeepClone() ?? 0,
      ["selections"] = albumObj["selections"]?.DeepClone(),
      ["photos"] = photos,
    });
  }

  private async Task<JsonObject> AlbumFoldersListAsync(JsonObject arguments, CancellationToken token)
  {
    var listing = await GetAsync("/api/app/albums", token).ConfigureAwait(false);
    var folders = (listing["folders"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
    var parentFilter = Optional(arguments, "parentId");
    var filtered = folders
        .Where(f => parentFilter is null || (parentFilter == "root" ? f["parentId"] is null : string.Equals(f["parentId"]?.GetValue<string>(), parentFilter, StringComparison.Ordinal)))
        .ToList();
    var offset = Offset(arguments);
    var limit = Limit(arguments);
    var page = filtered.Skip(offset).Take(limit).Select(f => (JsonNode)new JsonObject
    {
      ["id"] = f["id"]?.DeepClone(),
      ["name"] = f["name"]?.DeepClone(),
      ["parentId"] = f["parentId"]?.DeepClone(),
      ["order"] = f["order"]?.DeepClone() ?? f["position"]?.DeepClone() ?? 0,
    }).ToArray();

    return Content(new JsonObject
    {
      ["total"] = filtered.Count,
      ["items"] = new JsonArray(page),
      ["next"] = NextCursor(offset + page.Length, filtered.Count),
    });
  }

  private async Task<JsonObject> ResolveAlbumObjectAsync(string nameOrId, CancellationToken token)
  {
    var listing = await GetAsync("/api/app/albums", token).ConfigureAwait(false);
    var albums = (listing["albums"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
    if (albums.FirstOrDefault(a => string.Equals(a["id"]?.GetValue<string>(), nameOrId, StringComparison.Ordinal)) is { } byId)
    {
      return byId;
    }

    var byName = albums.Where(a => string.Equals(a["name"]?.GetValue<string>(), nameOrId, StringComparison.CurrentCultureIgnoreCase)).ToList();
    return byName.Count switch
    {
      1 => byName[0],
      0 => throw new CapabilityProblem($"No album '{nameOrId}' exists. Use photos.albums.list.", "not_found", field: "album"),
      _ => throw new CapabilityProblem($"Multiple albums match '{nameOrId}': {string.Join(", ", byName.Take(10).Select(a => $"{a["name"]} ({a["id"]})"))}. Give the album id.", "invalid_input", field: "album"),
    };
  }

  private async Task<string> ResolveAlbumTargetIdAsync(string nameOrId, CancellationToken token)
  {
    if (nameOrId.StartsWith("album_", StringComparison.Ordinal) && !nameOrId.Contains(' ', StringComparison.Ordinal))
    {
      return nameOrId;
    }

    return (await ResolveAlbumObjectAsync(nameOrId, token).ConfigureAwait(false))["id"]!.GetValue<string>();
  }

  private static JsonObject CopyKnownFields(JsonObject arguments, params string[] fieldNames)
  {
    var payload = new JsonObject();
    foreach (var fieldName in fieldNames)
    {
      if (arguments.ContainsKey(fieldName))
      {
        payload[fieldName] = arguments[fieldName]?.DeepClone();
      }
    }

    return payload;
  }

  private Task<JsonObject> AlbumCreateAsync(JsonObject arguments, CancellationToken token)
  {
    var payload = CopyKnownFields(arguments, "name", "kind", "folderId", "minnexItemIds", "selections", "distance", "groupBy", "layout", "sort", "direction");
    return IntentAsync("photos.albums.create", "albums.create", Array.Empty<string>(), payload, arguments, token, surface: "albums");
  }

  private async Task<JsonObject> AlbumUpdateAsync(JsonObject arguments, CancellationToken token)
  {
    var albumId = await ResolveAlbumTargetIdAsync(Required(arguments, "album"), token).ConfigureAwait(false);
    var payload = CopyKnownFields(arguments, "name", "folderId", "order", "selections", "distance", "groupBy", "layout", "sort", "direction");
    return await IntentAsync(
        "photos.albums.update",
        "albums.update",
        new[] { albumId },
        payload,
        arguments,
        token,
        surface: "albums",
        mapField: f => MapSingleTargetField("album", f)).ConfigureAwait(false);
  }

  private async Task<JsonObject> AlbumDeleteAsync(JsonObject arguments, CancellationToken token)
  {
    var albumId = await ResolveAlbumTargetIdAsync(Required(arguments, "album"), token).ConfigureAwait(false);
    return await IntentAsync(
        "photos.albums.delete",
        "albums.delete",
        new[] { albumId },
        new JsonObject(),
        arguments,
        token,
        surface: "albums",
        mapField: f => MapSingleTargetField("album", f)).ConfigureAwait(false);
  }

  private async Task<JsonObject> AlbumAddItemsAsync(JsonObject arguments, CancellationToken token)
  {
    var albumId = await ResolveAlbumTargetIdAsync(Required(arguments, "album"), token).ConfigureAwait(false);
    _ = RequiredStrings(arguments, "minnexItemIds");
    var payload = CopyKnownFields(arguments, "minnexItemIds");
    return await IntentAsync(
        "photos.albums.add",
        "albums.addItems",
        new[] { albumId },
        payload,
        arguments,
        token,
        surface: "albums",
        mapField: f => MapSingleTargetField("album", f)).ConfigureAwait(false);
  }

  private async Task<JsonObject> AlbumRemoveItemsAsync(JsonObject arguments, CancellationToken token)
  {
    if (OptionalBool(arguments, "removeImported") == true)
    {
      if (arguments["album"] is not null || arguments["minnexItemIds"] is not null)
      {
        throw new CapabilityProblem("Do not pass album or minnexItemIds when removeImported is true.", field: "removeImported");
      }

      return await IntentAsync("photos.albums.remove", ImportedAlbums.RemoveCommand, Array.Empty<string>(), new JsonObject(), arguments, token, surface: "settings").ConfigureAwait(false);
    }

    var albumRaw = Optional(arguments, "album") ?? throw new CapabilityProblem("album is required unless removeImported is true.", field: "album");
    _ = RequiredStrings(arguments, "minnexItemIds");
    var albumId = await ResolveAlbumTargetIdAsync(albumRaw, token).ConfigureAwait(false);
    var payload = CopyKnownFields(arguments, "minnexItemIds");
    return await IntentAsync(
        "photos.albums.remove",
        "albums.removeItems",
        new[] { albumId },
        payload,
        arguments,
        token,
        surface: "albums",
        mapField: f => MapSingleTargetField("album", f)).ConfigureAwait(false);
  }

  private Task<JsonObject> AlbumFolderCreateAsync(JsonObject arguments, CancellationToken token)
  {
    var payload = CopyKnownFields(arguments, "name", "parentId");
    return IntentAsync("photos.albumfolders.create", "albumFolders.create", Array.Empty<string>(), payload, arguments, token, surface: "albums");
  }

  private Task<JsonObject> AlbumFolderUpdateAsync(JsonObject arguments, CancellationToken token)
  {
    var folderId = Required(arguments, "folderId");
    var payload = CopyKnownFields(arguments, "name", "parentId", "order");
    return IntentAsync(
        "photos.albumfolders.update",
        "albumFolders.update",
        new[] { folderId },
        payload,
        arguments,
        token,
        surface: "albums",
        mapField: f => MapSingleTargetField("folderId", f));
  }

  private Task<JsonObject> AlbumFolderDeleteAsync(JsonObject arguments, CancellationToken token)
  {
    var folderId = Required(arguments, "folderId");
    return IntentAsync(
        "photos.albumfolders.delete",
        "albumFolders.delete",
        new[] { folderId },
        new JsonObject(),
        arguments,
        token,
        surface: "albums",
        mapField: f => MapSingleTargetField("folderId", f));
  }
}
