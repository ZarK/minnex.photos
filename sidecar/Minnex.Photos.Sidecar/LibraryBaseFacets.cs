// The filter dimensions the library records give on their own: Dates (the effective capture time),
// Folders (the canonical file copy's source folder and the folders of its relative path), Imports
// (the import jobs that found a file copy of the minnex item) and Export (in the export, or left out
// with the user's reason).

using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The Dates dimension from the effective capture time and its precision.</summary>
internal sealed class DateFacetSource : IFacetSource
{
  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[] { DateFacet.Definition };

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    var times = new Dictionary<int, EffectiveCaptureTime>(items.Count);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT m.ordinal, m.captured_at, m.captured_at_precision,
                 time.kind, time.local_datetime, time.date, time.precision, time.year, time.month, time.season, time.year_from, time.year_to
          FROM json_each($ordinals) AS wanted
          JOIN minnex_items AS m ON m.ordinal = wanted.value
          LEFT JOIN item_capture_time_intent AS time ON time.minnex_item_id = m.id;
          """;
      command.Parameters.AddWithValue("$ordinals", LibraryFacetQueries.Ordinals(items));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        var intent = reader.IsDBNull(3)
            ? null
            : new CaptureTimeIntent(
                reader.GetString(3),
                LibraryFacetQueries.Text(reader, 4),
                LibraryFacetQueries.Text(reader, 5),
                LibraryFacetQueries.Text(reader, 6),
                LibraryFacetQueries.Number(reader, 7),
                LibraryFacetQueries.Number(reader, 8),
                LibraryFacetQueries.Text(reader, 9),
                LibraryFacetQueries.Number(reader, 10),
                LibraryFacetQueries.Number(reader, 11));
        times[reader.GetInt32(0)] = EffectiveCaptureTime.Of(LibraryFacetQueries.Text(reader, 1), LibraryFacetQueries.Text(reader, 2), intent);
      }
    }

    foreach (var item in items)
    {
      var time = times.GetValueOrDefault(item.Ordinal, EffectiveCaptureTime.Undated);
      batch.SetLeaves(item.Ordinal, DateFacet.DimensionKey, new[] { time.AddDateLeaf(batch) });
    }
  }
}

/// <summary>
/// The Folders dimension: the source folder and the folders of the relative path of every file copy of
/// the minnex item, so a photo shows under each folder where a copy of it lies. Value ids use the path
/// keys of the names as they were meant (<see cref="FolderNames"/>), so a folder keeps its id when only
/// the letter case of its name changes, and names an old sync broke are one folder with the real one.
/// </summary>
internal sealed class FolderFacetSource : IFacetSource
{
  public const string DimensionKey = "folder";

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[]
  {
    new FacetDimensionDefinition(DimensionKey, "Folders", "Folder", FacetDimensionKind.Hierarchy, FacetDimensionOptions.MultiValued),
  };

  public static string SourceFolderNodeId(string sourceFolderId) => $"folder:{sourceFolderId}";

  public static string FolderNodeId(string sourceFolderId, string folderKey) => $"folder:{sourceFolderId}/{folderKey}";

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    var leaves = new Dictionary<int, HashSet<string>>(items.Count);
    var added = new HashSet<string>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT m.ordinal, copy.source_folder_id, source.name, copy.relative_path, copy.folder_key, source.ignores_case
          FROM json_each($ordinals) AS wanted
          JOIN minnex_items AS m ON m.ordinal = wanted.value
          JOIN file_copies AS copy ON copy.minnex_item_id = m.id AND copy.state <> 'replaced'
          JOIN source_folders AS source ON source.id = copy.source_folder_id;
          """;
      command.Parameters.AddWithValue("$ordinals", LibraryFacetQueries.Ordinals(items));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceFolderId = reader.GetString(1);
        var sourceNode = SourceFolderNodeId(sourceFolderId);
        if (added.Add(sourceNode))
        {
          batch.UpsertNode(DimensionKey, new FacetNodeSpec(sourceNode, reader.GetString(2)));
        }

        var ordinal = reader.GetInt32(0);
        (leaves.TryGetValue(ordinal, out var own) ? own : leaves[ordinal] = new HashSet<string>(StringComparer.Ordinal))
            .Add(AddFolders(batch, added, sourceFolderId, sourceNode, reader.GetString(3), reader.GetString(4), reader.GetInt64(5) != 0));
      }
    }

    foreach (var item in items)
    {
      batch.SetLeaves(item.Ordinal, DimensionKey, leaves.TryGetValue(item.Ordinal, out var own) ? own.ToArray() : Array.Empty<string>());
    }
  }

  /// <summary>Adds the folder nodes of a relative path under its source folder and returns the deepest one's id.</summary>
  private static string AddFolders(FacetIndexBatch batch, HashSet<string> added, string sourceFolderId, string sourceNode, string relativePath, string folderKey, bool ignoresCase)
  {
    if (folderKey.Length == 0)
    {
      return sourceNode;
    }

    var names = relativePath.Split('/');
    var keys = folderKey.Split('/');
    var parent = sourceNode;
    if (names.Length == keys.Length + 1)
    {
      names = names[..^1].Select(FolderNames.Mend).ToArray();
      keys = PathKeys.Key(string.Join('/', names), ignoresCase).Split('/');
    }

    for (var depth = 0; depth < keys.Length; depth++)
    {
      var id = FolderNodeId(sourceFolderId, string.Join('/', keys, 0, depth + 1));
      if (added.Add(id))
      {
        // The name of a folder as it was meant, when the path has as many folders as its key.
        batch.UpsertNode(DimensionKey, new FacetNodeSpec(id, names.Length == keys.Length ? names[depth] : keys[depth], parent));
      }

      parent = id;
    }

    return parent;
  }
}

/// <summary>
/// The resolved folder of each minnex item: one hidden flat value per item, keyed by the source folder of the file copy
/// that gave the folder and the folder's path key within that source folder. Group by Folder reads this dimension so
/// each photo appears in exactly one folder group while the Folders filter keeps every copy's folder.
/// </summary>
internal sealed class ItemFolderFacetSource : IFacetSource
{
  public const string DimensionKey = "item_folder";

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[]
  {
    new FacetDimensionDefinition(DimensionKey, "Folder", "Folder", FacetDimensionKind.Flat, FacetDimensionOptions.Hidden),
  };

  public static string RootNodeId(string sourceFolderId) => $"item_folder:{sourceFolderId}";

  public static string FolderNodeId(string sourceFolderId, string folderKey) => $"item_folder:{sourceFolderId}/{folderKey}";

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    var leaves = new Dictionary<int, string>(items.Count);
    var added = new HashSet<string>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT m.ordinal, m.folder, copy.source_folder_id, source.name, source.ignores_case
          FROM json_each($ordinals) AS wanted
          JOIN minnex_items AS m ON m.ordinal = wanted.value
          LEFT JOIN effective_values AS e ON e.minnex_item_id = m.id
          LEFT JOIN file_copies AS copy ON copy.id = json_extract(e.provenance, '$.folder.fileCopyId')
          LEFT JOIN source_folders AS source ON source.id = copy.source_folder_id;
          """;
      command.Parameters.AddWithValue("$ordinals", LibraryFacetQueries.Ordinals(items));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        if (reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3))
        {
          continue;
        }

        var ordinal = reader.GetInt32(0);
        var folder = reader.GetString(1);
        var sourceFolderId = reader.GetString(2);
        var sourceName = reader.GetString(3);
        var ignoresCase = !reader.IsDBNull(4) && reader.GetInt64(4) != 0;
        var id = folder.Length == 0
            ? RootNodeId(sourceFolderId)
            : FolderNodeId(sourceFolderId, PathKeys.Key(folder, ignoresCase));
        if (added.Add(id))
        {
          var label = folder.Length == 0 ? sourceName : $"{sourceName} · {folder}";
          batch.UpsertNode(DimensionKey, new FacetNodeSpec(id, label, Flags: FacetNodeFlags.Hidden));
        }

        leaves[ordinal] = id;
      }
    }

    foreach (var item in items)
    {
      batch.SetLeaves(item.Ordinal, DimensionKey, leaves.TryGetValue(item.Ordinal, out var id) ? new[] { id } : Array.Empty<string>());
    }
  }
}

/// <summary>
/// Whether a minnex item left the library through its folders or on its own: one hidden value, which keeps it out of
/// every result as a hidden person keeps a photo out. There is no filter of it.
/// </summary>
internal sealed class LeftOutFacetSource : IFacetSource
{
  public const string DimensionKey = "left_out";
  public const string LeftOutId = "left_out:yes";

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[]
  {
    new FacetDimensionDefinition(DimensionKey, "Left out", "Left out", FacetDimensionKind.Flat, FacetDimensionOptions.Hidden | FacetDimensionOptions.HiddenValuesVeilItems),
  };

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    batch.UpsertNode(DimensionKey, new FacetNodeSpec(LeftOutId, "Left out", Flags: FacetNodeFlags.Hidden));
    var leftOut = new HashSet<int>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT m.ordinal FROM json_each($ordinals) AS wanted
          JOIN minnex_items AS m ON m.ordinal = wanted.value
          JOIN left_out_photos AS out ON out.minnex_item_id = m.id;
          """;
      command.Parameters.AddWithValue("$ordinals", LibraryFacetQueries.Ordinals(items));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        leftOut.Add(reader.GetInt32(0));
      }
    }

    foreach (var item in items)
    {
      batch.SetLeaves(item.Ordinal, DimensionKey, leftOut.Contains(item.Ordinal) ? new[] { LeftOutId } : Array.Empty<string>());
    }
  }
}

/// <summary>
/// Whether a photo is hidden in Apple Photos (the osxphotos record of any of its copies says so): one value, flagged hidden while the
/// library keeps such photos out of sight (the <c>apple.hidden</c> setting), which then keeps the photo out of every result, count and
/// suggestion as a hidden person keeps a photo out. The photo holds the value whatever the setting says, so a change of the setting
/// moves only the flag. There is no filter of it. The rule is <see cref="ShownItems.AppleHidden"/>.
/// </summary>
internal sealed class AppleHiddenFacetSource : IFacetSource
{
  public const string DimensionKey = "apple_hidden";
  public const string HiddenId = "apple_hidden:yes";

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[]
  {
    new FacetDimensionDefinition(DimensionKey, "Hidden in Apple Photos", "Hidden in Apple Photos", FacetDimensionKind.Flat, FacetDimensionOptions.Hidden | FacetDimensionOptions.HiddenValuesVeilItems),
  };

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    using var setting = connection.CreateCommand();
    setting.CommandText = $"SELECT {ShownItems.AppleHiddenOn};";
    var hides = setting.ExecuteScalar() is not long on || on != 0;
    batch.UpsertNode(DimensionKey, new FacetNodeSpec(HiddenId, "Hidden in Apple Photos", Flags: hides ? FacetNodeFlags.Hidden : FacetNodeFlags.None));
    var hidden = new HashSet<int>();
    var minOrdinal = int.MaxValue;
    var maxOrdinal = int.MinValue;
    foreach (var item in items)
    {
      if (item.Ordinal < minOrdinal)
      {
        minOrdinal = item.Ordinal;
      }

      if (item.Ordinal > maxOrdinal)
      {
        maxOrdinal = item.Ordinal;
      }
    }

    if (items.Count > 0)
    {
      using var command = connection.CreateCommand();
      command.CommandText = """
          SELECT DISTINCT m.ordinal
          FROM apple_photos_records AS a INDEXED BY idx_apple_photos_records_hidden
          CROSS JOIN file_copies AS c ON c.active_revision_id = a.revision_id AND c.active_revision_id IS NOT NULL AND c.state <> 'replaced'
          CROSS JOIN minnex_items AS m ON m.id = c.minnex_item_id AND m.ordinal BETWEEN $minOrdinal AND $maxOrdinal
          WHERE a.hidden = 1;
          """;
      command.Parameters.AddWithValue("$minOrdinal", minOrdinal);
      command.Parameters.AddWithValue("$maxOrdinal", maxOrdinal);
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        hidden.Add(reader.GetInt32(0));
      }
    }

    foreach (var item in items)
    {
      batch.SetLeaves(item.Ordinal, DimensionKey, hidden.Contains(item.Ordinal) ? new[] { HiddenId } : Array.Empty<string>());
    }
  }
}

/// <summary>The Imports dimension: one value per import job that found a file copy of the minnex item.</summary>
internal sealed class ImportFacetSource : IFacetSource
{
  public const string DimensionKey = "import";

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[]
  {
    new FacetDimensionDefinition(DimensionKey, "Imports", "Import", FacetDimensionKind.Flat, FacetDimensionOptions.MultiValued | FacetDimensionOptions.CollapsedByDefault),
  };

  public static string NodeId(string jobId) => $"import:{jobId}";

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    var leaves = new Dictionary<int, List<string>>(items.Count);
    var added = new HashSet<string>(StringComparer.Ordinal);
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT DISTINCT m.ordinal, job.id, job.name, job.created_at
          FROM json_each($ordinals) AS wanted
          JOIN minnex_items AS m ON m.ordinal = wanted.value
          JOIN file_copies AS copy ON copy.minnex_item_id = m.id
          JOIN discovered_files AS found ON found.file_copy_id = copy.id
          JOIN jobs AS job ON job.id = found.job_id;
          """;
      command.Parameters.AddWithValue("$ordinals", LibraryFacetQueries.Ordinals(items));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        cancellationToken.ThrowIfCancellationRequested();
        var id = NodeId(reader.GetString(1));
        if (added.Add(id))
        {
          // Newest import first in the tree's own order.
          var created = DateTimeOffset.TryParse(reader.GetString(3), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.UtcTicks : 0;
          batch.UpsertNode(DimensionKey, new FacetNodeSpec(id, reader.GetString(2), null, -created / TimeSpan.TicksPerSecond));
        }

        var ordinal = reader.GetInt32(0);
        if (!leaves.TryGetValue(ordinal, out var list))
        {
          list = new List<string>(1);
          leaves[ordinal] = list;
        }

        list.Add(id);
      }
    }

    foreach (var item in items)
    {
      batch.SetLeaves(item.Ordinal, DimensionKey, leaves.TryGetValue(item.Ordinal, out var list) ? list : Array.Empty<string>());
    }
  }
}

/// <summary>The Excluded dimension: included or excluded. Excluded minnex items are omitted from results while nothing in this dimension is chosen.</summary>
internal sealed class ExportFacetSource : IFacetSource
{
  public const string DimensionKey = "export";
  public const string InId = "export:in";
  public const string LeftOutId = "export:out";

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[]
  {
    new FacetDimensionDefinition(DimensionKey, "Excluded", "Excluded", FacetDimensionKind.Flat, FacetDimensionOptions.NaturalOrder),
  };

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    batch.UpsertNode(DimensionKey, new FacetNodeSpec(InId, "Included", null, 0));
    batch.UpsertNode(DimensionKey, new FacetNodeSpec(LeftOutId, "Excluded", null, 1));

    // Excluded items are omitted from the default library view until this dimension is chosen.
    batch.SetDefaultExclusions(DimensionKey, new[] { LeftOutId });

    var excluded = new HashSet<int>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT m.ordinal
          FROM json_each($ordinals) AS wanted
          JOIN minnex_items AS m ON m.ordinal = wanted.value
          JOIN item_export_intent AS export ON export.minnex_item_id = m.id;
          """;
      command.Parameters.AddWithValue("$ordinals", LibraryFacetQueries.Ordinals(items));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        excluded.Add(reader.GetInt32(0));
      }
    }

    foreach (var item in items)
    {
      batch.SetLeaves(item.Ordinal, DimensionKey, new[] { excluded.Contains(item.Ordinal) ? LeftOutId : InId });
    }
  }
}

/// <summary>The Favourites dimension: native photo/video favourites marked by the user or mapped from Apple Photos on import.</summary>
internal sealed class FavoriteFacetSource : IFacetSource
{
  public const string DimensionKey = "favorite";
  public const string YesId = "favorite:yes";
  public const string NoId = "favorite:no";

  public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = new[]
  {
    new FacetDimensionDefinition(DimensionKey, "Favourites", "Favourite", FacetDimensionKind.Flat, FacetDimensionOptions.NaturalOrder),
  };

  public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    batch.UpsertNode(DimensionKey, new FacetNodeSpec(YesId, "Favourites", null, 0));
    batch.UpsertNode(DimensionKey, new FacetNodeSpec(NoId, "Not favourites", null, 1));

    var favorites = new HashSet<int>();
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          SELECT m.ordinal
          FROM json_each($ordinals) AS wanted
          JOIN minnex_items AS m ON m.ordinal = wanted.value
          JOIN item_favorite_intent AS fav ON fav.minnex_item_id = m.id;
          """;
      command.Parameters.AddWithValue("$ordinals", LibraryFacetQueries.Ordinals(items));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        favorites.Add(reader.GetInt32(0));
      }
    }

    foreach (var item in items)
    {
      batch.SetLeaves(item.Ordinal, DimensionKey, new[] { favorites.Contains(item.Ordinal) ? YesId : NoId });
    }
  }
}

/// <summary>Helpers the facet sources of the library records share.</summary>
internal static class LibraryFacetQueries
{
  /// <summary>The ordinals of the items as a JSON array, for <c>json_each</c>.</summary>
  public static string Ordinals(IReadOnlyList<FacetItem> items) => JsonSerializer.Serialize(items.Select(item => item.Ordinal));

  public static string? Text(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

  public static int? Number(SqliteDataReader reader, int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetInt32(ordinal);
}
