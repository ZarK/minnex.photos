using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The library feed against real library records: the view it builds (tiles, capture order, the
/// Dates, Folders, Imports and Export values, list rows), the changes it applies (publications, new
/// minnex items, user intent, merges, imports that end), and the saved view it opens again.
/// </summary>
internal static class LibraryFeedTests
{
  public static async Task RunAsync()
  {
    await BuildsTheViewFromTheLibraryRecordsAsync();
    await TilesFollowTheTileRulesAsync();
    await PublishedChangesReachTheViewAsync();
    await NoticesNewItemsAndUserIntentWithoutPublicationsAsync();
    await AnnouncesAChangeSetOnceWhenTheDispatcherPublishesItAsync();
    await ListsAFewChangedItemsAndCountsManyAsync();
    await NamesOnlyTheDimensionsWhoseValuesChangedAsync();
    await AnnouncesOnlyTheChangedItemsOfARefreshAfterAJobAsync();
    await RemovesMergedMinnexItemsAsync();
    await OpensTheSavedViewAndRebuildsAStaleOneAsync();
    await RebuildsAfterAStopWithoutSavingAsync();
    await AViewNotSavedAtItsEndShowsNoPhotoClearerThanTheLibrarySaysAsync();
    await AViewNotSavedAtItsEndIsNotUsedWhenManyPhotosChangedAsync();
    await EveryWriteNamesTheDimensionsWhoseValuesItChangedAsync();
    await AChangeOfWhichPhotosAValueHoldsNamesItsDimensionWithoutMovingItsTreeStampAsync();
    await FileSortLoadsBetweenChunksDuringDirtyRestartRebuildAndSurvivesSwapAsync();
  }

  private static async Task BuildsTheViewFromTheLibraryRecordsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var timed = library.AddItem("a1", "2024/Summer/IMG_1.jpg", "2024-07-14T10:30:05", latitude: 59.9, longitude: 10.7, aspectRatio: 0.75);
    var dateOnly = library.AddItem("a2", "2024/Summer/IMG_2.jpg", "2024-07-14T00:00:00", "date");
    var month = library.AddItem("a3", "2023/05/scan.jpg", "2023-05-01T00:00:00", "month");
    var undated = library.AddItem("a4", "misc/old.png", capturedAt: null);
    var video = library.AddItem("a5", "2024/clip.mov", "2024-07-15T08:00:00", mimeType: "video/quicktime", durationSeconds: 12.5);
    var feed = await library.StartFeedAsync();
    var view = feed.View;

    Require(view.Index.ItemCount == 5, $"Every minnex item with tiers is a tile, got {view.Index.ItemCount}.");
    Require(view.Index.LeavesOf(timed.Ordinal, "date").SequenceEqual(new[] { "date:2024-07-14" }), "A timed item holds its day in Dates.");
    Require(view.Index.LeavesOf(dateOnly.Ordinal, "date").SequenceEqual(new[] { "date:2024-07-14" }), "A date-only item holds its day.");
    Require(view.Index.LeavesOf(month.Ordinal, "date").SequenceEqual(new[] { "date:2023-05~" }), "A month-precision date sits under its month as Day not known.");
    Require(view.Index.LeavesOf(undated.Ordinal, "date").SequenceEqual(new[] { DateFacet.NoDateId }), "An undated item holds No date.");
    Require(view.Index.LeavesOf(timed.Ordinal, "export").SequenceEqual(new[] { ExportFacetSource.InId }), "An item not left out is in the export.");
    Require(view.Index.LeavesOf(timed.Ordinal, "import").SequenceEqual(new[] { ImportFacetSource.NodeId(LibraryViewTestLibrary.JobId) }), "An item holds the import that found it.");
    var folder = view.Index.LeavesOf(timed.Ordinal, "folder").Single();
    var path = view.Index.PathTo("folder", folder).Select(node => node.Label).ToArray();
    Require(path.Length == 3 && path[1] == "2024" && path[2] == "Summer", $"Folders hold the source folder, then each folder of the path, got {string.Join(" / ", path)}.");
    Require(view.Index.LeavesOf(undated.Ordinal, "folder").Single() == view.Index.PathTo("folder", view.Index.LeavesOf(undated.Ordinal, "folder").Single()).Last().Id, "Every item holds its deepest folder.");

    // Newest first: the video (15 July), then the date-only item after every timed item of its day, then the timed one; undated last.
    var result = new LibraryQueryEngine(view.Index).Query(LibraryQuery.Library);
    var order = result.Members.ToArray();
    Require(order.SequenceEqual(new[] { video.Ordinal, dateOnly.Ordinal, timed.Ordinal, month.Ordinal, undated.Ordinal }), $"Capture order follows the effective time, got {string.Join(",", order)}.");

    var rows = view.Rows;
    Require(rows.AspectOf(timed.Ordinal) == 750, $"The row keeps the upright aspect ratio × 1,000, got {rows.AspectOf(timed.Ordinal)}.");
    Require(rows.PrecisionOf(dateOnly.Ordinal) == CapturePrecisionCodes.Date && rows.PrecisionOf(month.Ordinal) == CapturePrecisionCodes.Month, "The row keeps the capture precision.");
    Require(rows.RoughLabels.Contains("month:2023-05"), "A month-precision date has a rough label.");
    Require((rows.FlagsOf(video.Ordinal) & (TileFlags.Video | TileFlags.Motion)) == (TileFlags.Video | TileFlags.Motion), "A video's row is flagged video and motion.");
    Require(rows.TryLocation(timed.Ordinal, out var latitude, out var longitude) && Math.Abs(latitude - 59.9) < 1e-4 && Math.Abs(longitude - 10.7) < 1e-4, "The row keeps the camera's position.");
    Require((rows.FlagsOf(timed.Ordinal) & TileFlags.HasLocation) != 0 && rows.LocationSourceOf(timed.Ordinal) == LocationSourceCodes.Camera, "A GPS position is the camera's.");
    Require(!rows.TryLocation(undated.Ordinal, out _, out _), "An item without a position has none in its row.");
    Require(rows.CopiesOf(timed.Ordinal) == 1, "One file copy counts one.");
  }

  private static async Task TilesFollowTheTileRulesAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var shown = library.AddItem("t1", "a.jpg", "2024-01-01T10:00:00");
    var waiting = library.AddItem("t2", "b.jpg", "2024-01-02T10:00:00", tiers: false);
    var missing = library.AddItem("t3", "c.jpg", "2024-01-03T10:00:00");
    var missingWithIntent = library.AddItem("t4", "d.jpg", "2024-01-04T10:00:00");
    library.Execute("UPDATE jobs SET enabled_stages = '[\"discovery\",\"generate_thumbnails\"]', state = 'running' WHERE id = $id;", ("$id", LibraryViewTestLibrary.JobId));
    library.Execute("UPDATE minnex_items SET all_copies_missing = 1 WHERE id IN ($a, $b);", ("$a", missing.Id), ("$b", missingWithIntent.Id));
    library.Execute("UPDATE minnex_items SET has_user_intent = 1 WHERE id = $id;", ("$id", missingWithIntent.Id));
    var feed = await library.StartFeedAsync();
    Require(feed.View.Index.ContainsItem(shown.Ordinal), "An item with tiers is a tile.");
    Require(!feed.View.Index.ContainsItem(waiting.Ordinal), "An item whose thumbnails a running import still makes is not a tile yet.");
    Require(!feed.View.Index.ContainsItem(missing.Ordinal), "An item whose file copies are all missing is not a tile.");
    Require(feed.View.Index.ContainsItem(missingWithIntent.Ordinal), "An item whose copies are missing but that carries user intent stays a tile.");

    // Paused, or stopped before the item's tiers: the item still waits out of sight, as only photos that came in
    // whole show.
    library.Execute("UPDATE jobs SET state = 'paused' WHERE id = $id;", ("$id", LibraryViewTestLibrary.JobId));
    feed.Publish(new LibraryChange(new[] { waiting.Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(!feed.View.Index.ContainsItem(waiting.Ordinal), "An item a paused import has not finished is not a tile.");
    // Its thumbnail work was never done: the job stopped with the item's thumbnail task still ready.
    library.Execute(
        """
        INSERT INTO job_subtasks (id, job_id, stage_id, display_name, created_at)
        VALUES ('subtask_' || $job || '_generate_thumbnails', $job, 'generate_thumbnails', 'Generate Thumbnails', '2026-01-01T00:00:00.000Z');
        INSERT INTO job_subtask_items (id, subtask_id, job_id, minnex_item_id, state, created_at, discovered_file_id)
        SELECT 'item_waiting', 'subtask_' || $job || '_generate_thumbnails', $job, $item, 'ready', '2026-01-01T00:00:00.000Z', d.id
        FROM discovered_files AS d JOIN file_copies AS c ON c.id = d.file_copy_id WHERE c.minnex_item_id = $item;
        """,
        ("$job", LibraryViewTestLibrary.JobId), ("$item", waiting.Id));
    library.Execute("UPDATE jobs SET state = 'completed_with_errors' WHERE id = $id;", ("$id", LibraryViewTestLibrary.JobId));
    feed.Publish(new LibraryChange(new[] { waiting.Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(!feed.View.Index.ContainsItem(waiting.Ordinal), "An item a stopped import did not finish is not a tile.");

    // The thumbnail work ends without tiers (it failed): the item shows without them.
    library.Execute("UPDATE job_subtask_items SET state = 'failed' WHERE id = 'item_waiting';");
    feed.Publish(new LibraryChange(new[] { waiting.Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(feed.View.Index.ContainsItem(waiting.Ordinal), "An item whose thumbnail work is over is a tile.");

    library.Execute("UPDATE minnex_items SET state = 'deleted' WHERE id = $id;", ("$id", shown.Id));
    feed.Publish(new LibraryChange(new[] { shown.Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(!feed.View.Index.ContainsItem(shown.Ordinal), "A deleted minnex item leaves the grid.");
  }

  private static async Task PublishedChangesReachTheViewAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var item = library.AddItem("p1", "2020/x.jpg", "2020-03-01T09:00:00");
    var feed = await library.StartFeedAsync();
    var cursor = library.Events.Cursor;

    library.Execute("UPDATE minnex_items SET captured_at = '2021-06-02T12:00:00' WHERE id = $id;", ("$id", item.Id));
    library.Execute("INSERT INTO item_export_intent (minnex_item_id, change_id) VALUES ($id, 'change_test');", ("$id", item.Id));
    feed.Publish(new LibraryChange(new[] { item.Id }, LibraryChangeCause.Sweep, new[] { "date" }));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(feed.View.Index.LeavesOf(item.Ordinal, "date").SequenceEqual(new[] { "date:2021-06-02" }), "A published date change moves the item in Dates.");
    Require(feed.View.Index.LeavesOf(item.Ordinal, "export").SequenceEqual(new[] { ExportFacetSource.InId }), "A change that names only Dates leaves the other dimensions as they were.");
    Require((feed.View.Rows.FlagsOf(item.Ordinal) & TileFlags.LeftOut) != 0, "The row is refreshed with every change.");

    feed.Publish(new LibraryChange(new[] { item.Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(feed.View.Index.LeavesOf(item.Ordinal, "export").SequenceEqual(new[] { ExportFacetSource.LeftOutId }), "A change of every dimension refreshes Excluded.");

    var changed = library.Events.Read(cursor, 100).Events.Where(entry => entry.Name == LibraryEventNames.Changed).ToArray();
    Require(changed.Length >= 2, "Each applied cycle announces library.changed.");
    Require(changed.Any(entry => entry.Payload["minnexItemIds"]!.AsArray().Any(id => id!.GetValue<string>() == item.Id)), "library.changed names the changed minnex item.");
    Require(changed.Any(entry => entry.Payload["causes"]!.AsArray().Any(cause => cause!.GetValue<string>() == "sweep")), "library.changed names the cause.");
    Require(changed.Any(entry => entry.Payload["dimensions"]!.AsArray().Any(dimension => dimension!.GetValue<string>() == "date")), "library.changed names the dimensions the change touched.");
  }

  private static async Task NoticesNewItemsAndUserIntentWithoutPublicationsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    library.AddItem("n1", "a.jpg", "2022-01-01T10:00:00");
    var feed = await library.StartFeedAsync();
    var fresh = library.AddItem("n2", "b.jpg", "2022-02-02T10:00:00");
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(feed.View.Index.ContainsItem(fresh.Ordinal), "A minnex item created without a publication is found by its ordinal.");

    var cursor = library.Events.Cursor;
    var intent = LibraryIdentityIntent.Create(library.DatabasePath, "host_test").Intent;
    var result = intent.Execute(new IntentCommandRequest("leaveOut", new[] { fresh.Id }, JsonDocument.Parse("{}").RootElement, "library_selection_bar", null, null, null, "trace_leave_out", null, IntentActor.User));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(feed.View.Index.LeavesOf(fresh.Ordinal, "export").SequenceEqual(new[] { ExportFacetSource.LeftOutId }), "A user intent change set refreshes its minnex items.");
    var applied = library.Events.Read(cursor, 100).Events.Where(entry => entry.Name == LibraryEventNames.IntentApplied).ToArray();
    Require(applied.Length == 1 && applied[0].Priority == "HIGH", "A change set is announced once as intent.applied, at high priority.");
    Require(applied[0].Payload["changeSetIds"]!.AsArray().Single()!.GetValue<string>() == result.ChangeSetId, "intent.applied names the change set.");
    Require(applied[0].Payload["logIds"]!.AsArray().Select(id => id!.GetValue<string>()).SequenceEqual(result.LogIds), "intent.applied names the log entries.");
    Require(applied[0].Payload["derivations"]!.AsArray().Count == result.Derivations.Count, "intent.applied names the derivations the command queued.");
    Require(applied[0].TraceId == "trace_leave_out", "intent.applied carries the command's trace id.");
  }

  private static async Task AnnouncesAChangeSetOnceWhenTheDispatcherPublishesItAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var item = library.AddItem("o1", "a.jpg", "2022-01-01T10:00:00");
    var feed = await library.StartFeedAsync(options: LibraryViewTestLibrary.FastOptions with { FollowIntentChanges = false });
    var cursor = library.Events.Cursor;
    var intent = LibraryIdentityIntent.Create(library.DatabasePath, "host_test").Intent;
    var result = intent.Execute(new IntentCommandRequest("leaveOut", new[] { item.Id }, JsonDocument.Parse("{}").RootElement, "library_selection_bar", null, null, null, "trace_leave_out", null, IntentActor.User));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(library.Events.Read(cursor, 100).Events.Count == 0, "A feed that leaves the change log to the dispatcher neither refreshes nor announces a change set by itself.");
    Require(feed.View.Index.LeavesOf(item.Ordinal, "export").SequenceEqual(new[] { ExportFacetSource.InId }), "The item waits for the dispatcher's publication.");

    // The dispatcher's publication of a change set that runs no stage.
    feed.Publish(new LibraryChange(
        new[] { item.Id },
        LibraryChangeCause.Write,
        new[] { "export" },
        Applied: new IntentApplied(new[] { result.ChangeSetId! }, new[] { new IntentDerivationStatus("leaves:export", "published", Array.Empty<string>()) }, "leaveOut", Array.Empty<string>(), "trace_leave_out")));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(feed.View.Index.LeavesOf(item.Ordinal, "export").SequenceEqual(new[] { ExportFacetSource.LeftOutId }), "The publication refreshes the item.");
    var page = library.Events.Read(cursor, 100).Events;
    var applied = page.Where(entry => entry.Name == LibraryEventNames.IntentApplied).ToArray();
    var changed = page.Where(entry => entry.Name == LibraryEventNames.Changed).ToArray();
    Require(applied.Length == 1 && changed.Length == 1, $"One write is one intent.applied and one library.changed, got {applied.Length} and {changed.Length}.");
    var announced = applied[0].Payload;
    Require(
        applied[0].TraceId == "trace_leave_out" && announced["command"]!.GetValue<string>() == "leaveOut" && announced["personIds"]!.AsArray().Count == 0
            && Strings(announced["minnexItemIds"]).SequenceEqual(new[] { item.Id }) && announced["minnexItemCount"]!.GetValue<int>() == 1,
        "intent.applied names the command, the people, the minnex items and the write's trace id.");
    var change = changed[0].Payload;
    Require(
        change["scope"]!.GetValue<string>() == "items" && Strings(change["minnexItemIds"]).SequenceEqual(new[] { item.Id }) && change["minnexItemCount"]!.GetValue<int>() == 1
            && Strings(change["dimensions"]).SequenceEqual(new[] { "export" }) && Strings(change["causes"]).SequenceEqual(new[] { "write" }),
        $"library.changed names the item, the one dimension and the cause, got {change.ToJsonString()}.");
  }

  private static async Task ListsAFewChangedItemsAndCountsManyAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var items = Enumerable.Range(0, LibraryFeed.MaxListedItems + 1)
        .Select(index => library.AddItem(string.Create(CultureInfo.InvariantCulture, $"c{index:D3}"), string.Create(CultureInfo.InvariantCulture, $"many/{index}.jpg"), "2022-03-03T10:00:00"))
        .ToArray();
    var ids = items.Select(item => item.Id).ToArray();
    var feed = await library.StartFeedAsync();

    var cursor = library.Events.Cursor;
    foreach (var id in ids.Take(3))
    {
      library.Execute("UPDATE minnex_items SET captured_at = '2023-04-04T10:00:00' WHERE id = $id;", ("$id", id));
    }

    feed.Publish(new LibraryChange(ids.Take(3).ToArray(), LibraryChangeCause.Sweep));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var few = library.Events.Read(cursor, 100).Events.Single(entry => entry.Name == LibraryEventNames.Changed).Payload;
    Require(Strings(few["minnexItemIds"]).Order(StringComparer.Ordinal).SequenceEqual(ids.Take(3).Order(StringComparer.Ordinal)) && few["minnexItemCount"]!.GetValue<int>() == 3, "A few changed items are listed and counted.");
    var dimensions = Strings(few["dimensions"]);
    Require(dimensions.SequenceEqual(new[] { "date" }), $"A change of every dimension names the dimensions whose values the sources changed, got {string.Join(",", dimensions)}.");

    cursor = library.Events.Cursor;
    feed.Publish(new LibraryChange(ids, LibraryChangeCause.Sweep, new[] { "date" }));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var many = library.Events.Read(cursor, 100).Events.Single(entry => entry.Name == LibraryEventNames.Changed).Payload;
    Require(
        many["scope"]!.GetValue<string>() == "items" && many["minnexItemIds"]!.AsArray().Count == 0 && many["minnexItemCount"]!.GetValue<int>() == ids.Length
            && Strings(many["dimensions"]).SequenceEqual(new[] { "date" }),
        $"More changed items than are listed are only counted, got {many.ToJsonString()}.");

    // The feed that follows the change log itself lists at most so many log entries.
    cursor = library.Events.Cursor;
    var intent = LibraryIdentityIntent.Create(library.DatabasePath, "host_test").Intent;
    var result = intent.Execute(new IntentCommandRequest("leaveOut", ids, JsonDocument.Parse("{}").RootElement, "library_selection_bar", null, null, null, null, null, IntentActor.User));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var applied = library.Events.Read(cursor, 100).Events.Single(entry => entry.Name == LibraryEventNames.IntentApplied).Payload;
    Require(result.LogIds.Count > LibraryFeed.MaxListedLogIds, $"The test writes more log entries than are listed, got {result.LogIds.Count}.");
    Require(
        applied["logIds"]!.AsArray().Count == LibraryFeed.MaxListedLogIds && applied["logCount"]!.GetValue<int>() == result.LogIds.Count
            && applied["minnexItemIds"]!.AsArray().Count == 0 && applied["minnexItemCount"]!.GetValue<int>() == ids.Length,
        "intent.applied lists at most so many log entries and minnex items, and counts them all.");
  }

  /// <summary>
  /// A write refreshes every source of its items, and most give the values the items had: library.changed names only
  /// the dimensions whose values changed, so a page that follows other dimensions is not refreshed for it.
  /// </summary>
  private static async Task NamesOnlyTheDimensionsWhoseValuesChangedAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var item = library.AddItem("d1", "2020/x.jpg", "2020-03-01T09:00:00");
    var other = library.AddItem("d2", "2020/y.jpg", "2020-03-02T09:00:00");
    var feed = await library.StartFeedAsync();

    var cursor = library.Events.Cursor;
    feed.Publish(new LibraryChange(new[] { item.Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var same = library.Events.Read(cursor, 100).Events.Single(entry => entry.Name == LibraryEventNames.Changed).Payload;
    Require(Strings(same["minnexItemIds"]).SequenceEqual(new[] { item.Id }) && Strings(same["dimensions"]).Length == 0, $"A write whose items keep every value names the items and no dimension, got {same.ToJsonString()}.");

    cursor = library.Events.Cursor;
    library.Execute("INSERT INTO item_export_intent (minnex_item_id, change_id) VALUES ($id, 'change_test');", ("$id", item.Id));
    feed.Publish(new LibraryChange(new[] { item.Id, other.Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var leftOut = library.Events.Read(cursor, 100).Events.Single(entry => entry.Name == LibraryEventNames.Changed).Payload;
    Require(Strings(leftOut["dimensions"]).SequenceEqual(new[] { "export" }), $"Leaving a photo out of the export names Export alone, got {leftOut.ToJsonString()}.");
    Require(feed.View.Index.LeavesOf(item.Ordinal, "export").SequenceEqual(new[] { ExportFacetSource.LeftOutId }), "The item holds its new value.");

    cursor = library.Events.Cursor;
    feed.Publish(new LibraryChange(new[] { item.Id }, LibraryChangeCause.Sweep, new[] { "date" }));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var named = library.Events.Read(cursor, 100).Events.Single(entry => entry.Name == LibraryEventNames.Changed).Payload;
    Require(Strings(named["dimensions"]).SequenceEqual(new[] { "date" }), "A dimension its publisher names is named, as the publisher knows what it wrote.");
  }

  /// <summary>
  /// The refresh after a job the engine asked for (days and trips again for thousands of photos, whose stages
  /// announce what they change) announces only the items whose values changed and counts them, never the library.
  /// </summary>
  private static async Task AnnouncesOnlyTheChangedItemsOfARefreshAfterAJobAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var items = Enumerable.Range(0, 12)
        .Select(index => library.AddItem(string.Create(CultureInfo.InvariantCulture, $"j{index:D2}"), string.Create(CultureInfo.InvariantCulture, $"job/{index}.jpg"), "2022-05-05T10:00:00"))
        .ToArray();
    var ids = items.Select(item => item.Id).ToArray();
    var feed = await library.StartFeedAsync();

    var cursor = library.Events.Cursor;
    feed.Publish(new LibraryChange(ids, LibraryChangeCause.Sweep, Array.Empty<string>(), ChangedOnly: true));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(library.Events.Read(cursor, 100).Events.All(entry => entry.Name != LibraryEventNames.Changed), "A refresh after a job that changed none of its items announces nothing.");

    cursor = library.Events.Cursor;
    library.Execute("UPDATE minnex_items SET captured_at = '2022-06-06T10:00:00' WHERE id = $id;", ("$id", ids[4]));
    library.Execute("INSERT INTO item_export_intent (minnex_item_id, change_id) VALUES ($id, 'change_test');", ("$id", ids[7]));
    feed.Publish(new LibraryChange(ids, LibraryChangeCause.Sweep, Array.Empty<string>(), ChangedOnly: true));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var changed = library.Events.Read(cursor, 100).Events.Single(entry => entry.Name == LibraryEventNames.Changed).Payload;
    Require(
        changed["scope"]!.GetValue<string>() == "items" && Strings(changed["minnexItemIds"]).Order(StringComparer.Ordinal).SequenceEqual(new[] { ids[4], ids[7] }.Order(StringComparer.Ordinal))
            && changed["minnexItemCount"]!.GetValue<int>() == 2 && Strings(changed["causes"]).SequenceEqual(new[] { "sweep" }),
        $"Only the items whose capture order or row changed are announced, got {changed.ToJsonString()}.");
    Require((feed.View.Rows.FlagsOf(items[7].Ordinal) & TileFlags.LeftOut) != 0, "The refresh brings the rows up to date.");

    // Announced with a write in the same cycle, an item is announced whatever its refresh finds.
    cursor = library.Events.Cursor;
    feed.Publish(new LibraryChange(ids, LibraryChangeCause.Sweep, Array.Empty<string>(), ChangedOnly: true));
    feed.Publish(new LibraryChange(new[] { ids[0] }, LibraryChangeCause.Write, Array.Empty<string>()));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var announced = library.Events.Read(cursor, 100).Events.Where(entry => entry.Name == LibraryEventNames.Changed).Select(entry => entry.Payload).ToArray();
    Require(
        announced.Length >= 1 && announced.SelectMany(payload => Strings(payload["minnexItemIds"])).Distinct().SequenceEqual(new[] { ids[0] })
            && announced.All(payload => payload["minnexItemCount"]!.GetValue<int>() == 1),
        $"The write's item is announced and the unchanged ones are not, got {string.Join(" ", announced.Select(payload => payload.ToJsonString()))}.");
  }

  private static string[] Strings(JsonNode? node) => node!.AsArray().Select(value => value!.GetValue<string>()).ToArray();

  private static async Task RemovesMergedMinnexItemsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var survivor = library.AddItem("m1", "a.jpg", "2022-01-01T10:00:00");
    var retired = library.AddItem("m2", "copy/a.jpg", "2022-01-01T10:00:00");
    var feed = await library.StartFeedAsync();
    Require(feed.View.Index.ContainsItem(retired.Ordinal), "Both minnex items are tiles before the merge.");
    var service = new MinnexItemService(library.DatabasePath);
    var kept = service.Merge(survivor.Id, retired.Id, "test");
    Require(kept == survivor.Id, "The older minnex item survives.");
    feed.Publish(new LibraryChange(new[] { survivor.Id, retired.Id }, LibraryChangeCause.Sweep));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(!feed.View.Index.ContainsItem(retired.Ordinal), "The retired minnex item leaves the view by its id.");
    Require(feed.View.Index.ContainsItem(survivor.Ordinal) && feed.View.Rows.CopiesOf(survivor.Ordinal) == 2, "The surviving minnex item holds both file copies.");

    // A user join ("It is this photo") refreshes only the survivor id: the retired alias still leaves the view.
    var rejoined = library.AddItem("m3", "copy/a_edit.jpg", "2022-01-01T10:00:00");
    feed.Publish(new LibraryChange(new[] { rejoined.Id }, LibraryChangeCause.Import));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(feed.View.Index.ContainsItem(rejoined.Ordinal), "The split-off item is in the view before it joins.");
    service.Merge(survivor.Id, rejoined.Id, "user_join");
    feed.Publish(new LibraryChange(new[] { survivor.Id }, LibraryChangeCause.Write));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(!feed.View.Index.ContainsItem(rejoined.Ordinal), "The retired minnex item leaves the view when only the survivor is refreshed.");
    Require(feed.View.Rows.CopiesOf(survivor.Ordinal) == 3, "The surviving minnex item holds all three file copies.");
  }

  private static async Task OpensTheSavedViewAndRebuildsAStaleOneAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var item = library.AddItem("s1", "a.jpg", "2019-05-05T10:00:00");
    var rough = library.AddItem("s3", "old/scan.jpg", "1987-07-01T00:00:00", "month", latitude: 60.39, longitude: 5.32, mimeType: "video/mp4");
    var first = await library.StartFeedAsync();
    var lineage = first.View.Index.Lineage;
    var roughFlags = first.View.Rows.FlagsOf(rough.Ordinal);
    await first.StopAsync();

    var reopened = await library.StartFeedAsync();
    Require(reopened.View.Index.Lineage == lineage, "A cleanly saved view opens as it was, without a rebuild.");
    Require(reopened.View.Index.LeavesOf(item.Ordinal, "date").SequenceEqual(new[] { "date:2019-05-05" }) && reopened.View.Rows.AspectOf(item.Ordinal) == 1500, "The opened view holds the saved values and rows.");
    var rows = reopened.View.Rows;
    Require(rows.FlagsOf(rough.Ordinal) == roughFlags && (roughFlags & TileFlags.Video) != 0, "The opened rows keep their flags.");
    Require(rows.TryLocation(rough.Ordinal, out var latitude, out var longitude) && Math.Abs(latitude - 60.39) < 1e-4 && Math.Abs(longitude - 5.32) < 1e-4, "The opened rows keep their positions.");
    Require(rows.RoughLabelOf(rough.Ordinal) != 0 && rows.RoughLabels[rows.RoughLabelOf(rough.Ordinal) - 1] == "month:1987-07" && rows.PrecisionOf(rough.Ordinal) == CapturePrecisionCodes.Month, "The opened rows keep their rough-date labels.");
    Require(rows.SourceFolderOf(rough.Ordinal) != 0 && rows.SourceFolders.Count == 1, "The opened rows keep their source folders.");
    Require(new LibraryQueryEngine(reopened.View.Index).Query(LibraryQuery.Library).Members.SequenceEqual(new[] { item.Ordinal, rough.Ordinal }), "The opened view keeps the capture order.");
    await reopened.StopAsync();

    // Another process changes the library while the sidecar is stopped: the saved view is rebuilt.
    library.Execute("UPDATE minnex_items SET captured_at = '2018-01-01T08:00:00' WHERE id = $id;", ("$id", item.Id));
    var added = library.AddItem("s2", "b.jpg", "2018-02-02T10:00:00");
    var rebuilt = await library.StartFeedAsync();
    Require(rebuilt.View.Index.Lineage != lineage, "A view that no longer matches the library is rebuilt.");
    Require(rebuilt.View.Index.LeavesOf(item.Ordinal, "date").SequenceEqual(new[] { "date:2018-01-01" }) && rebuilt.View.Index.ContainsItem(added.Ordinal), "The rebuilt view holds the library as it is now.");
  }

  private static async Task RebuildsAfterAStopWithoutSavingAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var item = library.AddItem("d1", "a.jpg", "2017-05-05T10:00:00");
    var first = await library.StartFeedAsync();
    var lineage = first.View.Index.Lineage;
    await first.DisposeAsync();

    // A later session found the view marked as in use and not saved at its end.
    library.Execute("UPDATE minnex_items SET captured_at = '2016-01-01T08:00:00' WHERE id = $id;", ("$id", item.Id));
    using (var store = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={LibraryFeed.ViewPathFor(library.DatabasePath)};Pooling=False"))
    {
      store.Open();
      using var command = store.CreateCommand();
      command.CommandText = "UPDATE library_feed_state SET clean = 0;";
      command.ExecuteNonQuery();
    }

    var second = await library.StartFeedAsync();
    Require(second.View.Index.Lineage != lineage, "A view that was not saved at the end of its session is rebuilt.");
    Require(second.View.Index.LeavesOf(item.Ordinal, "date").SequenceEqual(new[] { "date:2016-01-01" }), "The rebuilt view holds the change it had missed.");
  }

  /// <summary>
  /// The engine was ended by force after photos became blurred, hidden or lost their check: the saved view answers while
  /// a new one is built, and from its first answer it blurs or leaves out those photos as the library's records say.
  /// </summary>
  private static async Task AViewNotSavedAtItsEndShowsNoPhotoClearerThanTheLibrarySaysAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var clear = library.AddItem("v1", "a.jpg", "2021-01-01T10:00:00");
    var flagged = library.AddItem("v2", "b.jpg", "2021-01-02T10:00:00");
    var hidden = library.AddItem("v3", "c.jpg", "2021-01-03T10:00:00");
    var withoutCheck = library.AddItem("v4", "d.jpg", "2021-01-04T10:00:00");
    var ofHiddenPerson = library.AddItem("v5", "e.jpg", "2021-01-05T10:00:00");
    library.MarkAllChecked();
    library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'seed', '2026-01-01T00:00:00.000Z'), ('sensitive.flagged', '\"blur\"', 'seed', '2026-01-01T00:00:00.000Z');");
    library.Execute("INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES ('person_view', 'Person', 0, 'active', 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');");
    library.Execute("INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, 'person_view', 1);", ("$id", ofHiddenPerson.Id));
    var build = new HeldBuild(clear.Ordinal);
    var first = await library.StartFeedAsync(SensitivitySources(build), new ILibraryRowSource[] { new SensitivityRowSource() });
    var lineage = first.View.Index.Lineage;
    var all = new[] { clear, flagged, hidden, withoutCheck, ofHiddenPerson };
    Require(Shown(first.View).SequenceEqual(all.Select(item => item.Ordinal)) && all.All(item => !Blurred(first.View, item.Ordinal)), "Every checked photo that is not sensitive shows and is drawn as it is.");
    await first.DisposeAsync();

    // What happened after the view was last saved: the check flagged a photo, the user hid a photo and a person, and a check was taken away.
    library.Execute("UPDATE item_sensitivity SET standard_state = 'blurred', strict_state = 'blurred', strictest_state = 'blurred', state = 'blurred' WHERE minnex_item_id = $id;", ("$id", flagged.Id));
    library.Execute("INSERT INTO sensitive_content_overrides (minnex_item_id, override_state, created_at, updated_at) VALUES ($id, 'sensitive', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');", ("$id", hidden.Id));
    library.Execute("UPDATE item_sensitivity SET override_state = 'sensitive', state = 'blurred', out_of_sight = 1 WHERE minnex_item_id = $id;", ("$id", hidden.Id));
    library.Execute("DELETE FROM item_sensitivity WHERE minnex_item_id = $id;", ("$id", withoutCheck.Id));
    library.Execute("UPDATE persons SET hidden = 1 WHERE id = 'person_view';");
    MarkNotSavedAtItsEnd(library);

    // The new view is held back, so the saved one answers.
    build.Hold();
    var second = await library.StartFeedAsync(SensitivitySources(build), new ILibraryRowSource[] { new SensitivityRowSource() }, current: false);
    var answering = second.View;
    Require(answering.Index.Lineage == lineage, "The saved view answers while the new one is built.");
    Require(Shown(answering).SequenceEqual(new[] { clear.Ordinal, flagged.Ordinal, hidden.Ordinal, withoutCheck.Ordinal }), $"The saved view leaves out the photo of the hidden person and keeps sensitive photos under Blur; it shows {string.Join(",", Shown(answering))}.");
    Require(Blurred(answering, flagged.Ordinal), "The saved view blurs the photo the check flagged after the view was saved.");
    Require(Blurred(answering, hidden.Ordinal), "The saved view blurs the photo marked sensitive under Blur.");
    Require(Blurred(answering, withoutCheck.Ordinal), "The saved view blurs the photo that has no check any more.");
    Require(!Blurred(answering, clear.Ordinal), "The saved view draws the photo that did not change as it is.");
    var queries = new LibraryQueries(library.DatabasePath, second, new LibrarySearches(library.DatabasePath, second, null, null, null));
    var grid = await queries.QueryAsync(LibraryQueryRequest.Library, CancellationToken.None, columns: new HashSet<string> { "members", "flags" });
    var gridFlags = LibraryGridIndex.Values(grid.Columns.Single(column => column.Name == "flags"));
    Require(gridFlags.Length == 4 && gridFlags.Count(flags => ((TileFlags)(uint)flags & TileFlags.Blurred) != 0) == 3, "The grid the engine answers with holds four photos, three of them blurred.");

    build.Release();
    await second.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    var rebuilt = second.View;
    Require(rebuilt.Index.Lineage != lineage, "The new view replaces the saved one.");
    Require(Shown(rebuilt).SequenceEqual(Shown(answering)) && Blurred(rebuilt, flagged.Ordinal) && Blurred(rebuilt, withoutCheck.Ordinal) && !Blurred(rebuilt, clear.Ordinal), "The new view shows and blurs the same photos.");
  }

  /// <summary>More photos changed than one refresh holds: the saved view is not used, and the view is built as a first one is.</summary>
  private static async Task AViewNotSavedAtItsEndIsNotUsedWhenManyPhotosChangedAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var options = LibraryViewTestLibrary.FastOptions with { RefreshChunk = 4 };
    var items = Enumerable.Range(0, 2 * options.BuildChunk)
        .Select(index => library.AddItem(string.Create(CultureInfo.InvariantCulture, $"w{index:D2}"), string.Create(CultureInfo.InvariantCulture, $"many/{index}.jpg"), "2021-02-02T10:00:00"))
        .ToArray();
    library.MarkAllChecked();
    library.Execute("INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'seed', '2026-01-01T00:00:00.000Z'), ('sensitive.flagged', '\"blur\"', 'seed', '2026-01-01T00:00:00.000Z');");
    var build = new HeldBuild(items[^1].Ordinal);
    var first = await library.StartFeedAsync(SensitivitySources(build), new ILibraryRowSource[] { new SensitivityRowSource() }, options);
    var lineage = first.View.Index.Lineage;
    Require(items.All(item => !Blurred(first.View, item.Ordinal)), "Every checked photo is drawn as it is.");
    await first.DisposeAsync();

    library.Execute("DELETE FROM item_sensitivity;");
    MarkNotSavedAtItsEnd(library);
    build.Hold();
    var second = await library.StartFeedAsync(SensitivitySources(build), new ILibraryRowSource[] { new SensitivityRowSource() }, options, current: false);
    var answering = second.View;
    Require(answering.Index.Lineage != lineage, "A saved view that shows more changed photos than one refresh holds does not answer.");
    Require(answering.Index.ItemCount > 0 && Shown(answering).All(ordinal => Blurred(answering, ordinal)), "The view that answers holds the photos built so far, each blurred.");
    build.Release();
    await second.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    Require(second.View.Index.ItemCount == items.Length && items.All(item => Blurred(second.View, item.Ordinal)), "The built view holds every photo, blurred.");
  }

  /// <summary>
  /// Every intent write kind, a sensitivity hide, a removed folder, and an undone import produce a library.changed
  /// event that names every dimension whose counts differ before and after; an album write sends library.changed.
  /// </summary>
  private static async Task EveryWriteNamesTheDimensionsWhoseValuesItChangedAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var primary = library.AddItem("w1", "2024/Trip/IMG_001.jpg", "2024-06-15T10:00:00", latitude: 59.91, longitude: 10.75);
    var other = library.AddItem("w2", "2024/Other/IMG_002.jpg", "2024-06-16T11:00:00");
    library.MarkAllChecked();

    var extraFacets = new IFacetSource[]
    {
      new AiFacetSource(new ImageReadingVocabularies(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => TagVocabulary.FromLabels(Array.Empty<string>())), new ReferenceStatisticsStore(), AiItemSignals.None, _ => null),
      new PersonFacetSource(),
      new PetFacetSource(),
      new PlaceFacetSource(),
      new HomeFacetSource(),
      new AppleHiddenFacetSource(),
    };
    var feed = await library.StartFeedAsync(extraFacets, new ILibraryRowSource[] { new SensitivityRowSource() }, LibraryViewTestLibrary.FastOptions with { FollowIntentChanges = false });
    var intent = LibraryIdentityIntent.Create(library.DatabasePath, "host_test").Intent;
    var registry = new InMemoryStageRegistry(Array.Empty<StageContract>(), new[] { PipelineReferenceStages.MinnexItemIdField });
    var jobs = new PipelineJobCreationService(library.DatabasePath, registry);
    var dispatcher = new IntentDerivationDispatcher(library.DatabasePath, intent, jobs, registry, () => { }, sink: feed);

    static Dictionary<string, Dictionary<string, int>> SnapshotCounts(FacetIndex index)
    {
      var map = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
      foreach (var dim in index.Dimensions)
      {
        var dimension = index.DimensionOf(dim.Key);
        if (dimension is null)
        {
          continue;
        }

        var nodes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in dimension.Nodes)
        {
          if (node.Handle == 0 || node.Removed)
          {
            continue;
          }

          var count = dimension.Subtree(node.Handle).Cardinality;
          if (count > 0)
          {
            nodes[node.Id] = count;
          }
        }

        map[dim.Key] = nodes;
      }

      return map;
    }

    static string[] DifferingDimensions(Dictionary<string, Dictionary<string, int>> before, Dictionary<string, Dictionary<string, int>> after)
    {
      var allKeys = before.Keys.Union(after.Keys, StringComparer.Ordinal);
      var changed = new List<string>();
      foreach (var key in allKeys)
      {
        before.TryGetValue(key, out var b);
        after.TryGetValue(key, out var a);
        b ??= new Dictionary<string, int>(StringComparer.Ordinal);
        a ??= new Dictionary<string, int>(StringComparer.Ordinal);
        if (b.Count != a.Count || b.Any(pair => !a.TryGetValue(pair.Key, out var av) || av != pair.Value))
        {
          changed.Add(key);
        }
      }

      return changed.Order(StringComparer.Ordinal).ToArray();
    }

    async Task AssertNamedAsync(string label, Func<Task> perform, bool requireChangedEvent = false)
    {
      var before = SnapshotCounts(feed.View.Index);
      var cursor = library.Events.Cursor;
      await perform();
      await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
      var after = SnapshotCounts(feed.View.Index);
      var expected = DifferingDimensions(before, after);
      var changedEvents = library.Events.Read(cursor, 200).Events.Where(entry => entry.Name == LibraryEventNames.Changed).ToArray();
      if (requireChangedEvent || expected.Length > 0)
      {
        Require(changedEvents.Length > 0, $"{label}: expected library.changed.");
      }

      var named = changedEvents.SelectMany(entry => Strings(entry.Payload["dimensions"])).ToHashSet(StringComparer.Ordinal);
      var missing = expected.Where(dim => !named.Contains(dim)).ToArray();
      Require(missing.Length == 0, $"{label}: dimensions whose counts changed [{string.Join(",", expected)}] must all be named in library.changed, got [{string.Join(",", named)}] (missing: [{string.Join(",", missing)}]).");
    }

    // Verify every IntentWriteKind constant is covered by the plan and routes cleanly through the feed.
    var allKinds = typeof(IntentWriteKind).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(field => (string)field.GetValue(null)!)
        .ToArray();
    Require(allKinds.Length > 0, "IntentWriteKind defines write kinds.");
    var testedKinds = new HashSet<string>(StringComparer.Ordinal);

    // 1. Export (leaveOut) -> real IntentService + IntentDerivationDispatcher -> LibraryFeed.
    testedKinds.Add(IntentWriteKind.Export);
    await AssertNamedAsync("Export", () =>
    {
      intent.Execute(new IntentCommandRequest("leaveOut", new[] { primary.Id }, JsonDocument.Parse("{}").RootElement, "photo_view", null, null, null, null, null, IntentActor.User));
      dispatcher.RunPass();
      return Task.CompletedTask;
    });

    // 2. CaptureTime -> updates captured_at and publishes planned leaves dimensions.
    testedKinds.Add(IntentWriteKind.CaptureTime);
    await AssertNamedAsync("CaptureTime", () =>
    {
      intent.Execute(new IntentCommandRequest("setCaptureTime", new[] { primary.Id }, JsonDocument.Parse("""{"at":"1999-05-12T10:00:00"}""").RootElement, "photo_view", null, null, null, null, null, IntentActor.User));
      library.Execute("UPDATE minnex_items SET captured_at = '1999-05-12T10:00:00' WHERE id = $id;", ("$id", primary.Id));
      dispatcher.RunPass();
      return Task.CompletedTask;
    });

    // 3. Album -> real IntentService + IntentDerivationDispatcher -> sends library.changed.
    testedKinds.Add(IntentWriteKind.Album);
    await AssertNamedAsync("Album", () =>
    {
      var created = intent.Execute(new IntentCommandRequest("albums.create", Array.Empty<string>(), JsonDocument.Parse($$"""{"name":"Fixed Test","kind":"fixed","minnexItemIds":["{{primary.Id}}"]}""").RootElement, "albums", null, null, null, null, null, IntentActor.User));
      var albumId = created.Created!["albumId"]!.GetValue<string>();
      intent.Execute(new IntentCommandRequest("albums.addItems", new[] { albumId }, JsonDocument.Parse($$"""{"minnexItemIds":["{{other.Id}}"]}""").RootElement, "albums", null, null, null, null, null, IntentActor.User));
      dispatcher.RunPass();
      return Task.CompletedTask;
    }, requireChangedEvent: true);

    // 4. Sensitivity job (Hide) -> updates item_sensitivity + publishes AiDimensions.Sensitive.
    testedKinds.Add(IntentWriteKind.Sensitivity);
    await AssertNamedAsync("Sensitivity Hide", () =>
    {
      library.Execute("INSERT INTO sensitive_content_overrides (minnex_item_id, override_state, created_at, updated_at) VALUES ($id, 'sensitive', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');", ("$id", other.Id));
      library.Execute("UPDATE item_sensitivity SET override_state = 'sensitive', state = 'blurred', out_of_sight = 1 WHERE minnex_item_id = $id;", ("$id", other.Id));
      feed.Publish(new LibraryChange(new[] { other.Id }, LibraryChangeCause.Write, new[] { AiDimensions.Sensitive }));
      return Task.CompletedTask;
    }, requireChangedEvent: true);

    // 5. FaceIntent / PersonHidden -> naming a person updates person counts and library.changed names "person".
    testedKinds.Add(IntentWriteKind.FaceIntent);
    testedKinds.Add(IntentWriteKind.PersonHidden);
    await AssertNamedAsync("FaceIntent & PersonHidden", () =>
    {
      library.Execute("INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES ('person_anna', 'Anna', 0, 'active', 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');");
      library.Execute("INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ($id, 'person_anna', 1);", ("$id", primary.Id));
      var dims = IntentDerivationPlan.Default.For(IntentWriteKind.FaceIntent)
          .Select(IntentDerivationRoutes.For)
          .Where(route => route is { Kind: DerivationRouteKind.Leaves })
          .Select(route => route!.Dimension!)
          .ToArray();
      feed.Publish(new LibraryChange(new[] { primary.Id }, LibraryChangeCause.Write, dims));
      return Task.CompletedTask;
    }, requireChangedEvent: true);

    // 6. Pets -> real pets.create + pets.addPhotos via IntentService + dispatcher -> library.changed names "pet".
    testedKinds.Add(IntentWriteKind.Pets);
    await AssertNamedAsync("Pets", () =>
    {
      var createdPet = intent.Execute(new IntentCommandRequest("pets.create", Array.Empty<string>(), JsonDocument.Parse("""{"name":"Rex","species":"dog"}""").RootElement, "people_page", null, null, null, null, null, IntentActor.User));
      var petId = createdPet.Created!["personId"]!.GetValue<string>();
      intent.Execute(new IntentCommandRequest("pets.addPhotos", new[] { primary.Id }, JsonDocument.Parse($$"""{"petId":"{{petId}}"}""").RootElement, "library_selection_bar", null, null, null, null, null, IntentActor.User));
      dispatcher.RunPass();
      return Task.CompletedTask;
    }, requireChangedEvent: true);

    // 6b. Scan -> real markScan via IntentService + dispatcher -> library.changed names detail, origin, source, tidy.
    testedKinds.Add(IntentWriteKind.Scan);
    await AssertNamedAsync("Scan", () =>
    {
      intent.Execute(new IntentCommandRequest("markScan", new[] { primary.Id }, JsonDocument.Parse("{}").RootElement, "photo_view", null, null, null, null, null, IntentActor.User));
      dispatcher.RunPass();
      return Task.CompletedTask;
    }, requireChangedEvent: true);

    // 7. Every remaining IntentWriteKind in IntentDerivations.cs: publish with its planned leaves dimensions.
    foreach (var kind in allKinds)
    {
      if (!testedKinds.Add(kind))
      {
        continue;
      }

      var derivations = IntentDerivationPlan.Default.For(kind);
      Require(derivations.Count > 0, $"IntentWriteKind.{kind} has derivations in IntentDerivationPlan.Default.");
      var leavesDims = derivations
          .Select(IntentDerivationRoutes.For)
          .Where(route => route is { Kind: DerivationRouteKind.Leaves })
          .Select(route => route!.Dimension!)
          .Distinct(StringComparer.Ordinal)
          .ToArray();
      await AssertNamedAsync($"IntentWriteKind.{kind}", () =>
      {
        if (leavesDims.Length > 0)
        {
          feed.Publish(new LibraryChange(new[] { primary.Id }, LibraryChangeCause.Write, leavesDims));
        }
        else
        {
          feed.Publish(new LibraryChange(new[] { primary.Id }, LibraryChangeCause.Write));
        }

        return Task.CompletedTask;
      });
    }

    Require(testedKinds.SetEquals(allKinds), "Every IntentWriteKind constant was checked.");

    // 8. Folder removed: marks photo gone / removes copy and publishes as FolderEndpoints does.
    var folderItem = library.AddItem("w3", "2024/RemovedFolder/IMG_003.jpg", "2024-08-01T10:00:00");
    library.MarkAllChecked();
    feed.Publish(new LibraryChange(new[] { folderItem.Id }, LibraryChangeCause.Import));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    await AssertNamedAsync("Folder removed", () =>
    {
      library.Execute("UPDATE minnex_items SET state = 'deleted' WHERE id = $id;", ("$id", folderItem.Id));
      feed.Publish(new LibraryChange(new[] { folderItem.Id }, LibraryChangeCause.Write));
      return Task.CompletedTask;
    }, requireChangedEvent: true);

    // 9. Import undone: real ImportUndo.Undo + publish as ImportUndo endpoint does.
    const string undoJobId = "job_undo_feed_test";
    var undoFile = LibraryTestRecords.AddFile(library.DatabasePath, undoJobId, library.SourceRoot, "2024/UndoBatch/IMG_004.jpg", "w4");
    library.Execute("UPDATE minnex_items SET captured_at = '2024-09-09T12:00:00', captured_at_precision = 'datetime', aspect_ratio = 1.5, mime_type = 'image/jpeg' WHERE id = $id;", ("$id", undoFile.MinnexItemId));
    library.AddTiers(undoFile.RevisionId);
    library.MarkAllChecked();
    feed.Publish(new LibraryChange(new[] { undoFile.MinnexItemId }, LibraryChangeCause.Import));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
    await AssertNamedAsync("Import undone", () =>
    {
      var undone = ImportUndo.Undo(library.DatabasePath, undoJobId, () => DateTimeOffset.Parse("2026-01-02T00:00:00Z", CultureInfo.InvariantCulture), new EngineDerivationRequests(library.DatabasePath));
      Require(undone is not null && undone.Value.Removed.Count > 0, "The import undo removes the imported photo.");
      feed.Publish(new LibraryChange(undone!.Value.Removed.Concat(undone.Value.GaveBack).ToArray(), LibraryChangeCause.Write));
      return Task.CompletedTask;
    }, requireChangedEvent: true);
  }

  /// <summary>
  /// Changing which photos a value holds (leaving a photo out of export) names its dimension in library.changed
  /// without moving its tree stamp.
  /// </summary>
  private static async Task AChangeOfWhichPhotosAValueHoldsNamesItsDimensionWithoutMovingItsTreeStampAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var first = library.AddItem("st1", "2024/a.jpg", "2024-03-01T10:00:00");
    library.AddItem("st2", "2024/b.jpg", "2024-03-02T10:00:00");
    var feed = await library.StartFeedAsync();

    var stampBefore = feed.View.Index.StampsOf("export").Tree;
    var cursor = library.Events.Cursor;
    var intent = LibraryIdentityIntent.Create(library.DatabasePath, "host_test").Intent;
    intent.Execute(new IntentCommandRequest("leaveOut", new[] { first.Id }, JsonDocument.Parse("{}").RootElement, "photo_view", null, null, null, null, null, IntentActor.User));
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));

    var changed = library.Events.Read(cursor, 100).Events.Where(entry => entry.Name == LibraryEventNames.Changed).ToArray();
    Require(changed.Length > 0, "Leaving a photo out announces library.changed.");
    var dimensions = changed.SelectMany(entry => Strings(entry.Payload["dimensions"])).ToHashSet(StringComparer.Ordinal);
    Require(dimensions.Contains("export"), $"library.changed must name 'export', got [{string.Join(",", dimensions)}].");
    Require(feed.View.Index.StampsOf("export").Tree == stampBefore, $"StampsOf('export').Tree must stay unchanged ({stampBefore}), got {feed.View.Index.StampsOf("export").Tree}.");
    Require(feed.View.Index.LeavesOf(first.Ordinal, "export").SequenceEqual(new[] { ExportFacetSource.LeftOutId }), "The photo moved to Excluded.");
  }

  /// <summary>
  /// On a dirty restart where a saved view answers while Build(null, token) rebuilds in chunks, EnsureFileSortAsync
  /// is serviced at the next chunk boundary without waiting for Build or Save to complete, and the rebuilt view
  /// inherits loaded file sort columns before swapping in.
  /// </summary>
  private static async Task FileSortLoadsBetweenChunksDuringDirtyRestartRebuildAndSurvivesSwapAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var options = LibraryViewTestLibrary.FastOptions with { BuildChunk = 4, FirstBuildChunk = 4 };
    var items = Enumerable.Range(0, 12)
        .Select(index => library.AddItem(
            string.Create(CultureInfo.InvariantCulture, $"fs{index:D2}"),
            string.Create(CultureInfo.InvariantCulture, $"sort/{index:D2}.jpg"),
            $"2024-05-{(index + 1):D2}T10:00:00"))
        .ToArray();
    for (var i = 0; i < items.Length; i++)
    {
      library.Execute(
          "UPDATE file_copy_revisions SET size = $size WHERE id = (SELECT shown_revision_id FROM minnex_items WHERE id = $id);",
          ("$size", (long)(i + 1) * 500_000L),
          ("$id", items[i].Id));
    }

    library.MarkAllChecked();
    var chunk1Hold = new ChunkGate(items[0].Ordinal);
    var chunk2Hold = new ChunkGate(items[4].Ordinal);
    var sources = new IFacetSource[] { new DateFacetSource(), chunk1Hold, chunk2Hold };
    var first = await library.StartFeedAsync(sources, Array.Empty<ILibraryRowSource>(), options);
    var lineage = first.View.Index.Lineage;
    await first.DisposeAsync();

    // Dirty restart: saved view loads immediately, while Build(null, token) rebuilds across 3 chunks.
    MarkNotSavedAtItsEnd(library);
    chunk1Hold.Hold();
    chunk2Hold.Hold();
    var second = await library.StartFeedAsync(sources, Array.Empty<ILibraryRowSource>(), options, current: false);
    try
    {
      Require(second.View.Index.Lineage == lineage, "The saved view answers while the rebuild runs.");
      Require(chunk1Hold.WaitUntilEntered(TimeSpan.FromSeconds(5)), "Rebuild entered chunk 1.");

      // Request FileSize sort while Build(null, token) is actively running and chunk 2 is still blocked.
      var clock = System.Diagnostics.Stopwatch.StartNew();
      var ensureTask = second.EnsureFileSortAsync(FileSort.FileSize, CancellationToken.None);
      chunk1Hold.Release();

      // Chunk 1 finishes and chunk 2's top-of-loop LoadPendingFileSorts services FileSize before chunk 2 blocks.
      var answeredView = await ensureTask.WaitAsync(TimeSpan.FromSeconds(2));
      clock.Stop();
      Require(answeredView.Index.Lineage == lineage, "EnsureFileSortAsync answered on the saved view before rebuild finished.");
      Require(answeredView.Index.HasFileSort(FileSort.FileSize), "FileSize column is loaded on the answering view.");
      Require(chunk2Hold.WaitUntilEntered(TimeSpan.FromSeconds(5)), "Rebuild is still paused inside chunk 2.");
      Require(second.View.Index.Lineage == lineage, "Saved view is still active while chunk 2 remains blocked.");

      var fileSizeRequest = LibraryQueryRequest.Library with { GroupBy = "none", Sort = "fileSize", Stacks = StackLevel.Photos };
      var queries = new LibraryQueries(library.DatabasePath, second, new LibrarySearches(library.DatabasePath, second, null, null, null));
      var duringRebuild = await queries.QueryAsync(
          fileSizeRequest,
          CancellationToken.None,
          columns: new HashSet<string> { "members" });
      var membersDuring = LibraryGridIndex.Values(duringRebuild.Columns.Single(column => column.Name == "members")).Select(value => (int)value).ToArray();
      var sectionLevel = duringRebuild.Header["sectionLevel"]?.GetValue<string>();
      Require(sectionLevel == "groups", $"Expected fileSize chapter groups during rebuild, got '{sectionLevel}'.");
      Require(membersDuring.SequenceEqual(items.Select(item => item.Ordinal).Reverse()), "FileSize query during rebuild returns items largest-first.");

      // Release chunk 2 so Build finishes and swaps view = rebuilt; rebuilt must inherit FileSize seamlessly.
      chunk2Hold.Release();
      await second.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30));
      Require(second.View.Index.Lineage != lineage, "Rebuilt view replaced the saved view.");
      Require(second.View.Index.HasFileSort(FileSort.FileSize), "Rebuilt view inherited loaded FileSize column before swapping in.");

      var afterSwap = await queries.QueryAsync(
          fileSizeRequest,
          CancellationToken.None,
          columns: new HashSet<string> { "members" });
      var membersAfter = LibraryGridIndex.Values(afterSwap.Columns.Single(column => column.Name == "members")).Select(value => (int)value).ToArray();
      Require(membersAfter.SequenceEqual(items.Select(item => item.Ordinal).Reverse()), "FileSize query after rebuild swap stays ordered largest-first.");
    }
    finally
    {
      chunk1Hold.Release();
      chunk2Hold.Release();
      await second.DisposeAsync();
    }
  }

  /// <summary>A facet source gate that signals when a target ordinal's chunk starts and holds until released.</summary>
  private sealed class ChunkGate : IFacetSource
  {
    private readonly int ordinal;
    private readonly ManualResetEventSlim entered = new(initialState: false);
    private readonly ManualResetEventSlim open = new(initialState: true);

    public ChunkGate(int ordinal) => this.ordinal = ordinal;

    public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = Array.Empty<FacetDimensionDefinition>();

    public void Hold()
    {
      entered.Reset();
      open.Reset();
    }

    public void Release() => open.Set();

    public bool WaitUntilEntered(TimeSpan timeout) => entered.Wait(timeout);

    public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
    {
      if (items.Any(item => item.Ordinal == ordinal))
      {
        entered.Set();
        open.Wait(cancellationToken);
      }
    }
  }

  private static IFacetSource[] SensitivitySources(HeldBuild build) => new IFacetSource[]
  {
    new AiFacetSource(new ImageReadingVocabularies(ImageVocabulary.LoadDefault(), SensitivePolicy.LoadDefault(), () => TagVocabulary.FromLabels(Array.Empty<string>())), new ReferenceStatisticsStore(), AiItemSignals.None, _ => null),
    new PersonFacetSource(),
    build,
  };

  /// <summary>The photos the Library shows with nothing asked for, by ordinal.</summary>
  private static int[] Shown(LibraryView view) => new LibraryQueryEngine(view.Index).ResultSet(LibraryQuery.Library).ToArray();

  private static bool Blurred(LibraryView view, int ordinal) => (view.Rows.FlagsOf(ordinal) & TileFlags.Blurred) != 0;

  /// <summary>The state a session leaves that was ended by force: the view marked as in use, not saved at the end.</summary>
  private static void MarkNotSavedAtItsEnd(LibraryViewTestLibrary library)
  {
    using var store = new SqliteConnection($"Data Source={LibraryFeed.ViewPathFor(library.DatabasePath)};Pooling=False");
    store.Open();
    using var command = store.CreateCommand();
    command.CommandText = "UPDATE library_feed_state SET clean = 0;";
    command.ExecuteNonQuery();
  }

  /// <summary>
  /// A facet source without values that, while held, does not answer for one photo: the build of a view waits at the
  /// chunk of that photo, and a refresh of other photos goes through.
  /// </summary>
  private sealed class HeldBuild : IFacetSource
  {
    private readonly int ordinal;
    private readonly ManualResetEventSlim open = new(initialState: true);

    public HeldBuild(int ordinal) => this.ordinal = ordinal;

    public IReadOnlyList<FacetDimensionDefinition> Dimensions { get; } = Array.Empty<FacetDimensionDefinition>();

    public void Hold() => open.Reset();

    public void Release() => open.Set();

    public void Fill(FacetIndexBatch batch, SqliteConnection connection, IReadOnlyList<FacetItem> items, CancellationToken cancellationToken)
    {
      if (items.Any(item => item.Ordinal == ordinal))
      {
        open.Wait(cancellationToken);
      }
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
