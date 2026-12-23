using Minnex.Photos.Sidecar;

/// <summary>The grid index of a result large enough to fill its columns in parallel ranges.</summary>
internal static class LibraryGridIndexTests
{
  public static void Run()
  {
    FillsEveryColumnOfALargeResult();
    StackTilesCarryCoverColorAcrossLevelsAndCoverChanges();
  }

  /// <summary>
  /// 300,000 minnex items fill in more than one range of tiles; every member and tile value must be
  /// the one of its own row and capture key, across the range boundaries.
  /// </summary>
  private static void FillsEveryColumnOfALargeResult()
  {
    const int count = 300_000;
    var random = new Random(20260929);
    var batch = new FacetIndexBatch();
    batch.DefineDimension(DateFacet.Definition);
    var rowBatch = new LibraryRowBatch();
    var keys = new long[count + 1];
    var roughs = new string?[count + 1];
    var dayIds = new Dictionary<int, string>();
    var firstDay = new DateOnly(2006, 1, 1).DayNumber;
    var stackId = 0;
    for (var ordinal = 1; ordinal <= count; ordinal++)
    {
      batch.AddItem(ordinal);
      var kind = ordinal % 50;
      var date = DateOnly.FromDayNumber(firstDay + random.Next(7_000));
      string leaf;
      byte precision;
      if (ordinal % 100 is 11 or 12)
      {
        // The next frames of a stack: the same day, a second later.
        date = DateOnly.FromDayNumber(CaptureSortKey.DayNumberOf(keys[ordinal - 1]));
        keys[ordinal] = keys[ordinal - 1] + 1_000;
        leaf = DayId(date);
        precision = CapturePrecisionCodes.Datetime;
        batch.SetStack(ordinal, stackId, ordinal % 100 == 11 ? 90 : 10);
      }
      else if (kind == 0)
      {
        leaf = DateFacet.AddNoDate(batch);
        keys[ordinal] = CaptureSortKey.Undated;
        precision = CapturePrecisionCodes.Unknown;
      }
      else if (kind == 1)
      {
        leaf = DateFacet.AddMonthNotKnown(batch, date.Year);
        keys[ordinal] = CaptureSortKey.From(new DateOnly(date.Year, 7, 1), new TimeOnly(12, 0));
        precision = CapturePrecisionCodes.Year;
        roughs[ordinal] = $"year:{date.Year}";
      }
      else if (kind == 2)
      {
        leaf = DayId(date);
        keys[ordinal] = CaptureSortKey.From(date, null);
        precision = CapturePrecisionCodes.Date;
      }
      else
      {
        leaf = DayId(date);
        keys[ordinal] = CaptureSortKey.From(date, new TimeOnly(random.NextInt64(TimeSpan.TicksPerDay - TimeSpan.TicksPerMinute)));
        precision = CapturePrecisionCodes.Datetime;
        if (ordinal % 100 == 10)
        {
          stackId++;
          batch.SetStack(ordinal, stackId, 50);
        }
      }

      batch.SetLeaves(ordinal, DateFacet.DimensionKey, new[] { leaf });
      batch.SetCaptureOrder(ordinal, keys[ordinal], (ulong)ordinal);
      ref var row = ref rowBatch.Row(ordinal);
      row.Precision = precision;
      row.RoughLabel = roughs[ordinal];
      row.Aspect = (ushort)(500 + ordinal % 1_500);
      row.Copies = (ushort)(1 + ordinal % 3);
      row.Color = LibraryRow.ColorOf(ordinal * 7_919);
      row.SourceFolderId = ordinal % 7 == 0 ? "folder-b" : "folder-a";
      row.Flags = ordinal % 11 == 0 ? TileFlags.Video : TileFlags.None;
    }

    var index = new FacetIndex();
    index.Apply(batch);
    var rows = new LibraryListRows();
    rows.Apply(rowBatch);
    var view = new LibraryView(index, rows);
    var result = new LibraryQueryEngine(index).Query(new LibraryQuery());
    Require(result.Members.Length == count && result.TileCount < count, "Every minnex item is a member and the stacks fold into tiles.");

    // The rows number folder-a 1 and folder-b 2; folder-b is not connected.
    var grid = LibraryGridIndex.Build(view, result, new GridIndexContext("date", new[] { true, true, false }, null, new HashSet<string> { "time", "precision", "section" }));
    var columns = grid.Columns.ToDictionary(column => column.Name, LibraryGridIndex.Values);
    var videos = Enumerable.Range(1, count).Count(ordinal => ordinal % 11 == 0);
    Require(grid.Header["videoCount"]!.GetValue<int>() == videos && grid.Header["photoCount"]!.GetValue<int>() == count - videos, "The counts line counts photos and videos.");
    var roughKeys = grid.Header["roughLabels"]!.AsArray().Select(label => label!["key"]!.GetValue<string>()).ToArray();
    var dayZero = LibraryGridIndex.DayZero.DayNumber;
    for (var position = 0; position < count; position++)
    {
      var ordinal = result.Members[position];
      Require(columns["members"][position] == ordinal, $"Member {position} is the result's ordinal.");
      var key = keys[ordinal];
      var dated = key != CaptureSortKey.Undated;
      var timed = dated && !CaptureSortKey.IsDateOnly(key) && roughs[ordinal] is null;
      Require(columns["date"][position] == (dated ? CaptureSortKey.DayNumberOf(key) - dayZero : -1), $"Member {position} has its day.");
      Require(columns["time"][position] == (timed ? key % (CaptureSortKey.DateOnlyMillisecond + 1L) / 1000 : -1), $"Member {position} has its time of day.");
      Require(columns["precision"][position] == rows.PrecisionOf(ordinal), $"Member {position} has its precision.");
      var label = (int)columns["roughLabel"][position];
      Require(label == 0 ? roughs[ordinal] is null : roughKeys[label - 1] == roughs[ordinal], $"Member {position} has its rough label.");
    }

    for (var tile = 0; tile < result.TileCount; tile++)
    {
      var cover = result.CoverOf(tile);
      Require(columns["tileSize"][tile] == result.TileSize(tile) && columns["cover"][tile] == result.TileCovers[tile], $"Tile {tile} has its run and cover.");
      var flags = (uint)rows.FlagsOf(cover) | (cover % 7 == 0 ? (uint)TileFlags.NotConnected : 0u);
      Require(columns["flags"][tile] == flags, $"Tile {tile} has its cover's flags.");
      Require(columns["aspect"][tile] == rows.AspectOf(cover) && columns["copies"][tile] == rows.CopiesOf(cover) && columns["color"][tile] == rows.ColorOf(cover), $"Tile {tile} has its cover's shape, copies and colour.");
    }

    var months = grid.Header["sections"]!["months"]!.AsArray();
    for (var section = 0; section < months.Count; section++)
    {
      var month = months[section]!;
      var firstTile = month["firstTile"]!.GetValue<int>();
      var tiles = month["tileCount"]!.GetValue<int>();
      Require(Enumerable.Range(firstTile, tiles).All(tile => columns["section"][tile] == section), $"The tiles of month {month["key"]} name their section.");
    }

    // Without asking, the grid leaves out what the app does not read; the day sections may come as columns.
    var plain = LibraryGridIndex.Build(view, result, new GridIndexContext("date", new[] { true, true, false }, null));
    Require(plain.Columns.All(column => column.Name is not ("time" or "precision" or "section")), "The default grid index has no time, precision or section column.");
    Require(plain.Columns.Sum(column => column.Bytes.Length) < grid.Columns.Sum(column => column.Bytes.Length), "Leaving them out makes the columns smaller.");
    var compact = LibraryGridIndex.Build(view, result, new GridIndexContext("date", new[] { true, true, false }, null, new HashSet<string> { "daySections" }));
    var days = grid.Header["sections"]!["days"]!.AsArray();
    var dayColumns = compact.Columns.ToDictionary(column => column.Name, LibraryGridIndex.Values);
    Require(compact.Header["sections"]!["days"] is null && dayColumns["dayKey"].Length == days.Count, "Day sections asked for as columns leave the header.");
    for (var day = 0; day < days.Count; day++)
    {
      var key = days[day]!["key"]!.GetValue<string>();
      var expected = key == "none" ? LibraryGridIndex.NoDayKey : DateOnly.ParseExact(key, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture).DayNumber - dayZero;
      Require(dayColumns["dayKey"][day] == expected && dayColumns["dayFirstTile"][day] == days[day]!["firstTile"]!.GetValue<int>()
          && dayColumns["dayTileCount"][day] == days[day]!["tileCount"]!.GetValue<int>() && dayColumns["dayItemCount"][day] == days[day]!["itemCount"]!.GetValue<int>(), $"Day section {key} reads the same as a column.");
    }

    // The tag names the grid, not its version or counts.
    var again = LibraryGridIndex.Build(view, new LibraryQueryEngine(index).Query(new LibraryQuery(), new[] { new FacetCountRequest("date") }), new GridIndexContext("date", new[] { true, true, false }, null));
    Require(plain.Tag() == again.Tag() && plain.Tag().Length == 32, "The same grid has the same tag, whatever counts come with it.");
    Require(LibraryGridIndex.ReadBinary(plain.ToBinary()).Header["tag"]!.GetValue<string>() == plain.Tag(), "The binary header carries the tag.");
    Require(plain.Tag() != grid.Tag(), "Another set of columns has another tag.");

    string DayId(DateOnly date)
    {
      if (!dayIds.TryGetValue(date.DayNumber, out var id))
      {
        id = DateFacet.AddDay(batch, date);
        dayIds[date.DayNumber] = id;
      }

      return id;
    }
  }

  /// <summary>
  /// Stack tiles carry their active cover item's precomputed tile color across all stack levels and cover changes,
  /// while unstacked Photos tiles carry each item's own color and items without a color emit 0 (neutral fallback).
  /// </summary>
  private static void StackTilesCarryCoverColorAcrossLevelsAndCoverChanges()
  {
    var batch = new FacetIndexBatch();
    batch.DefineDimension(DateFacet.Definition);
    var day = DateFacet.AddDay(batch, new DateOnly(2024, 6, 15));
    var baseKey = CaptureSortKey.From(new DateOnly(2024, 6, 15), new TimeOnly(14, 0, 0));

    var rowBatch = new LibraryRowBatch();
    var colors = new[] { 0, 0x112233, 0x445566, 0x778899, 0 };
    for (var ordinal = 1; ordinal <= 4; ordinal++)
    {
      batch.AddItem(ordinal);
      batch.SetLeaves(ordinal, DateFacet.DimensionKey, new[] { day });
      batch.SetCaptureOrder(ordinal, baseKey + ordinal * 1_000L, (ulong)ordinal);
      ref var row = ref rowBatch.Row(ordinal);
      row.Precision = CapturePrecisionCodes.Datetime;
      row.Aspect = 1000;
      row.Copies = 1;
      row.Color = ordinal == 4 ? 0u : LibraryRow.ColorOf(colors[ordinal]);
    }

    // Items 1..3 form one stack across Bursts, Moments, LookAlikes, and Scenes; item 2 is the initial cover.
    batch.SetStack(1, 10, 20f);
    batch.SetStack(2, 10, 95f);
    batch.SetStack(3, 10, 50f);
    batch.SetStackLevels(1, new StackLevelCells(10, 20f, 10, 20f, 10, 20f));
    batch.SetStackLevels(2, new StackLevelCells(10, 95f, 10, 95f, 10, 95f));
    batch.SetStackLevels(3, new StackLevelCells(10, 50f, 10, 50f, 10, 50f));

    var index = new FacetIndex();
    index.Apply(batch);
    var rows = new LibraryListRows();
    rows.Apply(rowBatch);
    var view = new LibraryView(index, rows);
    var engine = new LibraryQueryEngine(index);

    foreach (var level in new[] { StackLevel.Bursts, StackLevel.Moments, StackLevel.LookAlikes, StackLevel.Scenes })
    {
      var result = engine.Query(new LibraryQuery { Stacks = level });
      var grid = LibraryGridIndex.Build(view, result, new GridIndexContext("date", new[] { true, true }, null));
      var tileColors = LibraryGridIndex.Values(grid.Columns.Single(column => column.Name == "color"));
      var tileSizes = LibraryGridIndex.Values(grid.Columns.Single(column => column.Name == "tileSize"));
      Require(result.TileCount == 2, $"{level}: 3 stacked items + 1 single item fold into 2 tiles.");
      var stackTile = tileSizes[0] == 3 ? 0 : 1;
      var singleTile = 1 - stackTile;
      Require(tileColors[stackTile] == LibraryRow.ColorOf(0x445566), $"{level}: stack tile carries cover item 2's color, not another member's.");
      Require(tileColors[singleTile] == 0, $"{level}: item without a precomputed color emits 0 for neutral fallback.");
    }

    // Manual/updated cover selection shifts the cover to item 3 -> stack tile color updates immediately.
    var coverUpdate = new FacetIndexBatch();
    coverUpdate.SetStack(3, 10, 200f);
    coverUpdate.SetStackLevels(3, new StackLevelCells(10, 200f, 10, 200f, 10, 200f));
    index.Apply(coverUpdate);
    var afterCoverChange = engine.Query(new LibraryQuery { Stacks = StackLevel.Moments });
    var updatedGrid = LibraryGridIndex.Build(view, afterCoverChange, new GridIndexContext("date", new[] { true, true }, null));
    var updatedColors = LibraryGridIndex.Values(updatedGrid.Columns.Single(column => column.Name == "color"));
    var updatedSizes = LibraryGridIndex.Values(updatedGrid.Columns.Single(column => column.Name == "tileSize"));
    var updatedStackTile = updatedSizes[0] == 3 ? 0 : 1;
    Require(updatedColors[updatedStackTile] == LibraryRow.ColorOf(0x778899), "Changing the stack cover updates the stack tile's first-frame color.");

    // Unstacked Photos view gives every item its own tile and its own precomputed color.
    var unstacked = engine.Query(new LibraryQuery { Stacks = StackLevel.Photos });
    var unstackedGrid = LibraryGridIndex.Build(view, unstacked, new GridIndexContext("date", new[] { true, true }, null));
    var unstackedColors = LibraryGridIndex.Values(unstackedGrid.Columns.Single(column => column.Name == "color"));
    Require(unstacked.TileCount == 4, "Photos level renders each item as its own tile.");
    for (var tile = 0; tile < unstacked.TileCount; tile++)
    {
      var ordinal = unstacked.CoverOf(tile);
      var expectedColor = ordinal == 4 ? 0L : (long)LibraryRow.ColorOf(colors[ordinal]);
      Require(unstackedColors[tile] == expectedColor, $"Unstacked tile {tile} (ordinal {ordinal}) carries its own color.");
    }
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
