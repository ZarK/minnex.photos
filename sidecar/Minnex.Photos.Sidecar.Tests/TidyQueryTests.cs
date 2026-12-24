using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Photos.Sidecar;
using Microsoft.Data.Sqlite;

/// <summary>
/// The Tidy queries over a library whose items, times, places and user intent are written the way
/// the stages and the intent service write them, with look-alikes and readings given as evidence.
/// </summary>
internal static class TidyQueryTests
{
  public static void Run()
  {
    TheWhenRoomListsDaysOfPhotosWaitingForATime();
    TheLeaveOutRoomSortsItsPiles();
    ClutterBreaksOutSocialAppsAtTenAndFiltersExactSets();
    MomentsSplitWhereAnHourPassesAndThePlanFollowsTimeAndLookAlikes();
    APlaceIsOfferedFromTheWeekAndTheWeeksAround();
    HomesAndFileNamesSpeakForAPlace();
    TimeHintsFollowWhatTheLookAlikesAgreeOn();
    TimeHintsReadNamesNumbersAndPlaces();
    ScansComeInSessionsWithTheirDatesAndHints();
    TheFacetGivesEveryItemItsRows();
    TheRoomsAreWorkedOutOncePerChangeOfTheLibrary();
    ARequestThatGoesAwayLeavesTheWorkRunning();
    ADayIsAQuestionWhenTheCamerasNumbersSayWhen();
    TimesOfManyPhotosAreReadAtOnce();
    ScansAreReadOncePerChangeOfTheLibrary();
    AStampedValueAnswersOlderStampsAndNeverGoesBack();
    AStampedValueWaitsBetweenComputationsAndAfterFailures();
    AStampedValueOfAnotherViewOrOtherStageWorkIsWorkedOutAgain();
    ChangesWhileANextValueWaitsAreWorkedOutInItsPlace();
    AScanPageFromStaleListsShowsTheDateJustGiven();
    LeaveOutAnswersBeforeTheLibraryViewIsBuilt();
    AFirstListIsWorkedOutWhileThePageSaysSo();
    ACardShowsWhatItsListWorkedOut();
    WhatTheLibraryHoldsAsAWholeIsReadOncePerChange();
    AFailedReadOfTheWholeLibraryHoldsNoCardUp();
    EveryItemIsReadAsEachItemIs();
    AQuietLibraryIsNotWorkedOutAgain();
    TheOwnNameComesFromThePhotosFileName();
    WhenRoomIncludesUnknownOriginPhotosAndTimedFilenameOtherDayVotes();
    Console.WriteLine("Tidy query tests passed.");
  }

  private static void AStampedValueAnswersOlderStampsAndNeverGoesBack()
  {
    var value = new TidyStampedValue<string>("a test value", stamp => Task.FromResult($"{stamp.View}/{stamp.Intent}"));
    var s1 = new TidyStamp(1, 1, 1, string.Empty);
    var s2 = new TidyStamp(1, 2, 1, string.Empty);
    var s3 = new TidyStamp(1, 3, 2, string.Empty);
    Require(value.GetAsync(s2, fresh: true, CancellationToken.None).GetAwaiter().GetResult() == ("2/1", false), "The first value is worked out for its stamp.");
    Require(value.GetAsync(s1, fresh: true, CancellationToken.None).GetAwaiter().GetResult() == ("2/1", false) && value.Computations == 1, "An older stamp takes the newer value as it is.");
    Require(value.GetAsync(s3, fresh: true, CancellationToken.None).GetAwaiter().GetResult().Value == "3/2" && value.Computations == 2, "A newer stamp is worked out.");
    Require(value.GetAsync(s2, fresh: false, CancellationToken.None).GetAwaiter().GetResult() == ("3/2", false) && value.Computations == 2, "Nothing is worked out again for an older stamp.");
    Require(!new TidyStamp(1, 9, 9, "x").Covers(new TidyStamp(1, 1, 1, "y")), "A change of a person is never taken as covered.");
  }

  private static void AStampedValueWaitsBetweenComputationsAndAfterFailures()
  {
    var starts = new List<long>();
    var fail = false;
    var value = new TidyStampedValue<string>("a test value", async stamp =>
    {
      lock (starts)
      {
        starts.Add(System.Diagnostics.Stopwatch.GetTimestamp());
      }

      await Task.Delay(100).ConfigureAwait(false);
      return fail ? throw new InvalidOperationException("The library could not be read.") : $"{stamp.View}";
    });
    value.GetAsync(new TidyStamp(1, 1, 0, string.Empty), fresh: true, CancellationToken.None).GetAwaiter().GetResult();
    // Three changes while the next computation waits its turn: the last value answers, and only the newest is worked out.
    for (var view = 2; view <= 4; view++)
    {
      var (last, stale) = value.GetAsync(new TidyStamp(1, view, 0, string.Empty), fresh: false, CancellationToken.None).GetAwaiter().GetResult();
      Require(last == "1" && stale, "The last value answers at once while the next waits its turn.");
    }

    Require(value.GetAsync(new TidyStamp(1, 4, 0, string.Empty), fresh: true, CancellationToken.None).GetAwaiter().GetResult().Value == "4", "Then the newest change is worked out.");
    var apart = System.Diagnostics.Stopwatch.GetElapsedTime(starts[0], starts[1]);
    Require(value.Computations == 2 && apart >= TimeSpan.FromMilliseconds(250), $"The next computation waits twice as long as the last took, and takes every change asked for meanwhile: {value.Computations} computations, {apart.TotalMilliseconds} ms apart.");

    // A failure: the last value answers, and the next try waits.
    fail = true;
    var failing = new TidyStamp(1, 5, 0, string.Empty);
    var failed = false;
    try
    {
      value.GetAsync(failing, fresh: true, CancellationToken.None).GetAwaiter().GetResult();
    }
    catch (InvalidOperationException)
    {
      failed = true;
    }

    Require(failed && value.Computations == 3 && value.BackingOff, "A computation that fails says so to who waits for it, and the next try is not due yet.");
    for (var i = 0; i < 5; i++)
    {
      Require(value.GetAsync(failing, fresh: false, CancellationToken.None).GetAwaiter().GetResult() == ("4", true), "After a failure the last value answers.");
    }

    Thread.Sleep(300);
    Require(value.Computations == 3, $"Requests after a failure do not try again at once; worked out {value.Computations} times.");
  }

  private static void AStampedValueOfAnotherViewOrOtherStageWorkIsWorkedOutAgain()
  {
    var value = new TidyStampedValue<string>("a test value", stamp => Task.FromResult($"{stamp.Index}:{stamp.View}:{stamp.EndedJobs}:{stamp.SweepPasses}"));
    value.GetAsync(new TidyStamp(1, 5, 0, string.Empty), fresh: true, CancellationToken.None).GetAwaiter().GetResult();
    Require(value.GetAsync(new TidyStamp(2, 3, 0, string.Empty), fresh: true, CancellationToken.None).GetAwaiter().GetResult().Value == "2:3:0:0", "A rebuilt library view starts its versions over: its stamps are never covered by the old view's.");
    Thread.Sleep(300);
    Require(value.GetAsync(new TidyStamp(2, 3, 0, string.Empty), fresh: false, CancellationToken.None).GetAwaiter().GetResult() == ("2:3:0:0", false) && value.Computations == 2, $"A value stands for as long as its stamp does, however long ago it was worked out; worked out {value.Computations} times.");
    Require(value.GetAsync(new TidyStamp(2, 3, 0, string.Empty, 4), fresh: true, CancellationToken.None).GetAwaiter().GetResult().Value == "2:3:4:0" && value.Computations == 3, "A job that ended since is never taken as covered.");
    Require(value.GetAsync(new TidyStamp(2, 3, 0, string.Empty, 4, 2), fresh: true, CancellationToken.None).GetAwaiter().GetResult().Value == "2:3:4:2" && value.Computations == 4, "Nor is a pass a story sweep committed since.");
    Require(value.Covering(new TidyStamp(2, 3, 0, string.Empty, 4, 2)) == "2:3:4:2" && value.Covering(new TidyStamp(2, 4, 0, string.Empty, 4, 2)) is null && value.Computations == 4,
        "The value of a stamp is there to read while it covers the stamp, and asking for it works nothing out.");
    Require(value.GetAsync(new TidyStamp(2, 3, 0, string.Empty, 3, 1), fresh: false, CancellationToken.None).GetAwaiter().GetResult() == ("2:3:4:2", false) && value.Computations == 4,
        "A request that read the library before jobs ended and a sweep passed takes the newer value as it is, and nothing is worked out again.");
  }

  private static void ChangesWhileANextValueWaitsAreWorkedOutInItsPlace()
  {
    var value = new TidyStampedValue<string>("a test value", async stamp =>
    {
      await Task.Delay(100).ConfigureAwait(false);
      return $"{stamp.View}:{stamp.EndedJobs}:{stamp.SweepPasses}";
    });
    value.GetAsync(new TidyStamp(1, 1, 0, string.Empty), fresh: true, CancellationToken.None).GetAwaiter().GetResult();
    // While the next computation waits its turn, a job ends and a sweep passes, one after the other.
    foreach (var stamp in new[] { new TidyStamp(1, 2, 0, string.Empty), new TidyStamp(1, 2, 0, string.Empty, 1), new TidyStamp(1, 2, 0, string.Empty, 2, 1) })
    {
      Require(value.GetAsync(stamp, fresh: false, CancellationToken.None).GetAwaiter().GetResult() == ("1:0:0", true), "The last value answers at once while the next waits its turn.");
    }

    Require(value.GetAsync(new TidyStamp(1, 2, 0, string.Empty, 2, 1), fresh: true, CancellationToken.None).GetAwaiter().GetResult().Value == "2:2:1" && value.Computations == 2,
        $"The newest stamp asked for while the next computation waited is worked out in its place, once; worked out {value.Computations} times.");
  }

  private static void AScanPageFromStaleListsShowsTheDateJustGiven()
  {
    using var library = new TidyTestLibrary();
    foreach (var (key, at) in new[] { ("s1", "2008-03-03T10:00:00"), ("s2", "2008-03-03T10:20:00") })
    {
      library.Item(key, at, "datetime", "exif");
      ThumbnailTestSupport.Execute(library.Path, $"""
          UPDATE minnex_items SET camera_make = 'EPSON', camera_model = 'Perfection V600' WHERE id = 'minnex_item_{key}';
          INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
          SELECT shown_revision_id, 1, 1, 'jpg', 'photo', 0, 'scan', 'Epson Scan', 0, 'scanner', 'scan', jsonb('[]'), jsonb('[]'), '2026-09-29T12:00:00.000Z' FROM minnex_items WHERE id = 'minnex_item_{key}';
          """);
    }

    var scans = library.Scans;
    scans.Sessions("undated", 0, 20);
    library.Run("setRoughDate", new { precision = "year", year = 1987 }, "s1");
    var page = scans.SessionsAsync("undated", 0, 20, fresh: false, CancellationToken.None).GetAwaiter().GetResult();
    var photos = page["sessions"]![0]!["photos"]!.AsArray().ToDictionary(photo => photo!["minnexItemId"]!.GetValue<string>(), photo => photo!["date"]);
    Require(page["stale"]?.GetValue<bool>() == true && photos["minnex_item_s1"]?["year"]?.GetValue<int>() == 1987 && photos["minnex_item_s2"] is null && page["sessions"]![0]!["notDated"]!.GetValue<int>() == 1,
        $"A page of the lists worked out before the answer shows the date just given: {page.ToJsonString()}.");
    var reads = scans.Reads;
    var hints = scans.Hints("minnex_item_s1")!["hints"]!.AsArray();
    Require(scans.Reads == reads && hints.Any(hint => hint!["kind"]?.GetValue<string>() == "own_answers"), $"A session's hints are found in the last lists, with the dates its scans have now; read every scan {scans.Reads - reads} more times: {hints.ToJsonString()}.");
  }

  private static void LeaveOutAnswersBeforeTheLibraryViewIsBuilt()
  {
    using var library = new TidyTestLibrary();
    library.Item("a", "2020-01-01", "date", "exif");
    var room = library.WithUnstartedFeed().Needs("out");
    Require(room["stale"]?.GetValue<bool>() == true && room["total"]!.GetValue<int>() == 0, $"Leave out? answers at once while the library view is built, and says the piles are not counted yet: {room.ToJsonString()}.");
  }

  private static void TheRoomsAreWorkedOutOncePerChangeOfTheLibrary()
  {
    using var library = new TidyTestLibrary();
    library.Item("a", "2019-07-01T10:00:00", "datetime", "exif", gps: (59.9, 10.7));
    library.Item("b", "2019-07-01", "date", "exif");
    library.Item("c", "2019-07-02", "date", "exif");
    library.Item("h", "2019-07-02T12:00:00", "datetime", "exif");
    library.Evidence.Like("b", ("a", 0.9));
    library.Evidence.Like("c", ("h", 0.9));
    var queries = library.Queries;

    var first = queries.Needs("time", limit: 1);
    var again = queries.NeedsAsync("time", "open", "newest", 1, 1, cameraOnly: false, fresh: false, CancellationToken.None).GetAwaiter().GetResult();
    queries.Needs("place");
    Require(queries.ItemReads == 1, $"Pages and rooms of an unchanged library read its items once; read {queries.ItemReads} times.");
    Require(first["counts"]!["days"]!.GetValue<int>() == 2 && again["stale"] is null, "The counts of the room, worked out for the library as it is.");
    Require(first["days"]![0]!["day"]!.GetValue<string>() == "2019-07-02" && again["days"]![0]!["day"]!.GetValue<string>() == "2019-07-01", "Pages are read off the one list: newest first.");

    // A change: the last list answers at once and says it is stale, while the new one is worked out.
    library.Run("leaveForNow", new { room = "time" }, "c");
    var stale = queries.NeedsAsync("time", "open", "newest", 0, 10, cameraOnly: false, fresh: false, CancellationToken.None).GetAwaiter().GetResult();
    Require(stale["stale"]?.GetValue<bool>() == true && stale["counts"]!["days"]!.GetValue<int>() == 2, $"The last list answers while the library changed: {stale.ToJsonString()}.");
    var fresh = queries.Needs("time");
    Require(fresh["counts"]!["days"]!.GetValue<int>() == 1 && fresh["counts"]!["leftForNowDays"]!.GetValue<int>() == 1 && fresh["stale"] is null, $"Then the new list: {fresh.ToJsonString()}.");
    Require(queries.ItemReads == 2, $"One more read for the one change; read {queries.ItemReads} times.");
    var settled = queries.NeedsAsync("time", "open", "newest", 0, 10, cameraOnly: false, fresh: false, CancellationToken.None).GetAwaiter().GetResult();
    Require(settled["stale"] is null && settled["counts"]!["days"]!.GetValue<int>() == 1, "Once worked out, the new list answers without waiting.");
  }

  private static void ARequestThatGoesAwayLeavesTheWorkRunning()
  {
    using var library = new TidyTestLibrary();
    library.Item("a", "2019-07-01T10:00:00", "datetime", "exif", gps: (59.9, 10.7));
    library.Item("b", "2019-07-01", "date", "exif");
    library.Evidence.Like("b", ("a", 0.9));
    var queries = library.Queries;
    using var gone = new CancellationTokenSource();
    gone.Cancel();
    var cancelled = false;
    try
    {
      queries.NeedsAsync("time", "open", "newest", 0, 10, cameraOnly: false, fresh: false, gone.Token).GetAwaiter().GetResult();
    }
    catch (OperationCanceledException)
    {
      cancelled = true;
    }

    Require(cancelled, "A request that went away stops waiting.");
    Require(queries.Needs("time")["counts"]!["days"]!.GetValue<int>() == 1 && queries.ItemReads == 1, $"The work it started goes on, and the next request takes its answer instead of starting over; read {queries.ItemReads} times.");
  }

  private static void ADayIsAQuestionWhenTheCamerasNumbersSayWhen()
  {
    using var library = new TidyTestLibrary();
    library.Item("IMG_0100", "2019-07-01T10:00:00", "datetime", "exif");
    library.Item("IMG_0110", "2019-07-01T10:20:00", "datetime", "exif");
    library.Item("IMG_0105", "2019-07-01", "date", "exif");
    library.Item("IMG_0107", "2019-07-01", "date", "exif");
    library.Item("DSC_0001", "2019-08-01", "date", "exif");
    var room = library.Queries.Needs("time");
    Require(room["days"]!.AsArray().Select(day => day!["day"]!.GetValue<string>()).SequenceEqual(new[] { "2019-07-01" }) && room["counts"]!["waiting"]!.GetValue<int>() == 2 && room["counts"]!["nothingToGoBy"]!.GetValue<int>() == 1,
        $"A day whose photos the camera numbered between photos with a time is a question; a photo nothing speaks for is not: {room.ToJsonString()}.");
    var hints = library.Queries.TimeHints("2019-07-01")["suggestions"]!.AsArray().ToDictionary(entry => entry!["minnexItemId"]!.GetValue<string>(), entry => entry!["at"]!.GetValue<string>());
    Require(hints["minnex_item_IMG_0105"] == "2019-07-01T10:10:00" && hints["minnex_item_IMG_0107"] == "2019-07-01T10:14:00", $"Each photo of a camera roll is put by its own number among the camera's photos read once: {string.Join(", ", hints)}.");
  }

  private static void TimesOfManyPhotosAreReadAtOnce()
  {
    using var library = new TidyTestLibrary();
    library.Item("a", "2019-07-01T10:00:00", "datetime", "exif");
    library.Item("b", "2019-07-02", "date", "exif");
    library.Item("n", null, null, null);
    library.Run("setCaptureTime", new { at = "2019-07-03T12:00:00" }, "n");
    var times = library.Queries.CaptureTimes(new[] { "minnex_item_b", "minnex_item_a", "minnex_item_nowhere", "minnex_item_n" })["times"]!.AsArray()
        .ToDictionary(entry => entry!["minnexItemId"]!.GetValue<string>(), entry => (Local: entry!["local"]?.GetValue<string>(), Precision: entry!["precision"]!.GetValue<string>()));
    Require(times.Keys.SequenceEqual(new[] { "minnex_item_b", "minnex_item_a", "minnex_item_n" }), $"The photos come in the order asked for, and one that does not exist is left out: {string.Join(", ", times.Keys)}.");
    Require(times["minnex_item_a"] == ("2019-07-01T10:00:00", "datetime") && times["minnex_item_b"] == ("2019-07-02", "date"), "The time and precision a photo shows.");

    // A time the user gave puts the photo on its day.
    using var connection = PipelineSqlite.OpenRead(library.Path);
    Require(library.Queries.Library.OnDays(connection, new[] { "2019-07-03" }, CancellationToken.None).Select(item => item.MinnexItemId).SequenceEqual(new[] { "minnex_item_n" }), "The photos of a day include those the user gave a time on it.");
  }

  private static void ScansAreReadOncePerChangeOfTheLibrary()
  {
    using var library = new TidyTestLibrary();
    foreach (var (key, at) in new[] { ("s1", "2008-03-03T10:00:00"), ("s2", "2008-03-03T10:20:00"), ("s3", "2008-03-03T16:30:00"), ("s4", "2008-03-04T16:30:00") })
    {
      library.Item(key, at, "datetime", "exif");
      ThumbnailTestSupport.Execute(library.Path, $"""
          UPDATE minnex_items SET camera_make = 'EPSON', camera_model = 'Perfection V600' WHERE id = 'minnex_item_{key}';
          INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
          SELECT shown_revision_id, 1, 1, 'jpg', 'photo', 0, 'scan', 'Epson Scan', 0, 'scanner', 'scan', jsonb('[]'), jsonb('[]'), '2026-09-29T12:00:00.000Z' FROM minnex_items WHERE id = 'minnex_item_{key}';
          """);
    }

    library.Run("setRoughDate", new { precision = "year", year = 1987 }, "s1");
    var scans = library.Scans;
    var waiting = scans.Sessions("waiting", 0, 20);
    Require(waiting["counts"]!["sessions"]!.GetValue<int>() == 3 && waiting["counts"]!["waitingSessions"]!.GetValue<int>() == 1, $"Three sessions, one the library can help date: {waiting["counts"]!.ToJsonString()}.");
    Require(scans.Reads == 1, $"Every scan is read once for all the sessions and their hints; read {scans.Reads} times.");
    scans.Sessions("undated", 0, 20);
    Require(scans.Hints("minnex_item_s1")!["hints"]!.AsArray().Count == 1 && scans.Reads == 1, $"Another list and a session's hints of an unchanged library read nothing again; read {scans.Reads} times.");
    library.Run("setRoughDate", new { precision = "year", year = 1990 }, "s3");
    Require(scans.Sessions("dated", 0, 20)["counts"]!["datedSessions"]!.GetValue<int>() == 1 && scans.Reads == 2, "A change of the library is read once more.");
  }

  private static void TheWhenRoomListsDaysOfPhotosWaitingForATime()
  {
    using var library = new TidyTestLibrary();
    library.Item("a", "2019-07-01T10:00:00", "datetime", "exif", gps: (59.9, 10.7));
    library.Item("b", "2019-07-01", "date", "exif");
    library.Item("c", "2019-07-01T23:10:00", "datetime", "filesystem");
    library.Item("d", "2019-07-01T23:20:00", "datetime", "filesystem");
    library.Item("e", "2019-07-01", "date", "exif");
    library.Item("f", "2019", "year", "folder");
    library.Item("g", "2019-07-02", "date", "exif");
    library.Item("h", "2019-07-02T12:00:00", "datetime", "exif");
    library.Item("i", "2019-07-05", "date", "exif");
    // A day is a question only when something says when its photos were taken: here, the photos they look like.
    library.Evidence.Like("b", ("a", 0.9));
    library.Evidence.Like("c", ("a", 0.9));
    library.Evidence.Like("g", ("h", 0.9));
    library.Evidence.Readings["minnex_item_e"] = new TidyReading("screenshot", null, false, null, null);
    library.Run("keepDateOnly", null, "d");
    library.Run("leaveForNow", new { room = "time" }, "g");

    var room = library.Queries.Needs("time");
    var days = room["days"]!.AsArray();
    Require(days.Count == 1 && days[0]!["day"]!.GetValue<string>() == "2019-07-01", "One open day waits for times.");
    Require(Ids(days[0]!["onlyTheDate"]).SequenceEqual(new[] { "minnex_item_b" }) && Ids(days[0]!["dateFromTheFile"]).SequenceEqual(new[] { "minnex_item_c" }), "Only the date and the file's date are listed apart; a kept date and a screenshot are not.");
    Require(Ids(days[0]!["timed"]).SequenceEqual(new[] { "minnex_item_a" }), "The day's timed photos are its neighbours.");
    Require(room["counts"]!["nothingToGoBy"]!.GetValue<int>() == 1, "A photo with only a date and nothing to say when is counted, and its day is no question of the room.");
    Require(room["counts"]!["leftForNowDays"]!.GetValue<int>() == 1, "A day whose waiting photos are all left for now moves to Left for now.");
    Require(Ids(library.Queries.Needs("time", show: "later")["days"]![0]!["onlyTheDate"]).SequenceEqual(new[] { "minnex_item_g" }), "Left for now lists that day.");

    library.Run("takeUpAgain", new { room = "time" }, "g");
    Require(library.Queries.Needs("time")["days"]!.AsArray().Count == 2, "Taking it up again returns the day.");
  }

  private static void WhenRoomIncludesUnknownOriginPhotosAndTimedFilenameOtherDayVotes()
  {
    using var library = new TidyTestLibrary();
    library.Item("timed_cam", "2020-07-01T10:00:00", "datetime", "exif");
    library.Item("cam_origin", "2020-07-01", "date", "exif");
    library.Item("none_origin", "2020-07-01", "date", "exif");
    library.Item("scan_origin", "2020-07-01", "date", "exif");
    library.Item("social_save", "2020-07-01", "date", "exif");
    library.Item("screenshot_item", "2020-07-01", "date", "exif");
    library.Evidence.Readings["minnex_item_cam_origin"] = new TidyReading("photo", "camera", false, null, null);
    library.Evidence.Readings["minnex_item_none_origin"] = new TidyReading("photo", "none", false, null, null);
    library.Evidence.Readings["minnex_item_scan_origin"] = new TidyReading("photo", "scan", false, null, null);
    library.Evidence.Readings["minnex_item_social_save"] = new TidyReading("photo", "social", false, null, null);
    library.Evidence.Readings["minnex_item_screenshot_item"] = new TidyReading("screenshot", "none", false, null, null);
    library.Evidence.Like("cam_origin", ("timed_cam", 0.9));
    library.Evidence.Like("none_origin", ("timed_cam", 0.9));
    library.Evidence.Like("scan_origin", ("timed_cam", 0.9));
    library.Evidence.Like("social_save", ("timed_cam", 0.9));
    library.Evidence.Like("screenshot_item", ("timed_cam", 0.9));

    library.Item("IMG_20200805_143022", "2020-08-01", "date", "exif");
    library.Item("IMG_20200806", "2020-08-02", "date", "exif");
    library.Evidence.Readings["minnex_item_IMG_20200805_143022"] = new TidyReading("photo", "none", false, null, null);
    library.Evidence.Readings["minnex_item_IMG_20200806"] = new TidyReading("photo", "none", false, null, null);

    var room = library.Queries.Needs("time", cameraOnly: true);
    var days = room["days"]!.AsArray();
    var jul01 = days.FirstOrDefault(d => d!["day"]!.GetValue<string>() == "2020-07-01");
    Require(jul01 is not null, $"2020-07-01 must appear in Tidy -> When (cameraOnly=true): {room.ToJsonString()}.");
    var onlyTheDate = Ids(jul01!["onlyTheDate"]);
    Require(onlyTheDate.Contains("minnex_item_cam_origin") && onlyTheDate.Contains("minnex_item_none_origin"),
        $"Both origin_kind='camera' and origin_kind='none' PhotoLike items must appear in Tidy -> When (cameraOnly=true): {room.ToJsonString()}.");
    Require(!onlyTheDate.Contains("minnex_item_scan_origin")
            && !onlyTheDate.Contains("minnex_item_social_save")
            && !onlyTheDate.Contains("minnex_item_screenshot_item"),
        $"Scans, social downloads, and screenshots must stay excluded from Tidy -> When (cameraOnly=true): {room.ToJsonString()}.");
    Require(room["counts"]!["notFromACamera"]!.GetValue<int>() == 1,
        $"Only scan_origin should count as notFromACamera (origin_kind='none' is included): {room.ToJsonString()}.");

    var allSourcesRoom = library.Queries.Needs("time", cameraOnly: false);
    var allSourcesJul01 = allSourcesRoom["days"]!.AsArray().FirstOrDefault(d => d!["day"]!.GetValue<string>() == "2020-07-01");
    Require(allSourcesJul01 is not null
            && Ids(allSourcesJul01["onlyTheDate"]).Contains("minnex_item_scan_origin")
            && !Ids(allSourcesJul01["onlyTheDate"]).Contains("minnex_item_social_save")
            && !Ids(allSourcesJul01["onlyTheDate"]).Contains("minnex_item_screenshot_item"),
        $"With cameraOnly=false, scan_origin appears while social downloads and screenshots stay out: {allSourcesRoom.ToJsonString()}.");

    // Filename-only otherDay vote with actual HH:MM:SS timestamp (Minute is not null) is accepted in otherDays, while date-only filename is rejected.
    var withTimeHints = library.Queries.TimeHints("2020-08-01", cameraOnly: true)["otherDays"]!.AsArray();
    var withTime = withTimeHints.FirstOrDefault(s => s!["day"]!.GetValue<string>() == "2020-08-05");
    Require(withTime is not null
        && Ids(withTime["minnexItemIds"]).Contains("minnex_item_IMG_20200805_143022")
        && withTime["at"]?["minnex_item_IMG_20200805_143022"]?.GetValue<string>() == "2020-08-05T14:30:22",
        $"Filename carrying an actual HH:MM:SS timestamp on another day should offer an otherDay time hint: {withTimeHints.ToJsonString()}.");

    var dateOnlyHints = library.Queries.TimeHints("2020-08-02", cameraOnly: true)["otherDays"]!.AsArray();
    Require(dateOnlyHints.Count == 0, $"Date-only filename on another day (without HH:MM:SS) must not become an otherDay time hint: {dateOnlyHints.ToJsonString()}.");

    var openDays = days.Select(d => d!["day"]!.GetValue<string>()).ToArray();
    Require(openDays.Contains("2020-08-01") && !openDays.Contains("2020-08-02"),
        $"Timed-filename day should surface in Tidy -> When while date-only filename day stays out: [{string.Join(", ", openDays)}].");
  }

  private static void TheLeaveOutRoomSortsItsPiles()
  {
    using var library = new TidyTestLibrary();
    library.Item("shot", "2020-01-01", "date", "exif");
    library.Item("doc", "2020-01-01", "date", "exif");
    library.Item("saved", "2020-01-01", "date", "exif");
    library.Item("small", "2020-01-02T10:00:00", "datetime", "exif", pixels: (100, 100));
    library.Item("big", "2020-01-02T10:00:01", "datetime", "exif", pixels: (200, 200));
    library.Item("soft", "2020-01-03T10:00:00", "datetime", "exif");
    library.Item("sharp", "2020-01-03T10:00:05", "datetime", "exif");
    library.Item("small2", "2020-01-04T10:00:00", "datetime", "exif", pixels: (100, 100));
    library.Item("hidden", "2020-01-04T10:00:01", "datetime", "exif", pixels: (400, 400));
    library.Item("gone", "2020-01-01", "date", "exif");
    library.Evidence.Readings["minnex_item_shot"] = new TidyReading("screenshot", null, false, null, null);
    library.Evidence.Readings["minnex_item_doc"] = new TidyReading("receipt", null, false, null, null);
    library.Evidence.Readings["minnex_item_saved"] = new TidyReading("photo", "social", false, null, null);
    library.Evidence.Readings["minnex_item_gone"] = new TidyReading("screenshot", null, false, null, null);
    library.Evidence.Readings["minnex_item_soft"] = new TidyReading("photo", "camera", false, 5, null);
    library.Evidence.Readings["minnex_item_sharp"] = new TidyReading("photo", "camera", false, 60, null);
    library.Evidence.Readings["minnex_item_hidden"] = new TidyReading("photo", "camera", true, null, null);
    library.Evidence.Like("small", ("big", 0.98));
    library.Evidence.Like("soft", ("sharp", 0.92));
    library.Evidence.Like("small2", ("hidden", 0.99));
    library.Item("veiledshot", "2020-01-05", "date", "exif");
    library.Evidence.Readings["minnex_item_veiledshot"] = new TidyReading("screenshot", null, true, null, null);
    library.Run("leaveOut", new { }, "gone");

    // The piles are the library view's Tidy rows: what the facet source sorted with the rules of CopyPiles.
    var queries = library.WithFeed();
    var room = queries.Needs("out");
    var piles = room["piles"]!;
    Require(Ids(piles["screenshots"]!["minnexItemIds"]).SequenceEqual(new[] { "minnex_item_shot" }) && piles["screenshots"]!["count"]!.GetValue<int>() == 1, $"Screenshots; one already left out or veiled is not offered: {room.ToJsonString()}.");
    Require(Ids(piles["documents"]!["minnexItemIds"]).SequenceEqual(new[] { "minnex_item_doc" }) && Ids(room["otherSocial"]!["minnexItemIds"]).SequenceEqual(new[] { "minnex_item_saved" }), "Documents, and images saved from apps grouped under otherSocial with zero memes pile.");
    Require(piles["memes"] is null && !room.ToJsonString().Contains("memes", StringComparison.OrdinalIgnoreCase), $"Clutter payload never mentions memes: {room.ToJsonString()}.");
    Require(Ids(piles["smallerCopies"]!["minnexItemIds"]).SequenceEqual(new[] { "minnex_item_small" }), "A look-alike of 0.97 or more with twice the pixels makes a smaller copy; a veiled one never does.");
    Require(Ids(piles["blurred"]!["minnexItemIds"]).SequenceEqual(new[] { "minnex_item_soft" }), "Blurred with a sharp look-alike the same day.");
    Require(room["total"]!.GetValue<int>() == 5 && room["leftOut"]!.GetValue<int>() == 1, $"How many photos are in any pile, and the left-out count: {room.ToJsonString()}.");

    // The counts are those the rules of CopyPiles give over the items themselves.
    using var connection = PipelineSqlite.OpenRead(library.Path);
    var items = library.Queries.Library.All(connection, CancellationToken.None);
    var candidates = items.Where(item => !item.Veiled && !item.LeftOut).ToArray();
    var (smaller, blurred) = TidyQueries.CopyPiles(candidates, library.Evidence.LookAlikes(connection, candidates.Select(item => item.MinnexItemId).ToArray()), items.ToDictionary(item => item.MinnexItemId));
    Require(piles["smallerCopies"]!["count"]!.GetValue<int>() == smaller.Count && piles["blurred"]!["count"]!.GetValue<int>() == blurred.Count, "The piles from the library view count what CopyPiles finds.");
    Require(library.Queries.Needs("out")["piles"]!["screenshots"]!["count"]!.GetValue<int>() == 0, "Without a library view the piles are empty, never guessed.");
  }

  private static void ClutterBreaksOutSocialAppsAtTenAndFiltersExactSets()
  {
    using var library = new TidyTestLibrary();
    var expectedWhatsapp = new List<string>();
    for (var i = 0; i < 12; i++)
    {
      var key = $"wa{i:D2}";
      library.Item(key, "2022-03-01", "date", "exif");
      library.Evidence.Readings[$"minnex_item_{key}"] = new TidyReading("photo", "social", false, null, null, "WhatsApp");
      expectedWhatsapp.Add($"minnex_item_{key}");
    }

    // One veiled and one already-excluded WhatsApp item must not count toward active clutter.
    library.Item("wa_veiled", "2022-03-01", "date", "exif");
    library.Evidence.Readings["minnex_item_wa_veiled"] = new TidyReading("photo", "social", true, null, null, "WhatsApp");
    library.Item("wa_out", "2022-03-01", "date", "exif");
    library.Evidence.Readings["minnex_item_wa_out"] = new TidyReading("photo", "social", false, null, null, "WhatsApp");
    library.Run("leaveOut", new { }, "wa_out");

    for (var i = 0; i < 10; i++)
    {
      var key = $"sc{i:D2}";
      library.Item(key, "2022-03-02", "date", "exif");
      library.Evidence.Readings[$"minnex_item_{key}"] = new TidyReading("photo", "social", false, null, null, "Snapchat");
    }

    var expectedOther = new List<string>();
    // 9 Instagram items: strictly below the 10-item breakout threshold -> folds into otherSocial.
    for (var i = 0; i < 9; i++)
    {
      var key = $"ig{i:D2}";
      library.Item(key, "2022-03-03", "date", "exif");
      library.Evidence.Readings[$"minnex_item_{key}"] = new TidyReading("photo", "social", false, null, null, "Instagram");
      expectedOther.Add($"minnex_item_{key}");
    }

    for (var i = 0; i < 3; i++)
    {
      var key = $"tg{i:D2}";
      library.Item(key, "2022-03-04", "date", "exif");
      library.Evidence.Readings[$"minnex_item_{key}"] = new TidyReading("photo", "social", false, null, null, "Telegram");
      expectedOther.Add($"minnex_item_{key}");
    }

    // Saved graphics without a specific app name fold into otherSocial with zero "memes" label.
    for (var i = 0; i < 2; i++)
    {
      var key = $"saved{i:D2}";
      library.Item(key, "2022-03-05", "date", "exif");
      library.Evidence.Readings[$"minnex_item_{key}"] = new TidyReading("meme", "none", false, null, null, null);
      expectedOther.Add($"minnex_item_{key}");
    }

    var queries = library.WithFeed();
    var room = queries.Needs("out");
    var json = room.ToJsonString();
    Require(!json.Contains("memes", StringComparison.OrdinalIgnoreCase), $"Clutter response never contains memes: {json}");
    var socialApps = room["socialApps"]!.AsArray();
    Require(socialApps.Count == 2
        && socialApps[0]!["app"]!.GetValue<string>() == "WhatsApp" && socialApps[0]!["count"]!.GetValue<int>() == 12 && socialApps[0]!["node"]!.GetValue<string>() == "tidy:out:social:whatsapp"
        && socialApps[1]!["app"]!.GetValue<string>() == "Snapchat" && socialApps[1]!["count"]!.GetValue<int>() == 10 && socialApps[1]!["node"]!.GetValue<string>() == "tidy:out:social:snapchat",
        $"Only apps with >= 10 active items break out, ordered by count descending: {socialApps.ToJsonString()}.");

    var other = room["otherSocial"]!;
    Require(other["count"]!.GetValue<int>() == 14, $"Instagram (9) + Telegram (3) + unattributed saved (2) = 14: {other.ToJsonString()}.");
    var otherApps = other["apps"]!.AsArray();
    Require(otherApps.Count == 2
        && otherApps[0]!["app"]!.GetValue<string>() == "Instagram" && otherApps[0]!["count"]!.GetValue<int>() == 9
        && otherApps[1]!["app"]!.GetValue<string>() == "Telegram" && otherApps[1]!["count"]!.GetValue<int>() == 3,
        $"Apps below 10 list their counts under otherSocial.apps: {otherApps.ToJsonString()}.");

    // Verify Review filter queries return the exact per-app and otherSocial sets.
    var feedIndex = library.Feed!.View.Index;
    var queryEngine = new LibraryQueryEngine(feedIndex);
    using var connection = PipelineSqlite.OpenRead(library.Path);
    var waOrdinals = queryEngine.ResultSet(LibraryQuery.Library.WithSelection(TidyFacetSource.Key, FacetSelection.Of(new[] { "tidy:out:social:whatsapp" })), CancellationToken.None).ToArray();
    var waIds = SimilarItemsStore.IdsOfOrdinals(connection, waOrdinals.Select(o => (long)o)).Values.OrderBy(id => id, StringComparer.Ordinal).ToArray();
    Require(waIds.SequenceEqual(expectedWhatsapp.OrderBy(id => id, StringComparer.Ordinal)), $"WhatsApp filter returns exact 12 active WhatsApp items: {string.Join(", ", waIds)}.");

    var otherNodes = other["nodes"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
    var otherOrdinals = queryEngine.ResultSet(LibraryQuery.Library.WithSelection(TidyFacetSource.Key, FacetSelection.Of(otherNodes)), CancellationToken.None).ToArray();
    var otherIds = SimilarItemsStore.IdsOfOrdinals(connection, otherOrdinals.Select(o => (long)o)).Values.OrderBy(id => id, StringComparer.Ordinal).ToArray();
    Require(otherIds.SequenceEqual(expectedOther.OrderBy(id => id, StringComparer.Ordinal)), $"Other social filter returns exact 14 remaining items without WhatsApp or Snapchat: {string.Join(", ", otherIds)}.");
    Require(!otherIds.Any(id => id.StartsWith("minnex_item_wa", StringComparison.Ordinal) || id.StartsWith("minnex_item_sc", StringComparison.Ordinal)), "Promoted social apps do not leak into otherSocial.");
    Require(room["total"]!.GetValue<int>() == 36 && room["leftOut"]!.GetValue<int>() == 1, $"Total clutter is 36 and leftOut is 1: {json}.");

    // Negative check: no Tidy facet node uses "memes".
    var tidyDim = feedIndex.DimensionOf(TidyFacetSource.Key)!;
    Require(!tidyDim.Nodes.Any(node => node.Id.Contains("meme", StringComparison.OrdinalIgnoreCase) || node.Label.Contains("meme", StringComparison.OrdinalIgnoreCase)),
        "Tidy facet tree contains zero 'memes' node ids or labels.");
  }

  private static void MomentsSplitWhereAnHourPassesAndThePlanFollowsTimeAndLookAlikes()
  {
    using var library = new TidyTestLibrary();
    library.Item("p1", "2020-05-10T09:00:00", "datetime", "exif", gps: (59.90, 10.70));
    library.Item("p2", "2020-05-10T09:30:00", "datetime", "exif", gps: (59.90, 10.70));
    library.Item("p3", "2020-05-10T15:00:00", "datetime", "exif", gps: (59.95, 10.90));
    library.Item("u1", "2020-05-10T09:15:00", "datetime", "exif");
    library.Item("u2", "2020-05-10T09:20:00", "datetime", "exif");
    library.Item("u3", "2020-05-10T15:10:00", "datetime", "exif");
    library.Item("u4", "2020-05-10", "date", "exif");
    library.Item("c1", "2018-01-01T12:00:00", "datetime", "exif", gps: (60.10, 11.00));
    library.Evidence.Like("u4", ("c1", 0.93));
    // The morning and afternoon photos also look like photos of their place: near in time and in look.
    library.Evidence.Like("u1", ("p1", 0.9));
    library.Evidence.Like("u3", ("p3", 0.9));
    // An hour after the last photo with a place, and nothing else that says where.
    library.Item("p4", "2020-05-10T17:00:00", "datetime", "exif", gps: (59.99, 10.99));
    library.Item("u5", "2020-05-10T18:04:00", "datetime", "exif");

    var room = library.Queries.Needs("place");
    var moments = room["moments"]!.AsArray().Select(node => node!["momentKey"]!.GetValue<string>()).ToArray();
    Require(moments.SequenceEqual(new[] { "2020-05-10#minnex_item_u1", "2020-05-10#minnex_item_u3" }), $"A day's unplaced photos split into moments where an hour passes; the moment without hours, near its place only by a look-alike from years before, is not a question; got {string.Join(", ", moments)}.");
    Require(room["moments"]![0]!["hours"]!["from"]!.GetValue<string>() == "09:15" && room["moments"]![0]!["hint"]!.GetValue<double>() > 0, "A moment has its hours and a hint from the day's places.");

    var morning = library.Queries.PlacePlan("2020-05-10#minnex_item_u1")!;
    var here = TidyGeo.CellKey(59.90, 10.70);
    Require(morning["photos"]!.AsArray().All(photo => photo!["destination"]!.GetValue<string>() == here), "Photos taken minutes from photos with a place, and looking like one of them, go there.");
    var destination = morning["destinations"]!.AsArray().Single()!;
    Require(destination["photos"]!.GetValue<int>() == 2 && destination["colour"]!.GetValue<string>() == TidyQueries.Colours[0], "One destination with both photos, in the first colour.");
    Require(Ids(destination["evidence"]!["time"]).OrderBy(id => id).SequenceEqual(new[] { "minnex_item_p1", "minnex_item_p2" }), "The evidence names the photos close in time.");

    // Minutes apart alone is nearness in time only: not a suggestion.
    using (var alone = new TidyTestLibrary())
    {
      alone.Item("p1", "2020-05-10T09:00:00", "datetime", "exif", gps: (59.90, 10.70));
      alone.Item("u1", "2020-05-10T09:10:00", "datetime", "exif");
      Require(alone.Queries.PlacePlan("2020-05-10#minnex_item_u1")!["destinations"]!.AsArray().Count == 0, "A photo taken minutes from a placed photo, with nothing else that agrees, is not placed: time is one dimension.");
    }

    var afternoon = library.Queries.PlacePlan("2020-05-10#minnex_item_u3")!;
    Require(afternoon["photos"]![0]!["destination"]!.GetValue<string>() == TidyGeo.CellKey(59.95, 10.90), "The afternoon photo follows the afternoon's place.");

    var later = library.Queries.PlacePlan("2020-05-10#minnex_item_u5");
    Require(later?["photos"]?.AsArray().All(photo => photo!["reason"]?.GetValue<string>() != "time") ?? true, "A photo taken an hour after a placed photo is not placed there for being close in time, and with nothing else it is not offered at all.");

    var untimed = library.Queries.PlacePlan("2020-05-10#u")!;
    Require(untimed["photos"]![0]!["destination"] is null && untimed["destinations"]!.AsArray().Count == 0, "A look-alike alone, taken years before, suggests no place: one kind of nearness is too little.");
    Require(untimed["alsoAround"]!.AsArray().Any(candidate => candidate!["reason"]!.GetValue<string>() == "day"), "The same day's places are offered as also around.");

    library.Run("setPlace", new { location = new { lat = 59.9, lon = 10.7 } }, "u1", "u2");
    Require(library.Queries.PlacePlan("2020-05-10#minnex_item_u1") is null, "A moment whose photos were placed is gone.");
    Require(library.Queries.Needs("place")["counts"]!["moments"]!.GetValue<int>() == 1, "Placing answers the moment.");
  }

  private static void APlaceIsOfferedFromTheWeekAndTheWeeksAround()
  {
    using var library = new TidyTestLibrary();
    library.Item("w1", "2021-03-07T10:00:00", "datetime", "exif", gps: (61.10, 10.40));
    library.Item("w2", "2021-03-07T10:05:00", "datetime", "exif", gps: (61.10, 10.40));
    library.Item("u1", "2021-03-10T12:00:00", "datetime", "exif");
    library.Item("h1", "2021-06-01T12:00:00", "datetime", "exif", gps: (59.90, 10.70));
    library.Item("h2", "2021-06-20T12:00:00", "datetime", "exif", gps: (59.90, 10.70));
    library.Item("h3", "2021-07-25T12:00:00", "datetime", "exif", gps: (59.90, 10.70));
    library.Item("h4", "2021-07-28T12:00:00", "datetime", "exif", gps: (63.40, 10.40));
    library.Item("u2", "2021-07-01T12:00:00", "datetime", "exif");
    library.Item("u3", "2019-01-01T12:00:00", "datetime", "exif");

    var week = library.Queries.PlacePlan("2021-03-10#minnex_item_u1")!;
    Require(week["destinations"]!.AsArray().Count == 0, "A place three days off is not where the photo goes by itself.");
    var near = week["alsoAround"]!.AsArray().Single()!;
    Require(near["key"]!.GetValue<string>() == TidyGeo.CellKey(61.10, 10.40) && near["reason"]!.GetValue<string>() == "near" && near["text"]!.GetValue<string>() == "3 days before · 2 photos here",
        $"The place of three days before is offered, with how far off it is; got {near.ToJsonString()}.");
    Require(Ids(near["evidence"]!["near"]).OrderBy(id => id).SequenceEqual(new[] { "minnex_item_w1", "minnex_item_w2" }), "An offered place names the photos it comes from.");

    var weeks = library.Queries.PlacePlan("2021-07-01#minnex_item_u2")!;
    var usual = weeks["alsoAround"]!.AsArray().Single()!;
    Require(usual["key"]!.GetValue<string>() == TidyGeo.CellKey(59.90, 10.70) && usual["reason"]!.GetValue<string>() == "usual" && usual["text"]!.GetValue<string>() == "3 of the 4 photos with a place in the weeks around",
        $"With nothing in the week around, the usual place of the weeks around is offered; got {usual.ToJsonString()}.");
    Require(Ids(usual["evidence"]!["usual"])[0] == "minnex_item_h2", "The photos nearest the day come first.");

    Require(library.Queries.PlacePlan("2019-01-01#minnex_item_u3")!["alsoAround"]!.AsArray().Count == 0, "A photo with nothing around it is offered no place.");
    var room = library.Queries.Needs("place");
    Require(room["moments"]!.AsArray().Count == 0 && room["counts"]!["nothingToGoBy"]!.GetValue<int>() == 3,
        "A place that is only offered is not a suggestion: those photos are no question of the room, and are counted as having nothing to go by.");

    // Every photo of the day was taken at one place, hours before: the same day alone is one kind of nearness,
    // too little to suggest the place.
    using var other = new TidyTestLibrary();
    other.Item("d1", "2022-02-02T09:00:00", "datetime", "exif", gps: (60.50, 9.10));
    other.Item("d2", "2022-02-02T09:05:00", "datetime", "exif", gps: (60.50, 9.10));
    other.Item("d3", "2022-02-02T09:10:00", "datetime", "exif", gps: (60.50, 9.10));
    other.Item("u4", "2022-02-02T14:00:00", "datetime", "exif");
    var clear = other.Queries.PlacePlan("2022-02-02#minnex_item_u4")!;
    Require(clear["photos"]![0]!["destination"] is null, $"The one place of the day does not answer for a photo taken hours later on its own; got {clear.ToJsonString()}.");
    Require(other.Queries.Needs("place")["moments"]!.AsArray().Count == 0, "A moment without a suggestion is no question of the room.");
    // A look-alike of one of those photos is a second kind of nearness: then the place is suggested.
    other.Evidence.Like("u4", ("d2", 0.93));
    var alike = other.Queries.PlacePlan("2022-02-02#minnex_item_u4")!;
    Require(alike["photos"]![0]!["destination"]?.GetValue<string>() == TidyGeo.CellKey(60.50, 9.10), $"The same day and a look-alike together suggest the place; got {alike.ToJsonString()}.");
  }

  private static void HomesAndFileNamesSpeakForAPlace()
  {
    using var library = new TidyTestLibrary();
    library.Item("u1", "2020-03-03T12:00:00", "datetime", "exif");
    ThumbnailTestSupport.Execute(library.Path, """
        INSERT INTO persons (id, name, state, created_by, created_at, updated_at) VALUES ('person_me', 'Ada Lind', 'active', 'user', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO homes (id, kind, label, latitude, longitude, state, created_at, updated_at)
        VALUES ('home_then', 'home', 'Storgata 1', 59.91, 10.75, 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'),
               ('home_later', 'home', 'Lillegata 2', 60.39, 5.32, 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO home_stays (id, home_id, person_id, from_month, to_month, state, created_at, updated_at)
        VALUES ('home_stay_then', 'home_then', 'person_me', '2019-01', '2021-12', 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'),
               ('home_stay_later', 'home_later', 'person_me', '2022-01', NULL, 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('people.me', '"person_me"', 'change_test', '2026-01-01T00:00:00Z');
        """);

    var plan = library.Queries.PlacePlan("2020-03-03#minnex_item_u1")!;
    var home = plan["alsoAround"]!.AsArray().Single()!;
    Require(home["reason"]!.GetValue<string>() == "home" && home["label"]!.GetValue<string>() == "Home" && home["text"]!.GetValue<string>() == "Where you lived then"
        && Math.Abs(home["position"]!["lat"]!.GetValue<double>() - 59.91) < 1e-9,
        $"The home of the time is offered for a photo with nothing else around it, and the later home is not; got {plan.ToJsonString()}.");
    Require(plan["destinations"]!.AsArray().Count == 0, "A home alone does not place a photo.");

    // A photo taken at home hours later the same day: the same day is one kind of nearness, and home is a prior,
    // not a second kind, so the photo is still not placed.
    library.Item("h1", "2020-03-03T19:00:00", "datetime", "exif", gps: (59.91, 10.75));
    var athome = library.Queries.PlacePlan("2020-03-03#minnex_item_u1")!;
    Require(athome["destinations"]!.AsArray().Count == 0, $"The same day and home together are still one kind of nearness; got {athome.ToJsonString()}.");

    // Photos without any day, chosen in the Library to place by hand: a plan without suggestions, not a failure.
    library.Item("nodate", null, null, null);
    var undated = library.Queries.PlacePlanFor(new[] { "minnex_item_nodate" });
    Require(undated is not null && undated["photos"]!.AsArray().Single()!["destination"] is null, $"Chosen photos without a day get a plan to sort them by hand; got {undated?.ToJsonString()}.");
    Require(TidyAround.Tokens("2014-07-02 Lake Como+Bellagio_003").SequenceEqual(new[] { "lake", "lake como", "como", "como bellagio", "bellagio", "lake como bellagio" }), $"A file name gives its words and their pairs: {string.Join("|", TidyAround.Tokens("2014-07-02 Lake Como+Bellagio_003"))}.");
  }

  private static void TheOwnNameComesFromThePhotosFileName()
  {
    using var library = new TidyTestLibrary();
    // An item whose canonical copy has a camera path, while its merged file_name carries the person's words.
    library.Item("bay", "2020-07-10T14:00:00", "datetime", "exif");
    library.Item("null_name", "2020-07-10T14:05:00", "datetime", "exif");
    // Three GPS photos at Aigina so TidyAround indexes the place name for file-name hints.
    library.Item("a1", "2020-07-09T10:00:00", "datetime", "exif", gps: (37.7467, 23.4275));
    library.Item("a2", "2020-07-09T10:05:00", "datetime", "exif", gps: (37.7468, 23.4276));
    library.Item("a3", "2020-07-09T10:10:00", "datetime", "exif", gps: (37.7469, 23.4277));
    ThumbnailTestSupport.Execute(library.Path, """
        UPDATE file_copies SET relative_path = 'DCIM/IMG_0042 (1).JPG' WHERE id = 'file_copy_bay';
        UPDATE minnex_items SET file_name = '2020-July-10_14-00-00_4000x3000_Swimming clear bay after Aigina' WHERE id = 'minnex_item_bay';
        UPDATE minnex_items SET file_name = NULL WHERE id = 'minnex_item_null_name';
        INSERT INTO places (id, level, kind, label, name, country, country_code, latitude, longitude, updated_at)
        VALUES ('place_aigina', 'town', 'named', 'Aigina', 'Aigina, Greece', 'Greece', 'GR', 37.7467, 23.4275, '2026-01-01T00:00:00Z');
        INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, inputs, stage_version, derived_by, derived_at)
        VALUES ('minnex_item_a1', 37.7467, 23.4275, 'gps', 1, 0, 'place_aigina', 'x', 1, 'name_places', '2026-01-01T00:00:00Z'),
               ('minnex_item_a2', 37.7468, 23.4276, 'gps', 1, 0, 'place_aigina', 'x', 1, 'name_places', '2026-01-01T00:00:00Z'),
               ('minnex_item_a3', 37.7469, 23.4277, 'gps', 1, 0, 'place_aigina', 'x', 1, 'name_places', '2026-01-01T00:00:00Z');
        """);

    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      var byId = library.Queries.Library.Of(connection, new[] { "minnex_item_bay", "minnex_item_null_name" }, CancellationToken.None)
          .ToDictionary(item => item.MinnexItemId, StringComparer.Ordinal);
      Require(byId["minnex_item_bay"].FileName == "Swimming clear bay after Aigina", $"Tidy item fileName comes from minnex_items.file_name without tool prefix; got '{byId["minnex_item_bay"].FileName}'.");
      Require(byId["minnex_item_null_name"].FileName == string.Empty, $"NULL file_name yields empty Tidy own name; got '{byId["minnex_item_null_name"].FileName}'.");
    }

    var plan = library.Queries.PlacePlan("2020-07-10#minnex_item_bay")!;
    var photo = plan["photos"]!.AsArray().Single(entry => entry!["minnexItemId"]!.GetValue<string>() == "minnex_item_bay")!;
    Require(photo["fileName"]!.GetValue<string>() == "Swimming clear bay after Aigina", $"Per-photo plan carries the resolved own name: {photo.ToJsonString()}.");
    var nameHint = plan["alsoAround"]!.AsArray().Single(entry => entry!["reason"]!.GetValue<string>() == "name")!;
    Require(nameHint["text"]!.GetValue<string>().Contains("Swimming clear bay after Aigina", StringComparison.Ordinal), $"Card hint words read the resolved own name: {nameHint.ToJsonString()}.");

    // Two items whose merged file_name is DSC_0040 and DSC_0042 while canonical copies are named y.jpg and x.jpg:
    // tray order follows 40 then 42 (not x then y), and TidyTimeEvidence.NumberedIds finds both by DSC_.
    library.Item("first", "2021-08-15", "date", "exif");
    library.Item("second", "2021-08-15", "date", "exif");
    library.Item("anchor1", "2021-08-15T10:00:00", "datetime", "exif");
    library.Item("anchor2", "2021-08-15T10:20:00", "datetime", "exif");
    ThumbnailTestSupport.Execute(library.Path, """
        UPDATE file_copies SET relative_path = 'DCIM/y.jpg' WHERE id = 'file_copy_second';
        UPDATE file_copies SET relative_path = 'DCIM/x.jpg' WHERE id = 'file_copy_first';
        UPDATE file_copies SET relative_path = 'DCIM/a.jpg' WHERE id = 'file_copy_anchor1';
        UPDATE file_copies SET relative_path = 'DCIM/b.jpg' WHERE id = 'file_copy_anchor2';
        UPDATE minnex_items SET file_name = 'DSC_0042' WHERE id = 'minnex_item_first';
        UPDATE minnex_items SET file_name = 'DSC_0040' WHERE id = 'minnex_item_second';
        UPDATE minnex_items SET file_name = 'DSC_0030' WHERE id = 'minnex_item_anchor1';
        UPDATE minnex_items SET file_name = 'DSC_0050' WHERE id = 'minnex_item_anchor2';
        """);

    var timeRoom = library.Queries.Needs("time");
    var dayEntry = timeRoom["days"]!.AsArray().Single(entry => entry!["day"]!.GetValue<string>() == "2021-08-15")!;
    var waitingOrder = Ids(dayEntry["onlyTheDate"]);
    Require(waitingOrder.SequenceEqual(new[] { "minnex_item_second", "minnex_item_first" }), $"Tray order follows merged file_name counters 40 then 42; got [{string.Join(", ", waitingOrder)}].");

    using (var connection = PipelineSqlite.OpenRead(library.Path))
    {
      var numbered = TidyTimeEvidence.NumberedIds(connection, "DSC_", "2021-08-15", Array.Empty<string>())
          .OrderBy(entry => entry.Number)
          .ToArray();
      Require(
          numbered.Select(entry => (entry.MinnexItemId, entry.Number)).SequenceEqual(new[]
          {
            ("minnex_item_anchor1", 30L),
            ("minnex_item_second", 40L),
            ("minnex_item_first", 42L),
            ("minnex_item_anchor2", 50L),
          }),
          $"NumberedIds reads minnex_items.file_name for stem DSC_; got [{string.Join(", ", numbered)}].");
      Require(
          TidyTimeEvidence.NumberedIds(connection, "IMG_", "2020-07-10", Array.Empty<string>()).Count == 0,
          "NumberedIds ignores canonical copy relative_path when minnex_items.file_name has another name.");
    }
  }

  private static void TimeHintsFollowWhatTheLookAlikesAgreeOn()
  {
    using var library = new TidyTestLibrary();
    library.Item("a", "2019-07-01T10:00:00", "datetime", "exif");
    library.Item("x", "2019-07-01T10:02:00", "datetime", "exif");
    library.Item("z", "2019-07-01T11:00:00", "datetime", "exif");
    library.Item("b", "2019-07-01", "date", "exif");
    library.Item("c", "2019-07-01T23:10:00", "datetime", "filesystem");
    library.Item("y", "2019-06-30T08:00:00", "datetime", "exif");
    library.Evidence.Like("b", ("z", 0.97), ("a", 0.9), ("x", 0.88));
    library.Evidence.Like("c", ("y", 0.95));

    var hints = library.Queries.TimeHints("2019-07-01");
    var suggestion = hints["suggestions"]!.AsArray().Single()!;
    Require(suggestion["minnexItemId"]!.GetValue<string>() == "minnex_item_b" && suggestion["at"]!.GetValue<string>() == "2019-07-01T10:00:00", "The time two look-alikes agree on wins over the single most similar one.");
    Require(suggestion["sourceMinnexItemId"]!.GetValue<string>() == "minnex_item_a", "The group's first vote is its evidence.");
    Require(hints["groups"]!.AsArray().Single()!["at"]!.GetValue<string>() == "10:00", "Suggestions group by time.");
    var other = hints["otherDays"]!.AsArray().Single()!;
    Require(other["day"]!.GetValue<string>() == "2019-06-30" && Ids(other["minnexItemIds"]).SequenceEqual(new[] { "minnex_item_c" }), "A file-dated photo is offered the day its look-alikes were taken.");
  }

  private static void TimeHintsReadNamesNumbersAndPlaces()
  {
    using var library = new TidyTestLibrary();
    // Two numbered photos of the camera with a time, and one between them with only the date.
    library.Item("IMG_0100", "2019-07-01T10:00:00", "datetime", "exif");
    library.Item("IMG_0110", "2019-07-01T10:20:00", "datetime", "exif");
    library.Item("IMG_0105", "2019-07-01", "date", "exif");
    // A name that carries a time on the day itself, and one that carries another day.
    library.Item("trip_2019-07-01_15.30.00", "2019-07-01", "date", "exif");
    library.Item("trip_2019-07-05_09.15.00", "2019-07-01", "date", "exif", gps: (37.9715, 23.7257));
    // Photos at the place of the last one, four days later.
    library.Item("p1", "2019-07-05T09:00:00", "datetime", "exif", gps: (37.9716, 23.7258));
    library.Item("p2", "2019-07-05T09:30:00", "datetime", "exif", gps: (37.9714, 23.7256));
    // A photo with a place and nothing else, where two photos of the day were taken.
    library.Item("q1", "2019-07-01T18:00:00", "datetime", "exif", gps: (59.9100, 10.7500));
    library.Item("q2", "2019-07-01T18:10:00", "datetime", "exif", gps: (59.9101, 10.7501));
    library.Item("plain", "2019-07-01", "date", "exif", gps: (59.9100, 10.7502));
    // A name that gives another day, with nothing else that agrees.
    library.Item("Feb_13_2010", "2019-07-01", "date", "exif");

    var hints = library.Queries.TimeHints("2019-07-01");
    var byId = hints["suggestions"]!.AsArray().ToDictionary(entry => entry!["minnexItemId"]!.GetValue<string>(), entry => entry!);
    string Kinds(JsonNode entry) => string.Join(",", entry["reasons"]!.AsArray().Select(reason => reason!["kind"]!.GetValue<string>()));
    Require(byId["minnex_item_IMG_0105"]["at"]!.GetValue<string>() == "2019-07-01T10:10:00" && Kinds(byId["minnex_item_IMG_0105"]) == "number", "A photo numbered half way between two of the camera's photos is put half way between their times.");
    Require(Ids(byId["minnex_item_IMG_0105"]["reasons"]![0]!["minnexItemIds"]).SequenceEqual(new[] { "minnex_item_IMG_0100", "minnex_item_IMG_0110" }), "The numbered photos either side are its evidence.");
    Require(byId["minnex_item_trip_2019-07-01_15.30.00"]["at"]!.GetValue<string>() == "2019-07-01T15:30:00" && Kinds(byId["minnex_item_trip_2019-07-01_15.30.00"]) == "name", "A time in the name is suggested on the day the name gives.");
    Require(byId["minnex_item_plain"]["at"]!.GetValue<string>() == "2019-07-01T18:10:00" && Kinds(byId["minnex_item_plain"]) == "place", "A photo goes to when the photos at its place were taken.");
    Require(byId["minnex_item_trip_2019-07-01_15.30.00"]["sourceMinnexItemId"] is null, "Only a look-alike is named as the source of a time.");

    var other = hints["otherDays"]!.AsArray().Single()!;
    Require(other["day"]!.GetValue<string>() == "2019-07-05" && Ids(other["minnexItemIds"]).SequenceEqual(new[] { "minnex_item_trip_2019-07-05_09.15.00" }), "A name that gives another day offers that day when the photos at its place agree, and a name alone offers nothing.");
    Require(Kinds(other) == "name,place" && other["at"]!["minnex_item_trip_2019-07-05_09.15.00"]!.GetValue<string>() == "2019-07-05T09:15:00", "The other day comes with its time and both reasons: the name, and the photos at the same place that day.");

    Require(TidyTimeEvidence.InName("2012-September-01 note") is null && TidyTimeEvidence.InName("x_2012-09-08_16.00.00") is { Minute: null }, "A stand-in time in a name is a day without a time.");
    Require(TidyTimeEvidence.InName("Feb_12_2010_1880_MOTO") is { Day: "2010-02-12", Minute: null }, "A month name with a day and a year is a date.");
    Require(TidyTimeEvidence.Numbered("158-_DSC0054") == ("DSC", 54) && TidyTimeEvidence.Numbered("Geo-6763_IMG_0622-edited") == ("IMG_", 622) && TidyTimeEvidence.Numbered("trip_2019-07-01_15.30.00") is null, "The camera's number is read with the letters before it, never from a date.");
  }

  private static void ScansComeInSessionsWithTheirDatesAndHints()
  {
    using var library = new TidyTestLibrary();
    // Three scans in one sitting, one more than three hours later, one on another scanner, and a camera photo.
    library.Item("s1", "2008-03-03T10:00:00", "datetime", "exif");
    library.Item("s2", "2008-03-03T10:20:00", "datetime", "exif");
    library.Item("s3", "2008-03-03T13:20:00", "datetime", "exif");
    library.Item("s4", "2008-03-03T16:30:00", "datetime", "exif");
    library.Item("t1", "2008-03-03T10:05:00", "datetime", "exif");
    library.Item("cam", "2008-03-03T10:06:00", "datetime", "exif");
    foreach (var (key, make, model) in new[] { ("s1", "EPSON", "Perfection V600"), ("s2", "EPSON", "Perfection V600"), ("s3", "EPSON", "Perfection V600"), ("s4", "EPSON", "Perfection V600"), ("t1", "Canon", "Canon MG8200") })
    {
      ThumbnailTestSupport.Execute(library.Path, $"""
          UPDATE minnex_items SET camera_make = '{make}', camera_model = '{model}' WHERE id = 'minnex_item_{key}';
          INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
          SELECT shown_revision_id, 1, 1, 'jpg', 'photo', 0, 'scan', 'Epson Scan', 0, 'scanner', 'scan', jsonb('[]'), jsonb('[]'), '2026-09-29T12:00:00.000Z' FROM minnex_items WHERE id = 'minnex_item_{key}';
          """);
    }

    library.Run("setRoughDate", new { precision = "year", year = 1987 }, "s1");
    var waiting = library.Scans.Sessions("undated", 0, 20);
    var helped = library.Scans.Sessions("waiting", 0, 20);
    Require(helped["sessions"]!.AsArray().Single()!["key"]!.GetValue<string>() == "minnex_item_s1" && helped["counts"]!["nothingToGoBy"]!.GetValue<int>() == 2,
        $"Only a session the library has a hint for waits in the room; the other scans are counted as having nothing to go by: {helped["counts"]!.ToJsonString()}.");
    var sessions = waiting["sessions"]!.AsArray();
    Require(waiting["counts"]!["scans"]!.GetValue<int>() == 5 && waiting["counts"]!["notDated"]!.GetValue<int>() == 4 && waiting["counts"]!["sessions"]!.GetValue<int>() == 3, $"The room counts scans, not camera photos: {waiting["counts"]!.ToJsonString()}.");
    Require(sessions.Select(session => session!["scannerKey"]!.GetValue<string>()).SequenceEqual(new[] { "Canon MG8200", "EPSON Perfection V600", "EPSON Perfection V600" }), "Sessions come by scanner, the make in front of a model that does not name it.");
    Require(sessions[1]!["photos"]!.AsArray().Select(photo => photo!["minnexItemId"]!.GetValue<string>()).SequenceEqual(new[] { "minnex_item_s1", "minnex_item_s2", "minnex_item_s3" }), "Scans three hours apart or less are one session, in scan order.");
    Require(sessions[2]!["key"]!.GetValue<string>() == "minnex_item_s4" && sessions[2]!["scannedAt"]!.GetValue<string>() == "2008-03-03T16:30:00", "More than three hours starts a new session, keyed by its first scan.");
    var dated = sessions[1]!["photos"]![0]!["date"]!;
    Require(dated["kind"]!.GetValue<string>() == "rough" && dated["precision"]!.GetValue<string>() == "year" && dated["year"]!.GetValue<int>() == 1987 && sessions[1]!["roughlyDated"]!.GetValue<int>() == 1, "A scan carries the rough date the user gave it.");

    var hints = library.Scans.Hints("minnex_item_s1")!["hints"]!.AsArray();
    Require(hints.Count == 1 && hints[0]!["kind"]!.GetValue<string>() == "own_answers" && hints[0]!["year"]!.GetValue<int>() == 1987 && hints[0]!["precision"]!.GetValue<string>() == "about", "While scans wait, the user's own answers in the session are a hint: around their middle year.");
    Require(library.Scans.Hints("minnex_item_nowhere") is null, "An unknown session has no hints.");

    library.Run("setRoughDate", new { precision = "year", year = 1990 }, "s2", "s3");
    Require(library.Scans.Sessions("undated", 0, 20)["page"]!["total"]!.GetValue<int>() == 2 && library.Scans.Sessions("dated", 0, 20)["sessions"]!.AsArray().Single()!["key"]!.GetValue<string>() == "minnex_item_s1", "A session whose scans are all dated moves to the dated list.");
    Require(TidyScans.ScannerKey("Apple", "iPhone 6", null, "x") == "iPhone 6" && TidyScans.ScannerKey(null, null, "VueScan", "x") == "VueScan" && TidyScans.ScannerKey(null, null, null, "Slides") == "Slides", "The scanner is its model, else its program, else its source folder.");
  }

  private static void TheFacetGivesEveryItemItsRows()
  {
    using var library = new TidyTestLibrary();
    library.Item("a", "2019-07-01T10:00:00", "datetime", "exif", gps: (59.9, 10.7));
    library.Item("b", "2019-07-01", "date", "exif");
    library.Item("c", "2019-07-01T23:10:00", "datetime", "filesystem");
    library.Item("n", null, null, null);
    library.Run("setCaptureTime", new { at = "2019-07-01T12:00:00" }, "n");
    var source = new TidyFacetSource(library.Evidence);
    using var connection = PipelineSqlite.OpenRead(library.Path);
    var items = library.Queries.Library.All(connection, CancellationToken.None).ToDictionary(item => item.MinnexItemId);
    string[] Leaves(string key) => TidyFacetSource.LeavesOf(items["minnex_item_" + key], (new HashSet<string>(), new HashSet<string>())).ToArray();
    Require(Leaves("a").SequenceEqual(new[] { "tidy:place:camera", "tidy:time:recorded", "tidy:files:one" }), $"A placed camera photo; got {string.Join(", ", Leaves("a"))}.");
    Require(Leaves("b").SequenceEqual(new[] { "tidy:needs:no_place", "tidy:needs:only_date", "tidy:place:nowhere", "tidy:time:only_date", "tidy:files:one" }), $"A date-only photo needs a place and a time; got {string.Join(", ", Leaves("b"))}.");
    Require(Leaves("c").Contains("tidy:needs:file_date") && Leaves("c").Contains("tidy:time:file_date"), "A file-dated photo.");
    Require(Leaves("n").SequenceEqual(new[] { "tidy:needs:no_place", "tidy:place:nowhere", "tidy:time:you", "tidy:files:one" }), $"A time the user gave; got {string.Join(", ", Leaves("n"))}.");
    Require(source.Dimensions.Single().Kind == FacetDimensionKind.Grouped, "The Tidy dimension is grouped.");
  }

  private static void AFirstListIsWorkedOutWhileThePageSaysSo()
  {
    using var library = new TidyTestLibrary();
    library.Item("a", "2019-07-01T10:00:00", "datetime", "exif", gps: (59.9, 10.7));
    library.Item("b", "2019-07-01", "date", "exif");
    library.Evidence.Like("b", ("a", 0.9));
    using var gate = new ManualResetEventSlim();
    library.Evidence.Gate = gate;
    var queries = library.Queries;
    var first = queries.NeedsAsync("time", "open", "newest", 0, 10, cameraOnly: false, fresh: false, CancellationToken.None).WaitAsync(TestWait.Limit).GetAwaiter().GetResult();
    Require(first["working"]?.GetValue<bool>() == true && first["stale"]?.GetValue<bool>() == true && first["counts"] is null && first["days"]!.AsArray().Count == 0,
        $"A page asks for a list that takes long the first time: it is answered while the slow read is still held, that the list is being worked out: {first.ToJsonString()}.");
    gate.Set();
    var later = queries.Needs("time");
    Require(later["working"] is null && later["counts"]!["days"]!.GetValue<int>() == 1 && queries.ItemReads == 1, $"The work it started goes on, and the list is there when it is worked out: {later.ToJsonString()}.");
    Require(queries.FactReads == 0, $"The When room reads nothing of what the library holds as a whole; read {queries.FactReads} times.");

    using var quick = new TidyTestLibrary();
    quick.Item("a", "2019-07-01T10:00:00", "datetime", "exif");
    quick.Item("b", "2019-07-01", "date", "exif");
    quick.Evidence.Like("b", ("a", 0.9));
    var at = quick.Queries.NeedsAsync("time", "open", "newest", 0, 10, cameraOnly: false, fresh: false, CancellationToken.None).GetAwaiter().GetResult();
    Require(at["working"] is null && at["stale"] is null && at["days"]!.AsArray().Count == 1, $"A first list worked out within a moment is answered: {at.ToJsonString()}.");
  }

  private static void ACardShowsWhatItsListWorkedOut()
  {
    using var library = new TidyTestLibrary();
    // A morning and an afternoon without places, near photos with places in time and look.
    library.Item("p1", "2020-05-10T09:00:00", "datetime", "exif", gps: (59.90, 10.70));
    library.Item("p2", "2020-05-10T09:30:00", "datetime", "exif", gps: (59.90, 10.70));
    library.Item("p3", "2020-05-10T15:00:00", "datetime", "exif", gps: (59.95, 10.90));
    library.Item("u1", "2020-05-10T09:15:00", "datetime", "exif");
    library.Item("u2", "2020-05-10T09:20:00", "datetime", "exif");
    library.Item("u3", "2020-05-10T15:10:00", "datetime", "exif");
    library.Evidence.Like("u1", ("p1", 0.9));
    library.Evidence.Like("u3", ("p3", 0.9));
    // A photo whose files say a day weeks later, and whose time a look-alike of the morning lent it.
    library.Item("lent", "2020-07-30", "date", "exif");
    library.Evidence.Readings["minnex_item_lent"] = new TidyReading(null, null, false, null, "2020-05-10T09:25:00");
    library.Evidence.Like("lent", ("p2", 0.93));
    // A day of the camera's numbered photos, one of them with only the date, and a photo with a place and only the
    // date where a photo with a lent time was taken that evening.
    library.Item("IMG_0100", "2019-07-01T10:00:00", "datetime", "exif");
    library.Item("IMG_0110", "2019-07-01T10:20:00", "datetime", "exif");
    library.Item("IMG_0105", "2019-07-01", "date", "exif");
    library.Item("plain", "2019-07-01", "date", "exif", gps: (59.9100, 10.7502));
    library.Item("evening", "2019-09-01", "date", "exif", gps: (59.9101, 10.7501));
    library.Evidence.Readings["minnex_item_evening"] = new TidyReading(null, null, false, null, "2019-07-01T18:00:00");
    // The same special day in two other years, with photos at a place: the later year was imported first, so the order
    // the library holds its photos in is not the order of their days.
    library.Item("md19a", "2019-05-12T12:00:00", "datetime", "exif", gps: (59.95, 10.90));
    library.Item("md19b", "2019-05-12T12:10:00", "datetime", "exif", gps: (59.95, 10.90));
    library.Item("md18", "2018-05-13T12:00:00", "datetime", "exif", gps: (59.95, 10.90));
    ThumbnailTestSupport.Execute(library.Path, """
        INSERT INTO calendar_days (date, name, kind) VALUES ('2018-05-13', 'Mother''s Day', 'tradition'), ('2019-05-12', 'Mother''s Day', 'tradition'), ('2020-05-10', 'Mother''s Day', 'tradition');
        """);

    var queries = library.Queries;
    foreach (var cameraOnly in new[] { false, true })
    {
      var moments = queries.Needs("place", cameraOnly: cameraOnly)["moments"]!.AsArray().Select(node => node!["momentKey"]!.GetValue<string>()).ToArray();
      var days = queries.Needs("time", cameraOnly: cameraOnly)["days"]!.AsArray().Select(node => node!["day"]!.GetValue<string>()).ToArray();
      Require(moments.SequenceEqual(new[] { "2020-05-10#minnex_item_u1", "2020-05-10#minnex_item_u3" }) && days.SequenceEqual(new[] { "2019-07-01" }), $"The lists: {string.Join(", ", moments)}; {string.Join(", ", days)}.");
      var reads = library.Evidence.LookAlikeReads;
      var listed = moments.ToDictionary(key => key, key => queries.PlacePlan(key, cameraOnly: cameraOnly)!.ToJsonString());
      var hints = days.ToDictionary(day => day, day => queries.TimeHints(day, cameraOnly: cameraOnly).ToJsonString());
      Require(library.Evidence.LookAlikeReads == reads, $"The cards of a list as new as the library are what the list worked out, read again from nothing; look-alikes were read {library.Evidence.LookAlikeReads - reads} more times.");

      // What a request reads of the library for the same card.
      var asked = new TidyQueries(library.Path, library.Evidence);
      foreach (var (key, plan) in listed)
      {
        Require(asked.PlacePlan(key, cameraOnly: cameraOnly)!.ToJsonString() == plan, $"The plan of {key} is the one the library gives: {plan} against {asked.PlacePlan(key, cameraOnly: cameraOnly)!.ToJsonString()}.");
      }

      foreach (var (day, hint) in hints)
      {
        Require(asked.TimeHints(day, cameraOnly: cameraOnly).ToJsonString() == hint, $"The hints of {day} are the ones the library gives: {hint} against {asked.TimeHints(day, cameraOnly: cameraOnly).ToJsonString()}.");
      }
    }

    var morning = queries.PlacePlan("2020-05-10#minnex_item_u1")!;
    Require(morning["photos"]!.AsArray().Select(photo => photo!["minnexItemId"]!.GetValue<string>()).SequenceEqual(new[] { "minnex_item_u1", "minnex_item_u2", "minnex_item_lent" }), $"A photo is in the moment of the day a look-alike lent it a time: {morning.ToJsonString()}.");
    var specialDay = morning["alsoAround"]!.AsArray().Select(entry => entry!["evidence"]?["sday"]).SingleOrDefault(ids => ids is not null);
    Require(specialDay is not null && Ids(specialDay).SequenceEqual(new[] { "minnex_item_md19a", "minnex_item_md19b", "minnex_item_md18" }),
        $"Where the special day was spent in other years speaks for a place, with its photos in the order the library holds them: {morning.ToJsonString()}.");
    var byPlace = queries.TimeHints("2019-07-01")["suggestions"]!.AsArray().Single(entry => entry!["minnexItemId"]!.GetValue<string>() == "minnex_item_plain")!;
    Require(byPlace["at"]!.GetValue<string>() == "2019-07-01T18:00:00", $"A photo goes to when a photo at its place was taken, by the time a look-alike lent it: {byPlace.ToJsonString()}.");

    // An answer: the cards are read of the library again, and show it.
    library.Run("setPlace", new { location = new { lat = 59.9, lon = 10.7 } }, "u1", "u2", "lent");
    Require(queries.PlacePlan("2020-05-10#minnex_item_u1") is null, "After an answer, a card is not what the list worked out before it.");
    library.Run("setCaptureTime", new { at = "2019-07-01T18:05:00" }, "plain");
    Require(queries.TimeHints("2019-07-01")["suggestions"]!.AsArray().All(entry => entry!["minnexItemId"]!.GetValue<string>() != "minnex_item_plain"), "A photo given a time is no longer suggested one.");
  }

  private static void WhatTheLibraryHoldsAsAWholeIsReadOncePerChange()
  {
    using var library = new TidyTestLibrary();
    ThumbnailTestSupport.Execute(library.Path, """
        INSERT INTO persons (id, name, state, created_by, created_at, updated_at) VALUES ('person_me', 'Ada Lind', 'active', 'user', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO homes (id, kind, label, latitude, longitude, state, created_at, updated_at)
        VALUES ('home_then', 'home', 'Storgata 1', 59.91, 10.75, 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'),
               ('cabin', 'cabin', 'Hytta', 61.20, 9.30, 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'),
               ('home_later', 'home', 'Lillegata 2', 60.39, 5.32, 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO home_stays (id, home_id, person_id, from_month, to_month, state, created_at, updated_at)
        VALUES ('home_stay_then', 'home_then', 'person_me', '2019-01', '2021-12', 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'),
               ('home_stay_cabin', 'cabin', 'person_me', '2019-01', NULL, 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z'),
               ('home_stay_later', 'home_later', 'person_me', '2022-01', NULL, 'active', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('people.me', '"person_me"', 'change_test', '2026-01-01T00:00:00Z');
        """);
    // Photos at home and at the cabin, and moments without places on many days around them.
    for (var day = 1; day <= 12; day++)
    {
      library.Item($"h{day}", $"2020-03-{day:00}T08:00:00", "datetime", "exif", gps: day % 2 == 0 ? (59.91, 10.75) : (61.20, 9.30));
      library.Item($"u{day}", $"2020-03-{day:00}T08:10:00", "datetime", "exif");
      library.Evidence.Like($"u{day}", ($"h{day}", 0.9));
    }

    using (var connection = PipelineSqlite.OpenReadWrite(library.Path))
    using (var command = connection.CreateCommand())
    {
      command.CommandText = """
          INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, inputs, stage_version, derived_by, derived_at)
          SELECT id, latitude, longitude, 'gps', 1, 0, '{}', 1, 'name_places', '2026-01-01T00:00:00Z' FROM minnex_items WHERE latitude IS NOT NULL;
          """;
      command.ExecuteNonQuery();
    }

    var queries = library.Queries;
    var moments = queries.Needs("place", limit: 20)["moments"]!.AsArray().Select(node => node!["momentKey"]!.GetValue<string>()).ToArray();
    Require(moments.Length == 12 && queries.FactReads == 1, $"Every moment is a question, and what the library holds as a whole is read once for all of them; {moments.Length} moments, read {queries.FactReads} times.");
    Require(queries.PlaceKeyReads == 2, $"The place of each home of the time is looked for once, however many moments ask for it; looked for {queries.PlaceKeyReads} times.");

    // Requests the list cannot answer: a moment it does not hold, and a list of photos chosen anywhere.
    queries.PlacePlan("2020-03-01#u");
    queries.PlacePlanFor(new[] { "minnex_item_u1", "minnex_item_u2" });
    Require(queries.FactReads == 1, $"Requests of an unchanged library read nothing of the whole library again; read {queries.FactReads} times.");
    ThumbnailTestSupport.Execute(library.Path, "UPDATE persons SET name = 'Ada Berg', updated_at = '2026-02-01T00:00:00Z' WHERE id = 'person_me';");
    queries.PlacePlanFor(new[] { "minnex_item_u1" });
    Require(queries.FactReads == 2, $"A change of a person reads it again; read {queries.FactReads} times.");
  }

  private static void AFailedReadOfTheWholeLibraryHoldsNoCardUp()
  {
    using var library = new TidyTestLibrary();
    ThumbnailTestSupport.Execute(library.Path, """
        INSERT INTO persons (id, name, state, created_by, created_at, updated_at) VALUES ('person_me', 'Ada Lind', 'active', 'user', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('people.me', '"person_me"', 'change_test', '2026-01-01T00:00:00Z');
        """);
    library.Item("h", "2020-03-01T08:00:00", "datetime", "exif", gps: (59.91, 10.75));
    library.Item("u", "2020-03-01T08:10:00", "datetime", "exif");
    var queries = library.Queries;
    Require(queries.PlacePlanFor(new[] { "minnex_item_u" }) is not null && queries.FactReads == 1, $"A plan reads what the library holds as a whole; read {queries.FactReads} times.");

    // A change of a person, and what the library holds as a whole cannot be read: the request that waited for it says so.
    ThumbnailTestSupport.Execute(library.Path, """UPDATE library_settings SET value = '{"person":"person_me"}' WHERE key = 'people.me'; UPDATE persons SET updated_at = '2026-02-01T00:00:00Z';""");
    var failed = false;
    try
    {
      queries.PlacePlanFor(new[] { "minnex_item_u" });
    }
    catch (JsonException)
    {
      failed = true;
    }

    Require(failed && queries.FactReads == 2, $"A read that fails says so to the request that waited for it; read {queries.FactReads} times.");

    // The next change comes before the next try is due: a request reads it itself rather than wait for that try.
    ThumbnailTestSupport.Execute(library.Path, "UPDATE library_settings SET value = '\"person_me\"' WHERE key = 'people.me'; UPDATE persons SET updated_at = '2026-03-01T00:00:00Z';");
    var plan = Task.Run(() => queries.PlacePlanFor(new[] { "minnex_item_u" })).WaitAsync(TestWait.Limit).GetAwaiter().GetResult();
    Require(plan is not null && queries.FactReads == 2,
        $"After a read that failed, a plan is worked out at once without re-reading the failed stamped cache; read for every request {queries.FactReads} times.");
  }

  private static void EveryItemIsReadAsEachItemIs()
  {
    using var library = new TidyTestLibrary();
    var keys = new[] { "cam", "lent", "shot", "veiled", "waiting", "hidden", "named", "inferred", "context", "sharp", "gone" };
    foreach (var (key, index) in keys.Select((key, index) => (key, index)))
    {
      library.Item(key, $"2021-04-{index + 1:00}T12:00:00", "datetime", "exif", gps: key is "named" or "sharp" ? (59.9 + index / 100.0, 10.7) : null, pixels: (400, 300));
    }

    library.Item("dateonly", "2021-04-20", "date", "exif");
    var prior = new ReferenceStatisticsSnapshot(
        "statistics_prior", "model_test", "vocabulary_test", null, 100, DateTimeOffset.UnixEpoch, [], [], null, null,
        new PercentileTable([]), PercentileTable.FromValues(Enumerable.Range(0, 100).Select(value => (double)value)));
    ThumbnailTestSupport.Execute(library.Path, """
        UPDATE minnex_items SET state = 'deleted' WHERE id = 'minnex_item_gone';
        INSERT INTO effective_values (minnex_item_id, captured_at_local, captured_at_precision, captured_at_source, captured_at_from, captured_at_sort_key, canonical_chosen_by, shown_file_count, provenance, signature, fused_at)
        VALUES ('minnex_item_lent', '2021-04-10T09:30:00', 'datetime', 'copy', 'minnex_item_cam', 0, 'score', 1, jsonb('{}'), 's1', '2026-01-01T00:00:00Z'),
               ('minnex_item_cam', '2021-04-01T12:00:00', 'datetime', 'camera', 'file_copy_cam', 0, 'score', 1, jsonb('{}'), 's2', '2026-01-01T00:00:00Z');
        INSERT INTO image_readings (minnex_item_id, model_id, vocabulary_id, policy_id, content_type, content_share, appeal_raw, sharpness_raw, sensitive_scores, source_revision_id, stage_version, read_at)
        SELECT id, 'model_test', 'vocabulary_test', 'policy_test', CASE id WHEN 'minnex_item_shot' THEN 'screenshot' ELSE 'photo' END, 0.9, 0.5,
               CASE id WHEN 'minnex_item_sharp' THEN 80 WHEN 'minnex_item_cam' THEN 10 ELSE NULL END, '{}', shown_revision_id, 1, '2026-01-01T00:00:00Z'
        FROM minnex_items WHERE id IN ('minnex_item_shot', 'minnex_item_sharp', 'minnex_item_cam', 'minnex_item_gone');
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        SELECT shown_revision_id, 1, 1, 'jpg', 'photo', 0, CASE id WHEN 'minnex_item_shot' THEN 'screenshot' ELSE 'camera' END, 'Camera', 1, 'camera', 'camera', jsonb('[]'), jsonb('[]'), '2026-01-01T00:00:00Z'
        FROM minnex_items WHERE id IN ('minnex_item_shot', 'minnex_item_cam');
        INSERT INTO item_sensitivity (minnex_item_id, assessed, not_assessed_reason, policy_id, faces, detector, state, out_of_sight, assessed_at)
        VALUES ('minnex_item_veiled', 1, NULL, 'policy_test', 'no_faces', 'read', 'blurred', 1, '2026-01-01T00:00:00Z'),
               ('minnex_item_waiting', 0, 'waiting_for_fast_path', 'policy_test', 'pending', 'pending', NULL, 0, '2026-01-01T00:00:00Z'),
               ('minnex_item_cam', 1, NULL, 'policy_test', 'no_faces', 'read', 'not_sensitive', 0, '2026-01-01T00:00:00Z');
        INSERT INTO library_settings (key, value, change_id, updated_at) VALUES ('sensitive.enabled', 'true', 'seed', '2026-01-01T00:00:00Z'), ('sensitive.flagged', '"blur"', 'seed', '2026-01-01T00:00:00Z');
        INSERT INTO persons (id, name, hidden, state, created_by, created_at, updated_at) VALUES ('person_hidden', 'Hidden', 1, 'active', 'user', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');
        INSERT INTO item_people (minnex_item_id, person_id, faced) VALUES ('minnex_item_hidden', 'person_hidden', 1);
        INSERT INTO places (id, level, kind, label, name, country, latitude, longitude, updated_at)
        VALUES ('place_vika', 'local', 'named', 'Vika', 'Vika, Oslo', 'Norway', 59.97, 10.7, '2026-01-01T00:00:00Z');
        INSERT INTO item_places (minnex_item_id, latitude, longitude, place_source, own_position, context_only, place_id, inputs, stage_version, derived_by, derived_at)
        VALUES ('minnex_item_named', 59.97, 10.7, 'gps', 1, 0, 'place_vika', '{}', 1, 'name_places', '2026-01-01T00:00:00Z');
        INSERT INTO item_inferred_places (minnex_item_id, latitude, longitude, how, from_minnex_item_id, visit_name, place_id, context_only, stage_version, inferred_at)
        VALUES ('minnex_item_inferred', 60.1, 11.0, 'visit', NULL, 'The cabin', NULL, 0, 1, '2026-01-01T00:00:00Z'),
               ('minnex_item_context', 60.2, 11.1, 'nearby', 'minnex_item_cam', NULL, 'place_vika', 1, 1, '2026-01-01T00:00:00Z');
        """);
    using var connection = PipelineSqlite.OpenRead(library.Path);
    using (var sortKeys = PipelineSqlite.OpenReadWrite(library.Path))
    using (var command = sortKeys.CreateCommand())
    {
      command.CommandText = "UPDATE effective_values SET captured_at_sort_key = $lent WHERE minnex_item_id = 'minnex_item_lent'; UPDATE effective_values SET captured_at_sort_key = $cam WHERE minnex_item_id = 'minnex_item_cam';";
      command.Parameters.AddWithValue("$lent", CaptureSortKey.From(new DateTime(2021, 4, 10, 9, 30, 0)));
      command.Parameters.AddWithValue("$cam", CaptureSortKey.From(new DateTime(2021, 4, 1, 12, 0, 0)));
      command.ExecuteNonQuery();
    }

    var tidy = new TidyLibrary(new CopiesTidyEvidence(new StoredItemReadings(new ReferenceStatisticsStore(new Dictionary<string, ReferenceStatisticsSnapshot>(StringComparer.Ordinal) { ["model_test"] = prior }))));
    var every = tidy.All(connection, CancellationToken.None);
    var each = tidy.Of(connection, every.Select(item => item.MinnexItemId).ToArray(), CancellationToken.None);
    Require(every.Count == 11 && every.SequenceEqual(each), $"Every item read at once is what each item read by its id is: {string.Join("; ", every.Zip(each).Where(pair => pair.First != pair.Second).Select(pair => $"{pair.First} against {pair.Second}"))}.");
    var byId = every.ToDictionary(item => item.MinnexItemId);
    Require(byId["minnex_item_lent"] is { TimeFrom: "copy", Day: "2021-04-10" } && byId["minnex_item_shot"] is { ContentType: "screenshot", OriginKind: "screenshot", PhotoLike: false }
        && byId["minnex_item_veiled"].Veiled && byId["minnex_item_waiting"].Veiled && byId["minnex_item_hidden"].Veiled && !byId["minnex_item_cam"].Veiled
        && byId["minnex_item_named"].PlaceId == "place_vika" && byId["minnex_item_inferred"] is { PlaceFrom: "visit", InferredName: "The cabin" } && byId["minnex_item_context"].PlaceFrom == "name_only"
        && byId["minnex_item_sharp"].SharpnessPercentile == 80 && byId["minnex_item_cam"].SharpnessPercentile == 10,
        $"The evidence of every kind is read: {string.Join("; ", every)}.");
    Require(tidy.OnDays(connection, new[] { "2021-04-10" }, CancellationToken.None).Select(item => item.MinnexItemId).SequenceEqual(new[] { "minnex_item_lent", "minnex_item_sharp" })
        && tidy.OnDays(connection, new[] { "2021-04-02" }, CancellationToken.None).Count == 0,
        "The photos of a day are those whose day it is: a photo is on the day a look-alike lent it a time on, and not on the day its files say.");
  }

  private static void AQuietLibraryIsNotWorkedOutAgain()
  {
    using var library = new TidyTestLibrary();
    library.Item("a", "2019-07-01T10:00:00", "datetime", "exif", gps: (59.9, 10.7));
    library.Item("b", "2019-07-01", "date", "exif");
    library.Item("u", "2019-07-02T12:00:00", "datetime", "exif");
    library.Evidence.Like("b", ("a", 0.9));
    var queries = new TidyQueries(library.Path, new CopiesTidyEvidence());
    var first = queries.Needs("place");
    Thread.Sleep(300);
    var again = queries.NeedsAsync("place", "open", "newest", 0, 10, cameraOnly: false, fresh: false, CancellationToken.None).GetAwaiter().GetResult();
    Require(again["stale"] is null && queries.ItemReads == 1, $"A library nothing happened to is answered from the list worked out, however long ago; read {queries.ItemReads} times.");

    // A stage places a photo, and the job it ran in ends: the feed does not hear of it, the stamp does.
    ThumbnailTestSupport.Execute(library.Path, """
        INSERT INTO item_inferred_places (minnex_item_id, latitude, longitude, how, from_minnex_item_id, context_only, stage_version, inferred_at)
        VALUES ('minnex_item_u', 59.9, 10.7, 'nearby', 'minnex_item_a', 0, 1, '2026-01-01T00:00:00Z');
        """);
    Require(queries.NeedsAsync("place", "open", "newest", 0, 10, cameraOnly: false, fresh: false, CancellationToken.None).GetAwaiter().GetResult()["stale"] is null,
        "What a stage wrote in a job that has not ended yet waits for the job.");
    ThumbnailTestSupport.Execute(library.Path, """
        INSERT INTO jobs (id, type, name, state, enabled_stages, resolved_dag, parallelism_config, created_at, completed_at)
        VALUES ('job_places', 'enrichment', 'Places', 'completed', '[]', '{}', '{}', '2026-01-01T00:00:00Z', '2026-01-01T00:05:00Z');
        """);
    var stale = queries.NeedsAsync("place", "open", "newest", 0, 10, cameraOnly: false, fresh: false, CancellationToken.None).GetAwaiter().GetResult();
    var fresh = queries.Needs("place");
    Require(stale["stale"]?.GetValue<bool>() == true && fresh["counts"]!["nothingToGoBy"]!.GetValue<int>() == first["counts"]!["nothingToGoBy"]!.GetValue<int>() - 1 && queries.ItemReads == 2,
        $"Once the job ended, the list is worked out again and takes the place in: {first["counts"]!.ToJsonString()} then {fresh["counts"]!.ToJsonString()}; read {queries.ItemReads} times.");

    // A pass of a story sweep (the trips) and a change of a person are taken in too.
    ThumbnailTestSupport.Execute(library.Path, "INSERT INTO story_sweep_versions (stage_id, version) VALUES ('find_trips', 1);");
    Require(queries.NeedsAsync("place", "open", "newest", 0, 10, cameraOnly: false, fresh: false, CancellationToken.None).GetAwaiter().GetResult()["stale"]?.GetValue<bool>() == true, "A pass of a story sweep makes the list stale.");
    queries.Needs("place");
    Require(queries.ItemReads == 3, $"Refreshing after a story sweep reads the library's items a third time; read {queries.ItemReads} times.");
    ThumbnailTestSupport.Execute(library.Path, "INSERT INTO persons (id, name, state, created_by, created_at, updated_at) VALUES ('person_new', 'Bo', 'active', 'user', '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z');");
    Require(queries.NeedsAsync("place", "open", "newest", 0, 10, cameraOnly: false, fresh: false, CancellationToken.None).GetAwaiter().GetResult()["stale"]?.GetValue<bool>() == true, "A new person makes the list stale.");
    queries.Needs("place");
    Require(queries.ItemReads == 4, $"Refreshing after a new person reads the library's items a fourth time; read {queries.ItemReads} times.");
  }

  private static IReadOnlyList<string> Ids(JsonNode? node) => node!.AsArray().Select(id => id!.GetValue<string>()).ToArray();

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }

  /// <summary>Items written like the stages write them, and commands run through the intent service on the identity records.</summary>
  internal sealed class TidyTestLibrary : IDisposable
  {
    private readonly ThumbnailTestSupport.TestDatabase database = ThumbnailTestSupport.CreateDatabase();
    private readonly string root;
    private readonly IntentService intent;

    public TidyTestLibrary()
    {
      root = Directory.CreateDirectory(System.IO.Path.Combine(database.Root, "photos")).FullName;
      intent = LibraryIdentityIntent.Create(database.Path, "host_test").Intent;
      Queries = new TidyQueries(database.Path, Evidence);
    }

    public string Path => database.Path;

    public TestEvidence Evidence { get; } = new();

    public TidyScans Scans => new(database.Path, Evidence);

    public TidyQueries Queries { get; }

    public LibraryFeed? Feed => feed;

    public void Item(string key, string? capturedAt, string? precision, string? category, (double Lat, double Lon)? gps = null, (int Width, int Height)? pixels = null)
    {
      LibraryTestRecords.AddFile(database.Path, null, root, $"{key}.jpg", key);
      using var connection = PipelineSqlite.OpenReadWrite(database.Path);
      using var command = connection.CreateCommand();
      command.CommandText = """
          UPDATE minnex_items SET captured_at = $capturedAt, captured_at_precision = $precision, latitude = $lat, longitude = $lon, width = $width, height = $height, file_name = $fileName
          WHERE id = $id;
          INSERT INTO file_copy_provenance (revision_id, schema_version, evidence_version, resolve_job_id, resolved_at, conflict_count, null_field_count, doc)
          VALUES ($revision, 1, 1, 'job_tidy', '2026-09-29T12:00:00.000Z', 0, 0, jsonb($doc));
          """;
      command.Parameters.AddWithValue("$id", "minnex_item_" + key);
      command.Parameters.AddWithValue("$revision", "file_copy_revision_" + key);
      command.Parameters.AddWithValue("$capturedAt", (object?)capturedAt ?? DBNull.Value);
      command.Parameters.AddWithValue("$precision", (object?)precision ?? DBNull.Value);
      command.Parameters.AddWithValue("$lat", (object?)gps?.Lat ?? DBNull.Value);
      command.Parameters.AddWithValue("$lon", (object?)gps?.Lon ?? DBNull.Value);
      command.Parameters.AddWithValue("$width", (object?)pixels?.Width ?? DBNull.Value);
      command.Parameters.AddWithValue("$height", (object?)pixels?.Height ?? DBNull.Value);
      command.Parameters.AddWithValue("$fileName", key);
      var fields = new JsonObject();
      if (capturedAt is not null)
      {
        fields["captured_at"] = new JsonObject { ["value"] = capturedAt, ["by"] = "rule:x", ["category"] = category };
      }

      command.Parameters.AddWithValue("$doc", new JsonObject { ["fields"] = fields }.ToJsonString());
      command.ExecuteNonQuery();
    }

    public void Run(string command, object? payload, params string[] keys) =>
        intent.Execute(new IntentCommandRequest(
            command,
            keys.Select(key => "minnex_item_" + key).ToArray(),
            payload is null ? default : JsonSerializer.SerializeToElement(payload),
            "tidy_where"));

    /// <summary>Queries over a started library feed with the Tidy and Export rows, once it is current.</summary>
    public TidyQueries WithFeed()
    {
      events ??= new LibraryEvents();
      feed = new LibraryFeed(database.Path, events, LibraryViewTestLibrary.FastOptions);
      feed.Start(new IFacetSource[] { new TidyFacetSource(Evidence), new ExportFacetSource() }, Array.Empty<ILibraryRowSource>());
      feed.Ready.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
      feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
      return new TidyQueries(database.Path, Evidence, feed);
    }

    /// <summary>Queries over a library feed that was not started, so its view is never ready.</summary>
    public TidyQueries WithUnstartedFeed()
    {
      events ??= new LibraryEvents();
      feed = new LibraryFeed(database.Path, events, LibraryViewTestLibrary.FastOptions);
      return new TidyQueries(database.Path, Evidence, feed);
    }

    private LibraryEvents? events;
    private LibraryFeed? feed;

    public void Dispose()
    {
      feed?.DisposeAsync().AsTask().GetAwaiter().GetResult();
      events?.Dispose();
      SqliteConnection.ClearAllPools();
      database.Dispose();
    }
  }

  internal sealed class TestEvidence : ITidyEvidence
  {
    private readonly Dictionary<string, List<TidyLookAlike>> lookAlikes = new(StringComparer.Ordinal);
    private int lookAlikeReads;

    public Dictionary<string, TidyReading> Readings { get; } = new(StringComparer.Ordinal);

    /// <summary>How many times look-alikes were read.</summary>
    public int LookAlikeReads => Volatile.Read(ref lookAlikeReads);

    /// <summary>How long a read of look-alikes takes.</summary>
    public TimeSpan Slow { get; set; }

    /// <summary>Optional gate that holds look-alike reads until the test releases it.</summary>
    public ManualResetEventSlim? Gate { get; set; }

    public void Like(string key, params (string Key, double Similarity)[] others) =>
        lookAlikes["minnex_item_" + key] = others.Select(other => new TidyLookAlike("minnex_item_" + other.Key, other.Similarity)).ToList();

    IReadOnlyDictionary<string, TidyReading> ITidyEvidence.Readings(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds) =>
        (minnexItemIds ?? Readings.Keys).Where(Readings.ContainsKey).ToDictionary(id => id, id => Readings[id], StringComparer.Ordinal);

    public IReadOnlyDictionary<string, IReadOnlyList<TidyLookAlike>> LookAlikes(SqliteConnection connection, IReadOnlyCollection<string> minnexItemIds)
    {
      Interlocked.Increment(ref lookAlikeReads);
      if (Gate is { } gate && !gate.Wait(TestWait.Limit))
      {
        throw new TimeoutException("TestEvidence look-alike gate was not released within TestWait.Limit.");
      }

      Thread.Sleep(Slow);
      return minnexItemIds.Where(lookAlikes.ContainsKey).ToDictionary(id => id, id => (IReadOnlyList<TidyLookAlike>)lookAlikes[id], StringComparer.Ordinal);
    }

    public IReadOnlyDictionary<string, TidyPlace> Places(SqliteConnection connection, IReadOnlyCollection<string>? minnexItemIds) =>
        new Dictionary<string, TidyPlace>(StringComparer.Ordinal);

    public IReadOnlyCollection<string> CopyTimedOn(SqliteConnection connection, IReadOnlyCollection<string> days) =>
        Readings.Where(pair => pair.Value.CopyTime is { Length: >= 19 } time && days.Contains(time[..10])).Select(pair => pair.Key).ToArray();
  }
}
