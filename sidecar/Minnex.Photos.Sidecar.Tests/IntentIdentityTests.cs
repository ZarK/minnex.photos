using Minnex.Photos.Sidecar;

/// <summary>
/// User intent over real library identity records: minnex items, file copies and aliases as
/// targets, "Not the same photo" and "It is this photo" through the minnex item service, identity
/// events in a minnex item's history, and intent carried through the identity service's merges and
/// splits.
/// </summary>
internal static class IntentIdentityTests
{
  public static void Run()
  {
    TargetsReadMinnexItemsFileCopiesAndAliases();
    SplitAndJoinMoveFileCopiesBetweenMinnexItems();
    AnEditMarkStaysOnItsFileCopyThroughSplitsAndMerges();
    JoiningACopyOfAMinnexItemWithOtherCopiesKeepsThatMinnexItem();
    UndoingAJoinGivesTheFacesTheirAnswersBack();
    AMergeCarriesIntentAndRecordsDisplacedValues();
    AMergeWithoutIntentGivesTheSurvivorNone();
    ASplitByTheIdentityServiceCopiesTheIntent();
    HistoryReadsIdentityEventsAsLines();
    Console.WriteLine("Intent identity tests passed.");
  }

  private static void TargetsReadMinnexItemsFileCopiesAndAliases()
  {
    using var library = new IdentityLibrary();
    library.AddFile("a", "2014/Summer/IMG_0412.JPG");
    library.AddFile("b", "IMG_0412.HEIC");
    library.AddFile("c", "x.jpg");
    Require(library.MinnexItems.Merge("minnex_item_a", "minnex_item_b", "test") == "minnex_item_a", "The minnex item created first, then the lower id, survives.");
    library.MinnexItems.Delete("minnex_item_c");

    using var connection = library.Test.Open();
    using var ctx = new IntentSqlContext(connection);
    var targets = new LibraryIdentityIntentTargets();
    Require(targets.FindMinnexItem(ctx, "minnex_item_b") == new IntentMinnexItem("minnex_item_a", "file_copy_a"), "An alias resolves to its minnex item and its canonical copy.");
    Require(targets.FindMinnexItem(ctx, "minnex_item_c") is null && targets.FindMinnexItem(ctx, "minnex_item_unknown") is null, "A deleted or unknown minnex item is not a target.");
    Require(targets.FindFileCopy(ctx, "file_copy_a") == new IntentFileCopy("file_copy_a", "minnex_item_a", "IMG_0412.JPG"), "A file copy names its minnex item and its file name.");
    Require(targets.FileCopiesOf(ctx, "minnex_item_a").Select(copy => copy.Id).SequenceEqual(new[] { "file_copy_a", "file_copy_b" }), "The file copies of a minnex item are listed in id order.");
    targets.MarkHasUserIntent(ctx, new[] { "minnex_item_a" });
    Require(library.Test.Scalar<long>("SELECT has_user_intent FROM minnex_items WHERE id = 'minnex_item_a';") == 1, "has_user_intent is set.");
  }

  private static void SplitAndJoinMoveFileCopiesBetweenMinnexItems()
  {
    using var library = new IdentityLibrary();
    var item = library.AddItem(("a", "A.JPG"), ("b", "B.JPG"), ("c", "C.JPG"));
    library.Run("setTitle", new { text = "Wedding" }, item);

    var split = library.Run("splitFileCopy", new { fileCopyId = "file_copy_b" }, item);
    var newItem = split.Created["minnexItemId"]!.GetValue<string>();
    Require(library.Test.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == newItem, "The file copy moved to a new minnex item of the library.");
    Require(library.Test.Scalar<long>("SELECT has_user_intent FROM minnex_items WHERE id = $id;", ("$id", newItem)) == 1, "The new minnex item has user intent.");
    Require(library.Test.Scalar<string>("SELECT value FROM item_text_intent WHERE minnex_item_id = $id;", ("$id", newItem)) == "Wedding", "The new minnex item receives the title.");
    Require(
        library.Test.Rows("SELECT file_copy_a_id || '|' || file_copy_b_id || '|' || IFNULL(reason, '-') || '|' || (change_id IS NOT NULL) FROM file_copy_pair_decisions ORDER BY 1;")
            .SequenceEqual(new[] { "file_copy_a|file_copy_b|-|1", "file_copy_b|file_copy_c|-|1" }),
        "Each pair decision is recorded once, by the intent change that made it.");
    Require(library.Test.Scalar<long>("SELECT COUNT(*) FROM intent_changes WHERE target_kind = 'file_copy_pair' AND before IS NULL AND after IS NOT NULL;") == 2, "The move records no decision of its own before the intent change does.");
    Require(
        library.Test.Rows("SELECT minnex_item_id || '|' || kind FROM minnex_item_events WHERE kind = 'split' ORDER BY id;").SequenceEqual(new[] { $"{item}|split", $"{newItem}|split" }),
        "The split is an identity event of both minnex items.");
    var history = library.Intent.MinnexItemHistory(item, 0, 20).Entries;
    Require(history.Any(entry => entry.Kind == "identity" && entry.Text == "B.JPG is not this photo"), $"The history reads the identity event as a line: {string.Join(" / ", history.Select(entry => entry.Text))}");
    Require(history.Any(entry => entry.Kind == "intent" && entry.Field == "decision"), "The history lists the pair decisions next to the identity event.");

    var undo = library.Run("undo", new { changeSetId = split.ChangeSetId });
    Require(library.Test.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == item, "The undo joins the file copy back.");
    Require(library.Test.Scalar<string>("SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = $id;", ("$id", newItem)) == item, "The emptied minnex item becomes an alias of the one it joined.");
    Require(library.Test.Scalar<long>("SELECT COUNT(*) FROM minnex_items WHERE id = $id;", ("$id", newItem)) == 0, "The emptied minnex item is retired.");
    Require(library.Test.Scalar<long>("SELECT COUNT(*) FROM file_copy_pair_decisions;") == 0, "Joining removes the pair decisions with the minnex item's copies.");
    Require(library.Test.Scalar<long>("SELECT file_copy_count FROM minnex_items WHERE id = $id;", ("$id", item)) == 3, "The minnex item counts its file copies again.");
    Require(library.Test.Scalar<string>("SELECT action FROM intent_change_sets WHERE id = $id;", ("$id", undo.ChangeSetId)) == "copies.join", "The undo is recorded as It is this photo.");
    Require(library.Intent.MinnexItemHistory(item, 0, 20).Entries.Any(entry => entry.Kind == "identity" && entry.Text == "B.JPG joined this photo"), "The join is an identity event of the minnex item.");

    var again = library.Run("splitFileCopy", new { fileCopyId = "file_copy_c" }, item);
    var splitOff = again.Created["minnexItemId"]!.GetValue<string>();
    using (var connection = library.Test.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "INSERT INTO file_copy_pair_decisions (file_copy_a_id, file_copy_b_id, decision, decided_at) VALUES ('file_copy_a', 'file_copy_c', 'same_photo', '2026-09-29T10:00:00.000Z') ON CONFLICT (file_copy_a_id, file_copy_b_id) DO UPDATE SET decision = 'same_photo';";
      command.ExecuteNonQuery();
    }

    library.Run("joinFileCopy", null, item, "file_copy_c");
    Require(
        library.Test.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_c';") == item
            && library.Test.Scalar<string>("SELECT minnex_item_id FROM minnex_item_aliases WHERE alias_id = $id;", ("$id", splitOff)) == item,
        "It is this photo joins the file copy and retires the minnex item it leaves empty.");
    Require(
        library.Test.Rows("SELECT file_copy_a_id || '|' || file_copy_b_id || '|' || decision FROM file_copy_pair_decisions ORDER BY 1;")
            .SequenceEqual(new[] { "file_copy_a|file_copy_c|same_photo" }),
        "joinFileCopy removes not_same_photo decisions only and keeps an existing same_photo row.");
    Require(library.Test.Scalar<long>("SELECT has_user_intent FROM minnex_items WHERE id = $id;", ("$id", item)) == 1, "The minnex item keeps its user intent.");
  }

  private static void AnEditMarkStaysOnItsFileCopyThroughSplitsAndMerges()
  {
    using var library = new IdentityLibrary();
    var item = library.AddItem(("a", "A.JPG"), ("b", "B.JPG"), ("c", "C.JPG"));
    long Mark(string copy) => library.Test.Scalar<long>("SELECT COALESCE((SELECT marked_edit FROM file_copy_intent WHERE file_copy_id = $id), 0);", ("$id", copy));
    library.Run("markFileCopyEdit", new { edit = true }, "file_copy_b");

    var split = library.Run("splitFileCopy", new { fileCopyId = "file_copy_b" }, item);
    var newItem = split.Created["minnexItemId"]!.GetValue<string>();
    Require(library.Test.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == newItem && Mark("file_copy_b") == 1, "Not the same photo keeps the mark on the file copy that moved.");
    library.Run("joinFileCopy", null, item, "file_copy_b");
    Require(library.Test.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_b';") == item && Mark("file_copy_b") == 1, "It is this photo keeps the mark on the file copy that joined.");
    Require(Mark("file_copy_a") == 0 && Mark("file_copy_c") == 0, "The other file copies stay unmarked.");

    var other = library.AddItem(("d", "D.JPG"));
    library.Run("markFileCopyEdit", new { edit = true }, "file_copy_d");
    var survivor = library.MinnexItems.Merge(item, other, "same_photo");
    Require(survivor == item, "The minnex item created first survives the merge.");
    Require(library.Test.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_d';") == item && Mark("file_copy_d") == 1, "A merge keeps the mark on the file copy of the merged minnex item.");
    Require(Mark("file_copy_b") == 1, "A merge keeps the marks of the surviving minnex item.");
  }

  private static void JoiningACopyOfAMinnexItemWithOtherCopiesKeepsThatMinnexItem()
  {
    using var library = new IdentityLibrary();
    var item = library.AddItem(("a", "A.JPG"));
    var other = library.AddItem(("d", "D.JPG"), ("e", "E.JPG"));
    library.Run("joinFileCopy", null, item, "file_copy_e");
    Require(library.Test.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_e';") == item, "The file copy joins the minnex item.");
    Require(
        library.Test.Scalar<long>("SELECT file_copy_count FROM minnex_items WHERE id = $id;", ("$id", other)) == 1
            && library.Test.Scalar<long>("SELECT COUNT(*) FROM minnex_item_aliases WHERE alias_id = $id;", ("$id", other)) == 0,
        "The minnex item it leaves keeps its other file copy and its id.");
    var otherHistory = library.Intent.MinnexItemHistory(other, 0, 20).Entries;
    Require(otherHistory.Any(entry => entry.Text == "E.JPG joined another photo"), $"The minnex item it left records the move: {string.Join(" / ", otherHistory.Select(entry => entry.Text))}");
  }

  private static void UndoingAJoinGivesTheFacesTheirAnswersBack()
  {
    using var library = new IdentityLibrary();
    var item = library.AddItem(("a", "A.JPG"));
    library.AddFile("d", "D.JPG");
    using (var connection = library.Test.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          INSERT INTO faces (id, minnex_item_id, file_copy_id, revision_id, detection_source, state, box_x, box_y, box_w, box_h, px, score, detector_model, created_at, updated_at)
          VALUES ('face_a', 'minnex_item_a', 'file_copy_a', 'file_copy_revision_a', 'auto', 'current', 0.5, 0.5, 0.2, 0.2, 100, 0.9, 'test', '2026-01-01', '2026-01-01'),
                 ('face_d', 'minnex_item_d', 'file_copy_d', 'file_copy_revision_d', 'auto', 'current', 0.5, 0.5, 0.2, 0.2, 100, 0.9, 'test', '2026-01-01', '2026-01-01');
          INSERT INTO face_detections (minnex_item_id, revision_id, state, face_count, detected_at) VALUES ('minnex_item_a', 'file_copy_revision_a', 'detected', 1, '2026-01-01');
          """;
      command.ExecuteNonQuery();
    }

    library.Run("faces.markStranger", new { twins = false }, "face_d");
    var join = library.Run("joinFileCopy", null, item, "file_copy_d");
    string? Answer(string faceId) => library.Test.Scalar<string>("SELECT answer FROM face_answers WHERE face_id = $id;", ("$id", faceId));
    Require(Answer("face_a") == "set_aside" && Answer("face_d") is null, "Joining the file moves its face's answer to the face the photo shows.");
    Require(library.Test.Scalar<string>("SELECT state FROM faces WHERE id = 'face_d';") == "lost", "The joined file's face folds into the shown face.");

    var undo = library.Run("undo", new { changeSetId = join.ChangeSetId });
    var splitBack = library.Test.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_d';")!;
    Require(splitBack != item && library.Test.Scalar<long>("SELECT COUNT(*) FROM minnex_items WHERE id = $id AND state = 'active';", ("$id", splitBack)) == 1, "Undoing the join moves the file out to a photo of its own again.");
    Require(library.Test.Scalar<string>("SELECT action FROM intent_change_sets WHERE id = $id;", ("$id", undo.ChangeSetId)) == "copies.split", "The undo is recorded as Not the same photo.");
    Require(Answer("face_d") == "set_aside" && Answer("face_a") is null, "Undoing the join gives the face its answer back.");
    Require(
        library.Test.Scalar<string>("SELECT minnex_item_id || '|' || state FROM faces WHERE id = 'face_d';") == $"{splitBack}|lost"
            && library.Test.Scalar<string>("SELECT minnex_item_id || '|' || state FROM faces WHERE id = 'face_a';") == $"{item}|current",
        "The file's face goes with it; the photo keeps the face it shows.");
    Require(
        library.Test.Scalar<long>("SELECT COUNT(*) FROM faces AS f JOIN face_answers AS a ON a.face_id = f.id WHERE f.minnex_item_id = $id;", ("$id", item)) == 0,
        "The photo holds no answered face of the file, so it asks about its face once, as before the join.");
    Require(library.Test.Scalar<long>("SELECT COUNT(*) FROM face_detections WHERE minnex_item_id = $id;", ("$id", splitBack)) == 0, "The file's own photo has its faces found.");
    var known = new[] { new KnownFace("face_d", new FaceBox(0.5, 0.5, 0.2, 0.2), "file_copy_revision_d", HasIntent: true, Lost: true) };
    Require(FaceIdentity.AssignIds(known, new[] { new FaceBox(0.502, 0.5, 0.2, 0.2) }, "file_copy_revision_d").Single() == "face_d", "Its face found again takes the id that holds the answer.");

    library.Run("undo", new { changeSetId = undo.ChangeSetId });
    Require(library.Test.Scalar<string>("SELECT minnex_item_id FROM file_copies WHERE id = 'file_copy_d';") == item, "Undoing the undo joins the file again.");
    Require(Answer("face_a") == "set_aside" && Answer("face_d") is null, "Its face folds again, with its answer.");
  }

  private static void AMergeCarriesIntentAndRecordsDisplacedValues()
  {
    using var library = new IdentityLibrary();
    library.AddFile("a", "A.JPG");
    library.AddFile("b", "B.JPG");
    library.Run("setTitle", new { text = "Kept" }, "minnex_item_a");
    library.Run("setTitle", new { text = "Newer" }, "minnex_item_b");
    library.Run("leaveForNow", new { room = "time" }, "minnex_item_b");

    Require(library.MinnexItems.Merge("minnex_item_a", "minnex_item_b", "same_photo") == "minnex_item_a", "The minnex item created first, then the lower id, survives.");
    Require(library.Test.Scalar<string>("SELECT value FROM item_text_intent WHERE minnex_item_id = 'minnex_item_a';") == "Newer", "The more recent title is carried.");
    Require(library.Test.Scalar<long>("SELECT COUNT(*) FROM item_deferrals WHERE minnex_item_id = 'minnex_item_a';") == 1, "The deferral is carried.");
    Require(
        library.Test.Rows("SELECT json_extract(detail, '$.field') || '|' || json_extract(detail, '$.value.text') || '|' || json_extract(detail, '$.fromMinnexItemId') FROM minnex_item_events WHERE kind = 'displaced_value';")
            .SequenceEqual(new[] { "title|Kept|minnex_item_b" }),
        "The surviving item's displaced title is an identity event.");
    Require(library.Test.Rows("SELECT origin || '|' || action FROM intent_change_sets WHERE command = 'minnexItems.merge';").SequenceEqual(new[] { "engine|engine.carry" }), "The carried values are one change set with origin engine.");
    var history = library.Intent.MinnexItemHistory("minnex_item_b", 0, 20).Entries.Select(entry => entry.Text).ToArray();
    Require(history.Contains("Title replaced by the one of a merged copy") && history.Contains("Merged with another copy of this photo"), $"The history of the merged id reads the merge and the displaced value: {string.Join(" / ", history)}");
  }

  private static void AMergeWithoutIntentGivesTheSurvivorNone()
  {
    using var library = new IdentityLibrary();
    library.AddFile("a", "A.JPG");
    library.AddFile("b", "B.JPG");
    library.MinnexItems.Merge("minnex_item_a", "minnex_item_b", "same_photo");
    Require(library.Test.Scalar<long>("SELECT COUNT(*) FROM intent_change_sets;") == 0, "A merge without intent writes no change set.");
    Require(library.Test.Scalar<long>("SELECT has_user_intent FROM minnex_items WHERE id = 'minnex_item_a';") == 0, "A merge without intent gives the surviving item no user intent.");
  }

  private static void ASplitByTheIdentityServiceCopiesTheIntent()
  {
    using var library = new IdentityLibrary();
    var item = library.AddItem(("a", "A.JPG"), ("b", "B.JPG"));
    library.Run("setTitle", new { text = "Wedding" }, item);
    library.Run("showFileCopy", new { fileCopyId = "file_copy_b" }, item);

    var newItem = library.MinnexItems.Split(item, "file_copy_b");
    Require(library.Test.Scalar<string>("SELECT value FROM item_text_intent WHERE minnex_item_id = $id;", ("$id", newItem)) == "Wedding", "The new minnex item receives the title.");
    Require(library.Test.Scalar<long>("SELECT COUNT(*) FROM minnex_item_canonical_choices WHERE minnex_item_id = $id;", ("$id", item)) == 0, "A choice to show the moved file copy is cleared from the original minnex item.");
    Require(library.Test.Rows("SELECT IFNULL(reason, '-') || '|' || (change_id IS NULL) FROM file_copy_pair_decisions;").SequenceEqual(new[] { "user_split|1" }), "The identity service records its own pair decision.");
    Require(library.Test.Rows("SELECT origin || '|' || action FROM intent_change_sets WHERE command = 'minnexItems.split';").SequenceEqual(new[] { "engine|engine.carry" }), "The copied values are one change set with origin engine.");
  }

  private static void HistoryReadsIdentityEventsAsLines()
  {
    using var library = new IdentityLibrary();
    library.AddFile("a", "2014/Summer/IMG_0412.JPG");
    var sourceFolderId = library.Test.Scalar<string>("SELECT source_folder_id FROM file_copies WHERE id = 'file_copy_a';");
    using (var connection = PipelineSqlite.OpenReadWrite(library.Test.Path))
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      MinnexItems.AddEvent(command, "minnex_item_a", "file_copy_a", MinnexItemEventKinds.Missing, new { relativePath = "Inbox/IMG_0412.JPG" }, "2026-09-29T10:00:01.000Z");
      MinnexItems.AddEvent(command, "minnex_item_a", "file_copy_a", MinnexItemEventKinds.Moved, new
      {
        from = new { sourceFolderId, relativePath = "Inbox/IMG_0412.JPG" },
        to = new { sourceFolderId, relativePath = "2014/Summer/IMG_0412.JPG" },
        foundAgain = true,
      }, "2026-09-29T10:00:02.000Z");
      MinnexItems.AddEvent(command, "minnex_item_a", "file_copy_a", MinnexItemEventKinds.Moved, new
      {
        from = new { sourceFolderId, relativePath = "2014/Summer/IMG_0412.JPG" },
        to = new { sourceFolderId, relativePath = "2014/Summer/Beach.JPG" },
        foundAgain = false,
      }, "2026-09-29T10:00:03.000Z");
      MinnexItems.AddEvent(command, "minnex_item_a", "file_copy_a", MinnexItemEventKinds.Damaged, new { revisionId = "file_copy_revision_a", problem = "partial" }, "2026-09-29T10:00:04.000Z");
      transaction.Commit();
    }

    using var read = library.Test.Open();
    using var ctx = new IntentSqlContext(read);
    var events = new LibraryIdentityItemEvents();
    var lines = events.Newest(ctx, "minnex_item_a", 10).Select(item => item.Text).ToArray();
    Require(events.Count(ctx, "minnex_item_a") == 4, "Every identity event of the minnex item is counted.");
    Require(
        lines.SequenceEqual(new[]
        {
          "IMG_0412.JPG is damaged: the file is cut short",
          "IMG_0412.JPG renamed to Beach.JPG",
          "IMG_0412.JPG moved to 2014/Summer",
          "IMG_0412.JPG is missing",
        }),
        $"Identity events read as lines, newest first: {string.Join(" / ", lines)}");
  }

  private static void Require(bool condition, string message) => IntentTestSupport.Require(condition, message);

  /// <summary>A library database with the intent service and the minnex item service wired over its identity records.</summary>
  private sealed class IdentityLibrary : IDisposable
  {
    private readonly string root = Path.Combine(Path.GetTempPath(), "minnex.photos", "intent-identity", Guid.NewGuid().ToString("N"), "Photos");
    private DateTimeOffset now = new(2026, 9, 29, 10, 0, 0, TimeSpan.Zero);

    public IdentityLibrary()
    {
      (Intent, MinnexItems) = LibraryIdentityIntent.Create(Test.Path, "host_test", () => now = now.AddSeconds(1));
    }

    public IntentTestLibrary Test { get; } = new();

    public IntentService Intent { get; }

    public MinnexItemService MinnexItems { get; }

    /// <summary>A file copy <c>file_copy_{key}</c> in its own minnex item <c>minnex_item_{key}</c>.</summary>
    public void AddFile(string key, string relativePath) =>
        LibraryTestRecords.AddFile(Test.Path, null, root, relativePath, key: key);

    /// <summary>One minnex item holding a file copy per file, merged into the first file's minnex item.</summary>
    public string AddItem(params (string Key, string RelativePath)[] files)
    {
      foreach (var (key, relativePath) in files)
      {
        AddFile(key, relativePath);
      }

      var item = $"minnex_item_{files[0].Key}";
      foreach (var (key, _) in files.Skip(1))
      {
        MinnexItems.Merge(item, $"minnex_item_{key}", "test");
      }

      return item;
    }

    public IntentCommandResult Run(string command, object? payload, params string[] targets) =>
        Intent.Execute(IntentTestLibrary.Request(command, payload, targets, surface: "compare_files"));

    public void Dispose() => Test.Dispose();
  }
}
