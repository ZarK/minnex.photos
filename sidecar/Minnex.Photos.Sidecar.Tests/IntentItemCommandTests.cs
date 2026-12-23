using Minnex.Photos.Sidecar;

/// <summary>Commands about minnex items and file copies: validation and what each stores.</summary>
internal static class IntentItemCommandTests
{
  public static void Run()
  {
    CaptureTimesValidateAndRecordHowTheyWereGiven();
    MovingTimesMovesOnlyItemsWithATimeOfDay();
    ADateIsStoredWithoutATime();
    RoughDatesFollowTheirPrecision();
    AgeAnswersTakeTheirDateFromTheBirthValue();
    KeepingTheDateClearingAndRejectingACopyTime();
    PlacesValidateAndCanCreateASpot();
    InferredPlacesAreRejectedWithTheirSource();
    ShowingAndSettingAsideFileCopies();
    MarkingFileCopiesAsEdits();
    SplittingCopiesTheIntentAndItsUndoJoinsTheCopyBack();
    StackCoversAreOnePerStack();
    TitlesAndCaptionsKeepAnEmptyTextAsCleared();
    KeywordsIgnoreLetterCaseAndAiLabelsCanBeTakenAway();
    TurnsAreStoredOnTheShownFileCopy();
    SensitivityOverridesRecordTheClassifierStateAndLevel();
    DeferralsAndTheExport();
    PhotoFavoritesAndAppleImportMapping();
    EnvelopeAndTargetErrors();
    Console.WriteLine("Intent item command tests passed.");
  }

  private static void CaptureTimesValidateAndRecordHowTheyWereGiven()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem("IMG_0412.JPG", "IMG_0412.HEIC");
    var other = library.AddItem();
    library.Fails("setCaptureTime", new { at = "2014-07-12T14:32:00", shiftMinutes = 5 }, new[] { item }, "payload.at");
    library.Fails("setCaptureTime", new { }, new[] { item }, "payload.at");
    library.Fails("setCaptureTime", new { at = "2014-07-12 14:32" }, new[] { item }, "payload.at");
    library.Fails("setCaptureTime", new { at = "1825-12-31T23:59:59" }, new[] { item }, "payload.at");
    library.Fails("setCaptureTime", new { at = "2026-10-01T00:00:00" }, new[] { item }, "payload.at");
    library.Fails("setCaptureTime", new { at = "2014-07-12T14:32:00", when = "now" }, new[] { item }, "payload.when");
    library.Fails("setCaptureTime", new { at = "2014-07-12T14:32:00", from = library.Targets.CopyOf(other) }, new[] { item }, "payload.from");
    library.Fails("setCaptureTime", new { at = "2014-07-12T14:32:00", why = "like" }, new[] { item }, "payload.from");
    library.Run("setCaptureTime", new { at = "2026-09-30T23:00:00" }, new[] { item });

    var fromCopy = library.Run("setCaptureTime", new { at = "2014-07-12T14:32:00", from = library.Targets.CopyOf(item, 1) }, new[] { item });
    Require(Row(library, item) == $"datetime|2014-07-12T14:32:00|null|from_file_copy|null|{library.Targets.CopyOf(item, 1)}", "A time chosen from a file copy records that file copy.");
    Require(Action(library, fromCopy) == "time.from_file_copy", "It records the action time.from_file_copy.");
    var lookAlike = library.Run("setCaptureTime", new { at = "2014-07-12T14:33:00", from = other, why = "like" }, new[] { item });
    Require(Row(library, item) == $"datetime|2014-07-12T14:33:00|null|look_alike|{other}|null", "A time put where its look-alikes are records the look-alike.");
    Require(Action(library, lookAlike) == "time.from_look_alike", "It records the action time.from_look_alike.");
  }

  private static void MovingTimesMovesOnlyItemsWithATimeOfDay()
  {
    using var library = new IntentTestLibrary();
    var own = library.AddItem();
    var camera = library.AddItem();
    var dateOnly = library.AddItem();
    var none = library.AddItem();
    library.Run("setCaptureTime", new { at = "2014-07-12T14:32:00" }, new[] { own });
    library.Evidence.CaptureTimes[camera] = new IntentCaptureTime("2015-01-01T10:00:00", HasTimeOfDay: true);
    library.Evidence.CaptureTimes[dateOnly] = new IntentCaptureTime("2015-01-01T16:00:00", HasTimeOfDay: false);
    library.Fails("setCaptureTime", new { shiftMinutes = 0 }, new[] { own }, "payload.shiftMinutes");
    library.Fails("setCaptureTime", new { shiftMinutes = 5, from = camera }, new[] { own }, "payload.from");

    var moved = library.Run("setCaptureTime", new { shiftMinutes = 90 }, new[] { own, camera, dateOnly, none }, surface: "tidy_time_window");
    Require(moved.LogIds.Count == 2 && Action(library, moved) == "time.move_by", "Moving times changes only the items with a time of day.");
    Require(library.Scalar<string>("SELECT local_datetime || '|' || how || '|' || moved_by_minutes FROM item_capture_time_intent WHERE minnex_item_id = $id;", ("$id", own)) == "2014-07-12T16:02:00|moved_by|90", "The user's own time moves.");
    Require(library.Scalar<string>("SELECT local_datetime FROM item_capture_time_intent WHERE minnex_item_id = $id;", ("$id", camera)) == "2015-01-01T11:30:00", "The camera's time moves.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_capture_time_intent WHERE minnex_item_id IN ($a, $b);", ("$a", dateOnly), ("$b", none)) == 0, "A date only and an item without a time stay as they are.");
  }

  private static void ADateIsStoredWithoutATime()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    library.Fails("setCaptureDate", new { date = "2014-13-01" }, new[] { item }, "payload.date");
    library.Fails("setCaptureDate", new { date = "2014-07-12T12:00:00" }, new[] { item }, "payload.date");
    var result = library.Run("setCaptureDate", new { date = "2014-07-12" }, new[] { item });
    Require(Row(library, item) == "date|null|2014-07-12|by_hand|null|null", "A date is stored with no time of day.");
    Require(Action(library, result) == "time.set_date_only", "It records the action time.set_date_only.");
  }

  private static void RoughDatesFollowTheirPrecision()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    library.Run("setRoughDate", new { precision = "month", year = 1987, month = 7 }, new[] { item });
    Require(Rough(library, item) == "month|1987|7|null|null|null|by_hand|null", "A month keeps its year and month.");
    library.Run("setRoughDate", new { precision = "season", year = 1987, season = "summer", hint = "folder_name" }, new[] { item });
    Require(Rough(library, item) == "season|1987|null|summer|null|null|by_hand|folder_name", "A season keeps its season and the hint used.");
    library.Run("setRoughDate", new { precision = "range", fromYear = 1990, toYear = 1985 }, new[] { item });
    Require(Rough(library, item) == "range|null|null|null|1985|1990|by_hand|null", "A range with its years reversed is stored in order.");
    library.Run("setRoughDate", new { precision = "about", year = 1987 }, new[] { item });
    Require(Rough(library, item) == "about|1987|null|null|null|null|by_hand|null", "Around a year keeps the year.");
    library.Fails("setRoughDate", new { precision = "year", year = 1987, month = 7 }, new[] { item }, "payload.month");
    library.Fails("setRoughDate", new { precision = "year", year = 1849 }, new[] { item }, "payload.year");
    library.Fails("setRoughDate", new { precision = "year", year = 2027 }, new[] { item }, "payload.year");
    library.Fails("setRoughDate", new { precision = "decade", year = 1987 }, new[] { item }, "payload.precision");
    library.Fails("setRoughDate", new { year = 1987 }, new[] { item }, "payload.precision");
    library.Fails("setRoughDate", new { precision = "season", year = 1987, season = "monsoon" }, new[] { item }, "payload.season");
  }

  private static void AgeAnswersTakeTheirDateFromTheBirthValue()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    var dated = Person(library, "Anna", born: "1980-05-20");
    var yearOnly = Person(library, "Ben", born: "1980");
    var unborn = Person(library, "Cleo");
    var young = Person(library, "Dag", born: "2025");

    var byAge = library.Run("setRoughDate", new { why = "age", age = new { personId = dated, months = 5 } }, new[] { item }, surface: "tidy_scans");
    Require(Rough(library, item) == "month|1980|10|null|null|null|by_age|null", "Under 24 months, a full birth date gives the month.");
    Require(library.Scalar<string>("SELECT age_person_id || '|' || age_months || '|' || age_birth_value FROM item_capture_time_intent WHERE minnex_item_id = $id;", ("$id", item)) == $"{dated}|5|1980-05-20", "An age answer stores the person, the age and the birth value used.");
    Require(Action(library, byAge) == "time.set_by_age", "It records the action time.set_by_age.");
    library.Run("setRoughDate", new { why = "age", age = new { personId = dated, months = 30 } }, new[] { item });
    Require(Rough(library, item) == "about|1982|null|null|null|null|by_age|null", "From 24 months it is around a year.");
    library.Run("setRoughDate", new { why = "age", age = new { personId = yearOnly, months = 5 } }, new[] { item });
    Require(Rough(library, item) == "range|null|null|null|1980|1981|by_age|null", "A birth year alone gives the window of that year moved by the age.");
    library.Run("setRoughDate", new { why = "age", age = new { personId = yearOnly, months = 0 } }, new[] { item });
    Require(Rough(library, item) == "year|1980|null|null|null|null|by_age|null", "A window inside one year gives that year.");
    library.Run("setRoughDate", new { why = "age", age = new { personId = yearOnly, months = 30 } }, new[] { item });
    Require(Rough(library, item) == "about|1983|null|null|null|null|by_age|null", "From 24 months, around the year of the window's middle.");
    library.Fails("setRoughDate", new { why = "age", age = new { personId = unborn, months = 5 } }, new[] { item }, "payload.age.personId");
    library.Fails("setRoughDate", new { why = "age", precision = "year", age = new { personId = dated, months = 5 } }, new[] { item }, "payload.precision");
    library.Fails("setRoughDate", new { why = "age", age = new { personId = young, months = 36 } }, new[] { item }, "payload.age.months");
    library.Fails("setRoughDate", new { precision = "year", year = 1987, age = new { personId = dated, months = 5 } }, new[] { item }, "payload.age");
  }

  private static void KeepingTheDateClearingAndRejectingACopyTime()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    var lookAlike = library.AddItem();
    library.Run("keepDateOnly", targets: new[] { item }, surface: "tidy_when");
    Require(library.Scalar<string>("SELECT kind FROM item_capture_time_intent WHERE minnex_item_id = $id;", ("$id", item)) == "date_kept", "Keep only the date is a capture time intent of its own.");
    library.Run("clearCaptureTime", targets: new[] { item });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_capture_time_intent;") == 0, "Clearing puts back the time from the files.");

    library.Fails("rejectCopyTime", null, new[] { item }, "targets[0]");
    library.Evidence.CopyTimes[item] = new IntentCopyTime(lookAlike, "2014-07-12T14:32:00");
    library.Run("rejectCopyTime", targets: new[] { item });
    Require(library.Scalar<string>("SELECT rejected_source_minnex_item_id || '|' || rejected_value FROM item_time_rejections WHERE minnex_item_id = $id;", ("$id", item)) == $"{lookAlike}|2014-07-12T14:32:00", "Not this time records the look-alike and the time it rejects.");
  }

  private static void PlacesValidateAndCanCreateASpot()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem("IMG_1.JPG", "IMG_1.HEIC");
    var other = library.AddItem();
    library.Fails("setPlace", new { location = new { lat = 0, lon = 0 } }, new[] { item }, "payload.location");
    library.Fails("setPlace", new { location = new { lat = 91, lon = 10 } }, new[] { item }, "payload.location.lat");
    library.Fails("setPlace", new { location = new { lat = 59 } }, new[] { item }, "payload.location.lon");
    library.Fails("setPlace", new { }, new[] { item }, "payload.location");
    library.Fails("setPlace", new { location = new { lat = 59.9, lon = 10.7 }, placeId = "place_1", name = "Harbour" }, new[] { item }, "payload.placeId");
    library.Fails("setPlace", new { location = new { lat = 59.9, lon = 10.7 }, why = "guess" }, new[] { item }, "payload.why");
    library.Fails("setPlace", new { location = new { lat = 59.9, lon = 10.7 }, evidence = new[] { "minnex_item_unknown" } }, new[] { item }, "payload.evidence[0]");
    library.Fails("setPlace", new { location = new { lat = 59.9, lon = 10.7 }, evidence = Enumerable.Repeat(other, 41).ToArray() }, new[] { item }, "payload.evidence");
    library.Fails("setPlace", new { location = new { lat = 59.9, lon = 10.7 }, fromFileCopyId = library.Targets.CopyOf(other) }, new[] { item }, "payload.fromFileCopyId");

    var spot = library.Run("setPlace", new { location = new { lat = 59.9, lon = 10.7 }, name = "Harbour", address = "Kaia 1", town = "Oslo", country = "Norway", why = "near", evidence = new[] { other } }, new[] { item }, surface: "tidy_sorter");
    var userPlaceId = spot.Created["userPlaceId"]!.GetValue<string>();
    Require(library.Scalar<string>("SELECT name || '|' || kind || '|' || town || '|' || country || '|' || created_from || '|' || state FROM user_places WHERE id = $id;", ("$id", userPlaceId)) == "Harbour|spot|Oslo|Norway|tidy_sorter|active", "A named spot becomes a user place in the same change set.");
    Require(library.Scalar<string>("SELECT user_place_id || '|' || how || '|' || address || '|' || evidence_minnex_item_ids FROM item_place_intent WHERE minnex_item_id = $id;", ("$id", item)) == $"{userPlaceId}|near|Kaia 1|[\"{other}\"]", "The place names the spot, the reason and its evidence.");
    Require(library.Scalar<string>("SELECT reason FROM intent_changes WHERE target_kind = 'minnex_item' AND field = 'place';") == $"{{\"kind\":\"near\",\"evidence\":[\"{other}\"]}}", "The change keeps the reason and its evidence for the history.");
    Require(library.Scalar<long>("SELECT COUNT(DISTINCT change_set_id) FROM intent_changes;") == 1, "The spot and the place are one decision.");

    var fromCopy = library.Run("setPlace", new { location = new { lat = 60.1, lon = 11.2 }, fromFileCopyId = library.Targets.CopyOf(item, 1) }, new[] { item });
    Require(library.Scalar<string>("SELECT how || '|' || source_file_copy_id FROM item_place_intent WHERE minnex_item_id = $id;", ("$id", item)) == $"from_file_copy|{library.Targets.CopyOf(item, 1)}", "Another file's GPS records that file copy.");
    Require(Action(library, fromCopy) == "place.from_file_copy", "It records the action place.from_file_copy.");
    library.Run("clearPlace", targets: new[] { item });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_place_intent;") == 0, "Clearing puts back the GPS of the files.");
  }

  private static void InferredPlacesAreRejectedWithTheirSource()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    var other = library.AddItem();
    library.Fails("rejectInferredPlace", null, new[] { item }, "targets[0]");
    library.Fails("rejectInferredPlace", null, new[] { item, other }, "targets");
    library.Evidence.InferredPlaces[item] = new IntentInferredPlace("visit", 59.91, 10.75);
    library.Run("rejectInferredPlace", targets: new[] { item });
    Require(library.Scalar<string>("SELECT rejected_source || '|' || rejected_latitude || '|' || rejected_longitude FROM item_place_rejections WHERE minnex_item_id = $id;", ("$id", item)) == "visit|59.91|10.75", "Not here records the source and position it rejects.");
  }

  private static void ShowingAndSettingAsideFileCopies()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem("A.JPG", "B.JPG", "C.JPG");
    var other = library.AddItem();
    var (b, c) = (library.Targets.CopyOf(item, 1), library.Targets.CopyOf(item, 2));
    library.Run("showFileCopy", new { fileCopyId = b }, new[] { item }, surface: "compare_files");
    Require(library.Scalar<string>("SELECT file_copy_id FROM minnex_item_canonical_choices WHERE minnex_item_id = $id;", ("$id", item)) == b, "Show this one stores the canonical choice.");
    library.Fails("showFileCopy", new { fileCopyId = library.Targets.CopyOf(other) }, new[] { item }, "payload.fileCopyId");

    var aside = library.Run("setFileCopyAside", new { aside = true }, new[] { c }, surface: "compare_files");
    Require(library.Scalar<string>("SELECT set_aside || '|' || set_aside_change_id FROM file_copy_intent WHERE file_copy_id = $id;", ("$id", c)) == $"1|{aside.LogIds[0]}", "Set aside is stored on the file copy with its change.");
    Require(aside.AffectedMinnexItemIds.SequenceEqual(new[] { item }) && library.Scalar<string>("SELECT minnex_item_id FROM intent_changes WHERE id = $id;", ("$id", aside.LogIds[0])) == item, "A file copy change records its minnex item, so the item's history shows it.");
    library.Fails("showFileCopy", new { fileCopyId = c }, new[] { item }, "payload.fileCopyId");
    var useAgain = library.Run("setFileCopyAside", new { aside = false }, new[] { c });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copy_intent;") == 0 && Action(library, useAgain) == "copies.use_again", "Use it again removes the set-aside.");
    library.Fails("setFileCopyAside", new { aside = true }, new[] { "file_copy_unknown" }, "targets[0]");
  }

  private static void MarkingFileCopiesAsEdits()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem("A.JPG", "B.JPG", "C.JPG");
    var (a, b, c) = (library.Targets.CopyOf(item, 0), library.Targets.CopyOf(item, 1), library.Targets.CopyOf(item, 2));
    string? Mark(string copy) => library.Rows("SELECT marked_edit FROM file_copy_intent WHERE file_copy_id = $id;", ("$id", copy)).SingleOrDefault();
    string? Label(IntentCommandResult result) => library.Scalar<string>("SELECT label FROM intent_change_sets WHERE id = $id;", ("$id", result.ChangeSetId));

    var markB = library.Run("markFileCopyEdit", new { edit = true }, new[] { b }, surface: "compare_files");
    Require(library.Scalar<string>("SELECT marked_edit || '|' || marked_edit_change_id FROM file_copy_intent WHERE file_copy_id = $id;", ("$id", b)) == $"1|{markB.LogIds.Single()}", "Mark as an edit is stored on the file copy with its change.");
    Require(Action(library, markB) == "copies.mark_edit" && Label(markB) == "B.JPG marked as an edit", "A mark is recorded as copies.mark_edit with the file's name.");
    Require(markB.AffectedMinnexItemIds.SequenceEqual(new[] { item }) && library.Scalar<string>("SELECT minnex_item_id FROM intent_changes WHERE id = $id;", ("$id", markB.LogIds[0])) == item, "A mark records its minnex item, so the item's history shows it.");

    var markC = library.Run("markFileCopyEdit", new { edit = true }, new[] { c }, surface: "compare_files");
    Require(Mark(b) == "1" && Mark(c) == "1" && Mark(a) is null, "More than one file copy can be marked, and a mark changes nothing for the other file copies.");

    var unmarkB = library.Run("markFileCopyEdit", new { edit = false }, new[] { b }, surface: "compare_files");
    Require(Mark(b) is null && Mark(c) == "1", "Removing a mark leaves the other mark.");
    Require(Action(library, unmarkB) == "copies.unmark_edit" && Label(unmarkB) == "B.JPG no longer marked as an edit", "A removal is recorded as copies.unmark_edit with the file's name.");

    var changeSets = library.Scalar<long>("SELECT COUNT(*) FROM intent_change_sets;");
    var again = library.Run("markFileCopyEdit", new { edit = true }, new[] { c }, surface: "compare_files");
    Require(again.ChangeSetId is null && library.Scalar<long>("SELECT COUNT(*) FROM intent_change_sets;") == changeSets, "Marking a marked file copy writes no change.");

    library.Run("undo", new { changeSetId = markC.ChangeSetId }, surface: "compare_files");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copy_intent;") == 0, "The undo of a mark removes it, and the row of the file copy goes.");

    var both = library.Run("markFileCopyEdit", new { edit = true }, new[] { b, c }, surface: "compare_files");
    Require(both.ChangeSetId is not null && both.LogIds.Count == 2 && Label(both) == "2 files marked as an edit", "Two file copies are marked in one change set.");

    library.Run("setFileCopyAside", new { aside = true }, new[] { b }, surface: "compare_files");
    library.Run("setFileCopyAside", new { aside = false }, new[] { b }, surface: "compare_files");
    Require(Mark(b) == "1", "A file copy that is marked keeps its row when it is used again.");
    library.Run("markFileCopyEdit", new { edit = false }, new[] { b }, surface: "compare_files");
    Require(library.Rows("SELECT file_copy_id FROM file_copy_intent WHERE file_copy_id = $id;", ("$id", b)).Count == 0, "The row goes when the mark is removed too.");

    library.Fails("markFileCopyEdit", new { }, new[] { b }, "payload.edit");
    library.Fails("markFileCopyEdit", new { edit = true, aside = true }, new[] { b }, "payload.aside");
    library.Fails("markFileCopyEdit", new { edit = true }, new[] { "file_copy_unknown" }, "targets[0]");
    library.Fails("markFileCopyEdit", new { edit = true }, Array.Empty<string>(), "targets");
  }

  private static void SplittingCopiesTheIntentAndItsUndoJoinsTheCopyBack()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem("A.JPG", "B.JPG", "C.JPG");
    var single = library.AddItem("D.JPG");
    var (a, b, c) = (library.Targets.CopyOf(item, 0), library.Targets.CopyOf(item, 1), library.Targets.CopyOf(item, 2));
    library.Run("setTitle", new { text = "Wedding" }, new[] { item });
    library.Run("addKeyword", new { word = "Church" }, new[] { item });
    library.Run("leaveOut", targets: new[] { item });
    library.Run("showFileCopy", new { fileCopyId = b }, new[] { item });
    var album = library.Run("albums.create", new { name = "Summer", kind = "fixed", minnexItemIds = new[] { item } }, surface: "albums").Created["albumId"]!.GetValue<string>();
    library.Fails("splitFileCopy", new { fileCopyId = library.Targets.CopyOf(single) }, new[] { single }, "targets[0]");

    var split = library.Run("splitFileCopy", new { fileCopyId = b }, new[] { item }, surface: "compare_files");
    var newItem = split.Created["minnexItemId"]!.GetValue<string>();
    Require(library.Targets.CopyItem[b] == newItem, "The file copy moved to the new minnex item.");
    Require(library.Rows("SELECT file_copy_a_id || '|' || file_copy_b_id || '|' || decision FROM file_copy_pair_decisions ORDER BY 1;").SequenceEqual(new[] { $"{a}|{b}|not_same_photo", $"{b}|{c}|not_same_photo" }), "A decision is recorded for each pair of the moved copy and a remaining copy.");
    Require(library.Scalar<string>("SELECT value FROM item_text_intent WHERE minnex_item_id = $id;", ("$id", newItem)) == "Wedding", "The new minnex item receives the title.");
    Require(library.Scalar<string>("SELECT keyword FROM media_keywords WHERE minnex_item_id = $id AND source = 'user';", ("$id", newItem)) == "Church", "The new minnex item receives the keywords.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_export_intent WHERE minnex_item_id = $id;", ("$id", newItem)) == 1, "The new minnex item receives the exclusion intent.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM album_items WHERE album_id = $album AND minnex_item_id = $id;", ("$album", album), ("$id", newItem)) == 1, "The new minnex item is in the same fixed albums.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM intent_changes WHERE change_set_id = $set AND minnex_item_id = $id AND actor = 'engine';", ("$set", split.ChangeSetId), ("$id", newItem)) == 4, "Each carried value (title, keyword, export, album) is an engine change in the split's change set.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM minnex_item_canonical_choices;") == 0, "A choice to show the moved copy is removed from the original item.");
    Require(library.Targets.HasUserIntent.Contains(newItem), "The new minnex item has user intent.");

    // The copy gets a title of its own after the split; the most recent change wins when it merges back.
    library.Run("setTitle", new { text = "Only this file" }, new[] { newItem });
    // A decision with a file copy of another minnex item is not the split's and stays.
    var elsewhere = library.AddItem("E.JPG", "F.JPG");
    library.Run("splitFileCopy", new { fileCopyId = library.Targets.CopyOf(elsewhere, 1) }, new[] { elsewhere });
    var otherPair = library.Rows("SELECT file_copy_a_id || '|' || file_copy_b_id FROM file_copy_pair_decisions WHERE file_copy_a_id NOT IN ($a, $b, $c) AND file_copy_b_id NOT IN ($a, $b, $c);", ("$a", a), ("$b", b), ("$c", c)).Single();
    var samePairA = string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
    using (var connection = library.Open())
    using (var command = connection.CreateCommand())
    {
      command.CommandText = "UPDATE file_copy_pair_decisions SET decision = 'same_photo' WHERE file_copy_a_id = $a AND file_copy_b_id = $b;";
      command.Parameters.AddWithValue("$a", samePairA.Item1);
      command.Parameters.AddWithValue("$b", samePairA.Item2);
      command.ExecuteNonQuery();
    }

    var undo = library.Run("undo", new { changeSetId = split.ChangeSetId }, surface: "compare_files");
    Require(library.Targets.CopyItem[b] == item && library.Targets.Aliases[newItem] == item, "The undo of the split joins the copy back, and the emptied minnex item merges into the original.");
    Require(
        library.Rows("SELECT file_copy_a_id || '|' || file_copy_b_id || '|' || decision FROM file_copy_pair_decisions ORDER BY 1;")
            .SequenceEqual(new[] { $"{samePairA.Item1}|{samePairA.Item2}|same_photo", $"{otherPair}|not_same_photo" }.OrderBy(x => x, StringComparer.Ordinal)),
        "Joining removes not_same_photo decisions with the minnex item's copies, and keeps same_photo and other pairs.");
    Require(library.Scalar<string>("SELECT value FROM item_text_intent WHERE minnex_item_id = $id;", ("$id", item)) == "Only this file", "The retired item's newer title wins in the merge.");
    Require(library.Scalar<string>("SELECT action FROM intent_change_sets WHERE id = $id;", ("$id", undo.ChangeSetId)) == "copies.join", "The undo of a split is recorded as It is this photo.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM intent_changes WHERE minnex_item_id = $id;", ("$id", newItem)) == 0, "The retired item's history moves to the surviving item.");

    using var withoutIdentity = new IntentTestLibrary();
    var both = withoutIdentity.AddItem("A.JPG", "B.JPG");
    var service = withoutIdentity.CreateService(withoutIdentity.Services with { Identity = null });
    try
    {
      service.Execute(IntentTestLibrary.Request("splitFileCopy", new { fileCopyId = withoutIdentity.Targets.CopyOf(both, 1) }, new[] { both }));
      throw new InvalidOperationException("Splitting needs the identity operations.");
    }
    catch (IntentValidationException exception)
    {
      Require(exception.Field == "command", "Without identity operations a split fails validation on the command.");
    }
  }

  private static void StackCoversAreOnePerStack()
  {
    using var library = new IntentTestLibrary();
    var (x, y, z, alone) = (library.AddItem(), library.AddItem(), library.AddItem(), library.AddItem());
    library.Evidence.Stacks["stack_1"] = new List<string> { x, y, z };
    library.Run("chooseStackCover", targets: new[] { x });
    library.Run("chooseStackCover", targets: new[] { y });
    Require(library.Rows("SELECT minnex_item_id || '|' || stack_id_at_choice FROM stack_cover_choices;").SequenceEqual(new[] { $"{y}|stack_1" }), "Choosing a cover clears the choice of the other members.");
    library.Fails("chooseStackCover", null, new[] { alone }, "targets[0]");
    library.Fails("clearStackCover", null, new[] { "stack_unknown" }, "targets[0]");
    library.Run("clearStackCover", targets: new[] { "stack_1" });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM stack_cover_choices;") == 0, "The library chooses again.");
  }

  private static void TitlesAndCaptionsKeepAnEmptyTextAsCleared()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    library.Run("setTitle", new { text = "  Wedding at the altar  " }, new[] { item });
    Require(library.Scalar<string>("SELECT value FROM item_text_intent WHERE field = 'title';") == "Wedding at the altar", "A title is trimmed.");
    var cleared = library.Run("setTitle", new { text = "" }, new[] { item });
    Require(library.Scalar<string>("SELECT value FROM item_text_intent WHERE field = 'title';") == string.Empty, "An empty title is kept: it means cleared.");
    Require(library.Scalar<string>("SELECT label FROM intent_change_sets WHERE id = $id;", ("$id", cleared.ChangeSetId)) == "Title cleared", "Its label says the title was cleared.");
    library.Run("setTitle", new { text = (string?)null }, new[] { item });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_text_intent;") == 0, "A null title puts back the words from the files.");
    library.Fails("setTitle", new { }, new[] { item }, "payload.text");
    library.Fails("setTitle", new { text = new string('a', 501) }, new[] { item }, "payload.text");
    library.Run("setCaption", new { text = new string('a', 5_000) }, new[] { item });
    library.Fails("setCaption", new { text = new string('a', 5_001) }, new[] { item }, "payload.text");
  }

  private static void KeywordsIgnoreLetterCaseAndAiLabelsCanBeTakenAway()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    var other = library.AddItem();
    library.Run("addKeyword", new { word = " Beach " }, new[] { item });
    Require(library.Rows("SELECT keyword || '|' || keyword_key || '|' || source || '|' || removed_by_user FROM media_keywords;").SequenceEqual(new[] { "Beach|beach|user|0" }), "A keyword is kept as typed, keyed without letter case.");
    Require(library.Run("addKeyword", new { word = "beach" }, new[] { item }).ChangeSetId is null, "A keyword already there in any letter case changes nothing.");
    library.Fails("addKeyword", new { word = " " }, new[] { item }, "payload.word");
    library.Fails("addKeyword", new { word = new string('k', 101) }, new[] { item }, "payload.word");
    library.Run("removeKeyword", new { word = "BEACH" }, new[] { item });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM media_keywords;") == 0, "Removing a keyword ignores letter case.");
    library.Fails("removeKeyword", new { word = "beach" }, new[] { item }, "payload.word");

    library.Evidence.AiLabels[item] = new List<IntentAiLabel> { new("boat", "concept_boat") };
    library.Fails("rejectAiKeyword", new { label = "boat" }, new[] { other }, "payload.label");
    library.Run("rejectAiKeyword", new { label = "Boat" }, new[] { item, other });
    Require(library.Rows("SELECT minnex_item_id || '|' || keyword || '|' || removed_by_user || '|' || concept_id FROM media_keywords;").SequenceEqual(new[] { $"{item}|boat|1|concept_boat" }), "A taken-away AI keyword keeps the label as shown and its concept id, on the items that have it.");
    library.Run("addKeyword", new { word = "Boat" }, new[] { item });
    Require(library.Scalar<long>("SELECT removed_by_user FROM media_keywords;") == 0, "Adding a taken-away keyword as the user's own makes it the user's keyword.");
    library.Run("rejectAiKeyword", new { label = "boat" }, new[] { item });
    library.Run("restoreAiKeywords", targets: new[] { item });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM media_keywords;") == 0, "Put back returns every taken-away AI keyword.");
  }

  private static void TurnsAreStoredOnTheShownFileCopy()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem("SCAN.TIF", "SCAN.JPG");
    var shown = library.Targets.CopyOf(item, 0);
    library.Run("turn", new { quarterTurns = 1 }, new[] { item });
    library.Run("turn", new { quarterTurns = 1 }, new[] { item });
    Require(library.Scalar<long>("SELECT quarter_turns FROM file_copy_intent WHERE file_copy_id = $id;", ("$id", shown)) == 2, "Turns add up on the file copy that shows the minnex item.");
    library.Run("turn", new { quarterTurns = -1 }, new[] { item });
    var back = library.Run("turn", new { quarterTurns = -1 }, new[] { item });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM file_copy_intent;") == 0, "Turning back to upright removes the turn.");
    Require(library.Scalar<string>("SELECT label FROM intent_change_sets WHERE id = $id;", ("$id", back.ChangeSetId)) == "Turned left", "A turn to the left is labelled so.");
    library.Fails("turn", new { quarterTurns = 2 }, new[] { item }, "payload.quarterTurns");
    library.Fails("turn", new { quarterTurns = 0 }, new[] { item }, "payload.quarterTurns");
  }

  private static void SensitivityOverridesRecordTheClassifierStateAndLevel()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    library.Evidence.ClassifierStates[item] = "blurred";
    library.Run("setSensitivity", new { state = "sensitive" }, new[] { item });
    Require(library.Scalar<string>("SELECT override_state || '|' || classifier_state_at_override || '|' || level_at_override FROM sensitive_content_overrides;") == "sensitive|blurred|strictest", "An override records the classifier's state and the level in force.");
    library.Run("settings.set", new { key = "sensitive.level", value = "strict" }, surface: "sensitive_filter");
    library.Run("setSensitivity", new { state = "not" }, new[] { item });
    Require(library.Scalar<string>("SELECT override_state || '|' || level_at_override FROM sensitive_content_overrides;") == "not_sensitive|strict", "The level in force is the library's setting.");
    foreach (var rejected in new[] { "maybe", "keep", "hide", "show" })
    {
      library.Fails("setSensitivity", new { state = rejected }, new[] { item }, "payload.state");
    }

    library.Run("clearSensitivity", targets: new[] { item });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM sensitive_content_overrides;") == 0, "The classifier decides again.");
    VerifyLegacySensitivityOverrideMigration();
  }

  private static void VerifyLegacySensitivityOverrideMigration()
  {
    var path = Path.Combine(Path.GetTempPath(), "minnex.photos", "intent-migration-tests", $"sens-{Guid.NewGuid():N}.db");
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    try
    {
      using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
      {
        connection.Open();
        using var setup = connection.CreateCommand();
        setup.CommandText = string.Join("\n", IntentSchema.Part.Statements);
        setup.ExecuteNonQuery();
        setup.CommandText = """
            INSERT INTO sensitive_content_overrides (minnex_item_id, override_state, created_at, updated_at) VALUES
                ('item_keep', 'keep_blurred', '2026-01-01', '2026-01-01'),
                ('item_hide', 'hidden', '2026-01-01', '2026-01-01'),
                ('item_show', 'always_show', '2026-01-01', '2026-01-01'),
                ('item_not', 'not_sensitive', '2026-01-01', '2026-01-01');
            """;
        setup.ExecuteNonQuery();

        using var transaction = connection.BeginTransaction();
        using var migrate = connection.CreateCommand();
        migrate.Transaction = transaction;
        IntentSchema.Part.Seed!(migrate);
        IntentSchema.Part.Seed!(migrate);
        transaction.Commit();
      }

      using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
      {
        connection.Open();
        using var rowsCmd = connection.CreateCommand();
        rowsCmd.CommandText = "SELECT minnex_item_id || '|' || override_state FROM sensitive_content_overrides ORDER BY minnex_item_id;";
        var rows = new List<string>();
        using (var reader = rowsCmd.ExecuteReader())
        {
          while (reader.Read()) rows.Add(reader.GetString(0));
        }

        Require(rows.SequenceEqual(new[] { "item_hide|sensitive", "item_keep|sensitive", "item_not|not_sensitive", "item_show|not_sensitive" }),
            $"Legacy overrides migrate idempotently: {string.Join(", ", rows)}.");
      }
    }
    finally
    {
      try { File.Delete(path); } catch { }
    }
  }

  private static void DeferralsAndTheExport()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    library.Run("leaveForNow", new { room = "place" }, new[] { item }, surface: "tidy_where");
    library.Run("leaveForNow", new { room = "time" }, new[] { item }, surface: "tidy_when");
    Require(library.Rows("SELECT room FROM item_deferrals ORDER BY room;").SequenceEqual(new[] { "when", "where" }), "Leave for now is kept per minnex item and room.");
    library.Run("takeUpAgain", new { room = "place" }, new[] { item }, surface: "tidy_where");
    Require(library.Rows("SELECT room FROM item_deferrals;").SequenceEqual(new[] { "when" }), "Take it up again removes that room's deferral.");
    library.Fails("leaveForNow", new { room = "people" }, new[] { item }, "payload.room");

    var exportColumns = library.Rows("SELECT name FROM pragma_table_info('item_export_intent') ORDER BY cid;");
    Require(exportColumns.SequenceEqual(new[] { "minnex_item_id", "change_id" }), $"item_export_intent has no reason or state columns: {string.Join(", ", exportColumns)}.");
    library.Fails("leaveOut", new { reason = "junk" }, new[] { item }, "payload.reason");
    library.Fails("leaveOut", new { reason = "other" }, new[] { item }, "payload.reason");
    library.Fails("keepIn", new { reason = "junk" }, new[] { item }, "payload.reason");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_export_intent;") == 0, "Refused payloads leave item_export_intent unchanged.");
    library.Run("leaveOut", targets: new[] { item });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_export_intent WHERE minnex_item_id = $id;", ("$id", item)) == 1, "Exclude stores boolean row presence.");
    library.Run("keepIn", targets: new[] { item });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_export_intent;") == 0, "Include removes the exclusion row.");
    library.Run("leaveOut", targets: new[] { item });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_export_intent;") == 1, "Exclude works with an empty payload.");
    VerifyLegacyExportIntentMigration();
  }

  private static void PhotoFavoritesAndAppleImportMapping()
  {
    using var library = new IntentTestLibrary();
    var first = library.AddItem("IMG_0001.JPG");
    var second = library.AddItem("CLIP_0002.MOV");

    library.Fails("favorite", new { extra = true }, new[] { first }, "payload.extra");
    library.Fails("unfavorite", new { extra = true }, new[] { first }, "payload.extra");

    // Toggle favorite on single photo and undo.
    var fav = library.Run("favorite", targets: new[] { first }, surface: "photo_view");
    Require(library.Rows("SELECT minnex_item_id FROM item_favorite_intent;").SequenceEqual(new[] { first }), "Favorite persists in item_favorite_intent.");
    library.Run("undo", new { changeSetId = fav.ChangeSetId });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_favorite_intent;") == 0, "Undo removes favorite.");

    // Bulk favorite photo + video and bulk unfavorite + undo.
    var bulkFav = library.Run("favorite", targets: new[] { first, second }, surface: "library_selection_bar");
    Require(library.Rows("SELECT minnex_item_id FROM item_favorite_intent ORDER BY minnex_item_id;").SequenceEqual(new[] { first, second }.OrderBy(x => x, StringComparer.Ordinal)), "Bulk favorite persists both photo and video.");
    var bulkUnfav = library.Run("unfavorite", targets: new[] { first, second }, surface: "library_selection_bar");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_favorite_intent;") == 0, "Bulk unfavorite clears both items.");
    library.Run("undo", new { changeSetId = bulkUnfav.ChangeSetId });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_favorite_intent;") == 2, "Undo restores bulk unfavorite.");
    library.Run("undo", new { changeSetId = bulkFav.ChangeSetId });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_favorite_intent;") == 0, "Undo removes bulk favorite.");

    // Apple Photos favorite import is gated behind favorites.importFromSources (default false),
    // supports retroactive toggle on/off without re-importing, preserves user-starred favorites,
    // and respects explicit user unfavorites.
    var appleFavItem = library.AddItem("APPLE_FAV.JPG");
    var appleCopy = $"copy_{appleFavItem}";
    var appleRev = $"rev_{appleFavItem}";
    using (var connection = library.Open())
    using (var setup = connection.CreateCommand())
    {
      setup.CommandText = """
          PRAGMA foreign_keys = OFF;
          INSERT INTO minnex_items (id, state, display_name, canonical_file_copy_id, shown_revision_id, created_at, updated_at)
          VALUES ($item, 'active', 'APPLE_FAV.JPG', $copy, $rev, '2026-01-01', '2026-01-01');
          INSERT INTO file_copies (id, source_folder_id, relative_path, folder_key, name_key, file_format, minnex_item_id, state, size, modified_time, active_revision_id, first_seen_at, state_changed_at)
          VALUES ($copy, 'src_1', 'APPLE_FAV.JPG', '', 'apple_fav.jpg', 'jpg', $item, 'present', 123, '2026-01-01', $rev, '2026-01-01', '2026-01-01');
          INSERT INTO file_copy_revisions (id, file_copy_id, seq, state, size, modified_time, observed_at)
          VALUES ($rev, $copy, 1, 'active', 123, '2026-01-01', '2026-01-01');
          PRAGMA foreign_keys = ON;
          """;
      setup.Parameters.AddWithValue("$item", appleFavItem);
      setup.Parameters.AddWithValue("$copy", appleCopy);
      setup.Parameters.AddWithValue("$rev", appleRev);
      setup.ExecuteNonQuery();

      var importedRow = new ApplePhotosRecords.Row("apple-uuid-1", "APPLE_FAV.JPG", Hidden: false, BurstId: null, BurstPicked: false, BurstDefaultPick: false, Favorite: true, Record: "{\"uuid\":\"apple-uuid-1\",\"favorite\":true}");
      ApplePhotosRecords.Replace(setup, appleRev, importedRow);
    }

    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_favorite_intent;") == 0, "With favorites.importFromSources off (default), Apple Photos favorites are not marked in item_favorite_intent.");
    Require(library.Scalar<long>("SELECT favorite FROM apple_photos_records WHERE revision_id = $rev;", ("$rev", appleRev)) == 1, "Import keeps Apple Photos favorite provenance intact even when the setting is off.");

    // User stars a separate photo before enabling imported favorites.
    library.Run("favorite", targets: new[] { first }, surface: "photo_view");
    var notifiedBatches = new List<IReadOnlyList<string>>();
    library.Service.FavoritesChanged += items => notifiedBatches.Add(items);

    // Turning favorites.importFromSources ON retroactively materializes Apple Photos favorites without re-importing.
    var enableFavs = library.Run("settings.set", new { key = IntentSettings.ImportFavorites, value = true });
    Require(library.Rows("SELECT minnex_item_id FROM item_favorite_intent ORDER BY minnex_item_id;").SequenceEqual(new[] { first, appleFavItem }.OrderBy(x => x, StringComparer.Ordinal)), "Enabling favorites.importFromSources retroactively materializes Apple Photos favorites alongside user favorites.");
    Require(notifiedBatches.Count == 1 && notifiedBatches[0].SequenceEqual(new[] { appleFavItem }), "Enabling favorites.importFromSources notifies FavoritesChanged for materialized items.");

    // Turning favorites.importFromSources OFF removes only apple-photos-import rows and preserves user-starred favorites.
    var disableFavs = library.Run("settings.set", new { key = IntentSettings.ImportFavorites, value = false });
    Require(library.Rows("SELECT minnex_item_id FROM item_favorite_intent;").SequenceEqual(new[] { first }), "Disabling favorites.importFromSources removes imported favorites while preserving user-starred favorites.");
    Require(notifiedBatches.Count == 2 && notifiedBatches[1].SequenceEqual(new[] { appleFavItem }), "Disabling favorites.importFromSources notifies FavoritesChanged for removed imported items.");

    // Undo of disable restores imported favorites again.
    library.Run("undo", new { changeSetId = disableFavs.ChangeSetId });
    Require(library.Rows("SELECT minnex_item_id FROM item_favorite_intent ORDER BY minnex_item_id;").SequenceEqual(new[] { first, appleFavItem }.OrderBy(x => x, StringComparer.Ordinal)), "Undoing disable restores imported favorites.");

    // Re-importing while enabled stays idempotent.
    using (var connection = library.Open())
    using (var replaceWhileOn = connection.CreateCommand())
    {
      var importedRow = new ApplePhotosRecords.Row("apple-uuid-1", "APPLE_FAV.JPG", Hidden: false, BurstId: null, BurstPicked: false, BurstDefaultPick: false, Favorite: true, Record: "{\"uuid\":\"apple-uuid-1\",\"favorite\":true}");
      ApplePhotosRecords.Replace(replaceWhileOn, appleRev, importedRow);
    }

    Require(library.Rows("SELECT minnex_item_id FROM item_favorite_intent ORDER BY minnex_item_id;").SequenceEqual(new[] { first, appleFavItem }.OrderBy(x => x, StringComparer.Ordinal)), "Import maps apple.favorite into native favorites idempotently when enabled.");

    // Explicit user unfavorite survives subsequent re-import and setting re-toggle.
    library.Run("unfavorite", targets: new[] { appleFavItem }, surface: "photo_view");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_favorite_intent WHERE minnex_item_id = $id;", ("$id", appleFavItem)) == 0, "User can unfavorite an imported Apple Photos favorite.");
    using (var connection = library.Open())
    using (var replaceAgain = connection.CreateCommand())
    {
      var importedRow = new ApplePhotosRecords.Row("apple-uuid-1", "APPLE_FAV.JPG", Hidden: false, BurstId: null, BurstPicked: false, BurstDefaultPick: false, Favorite: true, Record: "{\"uuid\":\"apple-uuid-1\",\"favorite\":true}");
      ApplePhotosRecords.Replace(replaceAgain, appleRev, importedRow);
    }

    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_favorite_intent WHERE minnex_item_id = $id;", ("$id", appleFavItem)) == 0, "Subsequent re-import does not re-favorite an item the user unfavorited.");
    library.Run("settings.set", new { key = IntentSettings.ImportFavorites, value = false });
    library.Run("settings.set", new { key = IntentSettings.ImportFavorites, value = true });
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_favorite_intent WHERE minnex_item_id = $id;", ("$id", appleFavItem)) == 0, "Re-toggling favorites.importFromSources does not re-favorite an item the user explicitly unfavorited.");
    _ = enableFavs;
  }

  private static void VerifyLegacyExportIntentMigration()
  {
    var path = Path.Combine(Path.GetTempPath(), "minnex.photos", "intent-migration-tests", $"{Guid.NewGuid():N}.db");
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    try
    {
      using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
      {
        connection.Open();
        using var setup = connection.CreateCommand();
        setup.CommandText = string.Join("\n", IntentSchema.Part.Statements);
        setup.ExecuteNonQuery();
        setup.CommandText = """
            DROP TABLE item_export_intent;
            CREATE TABLE item_export_intent (
                minnex_item_id TEXT PRIMARY KEY,
                state TEXT NOT NULL CHECK (state = 'left_out'),
                reason TEXT NOT NULL CHECK (reason IN ('junk', 'screenshot_or_received', 'not_for_album', 'worse_copy', 'other')),
                change_id TEXT NOT NULL
            ) WITHOUT ROWID;
            INSERT INTO item_export_intent (minnex_item_id, state, reason, change_id) VALUES
                ('minnex_item_a', 'left_out', 'junk', 'change_1'),
                ('minnex_item_b', 'left_out', 'worse_copy', 'change_2');
            """;
        setup.ExecuteNonQuery();

        using var transaction = connection.BeginTransaction();
        using var migrate = connection.CreateCommand();
        migrate.Transaction = transaction;
        IntentSchema.Part.Seed!(migrate);
        IntentSchema.Part.Seed!(migrate);
        transaction.Commit();
      }
      using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
      {
        connection.Open();
        using var colsCmd = connection.CreateCommand();
        colsCmd.CommandText = "SELECT name FROM pragma_table_info('item_export_intent') ORDER BY cid;";
        var cols = new List<string>();
        using (var reader = colsCmd.ExecuteReader())
        {
          while (reader.Read()) cols.Add(reader.GetString(0));
        }
        Require(cols.SequenceEqual(new[] { "minnex_item_id", "change_id" }), $"Migration drops reason and state columns: {string.Join(", ", cols)}.");

        using var rowsCmd = connection.CreateCommand();
        rowsCmd.CommandText = "SELECT minnex_item_id || '|' || change_id FROM item_export_intent ORDER BY minnex_item_id;";
        var rows = new List<string>();
        using (var reader = rowsCmd.ExecuteReader())
        {
          while (reader.Read()) rows.Add(reader.GetString(0));
        }
        Require(rows.SequenceEqual(new[] { "minnex_item_a|change_1", "minnex_item_b|change_2" }), $"Migration keeps every excluded item and change_id: {string.Join(", ", rows)}.");
      }
    }
    finally
    {
      try { File.Delete(path); } catch { }
    }
  }

  private static void EnvelopeAndTargetErrors()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    library.Fails("setWeather", new { }, new[] { item }, "command");
    library.Fails("setTitle", new { text = "x" }, new[] { item }, "surface", surface: "kitchen");
    library.Fails("setTitle", new { text = "x" }, new[] { "minnex_item_unknown" }, "targets[0]");
    library.Fails("setTitle", new { text = "x" }, Array.Empty<string>(), "targets");
    library.Fails("setTitle", new { text = "x" }, new[] { " " }, "targets[0]");
    library.Targets.Aliases["minnex_item_retired"] = item;
    var aliased = library.Run("setTitle", new { text = "Through an alias" }, new[] { "minnex_item_retired" });
    Require(aliased.AffectedMinnexItemIds.SequenceEqual(new[] { item }) && library.Scalar<string>("SELECT minnex_item_id FROM item_text_intent;") == item, "A command on an alias applies to its minnex item.");
  }

  private static string Person(IntentTestLibrary library, string name, string? born = null)
  {
    var personId = library.Run("people.create", new { name }, surface: "person_page").Created["personId"]!.GetValue<string>();
    if (born is not null)
    {
      library.Run("people.update", new { born }, new[] { personId }, surface: "person_page");
    }

    return personId;
  }

  private static string Row(IntentTestLibrary library, string item) =>
      library.Rows("SELECT kind, local_datetime, date, how, source_minnex_item_id, source_file_copy_id FROM item_capture_time_intent WHERE minnex_item_id = $id;", ("$id", item)).Single();

  private static string Rough(IntentTestLibrary library, string item) =>
      library.Rows("SELECT precision, year, month, season, year_from, year_to, how, hint FROM item_capture_time_intent WHERE minnex_item_id = $id;", ("$id", item)).Single();

  private static string Action(IntentTestLibrary library, IntentCommandResult result) =>
      library.Scalar<string>("SELECT action FROM intent_change_sets WHERE id = $id;", ("$id", result.ChangeSetId));

  private static void Require(bool condition, string message) => IntentTestSupport.Require(condition, message);
}
