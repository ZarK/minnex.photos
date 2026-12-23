using System.Text.Json;
using Minnex.Photos.Pipeline;
using Minnex.Photos.Sidecar;

/// <summary>
/// End-to-end verification of manual scan intent (<c>markScan</c>, <c>markNotScan</c>, <c>unmarkScan</c>,
/// <c>undo</c>, <c>putBack</c>), <see cref="TileFlags.Scan"/>, scan facets (<c>detail:scan</c>,
/// <c>origin:scan</c>, <c>source:scan</c>), <see cref="TidyScans"/> inclusion with age-based rough dating,
/// <see cref="CopiesQueries.ValuesView"/>, and <see cref="CaptureProfileStore.SyncEffectiveScan"/>.
/// </summary>
internal static class ScanIntentTests
{
  public static async Task RunAsync()
  {
    await MarkScanNotScanUndoAndTidyScansEndToEndAsync();
    await SyncEffectiveScanRespectsManualIntentAndRejectionsAsync();
    Console.WriteLine("ScanIntent tests passed.");
  }

  private static async Task MarkScanNotScanUndoAndTidyScansEndToEndAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var iphone = library.AddItem("iphone", "2024/Trip/IMG_001.jpg", "2024-06-15T10:00:00");
    var noExif = library.AddItem("noexif", "2024/Scans/box_01.jpg", "2024-06-15T10:05:00");
    var nikonScan = library.AddItem("nikon", "2024/Scans/slide_01.jpg", "2024-06-15T10:10:00");
    library.MarkAllChecked();

    // Seed capture_profiles for iphone (camera) and nikonScan (auto-detected Nikon LS-5000 scan);
    // intentionally leave noExif without any capture_profiles row at all.
    library.Execute("""
        UPDATE minnex_items SET camera_make = 'Apple', camera_model = 'iPhone 14 Pro' WHERE id = $iphone;
        UPDATE minnex_items SET camera_make = 'Nikon', camera_model = 'LS-5000' WHERE id = $nikon;
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        SELECT shown_revision_id, 1, 1, 'jpeg', 'photo', 0, 'camera', NULL, 1, 'iPhone 14 Pro', 'phone', jsonb('{}'), jsonb('{}'), '2026-09-29T12:00:00.000Z'
        FROM minnex_items WHERE id = $iphone;
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        SELECT shown_revision_id, 1, 1, 'jpeg', 'photo', 0, 'scan', NULL, 1, 'Nikon LS-5000', 'scan', jsonb('{}'), jsonb('{}'), '2026-09-29T12:00:00.000Z'
        FROM minnex_items WHERE id = $nikon;
        """, ("$iphone", iphone.Id), ("$nikon", nikonScan.Id));

    // Seed effective_values rows for iphone and nikonScan (leave noExif unfused to test not_fused path too).
    InsertEffectiveRow(library, iphone.Id, isScan: false);
    InsertEffectiveRow(library, nikonScan.Id, isScan: true);

    // Seed a named person with a birth date on iphone so age-based rough dating in Tidy -> Scans works end to end.
    library.Execute("""
        INSERT INTO persons (id, name, born, state, created_by, created_at, updated_at)
        VALUES ('person_ole', 'Ole', '1980-05-10', 'active', 'user', '2026-01-01T00:00:00.000Z', '2026-01-01T00:00:00.000Z');
        """);

    var feed = await library.StartFeedAsync(new IFacetSource[] { new DetailsFacetSource(), new CaptureFacetSource() }, new ILibraryRowSource[] { new SensitivityRowSource() }, LibraryViewTestLibrary.FastOptions with { FollowIntentChanges = false });
    var intent = LibraryIdentityIntent.Create(library.DatabasePath, "host_test").Intent;
    var registry = new InMemoryStageRegistry(Array.Empty<StageContract>(), new[] { PipelineReferenceStages.MinnexItemIdField });
    var jobs = new PipelineJobCreationService(library.DatabasePath, registry);
    var dispatcher = new IntentDerivationDispatcher(library.DatabasePath, intent, jobs, registry, () => { }, sink: feed);
    var tidyScans = new TidyScans(library.DatabasePath, null, feed);

    bool HasFlag(int ordinal) => (feed.View.Rows.FlagsOf(ordinal) & TileFlags.Scan) != 0;
    bool InFacet(string dimension, string nodeId, int ordinal)
    {
      var dim = feed.View.Index.DimensionOf(dimension);
      var node = dim?.Nodes.FirstOrDefault(candidate => !candidate.Removed && candidate.Id == nodeId);
      return node is not null && node.Handle != 0 && dim!.Subtree(node.Handle).Contains(ordinal);
    }

    HashSet<string> TidyScanIds(string show = "undated")
    {
      var page = tidyScans.Sessions(show, 0, 50);
      return page["sessions"]!.AsArray()
          .SelectMany(session => session!["photos"]!.AsArray())
          .Select(photo => photo!["minnexItemId"]!.GetValue<string>())
          .ToHashSet(StringComparer.Ordinal);
    }

    bool ValuesIsScan(string itemId)
    {
      using var connection = PipelineSqlite.OpenRead(library.DatabasePath);
      return CopiesQueries.ValuesView(connection, itemId)["isScan"]!.GetValue<bool>();
    }

    // 1. Initial state: only nikonScan is a scan.
    Require(HasFlag(nikonScan.Ordinal) && !HasFlag(iphone.Ordinal) && !HasFlag(noExif.Ordinal), "Initial TileFlags.Scan matches auto-detected scan only.");
    Require(InFacet("detail", DetailsFacetSource.Scan, nikonScan.Ordinal) && !InFacet("detail", DetailsFacetSource.Scan, iphone.Ordinal) && !InFacet("detail", DetailsFacetSource.Scan, noExif.Ordinal), "Initial detail:scan contains only nikonScan.");
    Require(InFacet("origin", "origin:scan", nikonScan.Ordinal) && !InFacet("origin", "origin:scan", iphone.Ordinal), "Initial origin:scan contains only nikonScan.");
    Require(InFacet("source", "source:scan", nikonScan.Ordinal) && !InFacet("source", "source:scan", iphone.Ordinal), "Initial source:scan contains only nikonScan.");
    Require(ValuesIsScan(nikonScan.Id) && !ValuesIsScan(iphone.Id) && !ValuesIsScan(noExif.Id), "Initial ValuesView.isScan matches auto-detected scan only.");
    Require(TidyScanIds().SetEquals(new[] { nikonScan.Id }), "Initial Tidy -> Scans contains only nikonScan.");

    // 2. Mark iphone and noExif as scans.
    var mark = intent.Execute(new IntentCommandRequest("markScan", new[] { iphone.Id, noExif.Id }, JsonDocument.Parse("{}").RootElement, "library_selection_bar", null, null, null, null, null, IntentActor.User));
    Require(mark.Label == "2 photos marked as scans", $"Expected plural markScan label, got '{mark.Label}'.");
    var pass = dispatcher.RunPass();
    Require(pass.JobIds.Count == 0, "markScan must not spawn a background pipeline job.");
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(10));

    Require(HasFlag(iphone.Ordinal) && HasFlag(noExif.Ordinal) && HasFlag(nikonScan.Ordinal), "markScan sets TileFlags.Scan on both iPhone and no-EXIF photos.");
    Require(InFacet("detail", DetailsFacetSource.Scan, iphone.Ordinal) && InFacet("detail", DetailsFacetSource.Scan, noExif.Ordinal), "markScan adds both photos to detail:scan.");
    Require(InFacet("origin", "origin:scan", iphone.Ordinal) && InFacet("origin", "origin:scan", noExif.Ordinal), "markScan adds both photos to origin:scan.");
    Require(InFacet("source", "source:scan", iphone.Ordinal) && InFacet("source", "source:scan", noExif.Ordinal), "markScan adds both photos to source:scan.");
    Require(ValuesIsScan(iphone.Id) && ValuesIsScan(noExif.Id), "markScan sets ValuesView.isScan=true on fused and unfused items.");
    Require(Convert.ToInt64(library.Scalar("SELECT is_scan FROM effective_values WHERE minnex_item_id = $id;", ("$id", iphone.Id))) == 1, "markScan updates effective_values.is_scan synchronously.");
    Require(TidyScanIds().SetEquals(new[] { iphone.Id, noExif.Id, nikonScan.Id }), "markScan brings both iPhone and no-EXIF photos into Tidy -> Scans.");

    // 3. Age-based rough dating in Tidy -> Scans works on a manually marked scan.
    var ageDate = intent.Execute(new IntentCommandRequest(
        "setRoughDate",
        new[] { iphone.Id },
        JsonDocument.Parse("""{"why":"age","age":{"personId":"person_ole","months":60}}""").RootElement,
        "tidy_scans",
        null, null, null, null, null, IntentActor.User));
    Require(ageDate.ChangeSetId is not null, "Age-based rough date succeeds on a manually marked scan.");
    Require(TidyScanIds("dated").Contains(iphone.Id), "After age-based rough dating, the manually marked scan moves to Tidy -> Scans dated list.");
    intent.Execute(new IntentCommandRequest("undo", Array.Empty<string>(), JsonDocument.Parse($$"""{"changeSetId":"{{ageDate.ChangeSetId}}"}""").RootElement, "tidy_scans", null, null, null, null, null, IntentActor.User));

    // 4. Undo markScan removes both cleanly from every scan surface.
    intent.Execute(new IntentCommandRequest("undo", Array.Empty<string>(), JsonDocument.Parse($$"""{"changeSetId":"{{mark.ChangeSetId}}"}""").RootElement, "library_selection_bar", null, null, null, null, null, IntentActor.User));
    dispatcher.RunPass();
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(10));

    Require(!HasFlag(iphone.Ordinal) && !HasFlag(noExif.Ordinal) && HasFlag(nikonScan.Ordinal), "Undo of markScan clears TileFlags.Scan on both photos.");
    Require(!InFacet("detail", DetailsFacetSource.Scan, iphone.Ordinal) && !InFacet("detail", DetailsFacetSource.Scan, noExif.Ordinal), "Undo removes both from detail:scan.");
    Require(!InFacet("origin", "origin:scan", iphone.Ordinal) && !InFacet("origin", "origin:scan", noExif.Ordinal), "Undo removes both from origin:scan.");
    Require(!InFacet("source", "source:scan", iphone.Ordinal) && !InFacet("source", "source:scan", noExif.Ordinal), "Undo removes both from source:scan.");
    Require(!ValuesIsScan(iphone.Id) && !ValuesIsScan(noExif.Id), "Undo clears ValuesView.isScan.");
    Require(Convert.ToInt64(library.Scalar("SELECT is_scan FROM effective_values WHERE minnex_item_id = $id;", ("$id", iphone.Id))) == 0, "Undo resets effective_values.is_scan synchronously.");
    Require(TidyScanIds().SetEquals(new[] { nikonScan.Id }), "Undo removes both photos from Tidy -> Scans.");

    // 5. Mark auto-detected Nikon scan as NOT a scan, then reset with unmarkScan.
    var reject = intent.Execute(new IntentCommandRequest("markNotScan", new[] { nikonScan.Id }, JsonDocument.Parse("{}").RootElement, "photo_view", null, null, null, null, null, IntentActor.User));
    Require(reject.Label == "1 photo marked as not a scan", $"Expected singular markNotScan label, got '{reject.Label}'.");
    dispatcher.RunPass();
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(10));

    Require(!HasFlag(nikonScan.Ordinal), "markNotScan clears TileFlags.Scan on auto-detected scanner photo.");
    Require(!InFacet("detail", DetailsFacetSource.Scan, nikonScan.Ordinal), "markNotScan removes photo from detail:scan.");
    Require(!InFacet("origin", "origin:scan", nikonScan.Ordinal), "markNotScan removes photo from origin:scan.");
    Require(!InFacet("source", "source:scan", nikonScan.Ordinal), "markNotScan removes photo from source:scan.");
    Require(!ValuesIsScan(nikonScan.Id) && Convert.ToInt64(library.Scalar("SELECT is_scan FROM effective_values WHERE minnex_item_id = $id;", ("$id", nikonScan.Id))) == 0, "markNotScan sets is_scan=0.");
    Require(TidyScanIds().Count == 0, "markNotScan removes auto-detected scanner photo from Tidy -> Scans.");

    var reset = intent.Execute(new IntentCommandRequest("unmarkScan", new[] { nikonScan.Id }, JsonDocument.Parse("{}").RootElement, "photo_view", null, null, null, null, null, IntentActor.User));
    Require(reset.Label == "Reset scan status to automatic", $"Expected unmarkScan label, got '{reset.Label}'.");
    dispatcher.RunPass();
    await feed.WaitUntilCurrentAsync(TimeSpan.FromSeconds(10));

    Require(HasFlag(nikonScan.Ordinal) && InFacet("detail", DetailsFacetSource.Scan, nikonScan.Ordinal) && InFacet("origin", "origin:scan", nikonScan.Ordinal) && InFacet("source", "source:scan", nikonScan.Ordinal), "unmarkScan restores automatic scan detection across flags and facets.");
    Require(ValuesIsScan(nikonScan.Id) && TidyScanIds().SetEquals(new[] { nikonScan.Id }), "unmarkScan restores ValuesView.isScan and Tidy -> Scans.");
  }

  private static async Task SyncEffectiveScanRespectsManualIntentAndRejectionsAsync()
  {
    await using var library = new LibraryViewTestLibrary();
    var autoScan = library.AddItem("auto", "2024/Scans/a.jpg", "2024-06-15T10:00:00");
    var rejectedScan = library.AddItem("rejected", "2024/Scans/b.jpg", "2024-06-15T10:01:00");
    var manualScan = library.AddItem("manual", "2024/Camera/c.jpg", "2024-06-15T10:02:00");

    InsertEffectiveRow(library, autoScan.Id, isScan: false);
    InsertEffectiveRow(library, rejectedScan.Id, isScan: false);
    InsertEffectiveRow(library, manualScan.Id, isScan: false);

    library.Execute("""
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        SELECT shown_revision_id, 6, 1, 'jpeg', 'photo', 0, 'scan', NULL, 1, 'Nikon LS-5000', 'scan', jsonb('{}'), jsonb('{}'), '2026-09-29T12:00:00.000Z'
        FROM minnex_items WHERE id IN ($auto, $rejected);
        INSERT INTO capture_profiles (revision_id, mapping_version, evidence_version, format, format_kind, modes, origin_kind, origin_app, camera_data, source_key, source_kind, doc, frame_signals, classified_at)
        SELECT shown_revision_id, 6, 1, 'jpeg', 'photo', 0, 'camera', NULL, 1, 'iPhone 14', 'phone', jsonb('{}'), jsonb('{}'), '2026-09-29T12:00:00.000Z'
        FROM minnex_items WHERE id = $manual;
        INSERT INTO item_scan_rejections (minnex_item_id, change_id) VALUES ($rejected, 'chg_1');
        INSERT INTO item_scan_intent (minnex_item_id, change_id) VALUES ($manual, 'chg_2');
        """, ("$auto", autoScan.Id), ("$rejected", rejectedScan.Id), ("$manual", manualScan.Id));

    using (var connection = PipelineSqlite.OpenReadWrite(library.DatabasePath))
    using (var command = connection.CreateCommand())
    {
      CaptureProfileStore.SyncEffectiveScan(command, new[] { autoScan.Id, rejectedScan.Id, manualScan.Id });
    }

    Require(Convert.ToInt64(library.Scalar("SELECT is_scan FROM effective_values WHERE minnex_item_id = $id;", ("$id", autoScan.Id))) == 1, "Upgrade capture sweep flips newly detected scan to is_scan=1.");
    Require(Convert.ToInt64(library.Scalar("SELECT is_scan FROM effective_values WHERE minnex_item_id = $id;", ("$id", rejectedScan.Id))) == 0, "Upgrade capture sweep preserves user scan rejection (is_scan=0).");
    Require(Convert.ToInt64(library.Scalar("SELECT is_scan FROM effective_values WHERE minnex_item_id = $id;", ("$id", manualScan.Id))) == 1, "Upgrade capture sweep preserves manual scan mark (is_scan=1).");
  }

  private static void InsertEffectiveRow(LibraryViewTestLibrary library, string minnexItemId, bool isScan)
  {
    library.Execute("""
        INSERT INTO effective_values (
            minnex_item_id, captured_at_local, captured_at_precision, captured_at_source, keep_date_only,
            provenance, is_video, is_scan, has_gps, canonical_chosen_by, preservation_file_copy_id,
            shown_file_count, byte_identical_copies, set_aside_count, format_count, signature, fused_at)
        SELECT m.id, m.captured_at, 'datetime', 'camera', 0,
               jsonb('{}'), 0, $isScan, 0, 'score', m.canonical_file_copy_id,
               1, 0, 0, 1, 'sig_' || m.id, '2026-09-29T12:00:00.000Z'
        FROM minnex_items AS m WHERE m.id = $id;
        """, ("$id", minnexItemId), ("$isScan", isScan ? 1 : 0));
  }

  private static void Require(bool condition, string message)
  {
    if (!condition)
    {
      throw new InvalidOperationException(message);
    }
  }
}
