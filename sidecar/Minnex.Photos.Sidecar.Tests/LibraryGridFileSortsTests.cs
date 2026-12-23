using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Engine part of library_grid_file_sorts: imports real media from the standard and extended-formats
/// corpora plus planted copies across multiple folders, verifies every flat sort order (natural and
/// reversed) against the database records, verifies tile block order continuity across POST
/// /api/app/library/tiles, and verifies filtered videoLength and multi-folder folderPath queries.
/// </summary>
internal static class LibraryGridFileSortsTests
{
  public static async Task RunAsync(string repoRoot)
  {
    TestResources.RequireCorpus(repoRoot, "standard");
    TestResources.RequireCorpus(repoRoot, "extended-formats");

    var root = Path.Combine(Path.GetTempPath(), "minnex.photos", "file-sorts-corpus", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
      var folder = new PlantedFolder(Path.Combine(EngineImportLibrary.PhotosOf(root), "Library"), repoRoot);

      // Standard corpus: 2 JPEG, 5 GIF, 3 WebM spread over 2019/Rome, 2020, Phone/Camera, and root.
      var jpg1 = folder.Photo("std_jpg_1", "standard/photos/coco_2017/val2017/000000350148.jpg", "2019/Rome/000000350148.jpg");
      folder.Photo("std_jpg_2", "standard/photos/coco_2017/val2017/000000540502.jpg", "000000540502.jpg");
      folder.Photo("std_gif_1", "standard/photos/wikimedia_commons/animated/loading_16px.gif", "2020/loading_16px.gif");
      folder.Photo("std_gif_2", "standard/photos/wikimedia_commons/animated/muybridge_race_horse_small_red.gif", "2020/muybridge_race_horse_small_red.gif");
      folder.Photo("std_gif_3", "standard/photos/wikimedia_commons/animated/smile_animation.gif", "Phone/Camera/smile_animation.gif");
      folder.Photo("std_gif_4", "standard/photos/wikimedia_commons/animated/triple_spiral_labyrinth.gif", "2019/Rome/triple_spiral_labyrinth.gif");
      folder.Photo("std_gif_5", "standard/photos/wikimedia_commons/animated/wikipedia20_animated_cake_1mb.gif", "wikipedia20_animated_cake_1mb.gif");
      folder.Photo("std_webm_1", "standard/photos/wikimedia_commons/video/moon_close_up.webm", "2020/moon_close_up.webm");
      folder.Photo("std_webm_2", "standard/photos/wikimedia_commons/video/ryugu_touchdown_cam_h.webm", "Phone/Camera/ryugu_touchdown_cam_h.webm");
      folder.Photo("std_webm_3", "standard/photos/wikimedia_commons/video/sintel_webm_extract.webm", "2019/Rome/sintel_webm_extract.webm");

      // Extended-formats corpus: 5 camera RAW/pair sets, HEIC, PNG, MP4.
      folder.Photo("canon_40d", "extended-formats/photos/raw_pixls_us/Canon/EOS 40D/_MG_0154.CR2", "2019/Rome/_MG_0154.CR2");
      folder.Photo("nikon_d2h", "extended-formats/photos/raw_pixls_us/Nikon/D2H/D2H_3957.NEF", "2020/D2H_3957.NEF");
      folder.Photo("sony_arw", "extended-formats/photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.ARW", "Phone/Camera/DSC04126.ARW");
      folder.Photo("sony_jpg", "extended-formats/photos/raw_pixls_us/Sony/ILCE-7S/DSC04126.JPG", "Phone/Camera/DSC04126.JPG");
      folder.Photo("pentax_k10d", "extended-formats/photos/raw_pixls_us/Pentax/K10D/_IGP7284.PEF", "2019/Rome/_IGP7284.PEF");
      folder.Photo("olympus_e10", "extended-formats/photos/raw_pixls_us/Olympus/E-10/P7198607.ORF", "P7198607.ORF");
      var heic = folder.Photo("heic_sample", "extended-formats/photos/libheif/examples/example.heic", "Phone/Camera/example.heic");
      folder.Photo("png_sample", "extended-formats/photos/burkardt_data/png/underwater_bmx.png", "2020/underwater_bmx.png");
      folder.Photo("mp4_sample", "extended-formats/photos/wikimedia_commons/video/sintel_webm_extract.mp4", "2020/sintel_webm_extract.mp4");

      // Planted SameBytes copies in other folders so three minnex items have more than one file copy.
      folder.Copy(jpg1, PlantedKind.SameBytes, "2020/000000350148_copy.jpg");
      folder.Copy(heic, PlantedKind.SameBytes, "2019/Rome/example_copy.heic");

      await using var engine = await ImportWithoutModelsTests.StartWithoutModelsAsync(root);
      await engine.WatchAsync(await engine.ImportAsync(folder.Path), TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1));

      var multiCopyCount = engine.Scalar("SELECT COUNT(*) FROM minnex_items WHERE state = 'active' AND file_copy_count > 1;");
      Require(multiCopyCount >= 3, $"Expected at least 3 minnex items with more than one file copy, got {multiCopyCount}.");

      var expectedRows = ReadCorpusItems(engine.DatabasePath);
      Require(expectedRows.Count >= 16, $"Expected imported corpus items, got {expectedRows.Count}.");

      // 1. Every flat sort: natural and reversed orders + block-by-block /api/app/library/tiles parity.
      foreach (var sortId in LibraryQueryRequest.FileSorts)
      {
        var sort = FileSorts.TryParse(sortId)!.Value;
        var naturalDir = FileSorts.NaturalDirection(sort) == SortDirection.Ascending ? "asc" : "desc";
        var reversedDir = naturalDir == "asc" ? "desc" : "asc";

        foreach (var (direction, reversed) in new[] { ((string?)null, false), (reversedDir, true) })
        {
          object body = direction is null
              ? new { sort = sortId, stacks = "photos" }
              : new { sort = sortId, direction, stacks = "photos" };
          var query = await PostJsonAsync(engine, "/api/app/query", body);
          var groups = query["sections"]?["groups"]?.AsArray();
          Require(query["grouping"]!.GetValue<string>() == "none"
              && query["sectionLevel"]!.GetValue<string>() == "groups"
              && groups is { Count: > 0 },
              $"Sort {sortId} ({direction ?? "natural"}) must return grouping none with group chapters.");
          var nextTile = 0;
          foreach (var entry in groups!)
          {
            var firstTile = entry!["firstTile"]!.GetValue<int>();
            var tiles = entry["tileCount"]!.GetValue<int>();
            Require(firstTile == nextTile && tiles > 0 && !string.IsNullOrWhiteSpace(entry["label"]?.GetValue<string>()),
                $"Sort {sortId} ({direction ?? "natural"}) emitted invalid chapter {entry.ToJsonString()}.");
            nextTile += tiles;
          }

          Require(nextTile == query["tileCount"]!.GetValue<int>(),
              $"Sort {sortId} ({direction ?? "natural"}) chapters covered {nextTile}/{query["tileCount"]} tiles.");

          var members = query["columns"]!["members"]!.AsArray().Select(node => node!.GetValue<int>()).ToArray();
          var expected = ComputeExpectedOrder(expectedRows, sort, reversed);
          Require(members.SequenceEqual(expected),
              $"Corpus sort {sortId} ({direction ?? "natural"}) mismatch.\nExpected: {string.Join(",", expected)}\nActual:   {string.Join(",", members)}");

          // Read covers in blocks of 5 via /api/app/library/tiles and verify continuous order across blocks.
          var tileIds = new List<string>(members.Length);
          for (var offset = 0; offset < members.Length; offset += 5)
          {
            var block = members.Skip(offset).Take(5).ToArray();
            var tiles = await PostJsonAsync(engine, "/api/app/library/tiles", new { ordinals = block });
            foreach (var tile in tiles["tiles"]!.AsArray())
            {
              tileIds.Add(tile!["minnexItemId"]!.GetValue<string>());
            }
          }

          var idByOrdinal = expectedRows.ToDictionary(row => row.Ordinal, row => row.Id);
          var expectedIds = expected.Select(ordinal => idByOrdinal[ordinal]).ToArray();
          Require(tileIds.SequenceEqual(expectedIds),
              $"Tile blocks of 5 for {sortId} ({direction ?? "natural"}) must preserve whole-result order across block boundaries.");
        }
      }

      // 2. Filtered videoLength (Videos only, file:kind:video).
      var videosOnlyDesc = await PostJsonAsync(engine, "/api/app/query", new
      {
        sort = "videoLength",
        stacks = "photos",
        selections = new { file = new { selected = new[] { "file:kind:video" } } },
      });
      var videoMembersDesc = videosOnlyDesc["columns"]!["members"]!.AsArray().Select(node => node!.GetValue<int>()).ToArray();
      var videoRows = expectedRows.Where(row => row.IsVideo).ToList();
      Require(videoRows.Count >= 3, $"Expected at least 3 corpus videos, got {videoRows.Count}.");
      var expectedVideosDesc = ComputeExpectedOrder(videoRows, FileSort.VideoLength, reversed: false);
      Require(videoMembersDesc.SequenceEqual(expectedVideosDesc),
          $"Filtered videoLength desc mismatch: expected {string.Join(",", expectedVideosDesc)}, got {string.Join(",", videoMembersDesc)}.");

      var videosOnlyAsc = await PostJsonAsync(engine, "/api/app/query", new
      {
        sort = "videoLength",
        direction = "asc",
        stacks = "photos",
        selections = new { file = new { selected = new[] { "file:kind:video" } } },
      });
      var videoMembersAsc = videosOnlyAsc["columns"]!["members"]!.AsArray().Select(node => node!.GetValue<int>()).ToArray();
      var expectedVideosAsc = ComputeExpectedOrder(videoRows, FileSort.VideoLength, reversed: true);
      Require(videoMembersAsc.SequenceEqual(expectedVideosAsc),
          $"Filtered videoLength asc mismatch: expected {string.Join(",", expectedVideosAsc)}, got {string.Join(",", videoMembersAsc)}.");

      // 3. Filtered folderPath with one folder, then adding a second folder keeps folderPath order.
      var dimensions = await GetJsonAsync(engine, "/api/app/dimensions?keys=folder");
      var folderNodes = dimensions["dimensions"]!.AsArray()
          .Single(d => d!["key"]!.GetValue<string>() == "folder")!["nodes"]!.AsArray()
          .Select(n => (Id: n!["id"]!.GetValue<string>(), Label: n["label"]!.GetValue<string>()))
          .ToArray();
      var folder2020 = folderNodes.First(n => n.Label == "2020").Id;
      var folderPhone = folderNodes.First(n => n.Label == "Phone").Id;

      var oneFolder = await PostJsonAsync(engine, "/api/app/query", new
      {
        sort = "folderPath",
        stacks = "photos",
        selections = new { folder = new { selected = new[] { folder2020 } } },
      });
      var oneFolderMembers = oneFolder["columns"]!["members"]!.AsArray().Select(n => n!.GetValue<int>()).ToArray();
      Require(oneFolder["grouping"]!.GetValue<string>() == "none" && oneFolderMembers.Length > 0,
          "Single-folder filter with folderPath must keep grouping none and return matching photos.");

      var twoFolders = await PostJsonAsync(engine, "/api/app/query", new
      {
        sort = "folderPath",
        stacks = "photos",
        selections = new { folder = new { selected = new[] { folder2020, folderPhone } } },
      });
      var twoFolderMembers = twoFolders["columns"]!["members"]!.AsArray().Select(n => n!.GetValue<int>()).ToArray();
      Require(twoFolders["grouping"]!.GetValue<string>() == "none" && twoFolderMembers.Length > oneFolderMembers.Length,
          "Adding a second folder keeps folderPath sort and expands the filtered result.");
      var twoFolderSubset = expectedRows.Where(row => twoFolderMembers.Contains(row.Ordinal)).ToList();
      var expectedTwoFolders = ComputeExpectedOrder(twoFolderSubset, FileSort.FolderPath, reversed: false);
      Require(twoFolderMembers.SequenceEqual(expectedTwoFolders),
          "Multi-folder filter result must stay in folderPath order.");

      // 4. HTTP 400 validation refusals on live engine.
      await RequireBadRequestAsync(engine, new { groupBy = "date", sort = "fileSize" }, "groupBy");
      await RequireBadRequestAsync(engine, new { groupBy = "none", sort = "new" }, "sort");
      await RequireBadRequestAsync(engine, new { sort = "fileSize", direction = "diagonal" }, "direction");

      Console.WriteLine($"  Corpus library grid file sorts passed ({expectedRows.Count} items, {LibraryQueryRequest.FileSorts.Count} sorts bidirectional, tile blocks of 5, filtered videoLength and folderPath).");
    }
    finally
    {
      SqliteConnection.ClearAllPools();
      try
      {
        Directory.Delete(root, recursive: true);
      }
      catch (IOException)
      {
      }
    }
  }

  private sealed record CorpusItem(string Id, int Ordinal, bool IsVideo, FileSortValues Values);

  private static List<CorpusItem> ReadCorpusItems(string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT m.id, m.ordinal,
               (SELECT turn.quarter_turns FROM file_copy_intent AS turn WHERE turn.file_copy_id = shown.id),
               (SELECT cp.format_kind FROM capture_profiles AS cp WHERE cp.revision_id = m.shown_revision_id),
               shown.file_format,
               {FileSorts.AllSelect}
        FROM minnex_items AS m
        LEFT JOIN file_copy_revisions AS shown_revision ON shown_revision.id = m.shown_revision_id
        LEFT JOIN file_copies AS shown ON shown.id = COALESCE(shown_revision.file_copy_id, m.canonical_file_copy_id)
        WHERE m.state = 'active'
        ORDER BY m.ordinal;
        """;
    var items = new List<CorpusItem>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var turns = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
      var profileKind = reader.IsDBNull(3) ? null : reader.GetString(3);
      var fileFormat = reader.IsDBNull(4) ? null : reader.GetString(4);
      var kind = !string.IsNullOrEmpty(profileKind) ? profileKind : (!string.IsNullOrEmpty(fileFormat) ? CaptureProfiles.FormatOf(fileFormat).Kind : null);
      var values = FileSorts.ReadAllValues(reader, 5, turns);
      items.Add(new CorpusItem(reader.GetString(0), reader.GetInt32(1), kind == CaptureProfiles.VideoKind, values));
    }

    return items;
  }

  private static int[] ComputeExpectedOrder(IReadOnlyList<CorpusItem> items, FileSort sort, bool reversed)
  {
    var sorted = items.ToList();
    sorted.Sort((a, b) =>
    {
      var aHas = HasValue(a.Values, sort);
      var bHas = HasValue(b.Values, sort);
      if (!aHas || !bHas)
      {
        if (aHas != bHas)
        {
          return aHas ? -1 : 1;
        }

        return CompareTie(a, b);
      }

      var cmp = CompareNaturalValue(a.Values, b.Values, sort);
      if (reversed)
      {
        cmp = -cmp;
      }

      return cmp != 0 ? cmp : CompareTie(a, b);
    });
    return sorted.Select(item => item.Ordinal).ToArray();
  }

  private static bool HasValue(in FileSortValues v, FileSort sort) => sort switch
  {
    FileSort.Camera => v.CameraMake is not null || v.CameraModel is not null,
    FileSort.FileType => v.FileType is not null,
    FileSort.FolderPath => v.FolderPath is not null,
    FileSort.FileName => v.FileName is not null,
    _ => FileSorts.NumberOf(sort, v) != FileSorts.MissingNumber,
  };

  private static int CompareNaturalValue(in FileSortValues a, in FileSortValues b, FileSort sort)
  {
    if (FileSorts.IsNumeric(sort))
    {
      var l = FileSorts.NumberOf(sort, a);
      var r = FileSorts.NumberOf(sort, b);
      return FileSorts.NaturalDirection(sort) == SortDirection.Descending ? r.CompareTo(l) : l.CompareTo(r);
    }

    if (sort == FileSort.Camera)
    {
      return FileSorts.CompareCamera(a.CameraMake, a.CameraModel, b.CameraMake, b.CameraModel);
    }

    return FileSorts.CompareText(sort, FileSorts.TextOf(sort, a)!, FileSorts.TextOf(sort, b)!);
  }

  private static int CompareTie(CorpusItem a, CorpusItem b)
  {
    var byId = LibraryItemRecords.IdOrder(a.Id).CompareTo(LibraryItemRecords.IdOrder(b.Id));
    return byId != 0 ? byId : a.Ordinal.CompareTo(b.Ordinal);
  }

  private static async Task<JsonNode> PostJsonAsync(EngineImportLibrary engine, string route, object body)
  {
    using var response = await engine.Http.PostAsJsonAsync(route, body);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{route} returned {(int)response.StatusCode}: {text}");
    return JsonNode.Parse(text)!;
  }

  private static async Task<JsonNode> GetJsonAsync(EngineImportLibrary engine, string route)
  {
    using var response = await engine.Http.GetAsync(route);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.IsSuccessStatusCode, $"{route} returned {(int)response.StatusCode}: {text}");
    return JsonNode.Parse(text)!;
  }

  private static async Task RequireBadRequestAsync(EngineImportLibrary engine, object body, string field)
  {
    using var response = await engine.Http.PostAsJsonAsync("/api/app/query", body);
    var text = await response.Content.ReadAsStringAsync();
    var error = JsonNode.Parse(text)!["error"]!;
    Require(response.StatusCode == HttpStatusCode.BadRequest
        && error["code"]!.GetValue<string>() == "VALIDATION_ERROR"
        && error["details"]!["field"]!.GetValue<string>() == field,
        $"Expected 400 VALIDATION_ERROR on field '{field}', got {(int)response.StatusCode}: {text}");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
