using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// The reads of one photo, one tile over stage-written records: the compare view of a minnex item's
/// file copies, its look-alikes with Tidy's evidence, its stack, its values with their sources, the
/// Details filter dimension with the stacks of the grid, and the detail parts that carry them.
/// </summary>
internal static class CopiesQueryTests
{
  public static void Run()
  {
    TheCompareViewListsEveryFileWithItsValuesRolesAndDecisions();
    TheCompareViewFollowsTheUsersChoices();
    AValueWithoutASourceMarksNoFile();
    TheSimilarViewCarriesLookAlikesAndTidysEvidence();
    TheLookAlikeViewNamesThePhotosOwnName();
    TheStackViewListsTheBurstInCaptureOrder();
    TheValuesViewNamesWhereEachValueCameFrom();
    TheValuesViewNamesTheRuleThatReadTheTime();
    TheValuesViewNamesTheRuleOfTheFileThatGaveTheTime();
    TheDetailListsAtMostTheFirstFilesAndTheClip();
    TheDetailListsTheFilesItsValuesCameFromAndPairsOnlyAmongListedFiles();
    TheDetailsDimensionHoldsBurstsScansExactCopiesAndGps();
    TheDetailPartsWriteTheViews();
    TheServicesBuildThePartsWithAndWithoutReadings();
    TheCompareViewCarriesTheVersionStatements();
    TheCompareViewTagsTheNewSources();
    Console.WriteLine("Copies query tests passed.");
  }

  private static readonly string SameBytes = new('a', 64);

  /// <summary>
  /// A Live Photo in three still files and its clip: the camera original, a byte-identical backup
  /// and a smaller chat copy 100 m off, plus a fourth still the user split off.
  /// </summary>
  private static void SeedLivePhoto(CopyStageTestLibrary library)
  {
    var original = library.AddFile(
        "a",
        "DCIM/IMG_0412.JPG",
        CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", subsecond: "34", contentId: "LIVE-1"),
        new ResolvedValuesSeed(Latitude: 59.91234, Longitude: 10.75012),
        contentHash: SameBytes);
    var backup = library.AddFile(
        "b",
        "Backup/IMG_0412.JPG",
        CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", subsecond: "34", contentId: "LIVE-1"),
        new ResolvedValuesSeed(Latitude: 59.91234, Longitude: 10.75012),
        contentHash: SameBytes);
    var clip = library.AddFile(
        "d",
        "DCIM/IMG_0412.MOV",
        CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:20", format: "mov", kind: CaptureProfiles.VideoKind, width: 1440, height: 1080, contentId: "LIVE-1"));
    library.Run(library.DuplicatesStage(), original, backup, clip);
    library.AddFile(
        "c",
        "Chat/Swimming clear bay after Aigina.jpg",
        CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", width: 512, height: 384, origin: CaptureOrigins.Social, make: null, model: null, momentFromTime: false),
        new ResolvedValuesSeed(Latitude: 59.91324, Longitude: 10.75012));
    library.AddFile("e", "Other/IMG_0412 (1).JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", subsecond: "34"));
    library.Execute("UPDATE file_copies SET size = CASE id WHEN 'file_copy_c' THEN 40000 ELSE 3000000 END WHERE id IN ('file_copy_a', 'file_copy_b', 'file_copy_c', 'file_copy_e');");
    library.MinnexItems.Merge("minnex_item_a", "minnex_item_c", "test");
    library.MinnexItems.Merge("minnex_item_a", "minnex_item_e", "test");
    library.Command("splitFileCopy", new { fileCopyId = "file_copy_e" }, "minnex_item_a");
    library.Run(library.FuseStage(), library.ItemFor("minnex_item_a"));
  }

  private static void TheCompareViewListsEveryFileWithItsValuesRolesAndDecisions()
  {
    using var library = new CopyStageTestLibrary();
    SeedLivePhoto(library);
    var queries = new CopiesQueries(library.DatabasePath);

    var view = queries.FileCopies("minnex_item_c") ?? throw new InvalidOperationException("The compare view reads through an alias.");

    Require(Text(view, "minnexItemId") == "minnex_item_a", "An alias reads the minnex item it points to.");
    var copies = view["fileCopies"]!.AsArray().Select(node => node!.AsObject()).ToArray();
    Require(
        copies.Select(copy => Text(copy, "fileCopyId")).SequenceEqual(new[] { "file_copy_a", "file_copy_b", "file_copy_c", "file_copy_d" }),
        $"The canonical copy comes first, then the others by show score, then the clip; got {string.Join(",", copies.Select(copy => Text(copy, "fileCopyId")))}.");
    Require(copies[0]["isCanonical"]!.GetValue<bool>() && Text(view, "canonicalFileCopyId") == "file_copy_a" && Text(view, "chosenBy") == "score", "The library chose the camera original.");
    Require(Text(copies[3], "captureRole") == "motion_clip" && !copies[3]["canShow"]!.GetValue<bool>() && copies[3]["showScore"] is null, "The clip plays its role and has no show score.");
    Require(copies[0]["showScore"]!.GetValue<double>() > copies[2]["showScore"]!.GetValue<double>(), "The chat copy scores below the original.");
    Require(
        view["fileCount"]!.GetValue<int>() == 4 && view["shownFileCount"]!.GetValue<int>() == 3 && view["byteIdenticalCopies"]!.GetValue<bool>() && view["formatCount"]!.GetValue<int>() == 1,
        "Four files, three without a role for the tile's count, two with the same bytes, one format.");

    // The values the minnex item uses: its time and camera from a camera copy, its place from the original.
    var used = view["used"]!.AsObject();
    Require(Text(used, "location") == "file_copy_a" && Text(used, "camera") == "file_copy_a", "The original's GPS and camera are used.");
    Require(Text(used, "capturedAt") is "file_copy_a" or "file_copy_b", "The time comes from a camera file with its fraction.");
    Require(
        copies.Count(copy => copy["used"]!.AsArray().Any(name => name!.GetValue<string>() == "capturedAt")) == 1
            && copies.Single(copy => Text(copy, "fileCopyId") == Text(used, "capturedAt"))["used"]!.AsArray().Any(name => name!.GetValue<string>() == "capturedAt"),
        "Exactly the file the time came from is marked used for it.");
    var chat = copies[2];
    var distance = chat["gps"]!["distanceMeters"]!.GetValue<double>();
    Require(Math.Abs(distance - 100.1) < 0.2, $"The chat copy's GPS is 100 m from the one used; got {distance} m.");
    Require(copies[0]["gps"]!["distanceMeters"]!.GetValue<double>() == 0, "The used position is at distance 0.");
    Require(Text(chat, "origin") == CaptureOrigins.Social && chat["camera"] is null && Text(chat, "nameWords") == "Swimming clear bay after Aigina", "The chat copy was saved from an app, has no camera, and its name has words.");
    Require(
        Text(chat["capturedAt"]!.AsObject(), "local") == "2020-06-03T14:03:22" && Text(chat["capturedAt"]!.AsObject(), "source") == CaptureTimeSource.Camera,
        "Each file shows its own time with its source.");
    Require(copies[0]["width"]!.GetValue<int>() == 4000 && Math.Abs(copies[0]["megapixels"]!.GetValue<double>() - 12) < 0.01 && Text(copies[0], "fileName") == "IMG_0412.JPG" && Text(copies[0], "folder") == "DCIM", "Pixels, megapixels, name and folder.");

    // The decisions about each pair: copy detection's, and the user's split.
    var original = Decisions(copies[0]);
    Require(original.GetValueOrDefault("file_copy_b") == "copy_detection|joined|same_bytes", $"The backup joined by its bytes; got {original.GetValueOrDefault("file_copy_b")}.");
    Require(original.GetValueOrDefault("file_copy_d") == "copy_detection|joined|live_photo", "The clip joined as the Live Photo's motion.");
    Require(original.GetValueOrDefault("file_copy_e") == "user|refused|user_split", "The split file is refused by the user.");
    var splitOff = view["splitOff"]!.AsArray().Select(node => node!.AsObject()).ToArray();
    Require(
        splitOff.Length == 1 && Text(splitOff[0], "fileCopyId") == "file_copy_e" && Text(splitOff[0], "minnexItemId") != "minnex_item_a" && Text(splitOff[0], "splitFrom") == "file_copy_a",
        "The file the user split off is listed apart with the minnex item it is in now.");
    Require(Decisions(splitOff[0]).Count == 4, "The split-off file carries its refusal with each file it left.");
    Require(queries.FileCopies("minnex_item_missing") is null, "An unknown minnex item has no compare view.");
  }

  private static void TheCompareViewFollowsTheUsersChoices()
  {
    using var library = new CopyStageTestLibrary();
    SeedLivePhoto(library);
    library.Command("showFileCopy", new { fileCopyId = "file_copy_c" }, "minnex_item_a");
    library.Command("setFileCopyAside", new { aside = true }, "file_copy_b");
    library.Run(library.FuseStage(), library.ItemFor("minnex_item_a"));
    library.Command("markFileCopyEdit", new { edit = true }, "file_copy_b", "file_copy_e");

    var view = new CopiesQueries(library.DatabasePath).FileCopies("minnex_item_a")!;

    var copies = view["fileCopies"]!.AsArray().Select(node => node!.AsObject()).ToArray();
    Require(Text(view, "chosenBy") == "user" && Text(copies[0], "fileCopyId") == "file_copy_c", "The file the user chose shows the photo and comes first.");
    Require(copies.Single(copy => Text(copy, "fileCopyId") == "file_copy_b")["setAside"]!.GetValue<bool>() && view["setAsideCount"]!.GetValue<int>() == 1, "The set-aside file is marked.");
    Require(Text(view["used"]!.AsObject(), "camera") == "file_copy_a", "Without a camera in the shown file, the camera comes from a camera copy.");
    Require(
        copies.All(copy => copy["markedEdit"]!.GetValue<bool>() == (Text(copy, "fileCopyId") == "file_copy_b")),
        $"Only the marked file reads as marked: {string.Join(",", copies.Select(copy => $"{Text(copy, "fileCopyId")}={copy["markedEdit"]}"))}.");
    var splitOff = view["splitOff"]!.AsArray().Select(node => node!.AsObject()).Single();
    Require(Text(splitOff, "fileCopyId") == "file_copy_e" && splitOff["markedEdit"]!.GetValue<bool>(), "A split-off file reads its mark too.");
  }

  private static void AValueWithoutASourceMarksNoFile()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("a", "DCIM/a.png", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", make: null, model: null));
    library.AddFile("b", "Copies/b.png", CopyStageTestLibrary.Capture(time: null, make: null, model: null));
    library.MinnexItems.Merge("minnex_item_a", "minnex_item_b", "test");
    library.Run(library.FuseStage(), library.ItemFor("minnex_item_a"));
    library.Command("showFileCopy", new { fileCopyId = "file_copy_b" }, "minnex_item_a");
    library.Run(library.ChooseVisualCopyStage(), library.ItemFor("minnex_item_a"));

    var fusedView = new CopiesQueries(library.DatabasePath).FileCopies("minnex_item_a")!;
    var fusedUsed = fusedView["used"]!.AsObject();
    Require(Text(fusedUsed, "capturedAt") == "file_copy_a", $"Taken is marked on the copy that gave the time: {fusedUsed.ToJsonString()}.");
    Require(fusedUsed["location"] is null && fusedUsed["camera"] is null, $"Missing GPS and camera mark no file: {fusedUsed.ToJsonString()}.");
    foreach (var copy in fusedView["fileCopies"]!.AsArray().Select(node => node!.AsObject()))
    {
      var marks = copy["used"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
      Require(!marks.Contains("location") && !marks.Contains("camera"), $"No copy carries a location or camera mark: {copy.ToJsonString()}.");
      Require(copy["gps"]?["distanceMeters"] is null, $"No copy carries gps.distanceMeters without a used position: {copy.ToJsonString()}.");
    }

    // Before the first fusion (no effective_values row), only fields the canonical copy actually holds are marked.
    library.AddFile("c", "DCIM/c.png", CopyStageTestLibrary.Capture(time: "2021-08-10T09:15:00", make: null, model: null));
    library.AddFile("d", "Copies/d.png", CopyStageTestLibrary.Capture(time: null, make: null, model: null));
    library.MinnexItems.Merge("minnex_item_c", "minnex_item_d", "test");
    var unfusedView = new CopiesQueries(library.DatabasePath).FileCopies("minnex_item_c")!;
    var unfusedUsed = unfusedView["used"]!.AsObject();
    Require(Text(unfusedUsed, "capturedAt") == "file_copy_c", $"Before fusion, the canonical copy is marked for a time it holds: {unfusedUsed.ToJsonString()}.");
    Require(unfusedUsed["location"] is null && unfusedUsed["camera"] is null, $"Before fusion, missing GPS and camera mark no file: {unfusedUsed.ToJsonString()}.");
  }

  private static void TheSimilarViewCarriesLookAlikesAndTidysEvidence()
  {
    using var library = new CopyStageTestLibrary();
    var small = library.AddFile("a", "Chat/a.jpg", CopyStageTestLibrary.Capture(time: "2021-05-01T10:00:00", width: 800, height: 600));
    var big = library.AddFile("b", "DCIM/b.jpg", CopyStageTestLibrary.Capture(time: "2021-05-01T10:00:05", width: 4000, height: 3000));
    var blurred = library.AddFile("c", "DCIM/c.jpg", CopyStageTestLibrary.Capture(time: "2021-05-01T11:00:00"));
    var sharp = library.AddFile("d", "DCIM/d.jpg", CopyStageTestLibrary.Capture(time: "2021-05-01T11:00:02"));
    var standIn = library.AddFile("e", "Holiday/Swimming clear bay after Aigina.jpg", CopyStageTestLibrary.Capture(time: "2021-05-01T16:00:00", standIn: true, precision: CapturePrecision.Date, momentFromTime: false));
    library.SetSimilar("minnex_item_a", 7, ("minnex_item_b", 0.98f), ("minnex_item_c", 0.5f));
    library.SetSimilar("minnex_item_b", 7, ("minnex_item_a", 0.98f));
    library.SetSimilar("minnex_item_c", null, ("minnex_item_d", 0.92f));
    library.SetSimilar("minnex_item_d", null, ("minnex_item_c", 0.92f));
    library.SetSimilar("minnex_item_e", null, ("minnex_item_b", 0.96f));
    library.Run(library.FuseStage(), small, big, blurred, sharp, standIn);
    library.Readings.SharpnessOf["minnex_item_c"] = new ItemSharpness("file_copy_revision_c", 5);
    library.Readings.SharpnessOf["minnex_item_d"] = new ItemSharpness("file_copy_revision_d", 80);
    ShowAll(library);
    var queries = new CopiesQueries(library.DatabasePath, library.Readings);

    var smaller = queries.Similar("minnex_item_a")!;
    Require(Text(smaller, "state") == "listed" && Text(smaller, "smallerCopyOf") == "minnex_item_b", "A look-alike at 0.98 with at least twice the pixels makes a smaller copy.");
    var similar = smaller["similar"]!.AsArray().Select(node => node!.AsObject()).ToArray();
    Require(
        similar.Length == 2 && Text(similar[0], "minnexItemId") == "minnex_item_b" && similar[0]["nearDuplicate"]!.GetValue<bool>() && !similar[1]["lookAlike"]!.GetValue<bool>(),
        "The look-alikes are listed nearest first with their bands.");
    Require(smaller["nearDuplicateGroup"]!["id"]!.GetValue<long>() == 7 && smaller["nearDuplicateGroup"]!["size"]!.GetValue<int>() == 2, "The near-duplicate group and its size.");
    Require(Text(queries.Similar("minnex_item_c")!, "blurredTwinOf") == "minnex_item_d", "A blurred item with a sharp look-alike of the same day has a blurred twin.");
    Require(queries.Similar("minnex_item_d")!["blurredTwinOf"] is null, "The sharp one has none.");

    var lent = queries.Similar("minnex_item_e")!;
    Require(
        Text(lent["lentTime"]!.AsObject(), "minnexItemId") == "minnex_item_b" && Text(lent["lentTime"]!.AsObject(), "capturedAt") == "2021-05-01T10:00:05"
            && Math.Abs(lent["lentTime"]!["cosine"]!.GetValue<double>() - 0.96) < 0.001,
        "The time a look-alike lent is named with its look-alike and cosine.");
    Require(Text(lent, "nameWords") == "Swimming clear bay after Aigina" && Text(lent, "ownName") == "Swimming clear bay after Aigina", "The words of the file name.");

    // A look-alike the library does not show is no look-alike here: not listed, not counted, not evidence.
    library.Execute("""
        INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c', '2026-01-01T00:00:00.000Z');
        UPDATE item_sensitivity SET state = 'blurred', out_of_sight = 1 WHERE minnex_item_id = 'minnex_item_b';
        """);
    var veiled = queries.Similar("minnex_item_a")!;
    Require(
        veiled["similar"]!.AsArray().Select(node => Text(node!.AsObject(), "minnexItemId")).SequenceEqual(new[] { "minnex_item_c" }) && veiled["smallerCopyOf"] is null && veiled["nearDuplicateGroup"]!["size"]!.GetValue<int>() == 1,
        "A hidden look-alike is left out of the list, the evidence and the group's size.");
    Require(queries.Similar("minnex_item_e")!["lentTime"]!["minnexItemId"] is null, "A hidden look-alike that lent its time is not named.");
    library.Execute("""
        UPDATE item_sensitivity SET state = 'not_sensitive', out_of_sight = 0 WHERE minnex_item_id = 'minnex_item_b';
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES ('person_hidden', 'Hidden', 1, 'active', 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('minnex_item_c', 'person_hidden', 1);
        """);
    Require(queries.Similar("minnex_item_a")!["similar"]!.AsArray().Select(node => Text(node!.AsObject(), "minnexItemId")).SequenceEqual(new[] { "minnex_item_b" }), "A look-alike that shows a hidden person is left out.");
    library.Execute("DELETE FROM item_sensitivity WHERE minnex_item_id = 'minnex_item_b';");
    Require(queries.Similar("minnex_item_a")!["similar"]!.AsArray().Select(node => Text(node!.AsObject(), "minnexItemId")).SequenceEqual(new[] { "minnex_item_b" }), "A look-alike whose check has not run is listed, as the Library shows it under the default settings.");

    using var fresh = new CopyStageTestLibrary();
    fresh.AddFile("x", "x.jpg", CopyStageTestLibrary.Capture());
    var waiting = new CopiesQueries(fresh.DatabasePath).Similar("minnex_item_x")!;
    Require(Text(waiting, "state") == "waiting" && waiting["similar"]!.AsArray().Count == 0 && waiting["nearDuplicateGroup"] is null, "Before its image was read an item waits for its look-alikes.");
  }

  private static void TheLookAlikeViewNamesThePhotosOwnName()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("a", "DCIM/IMG_0042 (1).JPG", CopyStageTestLibrary.Capture());
    library.AddFile("b", "Backup/Copy of Other_9999.jpg", CopyStageTestLibrary.Capture());
    library.Execute("""
        UPDATE minnex_items
        SET file_name = '2019-July-4_12-30-05_4000x3000_Swimming clear bay 007'
        WHERE id = 'minnex_item_a';
        UPDATE minnex_items SET file_name = NULL WHERE id = 'minnex_item_b';
        """);

    var queries = new CopiesQueries(library.DatabasePath);
    var named = queries.Similar("minnex_item_a")!;
    Require(
        Text(named, "ownName") == "Swimming clear bay 007"
            && Text(named, "nameWords") == "Swimming clear bay"
            && named["counter"]!.GetValue<double>() == 7,
        $"Similar view reads ownName, nameWords and counter from minnex_items.file_name: {named.ToJsonString()}.");

    var unnamed = queries.Similar("minnex_item_b")!;
    Require(
        Text(unnamed, "ownName") == string.Empty
            && Text(unnamed, "nameWords") == string.Empty
            && unnamed["counter"] is null,
        $"NULL minnex_items.file_name produces empty ownName, empty nameWords, and null counter: {unnamed.ToJsonString()}.");
  }

  private static void TheStackViewListsTheBurstInCaptureOrder()
  {
    using var library = new CopyStageTestLibrary();
    var frames = new[] { ("a", "2021-07-01T10:00:00"), ("b", "2021-07-01T10:00:01"), ("c", "2021-07-01T10:00:02") }
        .Select(frame => library.AddFile(frame.Item1, $"DCIM/{frame.Item1}.JPG", CopyStageTestLibrary.Capture(time: frame.Item2, burstId: "burst-1")))
        .ToArray();
    var alone = library.AddFile("z", "DCIM/z.JPG", CopyStageTestLibrary.Capture(time: "2021-07-01T12:00:00"));
    library.Run(library.FuseStage(), frames.Append(alone).ToArray());
    library.Run(library.StacksStage(), frames);
    library.Command("chooseStackCover", null, "minnex_item_c");
    library.Run(library.StacksStage(), library.ItemFor("minnex_item_c"));
    ShowAll(library);

    using var connection = library.Open();
    var view = CopiesQueries.StackView(connection, "minnex_item_b");

    Require(Text(view, "state") == "stacked" && Text(view, "stackId") == StackIds.Text(library.OrdinalOf("minnex_item_a")), "The frame is in the stack named by its first frame.");
    Require(
        view["members"]!.AsArray().Select(member => Text(member!.AsObject(), "minnexItemId")).SequenceEqual(new[] { "minnex_item_a", "minnex_item_b", "minnex_item_c" }) && view["position"]!.GetValue<long>() == 1,
        "The members are in capture order, and the frame knows its place.");
    Require(Text(view, "coverMinnexItemId") == "minnex_item_c" && Text(view, "coverBy") == "user" && Text(view, "userChoice") == "minnex_item_c" && !view["isCover"]!.GetValue<bool>(), "The user's cover shows the stack.");
    Require(view["members"]![0]!["tally"]!["mainFaces"]!.GetValue<long>() == 0, "Without face readings no faces are counted.");
    Require(Text(CopiesQueries.StackView(connection, "minnex_item_z"), "state") == "none", "An item outside a burst is in no stack.");

    library.Execute("""
        INSERT OR REPLACE INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'c', '2026-01-01T00:00:00.000Z');
        UPDATE item_sensitivity SET state = 'blurred', out_of_sight = 1 WHERE minnex_item_id IN ('minnex_item_a', 'minnex_item_c');
        """);
    var veiled = CopiesQueries.StackView(connection, "minnex_item_b");
    Require(
        veiled["members"]!.AsArray().Select(member => Text(member!.AsObject(), "minnexItemId")).SequenceEqual(new[] { "minnex_item_b" }) && veiled["memberCount"]!.GetValue<int>() == 1 && veiled["coverMinnexItemId"] is null,
        "Hidden frames are left out of the members, the count and the cover; the frame itself stays.");
  }

  private static void TheValuesViewNamesWhereEachValueCameFrom()
  {
    using var library = new CopyStageTestLibrary();
    var item = library.AddFile("a", "DCIM/IMG_1.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", subsecond: "34", offset: 120), new ResolvedValuesSeed(Latitude: 59.9, Longitude: 10.7));
    library.AddFile("b", "DCIM/IMG_2.JPG", CopyStageTestLibrary.Capture(time: "2020-06-04T09:00:00"));
    using (var connection = library.Open())
    {
      var before = CopiesQueries.ValuesView(connection, "minnex_item_b");
      Require(Text(before, "state") == "not_fused" && Text(before, "valuesFrom") == "resolution" && before["effective"] is null && before.ContainsKey("capturedAt"), "Before fusion the view shows the values the item holds and no effective values.");
    }

    library.Run(library.FuseStage(), item);
    library.Command("setPlace", new { location = new { lat = 61.5, lon = 7.25 } }, "minnex_item_a");
    library.Run(library.FuseStage(), library.ItemFor("minnex_item_a"));
    using (var connection = library.Open())
    {
      var view = CopiesQueries.ValuesView(connection, "minnex_item_a");
      Require(Text(view, "state") == "fused" && Text(view, "valuesFrom") == "fusion", "The item's values come from fusion.");
      Require(Text(view, "capturedAt") == "2020-06-03T14:03:22" && Text(view, "cameraModel") == "Canon EOS 5D" && view["latitude"]!.GetValue<double>() == 59.9, "The merged values keep their names.");
      var time = view["effective"]!["capturedAt"]!.AsObject();
      Require(Text(time, "source") == CaptureTimeSource.Camera && Text(time, "from") == "file_copy_a" && time["offsetMinutes"]!.GetValue<long>() == 120, "The effective time names its source and file.");
      var place = view["effective"]!["location"]!.AsObject();
      Require(Text(place, "source") == "user" && place["latitude"]!.GetValue<double>() == 61.5, "The user's place is the effective location.");
      Require(Text(view["sources"]!["capturedAt"]!.AsObject(), "rule") == "camera_time" && Text(view["sources"]!["location"]!.AsObject(), "fileCopyId") == "file_copy_a", "The merged values name their file and rule.");
      Require(view["counts"]!["shownFiles"]!.GetValue<long>() == 1 && view["hasGps"]!.GetValue<bool>(), "The counts and the GPS flag.");
    }
  }

  private static void TheValuesViewNamesTheRuleThatReadTheTime()
  {
    using var library = new CopyStageTestLibrary();
    var item = library.AddFile("a", "DCIM/IMG_1.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22"));
    library.Run(library.FuseStage(), item);
    using var connection = library.Open();
    Require(CopiesQueries.ValuesView(connection, "minnex_item_a")["capturedAtRule"] is null, "A file without stored provenance names no rule.");

    var revision = library.Scalar<string>("SELECT active_revision_id FROM file_copies WHERE id = 'file_copy_a';");
    var document = ItemProvenanceStore.Serialize(new ItemProvenanceDocument(new Dictionary<string, ProvenanceEntry>
    {
      ["captured_at"] = new ProvenanceEntry("2020-06-03T14:03:22", "rule:filename_time", null, "filename_time.IMG_yyyymmdd", 1, "file_name", 2, false),
    }));
    library.Execute(
        "INSERT INTO file_copy_provenance (revision_id, schema_version, evidence_version, resolve_job_id, resolved_at, conflict_count, null_field_count, doc) VALUES ($revision, $schema, 1, 'job', '2026-01-01T00:00:00.000Z', 0, 0, jsonb($doc));",
        ("$revision", revision!),
        ("$schema", ItemProvenanceDocument.SchemaVersion),
        ("$doc", document));
    var view = CopiesQueries.ValuesView(connection, "minnex_item_a");
    Require(Text(view, "capturedAtRule") == "filename_time.IMG_yyyymmdd", "The values name the rule that read the time of the file that gave the time, so the detail needs no copy of all provenance.");
    Require(view["counts"]!["files"]!.GetValue<long>() == 1, "The counts name how many files the photo is in.");
  }

  /// <summary>
  /// The photo shows a file whose time came from its file name, but its time came from another file's camera: the values
  /// name the rule that read the time of that other file.
  /// </summary>
  private static void TheValuesViewNamesTheRuleOfTheFileThatGaveTheTime()
  {
    using var library = new CopyStageTestLibrary();
    var shown = library.AddFile("a", "Export/IMG_20200603.jpg", CopyStageTestLibrary.Capture(time: "2020-06-03T00:00:00", source: CaptureTimeSource.FileName, width: 4000, height: 3000));
    library.AddFile("b", "DCIM/IMG_0001.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", width: 1600, height: 1200));
    library.MinnexItems.Merge("minnex_item_a", "minnex_item_b", "test");
    void Provenance(string fileCopyId, string source, string rule)
    {
      var revision = library.Scalar<string>("SELECT active_revision_id FROM file_copies WHERE id = $id;", ("$id", fileCopyId));
      var document = ItemProvenanceStore.Serialize(new ItemProvenanceDocument(new Dictionary<string, ProvenanceEntry>
      {
        ["captured_at"] = new ProvenanceEntry("2020-06-03T14:03:22", rule, null, source, 1, "file", 2, false),
      }));
      library.Execute(
          "INSERT INTO file_copy_provenance (revision_id, schema_version, evidence_version, resolve_job_id, resolved_at, conflict_count, null_field_count, doc) VALUES ($revision, $schema, 1, 'job', '2026-01-01T00:00:00.000Z', 0, 0, jsonb($doc));",
          ("$revision", revision!),
          ("$schema", ItemProvenanceDocument.SchemaVersion),
          ("$doc", document));
    }

    Provenance("file_copy_a", "filename_time.IMG_yyyymmdd", "rule:filename_time");
    Provenance("file_copy_b", "ExifIFD:DateTimeOriginal", "rule:camera_time");
    library.Run(library.FuseStage(), shown);
    using var connection = library.Open();
    var view = CopiesQueries.ValuesView(connection, "minnex_item_a");
    Require(Text(view["sources"]!["capturedAt"]!.AsObject(), "fileCopyId") == "file_copy_b" && Text(view["sources"]!["canonical"]!.AsObject(), "fileCopyId") == "file_copy_a", "The larger file shows the photo; the other file gives its time.");
    Require(Text(view, "capturedAtRule") == "ExifIFD:DateTimeOriginal", $"The values name the rule of the file that gave the time; got {Text(view, "capturedAtRule")}.");
  }

  private static void TheDetailListsAtMostTheFirstFilesAndTheClip()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "DCIM/IMG_0412.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", contentId: "LIVE-1"));
    var clip = library.AddFile("z", "DCIM/IMG_0412.MOV", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:20", format: "mov", kind: CaptureProfiles.VideoKind, width: 1440, height: 1080, contentId: "LIVE-1"));
    library.Run(library.DuplicatesStage(), original, clip);
    for (var copy = 0; copy < 14; copy++)
    {
      var key = $"c{copy:00}";
      library.AddFile(key, $"Backup/{key}.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22", contentId: "LIVE-1"));
      library.MinnexItems.Merge("minnex_item_a", $"minnex_item_{key}", "test");
    }

    library.Run(library.FuseStage(), library.ItemFor("minnex_item_a"));
    using var connection = library.Open();
    var all = CopiesQueries.CompareView(connection, "minnex_item_a", null)["fileCopies"]!.AsArray();
    Require(all.Count == 16, $"The compare view lists every file, got {all.Count}.");
    var listed = Write(new FileCopiesDetailPart(), connection, "minnex_item_a").AsArray();
    var ids = listed.Select(node => Text(node!.AsObject(), "fileCopyId")).ToArray();
    Require(listed.Count == FileCopiesDetailPart.Listed + 1 && ids[0] == "file_copy_a", $"The detail lists the first {FileCopiesDetailPart.Listed} files in the compare view's order, and the clip: got {listed.Count}.");
    Require(Text(listed[^1]!.AsObject(), "captureRole") == "motion_clip", "The Live Photo's clip is listed although it comes last, since the picture plays it.");
    Require(ids.SequenceEqual(all.Take(FileCopiesDetailPart.Listed).Select(node => Text(node!.AsObject(), "fileCopyId")).Append("file_copy_z")), "The listed files are the first ones of the compare view's order.");
    Require(CopiesQueries.ValuesView(connection, "minnex_item_a")["counts"]!["files"]!.GetValue<long>() == 16, "The values part counts every file, so the view can say how many are not listed.");
  }

  private static void TheDetailListsTheFilesItsValuesCameFromAndPairsOnlyAmongListedFiles()
  {
    using var library = new CopyStageTestLibrary();
    for (var copy = 0; copy < 15; copy++)
    {
      var key = $"c{copy:00}";
      library.AddFile(key, $"Backup/{key}.JPG", CopyStageTestLibrary.Capture(time: "2020-06-03T14:03:22"));
      if (copy > 0)
      {
        library.MinnexItems.Merge("minnex_item_c00", $"minnex_item_{key}", "test");
      }
    }

    library.Run(library.FuseStage(), library.ItemFor("minnex_item_c00"));
    string[] Listed(JsonArray nodes) => nodes.Select(node => Text(node!.AsObject(), "fileCopyId")!).ToArray();
    using var connection = library.Open();
    var plain = Write(new FileCopiesDetailPart(), connection, "minnex_item_c00").AsArray();
    var left = Enumerable.Range(0, 15).Select(copy => $"file_copy_c{copy:00}").Except(Listed(plain)).ToArray();
    Require(plain.Count == FileCopiesDetailPart.Listed && left.Length == 3, $"Fifteen files list twelve, got {plain.Count}.");

    // The time was read from a file that is not among the first, and a pair decision joins two files that are not listed.
    library.Execute("UPDATE effective_values SET provenance = jsonb($doc) WHERE minnex_item_id = 'minnex_item_c00';", ("$doc", $"{{\"capturedAt\":{{\"fileCopyId\":\"{left[0]}\"}}}}"));
    var pair = left[1].CompareTo(left[2], StringComparison.Ordinal) < 0 ? (left[1], left[2]) : (left[2], left[1]);
    library.Execute(
        "INSERT INTO copy_pair_decisions (file_copy_a_id, file_copy_b_id, revision_a_id, revision_b_id, outcome, signal, compared, decided_at) VALUES ($a, $b, 'r1', 'r2', 'joined', 'same_bytes', 0, '2026-01-01T00:00:00.000Z'), ($c, $b, 'r1', 'r2', 'joined', 'same_bytes', 0, '2026-01-01T00:00:00.000Z');",
        ("$a", pair.Item1),
        ("$b", pair.Item2),
        ("$c", "file_copy_c00"));
    var detail = Write(new FileCopiesDetailPart(), connection, "minnex_item_c00").AsArray();
    var ids = Listed(detail);
    Require(ids.Contains(left[0]) && detail.Count == FileCopiesDetailPart.Listed + 1, "The file the time was read from is listed, so the detail can name it.");
    var named = detail.SelectMany(node => node!["pairDecisions"]!.AsArray().Select(decision => Text(decision!.AsObject(), "otherFileCopyId")));
    Require(named.All(ids.Contains), "A listed file's pair decisions name only files that are listed.");
  }

  private static void TheDetailsDimensionHoldsBurstsScansExactCopiesAndGps()
  {
    using var library = new CopyStageTestLibrary();
    var frames = new[] { ("a", "2021-07-01T10:00:00"), ("b", "2021-07-01T10:00:01") }
        .Select(frame => library.AddFile(frame.Item1, $"DCIM/{frame.Item1}.JPG", CopyStageTestLibrary.Capture(time: frame.Item2, burstId: "burst-1")))
        .ToArray();
    var scan = library.AddFile("s", "Scans/s.tif", CopyStageTestLibrary.Capture(time: "1987-07-01", precision: CapturePrecision.Date, origin: CaptureOrigins.Scan, make: "Epson", model: "Perfection V600", sourceKind: "scan", momentFromTime: false));
    var first = library.AddFile("x", "x/IMG_9.JPG", CopyStageTestLibrary.Capture(time: "2019-01-01T08:00:00"), contentHash: SameBytes);
    var second = library.AddFile("y", "y/IMG_9.JPG", CopyStageTestLibrary.Capture(time: "2019-01-01T08:00:00"), contentHash: SameBytes);
    var located = library.AddFile("g", "g.JPG", CopyStageTestLibrary.Capture(time: "2019-02-01T08:00:00"), new ResolvedValuesSeed(Latitude: 60.1, Longitude: 11.2));
    var unfused = library.AddFile("u", "u.JPG", CopyStageTestLibrary.Capture(time: "2019-03-01T08:00:00"), new ResolvedValuesSeed(Latitude: 60.2, Longitude: 11.3));
    library.Run(library.DuplicatesStage(), first, second);
    library.Run(library.FuseStage(), frames.Append(scan).Append(first).Append(located).ToArray());

    // The item not fused yet holds the values resolution gave it from its one file.
    library.Execute("UPDATE minnex_items SET latitude = 60.2, longitude = 11.3 WHERE id = 'minnex_item_u';");
    library.Run(library.StacksStage(), frames);

    var items = new[] { "a", "b", "s", "x", "g", "u" }.Select(key => new FacetItem($"minnex_item_{key}", (int)library.OrdinalOf($"minnex_item_{key}"))).ToArray();
    var batch = new FacetIndexBatch();
    using (var connection = library.Open())
    {
      new DetailsFacetSource().Fill(batch, connection, items, CancellationToken.None);
    }

    var leaves = LeavesOf(batch, DetailsFacetSource.Detail);
    string Leaves(string key) => string.Join(",", leaves[items.Single(item => item.MinnexItemId == $"minnex_item_{key}").Ordinal]);
    Require(Leaves("a") == DetailsFacetSource.Burst && Leaves("b") == DetailsFacetSource.Burst, "Both frames are in Bursts.");
    Require(Leaves("s") == DetailsFacetSource.Scan, "The scan is in Scans and prints.");
    Require(Leaves("x") == DetailsFacetSource.Copies, "The item in two byte-identical files is in Exact copies.");
    Require(Leaves("g") == DetailsFacetSource.Gps && Leaves("u") == DetailsFacetSource.Gps, "Items with a position have GPS, fused or not.");
    Require(batch.NodeUpserts[DetailsFacetSource.Detail].Select(node => node.Label).SequenceEqual(new[] { "Bursts", "Scans and prints", "Exact copies", "Has GPS", "Named from a region with no detected face" }), "The five details are its values, in order.");
    var stackId = (int)library.OrdinalOf("minnex_item_a");
    Require(
        batch.Stacks[items[0].Ordinal] == (stackId, 2f) && batch.Stacks[items[1].Ordinal] == (stackId, 1f) && batch.Stacks[items[3].Ordinal] == (0, 0f),
        "The frames are put in their stack with their cover scores; other items in none.");
  }

  private static void TheDetailPartsWriteTheViews()
  {
    using var library = new CopyStageTestLibrary();
    SeedLivePhoto(library);
    using var connection = library.Open();
    var fileCopies = Write(new FileCopiesDetailPart(), connection, "minnex_item_a").AsArray();
    Require(
        fileCopies.Count == 4 && Text(fileCopies[0]!.AsObject(), "fileCopyId") == "file_copy_a" && fileCopies[0]!["isCanonical"]!.GetValue<bool>() && Text(fileCopies[0]!.AsObject(), "state") == "present",
        "The fileCopies part lists the minnex item's file copies as the listing did, with their values.");
    Require(Text(Write(new SimilarDetailPart(), connection, "minnex_item_a").AsObject(), "state") == "waiting", "The similar part says it waits for look-alikes.");
    Require(Text(Write(new ValuesDetailPart(), connection, "minnex_item_a").AsObject(), "state") == "fused", "The values part carries the fused values.");
    Require(Text(Write(new StackDetailPart(), connection, "minnex_item_a").AsObject(), "state") == "none", "The stack part says the item is in no stack.");
    Require(new IMinnexItemDetailPart[] { new FileCopiesDetailPart(), new SimilarDetailPart(), new ValuesDetailPart(), new StackDetailPart() }.Select(part => part.Include).SequenceEqual(new[] { "fileCopies", "similar", "values", "stack" }), "The parts' include names.");
  }

  /// <summary>The detail parts and the Details source are built by the application's services, with the image readings when a stage gives them.</summary>
  private static void TheServicesBuildThePartsWithAndWithoutReadings()
  {
    using var library = new CopyStageTestLibrary();
    foreach (var readings in new IItemReadings?[] { null, library.Readings })
    {
      var services = new ServiceCollection();
      if (readings is not null)
      {
        services.AddSingleton(readings);
      }

      services.AddSingleton<IFacetSource, DetailsFacetSource>();
      services.AddSingleton<IMinnexItemDetailPart, FileCopiesDetailPart>();
      services.AddSingleton<IMinnexItemDetailPart, SimilarDetailPart>();
      services.AddSingleton<IMinnexItemDetailPart, ValuesDetailPart>();
      services.AddSingleton<IMinnexItemDetailPart, StackDetailPart>();
      using var provider = services.BuildServiceProvider();
      var parts = provider.GetServices<IMinnexItemDetailPart>().ToArray();
      Require(parts.Select(part => part.Include).SequenceEqual(new[] { "fileCopies", "similar", "values", "stack" }), "The services build every detail part.");
      Require(provider.GetServices<IFacetSource>().Single().Dimensions.Single().Key == DetailsFacetSource.Detail, "The services build the Details source.");
    }
  }

  /// <summary>Every minnex item checked and shown, as the sensitivity assessment leaves an ordinary photo.</summary>
  /// <summary>
  /// A Picasa original and its edited version joined by their statements: the compare view and the detail's fileCopies
  /// part carry each file's statements and whether it is an edited version, also on the file split off.
  /// </summary>
  private static void TheCompareViewCarriesTheVersionStatements()
  {
    using var library = new CopyStageTestLibrary();
    var original = library.AddFile("a", "Album/.picasaoriginals/P1010227.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
    var edited = library.AddFile("b", "Album/P1010227.jpg", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
    library.Run(library.DuplicatesStage(), original, edited);
    var queries = new CopiesQueries(library.DatabasePath);

    static JsonObject Node(JsonNode? list, string fileCopyId) =>
        list!.AsArray().Select(node => node!.AsObject()).Single(node => Text(node, "fileCopyId") == fileCopyId);
    static string Statements(JsonObject node) => string.Join(";", node["versionStatements"]!.AsArray().Select(statement =>
        $"{Text(statement!.AsObject(), "statement")}|{Text(statement.AsObject(), "source")}|{Text(statement.AsObject(), "originalFileCopyId") ?? "null"}"));

    var view = queries.FileCopies("minnex_item_a")!;
    var stated = Node(view["fileCopies"], "file_copy_b");
    var kept = Node(view["fileCopies"], "file_copy_a");
    Require(stated["isEditedVersion"]!.GetValue<bool>() && Statements(stated) == "edited_version|picasa_originals|file_copy_a", $"The edited version carries its statement: {stated.ToJsonString()}.");
    Require(!kept["isEditedVersion"]!.GetValue<bool>() && Statements(kept) == "original|picasa_originals|null", $"The original carries its statement and is no edited version: {kept.ToJsonString()}.");
    var decision = stated["pairDecisions"]!.AsArray().Select(node => node!.AsObject()).Single(node => Text(node, "otherFileCopyId") == "file_copy_a");
    Require(Text(decision, "signal") == "edited_version" && Text(decision, "source") == "explicit_metadata", $"The pair's decision names its signal and source: {decision.ToJsonString()}.");
    using (var connection = library.Open())
    {
      var part = Write(new FileCopiesDetailPart(), connection, "minnex_item_a");
      Require(Node(part, "file_copy_b")["isEditedVersion"]!.GetValue<bool>() && Statements(Node(part, "file_copy_b")) == Statements(stated), "The fileCopies part of the detail carries both fields.");
    }

    library.Command("splitFileCopy", new { fileCopyId = "file_copy_b" }, "minnex_item_a");
    var split = Node(queries.FileCopies("minnex_item_a")!["splitOff"], "file_copy_b");
    Require(split["isEditedVersion"]!.GetValue<bool>() && Statements(split) == "edited_version|picasa_originals|file_copy_a", $"The file split off carries the same two fields: {split.ToJsonString()}.");
  }

  private static void TheCompareViewTagsTheNewSources()
  {
    static JsonObject Node(JsonNode? list, string fileCopyId) =>
        list!.AsArray().Select(node => node!.AsObject()).Single(node => Text(node, "fileCopyId") == fileCopyId);
    static string Statements(JsonObject node) => string.Join(";", node["versionStatements"]!.AsArray().Select(statement =>
        $"{Text(statement!.AsObject(), "statement")}|{Text(statement.AsObject(), "source")}|{Text(statement.AsObject(), "originalFileCopyId") ?? "null"}"));

    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", "Export/wedding.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
      var edited = library.AddFile("b", "Export/wedding_edited.jpeg", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
      library.Execute(
          """
          INSERT INTO apple_photos_records (revision_id, apple_uuid, original_filename, hidden, burst_id, burst_picked, burst_default_pick, favorite, record)
          VALUES ('file_copy_revision_a', 'E9BC5C36-7CD1-40A1-A72B-8B8FAC227D51', 'wedding.jpg', 0, NULL, 0, 0, 0, '{"schema":"osxphotos-runner/full-sidecar/v1","uuid":"E9BC5C36-7CD1-40A1-A72B-8B8FAC227D51","exported_variant":"original"}'),
                 ('file_copy_revision_b', 'E9BC5C36-7CD1-40A1-A72B-8B8FAC227D51', 'wedding.jpg', 0, NULL, 0, 0, 0, '{"schema":"osxphotos-runner/full-sidecar/v1","uuid":"E9BC5C36-7CD1-40A1-A72B-8B8FAC227D51","exported_variant":"edited"}');
          """);
      library.Run(library.DuplicatesStage(), original, edited);

      var view = new CopiesQueries(library.DatabasePath).FileCopies("minnex_item_a")!;
      var editedNode = Node(view["fileCopies"], "file_copy_b");
      var originalNode = Node(view["fileCopies"], "file_copy_a");
      Require(editedNode["isEditedVersion"]!.GetValue<bool>() && Statements(editedNode) == "edited_version|osxphotos|file_copy_a", $"The osxphotos edited file is tagged: {editedNode.ToJsonString()}.");
      Require(!originalNode["isEditedVersion"]!.GetValue<bool>() && Statements(originalNode) == "original|osxphotos|null", $"The osxphotos original is not tagged edited: {originalNode.ToJsonString()}.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", "DCIM/IMG_1234.JPG", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
      var edited = library.AddFile("b", "DCIM/IMG_E1234.JPG", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
      library.Execute("INSERT INTO companion_file_stamps (file_copy_id, stamp) VALUES ('file_copy_b', 'aae=512:987654321');");
      library.Run(library.DuplicatesStage(), original, edited);

      var view = new CopiesQueries(library.DatabasePath).FileCopies("minnex_item_a")!;
      var editedNode = Node(view["fileCopies"], "file_copy_b");
      var originalNode = Node(view["fileCopies"], "file_copy_a");
      Require(editedNode["isEditedVersion"]!.GetValue<bool>() && Statements(editedNode) == "edited_version|apple_edited|file_copy_a", $"The Apple edited file is tagged: {editedNode.ToJsonString()}.");
      Require(!originalNode["isEditedVersion"]!.GetValue<bool>() && Statements(originalNode) == "original|apple_edited|null", $"The Apple original is not tagged edited: {originalNode.ToJsonString()}.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", "Takeout/000000540502.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
      var edited = library.AddFile("b", "Takeout/000000540502-edited.jpg", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
      library.Execute("INSERT INTO file_derivation_facts (revision_id, fact, value, source) VALUES ('file_copy_revision_b', 'takeout_json', '000000540502.jpg.supplemental-metadata.json', 'takeout_json');");
      library.Run(library.DuplicatesStage(), original, edited);

      var view = new CopiesQueries(library.DatabasePath).FileCopies("minnex_item_a")!;
      var editedNode = Node(view["fileCopies"], "file_copy_b");
      var originalNode = Node(view["fileCopies"], "file_copy_a");
      Require(editedNode["isEditedVersion"]!.GetValue<bool>() && Statements(editedNode) == "edited_version|google_takeout|file_copy_a", $"The Google Takeout edited file is tagged: {editedNode.ToJsonString()}.");
      Require(!originalNode["isEditedVersion"]!.GetValue<bool>() && Statements(originalNode) == "original|google_takeout|null", $"The Google Takeout original is not tagged edited: {originalNode.ToJsonString()}.");
    }

    using (var library = new CopyStageTestLibrary())
    {
      var original = library.AddFile("a", "Originals/photoshop-original.jpg", CopyStageTestLibrary.Capture(time: "2010-09-04T10:00:00"));
      var derived = library.AddFile("b", "Exports/photoshop-derived.jpg", CopyStageTestLibrary.Capture(time: "2013-07-05T22:15:09", make: null, model: null));
      library.Execute("""
          INSERT INTO file_derivation_facts (revision_id, fact, value, source) VALUES
              ('file_copy_revision_a', 'document_id', 'xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4', 'file'),
              ('file_copy_revision_a', 'instance_id', 'xmp.iid:1f9c2a44-5b8e-4d21-8c30-7e4a9b1023d1', 'file'),
              ('file_copy_revision_b', 'original_document_id', 'xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4', 'file'),
              ('file_copy_revision_b', 'derived_from_document_id', 'xmp.did:8a24e1b0-7c4d-4f12-9a01-3b6e5c9012a4', 'file'),
              ('file_copy_revision_b', 'derived_from_instance_id', 'xmp.iid:1f9c2a44-5b8e-4d21-8c30-7e4a9b1023d1', 'file');
          """);
      library.Run(library.DuplicatesStage(), original, derived);

      var view = new CopiesQueries(library.DatabasePath).FileCopies("minnex_item_a")!;
      var editedNode = Node(view["fileCopies"], "file_copy_b");
      var originalNode = Node(view["fileCopies"], "file_copy_a");
      Require(editedNode["isEditedVersion"]!.GetValue<bool>() && Statements(editedNode) == "edited_version|xmp|file_copy_a", $"The XMP derived file is tagged: {editedNode.ToJsonString()}.");
      Require(!originalNode["isEditedVersion"]!.GetValue<bool>() && Statements(originalNode) == "original|xmp|null", $"The XMP original is not tagged edited: {originalNode.ToJsonString()}.");
    }
  }

  private static void ShowAll(CopyStageTestLibrary library) => library.Execute("""
      INSERT OR REPLACE INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at)
      SELECT id, 1, NULL, 'p', 'no_faces', 'not_installed', 'not_sensitive', 0, '2026-01-01T00:00:00.000Z' FROM minnex_items;
      """);

  private static JsonNode Write(IMinnexItemDetailPart part, Microsoft.Data.Sqlite.SqliteConnection connection, string minnexItemId)
  {
    var buffer = new ArrayBufferWriter<byte>();
    using (var writer = new Utf8JsonWriter(buffer))
    {
      part.Write(writer, connection, minnexItemId, CancellationToken.None);
    }

    return JsonNode.Parse(buffer.WrittenSpan)!;
  }

  /// <summary>The leaves each item holds in a dimension of a batch, by ordinal.</summary>
  private static Dictionary<int, string[]> LeavesOf(FacetIndexBatch batch, string dimension)
  {
    var changes = batch.Leaves[dimension];
    var leaves = new Dictionary<int, string[]>();
    for (var index = 0; index < changes.Ordinals.Count; index++)
    {
      var start = index == 0 ? 0 : changes.Ends[index - 1];
      leaves[changes.Ordinals[index]] = changes.Ids.Skip(start).Take(changes.Ends[index] - start).ToArray();
    }

    return leaves;
  }

  /// <summary>A file copy's pair decisions as "by|outcome|signal", keyed by the other file copy.</summary>
  private static Dictionary<string, string> Decisions(JsonObject copy) =>
      copy["pairDecisions"]!.AsArray()
          .Select(node => node!.AsObject())
          .GroupBy(node => Text(node, "otherFileCopyId")!)
          .ToDictionary(group => group.Key, group => string.Join(";", group.Select(node => $"{Text(node, "by")}|{Text(node, "outcome")}|{Text(node, "signal")}")), StringComparer.Ordinal);

  private static string? Text(JsonObject node, string name) => node[name]?.GetValue<string>();

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
