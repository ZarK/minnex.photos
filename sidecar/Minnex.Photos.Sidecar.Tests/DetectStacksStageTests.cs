using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// The Detect Stacks stage over fused library records: camera bursts only from the burst ids the camera or phone wrote
/// (never from time gaps or look-alikes), a file that stops carrying its burst id leaving its stack, copies with
/// different burst ids joining their bursts, and covers by the user's choice, the faces and the pick score.
/// </summary>
internal static class DetectStacksStageTests
{
  public static void Run()
  {
    ItemsWithOneBurstIdAreOneStackInCaptureOrder();
    OnlyTheBurstIdMakesAStack();
    ItemsWithoutATimeStackLast();
    AnItemThatStopsCarryingTheBurstIdLeavesItsStack();
    AUserTimeMovesAFrameButDoesNotTakeItOut();
    AFrameMergedIntoAnotherPhotoLeavesItsStack();
    CopiesWithDifferentBurstIdsJoinTheirBursts();
    TheUsersCoverWinsAndTheLibraryChoosesAgain();
    OpenEyesAndThePickScoreChooseTheCover();
    Console.WriteLine("Detect stacks stage tests passed.");
  }

  private static void ItemsWithOneBurstIdAreOneStackInCaptureOrder()
  {
    using var library = new CopyStageTestLibrary();

    // The keys are not in capture order; one frame of the burst was saved hours later. The frame right after the burst
    // has no burst id, however much it looks like the frames before it.
    var burst = Frames(library, "burst-1", ("c", "2021-07-01T10:00:03", "900"), ("a", "2021-07-01T10:00:00", "000"), ("b", "2021-07-01T10:00:01", "500"), ("e", "2021-07-01T12:30:00", "000"));
    var lookAlike = Frames(library, null, ("d", "2021-07-01T10:00:04", "000"));
    Links(library, ("c", "d", 0.99f), ("b", "d", 0.98f), ("a", "e", 0.1f));

    var results = library.Run(library.StacksStage(), burst.Concat(lookAlike).ToArray());

    var stackId = library.OrdinalOf("minnex_item_a");
    Require(
        library.Rows("SELECT minnex_item_id FROM stack_members WHERE stack_id = $id ORDER BY position;", ("$id", stackId)).SequenceEqual(new[] { "minnex_item_a", "minnex_item_b", "minnex_item_c", "minnex_item_e" }),
        "Frames with one burst id are one stack in capture order, named by its first frame, whatever the gap or the look-alikes.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM stack_members WHERE minnex_item_id = 'minnex_item_d';") == 0, "A frame without a burst id is not in the stack, however much it looks like the others.");
    Require(
        library.Scalar<string>("SELECT cover_minnex_item_id || '|' || cover_by || '|' || member_count FROM stacks WHERE id = $id;", ("$id", stackId)) == "minnex_item_a|look|4",
        "Without readings the earliest frame shows the stack, chosen by the look.");
    Require(
        library.Rows("SELECT cover_score FROM stack_members WHERE stack_id = $id ORDER BY position;", ("$id", stackId)).SequenceEqual(new[] { "4", "3", "2", "1" }),
        "The cover scores order the frames as covers, so any subset of them picks by the same rule.");
    Require(
        library.Scalar<string>("SELECT first_captured_at || '|' || last_captured_at FROM stacks WHERE id = $id;", ("$id", stackId)) == "2021-07-01T10:00:00|2021-07-01T12:30:00",
        "The stack spans its first and last frame.");
    Require(results.Single(result => result.ItemId == "item_b").Result.OutputFields![CopyStageContracts.StackIdField.Value] == StackIds.Text(stackId), "The output names the stack.");
    Require(results.Single(result => result.ItemId == "item_d").Result.OutputFields![CopyStageContracts.StackIdField.Value] == "none", "The frame without a burst id is in no stack.");
    using (var connection = library.Open())
    using (var ctx = new IntentSqlContext(connection))
    {
      Require(library.Evidence.StackOf(ctx, "minnex_item_c") == StackIds.Text(stackId), "The evidence knows the stack of a frame.");
      Require(library.Evidence.StackMembers(ctx, StackIds.Text(stackId)).SequenceEqual(new[] { "minnex_item_a", "minnex_item_b", "minnex_item_c", "minnex_item_e" }), "The evidence lists the stack's members.");
    }

    // A sweep of one frame finds the whole burst again, library-wide.
    library.Execute("DELETE FROM stack_members; DELETE FROM stacks;");
    library.Run(library.StacksStage(), library.ItemFor("minnex_item_a"));
    Require(library.Scalar<long>("SELECT member_count FROM stacks;") == 4, "One frame's sweep finds its whole burst.");
  }

  private static void OnlyTheBurstIdMakesAStack()
  {
    using var library = new CopyStageTestLibrary();
    var sameSecond = Frames(library, null, ("s1", "2021-07-02T09:00:00", "000"), ("s2", "2021-07-02T09:00:00", "100"), ("s3", "2021-07-02T09:00:01", "000"));
    var solo = Frames(library, "solo", ("o1", "2021-07-03T09:00:00", "000")).Concat(Frames(library, null, ("o2", "2021-07-03T09:00:01", "000"))).ToArray();
    var blank = Frames(library, string.Empty, ("k1", "2021-07-04T09:00:00", "000"), ("k2", "2021-07-04T09:00:01", "000"));
    var first = Frames(library, "burst-u", ("u1", "2021-07-05T09:00:00", "000"), ("u2", "2021-07-05T09:00:02", "000"));
    var second = Frames(library, "burst-v", ("v1", "2021-07-05T09:00:01", "000"), ("v2", "2021-07-05T09:00:03", "000"));
    Links(library, ("s1", "s2", 0.99f), ("s2", "s3", 0.99f), ("s1", "s3", 0.99f), ("o1", "o2", 0.99f), ("k1", "k2", 0.99f));

    library.Run(library.StacksStage(), sameSecond.Concat(solo).Concat(blank).Concat(first).Concat(second).ToArray());

    Require(
        library.Scalar<long>("SELECT COUNT(*) FROM stacks;") == 2 && library.Scalar<long>("SELECT COUNT(*) FROM stack_members;") == 4,
        "Frames of one camera in the same seconds that look alike never stack without a burst id, a burst id on one item is no burst, and a blank burst id is none.");
    Require(
        library.Rows("SELECT minnex_item_id FROM stack_members WHERE stack_id = $id ORDER BY position;", ("$id", library.OrdinalOf("minnex_item_u1"))).SequenceEqual(new[] { "minnex_item_u1", "minnex_item_u2" })
            && library.Rows("SELECT minnex_item_id FROM stack_members WHERE stack_id = $id ORDER BY position;", ("$id", library.OrdinalOf("minnex_item_v1"))).SequenceEqual(new[] { "minnex_item_v1", "minnex_item_v2" }),
        "Two burst ids taken in the same seconds are two stacks.");
  }

  private static void ItemsWithoutATimeStackLast()
  {
    using var library = new CopyStageTestLibrary();
    var timed = Frames(library, "burst-t", ("a", "2021-07-01T10:00:00", "000"), ("b", "2021-07-01T10:00:01", "000"));
    var dated = new[] { "t1", "t2", "t3" }.Select(key => library.AddFile(key, $"export/{key}.jpg", CopyStageTestLibrary.Capture(time: "2021-07-02T16:00:00", standIn: true, precision: CapturePrecision.Date, momentFromTime: false, burstId: key == "t3" ? "burst-t" : "burst-d"))).ToArray();
    library.Run(library.FuseStage(), dated);

    library.Run(library.StacksStage(), timed.Concat(dated).ToArray());

    Require(
        library.Rows("SELECT minnex_item_id FROM stack_members WHERE stack_id = $id ORDER BY position;", ("$id", library.OrdinalOf("minnex_item_a"))).SequenceEqual(new[] { "minnex_item_a", "minnex_item_b", "minnex_item_t3" }),
        "A frame whose time is only a day stacks with its burst, after the frames with a time.");
    Require(
        library.Scalar<string>("SELECT first_captured_at || '|' || last_captured_at FROM stacks WHERE id = $id;", ("$id", library.OrdinalOf("minnex_item_a"))) == "2021-07-01T10:00:00|2021-07-01T10:00:01",
        "The span of a stack is the span of its frames that have a time.");
    Require(
        library.Scalar<string>("SELECT first_captured_at || '|' || last_captured_at FROM stacks WHERE id = $id;", ("$id", library.OrdinalOf("minnex_item_t1"))) == "|"
            && library.Rows("SELECT minnex_item_id FROM stack_members WHERE stack_id = $id ORDER BY position;", ("$id", library.OrdinalOf("minnex_item_t1"))).SequenceEqual(new[] { "minnex_item_t1", "minnex_item_t2" }),
        "A burst of frames without a time is still a stack, in id order, with no first or last time.");
  }

  private static void AnItemThatStopsCarryingTheBurstIdLeavesItsStack()
  {
    using var library = new CopyStageTestLibrary();
    var items = Frames(library, "burst-1", ("a", "2021-07-01T10:00:00", "000"), ("b", "2021-07-01T10:00:01", "000"), ("c", "2021-07-01T10:00:02", "000"));
    library.Run(library.StacksStage(), items);
    Require(library.Scalar<long>("SELECT member_count FROM stacks;") == 3, "The three frames are one stack.");

    // The file of one frame is read again and no longer says it is part of the burst.
    LoseBurstId(library, "minnex_item_b");
    library.Changes.Clear();
    library.Run(library.StacksStage(), library.ItemFor("minnex_item_b"));

    Require(library.Scalar<long>("SELECT COUNT(*) FROM stack_members WHERE minnex_item_id = 'minnex_item_b';") == 0, "A frame whose file no longer carries the burst id leaves its stack.");
    Require(
        library.Rows("SELECT minnex_item_id FROM stack_members ORDER BY position;").SequenceEqual(new[] { "minnex_item_a", "minnex_item_c" }),
        "The other frames stay a stack.");
    Require(
        library.Changes.Changes.SelectMany(change => change.MinnexItemIds).Order().SequenceEqual(new[] { "minnex_item_a", "minnex_item_b", "minnex_item_c" }),
        "Every frame whose stack changed is published.");

    LoseBurstId(library, "minnex_item_c");
    library.Run(library.StacksStage(), library.ItemFor("minnex_item_c"));
    Require(library.Scalar<long>("SELECT COUNT(*) FROM stacks;") == 0 && library.Scalar<long>("SELECT COUNT(*) FROM stack_members;") == 0, "One frame left in a burst is no stack.");
  }

  private static void AUserTimeMovesAFrameButDoesNotTakeItOut()
  {
    using var library = new CopyStageTestLibrary();
    var items = Frames(library, "burst-1", ("a", "2021-07-01T10:00:00", "000"), ("b", "2021-07-01T10:00:02", "000"), ("c", "2021-07-01T10:00:03", "500"));
    library.Run(library.StacksStage(), items);
    Require(library.Scalar<long>("SELECT member_count FROM stacks;") == 3, "The three frames are one stack.");

    library.Command("setCaptureTime", new { at = "2021-07-01T12:00:00" }, "minnex_item_b");
    library.Run(library.FuseStage(), library.ItemFor("minnex_item_b"));
    library.Run(library.StacksStage(), library.ItemFor("minnex_item_b"));

    Require(
        library.Rows("SELECT minnex_item_id FROM stack_members ORDER BY position;").SequenceEqual(new[] { "minnex_item_a", "minnex_item_c", "minnex_item_b" }),
        "A time the user set moves the frame within its burst: the camera's burst id, not the time, keeps it in the stack.");
  }

  private static void AFrameMergedIntoAnotherPhotoLeavesItsStack()
  {
    using var library = new CopyStageTestLibrary();
    var other = library.AddFile("0", "Backup/0.JPG", CopyStageTestLibrary.Capture(time: "2021-07-01T09:00:00"));
    library.Run(library.FuseStage(), other);
    var items = Frames(library, "burst-1", ("a", "2021-07-01T10:00:00", "000"), ("b", "2021-07-01T10:00:01", "000"), ("c", "2021-07-01T10:00:02", "000"));
    library.Run(library.StacksStage(), items);
    Require(library.Scalar<long>("SELECT member_count FROM stacks;") == 3, "The three frames are one stack.");

    // The last frame's file turns out to be a file of another photo, which keeps its id and now carries the burst id.
    library.MinnexItems.Merge("minnex_item_0", "minnex_item_c", "test");
    library.Run(library.FuseStage(), library.ItemFor("minnex_item_0"));
    Require(library.Scalar<long>("SELECT COUNT(*) FROM effective_values WHERE minnex_item_id = 'minnex_item_c';") == 0, "The merged-away item keeps no values of its own.");
    library.Run(library.StacksStage(), library.ItemFor("minnex_item_0"));

    Require(
        library.Rows("SELECT minnex_item_id FROM stack_members ORDER BY minnex_item_id;").SequenceEqual(new[] { "minnex_item_0", "minnex_item_a", "minnex_item_b" })
            && library.Scalar<long>("SELECT member_count FROM stacks;") == 3,
        "The stack of the merged-away frame is found again through the photo it joined, which takes its place.");
  }

  private static void CopiesWithDifferentBurstIdsJoinTheirBursts()
  {
    using var library = new CopyStageTestLibrary();
    var first = Frames(library, "burst-1", ("a", "2021-07-01T10:00:00", "000"), ("b", "2021-07-01T10:00:01", "000"), ("e", "2021-07-01T10:00:02", "000"));
    var second = Frames(library, "burst-2", ("c", "2021-07-01T10:00:00", "500"), ("d", "2021-07-01T10:00:01", "500"), ("f", "2021-07-01T10:00:02", "500"));
    library.Run(library.StacksStage(), first.Concat(second).ToArray());
    Require(library.Scalar<long>("SELECT COUNT(*) FROM stacks;") == 2, "Two burst ids are two stacks.");

    // The files of two frames turn out to be copies of one photo: one copy carries each burst id.
    library.MinnexItems.Merge("minnex_item_e", "minnex_item_f", "test");
    library.Run(library.FuseStage(), library.ItemFor("minnex_item_e"));
    library.Run(library.StacksStage(), library.ItemFor("minnex_item_e"));
    Require(
        library.Scalar<long>("SELECT COUNT(*) FROM stacks;") == 1
            && library.Rows("SELECT minnex_item_id FROM stack_members ORDER BY position;").SequenceEqual(new[] { "minnex_item_a", "minnex_item_c", "minnex_item_b", "minnex_item_d", "minnex_item_e" }),
        "A photo with copies of two bursts joins them into one stack.");

    // A sweep of a frame of one burst reads the other burst through the photo that carries both.
    library.Execute("DELETE FROM stack_members; DELETE FROM stacks;");
    library.Run(library.StacksStage(), library.ItemFor("minnex_item_a"));
    Require(library.Scalar<long>("SELECT member_count FROM stacks;") == 5 && library.Scalar<long>("SELECT COUNT(*) FROM stack_members;") == 5, "One frame's sweep finds both bursts.");
  }

  private static void TheUsersCoverWinsAndTheLibraryChoosesAgain()
  {
    using var library = new CopyStageTestLibrary();
    var items = Frames(library, "burst-1", ("a", "2021-07-01T10:00:00", "000"), ("b", "2021-07-01T10:00:01", "000"), ("c", "2021-07-01T10:00:02", "000"));
    library.Run(library.StacksStage(), items);
    var stack = StackIds.Text(library.OrdinalOf("minnex_item_a"));

    library.Command("chooseStackCover", null, "minnex_item_c");
    library.Run(library.StacksStage(), library.ItemFor("minnex_item_c"));
    Require(library.Scalar<string>("SELECT cover_minnex_item_id || '|' || cover_by FROM stacks;") == "minnex_item_c|user", "The user's choice shows the stack.");
    Require(library.Scalar<double>("SELECT cover_score FROM stack_members WHERE minnex_item_id = 'minnex_item_c';") == 3, "The chosen frame has the highest cover score.");

    library.Command("chooseStackCover", null, "minnex_item_b");
    Require(library.Rows("SELECT minnex_item_id FROM stack_cover_choices;").SequenceEqual(new[] { "minnex_item_b" }), "Choosing a frame takes the choice from the others.");
    library.Command("clearStackCover", null, stack);
    library.Run(library.StacksStage(), library.ItemFor("minnex_item_b"));
    Require(library.Scalar<string>("SELECT cover_minnex_item_id || '|' || cover_by FROM stacks;") == "minnex_item_a|look", "Letting the library choose gives the automatic cover back.");
  }

  private static void OpenEyesAndThePickScoreChooseTheCover()
  {
    using var library = new CopyStageTestLibrary();
    var items = Frames(library, "burst-1", ("a", "2021-07-01T10:00:00", "000"), ("b", "2021-07-01T10:00:01", "000"), ("c", "2021-07-01T10:00:02", "000"));
    library.Readings.Scores["minnex_item_b"] = 60;
    library.Run(library.StacksStage(), items);
    Require(library.Scalar<string>("SELECT cover_minnex_item_id || '|' || cover_by FROM stacks;") == "minnex_item_b|look", "Without faces the highest pick score shows the stack.");

    var open = new ExpressionReading(5, 5, 60, 8, -10, 0, 4);
    var closed = new ExpressionReading(90, 90, 60, 8, -10, 0, 4);
    StackFace Face(ExpressionReading reading) => new(120, 1024, 0.5, ExpressionReadingState.Read, reading, 50);
    library.Readings.FaceLists["minnex_item_a"] = new[] { Face(open) };
    library.Readings.FaceLists["minnex_item_b"] = new[] { Face(closed) };
    library.Readings.FaceLists["minnex_item_c"] = new[] { Face(closed) };
    library.Run(library.StacksStage(), library.ItemFor("minnex_item_a"));
    Require(library.Scalar<string>("SELECT cover_minnex_item_id || '|' || cover_by FROM stacks;") == "minnex_item_a|faces", "The frame where the eyes are open shows the stack.");
    Require(
        library.Scalar<string>("SELECT main_faces || '|' || read_faces || '|' || closed_eyes FROM stack_members WHERE minnex_item_id = 'minnex_item_b';") == "1|1|1",
        "The face tally of a frame counts its main faces and the closed eyes.");
  }

  /// <summary>Stills of one camera at the given times, each carrying the burst id (none for null), fused, as work items.</summary>
  private static PipelineWorkItem[] Frames(CopyStageTestLibrary library, string? burstId, params (string Key, string Time, string Fraction)[] frames)
  {
    var items = frames.Select(frame => library.AddFile(frame.Key, $"DCIM/{frame.Key}.JPG", CopyStageTestLibrary.Capture(time: frame.Time, subsecond: frame.Fraction == "000" ? null : frame.Fraction, burstId: burstId))).ToArray();
    library.Run(library.FuseStage(), items);
    return items;
  }

  /// <summary>Makes the files of a minnex item say they are no part of a burst, as a new revision read would.</summary>
  private static void LoseBurstId(CopyStageTestLibrary library, string minnexItemId) =>
      library.Execute(
          "UPDATE copy_file_facts SET burst_id = NULL WHERE file_copy_id IN (SELECT id FROM file_copies WHERE minnex_item_id = $id);",
          ("$id", minnexItemId));

  /// <summary>Stores the look-alike lists of the items: each pair lists the other, nearest first.</summary>
  private static void Links(CopyStageTestLibrary library, params (string First, string Second, float Cosine)[] links)
  {
    foreach (var item in links.SelectMany(link => new[] { link.First, link.Second }).Distinct())
    {
      var neighbors = links
          .Where(link => link.First == item || link.Second == item)
          .Select(link => ($"minnex_item_{(link.First == item ? link.Second : link.First)}", link.Cosine))
          .OrderByDescending(neighbor => neighbor.Cosine)
          .ToArray();
      library.SetSimilar($"minnex_item_{item}", null, neighbors);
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
