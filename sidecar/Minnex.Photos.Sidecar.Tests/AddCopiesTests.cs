using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// End-to-end tests for <c>minnexItems.addCopies</c>: merging into the oldest minnex item, recording
/// <c>same_photo</c> pair decisions, replacing <c>not_same_photo</c>, keeping decisions between added photos,
/// carrying and restoring user intent, sweep persistence, undo/redo (including after a partial split),
/// Live Photo capture-role preservation, later <c>splitFileCopy</c>, history/Activity lines, and all validation errors.
/// </summary>
internal static class AddCopiesTests
{
  public static async Task RunAsync()
  {
    await JoinOldestDecisionsIntentSweepsUndoRedoAsync();
    await SelectedNewerThanAddedUsesAddedAsSurvivorAsync();
    await TwoAddedPhotosDecisionRulesAndNotSamePhotoPreservedAsync();
    await UndoAfterPartialSplitAndLaterSplitReplacesSamePhotoAsync();
    await LivePhotoPairKeepsCaptureRolesThroughJoinAndUndoAsync();
    await ValidationErrorsAndMissingIdentityAsync();
    LegacyPairDecisionsSchemaMigratesToAllowSamePhoto();
    Console.WriteLine("AddCopiesTests passed.");
  }

  private static async Task JoinOldestDecisionsIntentSweepsUndoRedoAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var older = library.AddItem("sel", "2024/200000.jpg", "2024-06-15T12:00:00");
    var added = library.AddItem("add1", "2024/crop.jpg", "2024-06-15T12:01:00");
    var addedExtraCopy = AddCopyToItem(library, added.Id, "add2", "2024/crop-copy.jpg");
    var olderCopy = CopyIdOf(library, older.Id);
    var addedCopy1 = CopyIdOf(library, added.Id, "2024/crop.jpg");

    // Ensure strict ordering of created_at so older is unmistakably oldest.
    library.Execute("UPDATE minnex_items SET created_at = '2026-01-01T10:00:00.000Z' WHERE id = $id;", ("$id", older.Id));
    library.Execute("UPDATE minnex_items SET created_at = '2026-01-02T10:00:00.000Z' WHERE id = $id;", ("$id", added.Id));

    // Seed an earlier alias pointing to added so we prove undo points it back to added.
    const string earlierAlias = "minnex_item_earlier_alias_for_added";
    library.Execute(
        "INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at) VALUES ($alias, $target, '2026-01-02T11:00:00.000Z');",
        ("$alias", earlierAlias),
        ("$target", added.Id));

    // Seed an existing not_same_photo row between olderCopy and addedCopy1 with an old decided_at.
    var oldPair = OrderedPair(olderCopy, addedCopy1);
    const string oldDecidedAt = "2025-05-01T00:00:00.000Z";
    library.Execute(
        "INSERT INTO file_copy_pair_decisions (file_copy_a_id, file_copy_b_id, decision, reason, decided_at) VALUES ($a, $b, 'not_same_photo', 'old', $at);",
        ("$a", oldPair.A),
        ("$b", oldPair.B),
        ("$at", oldDecidedAt));

    var addedOrdinalBefore = Scalar<long>(library, "SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", added.Id));
    var addedCreatedBefore = Scalar<string>(library, "SELECT created_at FROM minnex_items WHERE id = $id;", ("$id", added.Id));
    library.MarkAllChecked();

    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    var http = sidecar.Http;

    // Give older a keyword and added a title + caption (both list and single-value intent).
    await PostIntentAsync(http, "addKeyword", new[] { older.Id }, new { word = "Summer" });
    await PostIntentAsync(http, "setTitle", new[] { added.Id }, new { text = "Oslo Bridge" });
    await PostIntentAsync(http, "setCaption", new[] { added.Id }, new { text = "Taken at noon" });

    var joined = await PostIntentAsync(http, "minnexItems.addCopies", new[] { older.Id }, new { minnexItemIds = new[] { added.Id } }, "distance_filter");
    var survivor = joined["created"]!["minnexItemId"]!.GetValue<string>();
    var joinChangeSetId = joined["changeSetId"]!.GetValue<string>();
    Require(survivor == older.Id, $"Older photo must survive; got {survivor}.");

    // 3 file copies on survivor, added retired as alias, earlier alias collapsed to survivor.
    Require(Scalar<long>(library, "SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $id;", ("$id", older.Id)) == 3, "Survivor holds all three file copies.");
    Require(Scalar<long>(library, "SELECT file_copy_count FROM minnex_items WHERE id = $id;", ("$id", older.Id)) == 3, "file_copy_count is 3.");
    Require(Scalar<long>(library, "SELECT COUNT(*) FROM minnex_items WHERE id = $id;", ("$id", added.Id)) == 0, "Added minnex item is retired.");
    Require(Scalar<string>(library, "SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = $id;", ("$id", added.Id)) == older.Id, "Added id resolves to survivor.");
    Require(Scalar<string>(library, "SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = $id;", ("$id", earlierAlias)) == older.Id, "Earlier alias collapsed to survivor.");

    // Two same_photo rows, and the replaced not_same_photo row got a newer decided_at.
    var pairRows = Rows(library, "SELECT file_copy_a_id || '|' || file_copy_b_id || '|' || decision FROM file_copy_pair_decisions ORDER BY 1;");
    var p2 = OrderedPair(olderCopy, addedExtraCopy);
    var expectedPairs = new[] { $"{oldPair.A}|{oldPair.B}|same_photo", $"{p2.A}|{p2.B}|same_photo" }.OrderBy(x => x, StringComparer.Ordinal).ToArray();
    Require(pairRows.SequenceEqual(expectedPairs), $"Expected two same_photo pairs; got [{string.Join(", ", pairRows)}].");
    var newDecidedAt = Scalar<string>(library, "SELECT decided_at FROM file_copy_pair_decisions WHERE file_copy_a_id = $a AND file_copy_b_id = $b;", ("$a", oldPair.A), ("$b", oldPair.B));
    Require(string.CompareOrdinal(newDecidedAt, oldDecidedAt) > 0, $"Replaced decision must update decided_at ({newDecidedAt} vs {oldDecidedAt}).");

    // Intent carried onto survivor.
    Require(Scalar<string>(library, "SELECT keyword FROM media_keywords WHERE minnex_item_id = $id AND source = 'user';", ("$id", older.Id)) == "Summer", "Selected photo keeps its keyword.");
    Require(Scalar<string>(library, "SELECT value FROM item_text_intent WHERE minnex_item_id = $id AND field = 'title';", ("$id", older.Id)) == "Oslo Bridge", "Survivor received added photo's title.");
    Require(Scalar<string>(library, "SELECT value FROM item_text_intent WHERE minnex_item_id = $id AND field = 'caption';", ("$id", older.Id)) == "Taken at noon", "Survivor received added photo's caption.");

    // Photo history and Activity show the join.
    var historyJoin = await GetJsonAsync(http, $"/api/app/minnex-items/{older.Id}/history?limit=20");
    var joinHistoryTexts = historyJoin["entries"]!.AsArray().Select(e => e!["text"]!.GetValue<string>()).ToArray();
    Require(joinHistoryTexts.Any(t => t.EndsWith("is the same photo", StringComparison.Ordinal)), $"History must show same_photo line: [{string.Join(" | ", joinHistoryTexts)}].");
    var activityJoin = await GetJsonAsync(http, "/api/app/intent/changes?limit=20");
    Require(activityJoin["changeSets"]!.AsArray().Any(e => e!["changeSetId"]?.GetValue<string>() == joinChangeSetId), "Activity must list the addCopies change set.");

    // Sweeps (detect_duplicates + CopySweep) keep all 3 file copies in one minnex item and keep the same_photo rows.
    await RunDetectDuplicatesAndCopySweepAsync(library);
    Require(Scalar<long>(library, "SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $id;", ("$id", older.Id)) == 3, "After sweeps, all 3 file copies stay in survivor.");
    Require(Rows(library, "SELECT file_copy_a_id || '|' || file_copy_b_id || '|' || decision FROM file_copy_pair_decisions ORDER BY 1;").SequenceEqual(expectedPairs), "After sweeps, same_photo rows stay.");

    // Undo restores both minnex items with original id, ordinal, created_at, file copies, aliases, decisions, and intent.
    var undone = await PostIntentAsync(http, "undo", Array.Empty<string>(), new { changeSetId = joinChangeSetId }, "distance_filter");
    var undoChangeSetId = undone["changeSetId"]!.GetValue<string>();
    Require(Scalar<long>(library, "SELECT COUNT(*) FROM minnex_items WHERE id = $id;", ("$id", added.Id)) == 1, "Undo restored added minnex item.");
    Require(Scalar<long>(library, "SELECT ordinal FROM minnex_items WHERE id = $id;", ("$id", added.Id)) == addedOrdinalBefore, "Undo restored original ordinal.");
    Require(Scalar<string>(library, "SELECT created_at FROM minnex_items WHERE id = $id;", ("$id", added.Id)) == addedCreatedBefore, "Undo restored original created_at.");
    Require(Scalar<long>(library, "SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $id;", ("$id", older.Id)) == 1, "Older item has its 1 copy again.");
    Require(Scalar<long>(library, "SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $id;", ("$id", added.Id)) == 2, "Added item has its 2 copies again.");
    Require(Scalar<long>(library, "SELECT COUNT(*) FROM minnex_item_aliases WHERE alias_id = $id;", ("$id", added.Id)) == 0, "Retired alias row deleted so added resolves to itself.");
    Require(Scalar<string>(library, "SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = $id;", ("$id", earlierAlias)) == added.Id, "Earlier alias points back to added item.");

    // same_photo rows gone and replaced not_same_photo row is back.
    var afterUndoPairs = Rows(library, "SELECT file_copy_a_id || '|' || file_copy_b_id || '|' || decision FROM file_copy_pair_decisions ORDER BY 1;");
    Require(afterUndoPairs.SequenceEqual(new[] { $"{oldPair.A}|{oldPair.B}|not_same_photo" }), $"Undo must restore replaced not_same_photo and remove new same_photo; got [{string.Join(", ", afterUndoPairs)}].");

    // Intent back on each original photo.
    Require(Scalar<string>(library, "SELECT keyword FROM media_keywords WHERE minnex_item_id = $id AND source = 'user';", ("$id", older.Id)) == "Summer", "Older item keeps keyword.");
    Require(Scalar<long>(library, "SELECT COUNT(*) FROM item_text_intent WHERE minnex_item_id = $id;", ("$id", older.Id)) == 0, "Carried title/caption removed from older item.");
    Require(Scalar<string>(library, "SELECT value FROM item_text_intent WHERE minnex_item_id = $id AND field = 'title';", ("$id", added.Id)) == "Oslo Bridge", "Added item keeps its title.");
    Require(Scalar<string>(library, "SELECT value FROM item_text_intent WHERE minnex_item_id = $id AND field = 'caption';", ("$id", added.Id)) == "Taken at noon", "Added item keeps its caption.");

    // History and Activity show the undo.
    var historyUndo = await GetJsonAsync(http, $"/api/app/minnex-items/{older.Id}/history?limit=30");
    var undoHistoryTexts = historyUndo["entries"]!.AsArray().Select(e => e!["text"]!.GetValue<string>()).ToArray();
    Require(undoHistoryTexts.Any(t => t.StartsWith("Revert:", StringComparison.Ordinal) && t.EndsWith("is not joined", StringComparison.Ordinal)), $"History must show Revert line: [{string.Join(" | ", undoHistoryTexts)}].");
    var activityUndo = await GetJsonAsync(http, "/api/app/intent/changes?limit=20");
    var undoChangeSet = activityUndo["changeSets"]!.AsArray().FirstOrDefault(e => e!["changeSetId"]?.GetValue<string>() == undoChangeSetId);
    Require(undoChangeSet is not null, "Activity must list the undo change set.");
    var undoItems = undoChangeSet!["minnexItemIds"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
    Require(undoItems.Contains(older.Id) && undoItems.Contains(added.Id), $"Undo change set must list both survivor and restored item for derivations; got [{string.Join(", ", undoItems)}].");

    // Undo of the undo (redo) joins them again into the same survivor with same_photo rows back.
    var redone = await PostIntentAsync(http, "undo", Array.Empty<string>(), new { changeSetId = undoChangeSetId }, "distance_filter");
    var redoSurvivor = redone["created"]!["minnexItemId"]!.GetValue<string>();
    var redoChangeSetId = redone["changeSetId"]!.GetValue<string>();
    Require(redoSurvivor == older.Id, $"Redo joins into the same survivor ({older.Id}); got {redoSurvivor}.");
    Require(Scalar<long>(library, "SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $id;", ("$id", older.Id)) == 3, "Redo puts all 3 copies back in survivor.");
    Require(Rows(library, "SELECT file_copy_a_id || '|' || file_copy_b_id || '|' || decision FROM file_copy_pair_decisions ORDER BY 1;").SequenceEqual(expectedPairs), "Redo restores same_photo decisions.");
    Require(Scalar<string>(library, "SELECT value FROM item_text_intent WHERE minnex_item_id = $id AND field = 'title';", ("$id", older.Id)) == "Oslo Bridge", "Redo restores carried title on survivor.");

    // And the redo itself can be undone again.
    await PostIntentAsync(http, "undo", Array.Empty<string>(), new { changeSetId = redoChangeSetId }, "distance_filter");
    Require(Scalar<long>(library, "SELECT COUNT(*) FROM minnex_items WHERE id = $id;", ("$id", added.Id)) == 1, "Undoing the redo separates again.");
  }

  private static async Task SelectedNewerThanAddedUsesAddedAsSurvivorAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var addedOlder = library.AddItem("older", "2024/older.jpg", "2024-06-15T12:00:00");
    var selectedNewer = library.AddItem("newer", "2024/newer.jpg", "2024-06-15T12:01:00");
    library.Execute("UPDATE minnex_items SET created_at = '2026-01-01T10:00:00.000Z' WHERE id = $id;", ("$id", addedOlder.Id));
    library.Execute("UPDATE minnex_items SET created_at = '2026-01-05T10:00:00.000Z' WHERE id = $id;", ("$id", selectedNewer.Id));
    library.MarkAllChecked();

    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    var http = sidecar.Http;
    var joined = await PostIntentAsync(http, "minnexItems.addCopies", new[] { selectedNewer.Id }, new { minnexItemIds = new[] { addedOlder.Id } }, "distance_filter");
    Require(joined["created"]!["minnexItemId"]!.GetValue<string>() == addedOlder.Id, "When selected photo is newer, the older added photo survives.");
    Require(Scalar<string>(library, "SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = $id;", ("$id", selectedNewer.Id)) == addedOlder.Id, "Newer selected photo becomes alias of survivor.");

    // Undo restores the selected photo with its original id.
    await PostIntentAsync(http, "undo", Array.Empty<string>(), new { changeSetId = joined["changeSetId"]!.GetValue<string>() }, "distance_filter");
    Require(Scalar<long>(library, "SELECT COUNT(*) FROM minnex_items WHERE id = $id;", ("$id", selectedNewer.Id)) == 1, "Undo brings back newer selected photo.");
    Require(Scalar<long>(library, "SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $id;", ("$id", addedOlder.Id)) == 1, "Added photo has its own copy again.");
  }

  private static async Task TwoAddedPhotosDecisionRulesAndNotSamePhotoPreservedAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var selected = library.AddItem("s1", "2024/s1.jpg", "2024-06-15T12:00:00");
    var s2 = AddCopyToItem(library, selected.Id, "s2", "2024/s2.jpg");
    var added1 = library.AddItem("a1", "2024/a1.jpg", "2024-06-15T12:01:00");
    var added2 = library.AddItem("a2", "2024/a2.jpg", "2024-06-15T12:02:00");
    var s1 = CopyIdOf(library, selected.Id, "2024/s1.jpg");
    var a1 = CopyIdOf(library, added1.Id);
    var a2 = CopyIdOf(library, added2.Id);

    library.Execute("UPDATE minnex_items SET created_at = '2026-01-01T10:00:00.000Z' WHERE id = $id;", ("$id", selected.Id));
    library.Execute("UPDATE minnex_items SET created_at = '2026-01-02T10:00:00.000Z' WHERE id = $id;", ("$id", added1.Id));
    library.Execute("UPDATE minnex_items SET created_at = '2026-01-03T10:00:00.000Z' WHERE id = $id;", ("$id", added2.Id));

    // Seed a not_same_photo decision between the two added photos: it must stay untouched.
    var betweenAdded = OrderedPair(a1, a2);
    library.Execute(
        "INSERT INTO file_copy_pair_decisions (file_copy_a_id, file_copy_b_id, decision, reason, decided_at) VALUES ($a, $b, 'not_same_photo', 'keep', '2026-01-03T12:00:00.000Z');",
        ("$a", betweenAdded.A),
        ("$b", betweenAdded.B));
    library.MarkAllChecked();

    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    var http = sidecar.Http;
    var joined = await PostIntentAsync(http, "minnexItems.addCopies", new[] { selected.Id }, new { minnexItemIds = new[] { added1.Id, added2.Id } }, "distance_filter");
    Require(joined["created"]!["minnexItemId"]!.GetValue<string>() == selected.Id, "Selected oldest survives.");
    Require(Scalar<long>(library, "SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $id;", ("$id", selected.Id)) == 4, "All 4 file copies joined into one minnex item.");

    var rows = Rows(library, "SELECT file_copy_a_id || '|' || file_copy_b_id || '|' || decision FROM file_copy_pair_decisions ORDER BY 1;");
    var expected = new[]
    {
      $"{OrderedPair(s1, a1).A}|{OrderedPair(s1, a1).B}|same_photo",
      $"{OrderedPair(s2, a1).A}|{OrderedPair(s2, a1).B}|same_photo",
      $"{OrderedPair(s1, a2).A}|{OrderedPair(s1, a2).B}|same_photo",
      $"{OrderedPair(s2, a2).A}|{OrderedPair(s2, a2).B}|same_photo",
      $"{betweenAdded.A}|{betweenAdded.B}|not_same_photo",
    }.OrderBy(x => x, StringComparer.Ordinal).ToArray();
    Require(rows.SequenceEqual(expected), $"Expected 4 same_photo rows plus preserved not_same_photo between added photos; got [{string.Join(", ", rows)}].");
  }

  private static async Task UndoAfterPartialSplitAndLaterSplitReplacesSamePhotoAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var selected = library.AddItem("sel", "2024/sel.jpg", "2024-06-15T12:00:00");
    var added = library.AddItem("add1", "2024/add1.jpg", "2024-06-15T12:01:00");
    var addedCopy2 = AddCopyToItem(library, added.Id, "add2", "2024/add2.jpg");
    var selectedCopy = CopyIdOf(library, selected.Id);
    var addedCopy1 = CopyIdOf(library, added.Id, "2024/add1.jpg");

    library.Execute("UPDATE minnex_items SET created_at = '2026-01-01T10:00:00.000Z' WHERE id = $id;", ("$id", selected.Id));
    library.Execute("UPDATE minnex_items SET created_at = '2026-01-02T10:00:00.000Z' WHERE id = $id;", ("$id", added.Id));
    library.MarkAllChecked();

    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    var http = sidecar.Http;
    var joined = await PostIntentAsync(http, "minnexItems.addCopies", new[] { selected.Id }, new { minnexItemIds = new[] { added.Id } }, "distance_filter");
    var joinChangeSetId = joined["changeSetId"]!.GetValue<string>();

    // Split off addedCopy1 via splitFileCopy: its same_photo row with selectedCopy must be replaced by not_same_photo.
    var split = await PostIntentAsync(http, "splitFileCopy", new[] { selected.Id }, new { fileCopyId = addedCopy1 }, "compare_files");
    var splitItemId = split["created"]!["minnexItemId"]!.GetValue<string>();
    var pSplit = OrderedPair(selectedCopy, addedCopy1);
    Require(
        Scalar<string>(library, "SELECT decision FROM file_copy_pair_decisions WHERE file_copy_a_id = $a AND file_copy_b_id = $b;", ("$a", pSplit.A), ("$b", pSplit.B)) == "not_same_photo",
        "splitFileCopy must replace same_photo with not_same_photo.");

    // Now undo the earlier addCopies: addedCopy2 moves back to added.Id, while split-off addedCopy1 stays in splitItemId and is counted as changedSince.
    var undone = await PostIntentAsync(http, "undo", Array.Empty<string>(), new { changeSetId = joinChangeSetId }, "distance_filter");
    Require(undone["revert"]!["changedSince"]!.GetValue<int>() > 0, $"Split-off copy must be counted as changedSince: {undone.ToJsonString()}.");
    Require(Scalar<string>(library, "SELECT minnex_item_id FROM file_copies WHERE id = $id;", ("$id", addedCopy2)) == added.Id, "Remaining copy returned to added minnex item.");
    Require(Scalar<string>(library, "SELECT minnex_item_id FROM file_copies WHERE id = $id;", ("$id", addedCopy1)) == splitItemId, "Split-off copy stays in its split minnex item.");
    Require(
        Scalar<string>(library, "SELECT decision FROM file_copy_pair_decisions WHERE file_copy_a_id = $a AND file_copy_b_id = $b;", ("$a", pSplit.A), ("$b", pSplit.B)) == "not_same_photo",
        "not_same_photo from later split stays intact after undoing the earlier join.");
  }

  private static async Task LivePhotoPairKeepsCaptureRolesThroughJoinAndUndoAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var selected = library.AddItem("sel", "2024/sel.jpg", "2024-06-15T12:00:00");
    var live = library.AddItem("live_still", "2024/IMG_1000.JPG", "2024-06-15T12:00:01");
    var liveStill = CopyIdOf(library, live.Id);
    var liveClip = AddCopyToItem(library, live.Id, "live_clip", "2024/IMG_1000.MOV", captureRole: "motion_clip");
    library.Execute("UPDATE file_copies SET capture_role = 'still' WHERE id = $id;", ("$id", liveStill));
    library.Execute("UPDATE minnex_items SET created_at = '2026-01-01T10:00:00.000Z' WHERE id = $id;", ("$id", selected.Id));
    library.Execute("UPDATE minnex_items SET created_at = '2026-01-02T10:00:00.000Z' WHERE id = $id;", ("$id", live.Id));
    library.MarkAllChecked();

    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    var http = sidecar.Http;
    var joined = await PostIntentAsync(http, "minnexItems.addCopies", new[] { selected.Id }, new { minnexItemIds = new[] { live.Id } }, "distance_filter");
    Require(Scalar<string>(library, "SELECT capture_role FROM file_copies WHERE id = $id;", ("$id", liveStill)) == "still", "Live Photo still keeps capture_role after join.");
    Require(Scalar<string>(library, "SELECT capture_role FROM file_copies WHERE id = $id;", ("$id", liveClip)) == "motion_clip", "Live Photo clip keeps capture_role after join.");

    await PostIntentAsync(http, "undo", Array.Empty<string>(), new { changeSetId = joined["changeSetId"]!.GetValue<string>() }, "distance_filter");
    Require(Scalar<string>(library, "SELECT capture_role FROM file_copies WHERE id = $id;", ("$id", liveStill)) == "still", "Live Photo still keeps capture_role after undo.");
    Require(Scalar<string>(library, "SELECT capture_role FROM file_copies WHERE id = $id;", ("$id", liveClip)) == "motion_clip", "Live Photo clip keeps capture_role after undo.");
    Require(Scalar<string>(library, "SELECT minnex_item_id FROM file_copies WHERE id = $id;", ("$id", liveStill)) == live.Id, "Live Photo still returns to its minnex item.");
    Require(Scalar<string>(library, "SELECT minnex_item_id FROM file_copies WHERE id = $id;", ("$id", liveClip)) == live.Id, "Live Photo clip returns to its minnex item.");
  }

  private static async Task ValidationErrorsAndMissingIdentityAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var a = library.AddItem("a", "2024/a.jpg", "2024-06-15T12:00:00");
    var b = library.AddItem("b", "2024/b.jpg", "2024-06-15T12:01:00");
    var deleted = library.AddItem("del", "2024/del.jpg", "2024-06-15T12:02:00");
    library.Execute("UPDATE minnex_items SET state = 'deleted' WHERE id = $id;", ("$id", deleted.Id));
    library.Execute("INSERT INTO minnex_item_aliases (alias_id, minnex_item_id, merged_at) VALUES ('minnex_item_alias_a', $id, '2026-01-01T00:00:00.000Z');", ("$id", a.Id));
    library.MarkAllChecked();

    using var sidecar = await IntentSidecarProcess.StartAsync(library.DatabasePath, library.SourceRoot);
    var http = sidecar.Http;

    await ExpectValidationErrorAsync(http, "minnexItems.addCopies", new[] { a.Id }, new { minnexItemIds = new[] { b.Id }, extra = 1 }, "payload.extra");
    await ExpectValidationErrorAsync(http, "minnexItems.addCopies", Array.Empty<string>(), new { minnexItemIds = new[] { b.Id } }, "targets");
    await ExpectValidationErrorAsync(http, "minnexItems.addCopies", new[] { a.Id, b.Id }, new { minnexItemIds = new[] { b.Id } }, "targets");
    await ExpectValidationErrorAsync(http, "minnexItems.addCopies", new[] { deleted.Id }, new { minnexItemIds = new[] { b.Id } }, "targets[0]", $"Photo '{deleted.Id}' is deleted.");
    await ExpectValidationErrorAsync(http, "minnexItems.addCopies", new[] { a.Id }, new { }, "payload.minnexItemIds", "minnexItemIds is a list of one or more photo ids.");
    await ExpectValidationErrorAsync(http, "minnexItems.addCopies", new[] { a.Id }, new { minnexItemIds = Array.Empty<string>() }, "payload.minnexItemIds", "minnexItemIds is a list of one or more photo ids.");
    await ExpectValidationErrorAsync(http, "minnexItems.addCopies", new[] { a.Id }, new { minnexItemIds = "not-an-array" }, "payload.minnexItemIds", "minnexItemIds is a list of one or more photo ids.");
    await ExpectValidationErrorAsync(http, "minnexItems.addCopies", new[] { a.Id }, new { minnexItemIds = new[] { "" } }, "payload.minnexItemIds", "minnexItemIds is a list of one or more photo ids.");
    await ExpectValidationErrorAsync(http, "minnexItems.addCopies", new[] { a.Id }, new { minnexItemIds = new[] { "minnex_item_missing" } }, "payload.minnexItemIds[0]", "Photo 'minnex_item_missing' was not found.");
    await ExpectValidationErrorAsync(http, "minnexItems.addCopies", new[] { a.Id }, new { minnexItemIds = new[] { a.Id } }, "payload.minnexItemIds[0]", "A photo cannot be added as a copy of itself.");
    await ExpectValidationErrorAsync(http, "minnexItems.addCopies", new[] { a.Id }, new { minnexItemIds = new[] { "minnex_item_alias_a" } }, "payload.minnexItemIds[0]", "A photo cannot be added as a copy of itself.");
    await ExpectValidationErrorAsync(http, "minnexItems.addCopies", new[] { a.Id }, new { minnexItemIds = new[] { deleted.Id } }, "payload.minnexItemIds[0]", $"Photo '{deleted.Id}' is deleted.");

    // Identity == null fails on command.
    using var withoutIdentity = new IntentTestLibrary();
    var x = withoutIdentity.AddItem("X.JPG");
    var y = withoutIdentity.AddItem("Y.JPG");
    var service = withoutIdentity.CreateService(withoutIdentity.Services with { Identity = null });
    try
    {
      service.Execute(IntentTestLibrary.Request("minnexItems.addCopies", new { minnexItemIds = new[] { y } }, new[] { x }, surface: "distance_filter"));
      throw new InvalidOperationException("minnexItems.addCopies without identity operations must fail.");
    }
    catch (IntentValidationException ex)
    {
      Require(ex.Field == "command" && ex.Message == "This library cannot move file copies between minnex items.", $"Unexpected error: {ex.Field}: {ex.Message}");
    }
  }

  private static Task RunDetectDuplicatesAndCopySweepAsync(LibraryViewTestLibrary library)
  {
    // Run DetectDuplicatesStageExecutor (exact + perceptual sweep).
    var stage = new DetectDuplicatesStageExecutor(library.DatabasePath, new MinnexItemService(library.DatabasePath), new EmptyCaptureSource());
    var subtaskId = LibraryTestRecords.SubtaskId(LibraryViewTestLibrary.JobId, stage.StageId.Value);
    library.Execute(
        "INSERT OR IGNORE INTO job_subtasks (id, job_id, stage_id, display_name, created_at) VALUES ($subtaskId, $jobId, $stageId, 'Detect Duplicates', '2026-01-01T00:00:00.000Z');",
        ("$subtaskId", subtaskId),
        ("$jobId", LibraryViewTestLibrary.JobId),
        ("$stageId", stage.StageId.Value));
    var context = new StageLaneContext(
        library.DatabasePath,
        LibraryViewTestLibrary.JobId,
        subtaskId,
        stage.StageId,
        PipelineExecutionClass.ConvergenceSweep,
        System.Text.Json.JsonDocument.Parse("{}").RootElement,
        0,
        (_, _) => { });
    var activeIds = Rows(library, "SELECT id FROM minnex_items WHERE state = 'active' ORDER BY id;");
    var workItems = activeIds.Select((id, index) => new PipelineWorkItem($"item_{id}", index, null, null, id)).ToArray();
    using (var lane = stage.OpenLane(context))
    {
      var commit = lane.ExecuteBatch(workItems, CancellationToken.None);
      using var connection = library.Open();
      using var transaction = connection.BeginTransaction();
      using var command = connection.CreateCommand();
      command.Transaction = transaction;
      commit(command);
      transaction.Commit();
    }

    // Run CopySweep across all file copies in the library.
    var allCopies = Rows(library, "SELECT id FROM file_copies ORDER BY id;");
    using (var connection = library.Open())
    {
      CopySweep.Run(connection, allCopies, new EmptyCaptureSource(), null, CancellationToken.None, sweepAgain: true);
    }

    return Task.CompletedTask;
  }

  private sealed class EmptyCaptureSource : IFileCopyCaptureSource
  {
    public IReadOnlyDictionary<string, FileCopyCapture> Read(SqliteConnection connection, IReadOnlyCollection<string> revisionIds, CancellationToken cancellationToken) =>
        new Dictionary<string, FileCopyCapture>(StringComparer.Ordinal);
  }

  private static string AddCopyToItem(LibraryViewTestLibrary library, string minnexItemId, string key, string relativePath, string? captureRole = null)
  {
    var copyId = $"file_copy_{key}";
    var revisionId = $"file_copy_revision_{key}";
    var sourceFolderId = Scalar<string>(library, "SELECT id FROM source_folders LIMIT 1;");
    var fullPath = Path.Combine(library.SourceRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
    File.WriteAllText(fullPath, key);
    var (folder, name) = PathKeys.Split(relativePath);
    library.Execute(
        """
        INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, capture_role, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
        VALUES ($copyId, $sourceFolderId, $path, $folder, $name, 'jpeg', $itemId, 'present', $role, 100, 1, $revId, '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
        VALUES ($revId, $copyId, 1, 'active', 100, 1, '2026-01-01T00:00:00.000Z');
        UPDATE minnex_items SET file_copy_count = (SELECT COUNT(*) FROM file_copies WHERE minnex_item_id = $itemId) WHERE id = $itemId;
        """,
        ("$copyId", copyId),
        ("$sourceFolderId", sourceFolderId),
        ("$path", relativePath),
        ("$folder", PathKeys.Key(folder, ignoresCase: false)),
        ("$name", PathKeys.Key(name, ignoresCase: false)),
        ("$itemId", minnexItemId),
        ("$role", captureRole),
        ("$revId", revisionId));
    return copyId;
  }

  private static string CopyIdOf(LibraryViewTestLibrary library, string minnexItemId, string? relativePath = null) =>
      relativePath is null
          ? Scalar<string>(library, "SELECT id FROM file_copies WHERE minnex_item_id = $id ORDER BY id LIMIT 1;", ("$id", minnexItemId))
          : Scalar<string>(library, "SELECT id FROM file_copies WHERE minnex_item_id = $id AND relative_path = $path;", ("$id", minnexItemId), ("$path", relativePath));

  private static (string A, string B) OrderedPair(string first, string second) =>
      string.CompareOrdinal(first, second) < 0 ? (first, second) : (second, first);

  private static async Task<JsonNode> PostIntentAsync(HttpClient http, string command, IReadOnlyList<string> targets, object payload, string surface = "photo_view")
  {
    var body = System.Text.Json.JsonSerializer.Serialize(new { targets, payload, surface });
    using var response = await http.PostAsync($"/api/app/intent/{command}", new StringContent(body, Encoding.UTF8, "application/json"));
    var text = await response.Content.ReadAsStringAsync();
    Require(response.StatusCode == HttpStatusCode.OK, $"{command} expected 200, got {(int)response.StatusCode}: {text}");
    return JsonNode.Parse(text)!;
  }

  private static async Task ExpectValidationErrorAsync(HttpClient http, string command, IReadOnlyList<string> targets, object payload, string expectedField, string? expectedMessage = null)
  {
    var body = System.Text.Json.JsonSerializer.Serialize(new { targets, payload, surface = "distance_filter" });
    using var response = await http.PostAsync($"/api/app/intent/{command}", new StringContent(body, Encoding.UTF8, "application/json"));
    var text = await response.Content.ReadAsStringAsync();
    Require(response.StatusCode == HttpStatusCode.BadRequest, $"{command} expected 400 for {expectedField}, got {(int)response.StatusCode}: {text}");
    var error = JsonNode.Parse(text)!["error"]!;
    var field = error["details"]?["field"]?.GetValue<string>();
    var message = error["message"]?.GetValue<string>();
    Require(field == expectedField, $"Expected validation field '{expectedField}', got '{field}' ({text}).");
    if (expectedMessage is not null)
    {
      Require(message == expectedMessage, $"Expected validation message '{expectedMessage}', got '{message}'.");
    }
  }

  private static async Task<JsonNode> GetJsonAsync(HttpClient http, string path)
  {
    using var response = await http.GetAsync(path);
    var text = await response.Content.ReadAsStringAsync();
    Require(response.StatusCode == HttpStatusCode.OK, $"GET {path} expected 200, got {(int)response.StatusCode}: {text}");
    return JsonNode.Parse(text)!;
  }

  private static T Scalar<T>(LibraryViewTestLibrary library, string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    var result = command.ExecuteScalar();
    return (T)Convert.ChangeType(result!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
  }

  private static string[] Rows(LibraryViewTestLibrary library, string sql, params (string Name, object? Value)[] parameters)
  {
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    var rows = new List<string>();
    using var reader = command.ExecuteReader();
    while (reader.Read())
    {
      rows.Add(reader.GetString(0));
    }

    return rows.ToArray();
  }

  private static void LegacyPairDecisionsSchemaMigratesToAllowSamePhoto()
  {
    using var connection = new SqliteConnection("Data Source=:memory:");
    connection.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        CREATE TABLE file_copy_pair_decisions (
            file_copy_a_id TEXT NOT NULL,
            file_copy_b_id TEXT NOT NULL,
            decision TEXT NOT NULL CHECK (decision IN ('not_same_photo')),
            reason TEXT,
            decided_at TEXT NOT NULL,
            change_id TEXT,
            PRIMARY KEY (file_copy_a_id, file_copy_b_id),
            CHECK (file_copy_a_id < file_copy_b_id)
        ) WITHOUT ROWID;
        CREATE INDEX idx_pair_decisions_b ON file_copy_pair_decisions(file_copy_b_id);
        INSERT INTO file_copy_pair_decisions (file_copy_a_id, file_copy_b_id, decision, reason, decided_at, change_id)
        VALUES ('file_copy_a', 'file_copy_b', 'not_same_photo', 'kept', '2026-01-01T00:00:00.000Z', 'chg_1');
        """;
    command.ExecuteNonQuery();

    LibrarySchema.Apply(command);

    command.CommandText = """
        INSERT INTO file_copy_pair_decisions (file_copy_a_id, file_copy_b_id, decision, reason, decided_at, change_id)
        VALUES ('file_copy_c', 'file_copy_d', 'same_photo', NULL, '2026-01-02T00:00:00.000Z', 'chg_2');
        SELECT COUNT(*) FROM file_copy_pair_decisions;
        """;
    Require(Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 2, "Migrated table keeps prior not_same_photo row and accepts same_photo.");

    command.CommandText = "SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index' AND name = 'idx_pair_decisions_b';";
    Require(Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 1, "Migrated table recreates idx_pair_decisions_b.");
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
