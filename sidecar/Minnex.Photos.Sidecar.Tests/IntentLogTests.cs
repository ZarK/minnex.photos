using System.Diagnostics;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;

/// <summary>The change log: change sets, reverts, "changed since", redo, Put back and groups.</summary>
internal static class IntentLogTests
{
  public static void Run()
  {
    WritesOneChangeSetWithOneChangePerKey();
    AnUnchangedValueWritesNothing();
    UndoRestoresNoValueAndRedoRestoresTheValue();
    UndoLeavesKeysChangedSinceAndCountsThem();
    UndoingTwiceRestoresEachEarlierValue();
    PutBackRestoresTheEarlierUserValueAndOnlyOnTheNewestChange();
    AGroupIsUndoneAsOne();
    SessionUndoTakesTheNewestGroupsBackOneByOne();
    ACardPutBackRevertsOnlyItsSurfaceAndCountsChangesSince();
    ACardPutBackRestoresEarlierUserValues();
    TenThousandItemsCommitInOneChangeSet();
    TheNewestChangeOfAKeyUsesTheTargetIndex();
    AChangeFeedListsAtMostAsManyPhotosAsAskedForAndCountsThemAll();
    Console.WriteLine("Intent log tests passed.");
  }

  private static void WritesOneChangeSetWithOneChangePerKey()
  {
    using var library = new IntentTestLibrary();
    var first = library.AddItem();
    var second = library.AddItem();
    var result = library.Run("setCaptureTime", new { at = "2014-07-12T14:32:00" }, new[] { first, second }, surface: "library_selection_bar");

    Require(result.ChangeSetId is not null && result.Group == result.ChangeSetId, "A command without a group is its own group.");
    Require(result.LogIds.Count == 2, "One log entry per changed key.");
    Require(result.AffectedMinnexItemIds.SequenceEqual(new[] { first, second }), "The result names the affected minnex items in order.");
    Require(result.Derivations.Take(3).SequenceEqual(new[] { "effective_time", "stack_membership", "inferred_place" }), "A capture time queues its derivations in order.");
    Require(library.Scalar<long>("SELECT change_count FROM intent_change_sets WHERE id = $id;", ("$id", result.ChangeSetId)) == 2, "The change set counts its changes.");
    Require(library.Scalar<string>("SELECT action FROM intent_change_sets WHERE id = $id;", ("$id", result.ChangeSetId)) == "time.set", "The change set records the action.");
    Require(library.Scalar<string>("SELECT surface FROM intent_change_sets WHERE id = $id;", ("$id", result.ChangeSetId)) == "library_selection_bar", "The change set records the surface.");
    var change = library.Rows("SELECT actor, target_kind, target_id, field, before, after, minnex_item_id FROM intent_changes WHERE id = $id;", ("$id", result.LogIds[0])).Single();
    Require(change == $"user|minnex_item|{first}|capture_time|null|{{\"kind\":\"datetime\",\"localDateTime\":\"2014-07-12T14:32:00\",\"how\":\"by_hand\"}}|{first}", $"The change holds the key, no value before and the value after: {change}");
    Require(library.Scalar<string>("SELECT change_id FROM item_capture_time_intent WHERE minnex_item_id = $id;", ("$id", first)) == result.LogIds[0], "The intent row points at the change that set it.");
    Require(library.Targets.HasUserIntent.SetEquals(new[] { first, second }), "Writing intent sets has_user_intent on the minnex items.");
  }

  private static void AnUnchangedValueWritesNothing()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    library.Run("setCaptureDate", new { date = "2014-07-12" }, new[] { item });
    var again = library.Run("setCaptureDate", new { date = "2014-07-12" }, new[] { item });

    Require(again.ChangeSetId is null && again.LogIds.Count == 0, "Setting the value a key already holds writes no change set.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM intent_change_sets;") == 1, "Only the first command wrote a change set.");
  }

  private static void UndoRestoresNoValueAndRedoRestoresTheValue()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    var set = library.Run("leaveOut", targets: new[] { item });
    var undo = library.Run("undo", new { changeSetId = set.ChangeSetId });

    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_export_intent;") == 0, "Undo removes a value that had no user value before.");
    Require(undo.Revert!.Reverted == 1 && undo.Revert.ChangedSince == 0, "Undo reports what it reverted.");
    Require(library.Scalar<string>("SELECT reverts_change_set_id FROM intent_change_sets WHERE id = $id;", ("$id", undo.ChangeSetId)) == set.ChangeSetId, "The undo is a change set that names the set it reverts.");
    Require(library.Scalar<string>("SELECT reverted_by_change_id FROM intent_changes WHERE id = $id;", ("$id", set.LogIds[0])) == undo.LogIds[0], "The reverted change names its revert.");
    var revert = library.Rows("SELECT before, after, reverts_change_id FROM intent_changes WHERE id = $id;", ("$id", undo.LogIds[0])).Single();
    Require(revert == $"{{}}|null|{set.LogIds[0]}", $"The revert change goes from the value after back to the value before: {revert}");

    var redo = library.Run("undo", new { changeSetId = undo.ChangeSetId });
    Require(redo.Revert!.Reverted == 1, "Undoing the undo applies the change again.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_export_intent WHERE minnex_item_id = $id;", ("$id", item)) == 1, "Redo restores the value.");
    Require(library.Scalar<string>("SELECT change_id FROM item_export_intent WHERE minnex_item_id = $id;", ("$id", item)) == set.LogIds[0], "After a redo the row points at the change that set its value.");

    var undoAgain = library.Run("undo", new { changeSetId = redo.ChangeSetId });
    Require(undoAgain.Revert!.Reverted == 1 && library.Scalar<long>("SELECT COUNT(*) FROM item_export_intent;") == 0, "The redo can be undone again.");
  }

  private static void UndoLeavesKeysChangedSinceAndCountsThem()
  {
    using var library = new IntentTestLibrary();
    var first = library.AddItem();
    var second = library.AddItem();
    var place = library.Run("setPlace", new { location = new { lat = 59.91, lon = 10.75 } }, new[] { first, second }, surface: "tidy_where");
    library.Run("setPlace", new { location = new { lat = 60.39, lon = 5.32 } }, new[] { first }, surface: "photo_view");
    var undo = library.Run("undo", new { changeSetId = place.ChangeSetId });

    Require(undo.Revert!.Reverted == 1 && undo.Revert.ChangedSince == 1 && undo.Revert.ChangedSinceMinnexItems == 1, "An undo reverts what it can and counts what was changed since.");
    Require(library.Scalar<double>("SELECT latitude FROM item_place_intent WHERE minnex_item_id = $id;", ("$id", first)) == 60.39, "A key changed since stays as it is.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_place_intent WHERE minnex_item_id = $id;", ("$id", second)) == 0, "The other keys of the set are still reverted.");
  }

  private static void UndoingTwiceRestoresEachEarlierValue()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    var first = library.Run("setTitle", new { text = "Harbour" }, new[] { item });
    var second = library.Run("setTitle", new { text = "Harbour at dawn" }, new[] { item });
    library.Run("undo", new { changeSetId = second.ChangeSetId });
    Require(library.Scalar<string>("SELECT value FROM item_text_intent WHERE minnex_item_id = $id;", ("$id", item)) == "Harbour", "Undo restores the earlier user value, not the value from the files.");
    var undoFirst = library.Run("undo", new { changeSetId = first.ChangeSetId });
    Require(undoFirst.Revert!.Reverted == 1 && undoFirst.Revert.ChangedSince == 0, "After the later change was undone, the earlier one can be undone.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_text_intent;") == 0, "Both undos together leave no title.");

    var again = library.Run("undo", new { changeSetId = first.ChangeSetId });
    Require(again.Revert!.Reverted == 0 && again.Revert.AlreadyReverted == 1 && again.ChangeSetId is null, "Undoing a set that is already undone reverts nothing and writes nothing.");
  }

  private static void PutBackRestoresTheEarlierUserValueAndOnlyOnTheNewestChange()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    var first = library.Run("setCaptureTime", new { at = "2014-07-12T14:32:00" }, new[] { item });
    var second = library.Run("setCaptureTime", new { at = "2014-07-13T09:00:00" }, new[] { item });

    var older = library.Run("putBack", new { logId = first.LogIds[0] });
    Require(older.Revert!.Reverted == 0 && older.Revert.ChangedSince == 1 && older.ChangeSetId is null, "Putting back an older change of a field set again since is never refused: it is counted as changed since and changes nothing.");
    Require(library.Scalar<string>("SELECT local_datetime FROM item_capture_time_intent WHERE minnex_item_id = $id;", ("$id", item)) == "2014-07-13T09:00:00", "An older entry never overwrites a newer change.");
    library.Fails("putBack", new { logId = "intent_change_unknown" }, null, "payload.logId");
    var putBack = library.Run("putBack", new { logId = second.LogIds[0] });
    Require(library.Scalar<string>("SELECT local_datetime FROM item_capture_time_intent WHERE minnex_item_id = $id;", ("$id", item)) == "2014-07-12T14:32:00", "Put back returns the previous user time, not the camera time.");
    Require(library.Scalar<string>("SELECT label FROM intent_change_sets WHERE id = $id;", ("$id", putBack.ChangeSetId)) == "Reverted: Date set to Sun 13 Jul 2014, 09:00", "A revert is labelled with the line it undid.");

    // The Put back is itself the newest change, and putting it back redoes the change.
    library.Run("putBack", new { logId = putBack.LogIds[0] });
    Require(library.Scalar<string>("SELECT local_datetime FROM item_capture_time_intent WHERE minnex_item_id = $id;", ("$id", item)) == "2014-07-13T09:00:00", "Putting back a Put back redoes the change.");

    var sourceLine = library.Run("putBack", new { field = "capture_time" }, new[] { item });
    Require(sourceLine.Revert!.Reverted == 1 && library.Scalar<string>("SELECT local_datetime FROM item_capture_time_intent WHERE minnex_item_id = $id;", ("$id", item)) == "2014-07-12T14:32:00", "The source line's Put back reverts the newest change of the field.");
  }

  private static void AGroupIsUndoneAsOne()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    var placed = library.Run("setPlace", new { location = new { lat = 59.91, lon = 10.75 } }, new[] { item }, surface: "tidy_where", group: "answer_1");
    var dated = library.Run("setCaptureDate", new { date = "2014-07-12" }, new[] { item }, surface: "tidy_where", group: "answer_1");
    Require(placed.Group == "answer_1" && dated.Group == "answer_1", "Commands with a group share it.");

    var undo = library.Run("undo", new { group = "answer_1" });
    Require(undo.Revert!.Reverted == 2 && undo.Revert.RevertedChangeSetIds.Count == 2, "Undo of a group reverts every change set of it.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_place_intent;") + library.Scalar<long>("SELECT COUNT(*) FROM item_capture_time_intent;") == 0, "The group's changes are all reverted.");
    Require(undo.Group is not null && library.Scalar<long>("SELECT COUNT(DISTINCT group_id) FROM intent_change_sets WHERE command = 'undo';") == 1, "An undo's change sets share one group, so the undo itself is undone as one.");
    library.Run("undo", new { group = undo.Group });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_place_intent;") == 1 && library.Scalar<long>("SELECT COUNT(*) FROM item_capture_time_intent;") == 1, "Undoing the undo's group redoes both.");
    library.Fails("undo", new { group = "no_such_group" }, null, "payload.group");
    library.Fails("undo", new { group = "answer_1", changeSetId = placed.ChangeSetId }, null, "payload");
  }

  private static void SessionUndoTakesTheNewestGroupsBackOneByOne()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    library.Run("setTitle", new { text = "One" }, new[] { item }, session: "session_a");
    library.Run("setTitle", new { text = "Two" }, new[] { item }, session: "session_a");
    library.Run("setCaption", new { text = "Other session" }, new[] { item }, session: "session_b");

    library.Run("undo", new { session = "session_a" }, surface: "photo_view");
    Require(library.Scalar<string>("SELECT value FROM item_text_intent WHERE field = 'title';") == "One", "Session undo takes back the session's newest group.");
    Require(library.Scalar<string>("SELECT value FROM item_text_intent WHERE field = 'caption';") == "Other session", "Session undo leaves other sessions alone.");
    library.Run("undo", new { session = "session_a" });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_text_intent WHERE field = 'title';") == 0, "The next session undo takes back the group before.");
    library.Fails("undo", new { session = "session_a" }, null, "payload.session");
  }

  private static void ACardPutBackRevertsOnlyItsSurfaceAndCountsChangesSince()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    library.Run("setPlace", new { location = new { lat = 59.91, lon = 10.75 }, why = "day" }, new[] { item }, surface: "tidy_where");
    library.Run("setPlace", new { location = new { lat = 60.39, lon = 5.32 } }, new[] { item }, surface: "photo_view");
    var putBack = library.Run("putBack", new { field = "place", surface = "tidy_where" }, new[] { item });

    Require(putBack.Revert!.Reverted == 0 && putBack.Revert.ChangedSince == 1 && putBack.Revert.ChangedSinceMinnexItems == 1, "The card's Put back reports that the photo was changed since.");
    Require(library.Scalar<double>("SELECT latitude FROM item_place_intent WHERE minnex_item_id = $id;", ("$id", item)) == 60.39, "The photo stays at the photo view's place.");
  }

  private static void ACardPutBackRestoresEarlierUserValues()
  {
    using var library = new IntentTestLibrary();
    var first = library.AddItem();
    var second = library.AddItem();
    library.Run("setPlace", new { location = new { lat = 48.14, lon = 11.58 } }, new[] { first }, surface: "photo_view");
    library.Run("setPlace", new { location = new { lat = 59.91, lon = 10.75 }, why = "time" }, new[] { first, second }, surface: "tidy_where");
    var putBack = library.Run("putBack", new { field = "place", surface = "tidy_where" }, new[] { first, second });

    Require(putBack.Revert!.Reverted == 2, "The card's Put back reverts the card's change of each photo.");
    Require(library.Scalar<double>("SELECT latitude FROM item_place_intent WHERE minnex_item_id = $id;", ("$id", first)) == 48.14, "A photo returns to its earlier user value.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_place_intent WHERE minnex_item_id = $id;", ("$id", second)) == 0, "A photo without an earlier value returns to none.");
  }

  private static void TenThousandItemsCommitInOneChangeSet()
  {
    using var library = new IntentTestLibrary();
    var items = Enumerable.Range(0, 10_000).Select(_ => library.AddItem()).ToArray();
    var stopwatch = Stopwatch.StartNew();
    var result = library.Run("setPlace", new { location = new { lat = 59.91, lon = 10.75 }, why = "day" }, items, surface: "tidy_where");
    var placed = stopwatch.Elapsed;
    stopwatch.Restart();
    var undo = library.Run("undo", new { changeSetId = result.ChangeSetId });
    var undone = stopwatch.Elapsed;

    Require(result.LogIds.Count == 10_000 && library.Scalar<long>("SELECT COUNT(*) FROM intent_change_sets WHERE id = $id;", ("$id", result.ChangeSetId)) == 1, "10,000 photos placed at once are 1 change set and 10,000 changes.");
    Require(undo.Revert!.Reverted == 10_000 && library.Scalar<long>("SELECT COUNT(*) FROM item_place_intent;") == 0, "Its undo reverts all 10,000.");
    Require(placed < TimeSpan.FromSeconds(2), $"A decision on 10,000 minnex items commits within 2 seconds; it took {placed.TotalMilliseconds:F0} ms.");
    Console.WriteLine($"Intent: 10,000 minnex items placed in {placed.TotalMilliseconds:F0} ms, undone in {undone.TotalMilliseconds:F0} ms.");
  }

  private static void AChangeFeedListsAtMostAsManyPhotosAsAskedForAndCountsThemAll()
  {
    using var library = new IntentTestLibrary();
    var items = Enumerable.Range(0, 5).Select(_ => library.AddItem()).ToArray();
    library.Run("setCaptureTime", new { at = "2014-07-12T14:32:00" }, items, surface: "library_selection_bar");
    library.Run("setCaptureTime", new { at = "2015-01-02T10:00:00" }, new[] { items[0] }, surface: "photo_view");

    var all = library.Service.ChangesBefore(0, 10)["changeSets"]!.AsArray();
    Require(all.Count == 2 && all[1]!["minnexItemIds"]!.AsArray().Count == 5 && all[1]!["minnexItemCount"]!.GetValue<int>() == 5, "Without a cap every photo of a change set is listed.");
    Require(all[1]!["minnexItemIds"]!.AsArray().Select(node => node!.GetValue<string>()).SequenceEqual(items.Order(StringComparer.Ordinal)), "The photos are listed in id order.");

    var capped = library.Service.ChangesBefore(0, 10, idsCap: 2)["changeSets"]!.AsArray();
    Require(capped[1]!["minnexItemIds"]!.AsArray().Count == 2 && capped[1]!["minnexItemCount"]!.GetValue<int>() == 5, "With a cap the first photos are listed and all of them counted.");
    Require(capped[0]!["minnexItemIds"]!.AsArray().Count == 1 && capped[0]!["minnexItemCount"]!.GetValue<int>() == 1, "Each change set has its own photos.");
    Require(library.Service.ChangesAfter(0, 10, idsCap: 1)["changeSets"]!.AsArray()[0]!["minnexItemIds"]!.AsArray().Count == 1, "The feed read forward is capped the same way.");
  }

  private static void TheNewestChangeOfAKeyUsesTheTargetIndex()
  {
    using var library = new IntentTestLibrary();
    using var connection = library.Open();
    using var command = connection.CreateCommand();
    command.CommandText = """
        EXPLAIN QUERY PLAN SELECT id FROM intent_changes
        WHERE target_kind = 'minnex_item' AND target_id = 'x' AND field = 'place' AND target_id2 IS NULL
        ORDER BY rowid DESC LIMIT 1;
        """;
    var plan = string.Join(" ", library.Rows(command.CommandText));
    Require(plan.Contains("idx_intent_changes_target", StringComparison.Ordinal) && !plan.Contains("TEMP B-TREE", StringComparison.Ordinal), $"The newest change of a key is one index lookup without a sort: {plan}");
  }

  private static void Require(bool condition, string message) => IntentTestSupport.Require(condition, message);
}
