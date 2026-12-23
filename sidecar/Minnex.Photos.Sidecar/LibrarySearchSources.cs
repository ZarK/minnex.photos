// What picture searches and colour matches read in a real library: the stored image embeddings and
// the palette colours of the colour analysis.

using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The image embeddings the understand stage stored (<c>image_embeddings</c>), by minnex item ordinal.</summary>
internal sealed class StoredImageEmbeddings : IImageEmbeddingSource
{
  public void Read(SqliteConnection connection, string modelId, IReadOnlyList<FacetItem>? items, Action<int, ReadOnlySpan<sbyte>> sink, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(sink);
    if (!Exists(connection) || items is { Count: 0 })
    {
      return;
    }

    using var command = connection.CreateCommand();
    command.CommandText = items is null
        ? """
          SELECT m.ordinal, e.embedding FROM image_embeddings AS e
          JOIN minnex_items AS m ON m.id = e.minnex_item_id
          WHERE e.model_id = $model AND e.state = 'read' AND m.state = 'active';
          """
        : """
          SELECT m.ordinal, e.embedding FROM image_embeddings AS e
          JOIN minnex_items AS m ON m.id = e.minnex_item_id
          WHERE e.minnex_item_id IN (SELECT value FROM json_each($ids)) AND e.model_id = $model AND e.state = 'read' AND m.state = 'active';
          """;
    command.Parameters.AddWithValue("$model", modelId);
    if (items is not null)
    {
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(items.Select(item => item.MinnexItemId)));
    }

    var buffer = Array.Empty<byte>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      cancellationToken.ThrowIfCancellationRequested();
      var length = (int)reader.GetBytes(1, 0, null, 0, 0);
      if (buffer.Length < length)
      {
        buffer = new byte[length];
      }

      reader.GetBytes(1, 0, buffer, 0, length);
      sink(reader.GetInt32(0), System.Runtime.InteropServices.MemoryMarshal.Cast<byte, sbyte>(buffer.AsSpan(0, length)));
    }
  }

  private static bool Exists(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'image_embeddings');";
    return command.ExecuteScalar() is long exists && exists == 1;
  }
}

/// <summary>
/// The colour match over the palette colours of the colour analysis. The colours are read into memory
/// on the first match and follow the library feed after that.
/// </summary>
internal sealed class PaletteColorMatcher : IColorMatcher
{
  private readonly string databasePath;
  private readonly object gate = new();
  private volatile ColorMatchIndex? index;

  public PaletteColorMatcher(string databasePath, LibraryFeed feed)
  {
    ArgumentNullException.ThrowIfNull(feed);
    this.databasePath = databasePath;
    feed.ItemsRefreshed += OnItemsRefreshed;
    feed.ViewReplaced += _ => index = null;
  }

  public IReadOnlyList<ColorMatch> Match(SqliteConnection connection, double lightness, double a, double b, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var loaded = index;
    if (loaded is null)
    {
      lock (gate)
      {
        loaded = index ??= Exists(connection) ? ColorMatchIndex.Load(connection, cancellationToken) : new ColorMatchIndex();
      }
    }

    return loaded.MatchDistances(lightness, a, b, cancellationToken);
  }

  private void OnItemsRefreshed(LibraryView view, IReadOnlyList<FacetItem> items)
  {
    if (items.Count == 0)
    {
      return;
    }

    // Under the gate, so a load that is reading now is followed by this refresh.
    lock (gate)
    {
      if (index is not { } loaded)
      {
        return;
      }

      using var connection = PipelineSqlite.OpenRead(databasePath);
      if (Exists(connection))
      {
        loaded.Refresh(connection, items);
      }
    }
  }

  private static bool Exists(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'color_swatches');";
    return command.ExecuteScalar() is long exists && exists == 1;
  }
}
