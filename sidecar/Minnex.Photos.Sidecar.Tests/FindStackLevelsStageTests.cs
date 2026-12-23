using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// The Find Stack Levels stage over fused library records: moments, look-alikes and scenes from capture times and
/// image embeddings, a sweep of one photo finding its whole run, a photo whose time moves away leaving its stacks,
/// bursts kept whole, the stack of a level as the photo view reads it, and the user's cover at a level.
/// </summary>
internal static class FindStackLevelsStageTests
{
  public static void Run()
  {
    MomentsLookAlikesAndScenesFromTimesAndLooks();
    OnePhotosSweepFindsItsWholeRun();
    APhotoMovedAwayLeavesItsStacks();
    BurstsWithoutALookStayWholeAtEveryLevel();
    TheUsersCoverAtALevelWinsThere();
    APassSkipsWhatItGroupedAlready();
    TheStackQueriesReadThroughTheirIndexes();
    Console.WriteLine("Find stack levels stage tests passed.");
  }

  private static void MomentsLookAlikesAndScenesFromTimesAndLooks()
  {
    using var library = new CopyStageTestLibrary();
    var items = Photos(
        library,
        ("a", "2021-07-01T10:00:00", 0, 0),
        ("b", "2021-07-01T10:00:03", 0, 5),
        ("c", "2021-07-01T10:02:00", 0, 10),
        ("d", "2021-07-01T10:00:05", 1, 0),
        ("e", "2021-07-01T12:00:00", 0, 0));
    library.Changes.Clear();
    var results = library.Run(library.LevelsStage(), items);

    var a = library.OrdinalOf("minnex_item_a");
    Require(Level(library, "moment_stack", a).SequenceEqual(new[] { "minnex_item_a", "minnex_item_b" }), "Two photos seconds apart that look alike are one moment, named by the first.");
    Require(Level(library, "look_alike_stack", a).SequenceEqual(new[] { "minnex_item_a", "minnex_item_b", "minnex_item_c" }), "The look-alike two minutes later joins the look-alike stack, not the moment.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM stack_levels WHERE minnex_item_id IN ('minnex_item_d', 'minnex_item_e');") == 0, "A photo of something else, and the same look two hours later, are in no stack.");
    Require(library.Rows("SELECT moment_cover FROM stack_levels WHERE moment_stack = $id ORDER BY minnex_item_id;", ("$id", a)).SequenceEqual(new[] { "2", "1" }), "Without readings the earliest photo shows the moment.");
    Require(results.Single(result => result.ItemId == "item_b").Result.OutputFields![CopyStageContracts.StackLevelsField.Value] == StackLevels.Text(StackLevel.Scenes, a), "The output names the scene.");
    Require(results.Single(result => result.ItemId == "item_d").Result.OutputFields![CopyStageContracts.StackLevelsField.Value] == "none", "A photo in no stack says so.");
    Require(library.Changes.Changes.SelectMany(change => change.MinnexItemIds).Order().SequenceEqual(new[] { "minnex_item_a", "minnex_item_b", "minnex_item_c" }), "The photos whose stacks changed are published, nothing else.");

    ShowAll(library);
    using var connection = library.Open();
    var moment = StackLevelQueries.View(connection, "minnex_item_b", StackLevel.Moments);
    Require(
        moment["state"]!.GetValue<string>() == "stacked" && moment["level"]!.GetValue<string>() == "moments"
            && moment["stackId"]!.GetValue<string>() == StackLevels.Text(StackLevel.Moments, a)
            && moment["memberCount"]!.GetValue<int>() == 2 && moment["coverMinnexItemId"]!.GetValue<string>() == "minnex_item_a"
            && moment["coverBy"]!.GetValue<string>() == "look" && moment["position"]!.GetValue<int>() == 1,
        "The photo view reads the moment with its members, its cover and the photo's place in it.");
    var scene = StackLevelQueries.View(connection, "minnex_item_b", StackLevel.Scenes);
    Require(scene["memberCount"]!.GetValue<int>() == 3, "At the scene level the photo view reads the whole scene.");
    Require(StackLevelQueries.View(connection, "minnex_item_d", StackLevel.Scenes)["state"]!.GetValue<string>() == "none", "A photo in no stack is in none at any level.");
    Require(StackLevelQueries.View(connection, "minnex_item_b", StackLevel.Photos)["state"]!.GetValue<string>() == "none", "With every photo on its own there is no stack.");
  }

  private static void OnePhotosSweepFindsItsWholeRun()
  {
    using var library = new CopyStageTestLibrary();
    var items = Photos(library, ("a", "2021-07-01T10:00:00", 0, 0), ("b", "2021-07-01T10:00:03", 0, 5), ("c", "2021-07-01T10:09:00", 0, 10), ("d", "2021-07-01T10:20:00", 0, 12));
    library.Run(library.LevelsStage(), items);
    var before = library.Rows("SELECT minnex_item_id || '|' || moment_stack || '|' || look_alike_stack || '|' || scene_stack FROM stack_levels ORDER BY minnex_item_id;");
    Require(before.Count == 4, "The four photos, each within a quarter of an hour of the last, are one scene.");

    library.Execute("DELETE FROM stack_levels;");
    library.Run(library.LevelsStage(), library.ItemFor("minnex_item_d"));
    Require(
        library.Rows("SELECT minnex_item_id || '|' || moment_stack || '|' || look_alike_stack || '|' || scene_stack FROM stack_levels ORDER BY minnex_item_id;").SequenceEqual(before),
        "A sweep of the last photo walks back through the pauses shorter than a quarter of an hour and finds every stack again.");
  }

  private static void APhotoMovedAwayLeavesItsStacks()
  {
    using var library = new CopyStageTestLibrary();
    var items = Photos(library, ("a", "2021-07-01T10:00:00", 0, 0), ("b", "2021-07-01T10:00:03", 0, 5), ("c", "2021-07-01T10:00:06", 0, 8));
    library.Run(library.LevelsStage(), items);
    var a = library.OrdinalOf("minnex_item_a");
    Require(Level(library, "moment_stack", a).Count == 3, "The three photos are one moment.");

    library.Command("setCaptureTime", new { at = "2021-07-01T18:00:00" }, "minnex_item_b");
    library.Run(library.FuseStage(), library.ItemFor("minnex_item_b"));
    library.Run(library.LevelsStage(), library.ItemFor("minnex_item_b"));
    Require(Level(library, "moment_stack", a).SequenceEqual(new[] { "minnex_item_a", "minnex_item_c" }), "The photo moved to the evening leaves the moment; the others stay one.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM stack_levels WHERE minnex_item_id = 'minnex_item_b';") == 0, "Alone in the evening, it is in no stack.");
  }

  private static void BurstsWithoutALookStayWholeAtEveryLevel()
  {
    using var library = new CopyStageTestLibrary();
    var burst = new[] { ("x", "2021-07-01T10:00:00", "000"), ("y", "2021-07-01T10:00:01", "000") }
        .Select(frame => library.AddFile(frame.Item1, $"DCIM/{frame.Item1}.JPG", CopyStageTestLibrary.Capture(time: frame.Item2, burstId: "burst-1")))
        .ToArray();
    library.Run(library.FuseStage(), burst);
    library.Run(library.StacksStage(), burst);
    library.Run(library.LevelsStage(), burst);
    var x = library.OrdinalOf("minnex_item_x");
    Require(
        library.Rows("SELECT moment_stack || '|' || look_alike_stack || '|' || scene_stack FROM stack_levels ORDER BY minnex_item_id;").SequenceEqual(new[] { $"{x}|{x}|{x}", $"{x}|{x}|{x}" }),
        "A burst without embeddings is its own stack at every level, so no level shows its frames apart.");
  }

  private static void TheUsersCoverAtALevelWinsThere()
  {
    using var library = new CopyStageTestLibrary();
    var items = Photos(library, ("a", "2021-07-01T10:00:00", 0, 0), ("b", "2021-07-01T10:00:03", 0, 5), ("c", "2021-07-01T10:02:00", 0, 10));
    library.Run(library.LevelsStage(), items);
    var a = library.OrdinalOf("minnex_item_a");

    library.Command("chooseStackCover", new { level = "lookAlikes" }, "minnex_item_c");
    library.Run(library.LevelsStage(), library.ItemFor("minnex_item_c"));
    Require(library.Scalar<double>("SELECT look_alike_cover FROM stack_levels WHERE minnex_item_id = 'minnex_item_c';") == 3, "The photo the user chose shows its look-alike stack.");
    ShowAll(library);
    using (var connection = library.Open())
    {
      var view = StackLevelQueries.View(connection, "minnex_item_c", StackLevel.LookAlikes);
      Require(view["coverBy"]!.GetValue<string>() == "user" && view["userChoice"]!.GetValue<string>() == "minnex_item_c" && view["isCover"]!.GetValue<bool>(), "The photo view says the user chose it.");
    }

    var thrown = false;
    try
    {
      library.Command("chooseStackCover", new { level = "moments" }, "minnex_item_c");
    }
    catch (IntentValidationException)
    {
      thrown = true;
    }

    Require(thrown, "A photo in no moment cannot be chosen to show one.");

    library.Command("clearStackCover", null, StackLevels.Text(StackLevel.LookAlikes, a));
    Require(library.Scalar<long>("SELECT COUNT(*) FROM stack_cover_choices;") == 0, "Letting the library choose clears the choices of the look-alike stack.");
    library.Run(library.LevelsStage(), library.ItemFor("minnex_item_c"));
    Require(library.Scalar<double>("SELECT look_alike_cover FROM stack_levels WHERE minnex_item_id = 'minnex_item_a';") == 3, "The library's own cover is back.");
  }

  private static void APassSkipsWhatItGroupedAlready()
  {
    using var library = new CopyStageTestLibrary();
    var items = Photos(library, ("a", "2021-07-01T10:00:00", 0, 0), ("b", "2021-07-01T10:00:03", 0, 5));
    library.Run(library.LevelsStage(), items);
    using var connection = library.Open();
    var ids = new[] { "minnex_item_a", "minnex_item_b" };
    var first = StackLevelSweep.Run(connection, ids, null, null, CancellationToken.None);
    Require(first.Examined.Count == 2 && first.Rows.Count == 2, "A pass groups the run of its photos.");
    var again = StackLevelSweep.Run(connection, ids, null, first.Versions, CancellationToken.None);
    Require(again.Examined.Count == 0, "A later pass of the same job skips photos it grouped from what they hold now.");

    library.SetEmbedding("minnex_item_b", Look(0, 6));
    var changed = StackLevelSweep.Run(connection, ids, null, first.Versions, CancellationToken.None);
    Require(changed.Examined.Count == 2, "A photo read again is grouped again, with its run.");
  }

  private static void TheStackQueriesReadThroughTheirIndexes()
  {
    using var library = new CopyStageTestLibrary();
    var items = Photos(library, ("a", "2021-07-01T10:00:00", 0, 0), ("b", "2021-07-01T10:00:03", 0, 5), ("c", "2021-07-01T10:02:00", 0, 10));
    library.Run(library.LevelsStage(), items);
    using var connection = library.Open();
    foreach (var level in new[] { StackLevel.Moments, StackLevel.LookAlikes, StackLevel.Scenes })
    {
      var column = StackLevelStore.Column(level);
      var members = Plan(connection, StackLevelStore.MembersSql(level), ("$stack", 1L));
      Require(members.Contains("USING COVERING INDEX idx_stack_levels_", StringComparison.Ordinal) && !members.Contains("SCAN l", StringComparison.Ordinal) && !members.Contains("SCAN m", StringComparison.Ordinal), $"The members of a {column} stack are found through its index, not by walking the library: {members}");
      var evidence = Plan(connection, CopiesIntentEvidence.LevelMembersSql(level), ("$stackId", 1L));
      Require(evidence.Contains("USING COVERING INDEX idx_stack_levels_", StringComparison.Ordinal) && !evidence.Contains("SCAN stack_levels", StringComparison.Ordinal), $"The members Tidy checks are found through the {column} index: {evidence}");
    }

    var scenes = Plan(connection, StackLevelStore.SceneMatesSql, ("$ids", "[\"minnex_item_a\"]"));
    Require(scenes.Contains("idx_stack_levels_scene", StringComparison.Ordinal) && !scenes.Contains("SCAN stack_levels", StringComparison.Ordinal), $"The mates of a scene are found through the scene index: {scenes}");

    var a = library.OrdinalOf("minnex_item_a");
    Require(StackLevelStore.MembersAt(connection, null, StackLevel.Scenes, a).SequenceEqual(new[] { "minnex_item_a", "minnex_item_b", "minnex_item_c" }), "The index does not change the members or their order.");
    Require(StackLevelStore.MembersAt(connection, null, StackLevel.Scenes, 0).Count == 0, "Stack 0 is no stack: it has no members.");
    Require(StackLevelStore.SceneMates(connection, new[] { "minnex_item_b" }).Order().SequenceEqual(new[] { "minnex_item_a", "minnex_item_b", "minnex_item_c" }), "The mates of a scene are all its members.");
  }

  private static string Plan(Microsoft.Data.Sqlite.SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
  {
    using var command = connection.CreateCommand();
    command.CommandText = "EXPLAIN QUERY PLAN " + sql;
    foreach (var (name, value) in parameters)
    {
      command.Parameters.AddWithValue(name, value);
    }

    using var reader = command.ExecuteReader();
    var details = new List<string>();
    while (reader.Read())
    {
      details.Add(reader.GetString(3));
    }

    return string.Join("; ", details);
  }

  /// <summary>Stills at the given times, each with a look in one scene's plane turned by some degrees, fused, as work items.</summary>
  private static PipelineWorkItem[] Photos(CopyStageTestLibrary library, params (string Key, string Time, int Scene, double Degrees)[] photos)
  {
    var items = photos.Select(photo => library.AddFile(photo.Key, $"DCIM/{photo.Key}.JPG", CopyStageTestLibrary.Capture(time: photo.Time))).ToArray();
    library.Run(library.FuseStage(), items);
    foreach (var photo in photos)
    {
      library.SetEmbedding($"minnex_item_{photo.Key}", Look(photo.Scene, photo.Degrees));
    }

    return items;
  }

  /// <summary>Every minnex item checked and shown, as the sensitivity assessment leaves an ordinary photo.</summary>
  private static void ShowAll(CopyStageTestLibrary library) => library.Execute("""
      INSERT OR REPLACE INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at)
      SELECT id, 1, NULL, 'p', 'no_faces', 'not_installed', 'not_sensitive', 0, '2026-01-01T00:00:00.000Z' FROM minnex_items;
      """);

  private static IReadOnlyList<string> Level(CopyStageTestLibrary library, string column, long stack) =>
      library.Rows($"SELECT minnex_item_id FROM stack_levels WHERE {column} = $id ORDER BY minnex_item_id;", ("$id", stack));

  private static sbyte[] Look(int scene, double degrees)
  {
    var vector = new sbyte[64];
    var radians = degrees * Math.PI / 180;
    vector[scene * 2] = (sbyte)Math.Round(Math.Cos(radians) * 127);
    vector[(scene * 2) + 1] = (sbyte)Math.Round(Math.Sin(radians) * 127);
    return vector;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
