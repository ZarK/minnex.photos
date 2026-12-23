using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// The Choose Visual Copy stage over real library records: switching which file copy shows a minnex item updates only
/// the visual copy and its picture metadata, requests pixel products when the shown revision changes, retries on
/// concurrent changes, honours undo and weights, and never runs look-alike time lending.
/// </summary>
internal static class ChooseVisualCopyStageTests
{
  public static void Run()
  {
    TheChosenFileShowsThePhotoAndNoValueIsWritten();
    ANewShownRevisionAsksForThePixelProducts();
    AnItemChangedSinceThePassReadItRunsAgain();
    UndoShowsTheFormerFileAgain();
    TheLendingDoesNotRunWhenAnotherFileIsShown();
    AnUnfusedItemUpdatesOnlyMinnexItemsAndAMissingItemFails();
    Console.WriteLine("Choose visual copy stage tests passed.");
  }

  private static void TheChosenFileShowsThePhotoAndNoValueIsWritten()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile(
        "a",
        "Trip/Rome.jpg",
        CopyStageTestLibrary.Capture(time: "2021-07-04T12:00:00", width: 4000, height: 3000, make: null, model: null, sourceKey: "phone-a", sourceKind: "phone"),
        new ResolvedValuesSeed(Latitude: 41.90278, Longitude: 12.49637, Title: "Rome", Description: "Afternoon", Keywords: new[] { "Italy" }));
    library.AddFile(
        "b",
        "Trip/Holiday.jpg",
        CopyStageTestLibrary.Capture(time: "2021-07-04T12:05:00", width: 2000, height: 1500, make: null, model: null, sourceKey: "scanner-b", sourceKind: "scan"));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Run(library.FuseStage(), library.ItemFor(item));
    library.Changes.Clear();

    var before = Snapshot(library, item);
    library.Command("showFileCopy", new { fileCopyId = "file_copy_b" }, item);
    var results = library.Run(library.ChooseVisualCopyStage(), library.ItemFor(item));

    Require(results.Count == 1 && results[0].Result.Success, "choose_visual_copy completes for the item.");
    Require(
        results[0].Result.OutputFields![CopyStageContracts.VisualCopyField.Value] == "file_copy_b"
            && results[0].Result.MinnexItemId == item,
        "The stage outputs the chosen visual copy.");
    Require(
        library.Scalar<string>("SELECT m.canonical_file_copy_id || '|' || m.shown_revision_id || '|' || e.canonical_chosen_by || '|' || json_extract(e.provenance, '$.canonical.fileCopyId') || '|' || json_extract(e.provenance, '$.canonical.chosenBy') FROM minnex_items AS m JOIN effective_values AS e ON e.minnex_item_id = m.id WHERE m.id = $id;", ("$id", item))
            == "file_copy_b|file_copy_revision_b|user|file_copy_b|user",
        "The chosen file shows the photo with chosenBy user in effective_values and provenance.canonical.");

    var after = Snapshot(library, item);
    Require(after == before, $"Every recorded column, fused_at, signature and non-canonical provenance stay unchanged; before={before}; after={after}.");
    Require(
        library.Changes.Changes.Count == 1
            && library.Changes.Changes[0].MinnexItemIds.SequenceEqual(new[] { item })
            && library.Changes.Changes[0].Dimensions!.SequenceEqual(new[] { "file", "detail", "tidy" }),
        "A visual-copy change publishes one LibraryChange for file, detail and tidy.");

    library.Changes.Clear();
    library.Run(library.ChooseVisualCopyStage(), library.ItemFor(item));
    Require(library.Changes.Changes.Count == 0, "Running choose_visual_copy again without a change publishes nothing.");
  }

  private static void ANewShownRevisionAsksForThePixelProducts()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("a", "DCIM/a.jpg", CopyStageTestLibrary.Capture(width: 4000, height: 3000));
    library.AddFile("b", "Exports/b.jpg", CopyStageTestLibrary.Capture(width: 1600, height: 1200));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Run(library.FuseStage(), library.ItemFor(item));
    library.Derivations.Take(_ => false);

    library.Command("showFileCopy", new { fileCopyId = "file_copy_b" }, item);
    library.Run(library.ChooseVisualCopyStage(), library.ItemFor(item));

    var requests = library.Derivations.Take(_ => false).Where(batch => batch.Derivation == EngineDerivationRequests.PixelProducts).ToArray();
    Require(requests.Length == 1 && requests[0].MinnexItemIds.SequenceEqual(new[] { item }), "A new shown revision asks once for pixel_products of the item.");

    library.Run(library.ChooseVisualCopyStage(), library.ItemFor(item));
    Require(library.Derivations.Take(_ => false).Count == 0, "A second run with the same shown revision asks for nothing.");
  }

  private static void AnItemChangedSinceThePassReadItRunsAgain()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("a", "DCIM/a.jpg", CopyStageTestLibrary.Capture(width: 4000, height: 3000));
    library.AddFile("b", "Exports/b.jpg", CopyStageTestLibrary.Capture(width: 1600, height: 1200));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Run(library.FuseStage(), library.ItemFor(item));
    library.Command("showFileCopy", new { fileCopyId = "file_copy_b" }, item);

    var stage = library.ChooseVisualCopyStage();
    var context = new StageLaneContext(library.DatabasePath, CopyStageTestLibrary.JobId, "subtask", stage.StageId, PipelineExecutionClass.StreamingItemWorker, JsonDocument.Parse("{}").RootElement, 0, (_, _) => { });
    using var lane = stage.OpenLane(context);
    var commit = lane.ExecuteBatch(new[] { library.ItemFor(item) }, CancellationToken.None);

    library.Execute("UPDATE file_copies SET state = 'missing' WHERE id = 'file_copy_b';");
    using (var connection = library.Open())
    using (var transaction = connection.BeginTransaction())
    using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      var results = commit(command);
      transaction.Commit();
      Require(results.Count == 0, "An item whose file copy changed before commit returns no result so the engine runs it again.");
    }

    Require(
        library.Scalar<string>("SELECT m.canonical_file_copy_id || '|' || e.canonical_chosen_by FROM minnex_items AS m JOIN effective_values AS e ON e.minnex_item_id = m.id WHERE m.id = $id;", ("$id", item))
            == "file_copy_a|score",
        "Nothing was written from the stale read.");
  }

  private static void UndoShowsTheFormerFileAgain()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("a", "DCIM/a.jpg", CopyStageTestLibrary.Capture(width: 4000, height: 3000, sourceKey: "cam-a", sourceKind: "camera"));
    library.AddFile("b", "Exports/b.jpg", CopyStageTestLibrary.Capture(width: 1600, height: 1200, sourceKey: "scan-b", sourceKind: "scan"));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Run(library.FuseStage(), library.ItemFor(item));
    var before = Snapshot(library, item);

    var shown = library.Command("showFileCopy", new { fileCopyId = "file_copy_b" }, item);
    library.Run(library.ChooseVisualCopyStage(), library.ItemFor(item));
    Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = $id;", ("$id", item)) == "file_copy_b", "The chosen file shows first.");

    library.Command("undo", new { changeSetId = shown.ChangeSetId });
    library.Run(library.ChooseVisualCopyStage(), library.ItemFor(item));

    Require(
        library.Scalar<string>("SELECT m.canonical_file_copy_id || '|' || e.canonical_chosen_by || '|' || json_extract(e.provenance, '$.canonical.fileCopyId') || '|' || json_extract(e.provenance, '$.canonical.chosenBy') FROM minnex_items AS m JOIN effective_values AS e ON e.minnex_item_id = m.id WHERE m.id = $id;", ("$id", item))
            == "file_copy_a|score|file_copy_a|score",
        "Undo shows the former file again with chosenBy score.");
    Require(Snapshot(library, item) == before, "Undo leaves every recorded column, fused_at, signature and non-canonical provenance unchanged.");
  }

  private static void TheLendingDoesNotRunWhenAnotherFileIsShown()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("a1", "Export/a1.jpg", CopyStageTestLibrary.Capture(time: "2018-07-14T16:00:00", width: 3000, height: 2000, standIn: true, precision: CapturePrecision.Date, momentFromTime: false));
    library.AddFile("a2", "Export/a2.jpg", CopyStageTestLibrary.Capture(time: "2018-07-14T16:00:00", width: 1500, height: 1000, standIn: true, precision: CapturePrecision.Date, momentFromTime: false));
    var a = Merge(library, "minnex_item_a1", "minnex_item_a2");
    var b = library.AddFile("b", "DCIM/b.jpg", CopyStageTestLibrary.Capture(time: "2018-07-14T11:22:33"));
    library.SetSimilar(a, 1, ("minnex_item_b", 0.96f));
    library.SetSimilar("minnex_item_b", 1, (a, 0.96f));
    library.Run(library.FuseStage(), library.ItemFor(a), b);

    Require(
        library.Scalar<string>("SELECT captured_at_local || '|' || captured_at_source || '|' || captured_at_from FROM effective_values WHERE minnex_item_id = $id;", ("$id", a))
            == "2018-07-14T11:22:33|copy|minnex_item_b",
        "Initial fusion lends the look-alike's camera time.");

    library.Execute("UPDATE effective_values SET camera_moment = '2018-07-14T18:45:00' WHERE minnex_item_id = 'minnex_item_b';");
    library.Command("showFileCopy", new { fileCopyId = "file_copy_a2" }, a);
    library.Run(library.ChooseVisualCopyStage(), library.ItemFor(a));

    Require(
        library.Scalar<string>("SELECT m.canonical_file_copy_id || '|' || e.captured_at_local || '|' || e.captured_at_source || '|' || e.captured_at_from FROM minnex_items AS m JOIN effective_values AS e ON e.minnex_item_id = m.id WHERE m.id = $id;", ("$id", a))
            == "file_copy_a2|2018-07-14T11:22:33|copy|minnex_item_b",
        "Showing another file does not rerun look-alike lending and keeps the first lent time.");
  }

  private static void AnUnfusedItemUpdatesOnlyMinnexItemsAndAMissingItemFails()
  {
    using var library = new CopyStageTestLibrary();
    library.AddFile("a", "DCIM/a.jpg", CopyStageTestLibrary.Capture(width: 4000, height: 3000));
    library.AddFile("b", "Exports/b.jpg", CopyStageTestLibrary.Capture(width: 1600, height: 1200));
    var item = Merge(library, "minnex_item_a", "minnex_item_b");
    library.Command("showFileCopy", new { fileCopyId = "file_copy_b" }, item);

    var results = library.Run(library.ChooseVisualCopyStage(), library.ItemFor(item));
    Require(results.Count == 1 && results[0].Result.Success, "An unfused item still switches its visual copy cleanly.");
    Require(library.Scalar<string>("SELECT canonical_file_copy_id FROM minnex_items WHERE id = $id;", ("$id", item)) == "file_copy_b", "The unfused item shows the chosen file.");
    Require(library.Scalar<long>("SELECT COUNT(*) FROM effective_values WHERE minnex_item_id = $id;", ("$id", item)) == 0, "No effective_values row is created for an unfused item.");

    var missing = new PipelineWorkItem("item_missing", 0, null, null, "minnex_item_missing");
    var failed = library.Run(library.ChooseVisualCopyStage(), missing);
    Require(
        failed.Count == 1 && !failed[0].Result.Success && failed[0].Result.ErrorMessage == CopyStageSupport.NoMinnexItemMessage,
        "A work item that names no minnex item fails with its reason.");
  }

  private static string Snapshot(CopyStageTestLibrary library, string minnexItemId)
  {
    var item = library.Scalar<string>(
        """
        SELECT json_array(
            id, ordinal, state, values_from, captured_at, captured_at_precision, captured_at_timezone,
            latitude, longitude, altitude, camera_make, camera_model, lens_model,
            width, height, duration_seconds, orientation, title, description, keywords,
            aperture, exposure_time, iso, focal_length, flash_fired,
            display_name, file_name, folder, all_copies_missing, created_at)
        FROM minnex_items WHERE id = $id;
        """,
        ("$id", minnexItemId));
    var effective = library.Scalar<string>(
        """
        SELECT json_array(
            minnex_item_id, captured_at_local, captured_at_offset, captured_at_precision, captured_at_source, captured_at_from,
            captured_at_sort_key, rough_date, folder_month_disagrees, subsecond, keep_date_only, camera_moment, camera_moment_offset,
            latitude, longitude, location_source, location_from, location_stand_in, device_label, is_scan,
            preservation_file_copy_id, shown_file_count, byte_identical_copies, set_aside_count, format_count,
            has_gps, signature, fused_at, json_remove(json(provenance), '$.canonical'))
        FROM effective_values WHERE minnex_item_id = $id;
        """,
        ("$id", minnexItemId));
    return $"{item}|{effective}";
  }

  private static string Merge(CopyStageTestLibrary library, string survivor, params string[] others)
  {
    foreach (var other in others.Where(other => other != survivor))
    {
      library.MinnexItems.Merge(survivor, other, "test");
    }

    return survivor;
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
