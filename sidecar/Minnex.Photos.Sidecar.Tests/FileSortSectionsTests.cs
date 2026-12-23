using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Minnex.Photos.Sidecar;

/// <summary>
/// Calibrated chapter sections for all 11 flat file/item attribute sorts: bidirectional section
/// partitioning, tier boundaries, camera label deduplication and coalescing, DateAdded day vs month
/// switching, FileName InvariantCulture monotonicity, FolderPath pre-fusion fallback and EXPLAIN
/// QUERY PLAN index proof, LibraryGridIndex serialization, and 1.75M-tile performance regression.
/// </summary>
internal static class FileSortSectionsTests
{
  public static async Task RunAsync()
  {
    AllElevenSortsPartitionBidirectionallyWithExactLabels();
    CameraFormatsAndCoalescesAdjacentLabels();
    DateAddedSwitchesBetweenDaysAndMonths();
    FileNameHandlesYearsAccentsAndSymbolsMonotonically();
    await FolderPathFallsBackToShownFolderKeyAndUsesPkSeeksAsync();
    await GridIndexEmitsGroupSectionsAndHandlesEmptyResultAsync();
    BuildOver1750000TilesCompletesWellUnderBudget();
    Console.WriteLine("File sort sections tests passed.");
  }

  private static void AllElevenSortsPartitionBidirectionallyWithExactLabels()
  {
    var baseTicks = new DateTime(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc).Ticks;
    var items = new FileSortValues[]
    {
      // 0..12: all 13 FileSize tiers, 9 PixelSize tiers, 6 VideoLength tiers, 7 AspectRatio tiers, 6 FileCopies tiers, etc.
      new(10_000, 100_000, "GIF", 1_500, "Apple", "iPhone 14 Pro", new DateTime(2022, 1, 5, 0, 0, 0, DateTimeKind.Utc).Ticks, 1, "", "01_a.jpg", baseTicks - TimeSpan.FromDays(100).Ticks, 350_000),
      new(60_000, 500_000, "JPEG", 5_000, "Canon", "Canon EOS R", new DateTime(2022, 1, 20, 0, 0, 0, DateTimeKind.Utc).Ticks, 2, "2019", "100_0001.jpg", baseTicks - TimeSpan.FromDays(80).Ticks, 500_000),
      new(150_000, 1_500_000, "JPEG", 30_000, "Canon", "EOS R", new DateTime(2023, 5, 1, 0, 0, 0, DateTimeKind.Utc).Ticks, 3, "2019/Rome", "1999_summer.jpg", baseTicks - TimeSpan.FromDays(40).Ticks, 750_000),
      new(300_000, 3_000_000, "HEIC", 120_000, "Sony", null, new DateTime(2024, 12, 10, 0, 0, 0, DateTimeKind.Utc).Ticks, 4, "2019 Trip", "2024_trip.jpg", baseTicks - TimeSpan.FromDays(10).Ticks, 1_000_000),
      new(750_000, 6_000_000, "PNG", 600_000, null, "iPhone X", new DateTime(2025, 12, 25, 0, 0, 0, DateTimeKind.Utc).Ticks, 7, "2020", "apple.jpg", baseTicks, 1_333_333),
      new(1_500_000, 12_000_000, "MP4", 1_800_000, "Nikon", "Z8", new DateTime(2026, 3, 2, 0, 0, 0, DateTimeKind.Utc).Ticks, 12, "2020/Clips", "IMG_001.jpg", baseTicks - TimeSpan.FromDays(2).Ticks, 1_777_778),
      new(3_000_000, 24_000_000, "MOV", null, "Nikon", "Z8", new DateTime(2026, 3, 18, 0, 0, 0, DateTimeKind.Utc).Ticks, 1, "2020/Clips", "VID_002.mov", baseTicks - TimeSpan.FromDays(1).Ticks, 2_600_000),
      new(7_000_000, 45_000_000, "RAW", null, null, null, null, null, null, null, null, null),
      new(15_000_000, 80_000_000, "WEBP", null, "Fujifilm", "X100V", new DateTime(2026, 3, 29, 0, 0, 0, DateTimeKind.Utc).Ticks, 2, "2021", "_note.jpg", baseTicks - TimeSpan.FromDays(75).Ticks, 1_500_000),
      new(50_000_000, null, null, null, "Apple", "iPhone 14 Pro", new DateTime(2024, 12, 1, 0, 0, 0, DateTimeKind.Utc).Ticks, 5, "2021", "zebra.jpg", baseTicks - TimeSpan.FromDays(200).Ticks, 900_000),
      new(200_000_000, 12_000_000, "JPEG", null, "Canon", "EOS R5", new DateTime(2024, 12, 15, 0, 0, 0, DateTimeKind.Utc).Ticks, 10, "2022", "20_photo.jpg", baseTicks - TimeSpan.FromDays(120).Ticks, 1_200_000),
      new(750_000_000, 200_000, "PNG", 0, "Canon", "EOS R5", new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks, 1, "2022", "21_photo.jpg", baseTicks - TimeSpan.FromDays(90).Ticks, 450_000),
      new(2_000_000_000, 60_000_000, "MOV", 3_000, "Sony", "A7 IV", new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc).Ticks, 1, "", "2025_new.jpg", baseTicks - TimeSpan.FromDays(30).Ticks, 2_200_000),
      new(null, null, null, null, null, null, null, 0, null, null, null, null),
      new(0, 1_000_000, "GIF", 15_000, "Apple", "iPhone 14 Pro", new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc).Ticks, 3, "2019", "1a_after.jpg", baseTicks - TimeSpan.FromDays(5).Ticks, 620_000),
    };

    var bitmap = new OrdinalBitmap();
    var idOrders = new ulong[items.Length];
    var loaded = new (int Ordinal, FileSortValues Values)[items.Length];
    for (var i = 0; i < items.Length; i++)
    {
      bitmap.Add(i);
      idOrders[i] = (ulong)(i + 1);
      loaded[i] = (i, items[i]);
    }

    var wordCount = DenseOrdinalSet.WordCountFor(items.Length);

    foreach (var sort in Enum.GetValues<FileSort>())
    {
      var column = new FileSortColumn(sort, items.Length);
      column.Load(loaded, bitmap);

      foreach (var direction in new[] { SortDirection.Descending, SortDirection.Ascending })
      {
        var reversed = FileSorts.IsReversed(sort, direction);
        var order = column.EnsureOrder(bitmap, idOrders, wordCount, items.Length, reversed);

        // Build tiles with a mix of single-item tiles and 2-item stacked tiles (lead is tile's first ordinal),
        // keeping the final missing item as its own tile so the missing-tail assertion sees its lead.
        var starts = new List<int> { 0 };
        var pos = 0;
        while (pos < order.Order.Length)
        {
          var step = pos + 2 < order.Order.Length && (starts.Count % 4 == 0) ? 2 : 1;
          pos += step;
          starts.Add(pos);
        }

        var tiles = new LibraryTiles(order.Order, starts.ToArray(), starts.Count - 1);
        var sections = FileSortSections.Build(sort, direction, column, tiles);
        VerifyPartition(sections, tiles.Count, order.Order.Length, $"{sort}/{direction}");

        // Verify expected key/label shapes for specific sorts.
        if (sort == FileSort.FileSize && direction == SortDirection.Descending)
        {
          Require(sections[0].Key == "size:1g" && sections[0].Label == "1 GB and up", $"Expected 1 GB and up first, got {sections[0]}.");
          Require(sections[^1].Key == "none" && sections[^1].Label == "Unknown size", $"Expected Unknown size last, got {sections[^1]}.");
        }
        else if (sort == FileSort.VideoLength)
        {
          Require(sections[^1].Key == "none" && sections[^1].Label == "Photos", $"Expected Photos tail in VideoLength/{direction}, got {sections[^1]}.");
        }
        else if (sort == FileSort.FolderPath)
        {
          Require(sections.Any(s => s.Key == "folder:/" && s.Label == "Top folder"), $"Expected Top folder section in FolderPath/{direction}.");
          Require(sections[^1].Key == "none" && sections[^1].Label == "No folder", $"Expected No folder tail in FolderPath/{direction}, got {sections[^1]}.");
        }
        else if (sort == FileSort.FileDate)
        {
          Require(sections.Any(s => s.Key == "2026-12" && s.Label == "December 2026"), $"Expected December 2026 in FileDate/{direction}.");
          Require(sections[^1].Key == "none" && sections[^1].Label == "Unknown file date", $"Expected Unknown file date tail in FileDate/{direction}.");
        }
        else if (sort == FileSort.PixelSize)
        {
          Require(sections[^1].Key == "none" && sections[^1].Label == "Unknown resolution", $"Expected Unknown resolution tail in PixelSize/{direction}.");
        }
        else if (sort == FileSort.AspectRatio)
        {
          Require(sections[^1].Key == "none" && sections[^1].Label == "Unknown ratio", $"Expected Unknown ratio tail in AspectRatio/{direction}.");
        }
        else if (sort == FileSort.FileCopies)
        {
          Require(sections[^1].Key == "none" && sections[^1].Label == "Unknown copies", $"Expected Unknown copies tail in FileCopies/{direction}.");
        }
        else if (sort == FileSort.FileType)
        {
          Require(sections[^1].Key == "none" && sections[^1].Label == "Unknown format", $"Expected Unknown format tail in FileType/{direction}.");
        }
      }
    }
  }

  private static void CameraFormatsAndCoalescesAdjacentLabels()
  {
    Require(FileSortSections.FormatCameraLabel("Canon", "Canon EOS R") == "Canon EOS R", "Should deduplicate leading make.");
    Require(FileSortSections.FormatCameraLabel("Apple", "iPhone 14 Pro") == "Apple iPhone 14 Pro", "Should join distinct make and model.");
    Require(FileSortSections.FormatCameraLabel("", "iPhone X") == "iPhone X", "Should return model when make is empty.");
    Require(FileSortSections.FormatCameraLabel("Sony", "") == "Sony", "Should return make when model is empty.");
    Require(FileSortSections.FormatCameraLabel("  ", null) == "Unknown camera", "Should fall back when both are blank.");

    var values = new (int, FileSortValues)[]
    {
      (0, default(FileSortValues) with { CameraMake = "Canon", CameraModel = "Canon EOS R" }),
      (1, default(FileSortValues) with { CameraMake = "Canon", CameraModel = "EOS R" }),
      (2, default(FileSortValues) with { CameraMake = "Apple", CameraModel = "iPhone 14 Pro" }),
      (3, default(FileSortValues) with { CameraMake = null, CameraModel = null }),
    };
    var (column, tiles) = BuildUnfoldedColumn(FileSort.Camera, SortDirection.Ascending, values);
    var sections = FileSortSections.Build(FileSort.Camera, SortDirection.Ascending, column, tiles);
    VerifyPartition(sections, 4, 4, "Camera coalescing");
    Require(sections.Count == 3, $"Adjacent ('Canon','Canon EOS R') and ('Canon','EOS R') must coalesce into 1 section; got {sections.Count}: {string.Join(", ", sections)}.");
    Require(sections[0].Label == "Apple iPhone 14 Pro" && sections[0].TileCount == 1, $"Expected Apple iPhone 14 Pro first, got {sections[0]}.");
    Require(sections[1].Label == "Canon EOS R" && sections[1].TileCount == 2 && sections[1].ItemCount == 2, $"Expected coalesced Canon EOS R with 2 tiles, got {sections[1]}.");
    Require(sections[2].Key == "none" && sections[2].Label == "Unknown camera" && sections[2].TileCount == 1, $"Expected Unknown camera tail, got {sections[2]}.");
  }

  private static void DateAddedSwitchesBetweenDaysAndMonths()
  {
    var d0 = new DateTime(2026, 12, 20, 15, 0, 0, DateTimeKind.Utc).Ticks;
    var d1 = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc).Ticks;
    var d2 = new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc).Ticks; // 25 days span (<= 60d)

    var shortSpan = new (int, FileSortValues)[]
    {
      (0, default(FileSortValues) with { DateAdded = d0 }),
      (1, default(FileSortValues) with { DateAdded = d1 }),
      (2, default(FileSortValues) with { DateAdded = d2 }),
      (3, default(FileSortValues) with { DateAdded = null }),
    };
    var (shortCol, shortTiles) = BuildUnfoldedColumn(FileSort.DateAdded, SortDirection.Descending, shortSpan);
    var daySections = FileSortSections.Build(FileSort.DateAdded, SortDirection.Descending, shortCol, shortTiles);
    VerifyPartition(daySections, 4, 4, "DateAdded <= 60d");
    Require(daySections.Count == 3, $"Expected 3 sections (2 days + tail), got {daySections.Count}.");
    Require(daySections[0].Key == "day:2026-12-20" && daySections[0].Label == "20 December 2026" && daySections[0].TileCount == 2,
        $"Expected day:2026-12-20 with 2 tiles, got {daySections[0]}.");
    Require(daySections[1].Key == "day:2026-11-25" && daySections[1].Label == "25 November 2026" && daySections[1].TileCount == 1,
        $"Expected day:2026-11-25 with 1 tile, got {daySections[1]}.");
    Require(daySections[2].Key == "none" && daySections[2].Label == "Unknown date added", $"Expected Unknown date added tail, got {daySections[2]}.");

    // > 60d span switches to YYYY-MM month sections.
    var dOld = new DateTime(2026, 8, 10, 12, 0, 0, DateTimeKind.Utc).Ticks; // > 60d span
    var longSpan = new (int, FileSortValues)[]
    {
      (0, default(FileSortValues) with { DateAdded = d0 }),
      (1, default(FileSortValues) with { DateAdded = d1 }),
      (2, default(FileSortValues) with { DateAdded = dOld }),
      (3, default(FileSortValues) with { DateAdded = null }),
    };
    var (longCol, longTiles) = BuildUnfoldedColumn(FileSort.DateAdded, SortDirection.Descending, longSpan);
    var monthSections = FileSortSections.Build(FileSort.DateAdded, SortDirection.Descending, longCol, longTiles);
    VerifyPartition(monthSections, 4, 4, "DateAdded > 60d");
    Require(monthSections.Count == 3, $"Expected 3 sections (2 months + tail), got {monthSections.Count}.");
    Require(monthSections[0].Key == "2026-12" && monthSections[0].Label == "December 2026" && monthSections[0].TileCount == 2,
        $"Expected 2026-12 with 2 tiles, got {monthSections[0]}.");
    Require(monthSections[1].Key == "2026-08" && monthSections[1].Label == "August 2026" && monthSections[1].TileCount == 1,
        $"Expected 2026-08 with 1 tile, got {monthSections[1]}.");
    Require(monthSections[2].Key == "none" && monthSections[2].Label == "Unknown date added", $"Expected Unknown date added tail, got {monthSections[2]}.");
  }

  private static void FileNameHandlesYearsAccentsAndSymbolsMonotonically()
  {
    var names = new string?[]
    {
      "_leading.jpg",
      "-dash.jpg",
      "001.jpg",
      "100_0001.jpg",
      "1998_old.jpg",
      "1999_a.jpg",
      "1999_z.jpg",
      "1a_post_year.jpg",
      "20_before_year.jpg",
      "2024_a.jpg",
      "2024_b.jpg",
      "2025_c.jpg",
      "21_after_year.jpg",
      "apple.jpg",
      "Ápple.jpg",
      "Åland.jpg",
      "Ægir.jpg",
      "banana.jpg",
      "Oslo.jpg",
      "Øslo.jpg",
      "zebra.jpg",
      "Žebra.jpg",
      "Яблоко.jpg",
      null,
    };
    var values = names.Select((name, idx) => (idx, default(FileSortValues) with { FileName = name })).ToArray();

    foreach (var dir in new[] { SortDirection.Ascending, SortDirection.Descending })
    {
      var (column, tiles) = BuildUnfoldedColumn(FileSort.FileName, dir, values);
      var sections = FileSortSections.Build(FileSort.FileName, dir, column, tiles);
      VerifyPartition(sections, names.Length, names.Length, $"FileName/{dir}");

      // Every tile inside every section must match that section's label (no skipped year bands or merged letters).
      foreach (var section in sections)
      {
        for (var t = section.FirstTile; t < section.FirstTile + section.TileCount; t++)
        {
          var name = column.TextAt(tiles.Members[tiles.Starts[t]]);
          var expectedLabel = name is null ? "Unnamed" : FileSortSections.ClassifyFileName(name).Label;
          Require(section.Label == expectedLabel,
              $"FileName/{dir} tile {t} ('{name}') placed in section '{section.Label}' instead of '{expectedLabel}'.");
        }
      }

      Require(sections.Any(s => s.Label == "1999" && s.TileCount == 2), $"FileName/{dir} must isolate year 1999 with 2 tiles.");
      Require(sections.Any(s => s.Label == "2024" && s.TileCount == 2), $"FileName/{dir} must isolate year 2024 with 2 tiles.");
      Require(sections.Any(s => s.Label == "A" && s.TileCount == 4), $"FileName/{dir} must keep apple/Ápple/Åland/Ægir together in A.");
      Require(sections.Any(s => s.Label == "O" && s.TileCount == 2), $"FileName/{dir} must keep Oslo/Øslo together in O.");
      Require(sections.Any(s => s.Label == "Z" && s.TileCount == 2), $"FileName/{dir} must keep zebra/Žebra together in Z.");
      Require(sections[^1].Key == "none" && sections[^1].Label == "Unnamed", $"FileName/{dir} must keep Unnamed last.");
    }
  }

  private static async Task FolderPathFallsBackToShownFolderKeyAndUsesPkSeeksAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var preFusion = library.AddItem("pf1", "2024/PreFusion/img.jpg", "2024-05-01T10:00:00");
    var fused = library.AddItem("pf2", "2024/Fused/img.jpg", "2024-05-02T10:00:00");
    library.Execute("""
        UPDATE minnex_items SET folder = NULL WHERE id = $pf1;
        UPDATE minnex_items SET folder = '2024/Fused' WHERE id = $pf2;
        """, ("$pf1", preFusion.Id), ("$pf2", fused.Id));

    // 1. EXPLAIN QUERY PLAN verification for FileSorts.ReadAll(..., FileSort.FolderPath, ...).
    var eqpLines = new List<string>();
    using (var connection = PipelineSqlite.OpenRead(library.DatabasePath))
    {
      using var cmd = connection.CreateCommand();
      cmd.CommandText = $"""
          EXPLAIN QUERY PLAN
          SELECT m.ordinal, {FileSorts.Select(FileSort.FolderPath)}
          FROM minnex_items AS m
          LEFT JOIN file_copy_revisions AS shown_revision ON shown_revision.id = m.shown_revision_id
          LEFT JOIN file_copies AS shown ON shown.id = COALESCE(shown_revision.file_copy_id, m.canonical_file_copy_id)
          WHERE m.state = 'active'
          ORDER BY m.ordinal;
          """;
      using var reader = cmd.ExecuteReader();
      while (reader.Read())
      {
        eqpLines.Add(reader.GetString(3));
      }

      var expectedPreFusionFolder = (string)library.Scalar("SELECT folder_key FROM file_copies WHERE minnex_item_id = $id;", ("$id", preFusion.Id))!;
      var read = FileSorts.ReadAll(connection, FileSort.FolderPath, CancellationToken.None);
      var byOrd = read.ToDictionary(r => r.Ordinal, r => r.Values.FolderPath);
      Require(byOrd[preFusion.Ordinal] == expectedPreFusionFolder,
          $"FileSorts.ReadAll must fall back to shown.folder_key ('{expectedPreFusionFolder}') when minnex_items.folder is NULL; got '{byOrd[preFusion.Ordinal]}'.");
      Require(byOrd[fused.Ordinal] == "2024/Fused",
          $"FileSorts.ReadAll must keep minnex_items.folder when set; got '{byOrd[fused.Ordinal]}'.");
    }

    var eqpText = string.Join(" | ", eqpLines);
    Console.WriteLine($"  FolderPath ReadAll EQP: {eqpText}");
    Require(eqpLines.Any(line => line.Contains("SEARCH shown_revision USING", StringComparison.Ordinal)),
        $"Expected PK index seek on shown_revision in FolderPath ReadAll EQP: {eqpText}");
    Require(eqpLines.Any(line => line.Contains("SEARCH shown USING", StringComparison.Ordinal)),
        $"Expected PK index seek on shown in FolderPath ReadAll EQP: {eqpText}");
    Require(!eqpLines.Any(line => line.Contains("SCAN shown", StringComparison.Ordinal)),
        $"FolderPath ReadAll must never SCAN joined tables: {eqpText}");
    Require(!eqpLines.Any(line => line.Contains("TEMP B-TREE", StringComparison.Ordinal)),
        $"FolderPath ReadAll must not build a TEMP B-TREE: {eqpText}");

    // 2. Live LibraryQueries verifies the pre-fusion item appears in its folder chapter, not 'No folder'.
    var feed = await library.StartFeedAsync();
    var queries = new LibraryQueries(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null));
    using var doc = JsonDocument.Parse("""{"sort":"folderPath","stacks":"photos"}""");
    var grid = await queries.QueryAsync(LibraryQueryRequest.Parse(doc.RootElement), CancellationToken.None);
    Require(grid.Header["sectionLevel"]!.GetValue<string>() == "groups", "folderPath must emit sectionLevel groups.");
    var groups = grid.Header["sections"]!["groups"]!.AsArray();
    Require(groups.Count == 2, $"Expected 2 folder sections, got {groups.ToJsonString()}.");
    var expectedFallbackLabel = (string)library.Scalar("SELECT folder_key FROM file_copies WHERE minnex_item_id = $id;", ("$id", preFusion.Id))!;
    Require(groups[0]!["label"]!.GetValue<string>() == "2024/Fused"
        && groups[1]!["label"]!.GetValue<string>() == expectedFallbackLabel,
        $"Pre-fusion item must resolve to '{expectedFallbackLabel}' chapter, got {groups.ToJsonString()}.");
  }

  private static async Task GridIndexEmitsGroupSectionsAndHandlesEmptyResultAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var a = library.AddItem("g1", "2024/a.jpg", "2024-05-01T10:00:00");
    var b = library.AddItem("g2", "2024/b.jpg", "2024-05-02T10:00:00");
    library.Execute("""
        UPDATE file_copy_revisions SET size = 2000000 WHERE id = (SELECT shown_revision_id FROM minnex_items WHERE id = $a);
        UPDATE file_copies SET size = 2000000 WHERE minnex_item_id = $a;
        UPDATE file_copy_revisions SET size = 20000 WHERE id = (SELECT shown_revision_id FROM minnex_items WHERE id = $b);
        UPDATE file_copies SET size = 20000 WHERE minnex_item_id = $b;
        """, ("$a", a.Id), ("$b", b.Id));

    var feed = await library.StartFeedAsync();
    var queries = new LibraryQueries(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null));

    using (var doc = JsonDocument.Parse("""{"sort":"fileSize","stacks":"photos"}"""))
    {
      var grid = await queries.QueryAsync(
          LibraryQueryRequest.Parse(doc.RootElement),
          CancellationToken.None,
          columns: new HashSet<string>(StringComparer.Ordinal) { "section" });
      Require(grid.Header["grouping"]!.GetValue<string>() == "none", "grouping stays none.");
      Require(grid.Header["sectionLevel"]!.GetValue<string>() == "groups", "sectionLevel is groups.");
      var groups = grid.Header["sections"]!["groups"]!.AsArray();
      Require(groups.Count == 2, $"Expected 2 size chapters, got {groups.ToJsonString()}.");
      Require(groups[0]!["key"]!.GetValue<string>() == "size:2m" && groups[0]!["label"]!.GetValue<string>() == "2 – 5 MB", $"Unexpected first chapter: {groups[0]}.");
      Require(groups[1]!["key"]!.GetValue<string>() == "size:0" && groups[1]!["label"]!.GetValue<string>() == "Under 50 KB", $"Unexpected second chapter: {groups[1]}.");
      var tileSections = LibraryGridIndex.Values(grid.Columns.First(c => c.Name == "section")).Select(v => (int)v).ToArray();
      Require(tileSections.SequenceEqual(new[] { 0, 1 }), $"Expected section column [0,1], got [{string.Join(",", tileSections)}].");
    }

    // Empty result emits sectionLevel none and empty sections object.
    using (var emptyDoc = JsonDocument.Parse("""{"sort":"fileSize","scope":{"ordinals":[]}}"""))
    {
      var empty = await queries.QueryAsync(LibraryQueryRequest.Parse(emptyDoc.RootElement), CancellationToken.None);
      Require(empty.Header["tileCount"]!.GetValue<int>() == 0, "Expected 0 tiles.");
      Require(empty.Header["sectionLevel"]!.GetValue<string>() == "none", $"Expected sectionLevel none for empty result, got {empty.Header["sectionLevel"]}.");
      Require(empty.Header["sections"]!.AsObject().Count == 0, "Expected empty sections for 0-tile result.");
    }
  }

  private static void BuildOver1750000TilesCompletesWellUnderBudget()
  {
    const int tileCount = 1_750_000;
    var column = new FileSortColumn(FileSort.FileSize, tileCount);
    var members = new int[tileCount];
    var starts = new int[tileCount + 1];

    // Descending across all 13 FileSize tiers + missing tail (~125k tiles per tier).
    long[] tierSamples =
    {
      2_000_000_000L, 700_000_000L, 200_000_000L, 50_000_000L, 15_000_000L,
      7_000_000L, 3_000_000L, 1_500_000L, 700_000L, 350_000L, 150_000L, 70_000L, 20_000L,
    };
    var perTier = tileCount / (tierSamples.Length + 1);
    for (var i = 0; i < tileCount; i++)
    {
      members[i] = i;
      starts[i] = i;
      var tier = i / perTier;
      if (tier < tierSamples.Length)
      {
        column.SetValue(i, default(FileSortValues) with { FileSize = tierSamples[tier] });
      }
    }

    starts[tileCount] = tileCount;
    var tiles = new LibraryTiles(members, starts, tileCount);

    // Warm JIT once, then measure.
    var warmup = FileSortSections.Build(FileSort.FileSize, SortDirection.Descending, column, tiles);
    VerifyPartition(warmup, tileCount, tileCount, "1.75M warmup");

    var sw = Stopwatch.StartNew();
    var sections = FileSortSections.Build(FileSort.FileSize, SortDirection.Descending, column, tiles);
    sw.Stop();

    Console.WriteLine($"  FileSortSections.Build(1,750,000 tiles, 14 sections): {sw.Elapsed.TotalMilliseconds:F3} ms");
    Require(sections.Count == 14, $"Expected 14 sections (13 size tiers + tail), got {sections.Count}.");
    VerifyPartition(sections, tileCount, tileCount, "1.75M benchmark");
    Require(sw.Elapsed.TotalMilliseconds < 15.0,
        $"FileSortSections.Build over 1.75M tiles took {sw.Elapsed.TotalMilliseconds:F3} ms (budget < 15 ms).");
  }

  private static (FileSortColumn Column, LibraryTiles Tiles) BuildUnfoldedColumn(
      FileSort sort,
      SortDirection direction,
      (int Ordinal, FileSortValues Values)[] values)
  {
    var count = values.Length;
    var bitmap = new OrdinalBitmap();
    var idOrders = new ulong[count];
    for (var i = 0; i < count; i++)
    {
      bitmap.Add(i);
      idOrders[i] = (ulong)(i + 1);
    }

    var column = new FileSortColumn(sort, count);
    column.Load(values, bitmap);
    var order = column.EnsureOrder(bitmap, idOrders, DenseOrdinalSet.WordCountFor(count), count, FileSorts.IsReversed(sort, direction));
    var starts = new int[count + 1];
    for (var i = 0; i <= count; i++)
    {
      starts[i] = i;
    }

    return (column, new LibraryTiles(order.Order, starts, count));
  }

  private static void VerifyPartition(IReadOnlyList<LibrarySection> sections, int tileCount, int totalItems, string label)
  {
    Require(sections.Count > 0, $"{label}: expected non-empty sections.");
    Require(sections[0].FirstTile == 0, $"{label}: first section must start at tile 0, got {sections[0].FirstTile}.");
    var keys = new HashSet<string>(StringComparer.Ordinal);
    var nextTile = 0;
    var itemSum = 0;
    foreach (var section in sections)
    {
      Require(section.Level == LibrarySectionLevel.Group, $"{label}: expected Group level, got {section.Level}.");
      Require(section.FirstTile == nextTile, $"{label}: gap/overlap at {section.Key} (expected {nextTile}, got {section.FirstTile}).");
      Require(section.TileCount > 0, $"{label}: section {section.Key} must have positive TileCount.");
      Require(section.ItemCount >= section.TileCount, $"{label}: section {section.Key} ItemCount must be >= TileCount.");
      Require(!string.IsNullOrWhiteSpace(section.Label), $"{label}: section {section.Key} must carry a non-empty label.");
      Require(keys.Add(section.Key), $"{label}: duplicate section key '{section.Key}'.");
      nextTile += section.TileCount;
      itemSum += section.ItemCount;
    }

    Require(nextTile == tileCount, $"{label}: sections ended at tile {nextTile}, expected {tileCount}.");
    Require(itemSum == totalItems, $"{label}: section ItemCount sum {itemSum} != totalItems {totalItems}.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
