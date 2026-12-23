using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// One edited version of a minnex item: a file copy (<see cref="Kind"/> <c>file_copy</c>) that explicit metadata states is
/// an edited version (<see cref="From"/> <c>metadata</c>) or that the user marked as an edit (<c>user</c>), or an edit
/// made in Photos (<c>derivative</c>, from <c>photos</c>).
/// </summary>
internal sealed record EditedVersion(string Kind, string? FileCopyId, string? DerivativeId, string From);

/// <summary>The edited versions of minnex items: the stated and the marked file copies, then the active edits made in Photos.</summary>
internal static class EditedVersions
{
  public const string FileCopyKind = "file_copy";
  public const string DerivativeKind = "derivative";
  public const string FromMetadata = "metadata";
  public const string FromUser = "user";
  public const string FromPhotos = "photos";

  /// <summary>
  /// The edited versions of the given minnex items, per minnex item: its file copies by id, each once, then its active
  /// edits made in Photos by id. A minnex item without any has no key.
  /// </summary>
  public static IReadOnlyDictionary<string, IReadOnlyList<EditedVersion>> Of(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds, SqliteTransaction? transaction = null)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var result = new Dictionary<string, IReadOnlyList<EditedVersion>>(StringComparer.Ordinal);
    if (minnexItemIds.Count == 0)
    {
      return result;
    }

    var lists = new Dictionary<string, List<EditedVersion>>(StringComparer.Ordinal);
    void Add(string minnexItemId, EditedVersion version)
    {
      if (!lists.TryGetValue(minnexItemId, out var list))
      {
        lists[minnexItemId] = list = new List<EditedVersion>();
      }

      list.Add(version);
    }

    using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(minnexItemIds));
    command.CommandText = """
        SELECT c.minnex_item_id, c.id,
               EXISTS (SELECT 1 FROM file_copy_version_statements AS s WHERE s.file_copy_id = c.id AND s.statement = 'edited_version') AS stated
        FROM file_copies AS c
        LEFT JOIN file_copy_intent AS i ON i.file_copy_id = c.id
        WHERE c.minnex_item_id IN (SELECT value FROM json_each($ids))
          AND (i.marked_edit = 1 OR EXISTS (SELECT 1 FROM file_copy_version_statements AS s WHERE s.file_copy_id = c.id AND s.statement = 'edited_version'))
        ORDER BY c.minnex_item_id, c.id;
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        Add(reader.GetString(0), new EditedVersion(FileCopyKind, reader.GetString(1), null, reader.GetInt64(2) == 1 ? FromMetadata : FromUser));
      }
    }

    command.CommandText = """
        SELECT minnex_item_id, id FROM photo_derivatives
        WHERE minnex_item_id IN (SELECT value FROM json_each($ids)) AND kind = 'edit' AND state = 'active'
        ORDER BY minnex_item_id, id;
        """;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        Add(reader.GetString(0), new EditedVersion(DerivativeKind, null, reader.GetString(1), FromPhotos));
      }
    }

    foreach (var (id, list) in lists)
    {
      result[id] = list;
    }

    return result;
  }
}
