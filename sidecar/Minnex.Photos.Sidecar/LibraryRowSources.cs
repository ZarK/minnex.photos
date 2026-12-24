// What the stages add to the library's rows and to the grid index: the tile colour a photo shows before
// its picture arrives, and the pick score that says which photos stand for many.

using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The tile colour of each minnex item, from its colour analysis.</summary>
internal sealed class ColorRowSource : ILibraryRowSource
{
  public void Fill(LibraryRowBatch rows, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(rows);
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);
    if (items.Count == 0)
    {
      return;
    }

    var colors = new Dictionary<string, int>(StringComparer.Ordinal);
    using (var exists = connection.CreateCommand())
    {
      exists.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'color_profiles');";
      if (exists.ExecuteScalar() is long found && found == 1)
      {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT minnex_item_id, tile_color FROM color_profiles WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(items.Select(item => item.MinnexItemId)));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          var text = reader.GetString(1);
          if (text.Length == 7 && text[0] == '#' && int.TryParse(text.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
          {
            colors[reader.GetString(0)] = rgb;
          }
        }
      }
    }

    // An item without a colour analysis is cleared, so a colour that went away leaves its row too.
    foreach (var item in items)
    {
      cancellationToken.ThrowIfCancellationRequested();
      rows.SetTileColor(item.Ordinal, colors.TryGetValue(item.MinnexItemId, out var value) ? value : null);
    }
  }
}

/// <summary>
/// Whether a tile is drawn blurred, from the item's sensitive state under the library's settings: a
/// flagged item is blurred in the grid exactly when the photo view blurs it. An item without an assessment
/// is drawn as a flagged item is, also before the assessment has written anything for it: every
/// photo and video goes through the assessment, so one without a row is one it has not reached.
/// </summary>
internal sealed class SensitivityRowSource : ILibraryRowSource
{
  public void Fill(LibraryRowBatch rows, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(rows);
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(items);
    if (items.Count == 0)
    {
      return;
    }

    var settings = SensitivitySettingsStore.Read(connection);
    const int chunk = 2_000;
    for (var start = 0; start < items.Count; start += chunk)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var slice = items.Skip(start).Take(chunk).ToArray();
      var flags = VeilFlags(connection, settings, slice.Select(item => item.MinnexItemId).ToArray());
      foreach (var item in slice)
      {
        rows.SetFlags(item.Ordinal, TileFlags.Blurred, flags[item.MinnexItemId]);
      }
    }
  }

  /// <summary>
  /// The <see cref="TileFlags.Blurred"/> flag of each minnex item under the library's settings: blurred as the photo
  /// view blurs it. An item without an assessment has the state of a flagged item (<see cref="ItemSensitivityRow.StateOf"/>),
  /// so it is blurred unless the library shows flagged photos.
  /// </summary>
  public static Dictionary<string, TileFlags> VeilFlags(SqliteConnection connection, SensitivitySettings settings, IReadOnlyCollection<string> minnexItemIds)
  {
    ArgumentNullException.ThrowIfNull(connection);
    ArgumentNullException.ThrowIfNull(minnexItemIds);
    var flags = new Dictionary<string, TileFlags>(StringComparer.Ordinal);
    if (!settings.Checking)
    {
      foreach (var id in minnexItemIds)
      {
        flags[id] = TileFlags.None;
      }

      return flags;
    }

    var rows = TileParts.Has(connection, "item_sensitivity") ? ItemSensitivityRow.Find(connection, minnexItemIds) : null;
    var overrides = TileParts.Has(connection, "sensitive_content_overrides") ? ItemSensitivityRow.Overrides(connection, minnexItemIds) : null;
    foreach (var id in minnexItemIds)
    {
      var state = SensitivityNames.ParseState(ItemSensitivityRow.StateOf(rows?.GetValueOrDefault(id), settings, overrides?.GetValueOrDefault(id)));
      flags[id] = SensitivityVeil.IsBlurred(state, settings.Flagged, broughtBackBySensitiveFilter: true) ? TileFlags.Blurred : TileFlags.None;
    }

    return flags;
  }
}

/// <summary>
/// The pick score of every minnex item by ordinal, held in memory: a layout that shows a few photos for
/// many (a folded chapter) asks for the scores of a whole result at once. One byte per minnex item:
/// 0 without a score, else the score from 0 to 100 plus 1. It follows the library feed.
/// </summary>
internal sealed class LibraryPickColumn
{
  private readonly string databasePath;
  private readonly object gate = new();
  private byte[]? scores;

  public LibraryPickColumn(string databasePath, LibraryFeed feed)
  {
    ArgumentNullException.ThrowIfNull(feed);
    this.databasePath = databasePath;
    feed.ItemsRefreshed += (_, items) => Refresh(items);
    feed.ViewReplaced += _ =>
    {
      lock (gate)
      {
        scores = null;
      }
    };
  }

  /// <summary>The scores of the covers of a result's tiles, in tile order.</summary>
  public byte[] OfTiles(LibraryQueryResult result, CancellationToken cancellationToken)
  {
    ArgumentNullException.ThrowIfNull(result);
    var all = Loaded(cancellationToken);
    var column = new byte[result.TileCount];
    for (var tile = 0; tile < column.Length; tile++)
    {
      var ordinal = result.CoverOf(tile);
      column[tile] = ordinal < all.Length ? all[ordinal] : (byte)0;
    }

    return column;
  }

  private byte[] Loaded(CancellationToken cancellationToken)
  {
    lock (gate)
    {
      if (scores is { } loaded)
      {
        return loaded;
      }

      using var connection = PipelineSqlite.OpenRead(databasePath);
      var built = new byte[MaxOrdinal(connection) + 1];
      if (Exists(connection))
      {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT m.ordinal, p.pick_score FROM pick_scores AS p JOIN minnex_items AS m ON m.id = p.minnex_item_id;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
          cancellationToken.ThrowIfCancellationRequested();
          var ordinal = reader.GetInt32(0);
          if (ordinal < built.Length)
          {
            built[ordinal] = Stored(reader.GetDouble(1));
          }
        }
      }

      scores = built;
      return built;
    }
  }

  private void Refresh(IReadOnlyList<FacetItem> items)
  {
    if (items.Count == 0)
    {
      return;
    }

    lock (gate)
    {
      if (scores is not { } loaded)
      {
        return;
      }

      // A new minnex item lies past the end: the column is read again when it is next asked for.
      if (items.Any(item => item.Ordinal >= loaded.Length))
      {
        scores = null;
        return;
      }

      using var connection = PipelineSqlite.OpenRead(databasePath);
      foreach (var item in items)
      {
        loaded[item.Ordinal] = 0;
      }

      if (!Exists(connection))
      {
        return;
      }

      var ordinalOf = items.ToDictionary(item => item.MinnexItemId, item => item.Ordinal, StringComparer.Ordinal);
      using var command = connection.CreateCommand();
      command.CommandText = "SELECT minnex_item_id, pick_score FROM pick_scores WHERE minnex_item_id IN (SELECT value FROM json_each($ids));";
      command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ordinalOf.Keys));
      using var reader = command.ExecuteReader();
      while (reader.Read())
      {
        loaded[ordinalOf[reader.GetString(0)]] = Stored(reader.GetDouble(1));
      }
    }
  }

  private static byte Stored(double score) => (byte)(Math.Clamp((int)Math.Round(score), 0, 100) + 1);

  private static int MaxOrdinal(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT COALESCE(MAX(ordinal), 0) FROM minnex_items;";
    return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
  }

  private static bool Exists(SqliteConnection connection)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'pick_scores');";
    return command.ExecuteScalar() is long found && found == 1;
  }
}
