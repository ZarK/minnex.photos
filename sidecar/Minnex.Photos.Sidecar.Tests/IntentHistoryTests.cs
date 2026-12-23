using Minnex.Photos.Sidecar;

/// <summary>Histories with readable lines and Put back offers, and the carrying of intent when minnex items merge.</summary>
internal static class IntentHistoryTests
{
  public static void Run()
  {
    AnItemsHistoryMergesIdentityEventsNewestFirst();
    PutBackIsOfferedOnlyOnTheNewestChangeOfAField();
    APersonsHistoryShowsBothSidesOfARelationship();
    EveryKindOfChangeReadsAsALine();
    AMergeCarriesIntentFieldByField();
    AnItemsIntentNamesTheChangeThatSetEachValue();
    Console.WriteLine("Intent history tests passed.");
  }

  private static void AnItemsHistoryMergesIdentityEventsNewestFirst()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    library.Run("setTitle", new { text = "Harbour" }, new[] { item });
    library.Events.All.Add((item, new IntentIdentityEvent("event_1", "moved", null, "2026-09-29T10:00:01.500Z", "IMG_0412.JPG moved to 2014/Summer")));
    library.Run("setCaptureTime", new { at = "2014-07-12T14:32:00" }, new[] { item });
    library.Run("setTitle", new { text = "Harbour at dawn, with the old boats in the morning light" }, new[] { item });

    var history = library.Service.MinnexItemHistory(item, 0, 8);
    Require(history.Total == 4, "The total counts intent changes and identity events.");
    Require(history.Entries.Select(entry => entry.Text).SequenceEqual(new[]
    {
      "Title written: “Harbour at dawn, with the old boats in t…”",
      "Date set to Sat 12 Jul 2014, 14:32",
      "IMG_0412.JPG moved to 2014/Summer",
      "Title written: “Harbour”",
    }), $"Changes and events show newest first, each as a line: {string.Join(" / ", history.Entries.Select(entry => entry.Text))}");
    Require(history.Entries.Select(entry => entry.Kind).SequenceEqual(new[] { "intent", "intent", "identity", "intent" }), "Each entry says whether it is intent or an identity event.");
    Require(history.Entries.Select(entry => entry.CanPutBack).SequenceEqual(new[] { true, true, false, false }), "Put back shows on the newest change of each field only, never on identity events.");
    var page = library.Service.MinnexItemHistory(item, 1, 2);
    Require(page.Entries.Select(entry => entry.Text).SequenceEqual(history.Entries.Skip(1).Take(2).Select(entry => entry.Text)), "History is read page by page.");
  }

  private static void PutBackIsOfferedOnlyOnTheNewestChangeOfAField()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem();
    library.Run("setTitle", new { text = "One" }, new[] { item });
    var second = library.Run("setTitle", new { text = "Two" }, new[] { item });
    library.Run("putBack", new { logId = second.LogIds[0] });

    var history = library.Service.MinnexItemHistory(item, 0, 8);
    Require(history.Entries.Select(entry => entry.Text).SequenceEqual(new[] { "Reverted: Title written: “Two”", "Title written: “Two”", "Title written: “One”" }), "A revert is a line of its own.");
    Require(history.Entries.All(entry => !entry.Text.Contains("Put back", StringComparison.OrdinalIgnoreCase)), "History lines never use legacy Put back wording.");
    Require(history.Entries.Select(entry => entry.CanPutBack).SequenceEqual(new[] { true, false, false }), "The Put back is the newest change of the field: putting it back redoes the change.");
    Require(history.Entries.Select(entry => entry.Reverted).SequenceEqual(new[] { false, true, false }), "The reverted change is marked.");
  }

  private static void APersonsHistoryShowsBothSidesOfARelationship()
  {
    using var library = new IntentTestLibrary();
    var anna = library.Run("people.create", new { name = "Anna" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    var ben = library.Run("people.create", new { name = "Ben" }, surface: "people_page").Created["personId"]!.GetValue<string>();
    library.Run("links.add", new { kind = "sibling" }, new[] { anna, ben }, surface: "person_page");
    library.Run("people.update", new { born = "1980" }, new[] { ben }, surface: "person_page");

    var benHistory = library.Service.PersonHistory(ben, 0, 10);
    Require(benHistory.Entries.Select(entry => entry.Text).SequenceEqual(new[] { "Born 1980", "Anna is Ben’s sibling", "Name set to Ben", "Person added" }), $"A person's history holds their fields and their relationships from either side: {string.Join(" / ", benHistory.Entries.Select(entry => entry.Text))}");
    Require(benHistory.Total == 4, "The total counts them.");
  }

  private static void EveryKindOfChangeReadsAsALine()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem("IMG_0412.JPG", "IMG_0412.HEIC");
    library.Evidence.PlaceNames["place_harbour"] = "Harbour, Lisbon";
    library.Evidence.AiLabels[item] = new List<IntentAiLabel> { new("boat", null) };
    library.Run("setRoughDate", new { precision = "season", year = 1987, season = "summer" }, new[] { item });
    library.Run("setPlace", new { location = new { lat = 38.7, lon = -9.1 }, placeId = "place_harbour" }, new[] { item });
    library.Run("setPlace", new { location = new { lat = 38.7, lon = -9.2 }, name = "Our bench" }, new[] { item });
    library.Run("addKeyword", new { word = "Harbour" }, new[] { item });
    library.Run("rejectAiKeyword", new { label = "boat" }, new[] { item });
    library.Run("restoreAiKeywords", targets: new[] { item });
    library.Run("setSensitivity", new { state = "sensitive" }, new[] { item });
    library.Run("leaveOut", targets: new[] { item });
    library.Run("keepIn", targets: new[] { item });
    library.Run("leaveForNow", new { room = "time" }, new[] { item });
    library.Run("setFileCopyAside", new { aside = true }, new[] { library.Targets.CopyOf(item, 1) });
    library.Run("markFileCopyEdit", new { edit = true }, new[] { library.Targets.CopyOf(item, 1) }, surface: "compare_files");
    library.Run("markFileCopyEdit", new { edit = false }, new[] { library.Targets.CopyOf(item, 1) }, surface: "compare_files");
    library.Run("turn", new { quarterTurns = -1 }, new[] { item });
    library.Run("albums.create", new { name = "Lisbon", kind = "fixed", minnexItemIds = new[] { item } }, surface: "albums");
    library.Run("setTitle", new { text = "" }, new[] { item });

    var lines = library.Service.MinnexItemHistory(item, 0, 50).Entries.Select(entry => entry.Text).Reverse().ToArray();
    string[] expected =
    {
      "Date set to Summer 1987",
      "Place set to Harbour, Lisbon",
      "Place set to Our bench",
      "Keyword “Harbour” added",
      "Keyword “boat” taken away",
      "Keyword “boat” reverted",
      "Marked sensitive",
      "Excluded from library",
      "Included in library",
      "Left for now: time",
      "IMG_0412.HEIC set aside",
      "IMG_0412.HEIC marked as an edit",
      "IMG_0412.HEIC no longer marked as an edit",
      "Turned left",
      "Added to album “Lisbon”",
      "Title cleared",
    };
    Require(lines.SequenceEqual(expected), $"Every change reads as a line:\n{string.Join("\n", lines)}");
  }

  private static void AMergeCarriesIntentFieldByField()
  {
    using var library = new IntentTestLibrary();
    var survivor = library.AddItem("A.JPG");
    var retired = library.AddItem("B.JPG");
    var retiredCopy = library.Targets.CopyOf(retired);
    library.Evidence.InferredPlaces[retired] = new IntentInferredPlace("nearby", 59.9, 10.7);
    library.Run("setSensitivity", new { state = "not" }, new[] { survivor });
    library.Run("setTitle", new { text = "Older title" }, new[] { survivor });
    library.Run("setCaptureDate", new { date = "2014-07-12" }, new[] { retired });
    library.Run("leaveOut", targets: new[] { survivor });
    library.Run("leaveOut", targets: new[] { retired });
    library.Run("setCaptureDate", new { date = "2015-01-01" }, new[] { survivor });
    library.Run("setSensitivity", new { state = "sensitive" }, new[] { retired });
    library.Run("setTitle", new { text = "Newer title" }, new[] { retired });
    library.Run("rejectInferredPlace", targets: new[] { retired });
    library.Run("leaveForNow", new { room = "place" }, new[] { retired });
    library.Run("addKeyword", new { word = "Sea" }, new[] { retired });
    library.Run("addKeyword", new { word = "Sand" }, new[] { survivor });
    var album = library.Run("albums.create", new { name = "Trip", kind = "fixed", minnexItemIds = new[] { retired } }, surface: "albums").Created["albumId"]!.GetValue<string>();

    var join = library.Run("joinFileCopy", targets: new[] { survivor, retiredCopy }, surface: "compare_files");
    Require(library.Targets.Aliases[retired] == survivor, "The emptied minnex item was retired into the survivor.");
    Require(library.Scalar<string>("SELECT override_state FROM sensitive_content_overrides WHERE minnex_item_id = $id;", ("$id", survivor)) == "sensitive", "Sensitive beats Not sensitive on merge.");
    Require(library.Scalar<string>("SELECT value FROM item_text_intent WHERE minnex_item_id = $id;", ("$id", survivor)) == "Newer title", "For a single value the most recent change wins.");
    Require(library.Scalar<string>("SELECT date FROM item_capture_time_intent WHERE minnex_item_id = $id;", ("$id", survivor)) == "2015-01-01", "The survivor's more recent time stays.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_export_intent WHERE minnex_item_id = $id;", ("$id", survivor)) == 1, "When either item was excluded, the survivor stays excluded.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_place_rejections WHERE minnex_item_id = $id;", ("$id", survivor)) == 1, "A rejection is kept when either item had one.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM item_deferrals WHERE minnex_item_id = $id;", ("$id", survivor)) == 1, "A deferral is kept when either item had one.");
    Require(library.Rows("SELECT keyword FROM media_keywords WHERE minnex_item_id = $id ORDER BY keyword;", ("$id", survivor)).SequenceEqual(new[] { "Sand", "Sea" }), "Keywords are the union.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM album_items WHERE album_id = $album AND minnex_item_id = $id;", ("$album", album), ("$id", survivor)) == 1, "Album membership is the union.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM intent_changes WHERE change_set_id = $set AND actor = 'engine';", ("$set", join.ChangeSetId)) == 6, "Every carried value is an engine change in the join's change set.");
    var displaced = library.Scalar<string>("SELECT before FROM intent_changes WHERE change_set_id = $set AND field = 'sensitivity';", ("$set", join.ChangeSetId));
    Require(displaced.Contains("not_sensitive", StringComparison.Ordinal), "The displaced override is kept in history as the value before.");
    Require(library.Service.MinnexItemHistory(survivor, 0, 100).Entries.Any(entry => entry.Text == "Keyword “Sea” added"), "The retired item's history shows on the survivor.");
  }

  private static void AnItemsIntentNamesTheChangeThatSetEachValue()
  {
    using var library = new IntentTestLibrary();
    var item = library.AddItem("IMG_1.JPG", "IMG_1.HEIC");
    var first = library.Run("setTitle", new { text = "Harbour" }, new[] { item });
    var second = library.Run("setTitle", new { text = "Harbour at dawn" }, new[] { item });
    var putBack = library.Run("putBack", new { logId = second.LogIds[0] });
    library.Run("setPlace", new { location = new { lat = 59.91, lon = 10.75 }, why = "day" }, new[] { item }, surface: "tidy_where");
    library.Run("addKeyword", new { word = "Beach" }, new[] { item });
    library.Run("setFileCopyAside", new { aside = true }, new[] { library.Targets.CopyOf(item, 1) }, surface: "compare_files");
    library.Run("markFileCopyEdit", new { edit = true }, new[] { library.Targets.CopyOf(item, 1) }, surface: "compare_files");
    var album = library.Run("albums.create", new { name = "Trip", kind = "fixed", minnexItemIds = new[] { item } }, surface: "albums").Created["albumId"]!.GetValue<string>();
    library.Targets.Aliases["minnex_item_old"] = item;

    var intent = library.Service.MinnexItemIntent("minnex_item_old");
    var values = intent["values"]!.AsObject();
    Require(intent["minnexItemId"]!.GetValue<string>() == item, "An alias reads its minnex item's intent.");
    Require(values.Select(pair => pair.Key).Order(StringComparer.Ordinal).SequenceEqual(new[] { "keyword:beach", "place", "title" }), $"Every key with a user value is listed: {values.ToJsonString()}");
    var title = values["title"]!;
    Require(title["value"]!["text"]!.GetValue<string>() == "Harbour" && title["setBy"]!["logId"]!.GetValue<string>() == first.LogIds[0], "After a Put back the value names the change that set it first.");
    Require(title["putBackLogId"]!.GetValue<string>() == putBack.LogIds[0], "Put back reverts the newest change of the field.");
    Require(values["place"]!["setBy"]!["surface"]!.GetValue<string>() == "tidy_where" && values["place"]!["setBy"]!["reason"]!["kind"]!.GetValue<string>() == "day", "The place says where and why it was given.");
    Require(intent["fileCopies"]![library.Targets.CopyOf(item, 1)]!["set_aside"]!["value"]!.GetValue<bool>(), "The intent of its file copies is listed.");
    Require(intent["fileCopies"]![library.Targets.CopyOf(item, 1)]!["marked_edit"]!["value"]!.GetValue<bool>(), "The edit mark of a file copy is listed.");
    Require(intent["albums"]!.AsArray().Select(node => node!.GetValue<string>()).SequenceEqual(new[] { album }), "Its fixed albums are listed.");
  }

  private static void Require(bool condition, string message) => IntentTestSupport.Require(condition, message);
}
