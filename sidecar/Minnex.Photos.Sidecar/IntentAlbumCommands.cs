using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// Albums and album folders (engine contract 4.3.8). A smart album keeps its filter selections, a
/// fixed album keeps its minnex items. Deleting an album or a folder never deletes a minnex item.
/// </summary>
internal enum FolderPlacement
{
  Fits,
  Cycle,
  TooDeep,
}

internal static class IntentAlbumCommands
{
  public const int MaxNameLength = 200;

  /// <summary>The most folders one inside the other, counting the first below the top level as 1.</summary>
  public const int MaxFolderDepth = 8;

  private static readonly string[] Kinds = { "smart", "fixed" };
  private static readonly string[] Layouts = { "days", "chapters", "grid" };

  public static void Create(IntentCommandContext c)
  {
    c.Payload.AllowOnly("name", "folderId", "kind", "selections", "distance", "minnexItemIds", "groupBy", "layout", "sort", "direction");
    c.RequireTargetCount(0, string.Empty);
    var name = RequiredName(c.Payload);
    var kind = c.Payload.RequiredChoice("kind", Kinds);
    var folderId = Folder(c, c.Payload.OptionalString("folderId"));
    var sort = c.Payload.OptionalChoice("sort", LibraryQueryRequest.Sorts);
    var groupBy = c.Payload.OptionalChoice("groupBy", LibraryQueryRequest.GroupBys);
    var layout = c.Payload.OptionalChoice("layout", Layouts);
    var direction = c.Payload.OptionalChoice("direction", LibraryQueryRequest.Directions);
    groupBy = ValidateGroupingAndSort(c.Payload, groupBy, sort);
    var albumId = c.Write.NewId("album");
    SetAlbum(c, albumId, "state", "active");
    SetAlbum(c, albumId, "name", name);
    SetAlbum(c, albumId, "kind", kind);
    SetAlbum(c, albumId, "folder", folderId);
    SetAlbum(c, albumId, "position", Siblings(c, IntentTargetKind.Album, folderId, albumId).Count);
    SetAlbum(c, albumId, "group_by", groupBy);
    SetAlbum(c, albumId, "layout", layout);
    SetAlbum(c, albumId, "sort", sort);
    SetAlbum(c, albumId, "sort_direction", direction);

    if (kind == "smart")
    {
      if (c.Payload.Has("minnexItemIds"))
      {
        throw new IntentValidationException(c.Payload.Field("minnexItemIds"), "A smart album keeps filters, not minnex items.");
      }

      SetAlbum(c, albumId, "query", Selections(c) ?? new JsonObject());
      if (c.Payload.Has("distance"))
      {
        SetAlbum(c, albumId, "distance", Distance(c));
      }
    }
    else
    {
      if (c.Payload.Has("selections"))
      {
        throw new IntentValidationException(c.Payload.Field("selections"), "A fixed album keeps minnex items, not filters.");
      }

      if (c.Payload.Has("distance"))
      {
        throw new IntentValidationException(c.Payload.Field("distance"), "A fixed album keeps minnex items, not filters.");
      }

      AddItems(c, albumId, c.Payload.OptionalStrings("minnexItemIds") ?? Array.Empty<string>());
    }

    c.Write.AddCreated("albumId", albumId);
    c.Label = $"Album “{name}” created";
    c.Write.Queue(IntentWriteKind.Album);
  }

  public static void Update(IntentCommandContext c)
  {
    c.Payload.AllowOnly("name", "folderId", "order", "groupBy", "layout", "sort", "direction", "selections", "distance");
    var albumId = AlbumTarget(c);
    if (c.Payload.Has("name"))
    {
      SetAlbum(c, albumId, "name", RequiredName(c.Payload));
      c.Label = "Album renamed";
    }

    var hasGroupBy = c.Payload.Has("groupBy");
    var hasSort = c.Payload.Has("sort");
    if (hasGroupBy || hasSort)
    {
      var nextGroupBy = hasGroupBy
          ? c.Payload.OptionalChoice("groupBy", LibraryQueryRequest.GroupBys)
          : c.EntityField(IntentTargetKind.Album, albumId, "group_by")?.GetValue<string>();
      var nextSort = hasSort
          ? c.Payload.OptionalChoice("sort", LibraryQueryRequest.Sorts)
          : c.EntityField(IntentTargetKind.Album, albumId, "sort")?.GetValue<string>();
      nextGroupBy = ValidateGroupingAndSort(c.Payload, nextGroupBy, nextSort);
      if (hasGroupBy || nextGroupBy == "none")
      {
        SetAlbum(c, albumId, "group_by", nextGroupBy);
      }

      if (hasSort)
      {
        SetAlbum(c, albumId, "sort", nextSort);
      }
    }

    if (c.Payload.Has("layout"))
    {
      SetAlbum(c, albumId, "layout", c.Payload.OptionalChoice("layout", Layouts));
    }

    if (c.Payload.Has("direction"))
    {
      SetAlbum(c, albumId, "sort_direction", c.Payload.OptionalChoice("direction", LibraryQueryRequest.Directions));
    }

    if (c.Payload.Has("selections"))
    {
      if (c.EntityField(IntentTargetKind.Album, albumId, "kind")?.GetValue<string>() != "smart")
      {
        throw new IntentValidationException(c.Payload.Field("selections"), "Only a smart album keeps filters; save a filtered fixed album as a new album.");
      }

      SetAlbum(c, albumId, "query", Selections(c) ?? new JsonObject());
      c.Label = "Album updated";
    }

    if (c.Payload.Has("distance"))
    {
      if (c.EntityField(IntentTargetKind.Album, albumId, "kind")?.GetValue<string>() != "smart")
      {
        throw new IntentValidationException(c.Payload.Field("distance"), "Only a smart album keeps filters; save a filtered fixed album as a new album.");
      }

      SetAlbum(c, albumId, "distance", Distance(c));
      c.Label = "Album updated";
    }

    var currentFolder = ActiveFolder(c.Write, c.EntityField(IntentTargetKind.Album, albumId, "folder")?.GetValue<string>());
    var folderId = c.Payload.Has("folderId") ? Folder(c, c.Payload.OptionalString("folderId")) : currentFolder;
    var order = c.Payload.OptionalInteger("order", 0, int.MaxValue);
    if (folderId != currentFolder || order is not null)
    {
      // A card moved into a folder goes last there unless an order is given.
      SetAlbum(c, albumId, "folder", folderId);
      Place(c, IntentTargetKind.Album, albumId, folderId, order is null ? null : (int)order, currentFolder);
      c.Label ??= folderId != currentFolder ? "Album moved" : "Album moved";
    }

    c.Label ??= "Album changed";
    c.Write.Queue(IntentWriteKind.Album);
  }

  public static void AddItemsCommand(IntentCommandContext c)
  {
    c.Payload.AllowOnly("minnexItemIds");
    var albumId = FixedAlbumTarget(c);
    var added = AddItems(c, albumId, c.Payload.OptionalStrings("minnexItemIds") ?? throw new IntentValidationException(c.Payload.Field("minnexItemIds"), "minnexItemIds is required."));
    c.Label = $"{IntentCommandContext.Count(added, "photo", "photos")} added to “{AlbumName(c.Write, albumId)}”";
    c.Write.Queue(IntentWriteKind.Album);
  }

  public static void RemoveItems(IntentCommandContext c)
  {
    c.Payload.AllowOnly("minnexItemIds");
    var albumId = FixedAlbumTarget(c);
    var ids = c.Payload.OptionalStrings("minnexItemIds") ?? throw new IntentValidationException(c.Payload.Field("minnexItemIds"), "minnexItemIds is required.");
    var removed = 0;
    for (var index = 0; index < ids.Count; index++)
    {
      var item = c.MinnexItem(ids[index], $"{c.Payload.Field("minnexItemIds")}[{index.ToString(CultureInfo.InvariantCulture)}]");
      if (c.Write.Set(new IntentKey(IntentTargetKind.Album, albumId, item.Id, "item"), null, minnexItemId: item.Id) is not null)
      {
        removed++;
      }
    }

    c.Label = $"{IntentCommandContext.Count(removed, "photo", "photos")} taken out of “{AlbumName(c.Write, albumId)}”";
    c.Write.Queue(IntentWriteKind.Album);
  }

  public static void Delete(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    var albumId = AlbumTarget(c);
    SetAlbum(c, albumId, "state", "deleted");
    c.Label = $"Album “{AlbumName(c.Write, albumId)}” deleted";
    c.Write.Queue(IntentWriteKind.Album);
  }

  public static void CreateFolder(IntentCommandContext c)
  {
    c.Payload.AllowOnly("name", "parentId");
    c.RequireTargetCount(0, string.Empty);
    var name = RequiredName(c.Payload);
    var parentId = Folder(c, c.Payload.OptionalString("parentId"));
    if (DepthAbove(c.Write, parentId) + 1 > MaxFolderDepth)
    {
      throw new IntentValidationException(c.Payload.Field("parentId"), TooDeep);
    }

    var folderId = c.Write.NewId("album_folder");
    SetFolder(c, folderId, "state", "active");
    SetFolder(c, folderId, "name", name);
    SetFolder(c, folderId, "parent", parentId);
    SetFolder(c, folderId, "position", Siblings(c, IntentTargetKind.AlbumFolder, parentId, folderId).Count);
    c.Write.AddCreated("folderId", folderId);
    c.Label = $"Folder “{name}” created";
    c.Write.Queue(IntentWriteKind.Album);
  }

  public static void UpdateFolder(IntentCommandContext c)
  {
    c.Payload.AllowOnly("name", "parentId", "order");
    c.RequireTargetCount(1, "an album folder");
    var folderId = c.Entity(IntentTargetKind.AlbumFolder, c.Targets[0], IntentCommandContext.TargetField(0));
    if (c.Payload.Has("name"))
    {
      SetFolder(c, folderId, "name", RequiredName(c.Payload));
    }

    var currentParent = ActiveFolder(c.Write, c.EntityField(IntentTargetKind.AlbumFolder, folderId, "parent")?.GetValue<string>());
    var parentId = c.Payload.Has("parentId") ? Folder(c, c.Payload.OptionalString("parentId")) : currentParent;
    if (parentId != currentParent)
    {
      switch (Placement(c.Write, folderId, parentId))
      {
        case FolderPlacement.Cycle:
          throw new IntentValidationException(c.Payload.Field("parentId"), "A folder cannot go into itself or into a folder inside it.");
        case FolderPlacement.TooDeep:
          throw new IntentValidationException(c.Payload.Field("parentId"), TooDeep);
      }
    }

    var order = c.Payload.OptionalInteger("order", 0, int.MaxValue);
    if (parentId != currentParent || order is not null)
    {
      SetFolder(c, folderId, "parent", parentId);
      Place(c, IntentTargetKind.AlbumFolder, folderId, parentId, order is null ? null : (int)order, currentParent);
    }

    c.Label = "Folder changed";
    c.Write.Queue(IntentWriteKind.Album);
  }

  /// <summary>Removes a folder and keeps what is inside it: its albums and folders move up one level, last there.</summary>
  public static void DeleteFolder(IntentCommandContext c)
  {
    c.Payload.AllowOnly();
    c.RequireTargetCount(1, "an album folder");
    var folderId = c.Entity(IntentTargetKind.AlbumFolder, c.Targets[0], IntentCommandContext.TargetField(0));
    var parentId = c.EntityField(IntentTargetKind.AlbumFolder, folderId, "parent")?.GetValue<string>();
    SetFolder(c, folderId, "state", "deleted");
    Renumber(c, IntentTargetKind.AlbumFolder, parentId);
    foreach (var kind in new[] { IntentTargetKind.AlbumFolder, IntentTargetKind.Album })
    {
      var parentField = kind == IntentTargetKind.Album ? "folder" : "parent";
      var moved = Siblings(c, kind, folderId, null);
      var position = Siblings(c, kind, parentId, null).Count;
      foreach (var id in moved)
      {
        c.Write.Set(IntentKey.Of(kind, id, parentField), parentId);
        c.Write.Set(IntentKey.Of(kind, id, "position"), position++);
      }
    }

    c.Label = "Folder removed, its albums kept";
    c.Write.Queue(IntentWriteKind.Album);
  }

  private static string TooDeep => $"Folders go at most {MaxFolderDepth.ToString(CultureInfo.InvariantCulture)} deep.";

  /// <summary>
  /// Whether a folder may go under a parent: not into itself or a folder inside it, and not so deep that it, with
  /// the folders inside it, nests past <see cref="MaxFolderDepth"/>. A folder in a tree that is deeper already may
  /// move wherever it gets no deeper, so it can always be moved out.
  /// </summary>
  public static FolderPlacement Placement(IntentSqlContext ctx, string folderId, string? parentId)
  {
    var above = 0;
    for (var ancestor = parentId; ancestor is not null; ancestor = ParentOf(ctx, ancestor))
    {
      if (ancestor == folderId)
      {
        return FolderPlacement.Cycle;
      }

      above++;
    }

    var height = Height(ctx, folderId);
    return above + height <= MaxFolderDepth || above + height <= DepthAbove(ctx, ParentOf(ctx, folderId)) + height
        ? FolderPlacement.Fits
        : FolderPlacement.TooDeep;
  }

  /// <summary>The levels from the top down to a folder, 0 for the top level.</summary>
  private static int DepthAbove(IntentSqlContext ctx, string? folderId)
  {
    var depth = 0;
    for (var folder = folderId; folder is not null; folder = ParentOf(ctx, folder))
    {
      depth++;
    }

    return depth;
  }

  private static string? ParentOf(IntentSqlContext ctx, string folderId)
  {
    var command = ctx.Command("SELECT parent_id FROM album_folders WHERE id = $id;");
    command.Parameters.AddWithValue("$id", folderId);
    return command.ExecuteScalar() as string;
  }

  /// <summary>The levels of a folder and the folders inside it: 1 for a folder with no folder in it.</summary>
  private static int Height(IntentSqlContext ctx, string folderId)
  {
    var command = ctx.Command("SELECT id FROM album_folders WHERE state = 'active' AND parent_id = $id;");
    command.Parameters.AddWithValue("$id", folderId);
    var children = new List<string>();
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        children.Add(reader.GetString(0));
      }
    }

    return 1 + children.Select(child => Height(ctx, child)).DefaultIfEmpty(0).Max();
  }

  /// <summary>The folder when it is still there; a folder that was taken back or removed counts as the top level.</summary>
  private static string? ActiveFolder(IntentSqlContext ctx, string? folderId)
  {
    if (folderId is null)
    {
      return null;
    }

    var command = ctx.Command("SELECT 1 FROM album_folders WHERE id = $id AND state = 'active';");
    command.Parameters.AddWithValue("$id", folderId);
    return command.ExecuteScalar() is null ? null : folderId;
  }

  /// <summary>Whether undoing a folder's move may put it under its old parent again: it may not if a later change made that a cycle or too deep.</summary>
  public static bool CanRestoreParent(IntentSqlContext ctx, string folderId, string? beforeJson)
  {
    var parentId = beforeJson is null ? null : JsonNode.Parse(beforeJson)?.GetValue<string>();
    return Placement(ctx, folderId, parentId) == FolderPlacement.Fits;
  }

  private static int AddItems(IntentCommandContext c, string albumId, IReadOnlyList<string> ids)
  {
    var addedFrom = c.Surface == "library_selection_bar" ? "selection_bar" : "save_form";
    var added = 0;
    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (var index = 0; index < ids.Count; index++)
    {
      var item = c.MinnexItem(ids[index], $"{c.Payload.Field("minnexItemIds")}[{index.ToString(CultureInfo.InvariantCulture)}]");
      var key = new IntentKey(IntentTargetKind.Album, albumId, item.Id, "item");
      if (!seen.Add(item.Id) || c.Write.Read(key) is not null)
      {
        continue;
      }

      c.Write.Set(key, new JsonObject { ["addedFrom"] = addedFrom }, minnexItemId: item.Id);
      added++;
    }

    return added;
  }

  /// <summary>
  /// The selections of a smart album: per dimension, the chosen and the left-out value ids, each
  /// with the label it had when saved, so a chip can still name a value that disappeared.
  /// </summary>
  private static JsonObject? Selections(IntentCommandContext c)
  {
    if (c.Payload.OptionalElement("selections") is not { } selections)
    {
      return null;
    }

    var field = c.Payload.Field("selections");
    if (selections.ValueKind != JsonValueKind.Object)
    {
      throw new IntentValidationException(field, "selections must be an object of dimensions.");
    }

    var result = new JsonObject();
    foreach (var dimension in selections.EnumerateObject())
    {
      var dimensionField = $"{field}.{dimension.Name}";
      if (dimension.Value.ValueKind != JsonValueKind.Object)
      {
        throw new IntentValidationException(dimensionField, "A dimension's selection is { selected, excluded }.");
      }

      var selection = new JsonObject();
      foreach (var part in dimension.Value.EnumerateObject())
      {
        if (part.Name is not ("selected" or "excluded") || part.Value.ValueKind != JsonValueKind.Array)
        {
          throw new IntentValidationException($"{dimensionField}.{part.Name}", "A dimension's selection has the arrays selected and excluded.");
        }

        var values = new JsonArray();
        var index = 0;
        foreach (var value in part.Value.EnumerateArray())
        {
          var valueField = $"{dimensionField}.{part.Name}[{index.ToString(CultureInfo.InvariantCulture)}]";
          if (value.ValueKind != JsonValueKind.Object
              || !value.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString())
              || !value.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.String)
          {
            throw new IntentValidationException(valueField, "A selected value is { id, label }: its stable id and the label it has now.");
          }

          values.Add(new JsonObject { ["id"] = id.GetString(), ["label"] = label.GetString() });
          index++;
        }

        selection[part.Name] = values;
      }

      result[dimension.Name] = selection;
    }

    return result;
  }

  /// <summary>The distance filter of a smart album, checked with the gallery query's rules, or null when cleared.</summary>
  private static JsonObject? Distance(IntentCommandContext c)
  {
    if (c.Payload.OptionalElement("distance") is not { } distance)
    {
      return null;
    }

    LibraryDistanceRequest parsed;
    try
    {
      parsed = LibraryQueryRequest.ParseDistance(distance, c.Payload.Field("distance"));
    }
    catch (LibraryQueryValidationException ex)
    {
      throw new IntentValidationException(ex.Field, ex.Message);
    }

    var result = new JsonObject
    {
      ["minnexItemId"] = parsed.MinnexItemId,
      ["picture"] = parsed.Picture!.Value,
    };
    if (parsed.TimeSeconds is { } timeSeconds)
    {
      result["timeSeconds"] = timeSeconds;
    }

    if (parsed.PositionMetres is { } positionMetres)
    {
      result["positionMetres"] = positionMetres;
    }

    return result;
  }

  /// <summary>Puts an album or folder at a position among the cards of its level and numbers the level again.</summary>
  private static void Place(IntentCommandContext c, string kind, string id, string? parentId, int? order, string? previousParentId)
  {
    var siblings = Siblings(c, kind, parentId, id);
    siblings.Insert(Math.Min(order ?? siblings.Count, siblings.Count), id);
    for (var position = 0; position < siblings.Count; position++)
    {
      c.Write.Set(IntentKey.Of(kind, siblings[position], "position"), position);
    }

    if (previousParentId != parentId)
    {
      Renumber(c, kind, previousParentId);
    }
  }

  private static void Renumber(IntentCommandContext c, string kind, string? parentId)
  {
    var siblings = Siblings(c, kind, parentId, null);
    for (var position = 0; position < siblings.Count; position++)
    {
      c.Write.Set(IntentKey.Of(kind, siblings[position], "position"), position);
    }
  }

  /// <summary>The active albums or folders of one level, in their order, without <paramref name="except"/>.</summary>
  private static List<string> Siblings(IntentCommandContext c, string kind, string? parentId, string? except)
  {
    var sql = kind == IntentTargetKind.Album
        ? "SELECT id FROM albums WHERE state = 'active' AND folder_id IS $parent ORDER BY position, created_at, id;"
        : "SELECT id FROM album_folders WHERE state = 'active' AND parent_id IS $parent ORDER BY position, created_at, id;";
    var command = c.Write.Command(sql);
    command.Parameters.AddWithValue("$parent", (object?)parentId ?? DBNull.Value);
    var ids = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      if (reader.GetString(0) != except)
      {
        ids.Add(reader.GetString(0));
      }
    }

    return ids;
  }

  private static string? Folder(IntentCommandContext c, string? folderId) =>
      string.IsNullOrEmpty(folderId) ? null : c.Entity(IntentTargetKind.AlbumFolder, folderId, c.Payload.Field(c.Payload.Has("parentId") ? "parentId" : "folderId"));

  private static string AlbumTarget(IntentCommandContext c)
  {
    c.RequireTargetCount(1, "an album");
    return c.Entity(IntentTargetKind.Album, c.Targets[0], IntentCommandContext.TargetField(0));
  }

  private static string FixedAlbumTarget(IntentCommandContext c)
  {
    var albumId = AlbumTarget(c);
    return c.EntityField(IntentTargetKind.Album, albumId, "kind")?.GetValue<string>() == "fixed"
        ? albumId
        : throw new IntentValidationException(IntentCommandContext.TargetField(0), "Only a fixed album holds chosen minnex items; a smart album's filters decide what it holds.");
  }

  public static string? AlbumName(IntentSqlContext ctx, string albumId)
  {
    var command = ctx.Command("SELECT name FROM albums WHERE id = $id;");
    command.Parameters.AddWithValue("$id", albumId);
    return command.ExecuteScalar() as string;
  }

  private static string? ValidateGroupingAndSort(IntentPayload payload, string? groupBy, string? sort)
  {
    var isFileSort = LibraryQueryRequest.IsFileSort(sort);
    if (isFileSort)
    {
      if (groupBy is not null && groupBy != "none")
      {
        throw new IntentValidationException(payload.Field("groupBy"), LibraryQueryRequest.FileSortRequiresNoGroupingMessage);
      }

      return "none";
    }

    if (groupBy == "none")
    {
      throw new IntentValidationException(payload.Field("sort"), LibraryQueryRequest.NoGroupingRequiresFileSortMessage);
    }

    return groupBy;
  }

  private static string RequiredName(IntentPayload payload)
  {
    var name = payload.RequiredString("name", MaxNameLength);
    return name.Length > 0 ? name : throw new IntentValidationException(payload.Field("name"), "name must not be empty.");
  }

  private static void SetAlbum(IntentCommandContext c, string albumId, string field, JsonNode? value) =>
      c.Write.Set(IntentKey.Of(IntentTargetKind.Album, albumId, field), value);

  private static void SetFolder(IntentCommandContext c, string folderId, string field, JsonNode? value) =>
      c.Write.Set(IntentKey.Of(IntentTargetKind.AlbumFolder, folderId, field), value);
}
