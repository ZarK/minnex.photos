using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// Flat file and item attribute sorts: all 11 flat sorts in natural and reversed directions,
/// missing values last, deterministic id tie-breaks, shown revision reads, video kind filtering,
/// copy counts, folder segment ordering, stack folding, filters, search without tiers, live updates,
/// small vs large result parity, lazy column allocation, validation refusals, and album persistence.
/// </summary>
internal static class FileSortQueryTests
{
  private sealed record ItemExpectation(
      string Id,
      int Ordinal,
      long? FileSize,
      long? PixelSize,
      string? FileType,
      long? VideoLength,
      string? CameraMake,
      string? CameraModel,
      long? FileDate,
      long? FileCopies,
      string? FolderPath,
      string? FileName,
      long? DateAdded,
      long? AspectRatio);

  public static async Task RunAsync()
  {
    await OrdersAllAttributesBidirectionallyAndChecksLazyColumnsAsync();
    await FoldsStacksFiltersSearchesUpdatesAndMatchesSmallLargePathsAsync();
    await SupportsCaptureAndGroupedDirectionsWithoutChangingDefaultsAsync();
    RejectsInvalidCombinationsWithField();
    await SmartAlbumsKeepAndValidateFileSortsAndDirectionsAsync();
    Console.WriteLine("File sort query tests passed.");
  }

  private static async Task OrdersAllAttributesBidirectionallyAndChecksLazyColumnsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var seeded = SeedTwelveItems(library);
    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);

    // Before any file sort query, zero file sort columns are loaded in the index.
    foreach (var sort in Enum.GetValues<FileSort>())
    {
      Require(!feed.View.Index.HasFileSort(sort), $"Unqueried sort {sort} must not be loaded yet.");
    }

    // Querying fileSize loads only fileSize; every other sort stays unloaded.
    var first = await queries.QueryAsync(Parse("""{"sort":"fileSize"}"""), CancellationToken.None);
    Require(feed.View.Index.HasFileSort(FileSort.FileSize), "fileSize column is loaded after first fileSize query.");
    foreach (var sort in Enum.GetValues<FileSort>().Where(s => s != FileSort.FileSize))
    {
      Require(!feed.View.Index.HasFileSort(sort), $"Querying fileSize must not load {sort}.");
    }

    Require(first.Header["grouping"]!.GetValue<string>() == "none", $"Expected grouping none, got {first.Header["grouping"]}.");
    Require(first.Header["sectionLevel"]!.GetValue<string>() == "groups", $"Expected sectionLevel groups, got {first.Header["sectionLevel"]}.");
    VerifyGroupSections(first, "fileSize initial");

    var expectations = ReadExpectations(library.DatabasePath);
    Require(expectations.Count == 12, $"Expected 12 seeded items, got {expectations.Count}.");

    foreach (var sortId in LibraryQueryRequest.FileSorts)
    {
      var sort = FileSorts.TryParse(sortId)!.Value;
      var naturalDir = FileSorts.NaturalDirection(sort) == SortDirection.Ascending ? "asc" : "desc";
      var reversedDir = naturalDir == "asc" ? "desc" : "asc";

      var naturalIndex = await queries.QueryAsync(Parse($$"""{"sort":"{{sortId}}"}"""), CancellationToken.None);
      Require(naturalIndex.Header["grouping"]!.GetValue<string>() == "none"
          && naturalIndex.Header["sectionLevel"]!.GetValue<string>() == "groups",
          $"Sort {sortId} must emit grouping none with group chapters.");
      VerifyGroupSections(naturalIndex, sortId);
      var actualNatural = MembersOf(naturalIndex);
      var expectedNatural = ExpectedOrder(expectations, sort, reversed: false);
      Require(actualNatural.SequenceEqual(expectedNatural),
          $"Sort {sortId} natural order mismatch.\nExpected: {string.Join(",", expectedNatural)}\nActual:   {string.Join(",", actualNatural)}");

      // Explicit natural direction matches omitted direction identically.
      var explicitNatural = MembersOf(await queries.QueryAsync(Parse($$"""{"sort":"{{sortId}}","direction":"{{naturalDir}}"}"""), CancellationToken.None));
      Require(explicitNatural.SequenceEqual(expectedNatural), $"Sort {sortId} explicit direction {naturalDir} must match natural order.");

      // Explicit reversed direction reverses populated items while keeping missing values last and ties by id ascending.
      var actualReversed = MembersOf(await queries.QueryAsync(Parse($$"""{"sort":"{{sortId}}","direction":"{{reversedDir}}"}"""), CancellationToken.None));
      var expectedReversed = ExpectedOrder(expectations, sort, reversed: true);
      Require(actualReversed.SequenceEqual(expectedReversed),
          $"Sort {sortId} reversed ({reversedDir}) order mismatch.\nExpected: {string.Join(",", expectedReversed)}\nActual:   {string.Join(",", actualReversed)}");
    }

    // Targeted rule checks called out in the spec:
    // 1. fileSize and fileDate read the shown revision (item 2's shown revision belongs to non-canonical copy).
    var bySize = MembersOf(await queries.QueryAsync(Parse("""{"sort":"fileSize"}"""), CancellationToken.None));
    Require(bySize[0] == seeded[1].Ordinal, $"Item with largest shown revision (non-canonical copy) must come first in fileSize: {string.Join(",", bySize)}.");
    var byDate = MembersOf(await queries.QueryAsync(Parse("""{"sort":"fileDate"}"""), CancellationToken.None));
    Require(byDate[0] == seeded[1].Ordinal, $"Item with newest shown revision mtime must come first in fileDate: {string.Join(",", byDate)}.");

    // 2. videoLength excludes the photo that has duration_seconds (puts it with missing items last in both directions).
    var photoWithDuration = seeded[4].Ordinal;
    var byVideoDesc = MembersOf(await queries.QueryAsync(Parse("""{"sort":"videoLength","direction":"desc"}"""), CancellationToken.None));
    var byVideoAsc = MembersOf(await queries.QueryAsync(Parse("""{"sort":"videoLength","direction":"asc"}"""), CancellationToken.None));
    var videoCount = expectations.Count(e => e.VideoLength is not null);
    Require(Array.IndexOf(byVideoDesc, photoWithDuration) >= videoCount && Array.IndexOf(byVideoAsc, photoWithDuration) >= videoCount,
        "A photo with duration_seconds must stay in the missing-value tail in both videoLength directions.");

    // 3. fileCopies counts motion_clip and missing file copies (item 3 has 3 copies total).
    var byCopies = MembersOf(await queries.QueryAsync(Parse("""{"sort":"fileCopies"}"""), CancellationToken.None));
    Require(byCopies[0] == seeded[2].Ordinal, $"Item with motion clip and missing copy (3 copies) must come first in fileCopies: {string.Join(",", byCopies)}.");

    // 4. folderPath puts root "" first, "2019" before "2019/Rome", and "2019/Rome" before "2019 Trip", and falls back to shown.folder_key ("2023") when m.folder is NULL.
    var byFolderAsc = MembersOf(await queries.QueryAsync(Parse("""{"sort":"folderPath","direction":"asc"}"""), CancellationToken.None));
    var byFolderDesc = MembersOf(await queries.QueryAsync(Parse("""{"sort":"folderPath","direction":"desc"}"""), CancellationToken.None));
    var rootOrd = seeded[0].Ordinal;
    var folder2019Ord = seeded[5].Ordinal;
    var romeOrd = seeded[6].Ordinal;
    var tripOrd = seeded[7].Ordinal;
    var fallbackFolderOrd = seeded[11].Ordinal;
    Require(byFolderAsc[0] == rootOrd, "Root folder '' must come first in folderPath asc.");
    Require(Array.IndexOf(byFolderAsc, folder2019Ord) < Array.IndexOf(byFolderAsc, romeOrd), "Folder '2019' must precede subfolder '2019/Rome'.");
    Require(Array.IndexOf(byFolderAsc, romeOrd) < Array.IndexOf(byFolderAsc, tripOrd), "'2019/Rome' must precede '2019 Trip' under segment comparison.");
    Require(byFolderAsc[^1] == fallbackFolderOrd && byFolderDesc[0] == fallbackFolderOrd,
        "Item with NULL m.folder must fall back to shown.folder_key ('2023'), sorting last in asc and first in desc.");

    // 5. aspectRatio respects user quarter_turns and EXIF orientation, and NULL width/height stays last in both directions.
    var byAspectDesc = MembersOf(await queries.QueryAsync(Parse("""{"sort":"aspectRatio","direction":"desc"}"""), CancellationToken.None));
    var byAspectAsc = MembersOf(await queries.QueryAsync(Parse("""{"sort":"aspectRatio","direction":"asc"}"""), CancellationToken.None));
    var missingDimsOrd = seeded[10].Ordinal;
    Require(byAspectDesc[^1] == missingDimsOrd && byAspectAsc[^1] == missingDimsOrd, "Item without pixel dimensions must stay last in both aspectRatio directions.");
  }

  private static async Task FoldsStacksFiltersSearchesUpdatesAndMatchesSmallLargePathsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var seeded = SeedTwelveItems(library);

    // Put two items on different capture days into the same burst stack (items 0 and 8).
    var stackRowSource = new FixedStackRowSource(new Dictionary<int, (int StackId, float CoverScore)>
    {
      [seeded[0].Ordinal] = (1, 0.4f),
      [seeded[8].Ordinal] = (1, 0.9f),
    });
    var feed = await library.StartFeedAsync(rowSources: new[] { stackRowSource });
    var queries = Queries(library, feed);

    // Stack folding: unfolded ("photos") has 12 tiles; folded ("bursts") has 11 tiles and the stack sits at its first member's position.
    var unfolded = await queries.QueryAsync(Parse("""{"sort":"fileSize","stacks":"photos"}"""), CancellationToken.None);
    var folded = await queries.QueryAsync(Parse("""{"sort":"fileSize","stacks":"bursts"}"""), CancellationToken.None);
    var unfoldedMembers = MembersOf(unfolded);
    var foldedMembers = MembersOf(folded);
    var tileSizes = LibraryGridIndex.Values(folded.Columns.First(c => c.Name == "tileSize")).Select(v => (int)v).ToArray();
    Require(unfolded.Header["tileCount"]!.GetValue<int>() == 12 && folded.Header["tileCount"]!.GetValue<int>() == 11,
        $"Expected 12 unfolded tiles and 11 folded tiles, got {unfolded.Header["tileCount"]} and {folded.Header["tileCount"]}.");
    var firstStackPos = Math.Min(Array.IndexOf(unfoldedMembers, seeded[0].Ordinal), Array.IndexOf(unfoldedMembers, seeded[8].Ordinal));
    var foldedTileIndex = Array.IndexOf(tileSizes, 2);
    Require(foldedTileIndex == firstStackPos, $"Folded stack tile must stand at its first member's position ({firstStackPos}), got {foldedTileIndex}.");
    Require(foldedMembers.Length == 12, "Folded result still holds all 12 member ordinals.");

    // Folder filter narrows scope and keeps fileSize sort across filter changes.
    var folderNodes = feed.View.Index.LeavesOf(seeded[6].Ordinal, "folder");
    var otherFolderNodes = feed.View.Index.LeavesOf(seeded[7].Ordinal, "folder");
    var filteredA = await queries.QueryAsync(Parse(JsonSerializer.Serialize(new { sort = "fileSize", stacks = "photos", selections = new { folder = new { selected = new[] { folderNodes[0] } } } })), CancellationToken.None);
    var filteredAMembers = MembersOf(filteredA);
    var expectedFilteredA = unfoldedMembers.Where(o => feed.View.Index.LeavesOf(o, "folder").Contains(folderNodes[0])).ToArray();
    Require(filteredAMembers.Length > 0 && filteredAMembers.SequenceEqual(expectedFilteredA),
        "Folder filter with fileSize must keep only matching items in fileSize order.");
    var filteredB = await queries.QueryAsync(Parse(JsonSerializer.Serialize(new { sort = "fileSize", stacks = "photos", selections = new { folder = new { selected = new[] { otherFolderNodes[0] } } } })), CancellationToken.None);
    var filteredBMembers = MembersOf(filteredB);
    var expectedFilteredB = unfoldedMembers.Where(o => feed.View.Index.LeavesOf(o, "folder").Contains(otherFolderNodes[0])).ToArray();
    Require(filteredBMembers.Length > 0 && filteredBMembers.SequenceEqual(expectedFilteredB),
        "Changing folder filter with fileSize must keep fileSize order.");

    // Small-result path (2 items via scope.ordinals) and large-result path (all 12 items) give identical relative order in both directions.
    var pair = new[] { seeded[3].Ordinal, seeded[9].Ordinal };
    var smallDesc = MembersOf(await queries.QueryAsync(Parse($$$"""{"sort":"fileSize","stacks":"photos","scope":{"ordinals":[{{{pair[0]}}},{{{pair[1]}}}]}}"""), CancellationToken.None));
    var largeDesc = unfoldedMembers.Where(pair.Contains).ToArray();
    Require(smallDesc.SequenceEqual(largeDesc), "Small and large fileSize desc paths must agree.");
    var fullAsc = MembersOf(await queries.QueryAsync(Parse("""{"sort":"fileSize","direction":"asc","stacks":"photos"}"""), CancellationToken.None));
    var smallAsc = MembersOf(await queries.QueryAsync(Parse($$$"""{"sort":"fileSize","direction":"asc","stacks":"photos","scope":{"ordinals":[{{{pair[0]}}},{{{pair[1]}}}]}}"""), CancellationToken.None));
    var largeAsc = fullAsc.Where(pair.Contains).ToArray();
    Require(smallAsc.SequenceEqual(largeAsc), "Small and large fileSize asc paths must agree.");

    // Search with a file sort narrows scope without match tiers and orders matches by fileSize.
    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      TextInPhotoStore.Upsert(command, new TextInPhotoReading(seeded[2].Id, "nordic coffee sign", 0, null, "test", "1", "en", 1, library.RevisionOf(seeded[2].Id), "small", new string('0', 64), "2026-01-01T00:00:00Z"));
      TextInPhotoStore.Upsert(command, new TextInPhotoReading(seeded[5].Id, "nordic coffee shop", 0, null, "test", "1", "en", 1, library.RevisionOf(seeded[5].Id), "small", new string('0', 64), "2026-01-01T00:00:00Z"));
      TextInPhotoStore.Upsert(command, new TextInPhotoReading(seeded[9].Id, "nordic coffee cup", 0, null, "test", "1", "en", 1, library.RevisionOf(seeded[9].Id), "small", new string('0', 64), "2026-01-01T00:00:00Z"));
      transaction.Commit();
    }

    var searchResult = await queries.QueryAsync(Parse("""{"sort":"fileSize","stacks":"photos","search":{"kind":"textInPhotos","value":"nordic"}}"""), CancellationToken.None);
    var searchMembers = MembersOf(searchResult);
    var expectedSearch = unfoldedMembers.Where(o => o == seeded[2].Ordinal || o == seeded[5].Ordinal || o == seeded[9].Ordinal).ToArray();
    Require(searchResult.Header["grouping"]!.GetValue<string>() == "none"
        && searchResult.Header["sectionLevel"]!.GetValue<string>() == "groups"
        && searchResult.Header["sections"]!["tiers"] is null,
        "Search with a file sort must emit attribute chapters and no match tiers.");
    VerifyGroupSections(searchResult, "fileSize search");
    Require(searchMembers.SequenceEqual(expectedSearch),
        $"Search with fileSize must order matching items by fileSize: got {string.Join(",", searchMembers)}.");

    // Live updates: change an item's revision size, add a new item, remove an item.
    var target = seeded[11];
    library.Execute("UPDATE file_copy_revisions SET size = 999999999 WHERE id = (SELECT shown_revision_id FROM minnex_items WHERE id = $id);", ("$id", target.Id));
    feed.Publish(new LibraryChange(new[] { target.Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var afterResizeDesc = MembersOf(await queries.QueryAsync(Parse("""{"sort":"fileSize","stacks":"photos"}"""), CancellationToken.None));
    var afterResizeAsc = MembersOf(await queries.QueryAsync(Parse("""{"sort":"fileSize","direction":"asc","stacks":"photos"}"""), CancellationToken.None));
    Require(afterResizeDesc[0] == target.Ordinal && afterResizeAsc[^1] == target.Ordinal,
        "Resized item must move to first in fileSize desc and last in fileSize asc.");

    var added = library.AddItem("fs_new", "2025/new.jpg", "2025-05-05T10:00:00");
    library.Execute("""
        UPDATE file_copy_revisions SET size = 1 WHERE id = (SELECT shown_revision_id FROM minnex_items WHERE id = $id);
        UPDATE file_copies SET size = 1 WHERE minnex_item_id = $id;
        """, ("$id", added.Id));
    feed.Publish(new LibraryChange(new[] { added.Id }, LibraryChangeCause.Import));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var afterAddDesc = MembersOf(await queries.QueryAsync(Parse("""{"sort":"fileSize","stacks":"photos"}"""), CancellationToken.None));
    var afterAddAsc = MembersOf(await queries.QueryAsync(Parse("""{"sort":"fileSize","direction":"asc","stacks":"photos"}"""), CancellationToken.None));
    Require(afterAddDesc.Length == 13 && afterAddDesc[^1] == added.Ordinal && afterAddAsc[0] == added.Ordinal,
        "Newly added 1-byte item must appear last in fileSize desc and first in fileSize asc.");

    library.Execute("UPDATE minnex_items SET state = 'deleted', deleted_at = '2026-01-02T00:00:00Z' WHERE id = $id;", ("$id", target.Id));
    feed.Publish(new LibraryChange(new[] { target.Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var afterRemove = MembersOf(await queries.QueryAsync(Parse("""{"sort":"fileSize","stacks":"photos"}"""), CancellationToken.None));
    Require(afterRemove.Length == 12 && !afterRemove.Contains(target.Ordinal), "Removed item must not appear in subsequent fileSize queries.");
  }

  private static async Task SupportsCaptureAndGroupedDirectionsWithoutChangingDefaultsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var older = library.AddItem("c1", "2021/a.jpg", "2021-01-01T10:00:00");
    var newer = library.AddItem("c2", "2024/b.jpg", "2024-06-01T10:00:00");
    var undated = library.AddItem("c3", "2024/c.jpg", capturedAt: null);
    var feed = await library.StartFeedAsync();
    var queries = Queries(library, feed);

    var defaultMembers = MembersOf(await queries.QueryAsync(Parse("{}"), CancellationToken.None));
    var oldMembers = MembersOf(await queries.QueryAsync(Parse("""{"sort":"old"}"""), CancellationToken.None));
    Require(defaultMembers.SequenceEqual(new[] { newer.Ordinal, older.Ordinal, undated.Ordinal }), "Default query stays newest first, undated last.");
    Require(oldMembers.SequenceEqual(new[] { older.Ordinal, newer.Ordinal, undated.Ordinal }), "sort=old stays oldest first, undated last.");

    var newAsc = MembersOf(await queries.QueryAsync(Parse("""{"sort":"new","direction":"asc"}"""), CancellationToken.None));
    var oldDesc = MembersOf(await queries.QueryAsync(Parse("""{"sort":"old","direction":"desc"}"""), CancellationToken.None));
    Require(newAsc.SequenceEqual(oldMembers), "sort=new with direction=asc orders oldest first, undated last.");
    Require(oldDesc.SequenceEqual(defaultMembers), "sort=old with direction=desc orders newest first, undated last.");

    var placeCount = await queries.QueryAsync(Parse("""{"groupBy":"place","sort":"count"}"""), CancellationToken.None);
    Require(placeCount.Header["grouping"]!.GetValue<string>() == "place" && placeCount.Header["sectionLevel"]!.GetValue<string>() == "groups",
        "Grouped query keeps its grouping and sectionLevel.");
  }

  private static void RejectsInvalidCombinationsWithField()
  {
    void Rejects(string json, string field, string? mustContain = null)
    {
      using var document = JsonDocument.Parse(json);
      try
      {
        LibraryQueryRequest.Parse(document.RootElement);
      }
      catch (LibraryQueryValidationException ex)
      {
        Require(ex.Field == field, $"'{json}' must fail on field '{field}', got '{ex.Field}'.");
        if (mustContain is not null)
        {
          Require(ex.Message.Contains(mustContain, StringComparison.Ordinal), $"'{json}' error must mention '{mustContain}', got '{ex.Message}'.");
        }

        return;
      }

      throw new InvalidOperationException($"'{json}' should be rejected.");
    }

    Rejects("""{"groupBy":"place","sort":"fileSize"}""", "groupBy", "groupBy must be none");
    Rejects("""{"groupBy":"date","sort":"camera"}""", "groupBy", "groupBy must be none");
    Rejects("""{"groupBy":"none"}""", "sort", "fileSize");
    Rejects("""{"groupBy":"none","sort":"new"}""", "sort", "folderPath");
    Rejects("""{"sort":"size"}""", "sort", "fileSize, pixelSize, fileType, videoLength, camera, fileDate, fileCopies, folderPath");
    Rejects("""{"sort":"fileSize","direction":"sideways"}""", "direction", "asc, desc");
  }

  private static async Task SmartAlbumsKeepAndValidateFileSortsAndDirectionsAsync()
  {
    using var intentLibrary = new IntentTestLibrary();
    var created = intentLibrary.Run("albums.create", new { name = "By Camera", kind = "smart", groupBy = "none", sort = "camera", direction = "desc" }, surface: "albums");
    var albumId = created.Created["albumId"]!.GetValue<string>();
    Require(intentLibrary.Scalar<string>("SELECT group_by || '|' || sort || '|' || sort_direction FROM albums WHERE id = $id;", ("$id", albumId)) == "none|camera|desc",
        "Smart album persists groupBy none, file sort camera, and direction desc.");

    intentLibrary.Fails("albums.create", new { name = "Bad1", kind = "smart", groupBy = "date", sort = "camera" }, null, "payload.groupBy", surface: "albums");
    intentLibrary.Fails("albums.create", new { name = "Bad2", kind = "smart", groupBy = "none", sort = "new" }, null, "payload.sort", surface: "albums");
    intentLibrary.Fails("albums.create", new { name = "Bad3", kind = "smart", groupBy = "none" }, null, "payload.sort", surface: "albums");
    intentLibrary.Fails("albums.create", new { name = "Bad4", kind = "smart", sort = "camera", direction = "up" }, null, "payload.direction", surface: "albums");

    intentLibrary.Fails("albums.update", new { groupBy = "date" }, new[] { albumId }, "payload.groupBy", surface: "albums");
    intentLibrary.Fails("albums.update", new { sort = "new" }, new[] { albumId }, "payload.sort", surface: "albums");
    intentLibrary.Run("albums.update", new { sort = "fileSize", direction = "asc" }, new[] { albumId }, surface: "albums");
    Require(intentLibrary.Scalar<string>("SELECT group_by || '|' || sort || '|' || sort_direction FROM albums WHERE id = $id;", ("$id", albumId)) == "none|fileSize|asc",
        "Smart album update keeps groupBy none and updates file sort and direction.");

    // Verify GET /api/app/albums serialization through LibraryQueries.AlbumsAsync.
    await using var viewLibrary = new LibraryViewTestLibrary();
    var item = viewLibrary.AddItem("al1", "2024/a.jpg", "2024-01-01T10:00:00");
    var targets = new TestIntentTargets();
    var identity = new TestIdentityOperations { Targets = targets };
    var intent = new IntentService(viewLibrary.DatabasePath, new IntentServices(targets, identity, new TestItemEvents(), new TestEvidence()));
    var makeSmart = intent.Execute(new IntentCommandRequest(
        "albums.create",
        Array.Empty<string>(),
        JsonDocument.Parse("""{"name":"Camera Smart","kind":"smart","groupBy":"none","sort":"camera","direction":"desc"}""").RootElement,
        "albums",
        null,
        null,
        null,
        null,
        null,
        IntentActor.User));
    var feed = await viewLibrary.StartFeedAsync();
    var queries = Queries(viewLibrary, feed);
    var albumsJson = JsonNode.Parse(await queries.AlbumsAsync(CancellationToken.None))!;
    var album = albumsJson["albums"]!.AsArray().Single(entry => entry!["id"]!.GetValue<string>() == makeSmart.Created["albumId"]!.GetValue<string>())!;
    Require(album["groupBy"]!.GetValue<string>() == "none"
        && album["sort"]!.GetValue<string>() == "camera"
        && album["direction"]!.GetValue<string>() == "desc"
        && album["itemCount"]!.GetValue<int>() == 1,
        $"Albums endpoint must read back groupBy none, sort camera, and direction desc: {album.ToJsonString()} ({item.Ordinal}).");
  }

  private static (string Id, int Ordinal)[] SeedTwelveItems(LibraryViewTestLibrary library)
  {
    var specs = new (string Key, string Path, string? Captured, string Mime, string Format, long Size, long Mtime, int? W, int? H, int? Orientation, int QuarterTurns, double? Duration, string? Make, string? Model, string? Folder, string? FileName, string FirstSeen)[]
    {
      ("fs01", "root_a.jpg", "2022-01-01T10:00:00", "image/jpeg", "jpg", 500_000, 638000000100000000, 4000, 3000, 1, 0, null, "Canon", "EOS R5", "", "IMG_010", "2026-01-05T10:00:00Z"),
      ("fs02", "2020/shown_alt.jpg", "2022-01-02T10:00:00", "image/jpeg", "jpg", 100_000, 638000000010000000, 4000, 3000, 1, 1, null, "Canon", "EOS R5", "2020", "IMG_010", "2026-01-02T10:00:00Z"),
      ("fs03", "2020/copies.heic", "2022-01-03T10:00:00", "image/heic", "heic", 500_000, 638000000200000000, 3000, 4000, 1, 0, null, "Apple", "iPhone 14", "2020", "IMG_003", "2026-01-04T10:00:00Z"),
      ("fs04", "2020/vid_long.mp4", "2022-01-04T10:00:00", "video/mp4", "mp4", 9_000_000, 638000000300000000, 1920, 1080, 1, 0, 45.5, "Sony", null, "2020/Clips", "VID_004", "2026-01-06T10:00:00Z"),
      ("fs05", "2021/photo_with_dur.png", "2022-01-05T10:00:00", "image/png", "png", 800_000, 638000000200000000, 2000, 1000, 1, 0, 12.0, null, "X100V", "2021", "IMG_005", "2026-01-05T10:00:00Z"),
      ("fs06", "2019/folder_top.jpg", "2022-01-06T10:00:00", "image/jpeg", "jpg", 1_200_000, 638000000400000000, 2000, 2000, 1, 0, null, "Nikon", "Z6", "2019", "IMG_006", "2026-01-03T10:00:00Z"),
      ("fs07", "2019/Rome/colosseum.cr2", "2022-01-07T10:00:00", "image/x-canon-cr2", "cr2", 25_000_000, 638000000500000000, 6000, 4000, 6, 0, null, "Canon", "EOS 40D", "2019/Rome", "IMG_007", "2026-01-07T10:00:00Z"),
      ("fs08", "2019 Trip/beach.webp", "2022-01-08T10:00:00", "image/webp", "webp", 300_000, 638000000600000000, 1000, 2000, 1, 0, null, "Apple", "iPhone 13", "2019 Trip", "IMG_008", "2026-01-08T10:00:00Z"),
      ("fs09", "2021/vid_tie_a.webm", "2022-01-09T10:00:00", "video/webm", "webm", 4_000_000, 638000000700000000, 1280, 720, 1, 0, 15.0, null, null, "2021", "VID_009", "2026-01-09T10:00:00Z"),
      ("fs10", "2021/vid_tie_b.mov", "2022-01-10T10:00:00", "video/quicktime", "mov", 4_000_000, 638000000700000000, 1280, 720, 1, 0, 15.0, null, null, "2021", "VID_010", "2026-01-09T10:00:00Z"),
      ("fs11", "2022/vid_no_dur.mp4", "2022-01-11T10:00:00", "video/mp4", "mp4", 600_000, 638000000800000000, null, null, null, 0, null, "Nikon", "D2H", "2022", "VID_011", "2026-01-10T10:00:00Z"),
      ("fs12", "2023/unresolved.gif", "2022-01-12T10:00:00", "image/gif", "gif", 200_000, 638000000900000000, 800, 600, 1, 0, null, null, null, null, null, "2026-01-11T10:00:00Z"),
    };

    var result = new (string Id, int Ordinal)[specs.Length];
    for (var i = 0; i < specs.Length; i++)
    {
      var s = specs[i];
      var added = library.AddItem(s.Key, s.Path, s.Captured, mimeType: s.Mime, durationSeconds: s.Duration);
      result[i] = added;
      library.Execute("""
          UPDATE minnex_items
          SET width = $w, height = $h, orientation = $ori, camera_make = $make, camera_model = $model,
              folder = $folder, file_name = $fileName, display_name = $displayName, created_at = $created
          WHERE id = $id;
          UPDATE file_copies
          SET file_format = $format, size = $size, modified_time = $mtime, first_seen_at = $firstSeen
          WHERE minnex_item_id = $id;
          UPDATE file_copy_revisions
          SET size = $size, modified_time = $mtime
          WHERE file_copy_id IN (SELECT id FROM file_copies WHERE minnex_item_id = $id);
          """,
          ("$w", s.W), ("$h", s.H), ("$ori", s.Orientation), ("$make", s.Make), ("$model", s.Model),
          ("$folder", s.Folder), ("$fileName", s.FileName), ("$displayName", s.FileName ?? string.Empty), ("$created", s.FirstSeen),
          ("$format", s.Format), ("$size", s.Size), ("$mtime", s.Mtime), ("$firstSeen", s.FirstSeen), ("$id", added.Id));

      if (s.QuarterTurns > 0)
      {
        library.Execute("""
            INSERT INTO file_copy_intent (file_copy_id, quarter_turns, turn_change_id)
            SELECT canonical_file_copy_id, $turns, 'chg_turn' FROM minnex_items WHERE id = $id;
            """, ("$turns", s.QuarterTurns), ("$id", added.Id));
      }
    }

    // Item 2 (index 1): attach a second non-canonical file copy whose active revision is the shown_revision_id
    // with the largest size (90_000_000) and newest mtime (638900000000000000), plus earlier first_seen_at.
    var item2 = result[1];
    library.Execute("""
        INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
        SELECT 'file_copy_fs02_alt', source_folder_id, '2020/shown_alt_2.jpg', '2020', 'shown_alt_2.jpg', 'jpg', $id, 'present', 90000000, 638900000000000000, 'rev_fs02_alt', '2025-12-01T00:00:00Z', '2026-01-01T00:00:00Z'
        FROM file_copies WHERE minnex_item_id = $id LIMIT 1;
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
        VALUES ('rev_fs02_alt', 'file_copy_fs02_alt', 1, 'active', 90000000, 638900000000000000, '2026-01-01T00:00:00Z');
        INSERT INTO file_copy_intent (file_copy_id, quarter_turns, turn_change_id)
        VALUES ('file_copy_fs02_alt', 1, 'chg_turn_alt');
        UPDATE minnex_items SET shown_revision_id = 'rev_fs02_alt', file_copy_count = 2 WHERE id = $id;
        """, ("$id", item2.Id));
    library.AddTiers("rev_fs02_alt");

    // Item 3 (index 2): add a motion_clip copy and a missing copy (file_copy_count = 3).
    var item3 = result[2];
    library.Execute("""
        INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, capture_role, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
        SELECT 'file_copy_fs03_clip', source_folder_id, '2020/copies.mov', '2020', 'copies.mov', 'mov', $id, 'present', 'motion_clip', 150000, 638000000200000000, NULL, '2026-01-04T10:00:00Z', '2026-01-04T10:00:00Z'
        FROM file_copies WHERE minnex_item_id = $id LIMIT 1;
        INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, capture_role, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
        SELECT 'file_copy_fs03_gone', source_folder_id, '2020/copies_gone.heic', '2020', 'copies_gone.heic', 'heic', $id, 'missing', NULL, 500000, 638000000200000000, NULL, '2026-01-04T10:00:00Z', '2026-01-04T10:00:00Z'
        FROM file_copies WHERE minnex_item_id = $id LIMIT 1;
        UPDATE minnex_items SET file_copy_count = 3 WHERE id = $id;
        """, ("$id", item3.Id));

    return result;
  }

  private static List<ItemExpectation> ReadExpectations(string databasePath)
  {
    using var connection = PipelineSqlite.OpenRead(databasePath);
    using var command = connection.CreateCommand();
    command.CommandText = $"""
        SELECT m.id, m.ordinal,
               (SELECT turn.quarter_turns FROM file_copy_intent AS turn WHERE turn.file_copy_id = shown.id),
               {FileSorts.AllSelect}
        FROM minnex_items AS m
        LEFT JOIN file_copy_revisions AS shown_revision ON shown_revision.id = m.shown_revision_id
        LEFT JOIN file_copies AS shown ON shown.id = COALESCE(shown_revision.file_copy_id, m.canonical_file_copy_id)
        WHERE m.state = 'active'
        ORDER BY m.ordinal;
        """;
    var list = new List<ItemExpectation>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      var quarterTurns = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
      var values = FileSorts.ReadAllValues(reader, 3, quarterTurns);
      list.Add(new ItemExpectation(
          reader.GetString(0),
          reader.GetInt32(1),
          values.FileSize,
          values.PixelSize,
          values.FileType,
          values.VideoLength,
          values.CameraMake,
          values.CameraModel,
          values.FileDate,
          values.FileCopies,
          values.FolderPath,
          values.FileName,
          values.DateAdded,
          values.AspectRatio));
    }

    return list;
  }

  private static int[] ExpectedOrder(IReadOnlyList<ItemExpectation> items, FileSort sort, bool reversed)
  {
    var list = items.ToList();
    list.Sort((a, b) => CompareExpectation(a, b, sort, reversed));
    return list.Select(item => item.Ordinal).ToArray();
  }

  private static int CompareExpectation(ItemExpectation a, ItemExpectation b, FileSort sort, bool reversed)
  {
    var aHas = HasExpectationValue(a, sort);
    var bHas = HasExpectationValue(b, sort);
    if (!aHas || !bHas)
    {
      if (aHas != bHas)
      {
        return aHas ? -1 : 1;
      }

      return CompareIdTie(a, b);
    }

    var cmp = sort switch
    {
      FileSort.FileSize => b.FileSize!.Value.CompareTo(a.FileSize!.Value),
      FileSort.PixelSize => b.PixelSize!.Value.CompareTo(a.PixelSize!.Value),
      FileSort.FileType => StringComparer.InvariantCulture.Compare(a.FileType, b.FileType),
      FileSort.VideoLength => b.VideoLength!.Value.CompareTo(a.VideoLength!.Value),
      FileSort.Camera => FileSorts.CompareCamera(a.CameraMake, a.CameraModel, b.CameraMake, b.CameraModel),
      FileSort.FileDate => b.FileDate!.Value.CompareTo(a.FileDate!.Value),
      FileSort.FileCopies => b.FileCopies!.Value.CompareTo(a.FileCopies!.Value),
      FileSort.FolderPath => FileSorts.CompareFolderPath(a.FolderPath!, b.FolderPath!),
      FileSort.FileName => StringComparer.InvariantCulture.Compare(a.FileName, b.FileName),
      FileSort.DateAdded => b.DateAdded!.Value.CompareTo(a.DateAdded!.Value),
      FileSort.AspectRatio => b.AspectRatio!.Value.CompareTo(a.AspectRatio!.Value),
      _ => throw new ArgumentOutOfRangeException(nameof(sort)),
    };
    if (reversed)
    {
      cmp = -cmp;
    }

    return cmp != 0 ? cmp : CompareIdTie(a, b);
  }

  private static bool HasExpectationValue(ItemExpectation item, FileSort sort) => sort switch
  {
    FileSort.FileSize => item.FileSize is not null,
    FileSort.PixelSize => item.PixelSize is not null,
    FileSort.FileType => item.FileType is not null,
    FileSort.VideoLength => item.VideoLength is not null,
    FileSort.Camera => item.CameraMake is not null || item.CameraModel is not null,
    FileSort.FileDate => item.FileDate is not null,
    FileSort.FileCopies => item.FileCopies is not null,
    FileSort.FolderPath => item.FolderPath is not null,
    FileSort.FileName => item.FileName is not null,
    FileSort.DateAdded => item.DateAdded is not null,
    FileSort.AspectRatio => item.AspectRatio is not null,
    _ => false,
  };

  private static int CompareIdTie(ItemExpectation a, ItemExpectation b)
  {
    var byId = LibraryItemRecords.IdOrder(a.Id).CompareTo(LibraryItemRecords.IdOrder(b.Id));
    return byId != 0 ? byId : a.Ordinal.CompareTo(b.Ordinal);
  }

  private static LibraryQueries Queries(LibraryViewTestLibrary library, LibraryFeed feed) =>
      new(library.DatabasePath, feed, new LibrarySearches(library.DatabasePath, feed, null, null, null));

  private static LibraryQueryRequest Parse(string json)
  {
    using var document = JsonDocument.Parse(json);
    return LibraryQueryRequest.Parse(document.RootElement);
  }

  private static int[] MembersOf(LibraryGridIndex index) =>
      LibraryGridIndex.Values(index.Columns.First(column => column.Name == "members")).Select(value => (int)value).ToArray();

  private static void VerifyGroupSections(LibraryGridIndex index, string label)
  {
    var groups = index.Header["sections"]!["groups"]!.AsArray();
    var tileCount = index.Header["tileCount"]!.GetValue<int>();
    var memberCount = index.Header["memberCount"]!.GetValue<int>();
    Require(groups.Count > 0, $"{label}: expected at least one group section.");
    var nextTile = 0;
    var itemSum = 0;
    foreach (var entry in groups)
    {
      var firstTile = entry!["firstTile"]!.GetValue<int>();
      var tiles = entry["tileCount"]!.GetValue<int>();
      var items = entry["itemCount"]!.GetValue<int>();
      var text = entry["label"]?.GetValue<string>();
      Require(firstTile == nextTile && tiles > 0 && items >= tiles && !string.IsNullOrWhiteSpace(text),
          $"{label}: invalid section {entry.ToJsonString()}.");
      nextTile += tiles;
      itemSum += items;
    }

    Require(nextTile == tileCount && itemSum == memberCount,
        $"{label}: sections covered {nextTile}/{tileCount} tiles and {itemSum}/{memberCount} items.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  private sealed class FixedStackRowSource : ILibraryRowSource
  {
    private readonly IReadOnlyDictionary<int, (int StackId, float CoverScore)> stacks;

    public FixedStackRowSource(IReadOnlyDictionary<int, (int StackId, float CoverScore)> stacks) => this.stacks = stacks;

    public void Fill(LibraryRowBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
    {
      foreach (var item in items)
      {
        if (stacks.TryGetValue(item.Ordinal, out var stack))
        {
          batch.Stacks[item.Ordinal] = stack;
        }
      }
    }
  }
}
