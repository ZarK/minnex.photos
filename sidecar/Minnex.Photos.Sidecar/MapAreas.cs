using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>
/// One area of a detailed map around photos: the box of ±<see cref="Reach"/>° around a point of the 0.2° grid, which
/// holds the photos within 0.1° of that point. The numbers are the point in fifths of a degree.
/// </summary>
public readonly record struct MapCell(int Lat5, int Lon5)
{
  public const double Reach = 0.2;

  public double Lat => Lat5 / 5.0;
  public double Lon => Lon5 / 5.0;

  public static MapCell Of(double lat, double lon) => new((int)Math.Round(lat * 5, MidpointRounding.AwayFromZero), (int)Math.Round(lon * 5, MidpointRounding.AwayFromZero));

  public double West => Math.Max(-180, Lon - Reach);
  public double East => Math.Min(180, Lon + Reach);
  public double South => Math.Max(-MapAreas.MaxLatitude, Lat - Reach);
  public double North => Math.Min(MapAreas.MaxLatitude, Lat + Reach);
}

/// <summary>The areas a detailed map is made of, and the tiles each one needs.</summary>
public static class MapAreas
{
  /// <summary>The zooms of a detailed map: from where the world map ends to street level.</summary>
  public const int MinZoom = 9;

  public const int MaxZoom = 15;

  /// <summary>The farthest north and south a map tile reaches.</summary>
  public const double MaxLatitude = 85.05;

  /// <summary>
  /// The tile ids of the areas at every zoom of a detailed map, in id order. At and below the zoom the cities around a
  /// position are read at (<see cref="MapLabels.CityZoom"/>), one tile more on every side, so the 3 × 3 tiles around
  /// any photo of an area are in it.
  /// </summary>
  public static ulong[] TileIds(IEnumerable<MapCell> cells)
  {
    var ids = new HashSet<ulong>();
    foreach (var cell in cells)
    {
      for (var z = MinZoom; z <= MaxZoom; z++)
      {
        var (x0, y0) = PmTilesArchive.TileOf(cell.North, cell.West, z);
        var (x1, y1) = PmTilesArchive.TileOf(cell.South, cell.East, z);
        var pad = z <= MapLabels.CityZoom ? 1 : 0;
        var last = (1 << z) - 1;
        for (var x = Math.Max(0, x0 - pad); x <= Math.Min(last, x1 + pad); x++)
        {
          for (var y = Math.Max(0, y0 - pad); y <= Math.Min(last, y1 + pad); y++)
          {
            ids.Add(PmTilesArchive.TileId(z, x, y));
          }
        }
      }
    }

    var sorted = ids.ToArray();
    Array.Sort(sorted);
    return sorted;
  }

  /// <summary>
  /// The areas of the photos the library shows that have a position of their own: skip-scans distinct
  /// 0.2° cells via <c>idx_item_places_own_cell</c> in O(distinct_cells * log N) and checks active,
  /// non-veiled visibility against a preloaded exclusion set.
  /// </summary>
  public static IReadOnlySet<MapCell> OfPhotos(SqliteConnection connection)
  {
    ArgumentNullException.ThrowIfNull(connection);
    var cells = new HashSet<MapCell>();
    var (flaggedHidden, checkedKeptOut) = PreloadVisibility(connection);

    using var firstCommand = connection.CreateCommand();
    firstCommand.CommandText = """
        SELECT CAST(round(latitude * 5) AS INTEGER), CAST(round(longitude * 5) AS INTEGER), minnex_item_id
        FROM item_places INDEXED BY idx_item_places_own_cell
        WHERE own_position = 1
        ORDER BY CAST(round(latitude * 5) AS INTEGER), CAST(round(longitude * 5) AS INTEGER), minnex_item_id
        LIMIT 1;
        """;

    using var nextLonCommand = connection.CreateCommand();
    nextLonCommand.CommandText = """
        SELECT CAST(round(latitude * 5) AS INTEGER), CAST(round(longitude * 5) AS INTEGER), minnex_item_id
        FROM item_places INDEXED BY idx_item_places_own_cell
        WHERE own_position = 1
          AND CAST(round(latitude * 5) AS INTEGER) = $lat
          AND CAST(round(longitude * 5) AS INTEGER) > $lon
        ORDER BY CAST(round(longitude * 5) AS INTEGER), minnex_item_id
        LIMIT 1;
        """;
    var nextLonLat = nextLonCommand.Parameters.Add("$lat", SqliteType.Integer);
    var nextLonLon = nextLonCommand.Parameters.Add("$lon", SqliteType.Integer);

    using var nextLatCommand = connection.CreateCommand();
    nextLatCommand.CommandText = """
        SELECT CAST(round(latitude * 5) AS INTEGER), CAST(round(longitude * 5) AS INTEGER), minnex_item_id
        FROM item_places INDEXED BY idx_item_places_own_cell
        WHERE own_position = 1
          AND CAST(round(latitude * 5) AS INTEGER) > $lat
        ORDER BY CAST(round(latitude * 5) AS INTEGER), CAST(round(longitude * 5) AS INTEGER), minnex_item_id
        LIMIT 1;
        """;
    var nextLatLat = nextLatCommand.Parameters.Add("$lat", SqliteType.Integer);

    using var sameCellCommand = connection.CreateCommand();
    sameCellCommand.CommandText = """
        SELECT minnex_item_id
        FROM item_places INDEXED BY idx_item_places_own_cell
        WHERE own_position = 1
          AND CAST(round(latitude * 5) AS INTEGER) = $lat
          AND CAST(round(longitude * 5) AS INTEGER) = $lon
          AND minnex_item_id > $afterItem
        ORDER BY minnex_item_id
        LIMIT 64;
        """;
    var sameLat = sameCellCommand.Parameters.Add("$lat", SqliteType.Integer);
    var sameLon = sameCellCommand.Parameters.Add("$lon", SqliteType.Integer);
    var sameAfter = sameCellCommand.Parameters.Add("$afterItem", SqliteType.Text);

    using var shownCommand = connection.CreateCommand();
    shownCommand.CommandText = flaggedHidden
        ? """
          SELECT EXISTS (
              SELECT 1 FROM minnex_items AS m
              WHERE m.id = $id AND m.state = 'active'
                AND (EXISTS (SELECT 1 FROM item_sensitivity AS s WHERE s.minnex_item_id = m.id AND s.assessed = 1)
                     OR EXISTS (SELECT 1 FROM sensitive_content_overrides AS o WHERE o.minnex_item_id = m.id AND o.override_state <> 'sensitive')));
          """
        : "SELECT EXISTS (SELECT 1 FROM minnex_items WHERE id = $id AND state = 'active');";
    var shownId = shownCommand.Parameters.Add("$id", SqliteType.Text);

    bool IsShown(string minnexItemId)
    {
      if (checkedKeptOut.Contains(minnexItemId))
      {
        return false;
      }

      shownId.Value = minnexItemId;
      return Convert.ToInt64(shownCommand.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    static (int Lat5, int Lon5, string MinnexItemId)? ReadCell(SqliteCommand command)
    {
      using var reader = command.ExecuteReader();
      return reader.Read() ? (reader.GetInt32(0), reader.GetInt32(1), reader.GetString(2)) : null;
    }

    var current = ReadCell(firstCommand);
    while (current is { } cell)
    {
      if (IsShown(cell.MinnexItemId))
      {
        cells.Add(new MapCell(cell.Lat5, cell.Lon5));
      }
      else
      {
        // Only inspect further items in this cell when the first item was veiled or inactive.
        sameLat.Value = cell.Lat5;
        sameLon.Value = cell.Lon5;
        var afterItem = cell.MinnexItemId;
        var cellHasShown = false;
        var batch = new List<string>(64);
        while (!cellHasShown)
        {
          sameAfter.Value = afterItem;
          batch.Clear();
          using (var reader = sameCellCommand.ExecuteReader())
          {
            while (reader.Read())
            {
              batch.Add(reader.GetString(0));
            }
          }

          foreach (var candidate in batch)
          {
            if (IsShown(candidate))
            {
              cellHasShown = true;
              break;
            }
          }

          if (cellHasShown || batch.Count < 64)
          {
            break;
          }

          afterItem = batch[^1];
        }

        if (cellHasShown)
        {
          cells.Add(new MapCell(cell.Lat5, cell.Lon5));
        }
      }

      nextLonLat.Value = cell.Lat5;
      nextLonLon.Value = cell.Lon5;
      current = ReadCell(nextLonCommand);
      if (current is null)
      {
        nextLatLat.Value = cell.Lat5;
        current = ReadCell(nextLatCommand);
      }
    }

    return cells;
  }

  private static (bool FlaggedHidden, HashSet<string> CheckedKeptOut) PreloadVisibility(SqliteConnection connection)
  {
    bool flaggedHidden;
    using (var flagCommand = connection.CreateCommand())
    {
      flagCommand.CommandText = $"SELECT {ShownItems.FlaggedHidden};";
      flaggedHidden = Convert.ToInt64(flagCommand.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    var checkedKeptOut = new HashSet<string>(StringComparer.Ordinal);
    using (var keptCommand = connection.CreateCommand())
    {
      keptCommand.CommandText = ShownItems.CheckedKeptOutSet + ";";
      using var reader = keptCommand.ExecuteReader();
      while (reader.Read())
      {
        checkedKeptOut.Add(reader.GetString(0));
      }
    }

    return (flaggedHidden, checkedKeptOut);
  }

  /// <summary>
  /// Whether one of the archives draws the area at street level: it has the tile at the label zoom
  /// (<see cref="MapLabels.LabelZoom"/>) where the area's point is.
  /// </summary>
  public static bool Covered(MapCell cell, IReadOnlyList<PmTilesArchive> detailed)
  {
    var (x, y) = PmTilesArchive.TileOf(cell.Lat, cell.Lon, MapLabels.LabelZoom);
    return detailed.Any(archive => archive.HasTile(MapLabels.LabelZoom, x, y));
  }
}
